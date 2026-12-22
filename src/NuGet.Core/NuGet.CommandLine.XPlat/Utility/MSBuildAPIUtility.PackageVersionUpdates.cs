// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using NuGet.Common;
using NuGet.Versioning;

namespace NuGet.CommandLine.XPlat
{
    internal partial class MSBuildAPIUtility
    {
        /// <summary>
        /// Evaluations for editing started by <see cref="StartEvaluatingForUpdates"/>, by project path and target framework,
        /// which <see cref="UpdatePackageVersions(IReadOnlyList{ValueTuple{string, IReadOnlyList{PackageVersionUpdate}}})"/> uses
        /// instead of evaluating the projects again. Created on first use, rather than by the constructor, so that MSBuild types
        /// aren't loaded before MSBuild is located.
        /// </summary>
        private ConcurrentDictionary<(string ProjectPath, string Framework), Task<Project>>? _startedEvaluations;

        /// <summary>
        /// Runs the evaluations started by <see cref="StartEvaluatingForUpdates"/> on half of the processors, so that they don't
        /// slow down the work that they run alongside, such as restores. Created on first use.
        /// </summary>
        private TaskScheduler? _startedEvaluationScheduler;

        /// <summary>Synchronizes unloading projects from the global project collection.</summary>
        private readonly object _unloadLock = new();

        /// <summary>
        /// Starts evaluating a project for the target frameworks whose package versions are going to be updated by
        /// <see cref="UpdatePackageVersions(IReadOnlyList{ValueTuple{string, IReadOnlyList{PackageVersionUpdate}}})"/>, in the
        /// background, unless the evaluations already started. The files must not change before the update. It isn't called
        /// concurrently.
        /// </summary>
        /// <param name="projectPath">The path of the project.</param>
        /// <param name="frameworks">The target frameworks of the project whose package versions are going to be updated.</param>
        public void StartEvaluatingForUpdates(string projectPath, IEnumerable<string> frameworks)
        {
            ArgumentNullException.ThrowIfNull(projectPath);
            ArgumentNullException.ThrowIfNull(frameworks);

            if (VirtualProjectBuilder?.IsValidEntryPointPath(projectPath) == true)
            {
                return;
            }

            // Created before the concurrent evaluations, which share it.
            _ = EditingEvaluationContext;
            _startedEvaluationScheduler ??= new ConcurrentExclusiveSchedulerPair(
                TaskScheduler.Default,
                maxConcurrencyLevel: Math.Max(1, Environment.ProcessorCount / 2)).ConcurrentScheduler;

            _startedEvaluations ??= new ConcurrentDictionary<(string ProjectPath, string Framework), Task<Project>>(ProjectFrameworkComparer.Instance);

            foreach (string framework in frameworks)
            {
                _ = _startedEvaluations.GetOrAdd(
                    (projectPath, framework),
                    key => Task.Factory.StartNew(
                        () => EvaluateForEditing(
                            ProjectRootElement.Open(key.ProjectPath, ProjectCollection.GlobalProjectCollection, preserveFormatting: null),
                            GetTargetFrameworkGlobalProperties(key.Framework)),
                        CancellationToken.None,
                        TaskCreationOptions.DenyChildAttach,
                        _startedEvaluationScheduler));
            }
        }

        /// <summary>
        /// Unloads the projects evaluated by <see cref="StartEvaluatingForUpdates"/> that weren't used for updates, once their
        /// evaluations complete.
        /// </summary>
        public void UnloadStartedEvaluations()
        {
            if (_startedEvaluations is null)
            {
                return;
            }

            foreach ((string ProjectPath, string Framework) key in _startedEvaluations.Keys)
            {
                if (_startedEvaluations.TryRemove(key, out Task<Project>? evaluation))
                {
#pragma warning disable CA1031 // An evaluation that fails doesn't load a project, and its exception isn't relevant, since it wasn't used.
                    try
                    {
                        Unload(evaluation.GetAwaiter().GetResult());
                    }
                    catch (Exception)
                    {
                    }
#pragma warning restore CA1031
                }
            }
        }

        /// <summary>
        /// Takes the evaluation started by <see cref="StartEvaluatingForUpdates"/> for a project and target framework, waiting for
        /// it to complete.
        /// </summary>
        /// <returns>The evaluated project, or <see langword="null"/> when no evaluation was started, or when it evaluated a
        /// different <paramref name="projectRootElement"/>, since the file was reloaded.</returns>
        private Project? TakeStartedEvaluation(ProjectRootElement projectRootElement, string projectPath, string framework)
        {
            if (_startedEvaluations is null || !_startedEvaluations.TryRemove((projectPath, framework), out Task<Project>? evaluation))
            {
                return null;
            }

            // An exception of the evaluation is thrown as it would be by evaluating the project again.
            Project project = evaluation.GetAwaiter().GetResult();
            if (!ReferenceEquals(project.Xml, projectRootElement))
            {
                Unload(project);
                return null;
            }

            return project;
        }

        /// <summary>Compares project paths as the file system does, and target frameworks ignoring case.</summary>
        private sealed class ProjectFrameworkComparer : IEqualityComparer<(string ProjectPath, string Framework)>
        {
            public static readonly ProjectFrameworkComparer Instance = new();

            private static readonly StringComparer PathComparer = PathUtility.GetStringComparerBasedOnOS();

