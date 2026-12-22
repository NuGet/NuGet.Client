// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;
using NuGet.Common;
using NuGet.LibraryModel;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

namespace NuGet.CommandLine.XPlat
{
    internal partial class MSBuildAPIUtility
    {
        private const string PACKAGE_REFERENCE_TYPE_TAG = "PackageReference";
        private const string PACKAGE_VERSION_TYPE_TAG = "PackageVersion";
        private const string VERSION_TAG = "Version";
        private const string FRAMEWORK_TAG = "TargetFramework";
        private const string FRAMEWORKS_TAG = "TargetFrameworks";
        private const string RESTORE_STYLE_TAG = "RestoreProjectStyle";
        private const string NUGET_STYLE_TAG = "NuGetProjectStyle";
        private const string ASSETS_FILE_PATH_TAG = "ProjectAssetsFile";
        private const string UPDATE_OPERATION = "Update";
        private const string REMOVE_OPERATION = "Remove";
        private const string IncludeAssets = "IncludeAssets";
        private const string PrivateAssets = "PrivateAssets";
        private const string CollectPackageReferences = "CollectPackageReferences";
        private const string CollectCentralPackageVersions = "CollectCentralPackageVersions";

        /// <summary>
        /// The name of the MSBuild property that represents the path to the central package management file, usually Directory.Packages.props.
        /// </summary>
        private const string DirectoryPackagesPropsPathPropertyName = "DirectoryPackagesPropsPath";

        // Matches the exclusion list in NuGet.targets (_FilterRestoreGraphProjectInputItems).
        private static readonly HashSet<string> ExcludedSolutionProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".metaproj",
            ".shproj",
            ".vcxitems",
            ".vdproj",
        };

        public ILogger Logger { get; }

        public IVirtualProjectBuilder VirtualProjectBuilder { get; }

        /// <summary>
        /// Versions written to MSBuild property definitions and version metadata by <see cref="UpdatePackageReference"/> and
        /// <see cref="UpdateCentralPackageVersion"/> using this instance.
        /// </summary>
        private readonly VersionDefinitionUpdates _versionDefinitionUpdates = new();

        /// <summary>
        /// Imported files reloaded with their formatting preserved by <see cref="PreserveFormattingOfImports"/>.
        /// Created on first use, so that constructing this type doesn't load MSBuild.
        /// </summary>
        private HashSet<ProjectRootElement> _formattingPreservedImports;

        /// <summary>
        /// Evaluation context shared by the evaluations of projects opened for editing, so that SDK resolution, file system
        /// lookups and glob expansions are reused across them instead of being repeated for every evaluation.
        /// Editing only changes the content of existing project and props files, which isn't part of the shared state.
        /// Created on first use, so that constructing this type doesn't load MSBuild.
        /// </summary>
        private EvaluationContext _editingEvaluationContext;

