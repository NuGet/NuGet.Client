// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.DependencyResolver;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.ProjectModel;
using NuGet.Repositories;
using NuGet.RuntimeModel;
using NuGet.Versioning;

namespace NuGet.Commands
{
    /// <summary>
    /// Represents a class that can resolve a dependency graph.
    /// </summary>
    internal sealed partial class DependencyGraphResolver
    {
        /// <summary>
        /// Defines the default size for the queue used to process dependency graph items.
        /// </summary>
        private const int DependencyGraphItemQueueSize = 4096;

        /// <summary>
        /// Defines the default size for the evictions queue used to process evictions.
        /// </summary>
        private const int EvictionsDictionarySize = 1024;

        /// <summary>
        /// Defines the default size for the dictionary that stores the resolved dependency graph items.
        /// </summary>
        private const int ResolvedDependencyGraphItemDictionarySize = 2048;

        /// <summary>
        /// A <see cref="DependencyGraphItemIndexer" /> used to index dependency graph items.
        /// </summary>
        private readonly DependencyGraphItemIndexer _indexingTable;

        /// <summary>
        /// A <see cref="RestoreCollectorLogger" /> used for logging.
        /// </summary>
        private readonly RestoreCollectorLogger _logger;

        /// <summary>
        /// The <see cref="RestoreRequest" /> of the current restore that provides information about the project's configuration.
        /// </summary>
        private readonly RestoreRequest _request;

        /// <summary>
        /// Represents the path for any dependency that is directly referenced by the root project.
        /// </summary>
        private readonly LibraryRangeIndex[] _rootedDependencyPath = new[] { LibraryRangeIndex.Project };

        /// <summary>
        /// A <see cref="TelemetryActivity" /> instance used for telemetry.
        /// </summary>
        private readonly TelemetryActivity _telemetryActivity;

        /// <summary>
        /// Represents the root project as a <see cref="LibraryDependency" />.
        /// </summary>
        private readonly LibraryDependency _rootProjectLibraryDependency;

        /// <summary>
        /// The names of the projects that use central package management with transitive pinning.
        /// </summary>
        private readonly HashSet<string> _centralTransitivePinningProjects;

        /// <summary>
        /// Initializes a new instance of the <see cref="DependencyGraphResolver" /> class.
        /// </summary>
        /// <param name="logger">A <see cref="RestoreCollectorLogger" /> to use for logging.</param>
        /// <param name="restoreRequest">The <see cref="RestoreRequest" /> for the restore.</param>
        /// <param name="telemetryActivity">A <see cref="TelemetryActivity" /> instance to use for logging telemetry.</param>
        /// <param name="centralTransitivePinningProjects">The names of the projects that use central package management with transitive pinning.</param>
        public DependencyGraphResolver(RestoreCollectorLogger logger, RestoreRequest restoreRequest, TelemetryActivity telemetryActivity, HashSet<string> centralTransitivePinningProjects)
        {
            _logger = logger;
            _request = restoreRequest;
            _telemetryActivity = telemetryActivity;
            _centralTransitivePinningProjects = centralTransitivePinningProjects;

            _rootProjectLibraryDependency = new LibraryDependency(
                new LibraryRange()
                {
                    Name = _request.Project.Name,
                    VersionRange = new VersionRange(_request.Project.Version),
                    TypeConstraint = LibraryDependencyTarget.Project | LibraryDependencyTarget.ExternalProject
                });

            _indexingTable = new DependencyGraphItemIndexer(_rootProjectLibraryDependency);
        }

        /// <summary>
        /// Resolves the dependency graph for the project for all of its configured target frameworks and runtime identifiers.
        /// </summary>
        /// <param name="userPackageFolder">A <see cref="NuGetv3LocalRepository" /> representing the global packages folder configured for restore.</param>
        /// <param name="fallbackPackageFolders">A <see cref="IReadOnlyList{T}" /> of <see cref="NuGetv3LocalRepository" /> objects that represent the package fallback folders configured for restore.</param>
        /// <param name="context">The <see cref="RemoteWalkContext" /> to use for this restore.</param>
        /// <param name="projectRestoreCommand">A <see cref="ProjectRestoreCommand" /> instance to use for installing packages.</param>
        /// <param name="localRepositories">A <see cref="List{T}" /> of <see cref="NuGetv3LocalRepository" /> objects that represent the local package repositories configured for restore.</param>
        /// <param name="token">A <see cref="CancellationToken" /> to use for cancellation.</param>
        /// <returns>A <see cref="ValueTuple{T1, T2, T3}" /> with:<br />
        ///   <list type="bullet">
        ///     <item>A <see langword="bool" /> representing the overall success of the dependency graph resolution.</item>
        ///     <item>A <see cref="List{T}" /> of <see cref="RestoreTargetGraph" /> objects representing the resolved dependency graphs for each pair of target framework and runtime identifier.</item>
        ///     <item>A <see cref="RuntimeGraph" /> representing the runtime graph of the resolved dependency graph.</item>
        ///   </list>
        /// </returns>
        public async Task<ValueTuple<bool, List<RestoreTargetGraph>, RuntimeGraph>> ResolveAsync(
            NuGetv3LocalRepository userPackageFolder,
            IReadOnlyList<NuGetv3LocalRepository> fallbackPackageFolders,
            RemoteWalkContext context,
            ProjectRestoreCommand projectRestoreCommand,
            List<NuGetv3LocalRepository> localRepositories,
            CancellationToken token)
        {
            _telemetryActivity.StartIntervalMeasure();

            // Keeps track of the overall success of the dependency graph resolution
            bool success = true;

            // Calculate whether or not transitive pinning is enabled
            bool isCentralPackageTransitivePinningEnabled = _request.Project.RestoreMetadata.CentralPackageVersionsEnabled && _request.Project.RestoreMetadata.CentralPackageTransitivePinningEnabled;

            // Keeps track of all of the packages that were installed
            HashSet<LibraryIdentity> installedPackages = new();

            // Stores the list of all graphs
            List<RestoreTargetGraph> allGraphs = new();

            // Stores the list of graphs without a runtime identifier by their target alias
            Dictionary<string, RestoreTargetGraph> graphsByTargetFramework = new();

            // Stores the list graphs that are runtime identifier specific
            List<RestoreTargetGraph> runtimeGraphs = new();

            // Keeps track of all runtime graphs that exist in the dependency graph
            RuntimeGraph allRuntimes = RuntimeGraph.Empty;

            // Keeps track of whether or not we've installed all of the RID-less packages since they contain a runtime.json and are needed before the RID-specific graphs can be resolved
            bool hasInstallBeenCalledAlready = false;

            // Stores the list of download results which contribute to the overall success of the graph resolution
            DownloadDependencyResolutionResult[]? downloadDependencyResolutionResults = default;

            // Create the list of framework/runtime pairs to resolve graphs for.  This method returns the pairs in order with the target framework pairs without runtime identifiers come first
            List<FrameworkRuntimeDefinition> frameworkRuntimeDefinitions = RestoreCommand.CreateFrameworkRuntimeDefinitions(_request.Project, runtimeIds: RequestRuntimeUtility.GetRestoreRuntimes(_request));

            // Loop through the target framework and runtime identifier pairs to resolve each graph.
            // The pairs are sorted with all of the RID-less framework pairs first
            foreach (FrameworkRuntimeDefinition frameworkRuntimeDefinition in frameworkRuntimeDefinitions.NoAllocEnumerate())
            {
                // Since the FrameworkRuntimeDefinition objects are sorted, the packages found so far need to be installed before resolving any runtime identifier specific graphs because
                // the runtime.json is in the package which is used to determine what runtime packages to add
                if (!string.IsNullOrWhiteSpace(frameworkRuntimeDefinition.RuntimeIdentifier) && !hasInstallBeenCalledAlready)
                {
                    downloadDependencyResolutionResults = await ProjectRestoreCommand.DownloadDependenciesAsync(_request.Project, context, _telemetryActivity, telemetryPrefix: string.Empty, token);

                    success &= await projectRestoreCommand.InstallPackagesAsync(installedPackages, allGraphs, downloadDependencyResolutionResults, userPackageFolder, token);

                    // This ensures that the packages for the RID-less graph are only installed once
                    hasInstallBeenCalledAlready = true;
                }

                // Get the corresponding TargetFrameworkInformation from the restore request
                TargetFrameworkInformation projectTargetFramework = _request.Project.GetTargetFramework(frameworkRuntimeDefinition.TargetAlias)!;

                // Keeps track of the unresolved packages
                HashSet<LibraryRange> unresolvedPackages = new();

                // Keeps track of the resolved packages
                HashSet<ResolvedDependencyKey> resolvedPackages = new();

                if (TryGetRuntimeGraph(localRepositories, graphsByTargetFramework, frameworkRuntimeDefinition, projectTargetFramework, out RuntimeGraph? runtimeGraph))
                {
                    // Merge all of the runtime graphs together
                    allRuntimes = RuntimeGraph.Merge(allRuntimes, runtimeGraph);
                }

                // Stores a dictionary of central package versions by their LibraryDependencyIndex for faster lookup when using CPM
                Dictionary<LibraryDependencyIndex, VersionRange>? pinnedPackageVersions = IndexPinnedPackageVersions(isCentralPackageTransitivePinningEnabled, projectTargetFramework);

                LibraryDependency rootProjectLibraryDependency = _rootProjectLibraryDependency;
                HashSet<LibraryDependency>? rootRuntimeDependencies = null;
                EvaluateRuntimeDependencies(ref rootProjectLibraryDependency, runtimeGraph, frameworkRuntimeDefinition.RuntimeIdentifier, ref rootRuntimeDependencies);

                // Create a DependencyGraphItem representing the root project to add to the queue for processing
                DependencyGraphItem rootProjectDependencyGraphItem = new()
                {
                    LibraryDependency = rootProjectLibraryDependency,
                    LibraryDependencyIndex = LibraryDependencyIndex.Project,
                    LibraryRangeIndex = LibraryRangeIndex.Project,
                    RuntimeDependencies = rootRuntimeDependencies,
                    Suppressions = new Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>(),
                    FindLibraryTask = ResolverUtility.FindLibraryCachedAsync(
                        rootProjectLibraryDependency.LibraryRange,
                        frameworkRuntimeDefinition.Framework,
                        runtimeIdentifier: string.IsNullOrWhiteSpace(frameworkRuntimeDefinition.RuntimeIdentifier) ? null : frameworkRuntimeDefinition.RuntimeIdentifier,
                        frameworkRuntimeDefinition.TargetAlias,
                        context,
                        token),
                    Parent = LibraryRangeIndex.None
                };

                // Resolve the entire dependency graph
                (Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> resolvedDependencyGraphItems, bool isSettled) = await ResolveDependencyGraphItemsAsync(
                    isCentralPackageTransitivePinningEnabled,
                    frameworkRuntimeDefinition,
                    projectTargetFramework,
                    runtimeGraph,
                    pinnedPackageVersions,
                    rootProjectDependencyGraphItem,
                    context,
                    token);

                if (CommandsEventSource.Instance.IsEnabled())
                {
                    CommandsEventSource.Instance.DependencyGraphResolver_CreateRestoreTargetGraphStart(_request.Project.FilePath, frameworkRuntimeDefinition.ToString());
                }

                // Now that the graph has been resolved, we need to create walk all of the defined dependencies again to detect any cycles and downgrades.  The RestoreTargetGraph stores all of the
                // information about the graph including the nodes with their parent/child relationships, cycles, downgrades, and conflicts.
                (bool wasRestoreTargetGraphCreationSuccessful, RestoreTargetGraph restoreTargetGraph) = await CreateRestoreTargetGraphAsync(frameworkRuntimeDefinition, runtimeGraph, isCentralPackageTransitivePinningEnabled, unresolvedPackages, resolvedPackages, resolvedDependencyGraphItems, isSettled, context, _request.Project.RestoreMetadata!, projectTargetFramework, token);

                if (CommandsEventSource.Instance.IsEnabled())
                {
                    CommandsEventSource.Instance.DependencyGraphResolver_CreateRestoreTargetGraphStop(_request.Project.FilePath, frameworkRuntimeDefinition.ToString(), wasRestoreTargetGraphCreationSuccessful ? 1 : 0, resolvedPackages.Count, unresolvedPackages.Count);
                }

                success &= wasRestoreTargetGraphCreationSuccessful;

                // Track all of the RestoreTargetGraph objects
                allGraphs.Add(restoreTargetGraph);

                if (!string.IsNullOrWhiteSpace(frameworkRuntimeDefinition.RuntimeIdentifier))
                {
                    // Track all of the runtime specific graphs
                    runtimeGraphs.Add(restoreTargetGraph);
                }
                else
                {
                    // Track all of the RID-less graphs by their target framework
                    graphsByTargetFramework.Add(frameworkRuntimeDefinition.TargetAlias, restoreTargetGraph);
                }
            }

            _telemetryActivity.EndIntervalMeasure(ProjectRestoreCommand.WalkFrameworkDependencyDuration);

            // Install packages if they weren't already.  If the graph has not runtimes, installing of packages won't be called until this point
            if (!hasInstallBeenCalledAlready)
            {
                downloadDependencyResolutionResults = await ProjectRestoreCommand.DownloadDependenciesAsync(_request.Project, context, _telemetryActivity, telemetryPrefix: string.Empty, token);

                success &= await projectRestoreCommand.InstallPackagesAsync(installedPackages, allGraphs, downloadDependencyResolutionResults, userPackageFolder, token);

                hasInstallBeenCalledAlready = true;
            }

            // Install runtime specific packages if applicable
            if (runtimeGraphs.Count > 0)
            {
                success &= await projectRestoreCommand.InstallPackagesAsync(installedPackages, runtimeGraphs, Array.Empty<DownloadDependencyResolutionResult>(), userPackageFolder, token);
            }

            // Log the final results like downgrades, conflicts, and cycles
            _logger.ApplyRestoreOutput(allGraphs);

            // Log information for unexpected dependencies
            await UnexpectedDependencyMessages.LogAsync(allGraphs, _request.Project, _logger);

            // Determine if the graph resolution was successful (no conflicts or unresolved packages)
            success &= await projectRestoreCommand.ResolutionSucceeded(allGraphs, downloadDependencyResolutionResults, context, token);

            return (success, allGraphs, allRuntimes);
        }