            public bool Equals((string ProjectPath, string Framework) x, (string ProjectPath, string Framework) y)
                => PathComparer.Equals(x.ProjectPath, y.ProjectPath) && StringComparer.OrdinalIgnoreCase.Equals(x.Framework, y.Framework);

            public int GetHashCode((string ProjectPath, string Framework) obj)
                => HashCode.Combine(PathComparer.GetHashCode(obj.ProjectPath), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Framework));
        }

        /// <summary>
        /// Updates the versions of packages in projects for their target frameworks.
        /// </summary>
        /// <remarks>
        /// <para>The version that applies to each target framework is updated. This allows a package to reference different
        /// versions in different target frameworks, for example via conditional item groups. When the version is specified by an
        /// MSBuild property, the definition of the property that applies to the target framework is updated, and the property
        /// reference is preserved. A version definition that is shared, for example by several packages or projects, keeps the
        /// highest version written to it by this instance. A package version item that is added for several projects or target
        /// frameworks gets the highest of their versions.</para>
        /// <para>For a <see cref="PackageReferenceVersionUpdate"/>, target frameworks that don't reference the package get a new
        /// package reference. A <see cref="CentralPackageVersionUpdate"/> doesn't add a package reference.</para>
        /// <para>Each project is evaluated once for each target framework, concurrently, and the changes are determined from these
        /// evaluations, so the changes don't depend on each other's effects on the evaluations, such as a condition that depends on
        /// a version property that is updated. The changes are made to the text of the files, so only the edited values and the
        /// added elements change, and the files are written concurrently once all changes are determined.</para>
        /// <para>A project whose changes can't be made to the text, for example because a value contains an entity reference or a
        /// file isn't UTF-8 or UTF-16 encoded, is updated by editing the loaded files and saving them after the other projects
        /// are written, as is a virtual project, such as a file-based app.</para>
        /// <para>No file is written when the changes to a project can't be determined, for example because a package reference
        /// that needs to be updated is imported.</para>
        /// <para>The evaluations started by <see cref="StartEvaluatingForUpdates"/> are used instead of evaluating the projects
        /// again, and those that aren't used are unloaded.</para>
        /// </remarks>
        /// <param name="projects">The projects and their package version updates.</param>
        public void UpdatePackageVersions(IReadOnlyList<(string ProjectPath, IReadOnlyList<PackageVersionUpdate> Updates)> projects)
        {
            ArgumentNullException.ThrowIfNull(projects);

            var plans = new ProjectUpdatePlan[projects.Count];
            for (int i = 0; i < projects.Count; i++)
            {
                var (projectPath, updates) = projects[i];
                ArgumentNullException.ThrowIfNull(projectPath);
                ArgumentNullException.ThrowIfNull(updates);

                plans[i] = OpenForUpdates(projectPath, updates);
            }

            try
            {
                RecordUpdates(plans);
            }
            finally
            {
                UnloadStartedEvaluations();
            }

            foreach (ProjectUpdatePlan plan in plans)
            {
                plan.Error?.Throw();
            }

            ApplyTextEdits(plans.Where(plan => !plan.UseXml).ToList());

            foreach (ProjectUpdatePlan plan in plans)
            {
                if (plan.UseXml)
                {
                    UpdatePackageVersionsUsingXml(plan.ProjectPath, plan.Updates);
                }
                else
                {
                    foreach (RecordingProjectEditor editor in plan.Editors)
                    {
                        foreach (string message in editor.Messages)
                        {
                            Logger.LogInformation(message);
                        }
                    }
                }
            }
        }