        private EvaluationContext EditingEvaluationContext
            => _editingEvaluationContext ??= EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared);

        /// <summary>
        /// Edits the loaded files and saves them, and logs to <see cref="Logger"/>.
        /// Created on first use, so that constructing this type doesn't load MSBuild.
        /// </summary>
        private XmlProjectEditor _xmlEditor;

        private XmlProjectEditor XmlEditor => _xmlEditor ??= new XmlProjectEditor(Logger);

        public MSBuildAPIUtility(ILogger logger, IVirtualProjectBuilder virtualProjectBuilder)
        {
            Logger = logger ?? throw new ArgumentNullException(nameof(logger));
            VirtualProjectBuilder = virtualProjectBuilder;
        }

        /// <summary>
        /// Opens an MSBuild.Evaluation.Project type from a csproj file.
        /// </summary>
        /// <param name="projectCSProjPath">CSProj file which needs to be evaluated</param>
        /// <param name="loadSettings">
        /// Evaluation settings. Read-only callers should pass <see cref="ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition"/>;
        /// the default also expands false-conditioned items (such as the SDK's default <c>**/*</c> globs) for <see cref="Project.ItemsIgnoringCondition"/>.
        /// </param>
        internal SaveableProject GetProject(string projectCSProjPath, ProjectLoadSettings loadSettings = ProjectLoadSettings.Default)
        {
            var (projectRootElement, isVirtual) = TryOpenProjectRootElement(projectCSProjPath);
            if (projectRootElement is null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.Error_MsBuildUnableToOpenProject, projectCSProjPath));
            }
            var project = new Project(projectRootElement, globalProperties: null, toolsVersion: null, ProjectCollection.GlobalProjectCollection, loadSettings);
            return new SaveableProject { Project = project, VirtualProject = isVirtual ? (projectCSProjPath, VirtualProjectBuilder) : null };
        }

        /// <summary>
        /// Opens an MSBuild.Evaluation.Project type from a csproj file with the given global properties, for editing the
        /// project or the files it imports. The formatting of the files is preserved when they are saved.
        /// </summary>
        /// <param name="projectCSProjPath">CSProj file which needs to be evaluated</param>
        /// <param name="globalProperties">Global properties that should be used to evaluate the project while opening.</param>
        private SaveableProject GetProject(string projectCSProjPath, IDictionary<string, string> globalProperties)
        {
            var (projectRootElement, isVirtual) = TryOpenProjectRootElement(projectCSProjPath);
            if (projectRootElement is null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.Error_MsBuildUnableToOpenProject, projectCSProjPath));
            }
            var project = EvaluateForEditing(projectRootElement, globalProperties);
            PreserveFormattingOfImports(project);
            return new SaveableProject { Project = project, VirtualProject = isVirtual ? (projectCSProjPath, VirtualProjectBuilder) : null };
        }

        /// <summary>
        /// Evaluates a project for editing it or the files it imports.
        /// </summary>
        private Project EvaluateForEditing(ProjectRootElement projectRootElement, IDictionary<string, string> globalProperties)
        {
            return Project.FromProjectRootElement(projectRootElement, new ProjectOptions
            {
                GlobalProperties = globalProperties,
                ProjectCollection = ProjectCollection.GlobalProjectCollection,
                EvaluationContext = EditingEvaluationContext,
                // Editing only looks at items whose conditions are true, so false-conditioned items, such as disabled globs, aren't expanded.
                LoadSettings = ProjectLoadSettings.DoNotEvaluateElementsWithFalseCondition,
            });
        }

        private static Dictionary<string, string> GetTargetFrameworkGlobalProperties(string targetFramework)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "TargetFramework", targetFramework } };
        }

        /// <summary>
        /// Reloads the user-editable files imported by <paramref name="project"/> with their formatting preserved, and
        /// re-evaluates the project when any file is reloaded.
        /// </summary>
        /// <remarks>
        /// The project file itself is opened with its formatting preserved, but evaluation loads imported files, such as
        /// <c>Directory.Packages.props</c>, without preserving their formatting, so saving changes to them would remove blank
        /// lines and reformat the files. The project root element cache reuses the reloaded files for later evaluations as
        /// long as they're referenced, so they're kept in <see cref="_formattingPreservedImports"/>.
        /// This must be called before any element of the imported files is looked up, since reloading replaces the elements.
        /// </remarks>
        private void PreserveFormattingOfImports(Project project)
        {
            List<ProjectRootElement> importsToReload = GetImportsToReloadWithFormattingPreserved(project, project.Imports.Select(import => import.ImportedProject).Distinct());
            if (importsToReload.Count == 0)
            {
                return;
            }

            foreach (ProjectRootElement importedProject in importsToReload)
            {
                ReloadWithFormattingPreserved(importedProject);
            }

            project.MarkDirty();
            project.ReevaluateIfNecessary(EditingEvaluationContext);
        }

        /// <summary>
        /// Gets the user-editable files of <paramref name="imports"/> that are loaded without their formatting preserved, and that
        /// can be reloaded from disk.
        /// </summary>
        private static List<ProjectRootElement> GetImportsToReloadWithFormattingPreserved(Project project, IEnumerable<ProjectRootElement> imports)
        {
            return imports
                .Where(importedProject => !importedProject.PreserveFormatting
                    && !HasUnsavedChanges(importedProject)
                    && IsUserEditableFile(project, importedProject)
                    && File.Exists(importedProject.FullPath))
                .ToList();
        }

        private void ReloadWithFormattingPreserved(ProjectRootElement importedProject)
        {
            ReloadFromDisk(importedProject, preserveFormatting: true);
            (_formattingPreservedImports ??= new()).Add(importedProject);
        }

        /// <summary>
        /// The versions of project root elements right after <see cref="ReloadFromDisk"/> reloaded them, which have the content of
        /// their files even though MSBuild considers them changed.
        /// </summary>
        private static readonly ConditionalWeakTable<ProjectRootElement, StrongBox<int>> s_versionsReloadedFromDisk = new();

        /// <summary>
        /// Reloads a project root element from its file, discarding any changes that haven't been saved.
        /// </summary>
        private static void ReloadFromDisk(ProjectRootElement projectRootElement, bool? preserveFormatting = null)
        {
            projectRootElement.Reload(throwIfUnsavedChanges: false, preserveFormatting);
            s_versionsReloadedFromDisk.AddOrUpdate(projectRootElement, new StrongBox<int>(projectRootElement.Version));
        }

        /// <summary>
        /// Whether a project root element has changes that aren't saved to its file. Unlike
        /// <see cref="ProjectRootElement.HasUnsavedChanges"/>, this is false right after <see cref="ReloadFromDisk"/> reloads it.
        /// </summary>
        private static bool HasUnsavedChanges(ProjectRootElement projectRootElement)
        {
            return projectRootElement.HasUnsavedChanges
                && !(s_versionsReloadedFromDisk.TryGetValue(projectRootElement, out StrongBox<int> version) && version.Value == projectRootElement.Version);
        }

        private static bool IsCentralPackageManagementEnabled(Project project)
        {
            return StringComparer.OrdinalIgnoreCase.Equals(
                project.GetPropertyValue("ManagePackageVersionsCentrally"),
                "true");
        }

        internal static IEnumerable<string> GetProjectsFromSolution(string solutionPath)
        {
            var sln = SolutionFile.Parse(solutionPath);

            if (XPlatUtility.IsSolutionFile(solutionPath))
            {
                return sln.ProjectsInOrder
                    .Where(p => p.ProjectType != SolutionProjectType.SolutionFolder && IsRestorableProject(p.AbsolutePath))
                    .Select(p => p.AbsolutePath);
            }

            MethodInfo projectShouldBuildMethod = typeof(SolutionFile).GetMethod("ProjectShouldBuild", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            Func<string, bool> projectShouldBuild = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), sln, projectShouldBuildMethod);

            List<string> projects = new List<string>();
            foreach (var project in sln.ProjectsInOrder)
            {
                if (project.ProjectType != SolutionProjectType.SolutionFolder
                    && projectShouldBuild(project.RelativePath)
                    && IsRestorableProject(project.AbsolutePath))
                {
                    projects.Add(project.AbsolutePath);
                }
            }

            return projects;
        }

        private static bool IsRestorableProject(string projectPath)
        {
            string extension = Path.GetExtension(projectPath);
            return !string.IsNullOrEmpty(extension) && !ExcludedSolutionProjectExtensions.Contains(extension);
        }

        /// <summary>
        /// Get the list of project paths from the input 'path' argument. Path must be a directory, solution file or project file.
        /// </summary>
        /// <returns>List of project paths. Returns null if path was a directory with none or multiple project/solution files.</returns>
        /// <exception cref="ArgumentException">Throws an exception if the directory has none or multiple project/solution files.</exception>
        internal IEnumerable<string> GetListOfProjectsFromPathArgument(string path)
        {
            string fullPath = Path.GetFullPath(path);

            if (VirtualProjectBuilder?.IsValidEntryPointPath(fullPath) == true)
            {
                return [fullPath];
            }

            string projectOrSolutionFile;

            // the path points to a directory
            if (Directory.Exists(fullPath))
            {
                projectOrSolutionFile = XPlatUtility.GetProjectOrSolutionFileFromDirectory(fullPath);
            }
            // the path points to a project or solution file
            else if (XPlatUtility.IsSolutionFile(fullPath) || XPlatUtility.IsProjectFile(fullPath))
            {
                projectOrSolutionFile = fullPath;
            }
            else
            {
                throw new ArgumentException(
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.Error_PathIsMissingOrInvalid,
                        path));
            }

            return XPlatUtility.IsSolutionFile(projectOrSolutionFile)
                        ? GetProjectsFromSolution(projectOrSolutionFile).Where(File.Exists)
                        : [projectOrSolutionFile];
        }

        /// <summary>
        /// Remove all package references to the project.
        /// </summary>
        /// <param name="projectPath">Path to the csproj file of the project.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be removed.</param>
        public int RemovePackageReference(string projectPath, LibraryDependency libraryDependency)
        {
            var project = GetProject(projectPath);

            var existingPackageReferences = project.Project.ItemsIgnoringCondition
                .Where(item => item.ItemType.Equals(PACKAGE_REFERENCE_TYPE_TAG, StringComparison.OrdinalIgnoreCase) &&
                               item.EvaluatedInclude.Equals(libraryDependency.Name, StringComparison.OrdinalIgnoreCase));

            if (existingPackageReferences.Any())
            {
                // We validate that the operation does not remove any imported items
                // If it does then we throw a user friendly exception without making any changes
                ValidateNoImportedItemsAreUpdated(existingPackageReferences, libraryDependency, REMOVE_OPERATION);

                project.Project.RemoveItems(existingPackageReferences);
                project.Save();
                ProjectCollection.GlobalProjectCollection.UnloadProject(project.Project);

                return 0;
            }
            else
            {
                Logger.LogError(string.Format(CultureInfo.CurrentCulture,
                    Strings.Error_UpdatePkgNoSuchPackage,
                    project.Project.FullPath,
                    libraryDependency.Name,
                    REMOVE_OPERATION));
                ProjectCollection.GlobalProjectCollection.UnloadProject(project.Project);

                return 1;
            }
        }

        /// <summary>
        /// Check if the project files format are correct for CPM
        /// </summary>
        /// <param name="packageReferenceArgs">Arguments used in the command</param>
        /// <param name="packageSpec"></param>
        /// <returns></returns>
        public bool AreCentralVersionRequirementsSatisfied(PackageReferenceArgs packageReferenceArgs, PackageSpec packageSpec)
        {
            var project = GetProject(packageReferenceArgs.ProjectPath).Project;
            string directoryPackagesPropsPath = project.GetPropertyValue(DirectoryPackagesPropsPathPropertyName);

            // Get VersionOverride if it exisits in the package reference.
            IEnumerable<LibraryDependency> dependenciesWithVersionOverride = null;

            if (packageSpec.RestoreMetadata.CentralPackageVersionOverrideDisabled)
            {
                dependenciesWithVersionOverride = packageSpec.TargetFrameworks.SelectMany(tfm => tfm.Dependencies.Where(d => !d.AutoReferenced && d.VersionOverride != null));
                // Emit a error if VersionOverride was specified for a package reference but that functionality is disabled
                foreach (var item in dependenciesWithVersionOverride)
                {
                    packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageVersions_VersionOverrideDisabled, string.Join(";", dependenciesWithVersionOverride.Select(d => d.Name))));
                    return false;
                }
            }

            // The dependencies should not have versions explicitly defined if cpvm is enabled.
            IEnumerable<LibraryDependency> dependenciesWithDefinedVersion = packageSpec.TargetFrameworks.SelectMany(tfm => tfm.Dependencies.Where(d => !d.VersionCentrallyManaged && !d.AutoReferenced && d.VersionOverride == null));
            if (dependenciesWithDefinedVersion.Any())
            {
                packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageVersions_VersionsNotAllowed, string.Join(";", dependenciesWithDefinedVersion.Select(d => d.Name))));
                return false;
            }
            IEnumerable<LibraryDependency> autoReferencedAndDefinedInCentralFile = packageSpec.TargetFrameworks.SelectMany(tfm => tfm.Dependencies.Where(d => d.AutoReferenced && tfm.CentralPackageVersions.ContainsKey(d.Name)));
            if (autoReferencedAndDefinedInCentralFile.Any())
            {
                packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageVersions_AutoreferencedReferencesNotAllowed, string.Join(";", autoReferencedAndDefinedInCentralFile.Select(d => d.Name))));
                return false;
            }
            IEnumerable<LibraryDependency> packageReferencedDependenciesWithoutCentralVersionDefined = packageSpec.TargetFrameworks.SelectMany(tfm => tfm.Dependencies.Where(d => d.LibraryRange.VersionRange == null));
            if (packageReferencedDependenciesWithoutCentralVersionDefined.Any())
            {
                packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageVersions_MissingPackageVersion, string.Join(";", packageReferencedDependenciesWithoutCentralVersionDefined.Select(d => d.Name))));
                return false;
            }

            if (!packageSpec.RestoreMetadata.CentralPackageFloatingVersionsEnabled)
            {
                var floatingVersionDependencies = packageSpec.TargetFrameworks.SelectMany(tfm => tfm.CentralPackageVersions.Values).Where(cpv => cpv.VersionRange.IsFloating);
                if (floatingVersionDependencies.Any())
                {
                    packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageVersions_FloatingVersionsAreNotAllowed));
                    return false;
                }
            }

            // PackageVersion should not be defined outside the project file.
            var packageVersions = project.Items.Where(item => item.ItemType == PACKAGE_VERSION_TYPE_TAG && item.EvaluatedInclude.Equals(packageReferenceArgs.PackageId) && !item.Xml.ContainingProject.FullPath.Equals(directoryPackagesPropsPath));
            if (packageVersions.Any())
            {
                packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_AddPkg_CentralPackageVersions_PackageVersion_WrongLocation, packageReferenceArgs.PackageId));
                return false;
            }

            // PackageReference should not be defined in Directory.Packages.props
            var packageReferenceOutsideProjectFile = project.Items.Where(item => item.ItemType == PACKAGE_REFERENCE_TYPE_TAG && item.Xml.ContainingProject.FullPath.Equals(directoryPackagesPropsPath));
            if (packageReferenceOutsideProjectFile.Any())
            {
                packageReferenceArgs.Logger.LogError(string.Format(CultureInfo.CurrentCulture, Strings.Error_AddPkg_CentralPackageVersions_PackageReference_WrongLocation, packageReferenceArgs.PackageId));
                return false;
            }

            ProjectItem packageReference = project.Items.LastOrDefault(item => item.ItemType == PACKAGE_REFERENCE_TYPE_TAG && item.EvaluatedInclude.Equals(packageReferenceArgs.PackageId));
            ProjectItem packageVersionInProps = packageVersions.LastOrDefault();
            var versionOverride = dependenciesWithVersionOverride?.FirstOrDefault(d => d.Name.Equals(packageReferenceArgs.PackageId));

            // If package reference exists and the user defined a VersionOverride or PackageVersions but didn't specified a version, no-op
            if (packageReference != null && (versionOverride != null || packageVersionInProps != null) && packageReferenceArgs.NoVersion)
            {
                return false;
            }

            ProjectCollection.GlobalProjectCollection.UnloadProject(project);
            return true;
        }

        /// <summary>
        /// Add an unconditional package reference to the project.
        /// </summary>
        /// <param name="projectPath">Path to the csproj file of the project.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        /// <param name="noVersion">If a version is passed in as a CLI argument.</param>
        public void AddPackageReference(string projectPath, LibraryDependency libraryDependency, bool noVersion)
        {
            var project = GetProject(projectPath);
            PreserveFormattingOfImports(project.Project);

            // Here we get package references for any framework.
            // If the project has a conditional reference, then an unconditional reference is not added.

            var existingPackageReferences = GetPackageReferencesForAllFrameworks(project, libraryDependency);
            AddPackageReference(XmlEditor, project, libraryDependency, existingPackageReferences, noVersion);
            ProjectCollection.GlobalProjectCollection.UnloadProject(project.Project);
        }

        /// <summary>
        /// Add conditional package reference to the project per target framework.
        /// </summary>
        /// <param name="projectPath">Path to the csproj file of the project.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        /// <param name="frameworks">Target Frameworks for which the package reference should be added.</param>
        /// <param name="noVersion">If a version is passed in as a CLI argument.</param>
        public void AddPackageReferencePerTFM(string projectPath, LibraryDependency libraryDependency,
            IEnumerable<string> frameworks, bool noVersion)
        {
            foreach (var framework in frameworks)
            {
                var globalProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { { "TargetFramework", framework } };
                var project = GetProject(projectPath, globalProperties);
                var existingPackageReferences = GetPackageReferences(project.Project, libraryDependency);
                AddPackageReference(XmlEditor, project, libraryDependency, existingPackageReferences, noVersion, framework);
                ProjectCollection.GlobalProjectCollection.UnloadProject(project.Project);
            }
        }

        /// <summary>
        /// Updates the versions of packages in a project for their target frameworks.
        /// See <see cref="UpdatePackageVersions(IReadOnlyList{ValueTuple{string, IReadOnlyList{PackageVersionUpdate}}})"/> for details.
        /// </summary>
        /// <param name="projectPath">Path to the project file.</param>
        /// <param name="updates">The package version updates.</param>
        public void UpdatePackageVersions(string projectPath, IReadOnlyList<PackageVersionUpdate> updates)
        {
            ArgumentNullException.ThrowIfNull(projectPath);
            ArgumentNullException.ThrowIfNull(updates);

            UpdatePackageVersions([(projectPath, updates)]);
        }

        /// <summary>
        /// Updates the versions of packages in a project by editing the loaded files and saving them. The project is evaluated
        /// once for each target framework, and all updates for that target framework are made to that evaluation, which is saved
        /// before the project is evaluated for the next target framework. Target frameworks that don't reference a package get a
        /// new package reference after all target frameworks are updated.
        /// </summary>
        internal void UpdatePackageVersionsUsingXml(string projectPath, IReadOnlyList<PackageVersionUpdate> updates)
        {
            var frameworksWithoutReference = new List<string>[updates.Count];
            var frameworks = updates.SelectMany(update => update.Frameworks).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var framework in frameworks)
            {
                var project = GetProject(projectPath, GetTargetFrameworkGlobalProperties(framework));
                try
                {
                    foreach (int updateIndex in ApplyUpdatesForFramework(XmlEditor, project, framework, updates))
                    {
                        (frameworksWithoutReference[updateIndex] ??= new List<string>()).Add(framework);
                    }
                }
                finally
                {
                    ProjectCollection.GlobalProjectCollection.UnloadProject(project.Project);
                }
            }

            for (int i = 0; i < updates.Count; i++)
            {
                if (frameworksWithoutReference[i] is not { } frameworksToAdd)
                {
                    continue;
                }

                var packageReferenceUpdate = (PackageReferenceVersionUpdate)updates[i];
                if (IsUnconditionalAdd(packageReferenceUpdate, frameworksToAdd.Count))
                {
                    AddPackageReference(projectPath, packageReferenceUpdate.LibraryDependency, noVersion: false);
                }
                else
                {
                    AddPackageReferencePerTFM(projectPath, packageReferenceUpdate.LibraryDependency, frameworksToAdd, noVersion: false);
                }
            }
        }

        /// <summary>
        /// Whether a package that isn't referenced by <paramref name="frameworksWithoutReferenceCount"/> target frameworks gets an
        /// unconditional package reference rather than package references for each of those target frameworks.
        /// </summary>
        private static bool IsUnconditionalAdd(PackageReferenceVersionUpdate update, int frameworksWithoutReferenceCount)
            => update.IsAllFrameworks && frameworksWithoutReferenceCount == update.Frameworks.Count;

        /// <summary>
        /// Makes the updates that apply to <paramref name="framework"/> to an evaluation of the project for that target framework.
        /// Package references aren't added.
        /// </summary>
        /// <returns>The indices of the <see cref="PackageReferenceVersionUpdate"/>s of <paramref name="updates"/> whose package
        /// isn't referenced for <paramref name="framework"/>.</returns>
        private List<int> ApplyUpdatesForFramework(ProjectEditor editor, SaveableProject project, string framework, IReadOnlyList<PackageVersionUpdate> updates)
        {
            var updatesWithoutReference = new List<int>();

            for (int i = 0; i < updates.Count; i++)
            {
                if (!updates[i].Frameworks.Contains(framework, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                switch (updates[i])
                {
                    case PackageReferenceVersionUpdate packageReferenceUpdate:
                        var existingPackageReferences = GetPackageReferences(project.Project, packageReferenceUpdate.LibraryDependency).ToList();
                        if (existingPackageReferences.Count == 0)
                        {
                            updatesWithoutReference.Add(i);
                        }
                        else
                        {
                            AddPackageReference(editor, project, packageReferenceUpdate.LibraryDependency, existingPackageReferences, noVersion: false, framework, _versionDefinitionUpdates);
                        }
                        break;

                    case CentralPackageVersionUpdate centralPackageVersionUpdate:
                        ProjectItem packageVersionItem = project.Project.Items.LastOrDefault(item => item.ItemType == PACKAGE_VERSION_TYPE_TAG && item.EvaluatedInclude.Equals(centralPackageVersionUpdate.PackageId, StringComparison.OrdinalIgnoreCase));
                        if (packageVersionItem is not null)
                        {
                            VersionRange newVersion = centralPackageVersionUpdate.NewVersion;
                            UpdatePackageVersion(editor, project, packageVersionItem, newVersion.OriginalString ?? newVersion.MinVersion.ToString(), _versionDefinitionUpdates);
                        }
                        break;

                    default:
                        throw new ArgumentException($"Unexpected update type: {updates[i].GetType()}", nameof(updates));
                }
            }

            return updatesWithoutReference;
        }

        /// <summary>
        /// Updates the version of a package reference for the given target frameworks.
        /// See <see cref="UpdatePackageVersions(IReadOnlyList{ValueTuple{string, IReadOnlyList{PackageVersionUpdate}}})"/> for details.
        /// </summary>
        /// <param name="projectPath">Path to the project file.</param>
        /// <param name="libraryDependency">Package dependency with the new version.</param>
        /// <param name="frameworks">Target framework aliases for which the package reference should be updated.</param>
        /// <param name="isAllFrameworks">Whether <paramref name="frameworks"/> contains all target frameworks of the project.
        /// When none of the target frameworks reference the package, an unconditional package reference is added in this case.</param>
        public void UpdatePackageReference(string projectPath, LibraryDependency libraryDependency, IReadOnlyList<string> frameworks, bool isAllFrameworks)
        {
            ArgumentNullException.ThrowIfNull(libraryDependency);
            ArgumentNullException.ThrowIfNull(frameworks);

            UpdatePackageVersions(projectPath, [new PackageReferenceVersionUpdate(libraryDependency, frameworks, isAllFrameworks)]);
        }

        /// <summary>
        /// Updates the version of the <c>PackageVersion</c> item that provides the central package version of a package for the
        /// given target frameworks of a project that uses central package management. No package reference is added, so this
        /// updates the version that a project that doesn't reference the package pins transitively.
        /// See <see cref="UpdatePackageVersions(IReadOnlyList{ValueTuple{string, IReadOnlyList{PackageVersionUpdate}}})"/> for details.
        /// </summary>
        /// <param name="projectPath">Path to the project file.</param>
        /// <param name="packageId">The package ID.</param>
        /// <param name="newVersion">The new version.</param>
        /// <param name="frameworks">Target framework aliases for which the central package version should be updated.</param>
        public void UpdateCentralPackageVersion(string projectPath, string packageId, VersionRange newVersion, IReadOnlyList<string> frameworks)
        {
            ArgumentNullException.ThrowIfNull(packageId);
            ArgumentNullException.ThrowIfNull(newVersion);
            ArgumentNullException.ThrowIfNull(frameworks);

            UpdatePackageVersions(projectPath, [new CentralPackageVersionUpdate(packageId, newVersion, frameworks)]);
        }

        /// <summary>
        /// Add package version/package reference to the solution/project based on if the project has been onboarded to CPM or not.
        /// </summary>
        /// <param name="editor">Makes the changes to the files.</param>
        /// <param name="project">Project that needs to be modified.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        /// <param name="existingPackageReferences">Package references that already exist in the project.</param>
        /// <param name="noVersion">If a version is passed in as a CLI argument.</param>
        /// <param name="framework">Target Framework for which the package reference should be added.</param>
        /// <param name="versionDefinitionUpdates">When not null and the existing version is specified by an MSBuild property, the property definition is updated instead of the property reference being replaced. Tracks the versions written to property definitions.</param>
        private static void AddPackageReference(ProjectEditor editor,
            SaveableProject project,
            LibraryDependency libraryDependency,
            IEnumerable<ProjectItem> existingPackageReferences,
            bool noVersion,
            string framework = null,
            VersionDefinitionUpdates versionDefinitionUpdates = null)
        {
            // Determine CPM status from the loaded project so callers don't need to check separately.
            bool isCentralPackageManagementEnabled = IsCentralPackageManagementEnabled(project.Project);

            // Add packageReference to the project file only if it does not exist.
            if (!isCentralPackageManagementEnabled)
            {
                if (!existingPackageReferences.Any())
                {
                    //Modify the project file.
                    AddPackageReferenceIntoItemGroup(editor, GetItemGroupTarget(framework, project.Project), libraryDependency);
                }
                else
                {
                    // If the package already has a reference then try to update the reference.
                    UpdatePackageReferenceItems(editor, project, existingPackageReferences, libraryDependency, versionDefinitionUpdates);
                }
            }
            else
            {
                // Get package version and VersionOverride if it already exists in the props file. Returns null if there is no matching package version.
                ProjectItem packageReferenceInProps = project.Project.Items.LastOrDefault(i => i.ItemType == PACKAGE_REFERENCE_TYPE_TAG && i.EvaluatedInclude.Equals(libraryDependency.Name, StringComparison.OrdinalIgnoreCase));
                var versionOverrideExists = packageReferenceInProps?.Metadata.FirstOrDefault(i => i.Name.Equals("VersionOverride") && !string.IsNullOrWhiteSpace(i.EvaluatedValue));

                if (!existingPackageReferences.Any())
                {
                    //Add <PackageReference/> to the project file.
                    AddPackageReferenceIntoItemGroupCPM(editor, project.Project, GetItemGroupTarget(framework, project.Project), libraryDependency);
                }

                if (versionOverrideExists != null)
                {
                    // Update if VersionOverride instead of Directory.Packages.props file
                    string packageVersion = libraryDependency.LibraryRange.VersionRange.OriginalString;
                    UpdateVersionOverride(editor, project, packageReferenceInProps, packageVersion, versionDefinitionUpdates);
                }
                else
                {
                    // Get package version if it already exists in the props file. Returns null if there is no matching package version.
                    ProjectItem packageVersionInProps = project.Project.Items.LastOrDefault(i => i.ItemType == PACKAGE_VERSION_TYPE_TAG && i.EvaluatedInclude.Equals(libraryDependency.Name, StringComparison.OrdinalIgnoreCase));

                    // If no <PackageVersion /> exists in the Directory.Packages.props file.
                    if (packageVersionInProps == null)
                    {
                        // Modifying the props file if project is onboarded to CPM.
                        AddPackageVersionIntoItemGroupCPM(editor, project, libraryDependency);
                    }
                    else
                    {
                        // Modify the Directory.Packages.props file with the version that is passed in.
                        if (!noVersion)
                        {
                            string packageVersion = libraryDependency.LibraryRange.VersionRange.OriginalString;
                            UpdatePackageVersion(editor, project, packageVersionInProps, packageVersion, versionDefinitionUpdates);
                        }

                    }
                }
            }

            editor.Save(project);

            static ItemGroupTarget GetItemGroupTarget(string targetFrameworkAlias, Project project)
            {
                // Getting all the item groups in a given project
                var itemGroups = GetItemGroups(project);
                string condition = targetFrameworkAlias is null ? null : GetTargetFrameworkCondition(targetFrameworkAlias);
                return new ItemGroupTarget(project.Xml, GetItemGroup(itemGroups, PACKAGE_REFERENCE_TYPE_TAG, condition), condition);
            }
        }

        /// <summary>
        /// Add package name and version using PackageVersion tag for projects onboarded to CPM.
        /// </summary>
        /// <param name="editor">Makes the changes to the files.</param>
        /// <param name="project">Project that needs to be modified.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        private static void AddPackageVersionIntoItemGroupCPM(ProjectEditor editor, SaveableProject project, LibraryDependency libraryDependency)
        {
            // If onboarded to CPM get the directoryBuildPropsRootElement.
            ProjectRootElement directoryBuildPropsRootElement = GetDirectoryBuildPropsRootElement(project.Project);

            // Get the ItemGroup to add a PackageVersion to, or add a new one.
            var propsItemGroup = GetItemGroup(directoryBuildPropsRootElement.ItemGroups, PACKAGE_VERSION_TYPE_TAG, condition: null);
            AddPackageVersionIntoPropsItemGroup(editor, new ItemGroupTarget(directoryBuildPropsRootElement, propsItemGroup, NewItemGroupCondition: null), libraryDependency);

            // Save the updated props file.
            Debug.Assert(directoryBuildPropsRootElement.ContainingProject.FullPath != project.Project.FullPath);
            editor.Save(project, directoryBuildPropsRootElement);
        }

        /// <summary>
        /// Get the Directory build props root element for projects onboarded to CPM.
        /// </summary>
        /// <param name="project">Project that needs to be modified.</param>
        /// <returns>The directory build props root element.</returns>
        internal static ProjectRootElement GetDirectoryBuildPropsRootElement(Project project)
        {
            // Get the Directory.Packages.props path.
            string directoryPackagesPropsPath = project.GetPropertyValue(DirectoryPackagesPropsPathPropertyName);
            ProjectRootElement directoryBuildPropsRootElement = project.Imports.FirstOrDefault(i => i.ImportedProject.FullPath.Equals(directoryPackagesPropsPath, PathUtility.GetStringComparisonBasedOnOS())).ImportedProject;
            return directoryBuildPropsRootElement;
        }

        /// <summary>
        /// Add package name and version into the props file.
        /// Only version metadata belongs on PackageVersion items; asset metadata (PrivateAssets, IncludeAssets)
        /// belongs on the PackageReference item in the project file.
        /// </summary>
        /// <param name="itemGroup">Item group that needs to be modified in the props file.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        internal void AddPackageVersionIntoPropsItemGroup(ProjectItemGroupElement itemGroup,
            LibraryDependency libraryDependency)
        {
            AddPackageVersionIntoPropsItemGroup(XmlEditor, new ItemGroupTarget(itemGroup.ContainingProject, itemGroup, NewItemGroupCondition: null), libraryDependency);
        }

        private static void AddPackageVersionIntoPropsItemGroup(ProjectEditor editor, ItemGroupTarget target, LibraryDependency libraryDependency)
        {
            string packageVersion = GetVersionString(libraryDependency);
            editor.AddItem(target, PACKAGE_VERSION_TYPE_TAG, libraryDependency.Name, packageVersion, []);
            editor.LogInformation(string.Format(CultureInfo.CurrentCulture, Strings.Info_AddPkgAdded, libraryDependency.Name, packageVersion, target.File.FullPath));
        }

        /// <summary>
        /// Add package name and version into item group.
        /// </summary>
        /// <param name="editor">Makes the changes to the files.</param>
        /// <param name="target">Item group to add to.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        private static void AddPackageReferenceIntoItemGroup(ProjectEditor editor, ItemGroupTarget target, LibraryDependency libraryDependency)
        {
            // Add both package reference information and version metadata using the PACKAGE_REFERENCE_TYPE_TAG.
            string packageVersion = GetVersionString(libraryDependency);
            editor.AddItem(target, PACKAGE_REFERENCE_TYPE_TAG, libraryDependency.Name, packageVersion, GetExtraMetadata(libraryDependency));
            editor.LogInformation(string.Format(CultureInfo.CurrentCulture, Strings.Info_AddPkgAdded, libraryDependency.Name, packageVersion, target.File.FullPath));
        }

        /// <summary>
        /// Add only the package name into the project file for projects onboarded to CPM.
        /// </summary>
        /// <param name="project">Project to be modified.</param>
        /// <param name="itemGroup">Item group to add to.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        internal void AddPackageReferenceIntoItemGroupCPM(Project project, ProjectItemGroupElement itemGroup,
            LibraryDependency libraryDependency)
        {
            AddPackageReferenceIntoItemGroupCPM(XmlEditor, project, new ItemGroupTarget(itemGroup.ContainingProject, itemGroup, NewItemGroupCondition: null), libraryDependency);
        }

        private static void AddPackageReferenceIntoItemGroupCPM(ProjectEditor editor, Project project, ItemGroupTarget target, LibraryDependency libraryDependency)
        {
            // Only add the package reference information using the PACKAGE_REFERENCE_TYPE_TAG.
            editor.AddItem(target, PACKAGE_REFERENCE_TYPE_TAG, libraryDependency.Name, version: null, GetExtraMetadata(libraryDependency));
            editor.LogInformation(string.Format(CultureInfo.CurrentCulture, Strings.Info_AddPkgCPM, libraryDependency.Name, target.File.FullPath, project.GetPropertyValue(DirectoryPackagesPropsPathPropertyName)));
        }

        private static string GetVersionString(LibraryDependency libraryDependency)
        {
            return libraryDependency.LibraryRange.VersionRange.OriginalString ??
                libraryDependency.LibraryRange.VersionRange.MinVersion.ToString();
        }

        /// <summary>
        /// Gets the metadata of a new package reference based on certain flags.
        /// </summary>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        private static List<KeyValuePair<string, string>> GetExtraMetadata(LibraryDependency libraryDependency)
        {
            var metadata = new List<KeyValuePair<string, string>>();

            if (libraryDependency.IncludeType != LibraryIncludeFlags.All)
            {
                var includeFlags = MSBuildStringUtility.Convert(LibraryIncludeFlagUtils.GetFlagString(libraryDependency.IncludeType));
                metadata.Add(new KeyValuePair<string, string>(IncludeAssets, includeFlags));
            }

            if (libraryDependency.SuppressParent != LibraryIncludeFlagUtils.DefaultSuppressParent)
            {
                var suppressParent = MSBuildStringUtility.Convert(LibraryIncludeFlagUtils.GetFlagString(libraryDependency.SuppressParent));
                metadata.Add(new KeyValuePair<string, string>(PrivateAssets, suppressParent));
            }

            return metadata;
        }

        /// <summary>
        /// Get all the item groups in a given project.
        /// </summary>
        /// <param name="project">A specified project.</param>
        /// <returns></returns>
        internal static IEnumerable<ProjectItemGroupElement> GetItemGroups(Project project)
        {
            return project
                .Items
                .Where(i => !i.IsImported)
                .Select(item => item.Xml.Parent as ProjectItemGroupElement)
                .Distinct();
        }

        /// <summary>
        /// Get an itemGroup that will contains a package reference tag and meets the condition.
        /// </summary>
        /// <param name="itemGroups">List of all item groups in the project</param>
        /// <param name="itemType">An item type tag that must be in the item group. It if PackageReference in this case.</param>
        /// <param name="condition">The condition that the Item Group must have. Use <see langword="null" /> for no condition.</param>
        /// <returns>An ItemGroup, which could be null.</returns>
        internal static ProjectItemGroupElement GetItemGroup(IEnumerable<ProjectItemGroupElement> itemGroups,
            string itemType,
            string condition)
        {
            var itemGroup = itemGroups?
                .Where(itemGroupElement => itemGroupElement.Items.Any(item => item.ItemType == itemType))?
                .Where(itemGroupElement => condition is null || itemGroupElement.Condition == condition)
                .FirstOrDefault();

            return itemGroup;
        }

        /// <summary>
        /// Creating an item group in a project.
        /// </summary>
        /// <param name="project">Project where the item group should be created.</param>
        /// <param name="condition">The condition to be put on the Item Group. Use <see langword="null" /> for no condition.</param>
        /// <returns>An Item Group.</returns>
        internal static ProjectItemGroupElement CreateItemGroup(Project project, string condition)
        {
            return CreateItemGroup(project.Xml, condition);
        }

        /// <summary>
        /// Creates an item group in a file.
        /// </summary>
        /// <param name="file">File where the item group should be created.</param>
        /// <param name="condition">The condition to be put on the Item Group. Use <see langword="null" /> for no condition.</param>
        private static ProjectItemGroupElement CreateItemGroup(ProjectRootElement file, string condition)
        {
            // Create a new item group and add a condition if given
            var itemGroup = file.AddItemGroup();
            if (condition != null)
            {
                itemGroup.Condition = condition;
            }
            return itemGroup;
        }

        /// <summary>
        /// Update package references for a project that is not onboarded to CPM.
        /// </summary>
        /// <param name="editor">Makes the changes to the files.</param>
        /// <param name="project">Project that contains the package references.</param>
        /// <param name="packageReferencesItems">Existing package references.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        /// <param name="versionDefinitionUpdates">When not null and the existing version is specified by an MSBuild property, the property definition is updated instead of the property reference being replaced. Tracks the versions written to property definitions.</param>
        private static void UpdatePackageReferenceItems(ProjectEditor editor,
           SaveableProject project,
           IEnumerable<ProjectItem> packageReferencesItems,
           LibraryDependency libraryDependency,
           VersionDefinitionUpdates versionDefinitionUpdates)
        {
            // We validate that the operation does not update any imported items
            // If it does then we throw a user friendly exception without making any changes
            ValidateNoImportedItemsAreUpdated(packageReferencesItems, libraryDependency, UPDATE_OPERATION);

            foreach (var packageReferenceItem in packageReferencesItems)
            {
                var packageVersion = GetVersionString(libraryDependency);

                string existingVersion = packageReferenceItem.GetMetadata(VERSION_TAG)?.UnevaluatedValue;
                if (versionDefinitionUpdates is null || !TryUpdateVersionProperty(editor, project, existingVersion, packageVersion, versionDefinitionUpdates))
                {
                    editor.SetItemMetadataValue(packageReferenceItem, VERSION_TAG, packageVersion);
                }

                UpdateExtraMetadataInProjectItem(editor, libraryDependency, packageReferenceItem);

                editor.LogInformation(string.Format(CultureInfo.CurrentCulture,
                    Strings.Info_AddPkgUpdated,
                    libraryDependency.Name,
                    packageVersion,
                    packageReferenceItem.Xml.ContainingProject.FullPath));
            }
        }

        /// <summary>
        /// Updates VersionOverride from <PackageReference /> element if version is passed in as a CLI argument
        /// </summary>
        /// <param name="project"></param>
        /// <param name="packageReference"></param>
        /// <param name="versionCLIArgument"></param>
        /// <param name="versionDefinitionUpdates">When not null and the existing version is specified by an MSBuild property, the property definition is updated instead of the property reference being replaced. Tracks the versions written to property definitions and to <c>VersionOverride</c> metadata, so that a definition shared by several updates keeps the highest version written to it.</param>
        internal static void UpdateVersionOverride(SaveableProject project, ProjectItem packageReference, string versionCLIArgument, VersionDefinitionUpdates versionDefinitionUpdates = null)
        {
            UpdateVersionOverride(XmlProjectEditor.WithoutLogging, project, packageReference, versionCLIArgument, versionDefinitionUpdates);
        }

        private static void UpdateVersionOverride(ProjectEditor editor, SaveableProject project, ProjectItem packageReference, string versionCLIArgument, VersionDefinitionUpdates versionDefinitionUpdates)
        {
            // The element that defines the effective VersionOverride, which might not be the last element that includes or
            // updates the item, e.g. when a targets file updates metadata of all package references.
            ProjectMetadataElement versionOverrideAttribute = GetDefiningMetadataElement(project, packageReference, "VersionOverride");

            if (versionDefinitionUpdates is not null
                && TryUpdateVersionProperty(editor, project, versionOverrideAttribute.Value, versionCLIArgument, versionDefinitionUpdates))
            {
                return;
            }

            // Update the version
            editor.SetMetadataValue(project, versionOverrideAttribute, versionCLIArgument, versionDefinitionUpdates);
        }

        /// <summary>
        /// Update the <PackageVersion /> element if a version is passed in as a CLI argument.
        /// </summary>
        /// <param name="project"></param>
        /// <param name="packageVersion"><PackageVersion /> item with a matching package ID.</param>
        /// <param name="versionCLIArgument">Version that is passed in as a CLI argument.</param>
        /// <param name="versionDefinitionUpdates">When not null and the existing version is specified by an MSBuild property, the property definition is updated instead of the property reference being replaced. Tracks the versions written to property definitions and to <c>PackageVersion</c> metadata, so that a definition shared by several updates, for example by several projects, keeps the highest version written to it.</param>
        internal static void UpdatePackageVersion(SaveableProject project, ProjectItem packageVersion, string versionCLIArgument, VersionDefinitionUpdates versionDefinitionUpdates = null)
        {
            UpdatePackageVersion(XmlProjectEditor.WithoutLogging, project, packageVersion, versionCLIArgument, versionDefinitionUpdates);
        }

        private static void UpdatePackageVersion(ProjectEditor editor, SaveableProject project, ProjectItem packageVersion, string versionCLIArgument, VersionDefinitionUpdates versionDefinitionUpdates)
        {
            // The element that defines the effective Version, which might not be the last element that includes or updates the item.
            ProjectMetadataElement versionAttribute = GetDefiningMetadataElement(project, packageVersion, "Version");

            if (versionDefinitionUpdates is not null
                && TryUpdateVersionProperty(editor, project, versionAttribute.Value, versionCLIArgument, versionDefinitionUpdates))
            {
                return;
            }

            // Update the version
            editor.SetMetadataValue(project, versionAttribute, versionCLIArgument, versionDefinitionUpdates);
        }

        /// <summary>
        /// Gets the metadata element that defines the effective value of the metadata of <paramref name="item"/>.
        /// When the metadata of the item doesn't reference its defining element, gets the metadata element of
        /// the last element that includes or updates the item and has the metadata.
        /// </summary>
        private static ProjectMetadataElement GetDefiningMetadataElement(SaveableProject project, ProjectItem item, string metadataName)
        {
            ProjectMetadataElement metadataElement = item.GetMetadata(metadataName)?.Xml;
            if (metadataElement is not null)
            {
                return metadataElement;
            }

            return project.Project.GetItemProvenance(item)
                .Select(provenance => provenance.ItemElement?.Metadata.LastOrDefault(m => m.Name.Equals(metadataName, StringComparison.OrdinalIgnoreCase)))
                .LastOrDefault(m => m is not null);
        }

        /// <summary>
        /// When <paramref name="unevaluatedVersion"/> is a reference to an MSBuild property whose effective definition in
        /// <paramref name="project"/> is a literal value in a user-editable file, sets that property definition to
        /// <paramref name="newVersion"/> and saves the file containing it. The property definition is left unchanged when
        /// <paramref name="versionDefinitionUpdates"/> has already written a higher version to it, for example for another
        /// package that uses the same property.
        /// </summary>
        /// <returns><see langword="true"/> if the version is provided by a property definition, which now has
        /// <paramref name="newVersion"/> or a higher version; otherwise <see langword="false"/>.</returns>
        private static bool TryUpdateVersionProperty(ProjectEditor editor, SaveableProject project, string unevaluatedVersion, string newVersion, VersionDefinitionUpdates versionDefinitionUpdates)
        {
            ProjectPropertyElement propertyElement = FindVersionPropertyElement(project.Project, unevaluatedVersion);
            if (propertyElement is null)
            {
                return false;
            }

            editor.SetPropertyValue(project, propertyElement, newVersion, versionDefinitionUpdates);
            return true;
        }

        /// <summary>
        /// Finds the property definition that provides the value of <paramref name="unevaluatedVersion"/>, when it is a single
        /// MSBuild property reference such as <c>$(MyPackageVersion)</c>. Chains of single property references are followed.
        /// </summary>
        /// <returns>The property element that defines the literal version value, or <see langword="null"/> when the version is not
        /// a single property reference, or when the property is not defined by a literal value in a user-editable file.</returns>
        private static ProjectPropertyElement FindVersionPropertyElement(Project project, string unevaluatedVersion)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ProjectPropertyElement propertyElement = null;
            string value = unevaluatedVersion;

            while (TryGetSinglePropertyReference(value, out string propertyName))
            {
                if (!visited.Add(propertyName))
                {
                    return null;
                }

                ProjectProperty property = project.GetProperty(propertyName);
                if (property is null
                    || property.IsGlobalProperty
                    || property.IsEnvironmentProperty
                    || property.IsReservedProperty
                    || property.Xml is null
                    || !IsUserEditableFile(project, property.Xml.ContainingProject))
                {
                    return null;
                }

                propertyElement = property.Xml;
                value = property.UnevaluatedValue;
            }

            if (propertyElement is null
                || string.IsNullOrWhiteSpace(value)
                || value.Contains("$(", StringComparison.Ordinal)
                || value.Contains("@(", StringComparison.Ordinal)
                || value.Contains("%(", StringComparison.Ordinal))
            {
                return null;
            }

            return propertyElement;
        }

        private static bool TryGetSinglePropertyReference(string value, out string propertyName)
        {
            if (value is not null)
            {
                Match match = SinglePropertyReferenceRegex.Match(value);
                if (match.Success)
                {
                    propertyName = match.Groups[1].Value;
                    return true;
                }
            }

            propertyName = null;
            return false;
        }

        private static readonly Regex SinglePropertyReferenceRegex = new(@"^\s*\$\(\s*([A-Za-z_][A-Za-z0-9_\-]*)\s*\)\s*$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Determines whether the file is part of the user's sources, rather than the .NET SDK, MSBuild, an MSBuild SDK package, or
        /// a project extension file, such as the props and targets files that restore generates.
        /// </summary>
        private static bool IsUserEditableFile(Project project, ProjectRootElement projectRootElement)
        {
            if (projectRootElement == project.Xml)
            {
                return true;
            }

            string fullPath = projectRootElement.FullPath;
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }

            string[] toolsetDirectoryProperties = ["NetCoreRoot", "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBuildBinPath", "NuGetPackageRoot"];
            foreach (string directoryProperty in toolsetDirectoryProperties)
            {
                string directory = project.GetPropertyValue(directoryProperty);
                if (!string.IsNullOrEmpty(directory) && PathUtility.IsChildOfDirectory(directory, fullPath))
                {
                    return false;
                }
            }

            return !IsProjectExtensionFile(project, fullPath);
        }

        /// <summary>
        /// Determines whether the file is one of the files that MSBuild imports from <c>$(MSBuildProjectExtensionsPath)</c>, named
        /// <c>$(MSBuildProjectFile).*.props</c> or <c>$(MSBuildProjectFile).*.targets</c>, such as the props and targets files that
        /// restore generates.
        /// </summary>
        private static bool IsProjectExtensionFile(Project project, string fullPath)
        {
            string projectExtensionsPath = project.GetPropertyValue("MSBuildProjectExtensionsPath");
            if (string.IsNullOrEmpty(projectExtensionsPath))
            {
                return false;
            }

            string projectExtensionsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(project.DirectoryPath, projectExtensionsPath)));
            string fileName = Path.GetFileName(fullPath);
            string extension = Path.GetExtension(fileName);

            return string.Equals(Path.GetDirectoryName(fullPath), projectExtensionsDirectory, PathUtility.GetStringComparisonBasedOnOS())
                && fileName.StartsWith(Path.GetFileName(project.FullPath) + ".", PathUtility.GetStringComparisonBasedOnOS())
                && (string.Equals(extension, ".props", StringComparison.OrdinalIgnoreCase) || string.Equals(extension, ".targets", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Validate that no imported items in the project are updated with the package version.
        /// </summary>
        /// <param name="packageReferencesItems">Existing package reference items.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        /// <param name="operationType">Operation types such as if a package reference is being updated.</param>
        /// <exception cref="InvalidOperationException"></exception>
        private static void ValidateNoImportedItemsAreUpdated(IEnumerable<ProjectItem> packageReferencesItems,
            LibraryDependency libraryDependency,
            string operationType)
        {
            var importedPackageReferences = packageReferencesItems
                .Where(i => i.IsImported)
                .ToArray();

            // Throw if any of the package references to be updated are imported.
            if (importedPackageReferences.Any())
            {
                var errors = new StringBuilder();
                foreach (var importedPackageReference in importedPackageReferences)
                {
                    errors.AppendLine(string.Format(CultureInfo.CurrentCulture,
                        "\t " + Strings.Error_AddPkgErrorStringForImportedEdit,
                        importedPackageReference.ItemType,
                        importedPackageReference.UnevaluatedInclude,
                        importedPackageReference.Xml.ContainingProject.FullPath));
                }
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    Strings.Error_AddPkgFailOnImportEdit,
                    operationType,
                    libraryDependency.Name,
                    Environment.NewLine,
                    errors));
            }
        }

        /// <summary>
        /// Update other metadata for items based on certain flags.
        /// </summary>
        /// <param name="editor">Makes the changes to the files.</param>
        /// <param name="libraryDependency">Package Dependency of the package to be added.</param>
        /// <param name="packageReferenceItem">Item to be modified.</param>
        private static void UpdateExtraMetadataInProjectItem(ProjectEditor editor, LibraryDependency libraryDependency, ProjectItem packageReferenceItem)
        {
            if (libraryDependency.IncludeType != LibraryIncludeFlags.All)
            {
                var includeFlags = MSBuildStringUtility.Convert(LibraryIncludeFlagUtils.GetFlagString(libraryDependency.IncludeType));
                editor.SetItemMetadataValue(packageReferenceItem, IncludeAssets, includeFlags);
            }

            if (libraryDependency.SuppressParent != LibraryIncludeFlagUtils.DefaultSuppressParent)
            {
                var suppressParent = MSBuildStringUtility.Convert(LibraryIncludeFlagUtils.GetFlagString(libraryDependency.SuppressParent));
                editor.SetItemMetadataValue(packageReferenceItem, PrivateAssets, suppressParent);
            }
        }

        /// <summary>
        /// A simple check for some of the evaluated properties to check
        /// if the project is package reference project or not
        /// </summary>
        /// <param name="project"></param>
        /// <returns></returns>
        internal static bool IsPackageReferenceProject(Project project)
        {
            return (project.GetPropertyValue(RESTORE_STYLE_TAG) == "PackageReference" ||
                    project.GetItems(PACKAGE_REFERENCE_TYPE_TAG).Count != 0 ||
                    project.GetPropertyValue(NUGET_STYLE_TAG) == "PackageReference" ||
                    project.GetPropertyValue(ASSETS_FILE_PATH_TAG) != "");
        }

        /// <summary>
        /// Prepares the dictionary that maps frameworks to packages top-level
        /// and transitive.
        /// </summary>
        /// <param name="project">Project to get the resoled versions from</param>
        /// <param name="userInputFrameworks">A list of frameworks</param>
        /// <param name="assetsFile">Assets file for all targets and libraries</param>
        /// <param name="transitive">Include transitive packages/projects in the result</param>
        /// <returns>FrameworkPackages collection with top-level and transitive package/project
        /// references for each framework, or null on error</returns>
        [RequiresUnreferencedCode("In-process MSBuild execution loads task assemblies and loggers via reflection and is not trim-safe.")]
        internal static List<FrameworkPackages> GetResolvedVersions(
            Project project, IEnumerable<string> userInputFrameworks, LockFile assetsFile, bool transitive)
        {
            if (userInputFrameworks == null)
            {
                throw new ArgumentNullException(nameof(userInputFrameworks));
            }

            if (project == null)
            {
                throw new ArgumentNullException(nameof(project));
            }

            if (assetsFile == null)
            {
                throw new ArgumentNullException(nameof(assetsFile));
            }

            var resultPackages = new List<FrameworkPackages>();
            var requestedTargetFrameworks = assetsFile.PackageSpec.TargetFrameworks;
            var requestedTargets = assetsFile.Targets;

            // If the user has entered frameworks, we want to filter
            // the targets and frameworks from the assets file
            if (userInputFrameworks.Any())
            {
                //Target frameworks filtering
                var userFrameworkInputs = userInputFrameworks.Select(f =>
                                               f.Split(['/'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray()[0]).ToList();
                requestedTargetFrameworks = requestedTargetFrameworks.Where(tfm =>
                    userFrameworkInputs.Any(f => string.Equals(f, tfm.TargetAlias, StringComparison.OrdinalIgnoreCase))).ToList();

                //Assets file targets filtering by framework and RID
                var filteredTargets = new List<LockFileTarget>();
                foreach (var frameworkAndRID in userInputFrameworks)
                {
                    var splitFrameworkAndRID = frameworkAndRID.Split(['/'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();
                    // If a / is not present in the string, we get all of the targets that
                    // have matching framework regardless of RID.
                    if (splitFrameworkAndRID.Length == 1)
                    {
                        filteredTargets.AddRange(requestedTargets.Where(target =>
                            string.Equals(target.TargetAlias, splitFrameworkAndRID[0], StringComparison.OrdinalIgnoreCase)));
                    }
                    else
                    {
                        //RID is present in the user input, so we filter using it as well
                        filteredTargets.AddRange(requestedTargets.Where(target =>
                            string.Equals(target.TargetAlias, splitFrameworkAndRID[0], StringComparison.OrdinalIgnoreCase) &&
                            target.RuntimeIdentifier != null && target.RuntimeIdentifier.Equals(splitFrameworkAndRID[1], StringComparison.OrdinalIgnoreCase)));
                    }
                }
                requestedTargets = filteredTargets;
            }

            // Filtering the Targets to ignore TargetFramework + RID combination, only keep TargetFramework in requestedTargets.
            // So that only one section will be shown for each TFM.
            requestedTargets = requestedTargets.Where(target => target.RuntimeIdentifier == null).ToList();

            foreach (var target in requestedTargets)
            {
                // Find the tfminformation corresponding to the target to
                // get the top-level dependencies
                TargetFrameworkInformation tfmInformation;

                try
                {
                    tfmInformation = requestedTargetFrameworks.First(tfm => tfm.TargetAlias.Equals(target.TargetAlias));
                }
                catch (Exception)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.ListPkg_ErrorReadingAssetsFile, assetsFile.Path));
                }

                //The packages for the framework that were retrieved with GetRequestedVersions
                var frameworkDependencies = tfmInformation.Dependencies;
                var targetAlias = tfmInformation.TargetAlias;
                var projectPackages = GetPackageReferencesFromTargets(project, targetAlias);
                var topLevelPackages = new List<InstalledPackageReference>();
                var transitivePackages = new List<InstalledPackageReference>();

                foreach (var library in target.Libraries)
                {
                    var matchingPackages = frameworkDependencies.Where(d =>
                        d.Name.Equals(library.Name, StringComparison.OrdinalIgnoreCase)).ToList();

                    var resolvedVersion = library.Version.ToString();

                    //In case we found a matching package in requestedVersions, the package will be
                    //top level.
                    if (matchingPackages.Any())
                    {
                        var topLevelPackage = matchingPackages.Single();
                        InstalledPackageReference installedPackage = default;

                        //If the package is not auto-referenced, get the version from the project file. Otherwise fall back on the assets file
                        if (!topLevelPackage.AutoReferenced)
                        {
                            try
                            { // In case proj and assets file are not in sync and some refs were deleted
                                installedPackage = projectPackages.First(p => p.Name.Equals(topLevelPackage.Name, StringComparison.OrdinalIgnoreCase));
                            }
                            catch (Exception)
                            {
                                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, Strings.ListPkg_ErrorReadingReferenceFromProject, project.FullPath));
                            }
                        }
                        else
                        {
                            var projectFileVersion = topLevelPackage.LibraryRange.VersionRange.ToString();
                            installedPackage = new InstalledPackageReference(library.Name)
                            {
                                OriginalRequestedVersion = projectFileVersion
                            };
                        }

                        installedPackage.ResolvedPackageMetadata = PackageSearchMetadataBuilder
                            .FromIdentity(new PackageIdentity(library.Name, library.Version))
                            .Build();

                        installedPackage.AutoReference = topLevelPackage.AutoReferenced;

                        if (library.Type != "project")
                        {
                            topLevelPackages.Add(installedPackage);
                        }
                    }
                    // If no matching packages were found, then the package is transitive,
                    // and include-transitive must be used to add the package
                    else if (transitive) // be sure to exclude "project" references here as these are irrelevant
                    {
                        var installedPackage = new InstalledPackageReference(library.Name)
                        {
                            ResolvedPackageMetadata = PackageSearchMetadataBuilder
                                .FromIdentity(new PackageIdentity(library.Name, library.Version))
                                .Build()
                        };

                        if (library.Type != "project")
                        {
                            transitivePackages.Add(installedPackage);
                        }
                    }
                }

                var frameworkPackages = new FrameworkPackages(
                    target.TargetFramework.GetShortFolderName(),
                    targetAlias,
                    topLevelPackages,
                    transitivePackages);

                resultPackages.Add(frameworkPackages);
            }

            return resultPackages;
        }


        /// <summary>
        /// Returns all package references after evaluating the condition on the item groups.
        /// This method is used when we need package references for a specific target framework.
        /// </summary>
        /// <param name="project">Project for which the package references have to be obtained.</param>
        /// <param name="packageId">Name of the package. If empty, returns all package references</param>
        /// <returns>List of Items containing the package reference for the package.
        /// If the libraryDependency is null then it returns all package references</returns>
        private static IEnumerable<ProjectItem> GetPackageReferences(Project project, string packageId)
        {

            var packageReferences = project.AllEvaluatedItems
                .Where(item => item.ItemType.Equals(PACKAGE_REFERENCE_TYPE_TAG, StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(packageId))
            {
                return packageReferences;
            }

            return packageReferences
                .Where(item => item.EvaluatedInclude.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Returns all package references after evaluating the condition on the item groups.
        /// This method is used when we need package references for a specific target framework.
        /// </summary>
        /// <param name="project">Project for which the package references have to be obtained.</param>
        /// <param name="libraryDependency">Library dependency to get the name of the package</param>
        /// <returns>List of Items containing the package reference for the package.
        /// If the libraryDependency is null then it returns all package references</returns>
        private static IEnumerable<ProjectItem> GetPackageReferences(Project project, LibraryDependency libraryDependency)
        {
            return GetPackageReferences(project, libraryDependency.Name);
        }

        /// <summary>
        /// Returns all package references after invoking the target CollectPackageReferences.
        /// </summary>
        /// <param name="project">The project for which the package references have to be obtained.</param>
        /// <param name="framework">Framework to get reference(s) for</param>
        /// <returns>List of Items containing the package reference for the package.
        /// If the libraryDependency is null then it returns all package references</returns>
        [RequiresUnreferencedCode("In-process MSBuild execution loads task assemblies and loggers via reflection and is not trim-safe.")]
        private static IEnumerable<InstalledPackageReference> GetPackageReferencesFromTargets(Project project, string framework)
        {
            var globalProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TargetFramework", framework },
                    { "ExcludeRestorePackageImports", bool.TrueString }
                };
            var newProject = new ProjectInstance(project.Xml, globalProperties, null, ProjectCollection.GlobalProjectCollection);
            newProject.Build(new[] { CollectPackageReferences, CollectCentralPackageVersions }, new List<Microsoft.Build.Framework.ILogger> { }, out var targetOutputs);

            // Find the first target output that matches `CollectPackageReferences`
            var matchingTargetOutputReference = targetOutputs.First(
                e => e.Key.Equals(CollectPackageReferences, StringComparison.OrdinalIgnoreCase)
            );

            // Target that matches `CollectCentralPackageVersions`. This will be used to get the versions of `GlobalPackageReference` packages
            var matchingTargetOutputVersion = targetOutputs.First(
                e => e.Key.Equals(CollectCentralPackageVersions, StringComparison.OrdinalIgnoreCase)
            );

            var referenceItems = matchingTargetOutputReference.Value.Items;
            var versionItems = matchingTargetOutputVersion.Value.Items;

            // Transform each item into an InstalledPackageReference
            var installedPackageReferences = referenceItems.Select(p =>
            {
                // Find the matching version item for the current reference item
                var versionItem = versionItems.FirstOrDefault(v =>
                    v.ItemSpec.Equals(p.ItemSpec, StringComparison.OrdinalIgnoreCase)
                );

                // Check if there is a version override
                bool isVersionOverride = !string.IsNullOrEmpty(p.GetMetadata("VersionOverride"));

                // Determine the original requested version
                // if versionOverride -> get versionOverride
                // Otherwise take the version defined in CPM versions if available
                // Otherwise take the packageReference version
                string originalRequestedVersion = isVersionOverride
                    ? p.GetMetadata("VersionOverride")
                    : (versionItem != null
                    ? versionItem.GetMetadata("Version")
                    : p.GetMetadata("Version"));

                return new InstalledPackageReference(p.ItemSpec)
                {
                    OriginalRequestedVersion = originalRequestedVersion,
                    IsVersionOverride = isVersionOverride,
                };
            });

            return installedPackageReferences;

        }

        /// <summary>
        /// Returns all package references after evaluating the condition on the item groups.
        /// This method is used when we need package references for a specific target framework.
        /// </summary>
        /// <param name="project">Project for which the package references have to be obtained.</param>
        /// <param name="libraryName">Dependency of the package. If null, all references are returned</param>
        /// <param name="framework">Framework to get reference(s) for</param>
        /// <returns>List of Items containing the package reference for the package.
        /// If the libraryDependency is null then it returns all package references</returns>
        private static IEnumerable<ProjectItem> GetPackageReferencesPerFramework(SaveableProject project,
           string libraryName, string framework)
        {
            var globalProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { { "TargetFramework", framework } };
            var projectPerFramework = project.WithGlobalProperties(globalProperties).Project;

            var packages = GetPackageReferences(projectPerFramework, libraryName);
            ProjectCollection.GlobalProjectCollection.UnloadProject(projectPerFramework);

            return packages;
        }

        /// <summary>
        /// Given a project, a library dependency and a framework, it returns the package references
        /// for the specific target framework
        /// </summary>
        /// <param name="project">Project for which the package references have to be obtained.</param>
        /// <param name="libraryDependency">Dependency of the package.</param>
        /// <param name="framework">Specific framework to look at</param>
        /// <returns>List of Items containing the package reference for the package.
        /// If the libraryDependency is null then it returns all package references</returns>
        private static IEnumerable<ProjectItem> GetPackageReferencesPerFramework(SaveableProject project,
            LibraryDependency libraryDependency, string framework)
        {
            return GetPackageReferencesPerFramework(project, libraryDependency.Name, framework);
        }

        /// <summary>
        /// Returns all package references after evaluating the condition on the item groups.
        /// This method is used when we need package references for all target frameworks.
        /// </summary>
        /// <param name="project">Project for which the package references have to be obtained.
        /// The project should have the global property set to have a specific framework</param>
        /// <param name="libraryDependency">Dependency of the package.</param>
        /// <returns>List of Items containing the package reference for the package.
        /// If the libraryDependency is null then it returns all package reference</returns>
        private static IEnumerable<ProjectItem> GetPackageReferencesForAllFrameworks(SaveableProject project,
            LibraryDependency libraryDependency)
        {
            var frameworks = GetProjectFrameworks(project.Project);
            var mergedPackageReferences = new List<ProjectItem>();

            foreach (var framework in frameworks)
            {
                mergedPackageReferences.AddRange(GetPackageReferencesPerFramework(project, libraryDependency, framework));
            }
            return mergedPackageReferences;
        }


        private static IEnumerable<string> GetProjectFrameworks(Project project)
        {
            var frameworks = project
                .AllEvaluatedProperties
                .Where(p => p.Name.Equals(FRAMEWORK_TAG, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.EvaluatedValue);

            if (!frameworks.Any())
            {
                var frameworksString = project
                    .AllEvaluatedProperties
                    .Where(p => p.Name.Equals(FRAMEWORKS_TAG, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.EvaluatedValue)
                    .FirstOrDefault();
                frameworks = MSBuildStringUtility.Split(frameworksString);
            }
            return frameworks;
        }

        private (ProjectRootElement, bool isVirtual) TryOpenProjectRootElement(string filename)
        {
            try
            {
                if (VirtualProjectBuilder?.IsValidEntryPointPath(filename) == true)
                {
                    var fullPath = Path.GetFullPath(filename);
                    var element = VirtualProjectBuilder.CreateProjectRootElement(fullPath, ProjectCollection.GlobalProjectCollection);
                    return (element, true);
                }

                // There is ProjectRootElement.TryOpen but it does not work as expected
                // I.e. it returns null for some valid projects
                return (ProjectRootElement.Open(filename, ProjectCollection.GlobalProjectCollection, preserveFormatting: true), false);
            }
            catch (Microsoft.Build.Exceptions.InvalidProjectFileException)
            {
                return (null, false);
            }
        }

        private static string GetTargetFrameworkCondition(string targetFramework)
        {
            return string.Format(CultureInfo.CurrentCulture, "'$(TargetFramework)' == '{0}'", targetFramework);
        }

        /// <summary>
        /// Tracks the versions written to MSBuild property definitions, so that a property definition that provides the
        /// version of several package references keeps the highest version written to it. The versions written to version
        /// metadata, such as the <c>Version</c> of a <c>PackageVersion</c> item that several projects share, are tracked the
        /// same way.
        /// </summary>
        internal sealed class VersionDefinitionUpdates
        {
            private readonly Dictionary<(string FilePath, string Name, int Index), NuGetVersion> _writtenVersions = new();

            /// <summary>
            /// Records that <paramref name="newVersion"/> is written to <paramref name="propertyElement"/>, unless a higher or
            /// equal version has already been written to it.
            /// </summary>
            /// <returns><see langword="true"/> if the property definition should be set to <paramref name="newVersion"/>;
            /// <see langword="false"/> if it already has a higher or equal version.</returns>
            public bool TryRecord(ProjectPropertyElement propertyElement, string newVersion)
                => TryRecord(GetKey(propertyElement), newVersion);

            /// <summary>
            /// Records that <paramref name="newVersion"/> is written to <paramref name="metadataElement"/>, unless a higher or
            /// equal version has already been written to it.
            /// </summary>
            /// <returns><see langword="true"/> if the metadata should be set to <paramref name="newVersion"/>;
            /// <see langword="false"/> if it already has a higher or equal version.</returns>
            public bool TryRecord(ProjectMetadataElement metadataElement, string newVersion)
                => TryRecord(GetKey(metadataElement), newVersion);

            /// <summary>
            /// Records that <paramref name="newVersion"/> is written to the definition identified by <paramref name="key"/>, unless
            /// a higher or equal version has already been written to it.
            /// </summary>
            /// <returns><see langword="true"/> if the definition should be set to <paramref name="newVersion"/>;
            /// <see langword="false"/> if it already has a higher or equal version.</returns>
            public bool TryRecord((string FilePath, string Name, int Index) key, string newVersion)
            {
                if (!NuGetVersion.TryParse(newVersion, out NuGetVersion version))
                {
                    _writtenVersions.Remove(key);
                    return true;
                }

                if (_writtenVersions.TryGetValue(key, out NuGetVersion writtenVersion) && writtenVersion >= version)
                {
                    return false;
                }

                _writtenVersions[key] = version;
                return true;
            }

            /// <summary>
            /// Creates a copy of the recorded versions.
            /// </summary>
            public VersionDefinitionUpdates Clone()
            {
                var clone = new VersionDefinitionUpdates();
                clone.ReplaceWith(this);
                return clone;
            }

            /// <summary>
            /// Replaces the recorded versions with the versions recorded by <paramref name="other"/>.
            /// </summary>
            public void ReplaceWith(VersionDefinitionUpdates other)
            {
                if (other == this)
                {
                    return;
                }

                _writtenVersions.Clear();
                foreach (KeyValuePair<(string FilePath, string Name, int Index), NuGetVersion> writtenVersion in other._writtenVersions)
                {
                    _writtenVersions.Add(writtenVersion.Key, writtenVersion.Value);
                }
            }

            /// <summary>
            /// Gets the key that identifies a property definition or version metadata.
            /// </summary>
            public static (string FilePath, string Name, int Index) GetKey(ProjectElement element)
            {
                return element switch
                {
                    ProjectPropertyElement propertyElement => GetKey(propertyElement),
                    ProjectMetadataElement metadataElement => GetKey(metadataElement),
                    _ => throw new ArgumentException($"Unexpected element type: {element.GetType()}", nameof(element)),
                };
            }

            /// <summary>
            /// Identifies a property definition by its file, name, and position among the definitions of the same property in
            /// that file. Unlike the element instance and its line number, this identity is preserved when the file is
            /// reevaluated or reformatted on save.
            /// </summary>
            private static (string FilePath, string Name, int Index) GetKey(ProjectPropertyElement propertyElement)
            {
                ProjectRootElement containingProject = propertyElement.ContainingProject;
                int index = 0;
                foreach (ProjectPropertyElement element in containingProject.Properties)
                {
                    if (element == propertyElement)
                    {
                        break;
                    }

                    if (string.Equals(element.Name, propertyElement.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        index++;
                    }
                }

                return (containingProject.FullPath, propertyElement.Name.ToUpperInvariant(), index);
            }

            /// <summary>
            /// Identifies item metadata by its file, its item type, include, update, and name, and its position among the
            /// metadata with the same identity in that file, which is preserved when the file is reevaluated or reformatted on save.
            /// </summary>
            private static (string FilePath, string Name, int Index) GetKey(ProjectMetadataElement metadataElement)
            {
                ProjectRootElement containingProject = metadataElement.ContainingProject;
                string name = GetName(metadataElement);
                int index = 0;
                foreach (ProjectMetadataElement element in containingProject.AllChildren.OfType<ProjectMetadataElement>())
                {
                    if (element == metadataElement)
                    {
                        break;
                    }

                    if (string.Equals(GetName(element), name, StringComparison.Ordinal))
                    {
                        index++;
                    }
                }

                return (containingProject.FullPath, name, index);

                static string GetName(ProjectMetadataElement element)
                {
                    var item = element.Parent as ProjectItemElement;
                    return string.Join("|", item?.ItemType, item?.Include, item?.Update, element.Name).ToUpperInvariant();
                }
            }
        }
    }

#nullable enable
    internal readonly struct SaveableProject
    {
        public required Project Project { get; init; }

        /// <summary>
        /// Set when this project represents a virtual project (e.g., a file-based app).
        /// </summary>
        public (string EntryPointFilePath, IVirtualProjectBuilder Builder)? VirtualProject { get; init; }

        public void Save()
        {
            if (VirtualProject is { } virtualProject)
            {
                virtualProject.Builder.SaveProject(virtualProject.EntryPointFilePath, Project.Xml);
            }
            else
            {
                Project.Save();
            }
        }

        public void Save(ProjectRootElement projectRootElement)
        {
            if (projectRootElement == Project.Xml)
            {
                Save();
            }
            else
            {
                projectRootElement.Save();
            }
        }

        public SaveableProject WithGlobalProperties(IDictionary<string, string> globalProperties)
        {
            return this with { Project = new Project(Project.Xml, globalProperties, toolsVersion: null) };
        }
    }

    /// <summary>
    /// A package version update made by <see cref="MSBuildAPIUtility.UpdatePackageVersions(IReadOnlyList{ValueTuple{string, IReadOnlyList{PackageVersionUpdate}}})"/>.
    /// </summary>
    /// <param name="Frameworks">Target framework aliases for which the version should be updated.</param>
    internal abstract record PackageVersionUpdate(IReadOnlyList<string> Frameworks);

    /// <summary>
    /// Updates the version of a package reference.
    /// </summary>
    /// <param name="LibraryDependency">Package dependency with the new version.</param>
    /// <param name="Frameworks">Target framework aliases for which the package reference should be updated.</param>
    /// <param name="IsAllFrameworks">Whether <paramref name="Frameworks"/> contains all target frameworks of the project.
    /// When none of the target frameworks reference the package, an unconditional package reference is added in this case.</param>
    internal sealed record PackageReferenceVersionUpdate(LibraryDependency LibraryDependency, IReadOnlyList<string> Frameworks, bool IsAllFrameworks)
        : PackageVersionUpdate(Frameworks);

    /// <summary>
    /// Updates the version of the <c>PackageVersion</c> item that provides the central package version of a package in a project
    /// that uses central package management, without adding a package reference.
    /// </summary>
    /// <param name="PackageId">The package ID.</param>
    /// <param name="NewVersion">The new version.</param>
    /// <param name="Frameworks">Target framework aliases for which the central package version should be updated.</param>
    internal sealed record CentralPackageVersionUpdate(string PackageId, VersionRange NewVersion, IReadOnlyList<string> Frameworks)
        : PackageVersionUpdate(Frameworks);
}