        /// <summary>
        /// Creates a <see cref="RestoreTargetGraph" /> from the resolved dependency graph items and analyzes the graph for cycles, downgrades, and conflicts.
        /// </summary>
        /// <param name="frameworkRuntimeDefinition">The <see cref="FrameworkRuntimeDefinition" /> of the dependency graph.</param>
        /// <param name="runtimeGraph">The <see cref="RuntimeGraph" /> of the dependency graph.</param>
        /// <param name="isCentralPackageTransitivePinningEnabled">A <see cref="bool" /> indicating whether or not central transitive pinning is enabled.</param>
        /// <param name="unresolvedPackages">A <see cref="HashSet{T}" /> containing <see cref="LibraryRange" /> objects representing packages that could not be resolved.</param>
        /// <param name="resolvedPackages">A <see cref="HashSet{T}" /> containing <see cref="ResolvedDependencyKey" /> objects representing packages that were successfully resolved.</param>
        /// <param name="resolvedDependencyGraphItems">The resolved dependency graph items.</param>
        /// <param name="isSettled">A <see langword="bool" /> indicating whether the walk that resolved the items finished, otherwise the graph is created like the legacy resolver creates it.</param>
        /// <param name="context">The <see cref="RemoteWalkContext" /> for the restore.</param>
        /// <param name="projectRestoreMetadata">The <see cref="ProjectRestoreMetadata" /> of the project.</param>
        /// <param name="projectTargetFramework">The <see cref="TargetFrameworkInformation" /> of the project for the dependency graph.</param>
        /// <param name="token">A <see cref="CancellationToken" /> to cancel the operation.</param>
        /// <returns>A <see cref="ValueTuple{T1, T2}" /> with:<br />
        ///   <list type="bullet">
        ///     <item>A <see langword="bool" /> indicating if the dependency graph contains no issues.</item>
        ///     <item>A <see cref="RestoreTargetGraph" /> representing the fully resolved and analyzed dependency graph.</item>
        ///   </list>
        /// </returns>
        private async Task<(bool Success, RestoreTargetGraph RestoreTargetGraph)> CreateRestoreTargetGraphAsync(
            FrameworkRuntimeDefinition frameworkRuntimeDefinition,
            RuntimeGraph? runtimeGraph,
            bool isCentralPackageTransitivePinningEnabled,
            HashSet<LibraryRange> unresolvedPackages,
            HashSet<ResolvedDependencyKey> resolvedPackages,
            Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> resolvedDependencyGraphItems,
            bool isSettled,
            RemoteWalkContext context,
            ProjectRestoreMetadata projectRestoreMetadata,
            TargetFrameworkInformation projectTargetFramework,
            CancellationToken token)
        {
            // Stores the list of items in as a flat list
            HashSet<GraphItem<RemoteResolveResult>> flattenedGraphItems = new();

            // Stores the list of graph nodes which point to their outer and inner nodes which represent the graph as a tree
            List<GraphNode<RemoteResolveResult>> graphNodes = new();

            // Stores the list of nodes by their LibraryRangeIndex for faster lookup
            Dictionary<LibraryRangeIndex, GraphNode<RemoteResolveResult>> nodesById = new();

            // Keeps track of visited items to detect when we come across a dependency that was already visited.  Any time a dependency is seen again, we need to determine if there was a downgrade or conflict.
            HashSet<LibraryDependencyIndex> visitedItems = new();

            // Stores the items to process, starting with the project itself and its children
            Queue<(LibraryDependencyIndex, LibraryRangeIndex, GraphNode<RemoteResolveResult>)> itemsToFlatten = new();

            // Get the resolved item for the project
            ResolvedDependencyGraphItem projectResolvedDependencyGraphItem = resolvedDependencyGraphItems[LibraryDependencyIndex.Project];

            // Create a node representing the root for the project
            GraphNode<RemoteResolveResult> rootGraphNode = new GraphNode<RemoteResolveResult>(projectResolvedDependencyGraphItem.LibraryDependency.LibraryRange)
            {
                Item = projectResolvedDependencyGraphItem.Item
            };

            graphNodes.Add(rootGraphNode);

            // Enqueue the project to be processed
            itemsToFlatten.Enqueue((LibraryDependencyIndex.Project, projectResolvedDependencyGraphItem.LibraryRangeIndex, rootGraphNode));

            nodesById.Add(projectResolvedDependencyGraphItem.LibraryRangeIndex, rootGraphNode);

            while (itemsToFlatten.Count > 0)
            {
                (LibraryDependencyIndex currentLibraryDependencyIndex, LibraryRangeIndex currentLibraryRangeIndex, GraphNode<RemoteResolveResult> currentGraphNode) = itemsToFlatten.Dequeue();

                ResolvedDependencyGraphItem resolvedDependencyGraphItem = resolvedDependencyGraphItems[currentLibraryDependencyIndex];

                flattenedGraphItems.Add(resolvedDependencyGraphItem.Item);

                for (int i = 0; i < resolvedDependencyGraphItem.Item.Data.Dependencies.Count; i++)
                {
                    LibraryDependency childLibraryDependency = resolvedDependencyGraphItem.Item.Data.Dependencies[i];

                    if (StringComparer.OrdinalIgnoreCase.Equals(childLibraryDependency.Name, resolvedDependencyGraphItem.Item.Key.Name) || StringComparer.OrdinalIgnoreCase.Equals(childLibraryDependency.Name, rootGraphNode.Key.Name))
                    {
                        // A cycle exists since the current child dependency has the same name as its parent or as the root node, which is reported by the analyzer
                        continue;
                    }

                    LibraryDependencyIndex childLibraryDependencyIndex = resolvedDependencyGraphItem.GetDependencyIndexForDependencyAt(i);

                    if (!resolvedDependencyGraphItems.TryGetValue(childLibraryDependencyIndex, out ResolvedDependencyGraphItem? childResolvedDependencyGraphItem))
                    {
                        // If there was no dependency in the resolved graph with the same name as this child dependency, it can be skipped and left out of the final graph
                        continue;
                    }

                    if (childLibraryDependency.LibraryRange.VersionRange == null && !childResolvedDependencyGraphItem.IsCentrallyPinnedTransitivePackage)
                    {
                        continue;
                    }

                    LibraryRangeIndex childResolvedLibraryRangeIndex = childResolvedDependencyGraphItem.LibraryRangeIndex;
                    LibraryDependency childResolvedLibraryDependency = childResolvedDependencyGraphItem.LibraryDependency;

                    // Determine if this dependency has already been visited
                    if (!visitedItems.Add(childLibraryDependencyIndex))
                    {
                        // Downgrades and version conflicts are reported by the analyzer
                        continue;
                    }

                    // Create a GraphNode for the item
                    GraphNode<RemoteResolveResult> newGraphNode = new(childResolvedLibraryDependency.LibraryRange)
                    {
                        Item = childResolvedDependencyGraphItem.Item
                    };

                    GraphNode<RemoteResolveResult> parentGraphNode;
                    if (childResolvedDependencyGraphItem.IsCentrallyPinnedTransitivePackage && !childResolvedDependencyGraphItem.IsRootPackageReference)
                    {
                        // If this child is transitively pinned, the GraphNode needs to have certain properties set
                        newGraphNode.Disposition = Disposition.Accepted;
                        newGraphNode.Item.IsCentralTransitive = true;

                        // Treat the transitively pinned dependency as a child of the root node
                        parentGraphNode = rootGraphNode;
                    }
                    else
                    {
                        // Set properties for the node to represent a parent/child relationship
                        parentGraphNode = currentGraphNode;
                    }

                    newGraphNode.OuterNode = parentGraphNode;
                    parentGraphNode.InnerNodes.Add(newGraphNode);

                    // Add the node to the lookup for later
                    nodesById.Add(childResolvedLibraryRangeIndex, newGraphNode);

                    // A centrally pinned item keeps the ranges of its parents, so a parent replaced by an item with the same version is represented by the node of that item
                    if (childResolvedDependencyGraphItem.ReplacedRangeIndices != null)
                    {
                        foreach (LibraryRangeIndex replacedRangeIndex in childResolvedDependencyGraphItem.ReplacedRangeIndices)
                        {
                            nodesById[replacedRangeIndex] = newGraphNode;
                        }
                    }

                    // Enqueue the child for processing
                    itemsToFlatten.Enqueue((childLibraryDependencyIndex, childResolvedLibraryRangeIndex, newGraphNode));

                    if (newGraphNode.Item.Key.Type == LibraryType.Unresolved)
                    {
                        // Keep track of unresolved packages and fail the restore
                        unresolvedPackages.Add(childResolvedLibraryDependency.LibraryRange);
                    }
                }
            } // End of walking all declared dependencies for cycles, downgrades, and conflicts

            // Analyze the declared dependencies for cycles, version conflicts, and downgrades, which can find items that are not in the resolved graph so it must happen before getting the packages to install
            (AnalyzeResult<RemoteResolveResult> analyzeResult, Dictionary<string, LibraryIncludeFlags>? centralTransitiveSuppressions, GraphNode<RemoteResolveResult>? includeFlagRoot, SharedGraph? sharedGraph) = await DependencyGraphAnalyzer.AnalyzeAsync(
                projectResolvedDependencyGraphItem.Item,
                projectResolvedDependencyGraphItem.LibraryDependency.LibraryRange,
                flattenedGraphItems,
                frameworkRuntimeDefinition,
                runtimeGraph,
                context,
                projectRestoreMetadata,
                projectTargetFramework.PackagesToPrune,
                isCentralPackageTransitivePinningEnabled ? projectTargetFramework.CentralPackageVersions : null,
                resolvedPackages,
                unresolvedPackages,
                createLegacyTree: !isSettled,
                token);

            string? runtimeIdentifier = string.IsNullOrWhiteSpace(frameworkRuntimeDefinition.RuntimeIdentifier) ? null : frameworkRuntimeDefinition.RuntimeIdentifier;

            if (sharedGraph != null)
            {
                UseCentralProjectDependencies(sharedGraph.Flattened, frameworkRuntimeDefinition, runtimeGraph, projectRestoreMetadata, projectTargetFramework, context);
                RestoreTargetGraph sharedRestoreTargetGraph = new(
                    sharedGraph.Conflicts,
                    frameworkRuntimeDefinition.TargetAlias,
                    frameworkRuntimeDefinition.Framework,
                    runtimeIdentifier,
                    runtimeGraph,
                    new[] { sharedGraph.Root },
                    sharedGraph.Install,
                    sharedGraph.Flattened,
                    sharedGraph.Unresolved,
                    analyzeResult,
                    sharedGraph.ResolvedDependencies)
                {
                    IncludeFlagRoot = includeFlagRoot,
                };
                return (true, sharedRestoreTargetGraph);
            }

            // If central transitive pinning is enabled, we need to add all of its parent nodes.  This has to happen at the end after all of the nodes in graph have been created,
            // and only for the graph of the selected items, since a parent might not have a node when the legacy tree is used because the walk did not settle
            if (isCentralPackageTransitivePinningEnabled)
            {
                foreach (KeyValuePair<LibraryDependencyIndex, ResolvedDependencyGraphItem> resolvedDependencyGraphItemEntry in resolvedDependencyGraphItems)
                {
                    ResolvedDependencyGraphItem resolvedDependencyGraphItem = resolvedDependencyGraphItemEntry.Value;

                    // Skip this item if it is not a centrally pinned transitive item, which are the only items with parents, or a node was not created for it
                    if (resolvedDependencyGraphItem.Parents == null
                        || !nodesById.TryGetValue(resolvedDependencyGraphItem.LibraryRangeIndex, out GraphNode<RemoteResolveResult>? currentNode))
                    {
                        continue;
                    }

                    // Get the corresponding node in the graph for each parent and add it the list of parent nodes
                    foreach (LibraryRangeIndex parentLibraryRangeIndex in resolvedDependencyGraphItem.Parents.NoAllocEnumerate())
                    {
                        // Every parent is a chosen item or a range it replaced, so it has a node
                        currentNode.ParentNodes.Add(nodesById[parentLibraryRangeIndex]);
                    }
                }
            }

            // Unresolved items are selected for the analyzer, but like the legacy resolver they are not part of the flattened graph
            flattenedGraphItems.RemoveWhere(static item => item.Key.Type == LibraryType.Unresolved);

            UseCentralProjectDependencies(flattenedGraphItems, frameworkRuntimeDefinition, runtimeGraph, projectRestoreMetadata, projectTargetFramework, context);

            // Get the list of packages to install
            HashSet<RemoteMatch> packagesToInstall = await context.GetUnresolvedRemoteMatchesAsync();

            // Create a RestoreTargetGraph with all of the information
            RestoreTargetGraph restoreTargetGraph = new(
                Array.Empty<ResolverConflict>(),
                frameworkRuntimeDefinition.TargetAlias,
                frameworkRuntimeDefinition.Framework,
                runtimeIdentifier,
                runtimeGraph,
                graphNodes,
                install: packagesToInstall,
                flattened: flattenedGraphItems,
                unresolved: unresolvedPackages,
                analyzeResult,
                resolvedDependencies: resolvedPackages)
            {
                CentralTransitiveSuppressions = centralTransitiveSuppressions,
                IncludeFlagRoot = includeFlagRoot,
            };

            return (unresolvedPackages.Count == 0, restoreTargetGraph);
        }