        private ProjectUpdatePlan OpenForUpdates(string projectPath, IReadOnlyList<PackageVersionUpdate> updates)
        {
            var plan = new ProjectUpdatePlan(projectPath, updates);

            if (VirtualProjectBuilder?.IsValidEntryPointPath(projectPath) == true)
            {
                plan.UseXml = true;
                return plan;
            }

            try
            {
                // The project file is used as it's loaded, with or without its formatting preserved, since its text is edited directly.
                plan.ProjectRootElement = ProjectRootElement.Open(projectPath, ProjectCollection.GlobalProjectCollection, preserveFormatting: null);
            }
            catch (InvalidProjectFileException)
            {
                plan.Error = ExceptionDispatchInfo.Capture(new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.Error_MsBuildUnableToOpenProject, projectPath)));
            }

            return plan;
        }

        /// <summary>
        /// Determines the changes to the projects by evaluating them concurrently, and determines whether each project is updated by
        /// editing the text of its files, by editing the loaded files, or fails.
        /// </summary>
        private void RecordUpdates(ProjectUpdatePlan[] plans)
        {
            bool hasFrameworkUpdates = false;
            foreach (ProjectUpdatePlan plan in plans)
            {
                if (plan.UseXml || plan.Error is not null)
                {
                    continue;
                }

                foreach (string framework in plan.Updates.SelectMany(update => update.Frameworks).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    plan.Frameworks.Add(new FrameworkUpdates(framework));
                    hasFrameworkUpdates = true;
                }
            }

            if (!hasFrameworkUpdates)
            {
                return;
            }

            // Created before the concurrent evaluations, which share it.
            _ = EditingEvaluationContext;

            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };

            Parallel.ForEach(
                plans.SelectMany(plan => plan.Frameworks.Select(updates => (plan, updates))),
                parallelOptions,
                item => RecordFrameworkUpdates(item.plan, item.updates));

            var plansWithUnconditionalAdds = new List<ProjectUpdatePlan>();
            foreach (ProjectUpdatePlan plan in plans)
            {
                if (plan.Frameworks.Count == 0 || plan.Frameworks.Any(updates => updates.Editor.Error is not null))
                {
                    continue;
                }

                for (int i = 0; i < plan.Updates.Count; i++)
                {
                    int frameworksWithoutReferenceCount = plan.Frameworks.Count(updates => updates.Adds.ContainsKey(i));
                    if (frameworksWithoutReferenceCount > 0 && IsUnconditionalAdd((PackageReferenceVersionUpdate)plan.Updates[i], frameworksWithoutReferenceCount))
                    {
                        plan.UnconditionalAdds.Add(i, new RecordingProjectEditor());
                    }
                }

                if (plan.UnconditionalAdds.Count > 0)
                {
                    plansWithUnconditionalAdds.Add(plan);
                }
            }

            Parallel.ForEach(plansWithUnconditionalAdds, parallelOptions, plan => RecordUnconditionalAdds(plan));

            foreach (ProjectUpdatePlan plan in plans)
            {
                if (plan.Frameworks.Count == 0)
                {
                    continue;
                }

                // The changes in the order in which they're made when the loaded files are edited.
                plan.Editors.AddRange(plan.Frameworks.Select(updates => updates.Editor));
                for (int i = 0; i < plan.Updates.Count; i++)
                {
                    if (plan.UnconditionalAdds.TryGetValue(i, out RecordingProjectEditor? unconditionalAdd))
                    {
                        plan.Editors.Add(unconditionalAdd);
                    }
                    else
                    {
                        plan.Editors.AddRange(plan.Frameworks.Select(updates => updates.Adds.GetValueOrDefault(i)).OfType<RecordingProjectEditor>());
                    }
                }

                ExceptionDispatchInfo? error = plan.Editors.Select(editor => editor.Error).FirstOrDefault(e => e is not null);
                if (error?.SourceException is TextEditNotSupportedException)
                {
                    plan.UseXml = true;
                }
                else
                {
                    plan.Error = error;
                }
            }
        }

        private void RecordFrameworkUpdates(ProjectUpdatePlan plan, FrameworkUpdates updates)
        {
            Project? project = null;
#pragma warning disable CA1031 // The exception is rethrown before any file is written, or the project is updated by editing the loaded files.
            try
            {
                project = TakeStartedEvaluation(plan.ProjectRootElement!, plan.ProjectPath, updates.Framework)
                    ?? EvaluateForEditing(plan.ProjectRootElement!, GetTargetFrameworkGlobalProperties(updates.Framework));
                var saveableProject = new SaveableProject { Project = project };

                foreach (int updateIndex in ApplyUpdatesForFramework(updates.Editor, saveableProject, updates.Framework, plan.Updates))
                {
                    // The package reference is added for this target framework, unless no target framework references the package.
                    var add = new RecordingProjectEditor();
                    updates.Adds.Add(updateIndex, add);
                    try
                    {
                        var packageReferenceUpdate = (PackageReferenceVersionUpdate)plan.Updates[updateIndex];
                        AddPackageReference(add, saveableProject, packageReferenceUpdate.LibraryDependency, [], noVersion: false, updates.Framework);
                    }
                    catch (Exception e)
                    {
                        add.Fail(e);
                    }
                }
            }
            catch (Exception e)
            {
                updates.Editor.Fail(e);
            }
#pragma warning restore CA1031
            finally
            {
                Unload(project);
            }
        }

        private void RecordUnconditionalAdds(ProjectUpdatePlan plan)
        {
            Project? project = null;
#pragma warning disable CA1031 // The exception is rethrown before any file is written, or the project is updated by editing the loaded files.
            try
            {
                project = EvaluateForEditing(plan.ProjectRootElement!, globalProperties: null);
                var saveableProject = new SaveableProject { Project = project };

                foreach ((int updateIndex, RecordingProjectEditor add) in plan.UnconditionalAdds)
                {
                    try
                    {
                        var packageReferenceUpdate = (PackageReferenceVersionUpdate)plan.Updates[updateIndex];
                        AddPackageReference(add, saveableProject, packageReferenceUpdate.LibraryDependency, [], noVersion: false);
                    }
                    catch (Exception e)
                    {
                        add.Fail(e);
                    }
                }
            }
            catch (Exception e)
            {
                foreach (RecordingProjectEditor add in plan.UnconditionalAdds.Values)
                {
                    add.Fail(e);
                }
            }
#pragma warning restore CA1031
            finally
            {
                Unload(project);
            }
        }

        private void Unload(Project? project)
        {
            if (project is not null)
            {
                lock (_unloadLock)
                {
                    ProjectCollection.GlobalProjectCollection.UnloadProject(project);
                }
            }
        }

        /// <summary>
        /// Makes the recorded changes of <paramref name="plans"/> to the text of their files, writes the changed files, and
        /// reloads the loaded files from them. A project whose changes can't be made to the text is marked to be updated by
        /// editing the loaded files instead.
        /// </summary>
        private void ApplyTextEdits(List<ProjectUpdatePlan> plans)
        {
            var files = new Dictionary<string, TextFile>(PathUtility.GetStringComparerBasedOnOS());
            var planFiles = new List<TextFile>[plans.Count];

            for (int i = 0; i < plans.Count; i++)
            {
                planFiles[i] = new List<TextFile>();
                foreach (ProjectRootElement projectRootElement in plans[i].Editors.SelectMany(editor => editor.Edits).Select(GetFile).Distinct())
                {
                    if (string.IsNullOrEmpty(projectRootElement.FullPath) || HasUnsavedChanges(projectRootElement))
                    {
                        plans[i].UseXml = true;
                        break;
                    }

                    if (!files.TryGetValue(projectRootElement.FullPath, out TextFile? file))
                    {
                        file = new TextFile(projectRootElement.FullPath);
                        files.Add(file.FullPath, file);
                    }

                    if (!file.RootElements.Contains(projectRootElement))
                    {
                        file.RootElements.Add(projectRootElement);
                    }

                    planFiles[i].Add(file);
                }
            }

            Parallel.ForEach(files.Values, file => file.Load());

            var resolvedEdits = new List<ResolvedEdit>[plans.Count];
            for (int i = 0; i < plans.Count; i++)
            {
                if (!plans[i].UseXml)
                {
                    if (planFiles[i].All(file => file.Document is not null)
                        && TryResolveEdits(plans[i], files, out List<ResolvedEdit>? edits))
                    {
                        resolvedEdits[i] = edits;
                    }
                    else
                    {
                        plans[i].UseXml = true;
                    }
                }
            }

            var versionDefinitionUpdates = _versionDefinitionUpdates.Clone();
            var textEditor = new TextEditor(versionDefinitionUpdates);
            for (int i = 0; i < plans.Count; i++)
            {
                if (!plans[i].UseXml)
                {
                    foreach (ResolvedEdit edit in resolvedEdits[i])
                    {
                        textEditor.Apply(edit);
                    }
                }
            }

            List<(TextFile File, string Text)> changedFiles = files.Values
                .Where(file => file.Document is not null)
                .Select(file => (File: file, Text: file.Document!.ToString()))
                .Where(change => change.Text != change.File.Text)
                .ToList();
            Parallel.ForEach(changedFiles, change => change.File.Save(change.Text));

            foreach ((TextFile file, _) in changedFiles)
            {
                // Later evaluations, including those of restore, use the loaded files, which aren't reloaded automatically.
                var reloaded = new HashSet<ProjectRootElement>();
                foreach (ProjectRootElement projectRootElement in file.RootElements.Append(ProjectRootElement.TryOpen(file.FullPath, ProjectCollection.GlobalProjectCollection)))
                {
                    if (projectRootElement is not null && reloaded.Add(projectRootElement))
                    {
                        ReloadFromDisk(projectRootElement);
                    }
                }
            }

            _versionDefinitionUpdates.ReplaceWith(versionDefinitionUpdates);

            static ProjectRootElement GetFile(RecordedEdit edit)
            {
                return edit switch
                {
                    ValueEdit valueEdit => valueEdit.Element.ContainingProject,
                    AddMetadataEdit addMetadataEdit => addMetadataEdit.Item.ContainingProject,
                    AddItemEdit addItemEdit => addItemEdit.Target.File,
                    _ => throw new ArgumentException($"Unexpected edit type: {edit.GetType()}", nameof(edit)),
                };
            }
        }

        /// <summary>
        /// Finds the text of the elements that the recorded changes of <paramref name="plan"/> edit.
        /// </summary>
        /// <returns><see langword="false"/> if an element isn't found, or its value isn't written as plain text in the file.</returns>
        private static bool TryResolveEdits(ProjectUpdatePlan plan, Dictionary<string, TextFile> files, [NotNullWhen(true)] out List<ResolvedEdit>? resolvedEdits)
        {
            resolvedEdits = new List<ResolvedEdit>();
            foreach (RecordedEdit edit in plan.Editors.SelectMany(editor => editor.Edits))
            {
                ResolvedEdit? resolvedEdit = edit switch
                {
                    ValueEdit valueEdit => ResolveValueEdit(valueEdit, files),
                    AddMetadataEdit addMetadataEdit => ResolveAddMetadataEdit(addMetadataEdit, files),
                    AddItemEdit addItemEdit => ResolveAddItemEdit(addItemEdit, files),
                    _ => null,
                };

                if (resolvedEdit is null)
                {
                    resolvedEdits = null;
                    return false;
                }

                resolvedEdits.Add(resolvedEdit);
            }

            return true;
        }

        private static ResolvedEdit? ResolveValueEdit(ValueEdit edit, Dictionary<string, TextFile> files)
        {
            XmlTextDocument document = files[edit.Element.ContainingProject.FullPath].Document!;

            switch (edit.Element)
            {
                case ProjectPropertyElement propertyElement:
                    return ResolveElementValue(document, propertyElement, propertyElement.Name, propertyElement.Value, edit);

                case ProjectMetadataElement { ExpressedAsAttribute: true, Parent: ProjectItemElement item } metadataElement:
                    XmlTextElement? element = FindElement(document, item, item.ItemType);
                    string? rawValue = element?.GetRawAttributeValue(metadataElement.Name);
                    if (element is null || rawValue is null || rawValue.IndexOfAny(['&', '\t', '\r', '\n']) >= 0 || rawValue != metadataElement.Value)
                    {
                        return null;
                    }

                    return new ResolvedValueEdit(element, metadataElement.Name, metadataElement.Value, edit.Value, edit.TrackingKey);

                case ProjectMetadataElement { ExpressedAsAttribute: false } metadataElement:
                    return ResolveElementValue(document, metadataElement, metadataElement.Name, metadataElement.Value, edit);

                default:
                    return null;
            }

            static ResolvedEdit? ResolveElementValue(XmlTextDocument document, ProjectElement projectElement, string name, string value, ValueEdit edit)
            {
                XmlTextElement? element = FindElement(document, projectElement, name);
                string? rawValue = element?.GetRawTextValue();
                if (element is null
                    || rawValue is null
                    || rawValue.IndexOfAny(['&', '\r', '\n']) >= 0
                    || (rawValue.Length > 0 && XmlTextDocument.IsWhitespace(rawValue))
                    || rawValue != value)
                {
                    return null;
                }

                return new ResolvedValueEdit(element, AttributeName: null, value, edit.Value, edit.TrackingKey);
            }
        }

        private static ResolvedEdit? ResolveAddMetadataEdit(AddMetadataEdit edit, Dictionary<string, TextFile> files)
        {
            XmlTextDocument document = files[edit.Item.ContainingProject.FullPath].Document!;
            XmlTextElement? item = FindElement(document, edit.Item, edit.Item.ItemType);
            return item is null ? null : new ResolvedAddMetadataEdit(document, item, edit.Name, edit.Value);
        }

        private static ResolvedEdit? ResolveAddItemEdit(AddItemEdit edit, Dictionary<string, TextFile> files)
        {
            XmlTextDocument document = files[edit.Target.File.FullPath].Document!;
            XmlTextElement? itemGroup = null;
            if (edit.Target.ItemGroup is not null)
            {
                itemGroup = FindElement(document, edit.Target.ItemGroup, "ItemGroup");
                if (itemGroup is null)
                {
                    return null;
                }
            }
            else if (document.Root.Name != "Project")
            {
                return null;
            }

            return new ResolvedAddItemEdit(document, itemGroup, edit.Target.NewItemGroupCondition, edit.ItemType, edit.Include, edit.Version, edit.Metadata);
        }

        private static XmlTextElement? FindElement(XmlTextDocument document, ProjectElement projectElement, string name)
        {
            XmlTextElement? element = document.FindElement(projectElement.Location.Line, projectElement.Location.Column);
            return element is not null && element.Name == name ? element : null;
        }

        /// <summary>
        /// The changes that a project needs, and how they're made.
        /// </summary>
        private sealed class ProjectUpdatePlan(string projectPath, IReadOnlyList<PackageVersionUpdate> updates)
        {
            public string ProjectPath { get; } = projectPath;

            public IReadOnlyList<PackageVersionUpdate> Updates { get; } = updates;

            public ProjectRootElement? ProjectRootElement { get; set; }

            /// <summary>
            /// Whether the project is updated by editing the loaded files.
            /// </summary>
            public bool UseXml { get; set; }

            /// <summary>
            /// The error that prevents the project from being updated.
            /// </summary>
            public ExceptionDispatchInfo? Error { get; set; }

            /// <summary>
            /// The changes for each target framework, in the order of the target frameworks.
            /// </summary>
            public List<FrameworkUpdates> Frameworks { get; } = new();

            /// <summary>
            /// The unconditional package references added for packages that no target framework references, by update index.
            /// </summary>
            public Dictionary<int, RecordingProjectEditor> UnconditionalAdds { get; } = new();

            /// <summary>
            /// The changes to make, in order.
            /// </summary>
            public List<RecordingProjectEditor> Editors { get; } = new();
        }

        private sealed class FrameworkUpdates(string framework)
        {
            public string Framework { get; } = framework;

            /// <summary>
            /// The changes to the existing package references and versions.
            /// </summary>
            public RecordingProjectEditor Editor { get; } = new();

            /// <summary>
            /// The package references added for this target framework, by update index.
            /// </summary>
            public Dictionary<int, RecordingProjectEditor> Adds { get; } = new();
        }

        /// <summary>
        /// An item group to add an item to: an existing item group, or a new item group with the given condition.
        /// </summary>
        private readonly record struct ItemGroupTarget(ProjectRootElement File, ProjectItemGroupElement? ItemGroup, string? NewItemGroupCondition);

        /// <summary>
        /// Makes the changes that update package versions.
        /// </summary>
        private abstract class ProjectEditor
        {
            /// <summary>
            /// Sets the value of a property definition. When <paramref name="versionDefinitionUpdates"/> isn't
            /// <see langword="null"/>, the value isn't set if a higher version has already been written to the property definition.
            /// </summary>
            public abstract void SetPropertyValue(SaveableProject project, ProjectPropertyElement element, string value, VersionDefinitionUpdates? versionDefinitionUpdates);

            /// <summary>
            /// Sets the value of a metadata element. When <paramref name="versionDefinitionUpdates"/> isn't
            /// <see langword="null"/>, the value isn't set if a higher version has already been written to the metadata element.
            /// </summary>
            public abstract void SetMetadataValue(SaveableProject project, ProjectMetadataElement element, string value, VersionDefinitionUpdates? versionDefinitionUpdates);

            /// <summary>
            /// Sets the metadata of an item, as <see cref="ProjectItem.SetMetadataValue(string, string)"/> does.
            /// </summary>
            public abstract void SetItemMetadataValue(ProjectItem item, string name, string value);

            /// <summary>
            /// Adds an item with an optional <c>Version</c> attribute and metadata elements, as
            /// <see cref="ProjectItemGroupElement.AddItem(string, string)"/> does.
            /// </summary>
            public abstract void AddItem(ItemGroupTarget target, string itemType, string include, string? version, IReadOnlyList<KeyValuePair<string, string>> metadata);

            public abstract void LogInformation(string message);

            /// <summary>
            /// Saves the project file.
            /// </summary>
            public abstract void Save(SaveableProject project);

            /// <summary>
            /// Saves a file of the project.
            /// </summary>
            public abstract void Save(SaveableProject project, ProjectRootElement file);
        }

        /// <summary>
        /// Edits the loaded files and saves them.
        /// </summary>
        private sealed class XmlProjectEditor(ILogger logger) : ProjectEditor
        {
            public static XmlProjectEditor WithoutLogging { get; } = new(NullLogger.Instance);

            public override void SetPropertyValue(SaveableProject project, ProjectPropertyElement element, string value, VersionDefinitionUpdates? versionDefinitionUpdates)
            {
                if (versionDefinitionUpdates is null || versionDefinitionUpdates.TryRecord(element, value))
                {
                    element.Value = value;
                    project.Save(element.ContainingProject);
                }
            }

            public override void SetMetadataValue(SaveableProject project, ProjectMetadataElement element, string value, VersionDefinitionUpdates? versionDefinitionUpdates)
            {
                if (versionDefinitionUpdates is null || versionDefinitionUpdates.TryRecord(element, value))
                {
                    element.Value = value;
                    project.Save(element.ContainingProject);
                }
            }

            public override void SetItemMetadataValue(ProjectItem item, string name, string value)
                => item.SetMetadataValue(name, value);

            public override void AddItem(ItemGroupTarget target, string itemType, string include, string? version, IReadOnlyList<KeyValuePair<string, string>> metadata)
            {
                ProjectItemGroupElement itemGroup = target.ItemGroup ?? CreateItemGroup(target.File, target.NewItemGroupCondition);
                ProjectItemElement item = itemGroup.AddItem(itemType, include);
                if (version is not null)
                {
                    item.AddMetadata(VERSION_TAG, version, expressAsAttribute: true);
                }

                foreach ((string name, string value) in metadata)
                {
                    item.AddMetadata(name, value, expressAsAttribute: false);
                }
            }

            public override void LogInformation(string message) => logger.LogInformation(message);

            public override void Save(SaveableProject project) => project.Save();

            public override void Save(SaveableProject project, ProjectRootElement file) => project.Save(file);
        }

        /// <summary>
        /// Records the changes, which are made to the text of the files later, and the messages.
        /// </summary>
        private sealed class RecordingProjectEditor : ProjectEditor
        {
            public List<RecordedEdit> Edits { get; } = new();

            public List<string> Messages { get; } = new();

            /// <summary>
            /// The error that occurred while the changes were determined.
            /// </summary>
            public ExceptionDispatchInfo? Error { get; private set; }

            public void Fail(Exception exception) => Error ??= ExceptionDispatchInfo.Capture(exception);

            public override void SetPropertyValue(SaveableProject project, ProjectPropertyElement element, string value, VersionDefinitionUpdates? versionDefinitionUpdates)
                => Edits.Add(new ValueEdit(element, value, versionDefinitionUpdates is null ? null : VersionDefinitionUpdates.GetKey(element)));

            public override void SetMetadataValue(SaveableProject project, ProjectMetadataElement element, string value, VersionDefinitionUpdates? versionDefinitionUpdates)
                => Edits.Add(new ValueEdit(element, value, versionDefinitionUpdates is null ? null : VersionDefinitionUpdates.GetKey(element)));

            public override void SetItemMetadataValue(ProjectItem item, string name, string value)
            {
                // ProjectItem.SetMetadataValue splits an item element that produces several items, and fails for imported items.
                if (item.IsImported || RequiresSplitting(item.Xml.Include))
                {
                    throw new TextEditNotSupportedException();
                }

                ProjectMetadata? metadata = item.DirectMetadata.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                if (metadata is null)
                {
                    Edits.Add(new AddMetadataEdit(item.Xml, name, value));
                }
                else if (metadata.IsImported)
                {
                    throw new TextEditNotSupportedException();
                }
                else
                {
                    Edits.Add(new ValueEdit(metadata.Xml, value, TrackingKey: null));
                }
            }

            public override void AddItem(ItemGroupTarget target, string itemType, string include, string? version, IReadOnlyList<KeyValuePair<string, string>> metadata)
                => Edits.Add(new AddItemEdit(target, itemType, include, version, metadata));

            public override void LogInformation(string message) => Messages.Add(message);

            public override void Save(SaveableProject project)
            {
            }

            public override void Save(SaveableProject project, ProjectRootElement file)
            {
            }

            private static bool RequiresSplitting(string include)
                => include.IndexOfAny(['*', '?', ';', '%']) >= 0
                    || include.Contains("$(", StringComparison.Ordinal)
                    || include.Contains("@(", StringComparison.Ordinal);
        }

        /// <summary>
        /// Indicates that a change can't be made to the text of a file, so the project is updated by editing the loaded files.
        /// </summary>
        private sealed class TextEditNotSupportedException : Exception
        {
            public TextEditNotSupportedException()
            {
            }

            public TextEditNotSupportedException(string message) : base(message)
            {
            }

            public TextEditNotSupportedException(string message, Exception innerException) : base(message, innerException)
            {
            }
        }

        private abstract record RecordedEdit;

        /// <summary>
        /// Sets the value of a property definition or metadata element. When the tracking key isn't <see langword="null"/>, it
        /// identifies the version definition whose highest written version is kept.
        /// </summary>
        private sealed record ValueEdit(ProjectElement Element, string Value, (string FilePath, string Name, int Index)? TrackingKey) : RecordedEdit;

        /// <summary>
        /// Adds a metadata element to an item, or sets the value of a metadata element added to it.
        /// </summary>
        private sealed record AddMetadataEdit(ProjectItemElement Item, string Name, string Value) : RecordedEdit;

        private sealed record AddItemEdit(ItemGroupTarget Target, string ItemType, string Include, string? Version, IReadOnlyList<KeyValuePair<string, string>> Metadata) : RecordedEdit;

        private abstract record ResolvedEdit;

        /// <summary>
        /// Sets the value of an attribute, or the content of an element when the attribute name is <see langword="null"/>.
        /// </summary>
        private sealed record ResolvedValueEdit(XmlTextElement Element, string? AttributeName, string OriginalValue, string Value, (string FilePath, string Name, int Index)? TrackingKey) : ResolvedEdit;

        private sealed record ResolvedAddMetadataEdit(XmlTextDocument Document, XmlTextElement Item, string Name, string Value) : ResolvedEdit;

        /// <summary>
        /// Adds an item to an existing item group, or to a new item group with the condition when the item group is <see langword="null"/>.
        /// </summary>
        private sealed record ResolvedAddItemEdit(XmlTextDocument Document, XmlTextElement? ItemGroup, string? Condition, string ItemType, string Include, string? Version, IReadOnlyList<KeyValuePair<string, string>> Metadata) : ResolvedEdit;

        /// <summary>
        /// Makes changes to the text of files the way the corresponding changes to the loaded files are made. Changes to the same
        /// value, metadata, item group or item are combined as if each change saw the earlier changes.
        /// </summary>
        private sealed class TextEditor(VersionDefinitionUpdates versionDefinitionUpdates)
        {
            private readonly HashSet<(XmlTextElement Element, string? AttributeName)> _editedValues = new();
            private readonly Dictionary<(XmlTextElement Item, string Name), XmlTextElement> _addedMetadata = new();
            private readonly Dictionary<(XmlTextDocument Document, string? Condition), XmlTextElement> _addedItemGroups = new();
            private readonly Dictionary<(XmlTextElement ItemGroup, string ItemType, string Include), AddedItem> _addedItems = new();

            public void Apply(ResolvedEdit edit)
            {
                switch (edit)
                {
                    case ResolvedValueEdit valueEdit:
                        SetValue(valueEdit);
                        break;

                    case ResolvedAddMetadataEdit addMetadataEdit:
                        SetMetadata(addMetadataEdit.Document, addMetadataEdit.Item, addMetadataEdit.Name, addMetadataEdit.Value);
                        break;

                    case ResolvedAddItemEdit addItemEdit:
                        AddItem(addItemEdit);
                        break;

                    default:
                        throw new ArgumentException($"Unexpected edit type: {edit.GetType()}", nameof(edit));
                }
            }

            private void SetValue(ResolvedValueEdit edit)
            {
                if (edit.TrackingKey is { } key && !versionDefinitionUpdates.TryRecord(key, edit.Value))
                {
                    return;
                }

                // An unchanged value is left as it's written in the file.
                if (!_editedValues.Contains((edit.Element, edit.AttributeName)) && edit.Value == edit.OriginalValue)
                {
                    return;
                }

                if (edit.AttributeName is null)
                {
                    edit.Element.SetTextValue(edit.Value);
                }
                else
                {
                    edit.Element.SetAttributeValue(edit.AttributeName, edit.Value);
                }

                _editedValues.Add((edit.Element, edit.AttributeName));
            }

            /// <summary>
            /// Sets the value of a metadata element added to <paramref name="item"/>, or adds the metadata element after the last
            /// child element of the item.
            /// </summary>
            private void SetMetadata(XmlTextDocument document, XmlTextElement item, string name, string value)
            {
                var key = (item, name.ToUpperInvariant());
                if (!_addedMetadata.TryGetValue(key, out XmlTextElement? metadata))
                {
                    metadata = XmlTextElement.CreateNew(name);
                    item.InsertChild(metadata, item.ChildElements.LastOrDefault(), document.NewLine);
                    _addedMetadata.Add(key, metadata);
                }

                metadata.SetTextValue(value);
            }

            private void AddItem(ResolvedAddItemEdit edit)
            {
                XmlTextElement itemGroup = edit.ItemGroup ?? GetOrAddItemGroup(edit.Document, edit.Condition);

                var key = (itemGroup, edit.ItemType.ToUpperInvariant(), edit.Include.ToUpperInvariant());
                if (_addedItems.TryGetValue(key, out AddedItem? addedItem))
                {
                    // The item is added once, with the highest version.
                    if (edit.Version is not null && IsHigherVersion(edit.Version, addedItem.Version))
                    {
                        addedItem.Element.SetAttributeValue(VERSION_TAG, edit.Version);
                        addedItem.Version = edit.Version;
                    }
                }
                else
                {
                    var item = XmlTextElement.CreateNew(edit.ItemType);
                    itemGroup.InsertChild(item, GetPrecedingItem(itemGroup, edit.ItemType, edit.Include), edit.Document.NewLine);
                    item.SetAttributeValue("Include", edit.Include);
                    if (edit.Version is not null)
                    {
                        item.SetAttributeValue(VERSION_TAG, edit.Version);
                    }

                    addedItem = new AddedItem(item) { Version = edit.Version };
                    _addedItems.Add(key, addedItem);
                }

                foreach ((string name, string value) in edit.Metadata)
                {
                    SetMetadata(edit.Document, addedItem.Element, name, value);
                }

                static bool IsHigherVersion(string version, string? addedVersion)
                {
                    return addedVersion is null
                        || !NuGetVersion.TryParse(version, out NuGetVersion? newVersion)
                        || !NuGetVersion.TryParse(addedVersion, out NuGetVersion? existingVersion)
                        || newVersion > existingVersion;
                }
            }

            /// <summary>
            /// Gets the item group with <paramref name="condition"/> added to the document, or adds it after the last item group,
            /// or the last property group when there's no item group, or as the last element, as
            /// <see cref="ProjectRootElement.AddItemGroup"/> does.
            /// </summary>
            private XmlTextElement GetOrAddItemGroup(XmlTextDocument document, string? condition)
            {
                if (!_addedItemGroups.TryGetValue((document, condition), out XmlTextElement? itemGroup))
                {
                    List<XmlTextElement> elements = document.Root.ChildElements.ToList();
                    XmlTextElement? previousSibling = elements.LastOrDefault(element => element.Name == "ItemGroup")
                        ?? elements.LastOrDefault(element => element.Name == "PropertyGroup")
                        ?? elements.LastOrDefault();

                    itemGroup = XmlTextElement.CreateNew("ItemGroup");
                    document.Root.InsertChild(itemGroup, previousSibling, document.NewLine);
                    if (condition is not null)
                    {
                        itemGroup.SetAttributeValue("Condition", condition);
                    }

                    _addedItemGroups.Add((document, condition), itemGroup);
                }

                return itemGroup;
            }

            /// <summary>
            /// Gets the item that a new item follows, as <see cref="ProjectItemGroupElement.AddItem(string, string)"/> determines it:
            /// items are ordered by item type, and items of the same type by include, when the existing items are ordered.
            /// </summary>
            private static XmlTextElement? GetPrecedingItem(XmlTextElement itemGroup, string itemType, string include)
            {
                List<XmlTextElement> items = itemGroup.ChildElements.ToList();
                for (int i = 0; i < items.Count; i++)
                {
                    XmlTextElement item = items[i];
                    if (string.Equals(itemType, item.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Compare(include, item.GetRawAttributeValue("Include") ?? string.Empty, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            return i > 0 ? items[i - 1] : null;
                        }

                        continue;
                    }

                    if (string.Compare(itemType, item.Name, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return i > 0 ? items[i - 1] : null;
                    }
                }

                return items.LastOrDefault();
            }

            private sealed class AddedItem(XmlTextElement element)
            {
                public XmlTextElement Element { get; } = element;

                public string? Version { get; set; }
            }
        }

        /// <summary>
        /// The text of a file that's edited, and the loaded files of it.
        /// </summary>
        private sealed class TextFile(string fullPath)
        {
            private static readonly Regex EncodingDeclarationRegex = new(@"^<\?xml[^>]*\bencoding\s*=\s*[""']([^""']*)[""']", RegexOptions.CultureInvariant);

            private Encoding? _encoding;
            private byte[]? _preamble;

            public string FullPath { get; } = fullPath;

            public List<ProjectRootElement> RootElements { get; } = new();

            public string? Text { get; private set; }

            /// <summary>
            /// The document, or <see langword="null"/> when the file can't be edited as text.
            /// </summary>
            public XmlTextDocument? Document { get; private set; }

            /// <summary>
            /// Reads and parses the file. Files that are UTF-8 encoded, or UTF-16 encoded with a byte order mark, are supported.
            /// </summary>
            public void Load()
            {
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(FullPath);
                }
                catch (IOException)
                {
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }

                int preambleLength;
                bool isUtf16;
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                {
                    _encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                    preambleLength = 3;
                    isUtf16 = false;
                }
                else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                {
                    _encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
                    preambleLength = 2;
                    isUtf16 = true;
                }
                else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                {
                    _encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
                    preambleLength = 2;
                    isUtf16 = true;
                }
                else
                {
                    _encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                    preambleLength = 0;
                    isUtf16 = false;
                }

                string text;
                try
                {
                    text = _encoding.GetString(bytes, preambleLength, bytes.Length - preambleLength);
                }
                catch (DecoderFallbackException)
                {
                    return;
                }

                Match encodingDeclaration = EncodingDeclarationRegex.Match(text);
                if (encodingDeclaration.Success)
                {
                    string declaredEncoding = encodingDeclaration.Groups[1].Value;
                    bool isSupported = isUtf16
                        ? declaredEncoding.Equals("utf-16", StringComparison.OrdinalIgnoreCase) || declaredEncoding.Equals("unicode", StringComparison.OrdinalIgnoreCase)
                        : declaredEncoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || declaredEncoding.Equals("utf8", StringComparison.OrdinalIgnoreCase);
                    if (!isSupported)
                    {
                        return;
                    }
                }

                XmlTextDocument document;
                try
                {
                    document = XmlTextDocument.Parse(text);
                }
                catch (FormatException)
                {
                    return;
                }

                if (document.ToString() != text)
                {
                    return;
                }

                _preamble = bytes.AsSpan(0, preambleLength).ToArray();
                Text = text;
                Document = document;
            }

            /// <summary>
            /// Writes the text with the encoding and byte order mark of the file.
            /// </summary>
            public void Save(string text)
            {
                byte[] content = _encoding!.GetBytes(text);
                using var stream = new FileStream(FullPath, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.Write(_preamble);
                stream.Write(content);
            }
        }
    }
}