        /// <summary>
        /// Replaces the flattened items of the projects that use central package management with transitive pinning with items that have the dependencies the legacy resolver gives them,
        /// which include the central package versions that the project does not reference.  The legacy resolver doesn't walk these dependencies of a referenced project, but they are checked
        /// for versions above their upper bound (NU1608).
        /// </summary>
        private void UseCentralProjectDependencies(
            ISet<GraphItem<RemoteResolveResult>> flattenedGraphItems,
            FrameworkRuntimeDefinition frameworkRuntimeDefinition,
            RuntimeGraph? runtimeGraph,
            ProjectRestoreMetadata projectRestoreMetadata,
            TargetFrameworkInformation projectTargetFramework,
            RemoteWalkContext context)
        {
            List<GraphItem<RemoteResolveResult>> projects = flattenedGraphItems.Where(item => item.Key.Type == LibraryType.Project && _centralTransitivePinningProjects.Contains(item.Key.Name)).ToList();

            foreach (GraphItem<RemoteResolveResult> project in projects)
            {
                LibraryRange projectRange = new(project.Key.Name, new VersionRange(project.Key.Version), LibraryDependencyTarget.Project | LibraryDependencyTarget.ExternalProject);
                Library? library = null;
                foreach (IDependencyProvider provider in context.ProjectLibraryProviders)
                {
                    if (provider.SupportsType(LibraryDependencyTarget.Project | LibraryDependencyTarget.ExternalProject))
                    {
                        library = provider.GetLibrary(projectRange, frameworkRuntimeDefinition.Framework, frameworkRuntimeDefinition.TargetAlias);
                        if (library != null)
                        {
                            break;
                        }
                    }
                }

                if (library == null)
                {
                    continue;
                }

                List<LibraryDependency> dependencies = library.Dependencies.ToList();
                HashSet<string> dependencyNames = new(dependencies.Select(dependency => dependency.Name), StringComparer.OrdinalIgnoreCase);

                if (library.Items.TryGetValue(KnownLibraryProperties.TargetFrameworkInformation, out object? targetFrameworkObject)
                    && targetFrameworkObject is TargetFrameworkInformation targetFrameworkInformation)
                {
                    foreach (CentralPackageVersion centralPackageVersion in targetFrameworkInformation.CentralPackageVersions.Values)
                    {
                        if (dependencyNames.Add(centralPackageVersion.Name))
                        {
                            dependencies.Add(new LibraryDependency()
                            {
                                LibraryRange = new LibraryRange(
                                    centralPackageVersion.Name,
                                    centralPackageVersion.VersionRange,
                                    LibraryDependencyTarget.Package),
                                VersionCentrallyManaged = true,
                                ReferenceType = LibraryDependencyReferenceType.None,
                            });
                        }
                    }
                }

                HashSet<LibraryDependency>? runtimeDependencies = null;
                if (runtimeGraph != null && !string.IsNullOrWhiteSpace(frameworkRuntimeDefinition.RuntimeIdentifier))
                {
                    RemoteDependencyWalker.EvaluateRuntimeDependencies(ref projectRange, frameworkRuntimeDefinition.RuntimeIdentifier, runtimeGraph, ref runtimeDependencies);
                }

                GraphItem<RemoteResolveResult> legacyItem = new(project.Key)
                {
                    Data = new RemoteResolveResult()
                    {
                        Dependencies = dependencies,
                        Match = project.Data.Match
                    },
                };
                GraphItem<RemoteResolveResult> processedItem = DependencyGraphItem.ApplyDependencyOverrides(
                    legacyItem,
                    runtimeDependencies,
                    projectRestoreMetadata,
                    projectTargetFramework.PackagesToPrune,
                    IsNewerThanNET10(projectTargetFramework.FrameworkName!),
                    isRootProject: false,
                    frameworkRuntimeDefinition.Name,
                    _logger);

                flattenedGraphItems.Remove(project);
                flattenedGraphItems.Add(processedItem);
            }
        }

        private static bool EvaluateRuntimeDependencies(ref LibraryDependency libraryDependency, RuntimeGraph? runtimeGraph, string? runtimeIdentifier, ref HashSet<LibraryDependency>? runtimeDependencies)
        {
            LibraryRange libraryRange = libraryDependency.LibraryRange;

            if (runtimeGraph == null || runtimeIdentifier is not string runtimeName || runtimeName.Length == 0)
            {
                return false;
            }
            if (!RemoteDependencyWalker.EvaluateRuntimeDependencies(ref libraryRange, runtimeName, runtimeGraph, ref runtimeDependencies))
            {
                return false;
            }

            libraryDependency = new LibraryDependency(libraryDependency)
            {
                LibraryRange = libraryRange
            };

            return true;
        }

        /// <summary>
        /// Finds the position of the nearest ancestor, other than the project, that declares the specified dependency with a type constraint that overlaps
        /// the specified one.  Like the legacy resolver, a declaration only eclipses a dependency that shares a type constraint with it.
        /// </summary>
        /// <remarks>Every path starts with the project, so it is never considered. The last item is normally the direct parent and is not considered.</remarks>
        /// <returns>The position of the ancestor in the path, or -1 if no ancestor declares the dependency.</returns>
        private static int FindDeclaringAncestor(Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex, ReadOnlySpan<LibraryRangeIndex> path, LibraryDependencyIndex dependencyIndex, LibraryDependencyTarget typeConstraint, bool includeLastAncestor = false)
        {
            for (int position = path.Length - (includeLastAncestor ? 1 : 2); position > 0; position--)
            {
                ResolvedDependencyGraphItem ancestor = itemsByRangeIndex[path[position]];

                for (int i = 0; i < ancestor.Item.Data.Dependencies.Count; i++)
                {
                    if (ancestor.GetDependencyIndexForDependencyAt(i) == dependencyIndex
                        && (ancestor.Item.Data.Dependencies[i].LibraryRange.TypeConstraint & typeConstraint) != LibraryDependencyTarget.None)
                    {
                        return position;
                    }
                }
            }

            return -1;
        }

        /// <summary>
        /// Determines if a dependency is suppressed by a declaration with PrivateAssets=All, either its own or one by an ancestor.  Like the legacy resolver, a suppressed declaration only
        /// eclipses a dependency that shares a type constraint with it, so a suppressed package reference does not hide a project.
        /// </summary>
        private static bool IsSuppressedBy(Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> suppressions, LibraryDependencyIndex dependencyIndex, LibraryDependencyTarget typeConstraint)
        {
            return suppressions.TryGetValue(dependencyIndex, out LibraryDependencyTarget suppressedTypeConstraint)
                && (suppressedTypeConstraint & typeConstraint) != LibraryDependencyTarget.None;
        }

        /// <summary>
        /// Adds a suppressed dependency to a set of suppressions, combining its type constraint with that of any other declaration that suppresses it.
        /// </summary>
        private static void AddSuppression(Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> suppressions, LibraryDependencyIndex dependencyIndex, LibraryDependencyTarget typeConstraint)
        {
            suppressions.TryGetValue(dependencyIndex, out LibraryDependencyTarget existing);
            suppressions[dependencyIndex] = existing | typeConstraint;
        }

        /// <summary>
        /// Determines if a set of suppressions suppresses every dependency that another one does.
        /// </summary>
        private static bool SuppressesAll(Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> suppressions, Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> other)
        {
            foreach (KeyValuePair<LibraryDependencyIndex, LibraryDependencyTarget> suppression in other)
            {
                if (!suppressions.TryGetValue(suppression.Key, out LibraryDependencyTarget typeConstraint) || (typeConstraint & suppression.Value) != suppression.Value)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Finds the position of the nearest ancestor among the first items of a path, other than the project, that has the same name as a dependency, which like the legacy resolver
        /// makes the dependency a cycle on that path.
        /// </summary>
        /// <returns>The position of the ancestor in the path, or -1 if no ancestor has the name of the dependency.</returns>
        private static int FindCycle(Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex, LibraryRangeIndex[] path, int length, LibraryDependencyIndex dependencyIndex)
        {
            for (int position = length - 1; position > 0; position--)
            {
                if (itemsByRangeIndex[path[position]].LibraryDependencyIndex == dependencyIndex)
                {
                    return position;
                }
            }

            return -1;
        }

        /// <summary>
        /// Determines if a path contains an evicted range, any range that the evicted item replaced, or any item that was reached through them.
        /// </summary>
        private static bool ContainsEvictedRange(LibraryRangeIndex[] path, LibraryRangeIndex evictedLibraryRangeIndex, List<LibraryRangeIndex>? replacedRangeIndices, HashSet<LibraryRangeIndex>? reachedThroughEvictedRange = null)
        {
            if (path.Contains(evictedLibraryRangeIndex))
            {
                return true;
            }

            if (replacedRangeIndices != null)
            {
                foreach (LibraryRangeIndex replacedRangeIndex in replacedRangeIndices)
                {
                    if (path.Contains(replacedRangeIndex))
                    {
                        return true;
                    }
                }
            }

            if (reachedThroughEvictedRange != null)
            {
                foreach (LibraryRangeIndex libraryRangeIndex in path)
                {
                    if (reachedThroughEvictedRange.Contains(libraryRangeIndex))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Finds the centrally pinned items that were reached through an evicted range or any range that the evicted item replaced.  Centrally pinned items are queued with a path
        /// from the project, so whether they were reached through an evicted range is determined by their parents instead, which can themselves be centrally pinned items.
        /// </summary>
        /// <remarks>
        /// Only chosen items are considered, since any other centrally pinned item in <paramref name="itemsByRangeIndex" /> was evicted.  A chosen item with parents has no suppressions,
        /// so it is never replaced by an item with the same version.
        /// </remarks>
        /// <returns>A <see cref="HashSet{T}" /> of the <see cref="LibraryRangeIndex" /> of the items, or <see langword="null" /> if there are none.</returns>
        private static HashSet<LibraryRangeIndex>? FindPinnedItemsReachedThroughEvictedRange(Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> resolvedDependencyGraphItems, Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex, LibraryRangeIndex evictedLibraryRangeIndex, List<LibraryRangeIndex>? replacedRangeIndices)
        {
            HashSet<LibraryRangeIndex>? reachedThroughEvictedRange = null;
            bool found;

            do
            {
                found = false;

                foreach (ResolvedDependencyGraphItem item in resolvedDependencyGraphItems.Values)
                {
                    if (item.Parents == null || reachedThroughEvictedRange?.Contains(item.LibraryRangeIndex) == true)
                    {
                        continue;
                    }

                    foreach (LibraryRangeIndex parent in item.Parents)
                    {
                        if (parent == evictedLibraryRangeIndex
                            || replacedRangeIndices?.Contains(parent) == true
                            || reachedThroughEvictedRange?.Contains(parent) == true
                            || ContainsEvictedRange(itemsByRangeIndex[parent].Path, evictedLibraryRangeIndex, replacedRangeIndices, reachedThroughEvictedRange))
                        {
                            reachedThroughEvictedRange ??= new HashSet<LibraryRangeIndex>();
                            reachedThroughEvictedRange.Add(item.LibraryRangeIndex);
                            found = true;
                            break;
                        }
                    }
                }
            }
            while (found);

            return reachedThroughEvictedRange;
        }

        private static bool PathsAreEqual(ReadOnlySpan<LibraryRangeIndex> left, ReadOnlySpan<LibraryRangeIndex> right)
        {
            return MemoryMarshal.Cast<LibraryRangeIndex, int>(left).SequenceEqual(MemoryMarshal.Cast<LibraryRangeIndex, int>(right));
        }

        /// <summary>
        /// Indexes all central package versions if central transitive pinning is enabled.
        /// </summary>
        /// <param name="isCentralPackageTransitivePinningEnabled">Indicates whether or not central transitive pinning is enabled.</param>
        /// <param name="projectTargetFramework">The <see cref="TargetFrameworkInformation" /> of the project.</param>
        /// <returns>A <see cref="Dictionary{TKey, TValue}" /> of indexed version ranges by their <see cref="LibraryDependencyIndex" /> if central transitive pinning is enabled, otherwise <see langword="null" />.</returns>
        private Dictionary<LibraryDependencyIndex, VersionRange>? IndexPinnedPackageVersions(bool isCentralPackageTransitivePinningEnabled, TargetFrameworkInformation projectTargetFramework)
        {
            if (!isCentralPackageTransitivePinningEnabled)
            {
                return null;
            }

            Dictionary<LibraryDependencyIndex, VersionRange>? pinnedPackageVersions = new(capacity: projectTargetFramework.CentralPackageVersions.Count);

            foreach (KeyValuePair<string, CentralPackageVersion> item in projectTargetFramework.CentralPackageVersions.NoAllocEnumerate())
            {
                LibraryDependencyIndex libraryDependencyIndex = _indexingTable.Index(item.Value);

                pinnedPackageVersions[libraryDependencyIndex] = item.Value.VersionRange;
            }

            return pinnedPackageVersions;
        }

        private async Task<(Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> Items, bool IsSettled)> ResolveDependencyGraphItemsAsync(
            bool isCentralPackageTransitivePinningEnabled,
            FrameworkRuntimeDefinition pair,
            TargetFrameworkInformation projectTargetFramework,
            RuntimeGraph? runtimeGraph,
            Dictionary<LibraryDependencyIndex, VersionRange>? pinnedPackageVersions,
            DependencyGraphItem rootProjectDependencyGraphItem,
            RemoteWalkContext context,
            CancellationToken token)
        {
            if (CommandsEventSource.Instance.IsEnabled())
            {
                CommandsEventSource.Instance.DependencyGraphResolver_ResolveDependencyGraphItemsStart(_request.Project.FilePath, pair.ToString());
            }

            // Stores the resolved dependency graph items
            Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> resolvedDependencyGraphItems = new(ResolvedDependencyGraphItemDictionarySize);

            // Stores a list of direct package references by their LibraryDependencyIndex so that we can quickly determine if a transitive package can be ignored
            Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>? directPackageReferences = default;

            // Stores the queue of DependencyGraphItem objects to process
            Queue<DependencyGraphItem> dependencyGraphItemQueue = new(DependencyGraphItemQueueSize);

            // Stores any evictions to process
            Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions = new Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)>(EvictionsDictionarySize);

            string? findRuntimeIdentifier = string.IsNullOrWhiteSpace(pair.RuntimeIdentifier) ? null : pair.RuntimeIdentifier;

            // Stores the other paths to items whose children were only queued once, since their descendants can be eclipsed on one path but not on another
            AlternatePathTracker alternatePaths = new(
                libraryRange => ResolverUtility.FindLibraryCachedAsync(
                    libraryRange,
                    pair.Framework,
                    runtimeIdentifier: findRuntimeIdentifier,
                    pair.TargetAlias,
                    context,
                    token),
                _rootedDependencyPath);

            // Stores the chosen items whose children have been queued by their LibraryRangeIndex, which grows as needed since most graphs are small and a graph is resolved for every framework and runtime.
            // Evicted items are not removed, since they are only looked up by the ranges in the paths of items that were not evicted.
            Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex = new();

            // Keeps track of the number of times the entire walk is started over
            int restartCount = -1;

            // Keeps track of the total number of items that have been queued for processing
            int totalQueuedItemCount = 0;

            // Stores the evictions that the walk started over with, to detect when it would start over forever
            HashSet<string>? evictionStates = default;

            bool isSettled = true;

            // Used when logging package id specific messages, we need to know the target graph name
            string targetGraphName = pair.Name;

        StartOver:
            // Used to start over when a dependency has multiple descendants of an item to be evicted.
            //
            // Project
            // ├── A 1.0.0
            // │   └── B 1.0.0
            // │       └── C 1.0.0
            // │           └── D 1.0.0
            // └── X 2.0.0
            //     └── Y 2.0.0
            //         └── G 2.0.0
            //             └── B 2.0.0
            // The items are processed in the following order:
            // Chose A 1.0.0 and X 1.0.0
            // Chose B 1.0.0 and Y 2.0.0
            // Chose C 1.0.0 and G 2.0.0
            // Chose D 1.0.0 and B 2.0.0, but B 2.0.0 should evict C 1.0.0 and D 1.0.0
            //
            // In this case, the entire walk is started over and B 1.0.0 is left out of the graph, leading to C 1.0.0 and D 1.0.0 also being left out.
            //
            restartCount++;

            dependencyGraphItemQueue.Clear();
            resolvedDependencyGraphItems.Clear();
            alternatePaths.Clear();
            itemsByRangeIndex.Clear();

            dependencyGraphItemQueue.Enqueue(rootProjectDependencyGraphItem);

            while (dependencyGraphItemQueue.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                DependencyGraphItem currentDependencyGraphItem = dependencyGraphItemQueue.Dequeue();

                if (currentDependencyGraphItem.EvaluateCentralPin)
                {
                    if (alternatePaths.RequeueIfEclipsed(currentDependencyGraphItem, dependencyGraphItemQueue, evictions, itemsByRangeIndex, ref totalQueuedItemCount))
                    {
                        continue;
                    }

                    LibraryDependency pinnedDependency = new(currentDependencyGraphItem.LibraryDependency)
                    {
                        LibraryRange = new LibraryRange(currentDependencyGraphItem.LibraryDependency.LibraryRange)
                        {
                            VersionRange = pinnedPackageVersions![currentDependencyGraphItem.LibraryDependencyIndex],
                            TypeConstraint = LibraryDependencyTarget.Package,
                        },
                    };
                    HashSet<LibraryDependency>? pinnedRuntimeDependencies = null;
                    EvaluateRuntimeDependencies(ref pinnedDependency, runtimeGraph, pair.RuntimeIdentifier, ref pinnedRuntimeDependencies);
                    currentDependencyGraphItem = new DependencyGraphItem
                    {
                        LibraryDependency = pinnedDependency,
                        LibraryDependencyIndex = currentDependencyGraphItem.LibraryDependencyIndex,
                        LibraryRangeIndex = _indexingTable.Index(pinnedDependency.LibraryRange),
                        Parent = currentDependencyGraphItem.Parent,
                        Path = _rootedDependencyPath,
                        Suppressions = new Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>(),
                        IsCentrallyPinnedTransitivePackage = true,
                        RuntimeDependencies = pinnedRuntimeDependencies,
                        FindLibraryTask = ResolverUtility.FindLibraryCachedAsync(
                            pinnedDependency.LibraryRange,
                            pair.Framework,
                            runtimeIdentifier: findRuntimeIdentifier,
                            pair.TargetAlias,
                            context,
                            token),
                    };
                }

                // Determine if what is being processed is the root project itself which has different rules vs a transitive dependency
                bool isRootProject = currentDependencyGraphItem.LibraryDependencyIndex == LibraryDependencyIndex.Project;

                GraphItem<RemoteResolveResult> currentGraphItem = await currentDependencyGraphItem.GetGraphItemAsync(_request.Project.RestoreMetadata, projectTargetFramework.PackagesToPrune, IsNewerThanNET10(projectTargetFramework.FrameworkName!), isRootProject, targetGraphName, _logger);

                LibraryDependencyTarget typeConstraint = currentDependencyGraphItem.LibraryDependency.LibraryRange.TypeConstraint;
                if (evictions.TryGetValue(currentDependencyGraphItem.LibraryRangeIndex, out (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget) eviction))
                {
                    (LibraryRangeIndex[] evictedPath, LibraryDependencyIndex evictedDepIndex, LibraryDependencyTarget evictedTypeConstraint) = eviction;

                    // If we evicted this same version previously, but the type constraint of currentRef is more stringent (package), then do not skip the current item - this is the one we want.
                    // This is tricky. I don't really know what this means. Normally we'd key off of versions instead.
                    if (!((evictedTypeConstraint == LibraryDependencyTarget.PackageProjectExternal || evictedTypeConstraint == LibraryDependencyTarget.ExternalProject) &&
                        currentDependencyGraphItem.LibraryDependency.LibraryRange.TypeConstraint == LibraryDependencyTarget.Package))
                    {
                        continue;
                    }
                }

                // Determine if a dependency with the same name has not already been chosen
                if (!resolvedDependencyGraphItems.TryGetValue(currentDependencyGraphItem.LibraryDependencyIndex, out ResolvedDependencyGraphItem? chosenResolvedItem))
                {
                    // An item eclipsed by an ancestor is not chosen even when nothing with the same name is chosen, which happens when the version that ancestor declared was evicted
                    if (alternatePaths.RequeueIfEclipsed(currentDependencyGraphItem, dependencyGraphItemQueue, evictions, itemsByRangeIndex, ref totalQueuedItemCount))
                    {
                        continue;
                    }

                    // Create a resolved dependency graph item and add it to the list of chosen items
                    chosenResolvedItem = new ResolvedDependencyGraphItem(currentGraphItem, currentDependencyGraphItem, _indexingTable)
                    {
                        IsCentrallyPinnedTransitivePackage = currentDependencyGraphItem.IsCentrallyPinnedTransitivePackage,
                        IsRootPackageReference = currentDependencyGraphItem.IsRootPackageReference,
                        Suppressions = [currentDependencyGraphItem.Suppressions!],
                    };

                    resolvedDependencyGraphItems.Add(currentDependencyGraphItem.LibraryDependencyIndex, chosenResolvedItem);
                }
                else // A dependency with the same name has already been chosen so we need to decide what to do with it
                {
                    // Conflicts are decided by the versions the ranges resolved to rather than by the ranges themselves, since a range can resolve to a version above its lower bound
                    // when lower versions are unavailable, a range without a lower bound resolves to the lowest version, and a project resolves to its own version.
                    int versionComparison = VersionComparer.Default.Compare(currentGraphItem.Key.Version, chosenResolvedItem.Item.Key.Version);

                    // The current item has a greater version, determine if the current item should be chosen instead.  An item with the same version but a different type, like a
                    // project and a package or an unresolved item, is handled like any other item with the same version, since the legacy resolver keeps both items of any pair of
                    // types with the same version that are not eclipsed, so the analyzer creates the graph like the legacy resolver does whichever of them is chosen.
                    if (versionComparison > 0)
                    {
                        // The current item is skipped if any ancestor other than its parent declares the same dependency, even when the version that ancestor declared was not chosen.
                        // It is queued again only under alternate paths that replace the part of its path containing the nearest of those ancestors, since any alternate path above
                        // that ancestor would still be eclipsed by it.  Dependencies declared by the same parent do not eclipse each other, so the higher version is chosen.
                        if (alternatePaths.RequeueIfEclipsed(currentDependencyGraphItem, dependencyGraphItemQueue, evictions, itemsByRangeIndex, ref totalQueuedItemCount))
                        {
                            continue;
                        }

                        // Remove the chosen item
                        resolvedDependencyGraphItems.Remove(currentDependencyGraphItem.LibraryDependencyIndex);

                        // Record an eviction for the item we are replacing.  The eviction path is for the current item.
                        LibraryRangeIndex evictedLibraryRangeIndex = chosenResolvedItem.LibraryRangeIndex;
                        List<LibraryRangeIndex>? replacedRangeIndices = chosenResolvedItem.ReplacedRangeIndices;

                        bool shouldStartOver = false;

                        // To "evict" a chosen item, we need to also remove all of its transitive children from the chosen list.
                        HashSet<LibraryRangeIndex>? evicteesToRemove = default;

                        // Centrally pinned items are queued with a path from the project, so the items they were reached through can only be found from their parents
                        HashSet<LibraryRangeIndex>? reachedThroughEvictedRange = isCentralPackageTransitivePinningEnabled
                            ? FindPinnedItemsReachedThroughEvictedRange(resolvedDependencyGraphItems, itemsByRangeIndex, evictedLibraryRangeIndex, replacedRangeIndices)
                            : null;

                        foreach (KeyValuePair<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictee in evictions)
                        {
                            (LibraryRangeIndex[] evicteePath, _, _) = evictee.Value;

                            // An eviction by a descendant of the evicted item is undone, even when the evicted range has the same name as the current item, since the walk
                            // after starting over evicts it again or, when it would start over forever, the graph is created like the legacy resolver creates it.
                            if (ContainsEvictedRange(evicteePath, evictedLibraryRangeIndex, replacedRangeIndices, reachedThroughEvictedRange))
                            {
                                evicteesToRemove ??= new HashSet<LibraryRangeIndex>();

                                evicteesToRemove.Add(evictee.Key);
                            }
                        }

                        if (evicteesToRemove != null)
                        {
                            foreach (LibraryRangeIndex evicteeToRemove in evicteesToRemove)
                            {
                                evictions.Remove(evicteeToRemove);

                                // Indicate that we can't simply evict this item and instead we need to start over knowing that this item should be skipped
                                shouldStartOver = true;
                            }
                        }

                        foreach (KeyValuePair<LibraryDependencyIndex, ResolvedDependencyGraphItem> chosenItem in resolvedDependencyGraphItems)
                        {
                            if (ContainsEvictedRange(chosenItem.Value.Path, evictedLibraryRangeIndex, replacedRangeIndices, reachedThroughEvictedRange)
                                || reachedThroughEvictedRange?.Contains(chosenItem.Value.LibraryRangeIndex) == true)
                            {
                                // Indicate that we can't simply evict this item and instead we need to start over knowing that this item should be skipped
                                shouldStartOver = true;
                                break;
                            }
                        }

                        // Add the eviction to be used later
                        (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget) newEviction = (DependencyGraphItemIndexer.CreatePathToRef(currentDependencyGraphItem.Path, currentDependencyGraphItem.LibraryRangeIndex), currentDependencyGraphItem.LibraryDependencyIndex, chosenResolvedItem.LibraryDependency.LibraryRange.TypeConstraint);

                        evictions[evictedLibraryRangeIndex] = newEviction;

                        if (replacedRangeIndices != null)
                        {
                            // Ranges that resolved to the same version were replaced by the evicted item, and they are evicted with it
                            foreach (LibraryRangeIndex replacedRangeIndex in replacedRangeIndices)
                            {
                                evictions[replacedRangeIndex] = newEviction;
                            }
                        }

                        if (shouldStartOver)
                        {
                            // The walk after starting over only depends on the evictions, so if they are the same as when it started over before, it would start over forever.
                            // The walk stops instead and the graph is created like the legacy resolver creates it.
                            evictionStates ??= new HashSet<string>(StringComparer.Ordinal);

                            if (!evictionStates.Add(GetEvictionsState(evictions)))
                            {
                                isSettled = false;
                                break;
                            }

                            goto StartOver;
                        }

                        // Add the item to the list of chosen items
                        chosenResolvedItem = new ResolvedDependencyGraphItem(currentGraphItem, currentDependencyGraphItem, _indexingTable)
                        {
                            IsCentrallyPinnedTransitivePackage = currentDependencyGraphItem.IsCentrallyPinnedTransitivePackage,
                            IsRootPackageReference = currentDependencyGraphItem.IsRootPackageReference,
                            Suppressions = [currentDependencyGraphItem.Suppressions!],
                        };

                        resolvedDependencyGraphItems.Add(currentDependencyGraphItem.LibraryDependencyIndex, chosenResolvedItem);

                        // Recreate the queue but leave out any items that are children of the chosen item that was just removed which essentially evicts unprocessed children from the queue
                        Queue<DependencyGraphItem> newDependencyGraphItemQueue = new(DependencyGraphItemQueueSize);

                        while (dependencyGraphItemQueue.Count > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            DependencyGraphItem item = dependencyGraphItemQueue.Dequeue();

                            // A centrally pinned item queued by an evicted item is evicted with it, even though its path starts at the project
                            if (!ContainsEvictedRange(item.Path, evictedLibraryRangeIndex, replacedRangeIndices, reachedThroughEvictedRange)
                                && !(item.IsCentrallyPinnedTransitivePackage
                                    && !item.IsRootPackageReference
                                    && (item.Parent == evictedLibraryRangeIndex || replacedRangeIndices?.Contains(item.Parent) == true)))
                            {
                                newDependencyGraphItemQueue.Enqueue(item);
                            }
                        }

                        dependencyGraphItemQueue = newDependencyGraphItemQueue;
                    }
                    // The current item has a lower version.  A later higher version below the current item's parent is eclipsed by that parent's declaration, which FindDeclaringAncestor finds.
                    else if (versionComparison < 0)
                    {
                        // Do not process this item
                        continue;
                    }
                    else // The current item and chosen item have the same version
                    {
                        // Keep track of the parents of this item if it is centrally pinned
                        chosenResolvedItem.AddParent(currentDependencyGraphItem.Parent);

                        // An item eclipsed by an ancestor never replaces the chosen item or walks its children along its path
                        if (alternatePaths.RequeueIfEclipsed(currentDependencyGraphItem, dependencyGraphItemQueue, evictions, itemsByRangeIndex, ref totalQueuedItemCount))
                        {
                            continue;
                        }

                        bool isEqualOrSuperSetDisposition = false;
                        foreach (Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> chosenDependencyGraphItemSuppression in chosenResolvedItem.Suppressions)
                        {
                            if (SuppressesAll(currentDependencyGraphItem.Suppressions!, chosenDependencyGraphItemSuppression))
                            {
                                isEqualOrSuperSetDisposition = true;
                            }
                        }

                        if (isEqualOrSuperSetDisposition)
                        {
                            // Do not process the current item if it suppresses everything that the chosen item was walked with, since its children are already queued with fewer
                            // suppressions, but remember this path since a descendant that was skipped because of an ancestor on another path can still be reached along it.
                            totalQueuedItemCount += alternatePaths.Add(chosenResolvedItem, currentDependencyGraphItem.Path, currentDependencyGraphItem.Suppressions!, dependencyGraphItemQueue, evictions, itemsByRangeIndex);

                            continue;
                        }

                        // Replace the chosen item with the current item and process its children with the combined list of suppressions.  No set in the list suppresses all of the
                        // current item's set, so an empty set is only ever added first, and every later item then suppresses at least as much as it.
                        resolvedDependencyGraphItems.Remove(currentDependencyGraphItem.LibraryDependencyIndex);

                        chosenResolvedItem = new ResolvedDependencyGraphItem(currentGraphItem, currentDependencyGraphItem, _indexingTable)
                        {
                            IsCentrallyPinnedTransitivePackage = chosenResolvedItem.IsCentrallyPinnedTransitivePackage,
                            IsRootPackageReference = chosenResolvedItem.IsRootPackageReference,
                            ReplacedRangeIndices = chosenResolvedItem.GetRangeIndicesToReplace(currentDependencyGraphItem.LibraryRangeIndex),
                            Suppressions = [currentDependencyGraphItem.Suppressions!, .. chosenResolvedItem.Suppressions],
                        };

                        resolvedDependencyGraphItems.Add(currentDependencyGraphItem.LibraryDependencyIndex, chosenResolvedItem);
                    }
                }

                // Keep track of the items whose children are queued so that their declared dependencies can be found from a descendant's path
                itemsByRangeIndex[chosenResolvedItem.LibraryRangeIndex] = chosenResolvedItem;

                // Determine the list of root dependencies if the current item is the project, this is used for a faster lookup later to determine if a transitive dependency
                // should be ignored when there is a direct dependency.
                if (isRootProject)
                {
                    directPackageReferences = new Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>(capacity: chosenResolvedItem.Item.Data.Dependencies.Count);

                    for (int i = 0; i < chosenResolvedItem.Item.Data.Dependencies.Count; i++)
                    {
                        LibraryDependency rootLibraryDependency = chosenResolvedItem.Item.Data.Dependencies[i];

                        if (rootLibraryDependency.LibraryRange.TypeConstraintAllows(LibraryDependencyTarget.Package))
                        {
                            directPackageReferences![chosenResolvedItem.GetDependencyIndexForDependencyAt(i)] = rootLibraryDependency.LibraryRange.TypeConstraint;
                        }
                        else
                        {
                            // Like the legacy resolver, a project reference replaces the central package version with the same name, so that package is not pinned
                            pinnedPackageVersions?.Remove(chosenResolvedItem.GetDependencyIndexForDependencyAt(i));
                        }
                    }
                }

                Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>? suppressions = default;

                // Only gather suppressed dependencies if the current item is not the root project
                if (!isRootProject)
                {
                    // If this is not the root project, loop through the dependencies and keep track of which ones have PrivateAssets=All which we consider a "suppression"
                    for (int i = 0; i < chosenResolvedItem.Item.Data.Dependencies.Count; i++)
                    {
                        LibraryDependency dependency = chosenResolvedItem.Item.Data.Dependencies[i];
                        LibraryDependencyIndex chosenResolvedItemChildLibraryDependencyIndex = chosenResolvedItem.GetDependencyIndexForDependencyAt(i);

                        // Suppress this dependency if PrivateAssets is set to "All", even without a version, since like the legacy resolver it still eclipses the same package below it
                        if (dependency.SuppressParent == LibraryIncludeFlags.All)
                        {
                            suppressions ??= new Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>(capacity: chosenResolvedItem.Item.Data.Dependencies.Count - i);

                            AddSuppression(suppressions, chosenResolvedItemChildLibraryDependencyIndex, dependency.LibraryRange.TypeConstraint);
                        }
                    }
                }

                // The list of suppressions should be an aggregate of all parent item's suppressions so add the parent suppressions to the list, otherwise just use the current item's suppressions
                if (suppressions != null)
                {
                    if (currentDependencyGraphItem.Suppressions != null)
                    {
                        foreach (KeyValuePair<LibraryDependencyIndex, LibraryDependencyTarget> suppression in currentDependencyGraphItem.Suppressions)
                        {
                            AddSuppression(suppressions, suppression.Key, suppression.Value);
                        }
                    }
                }
                else
                {
                    suppressions = currentDependencyGraphItem.Suppressions;
                }

                // Loop through the dependencies now that we know which ones to suppress
                LibraryRangeIndex[]? childPath = null;

                for (int i = 0; i < chosenResolvedItem.Item.Data.Dependencies.Count; i++)
                {
                    LibraryDependency childDependency = chosenResolvedItem.Item.Data.Dependencies[i];
                    LibraryDependencyIndex childLibraryDependencyIndex = chosenResolvedItem.GetDependencyIndexForDependencyAt(i);

                    if (childLibraryDependencyIndex == LibraryDependencyIndex.Project || childLibraryDependencyIndex == currentDependencyGraphItem.LibraryDependencyIndex)
                    {
                        // Skip any dependency with the same name as the project or the current item since it is a cycle on every path, which is reported by the analyzer
                        continue;
                    }

                    // A dependency with the same name as an ancestor is a cycle on this path, but not on an alternate path that replaces the part of it with that ancestor
                    int cyclePosition = FindCycle(itemsByRangeIndex, currentDependencyGraphItem.Path, currentDependencyGraphItem.Path.Length, childLibraryDependencyIndex);

                    LibraryRangeIndex childLibraryRangeIndex = chosenResolvedItem.GetRangeIndexForDependencyAt(i);
                    bool isPackage = childDependency.LibraryRange.TypeConstraintAllows(LibraryDependencyTarget.Package);
                    bool isRootPackageReference = (currentDependencyGraphItem.LibraryDependencyIndex == LibraryDependencyIndex.Project) && isPackage;
                    bool isCentrallyPinnedTransitiveDependency = isCentralPackageTransitivePinningEnabled
                        && isPackage
                        && pinnedPackageVersions!.ContainsKey(childLibraryDependencyIndex);
                    bool evaluateCentralPin = isCentrallyPinnedTransitiveDependency && !isRootPackageReference;

                    // Skip this dependency if:
                    // 1. the VersionRange is null
                    // 2. It is PrivateAssets=All, or an ancestor declares it with PrivateAssets=All and a type constraint that eclipses it.  A centrally pinned package has no suppressions
                    //    since it is promoted to the project, so none of its dependencies are skipped this way.  For a cycle, only its own declaration is considered, since the
                    //    ancestors that declare it are only found on the alternate path.
                    // 3. This child is not a direct package reference and there is already a direct package reference to it that allows the same type, since a package-only reference does not eclipse a project
                    if ((childDependency.LibraryRange.VersionRange == null && !evaluateCentralPin)
                        || (cyclePosition < 0
                            ? IsSuppressedBy(suppressions!, childLibraryDependencyIndex, childDependency.LibraryRange.TypeConstraint)
                            : childDependency.SuppressParent == LibraryIncludeFlags.All)
                        || (!isRootPackageReference
                            && directPackageReferences!.TryGetValue(childLibraryDependencyIndex, out LibraryDependencyTarget directTypeConstraint)
                            && (directTypeConstraint & childDependency.LibraryRange.TypeConstraint) != LibraryDependencyTarget.None))
                    {
                        continue;
                    }

                    // See if a dependency with the same version and no suppressions has already been resolved.  If so, its children have already been added to the queue, so remember
                    // this path in case it changes how they are resolved.  A path where an ancestor declares this dependency is eclipsed, so it is queued and handled like any other
                    // eclipsed item, which is queued again along the alternate paths of the items below that ancestor.
                    if (cyclePosition < 0
                        && !evaluateCentralPin
                        && resolvedDependencyGraphItems.TryGetValue(childLibraryDependencyIndex, out ResolvedDependencyGraphItem? childResolvedDependencyGraphItem)
                        && childResolvedDependencyGraphItem.LibraryRangeIndex == childLibraryRangeIndex
                        && childResolvedDependencyGraphItem.LibraryDependency.LibraryRange.TypeConstraint == childDependency.LibraryRange.TypeConstraint
                        && childResolvedDependencyGraphItem.Suppressions[0].Count == 0
                        && FindDeclaringAncestor(itemsByRangeIndex, childPath ??= DependencyGraphItemIndexer.CreatePathToRef(currentDependencyGraphItem.Path, currentDependencyGraphItem.LibraryRangeIndex), childLibraryDependencyIndex, childDependency.LibraryRange.TypeConstraint) < 0)
                    {
                        // Keep track of the parents of this item if it is centrally pinned
                        childResolvedDependencyGraphItem.AddParent(currentDependencyGraphItem.LibraryRangeIndex);

                        totalQueuedItemCount += alternatePaths.Add(childResolvedDependencyGraphItem, childPath, suppressions!, dependencyGraphItemQueue, evictions, itemsByRangeIndex);

                        continue;
                    }

                    HashSet<LibraryDependency>? runtimeDependencies = default;

                    // Like legacy, runtime redirects apply to the pinned range, not before pinning.
                    if (!evaluateCentralPin && EvaluateRuntimeDependencies(ref childDependency, runtimeGraph, pair.RuntimeIdentifier, ref runtimeDependencies))
                    {
                        childLibraryRangeIndex = _indexingTable.Index(childDependency.LibraryRange);
                        chosenResolvedItem.SetRangeIndexForDependencyAt(i, childLibraryRangeIndex);
                    }

                    // Create a DependencyGraphItem and add it to the queue for processing
                    DependencyGraphItem dependencyGraphItem = new()
                    {
                        LibraryDependency = childDependency,
                        LibraryDependencyIndex = childLibraryDependencyIndex,
                        LibraryRangeIndex = childLibraryRangeIndex,
                        Path = cyclePosition < 0 && isRootPackageReference ? _rootedDependencyPath : childPath ??= DependencyGraphItemIndexer.CreatePathToRef(currentDependencyGraphItem.Path, currentDependencyGraphItem.LibraryRangeIndex),
                        Parent = currentDependencyGraphItem.LibraryRangeIndex,
                        Suppressions = suppressions,
                        IsRootPackageReference = isRootPackageReference,
                        IsCentrallyPinnedTransitivePackage = isCentrallyPinnedTransitiveDependency && isRootPackageReference,
                        EvaluateCentralPin = evaluateCentralPin,
                        RuntimeDependencies = runtimeDependencies,
                        FindLibraryTask = cyclePosition < 0 && !evaluateCentralPin
                            ? ResolverUtility.FindLibraryCachedAsync(
                                childDependency.LibraryRange,
                                pair.Framework,
                                runtimeIdentifier: findRuntimeIdentifier,
                                pair.TargetAlias,
                                context,
                                token)
                            : null,
                    };

                    if (cyclePosition >= 0)
                    {
                        // Like an eclipsed item, the cycle is queued again under the alternate paths of the items below the ancestor with its name
                        totalQueuedItemCount += alternatePaths.Requeue(dependencyGraphItem, cyclePosition, dependencyGraphItemQueue, evictions, itemsByRangeIndex);
                        continue;
                    }

                    dependencyGraphItemQueue.Enqueue(dependencyGraphItem);
                    totalQueuedItemCount++;
                }
            }

            if (CommandsEventSource.Instance.IsEnabled())
            {
                CommandsEventSource.Instance.DependencyGraphResolver_ResolveDependencyGraphItemsStop(_request.Project.FilePath, pair.ToString(), resolvedDependencyGraphItems.Count, restartCount, totalQueuedItemCount);
            }

            return (resolvedDependencyGraphItems, isSettled);
        }

        /// <summary>
        /// Gets a string that is equal for two sets of evictions if and only if they have the same evicted ranges, evicted along the same paths to the same winning ranges by the
        /// same dependencies with the same type constraints.
        /// </summary>
        /// <remarks>
        /// The walk after starting over only depends on the evictions, so when the string repeats, the walk would start over forever.
        /// </remarks>
        private static string GetEvictionsState(Dictionary<LibraryRangeIndex, (LibraryRangeIndex[] Path, LibraryDependencyIndex DependencyIndex, LibraryDependencyTarget TypeConstraint)> evictions)
        {
            StringBuilder state = new();

            foreach (KeyValuePair<LibraryRangeIndex, (LibraryRangeIndex[] Path, LibraryDependencyIndex DependencyIndex, LibraryDependencyTarget TypeConstraint)> eviction in evictions.OrderBy(eviction => eviction.Key))
            {
                state.Append((int)eviction.Key).Append(':').Append((int)eviction.Value.DependencyIndex).Append(':').Append((int)eviction.Value.TypeConstraint);

                // The path ends with the winning range
                foreach (LibraryRangeIndex libraryRangeIndex in eviction.Value.Path)
                {
                    state.Append(',').Append((int)libraryRangeIndex);
                }

                state.Append(';');
            }

            return state.ToString();
        }

        private static bool IsNewerThanNET10(NuGetFramework frameworkName)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(frameworkName.Framework, FrameworkConstants.FrameworkIdentifiers.NetCoreApp))
            {
                return frameworkName.Version.Major >= 10;
            }
            return false;
        }

        /// <summary>
        /// Attempts to get a runtime graph for the specified target framework.
        /// </summary>
        /// <param name="localRepositories">A <see cref="List{T}" /> containing <see cref="NuGetv3LocalRepository" /> objects to find local packages in.</param>
        /// <param name="graphsByTargetAlias">A <see cref="Dictionary{TKey, TValue}" /> containing the dependency graphs by target alias.</param>
        /// <param name="frameworkRuntimeDefinition">The <see cref="FrameworkRuntimeDefinition" /> representing the current target framework and runtime identifier for which to get a runtime graph.</param>
        /// <param name="projectTargetFramework">The <see cref="TargetFrameworkInformation" /> containing target framework information for the project.</param>
        /// <param name="runtimeGraph">Receives the <see cref="RuntimeGraph" /> for the <see cref="FrameworkRuntimeDefinition" /> if one was found, otherwise <see langword="null" />.</param>
        /// <returns><see langword="true" /> if a runtime was found, otherwise <see langword="false" />.</returns>
        private bool TryGetRuntimeGraph(List<NuGetv3LocalRepository> localRepositories, Dictionary<string, RestoreTargetGraph> graphsByTargetAlias, FrameworkRuntimeDefinition frameworkRuntimeDefinition, TargetFrameworkInformation projectTargetFramework, [NotNullWhen(true)] out RuntimeGraph? runtimeGraph)
        {
            runtimeGraph = null;

            if (string.IsNullOrEmpty(frameworkRuntimeDefinition.RuntimeIdentifier) || !graphsByTargetAlias.TryGetValue(frameworkRuntimeDefinition.TargetAlias, out RestoreTargetGraph? restoreTargetGraphForTargetFramework))
            {
                // If this pair has no runtime or there is no corresponding RID-less dependency graph for the target framework, there is no runtime graph
                return false;
            }

            // Get the path to the runtime graph for the project and target framework
            string? runtimeGraphPath = projectTargetFramework.RuntimeIdentifierGraphPath;

            // Load the runtime graph for the project if one is specified
            RuntimeGraph? projectProviderRuntimeGraph = string.IsNullOrWhiteSpace(runtimeGraphPath) ? default : ProjectRestoreCommand.GetRuntimeGraph(runtimeGraphPath, _logger);

            // Gets a merged runtime graph for the project and target framework
            runtimeGraph = ProjectRestoreCommand.GetRuntimeGraph(restoreTargetGraphForTargetFramework, localRepositories, projectRuntimeGraph: projectProviderRuntimeGraph, _logger);

            return true;
        }
    }
}
