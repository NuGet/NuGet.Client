// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.DependencyResolver;
using NuGet.LibraryModel;
using NuGet.ProjectModel;
using NuGet.RuntimeModel;
using NuGet.Versioning;

namespace NuGet.Commands
{
    internal sealed partial class DependencyGraphResolver
    {
        private sealed class SharedGraph
        {
            public HashSet<GraphItem<RemoteResolveResult>> Flattened { get; }
            public HashSet<LibraryRange> Unresolved { get; }
            public HashSet<ResolvedDependencyKey> ResolvedDependencies { get; }
            public List<ResolverConflict> Conflicts { get; }
            public HashSet<RemoteMatch> Install { get; }
            public GraphNode<RemoteResolveResult> Root { get; }

            public SharedGraph(
                (HashSet<GraphItem<RemoteResolveResult>> Flattened, HashSet<LibraryRange> Unresolved, HashSet<ResolvedDependencyKey> ResolvedDependencies) reducedGraph,
                Dictionary<string, List<(LibraryIdentity Requestor, LibraryRange Range)>> requests,
                HashSet<RemoteMatch> install,
                GraphNode<RemoteResolveResult> root)
            {
                (Flattened, Unresolved, ResolvedDependencies) = reducedGraph;
                Conflicts = new List<ResolverConflict>(requests.Count);
                foreach (KeyValuePair<string, List<(LibraryIdentity Requestor, LibraryRange Range)>> request in requests)
                {
                    List<ResolverRequest> ranges = new(request.Value.Count);
                    foreach ((LibraryIdentity requestor, LibraryRange range) in request.Value)
                    {
                        ranges.Add(new ResolverRequest(requestor, range));
                    }
                    Conflicts.Add(new ResolverConflict(request.Key, ranges));
                }
                Install = install;
                Root = root;
            }
        }

        /// <summary>
        /// Gets the callback that tests use to compare the predictions of the analyzer with the legacy resolver. When it is set, the analyzer calls it for every graph with a new
        /// copy of the tree that the legacy resolver creates, whether a name has unresolved items with different ranges in it, whether a name might have more than one item in
        /// it, whether the legacy resolver might leave items unsettled, whether a name has two items with the same version in it, whether the legacy resolver accepts or
        /// rejects every item in it, whether a name has unresolved items with different ranges that it does not reject, the selected items, which must be the items that it
        /// accepts when it settles, and whether the walk that selected them was left unsettled, so the tree is created regardless.
        /// </summary>
        internal static AsyncLocal<Action<GraphNode<RemoteResolveResult>, bool, bool, bool, bool, bool, bool, IReadOnlyCollection<LibraryIdentity>, bool, bool, IReadOnlyList<(LibraryRange Range, LibraryIdentity Identity, bool IsCentral, Disposition Disposition)>, (HashSet<GraphItem<RemoteResolveResult>> Flattened, HashSet<LibraryRange> Unresolved, HashSet<ResolvedDependencyKey> ResolvedDependencies), Dictionary<string, List<(LibraryIdentity Requestor, LibraryRange Range)>>, AnalyzeResult<RemoteResolveResult>, Dictionary<string, (LibraryIdentity Identity, bool IsCentral, string Path)>, (List<VersionConflictResult<RemoteResolveResult>> Conflicts, List<DowngradeResult<RemoteResolveResult>> Downgrades)>?> LegacyTreeObserver { get; } = new();

        /// <summary>
        /// Finds the cycles, version conflicts, and downgrades of a resolved graph.
        /// </summary>
        /// <remarks>
        /// The results are the same as analyzing the tree of declared dependencies that <see cref="RemoteDependencyWalker" /> creates, where a dependency is walked unless an
        /// ancestor is or declares a dependency with the same name. The subtree under an item only depends on the answers that its ancestors give to the dependencies declared
        /// in the subtree, so each subtree is computed once for each distinct set of answers and shared by every position where the ancestors give the same answers.
        /// Detailed graphs are materialized from the analyzed shared nodes when required.
        /// </remarks>
        private sealed class DependencyGraphAnalyzer
        {
            private const byte Acceptable = 0;
            private const byte Eclipsed = 1;
            private const byte PotentiallyDowngraded = 2;
            private const byte Cycle = 3;
            private const byte ResultMask = 3;
            private const byte CentralTransitiveMark = 4;

            private readonly FrameworkRuntimeDefinition _frameworkRuntimeDefinition;
            private readonly string? _runtimeIdentifier;
            private readonly RuntimeGraph? _runtimeGraph;
            private readonly RemoteWalkContext _context;
            private readonly ProjectRestoreMetadata _projectRestoreMetadata;
            private readonly IReadOnlyDictionary<string, PrunePackageReference> _packagesToPrune;
            private readonly CancellationToken _token;

            private readonly Dictionary<LibraryRange, ItemInfo> _itemsByDeclaredRange;
            private readonly Dictionary<LibraryRange, ItemInfo> _itemsByRange;

            private readonly Dictionary<string, GraphItem<RemoteResolveResult>> _selected;

            /// <summary>
            /// The entries whose subtrees are being computed, which is reused by <see cref="GetEntryAsync" /> to avoid allocating for each entry.
            /// </summary>
            private PendingEntry[] _pending = new PendingEntry[16];

            /// <summary>
            /// The items of the children of the entry that is being started, which is reused by <see cref="StartEntry" />.
            /// </summary>
            private readonly List<ItemInfo> _childInfos = new();

            /// <summary>
            /// The names that the ancestors of an entry answer, which is reused by <see cref="GivesSameAnswers" />.
            /// </summary>
            private readonly HashSet<string> _answeredNames = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>
            /// The traversal stack, reused by dependency queries and result analysis.
            /// </summary>
            private readonly Stack<(Entry Entry, int NextChild)> _traversal = new();

            /// <summary>
            /// The ancestors of the entry that is being started that answer each name, from the farthest to the nearest, which is maintained by <see cref="GetEntryAsync" />.
            /// </summary>
            private readonly Dictionary<string, List<Frame>> _framesByName = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>
            /// The last comparison of <see cref="CollectQueries" />, which marks the entries that it visited.
            /// </summary>
            private int _queryMark;

            /// <summary>
            /// The number of items that were selected, which presizes the collections of items and entries.
            /// </summary>
            private readonly int _capacity;

            private DependencyGraphAnalyzer(
                FrameworkRuntimeDefinition frameworkRuntimeDefinition,
                RuntimeGraph? runtimeGraph,
                RemoteWalkContext context,
                ProjectRestoreMetadata projectRestoreMetadata,
                IReadOnlyDictionary<string, PrunePackageReference> packagesToPrune,
                int capacity,
                CancellationToken token)
            {
                _frameworkRuntimeDefinition = frameworkRuntimeDefinition;
                _runtimeIdentifier = string.IsNullOrWhiteSpace(frameworkRuntimeDefinition.RuntimeIdentifier) ? null : frameworkRuntimeDefinition.RuntimeIdentifier;
                _runtimeGraph = runtimeGraph;
                _context = context;
                _projectRestoreMetadata = projectRestoreMetadata;
                _packagesToPrune = packagesToPrune;
                _token = token;
                _capacity = capacity;

                // Most items are found by one range, so presizing for the selected items avoids growing the dictionaries
                _selected = new Dictionary<string, GraphItem<RemoteResolveResult>>(capacity, StringComparer.OrdinalIgnoreCase);
                _itemsByRange = new Dictionary<LibraryRange, ItemInfo>(capacity);
                _itemsByDeclaredRange = _runtimeGraph == null || _runtimeIdentifier == null ? new Dictionary<LibraryRange, ItemInfo>() : new Dictionary<LibraryRange, ItemInfo>(capacity);
            }

            private enum NodeKind : byte
            {
                /// <summary>
                /// A transitive dependency, which does not walk dependencies with PrivateAssets=All.
                /// </summary>
                Normal,

                /// <summary>
                /// The project.
                /// </summary>
                Root,

                /// <summary>
                /// A centrally managed version that is added under the project because a transitive dependency was eclipsed by it.
                /// </summary>
                CentralTransitive,
            }

            private enum PotentialDowngrade : byte
            {
                Unknown,
                No,
                Yes,
            }

            /// <summary>
            /// Analyzes a resolved graph.
            /// </summary>
            /// <param name="projectItem">The <see cref="GraphItem{TItem}" /> of the project.</param>
            /// <param name="projectRange">The <see cref="LibraryRange" /> of the project.</param>
            /// <param name="selectedItems">The items that were selected for the resolved graph.</param>
            /// <param name="createLegacyTree">A <see langword="bool" /> indicating whether to create the tree that the legacy resolver creates even if it would settle every item in it.</param>
            /// <returns>The analyzer result, central transitive suppressions, include-flag root, and standalone shared graph.</returns>
            public static async Task<(
                AnalyzeResult<RemoteResolveResult> Result,
                Dictionary<string, LibraryIncludeFlags>? CentralTransitiveSuppressions,
                GraphNode<RemoteResolveResult>? IncludeFlagRoot,
                SharedGraph? SharedGraph)> AnalyzeAsync(
                GraphItem<RemoteResolveResult> projectItem,
                LibraryRange projectRange,
                HashSet<GraphItem<RemoteResolveResult>> selectedItems,
                FrameworkRuntimeDefinition frameworkRuntimeDefinition,
                RuntimeGraph? runtimeGraph,
                RemoteWalkContext context,
                ProjectRestoreMetadata projectRestoreMetadata,
                IReadOnlyDictionary<string, PrunePackageReference> packagesToPrune,
                IReadOnlyDictionary<string, CentralPackageVersion>? pinnedPackageVersions,
                HashSet<ResolvedDependencyKey> resolvedDependencies,
                HashSet<LibraryRange> unresolvedDependencies,
                bool createLegacyTree,
                CancellationToken token)
            {
                int capacity = selectedItems.Count;
                DependencyGraphAnalyzer analyzer = new(frameworkRuntimeDefinition, runtimeGraph, context, projectRestoreMetadata, packagesToPrune, capacity, token);

                foreach (GraphItem<RemoteResolveResult> selectedItem in selectedItems)
                {
                    analyzer._selected[selectedItem.Key.Name] = selectedItem;
                }

                return await analyzer.AnalyzeAsync(projectItem, new ItemInfo(projectRange, AddPinnedPackageVersions(projectItem, pinnedPackageVersions)), selectedItems, resolvedDependencies, unresolvedDependencies, createLegacyTree);
            }

            /// <summary>
            /// Adds the centrally managed versions that are not dependencies of the project, which eclipse transitive dependencies with the same name.
            /// </summary>
            private static GraphItem<RemoteResolveResult> AddPinnedPackageVersions(GraphItem<RemoteResolveResult> projectItem, IReadOnlyDictionary<string, CentralPackageVersion>? pinnedPackageVersions)
            {
                if (pinnedPackageVersions == null || pinnedPackageVersions.Count == 0)
                {
                    return projectItem;
                }

                List<LibraryDependency> dependencies = projectItem.Data.Dependencies;
                HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

                foreach (LibraryDependency dependency in dependencies)
                {
                    names.Add(dependency.Name);
                }

                List<LibraryDependency> dependenciesWithPins = new(dependencies.Count + pinnedPackageVersions.Count);
                dependenciesWithPins.AddRange(dependencies);

                foreach (KeyValuePair<string, CentralPackageVersion> pinnedPackageVersion in pinnedPackageVersions)
                {
                    if (names.Contains(pinnedPackageVersion.Key))
                    {
                        continue;
                    }

                    dependenciesWithPins.Add(new LibraryDependency()
                    {
                        LibraryRange = new LibraryRange(pinnedPackageVersion.Value.Name, pinnedPackageVersion.Value.VersionRange, LibraryDependencyTarget.Package),
                        VersionCentrallyManaged = true,
                        ReferenceType = LibraryDependencyReferenceType.None,
                    });
                }

                return new GraphItem<RemoteResolveResult>(projectItem.Key)
                {
                    Data = new RemoteResolveResult
                    {
                        Match = projectItem.Data.Match,
                        Dependencies = dependenciesWithPins,
                    },
                };
            }

            private async Task<(
                AnalyzeResult<RemoteResolveResult>,
                Dictionary<string, LibraryIncludeFlags>?,
                GraphNode<RemoteResolveResult>?,
                SharedGraph?)> AnalyzeAsync(
                GraphItem<RemoteResolveResult> projectItem,
                ItemInfo projectInfo,
                HashSet<GraphItem<RemoteResolveResult>> selectedItems,
                HashSet<ResolvedDependencyKey> resolvedDependencies,
                HashSet<LibraryRange> unresolvedDependencies,
                bool createLegacyTree)
            {
                Entry root = await GetEntryAsync(projectInfo, NodeKind.Root, frames: null);

                Frame rootFrame = new(projectInfo, outer: null);

                // Centrally managed versions that eclipse a transitive dependency are added under the project in the order that they were first found, unless the project
                // already has a dependency with the same name. Their subtrees can find more centrally managed versions.
                List<Entry> visited = new(_capacity + 1);
                List<LibraryDependency> centralDependencies = new();
                HashSet<string> centralNames = new(StringComparer.OrdinalIgnoreCase);

                CollectCentralTransitiveDependencies(root, visited, centralDependencies, centralNames);

                List<Child> centralChildren = new();

                for (int i = 0; i < centralDependencies.Count; i++)
                {
                    LibraryDependency centralDependency = centralDependencies[i];

                    ItemInfo centralInfo = await GetLoadedItemInfoAsync(centralDependency.LibraryRange);
                    Entry centralEntry = await GetEntryAsync(centralInfo, NodeKind.CentralTransitive, rootFrame);

                    centralChildren.Add(new Child(centralInfo, centralEntry));

                    CollectCentralTransitiveDependencies(centralEntry, visited, centralDependencies, centralNames);
                }

                root.CentralChildren = centralChildren;

                AddResolvedDependencies(root, visited, resolvedDependencies);

                AnalyzeResult<RemoteResolveResult> result = new();

                AddCycles(root, result);
                bool needsDetailedGraph = createLegacyTree || IsLegacyTreeNeeded(root, visited);
                bool useSharedGraph = needsDetailedGraph;
                LegacyConflictResolution? resolution = null;
                if (needsDetailedGraph)
                {
                    resolution = LegacyConflictResolution.Resolve(root, visited.Count, _token, trackAcceptedPaths: true);
                    result.VersionConflicts.AddRange(resolution.GetVersionConflicts(projectItem));
                    result.Downgrades.AddRange(resolution.GetDowngrades(projectItem));
                }
                else
                {
                    AddVersionConflicts(root, result);
                    AddDowngrades(root, result);
                }

                Dictionary<string, LibraryIncludeFlags>? centralTransitiveSuppressions = !needsDetailedGraph && root.CentralChildren.Count > 0
                    ? GetCentralTransitiveSuppressions(root, projectItem)
                    : null;

                if (LegacyTreeObserver.Value is { } observer)
                {
                    resolution ??= LegacyConflictResolution.Resolve(root, visited.Count, _token, trackAcceptedPaths: true);
                    List<LibraryIdentity> selectedIdentities = new(_selected.Count);
                    foreach (GraphItem<RemoteResolveResult> selected in _selected.Values)
                    {
                        selectedIdentities.Add(selected.Key);
                    }

                    observer(
                        CreateLegacyTree(root, projectItem),
                        HasUnresolvedItemsWithDifferentRanges(visited),
                        MightHaveDisputedNames(root, visited),
                        MightLeaveItemsUnsettled(root, visited, out bool observedItemsWithSameVersion),
                        observedItemsWithSameVersion,
                        resolution.Settles,
                        resolution.HasUnresolvedItemsWithDifferentRanges,
                        selectedIdentities,
                        createLegacyTree,
                        false,
                        resolution.GetDispositions(),
                        resolution.GetReducedGraph(projectItem),
                        resolution.GetConflictRequests(),
                        result,
                        resolution.GetAcceptedPaths(projectItem),
                        (resolution.GetVersionConflicts(projectItem), resolution.GetDowngrades(projectItem)));
                }

                if (!needsDetailedGraph)
                {
                    OrderSelectedItems(root, visited, selectedItems, unresolvedDependencies);
                }

                // Include flags start from the resolved direct declarations, even when a different item with the same name was selected.
                GraphNode<RemoteResolveResult> includeFlagRoot = new(root.Info.Key) { Item = projectItem };
                foreach (Child child in root.Children)
                {
                    includeFlagRoot.InnerNodes.Add(new GraphNode<RemoteResolveResult>(child.Info.Key)
                    {
                        Item = child.Info.Item,
                        OuterNode = includeFlagRoot,
                    });
                }

                SharedGraph? sharedGraph = useSharedGraph
                    ? new SharedGraph(resolution!.GetReducedGraph(projectItem), resolution.GetConflictRequests(), resolution.GetRemoteMatches(_context), resolution.CreateGraph(projectItem))
                    : null;
                return (result, centralTransitiveSuppressions, includeFlagRoot, sharedGraph);
            }

            /// <summary>
            /// Orders the selected and unresolved items by their first accepted position in the legacy tree, without expanding shared subtrees.
            /// </summary>
            private void OrderSelectedItems(Entry root, List<Entry> entries, HashSet<GraphItem<RemoteResolveResult>> selectedItems, HashSet<LibraryRange> unresolvedDependencies)
            {
                int selectedCount = selectedItems.Count;
                foreach (Entry entry in entries)
                {
                    entry.IsVisited = false;
                }

                entries.Clear();
                entries.Add(root);
                selectedItems.Clear();
                unresolvedDependencies.Clear();
                root.IsVisited = true;

                for (int position = 0; position < entries.Count; position++)
                {
                    _token.ThrowIfCancellationRequested();
                    Entry entry = entries[position];
                    LibraryIdentity key = entry.Info.Item.Key;

                    if (!_selected.TryGetValue(key.Name, out GraphItem<RemoteResolveResult>? item) || !key.Equals(item.Key))
                    {
                        throw new InvalidOperationException("The accepted dependency graph contains an item that was not selected.");
                    }

                    selectedItems.Add(item);
                    if (key.Type == LibraryType.Unresolved && entry.Info.Key.VersionRange != null)
                    {
                        unresolvedDependencies.Add(entry.Info.Key);
                    }

                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);
                    for (int i = 0; i < count; i++)
                    {
                        Child child = GetChild(entry, i);
                        if (IsAcceptedChild(entry, i) && !child.Entry.IsVisited)
                        {
                            child.Entry.IsVisited = true;
                            entries.Add(child.Entry);
                        }
                    }
                }

                if (selectedItems.Count != selectedCount)
                {
                    throw new InvalidOperationException("The selected dependency graph contains items without an accepted path in the legacy tree.");
                }
            }

            /// <summary>
            /// Intersects the suppressions of every root dependency that reaches each centrally pinned dependency in the context-aware graph.
            /// </summary>
            private Dictionary<string, LibraryIncludeFlags> GetCentralTransitiveSuppressions(Entry root, GraphItem<RemoteResolveResult> projectItem)
            {
                Dictionary<string, Entry> centralEntries = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, LibraryIncludeFlags> rootSuppressions = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, LibraryIncludeFlags> centralSuppressions = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<Entry, LibraryIncludeFlags> entrySuppressions = new();
                Queue<Entry> queue = new();

                foreach (Child child in root.CentralChildren)
                {
                    centralEntries.Add(child.Info.Key.Name, child.Entry);
                }

                foreach (LibraryDependency dependency in projectItem.Data.Dependencies)
                {
                    if (!rootSuppressions.ContainsKey(dependency.Name))
                    {
                        rootSuppressions.Add(dependency.Name, dependency.SuppressParent);
                    }
                }

                foreach (Child child in root.Children)
                {
                    AddEntry(child.Entry, rootSuppressions[child.Info.Key.Name]);
                }

                while (queue.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    Entry entry = queue.Dequeue();
                    LibraryIncludeFlags suppression = entrySuppressions[entry];

                    foreach (Child child in entry.Children)
                    {
                        AddEntry(child.Entry, suppression);
                    }

                    if (entry.CentralTransitiveDependencies == null)
                    {
                        continue;
                    }

                    foreach (LibraryDependency dependency in entry.CentralTransitiveDependencies)
                    {
                        LibraryIncludeFlags combined = suppression;
                        if (centralSuppressions.TryGetValue(dependency.Name, out LibraryIncludeFlags existing))
                        {
                            combined &= existing;
                            if (combined == existing)
                            {
                                continue;
                            }
                        }

                        centralSuppressions[dependency.Name] = combined;
                        AddEntry(centralEntries[dependency.Name], combined);
                    }
                }

                return centralSuppressions;

                void AddEntry(Entry entry, LibraryIncludeFlags suppression)
                {
                    if (entrySuppressions.TryGetValue(entry, out LibraryIncludeFlags existing))
                    {
                        suppression &= existing;
                        if (suppression == existing)
                        {
                            return;
                        }
                    }

                    entrySuppressions[entry] = suppression;
                    queue.Enqueue(entry);
                }
            }

            /// <summary>
            /// Determines whether the graph requires detailed analysis because the selected items would not give the same graph.
            /// </summary>
            /// <remarks>
            /// The legacy resolver accepts every item of a name that has the highest version, so when two items have the same version, like an unresolved project reference
            /// and a package, its graph has both of them. It also leaves items unsettled in some trees. The items that it rejects are never inspected, so a rejected subtree
            /// is never expanded.
            /// </remarks>
            private bool IsLegacyTreeNeeded(Entry root, List<Entry> visited)
            {
                if (HasEntriesWithDistinctTypeConstraintsOrCentralStatus(visited))
                {
                    return true;
                }

                // Without disputed names every item is accepted; OrderSelectedItems records each unresolved range even when the items are equal.
                if (!MightHaveDisputedNames(root, visited))
                {
                    return false;
                }

                bool mightLeaveItemsUnsettled = MightLeaveItemsUnsettled(root, visited, out bool hasItemsWithSameVersion);

                if (hasItemsWithSameVersion)
                {
                    return true;
                }

                if (!mightLeaveItemsUnsettled)
                {
                    return false;
                }

                LegacyConflictResolution resolution = LegacyConflictResolution.Resolve(root, visited.Count, _token);

                // When the legacy resolver settles, it accepts exactly the selected items of a walk that settled
                return !resolution.Settles;
            }

            /// <summary>
            /// Returns true when equal-name entries differ by project/package type constraint or central status.
            /// The legacy graph keeps these identities and positions distinct even if the conflict resolver settles.
            /// Different version ranges alone remain on the fast path.
            /// </summary>
            private static bool HasEntriesWithDistinctTypeConstraintsOrCentralStatus(List<Entry> entries)
            {
                Dictionary<string, (LibraryDependencyTarget TypeConstraint, LibraryType ItemType, bool IsCentral)> types =
                    new(StringComparer.OrdinalIgnoreCase);

                foreach (Entry entry in entries)
                {
                    string name = entry.Info.Item.Key.Name;
                    (LibraryDependencyTarget TypeConstraint, LibraryType ItemType, bool IsCentral) type =
                        (entry.Info.Key.TypeConstraint, entry.Info.Item.Key.Type, entry.Kind == NodeKind.CentralTransitive);

                    if (types.TryGetValue(name, out (LibraryDependencyTarget TypeConstraint, LibraryType ItemType, bool IsCentral) existing))
                    {
                        if (existing != type)
                        {
                            return true;
                        }
                    }
                    else
                    {
                        types.Add(name, type);
                    }
                }

                return false;
            }

            /// <summary>
            /// Determines whether a name has unresolved items that are found with different ranges in the tree that the legacy resolver creates, including the items that it
            /// rejects, which is a superset of the names whose unresolved items it reports with different ranges.
            /// </summary>
            private static bool HasUnresolvedItemsWithDifferentRanges(List<Entry> entries)
            {
                Dictionary<string, LibraryRange>? rangesByName = null;

                foreach (Entry entry in entries)
                {
                    if (entry.Info.Item.Key.Type != LibraryType.Unresolved)
                    {
                        continue;
                    }

                    rangesByName ??= new Dictionary<string, LibraryRange>(StringComparer.OrdinalIgnoreCase);

                    if (!rangesByName.TryGetValue(entry.Info.Item.Key.Name, out LibraryRange? range))
                    {
                        rangesByName.Add(entry.Info.Item.Key.Name, entry.Info.Key);
                    }
                    else if (!range.Equals(entry.Info.Key))
                    {
                        return true;
                    }
                }

                return false;
            }

            /// <summary>
            /// Determines whether a name might have more than one item in the tree that the legacy resolver creates, without allocating.
            /// </summary>
            /// <remarks>
            /// The legacy resolver only marks names as ambiguous under a disputed name, which has more than one item that is not rejected. If no name has more than one item,
            /// its first pass accepts the project and then every item under an accepted item, because it is the only item of its name, so it settles every item. Every entry
            /// that is not a centrally managed version has the same item as the selected item of its name, because the selected items include the project.
            /// </remarks>
            private bool MightHaveDisputedNames(Entry root, List<Entry> entries)
            {
                if (root.CentralChildren.Count > 0)
                {
                    return true;
                }

                foreach (Entry entry in entries)
                {
                    LibraryIdentity key = entry.Info.Item.Key;

                    if (!_selected.TryGetValue(key.Name, out GraphItem<RemoteResolveResult>? selected) || !key.Equals(selected.Key))
                    {
                        return true;
                    }
                }

                return false;
            }

            /// <summary>
            /// Determines whether the legacy resolver might give up before it accepts or rejects every item in the tree, which is a superset of the trees where it does, and whether a name has two
            /// items with the same version, which it can both accept.
            /// </summary>
            /// <remarks>
            /// Every pass of the legacy resolver rejects the items under rejected items, finds the names that have more than one item that is not rejected (disputed), marks the
            /// names of the items under a disputed item as ambiguous, and accepts the items with the highest version of their name that are not ambiguous and have an accepted
            /// parent, rejecting the others. A centrally managed version under the project is also ambiguous when every item that declared it is disputed, ambiguous, or rejected.
            /// It gives up after 999 passes, or when a pass changes nothing, with the items that are left unsettled reported as conflicts (NU1106).
            /// <para>
            /// Consider the graph of names where a name points to the name of every item that it is under, other than the project, and a centrally managed version points to the
            /// names of the items that declared it. If an item is left unsettled, every unsettled item under an accepted parent is ambiguous, so its name points to a disputed
            /// name. A disputed name either has an unsettled item, which is under an unsettled item with an accepted parent, or two accepted items with the same version. So the
            /// graph has a cycle or a name has two items with the same version. Otherwise, by induction on the longest path from a name, every item of a name with a longest path
            /// of k is settled after pass k + 1, so the legacy resolver is done after the longest path + 2 passes.
            /// </para>
            /// </remarks>
            private bool MightLeaveItemsUnsettled(Entry root, List<Entry> entries, out bool hasItemsWithSameVersion)
            {
                Dictionary<string, List<string>> outerNames = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, List<(LibraryIdentity Key, bool IsCentralTransitive)>> itemsByName = new(StringComparer.OrdinalIgnoreCase);
                hasItemsWithSameVersion = false;

                foreach (Entry entry in entries)
                {
                    _token.ThrowIfCancellationRequested();
                    hasItemsWithSameVersion |= AddItem(itemsByName, entry.Info.Item.Key, entry.Kind == NodeKind.CentralTransitive);

                    string name = entry.Info.Item.Key.Name;

                    if (entry != root)
                    {
                        foreach (Child child in entry.Children)
                        {
                            AddOuterName(outerNames, child.Info.Item.Key.Name, name);
                        }
                    }

                    if (entry.CentralTransitiveDependencies != null)
                    {
                        foreach (LibraryDependency centralDependency in entry.CentralTransitiveDependencies)
                        {
                            AddOuterName(outerNames, centralDependency.Name, name);
                        }
                    }
                }

                return hasItemsWithSameVersion || GetLongestPath(outerNames) > MaxPasses - 2;
            }

            /// <summary>
            /// The number of passes after which the legacy resolver gives up.
            /// </summary>
            private const int MaxPasses = 999;

            /// <summary>
            /// Adds an item to the distinct items of its name and determines whether it has the same version as another item of its name, which the legacy resolver can both accept.
            /// </summary>
            private static bool AddItem(Dictionary<string, List<(LibraryIdentity Key, bool IsCentralTransitive)>> itemsByName, LibraryIdentity key, bool isCentralTransitive)
            {
                if (!itemsByName.TryGetValue(key.Name, out List<(LibraryIdentity Key, bool IsCentralTransitive)>? items))
                {
                    items = new List<(LibraryIdentity, bool)>(capacity: 1);
                    itemsByName.Add(key.Name, items);
                }

                if (items.Contains((key, isCentralTransitive)))
                {
                    return false;
                }

                bool hasSameVersion = false;

                foreach ((LibraryIdentity Key, bool IsCentralTransitive) item in items)
                {
                    hasSameVersion |= !(key.Version < item.Key.Version) && !(item.Key.Version < key.Version);
                }

                items.Add((key, isCentralTransitive));

                return hasSameVersion;
            }

            private static void AddOuterName(Dictionary<string, List<string>> outerNames, string name, string outerName)
            {
                if (!outerNames.TryGetValue(name, out List<string>? names))
                {
                    names = new List<string>();
                    outerNames.Add(name, names);
                }

                names.Add(outerName);

                if (!outerNames.ContainsKey(outerName))
                {
                    outerNames.Add(outerName, new List<string>());
                }
            }

            /// <summary>
            /// Gets the number of steps in the longest path of the graph of names, or <see cref="int.MaxValue" /> if the graph has a cycle.
            /// </summary>
            private int GetLongestPath(Dictionary<string, List<string>> outerNames)
            {
                const int InProgress = -1;

                Dictionary<string, int> lengths = new(StringComparer.OrdinalIgnoreCase);
                Stack<(string Name, int Next)> stack = new();
                int longest = 0;

                foreach (string start in outerNames.Keys)
                {
                    if (lengths.ContainsKey(start))
                    {
                        continue;
                    }

                    lengths.Add(start, InProgress);
                    stack.Push((start, 0));

                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (string name, int next) = stack.Pop();
                        List<string> names = outerNames[name];

                        if (next < names.Count)
                        {
                            stack.Push((name, next + 1));

                            if (!lengths.TryGetValue(names[next], out int length))
                            {
                                lengths.Add(names[next], InProgress);
                                stack.Push((names[next], 0));
                            }
                            else if (length == InProgress)
                            {
                                return int.MaxValue;
                            }

                            continue;
                        }

                        int longestFromName = 0;

                        foreach (string outerName in names)
                        {
                            longestFromName = Math.Max(longestFromName, lengths[outerName] + 1);
                        }

                        lengths[name] = longestFromName;
                        longest = Math.Max(longest, longestFromName);
                    }
                }

                return longest;
            }

            /// <summary>
            /// Determines whether the legacy resolver accepts or rejects every item in the tree that <see cref="CreateLegacyTree" /> creates, and whether the items that it does not
            /// reject include unresolved items of a name with different ranges, without creating the tree.
            /// </summary>
            /// <remarks>
            /// The tree is represented by a graph of nodes, where the positions in the tree that have the same entry and the same dispositions in their subtrees share a node,
            /// which starts with a node for each entry like the entries are shared. Every step of a pass of the legacy resolver does the same thing to every position that
            /// shares a node, except for the steps that reject or accept a node and its subtree depending on its parent, where a shared node is copied for the parents that
            /// change it. A node that is only shared by one parent is changed in place. The steps that track the items that are not rejected and mark names as ambiguous only
            /// depend on the distinct nodes, except for marking the names in the subtree of a centrally managed version, which skips the subtrees of the items whose names are
            /// already ambiguous in the order that the legacy resolver walks the tree. That walk visits at most one item of a name, so it is done like the legacy resolver does.
            /// </remarks>
            private sealed class LegacyConflictResolution
            {
                private readonly CancellationToken _token;
                private readonly Dictionary<string, int> _nameIndexes = new(StringComparer.OrdinalIgnoreCase);
                private readonly List<(Node Original, Node Target, int Next)> _frames = new();
                private readonly Dictionary<Node, Node> _rejectUnderRejectedResults = new();
                private readonly Dictionary<Node, Node> _rejectAllResults = new();
                private readonly Dictionary<Node, Node> _acceptResults = new();
                private readonly HashSet<Node> _newlyAccepted = new();
                private readonly Dictionary<string, AcceptedPath> _acceptedPaths = new(StringComparer.OrdinalIgnoreCase);
                private readonly HashSet<Node> _visited = new();
                private readonly HashSet<Node> _visitedAmbiguous = new();
                private readonly Stack<Node> _stack = new();
                private readonly Queue<Node> _queue = new();

                private List<(LibraryIdentity Identity, bool IsCentral)>[] _tracked = Array.Empty<List<(LibraryIdentity, bool)>>();
                private List<int>[] _declarers = Array.Empty<List<int>>();
                private bool[] _ambiguous = Array.Empty<bool>();
                private int _centralStart;
                private Node _root = null!;
                private bool _trackAcceptedPaths;

                private enum Rewrite : byte
                {
                    RejectUnderRejected,
                    RejectAll,
                    Accept,
                }

                /// <summary>
                /// Runs the conflict resolution of the legacy resolver on the tree of the project's entry.
                /// </summary>
                public static LegacyConflictResolution Resolve(Entry root, int entryCount, CancellationToken token, bool trackAcceptedPaths = false)
                {
                    LegacyConflictResolution resolution = new(token) { _trackAcceptedPaths = trackAcceptedPaths };
                    Node rootNode = resolution.CreateNodes(root, entryCount);

                    resolution.Settles = resolution.Run(ref rootNode);
                    resolution.InspectAccepted(rootNode);
                    resolution._root = rootNode;

                    return resolution;
                }

                public IReadOnlyList<(LibraryRange Range, LibraryIdentity Identity, bool IsCentral, Disposition Disposition)> GetDispositions()
                {
                    List<(LibraryRange, LibraryIdentity, bool, Disposition)> result = new();
                    Queue<Node> queue = new();
                    queue.Enqueue(_root);
                    while (queue.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = queue.Dequeue();
                        result.Add((node.Entry.Info.Key, node.Key, node.Entry.Kind == NodeKind.CentralTransitive || node.Entry.Info.Item.IsCentralTransitive, node.Disposition));
                        foreach (Node child in node.Children)
                        {
                            queue.Enqueue(child);
                        }
                    }

                    return result;
                }

                public (HashSet<GraphItem<RemoteResolveResult>> Flattened, HashSet<LibraryRange> Unresolved, HashSet<ResolvedDependencyKey> ResolvedDependencies) GetReducedGraph(GraphItem<RemoteResolveResult> projectItem)
                {
                    HashSet<GraphItem<RemoteResolveResult>> flattened = new();
                    HashSet<LibraryRange> unresolved = new();
                    HashSet<ResolvedDependencyKey> resolvedDependencies = new();
                    HashSet<Node> visited = new();
                    Queue<Node> queue = new();
                    queue.Enqueue(_root);
                    visited.Add(_root);

                    while (queue.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = queue.Dequeue();
                        GraphItem<RemoteResolveResult> item = node == _root ? projectItem : node.Entry.Info.Item;

                        if (node.Disposition != Disposition.Rejected)
                        {
                            if (node.Key.Type == LibraryType.Unresolved)
                            {
                                if (node.Entry.Info.Key.VersionRange != null)
                                {
                                    unresolved.Add(node.Entry.Info.Key);
                                }
                            }
                            else
                            {
                                if (node.Entry.Kind == NodeKind.CentralTransitive && !item.IsCentralTransitive)
                                {
                                    item = new GraphItem<RemoteResolveResult>(item.Key) { Data = item.Data, IsCentralTransitive = true };
                                }

                                flattened.Add(item);
                            }
                        }

                        foreach (Node child in node.Children)
                        {
                            if (child.Key.Type != LibraryType.Unresolved)
                            {
                                resolvedDependencies.Add(new ResolvedDependencyKey(node.Key, child.Entry.Info.Key.VersionRange, child.Key));
                            }

                            if (visited.Add(child))
                            {
                                queue.Enqueue(child);
                            }
                        }
                    }

                    return (flattened, unresolved, resolvedDependencies);
                }

                public HashSet<RemoteMatch> GetRemoteMatches(RemoteWalkContext context)
                {
                    HashSet<RemoteMatch> matches = new();
                    HashSet<Node> visited = new();
                    Queue<Node> pending = new();
                    pending.Enqueue(_root);
                    while (pending.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = pending.Dequeue();
                        if (!visited.Add(node))
                        {
                            continue;
                        }
                        if ((node.Disposition == Disposition.Rejected || node.Key.Type != LibraryType.Unresolved)
                            && node.Entry.Info.Item.Data.Match.Provider is { } provider
                            && context.RemoteLibraryProviders.Contains(provider))
                        {
                            matches.Add(node.Entry.Info.Item.Data.Match);
                        }
                        foreach (Node child in node.Children)
                        {
                            pending.Enqueue(child);
                        }
                    }
                    return matches;
                }

                public GraphNode<RemoteResolveResult> CreateGraph(GraphItem<RemoteResolveResult> projectItem)
                {
                    GraphNode<RemoteResolveResult> root = new(_root.Entry.Info.Key)
                    {
                        Item = projectItem,
                        Disposition = _root.Disposition,
                    };
                    Queue<(Node Source, GraphNode<RemoteResolveResult> Target)> pending = new();
                    pending.Enqueue((_root, root));
                    while (pending.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Node source, GraphNode<RemoteResolveResult> target) = pending.Dequeue();
                        foreach (Node child in source.Children)
                        {
                            GraphItem<RemoteResolveResult> item = child.Entry.Info.Item;
                            if (child.Entry.Kind == NodeKind.CentralTransitive && !item.IsCentralTransitive)
                            {
                                item = new GraphItem<RemoteResolveResult>(item.Key) { Data = item.Data, IsCentralTransitive = true };
                            }
                            GraphNode<RemoteResolveResult> childNode = new(child.Entry.Info.Key)
                            {
                                Item = item,
                                Disposition = child.Disposition,
                                OuterNode = target,
                            };
                            target.InnerNodes.Add(childNode);
                            pending.Enqueue((child, childNode));
                        }
                    }

                    Dictionary<string, List<GraphNode<RemoteResolveResult>>> declarers = new(StringComparer.OrdinalIgnoreCase);
                    Stack<(Node Source, GraphNode<RemoteResolveResult> Target)> stack = new();
                    stack.Push((_root, root));
                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Node source, GraphNode<RemoteResolveResult> target) = stack.Pop();
                        if (source.Entry.CentralTransitiveDependencies != null)
                        {
                            foreach (LibraryDependency dependency in source.Entry.CentralTransitiveDependencies)
                            {
                                if (!declarers.TryGetValue(dependency.Name, out List<GraphNode<RemoteResolveResult>>? parents))
                                {
                                    parents = new();
                                    declarers.Add(dependency.Name, parents);
                                }
                                parents.Add(target);
                            }
                        }
                        for (int i = source.Children.Length - 1; i >= 0; i--)
                        {
                            stack.Push((source.Children[i], target.InnerNodes[i]));
                        }
                    }

                    for (int i = _centralStart; i < root.InnerNodes.Count; i++)
                    {
                        GraphNode<RemoteResolveResult> central = root.InnerNodes[i];
                        foreach (GraphNode<RemoteResolveResult> parent in declarers[central.Item!.Key.Name])
                        {
                            central.ParentNodes.Add(parent);
                        }
                    }
                    return root;
                }

                public Dictionary<string, List<(LibraryIdentity Requestor, LibraryRange Range)>> GetConflictRequests()
                {
                    Dictionary<Node, bool> containsAcceptable = new();
                    Stack<(Node Node, int NextChild)> stack = new();
                    stack.Push((_root, 0));

                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Node node, int nextChild) = stack.Pop();
                        if (nextChild < node.Children.Length)
                        {
                            stack.Push((node, nextChild + 1));
                            Node child = node.Children[nextChild];
                            if (!containsAcceptable.ContainsKey(child))
                            {
                                stack.Push((child, 0));
                            }
                            continue;
                        }

                        bool contains = node.Disposition == Disposition.Acceptable;
                        foreach (Node child in node.Children)
                        {
                            contains |= containsAcceptable[child];
                        }
                        containsAcceptable.Add(node, contains);
                    }

                    Dictionary<string, List<(LibraryIdentity Requestor, LibraryRange Range)>> requests = new();
                    if (!containsAcceptable[_root])
                    {
                        return requests;
                    }

                    Queue<(Node Node, LibraryIdentity? Parent)> queue = new();
                    queue.Enqueue((_root, null));
                    while (queue.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Node node, LibraryIdentity? parent) = queue.Dequeue();
                        if (node.Disposition == Disposition.Acceptable)
                        {
                            LibraryRange range = node.Entry.Info.Key;
                            if (!requests.TryGetValue(range.Name, out List<(LibraryIdentity Requestor, LibraryRange Range)>? ranges))
                            {
                                ranges = new();
                                requests.Add(range.Name, ranges);
                            }
                            ranges.Add((parent ?? node.Key, range));
                        }

                        foreach (Node child in node.Children)
                        {
                            if (containsAcceptable[child])
                            {
                                queue.Enqueue((child, node.Key));
                            }
                        }
                    }

                    return requests;
                }

                public Dictionary<string, (LibraryIdentity Identity, bool IsCentral, string Path)> GetAcceptedPaths(GraphItem<RemoteResolveResult> projectItem)
                {
                    Dictionary<string, (LibraryIdentity Identity, bool IsCentral, string Path)> result = new(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, AcceptedPath> accepted in _acceptedPaths)
                    {
                        GraphNode<RemoteResolveResult> node = CreatePath(accepted.Value, projectItem);
                        result.Add(accepted.Key, (node.Item!.Key, node.Item.IsCentralTransitive, node.GetPath()));
                    }
                    return result;
                }

                public List<VersionConflictResult<RemoteResolveResult>> GetVersionConflicts(GraphItem<RemoteResolveResult> projectItem)
                {
                    Dictionary<Node, bool> containsConflict = new();
                    Stack<(Node Node, int NextChild)> stack = new();
                    stack.Push((_root, 0));
                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Node node, int nextChild) = stack.Pop();
                        if (nextChild < node.Children.Length)
                        {
                            stack.Push((node, nextChild + 1));
                            Node child = node.Children[nextChild];
                            if (!containsConflict.ContainsKey(child))
                            {
                                stack.Push((child, 0));
                            }
                            continue;
                        }

                        bool contains = false;
                        foreach (Node child in node.Children)
                        {
                            contains |= containsConflict[child] || (node.Disposition == Disposition.Accepted && IsPotentialConflict(child, out _));
                        }
                        containsConflict.Add(node, contains);
                    }

                    List<VersionConflictResult<RemoteResolveResult>> conflicts = new();
                    if (!containsConflict[_root])
                    {
                        return conflicts;
                    }

                    Dictionary<string, GraphNode<RemoteResolveResult>> selectedNodes = new(StringComparer.OrdinalIgnoreCase);
                    Queue<AcceptedPath> queue = new();
                    queue.Enqueue(new AcceptedPath(_root, null, 0));
                    while (queue.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        AcceptedPath path = queue.Dequeue();
                        Node node = path.Node;
                        for (int i = 0; i < node.Children.Length; i++)
                        {
                            Node child = node.Children[i];
                            AcceptedPath childPath = new(child, path, i);
                            if (node.Disposition == Disposition.Accepted
                                && IsPotentialConflict(child, out AcceptedPath? selected)
                                && AcceptedPath.Compare(childPath, selected!) != 0)
                            {
                                if (!selectedNodes.TryGetValue(child.Entry.Info.Key.Name, out GraphNode<RemoteResolveResult>? selectedNode))
                                {
                                    selectedNode = CreatePath(selected!, projectItem);
                                    selectedNodes.Add(child.Entry.Info.Key.Name, selectedNode);
                                }
                                conflicts.Add(new VersionConflictResult<RemoteResolveResult>
                                {
                                    Selected = selectedNode,
                                    Conflicting = CreatePath(childPath, projectItem),
                                });
                            }

                            if (containsConflict[child])
                            {
                                queue.Enqueue(childPath);
                            }
                        }
                    }

                    return conflicts;

                    bool IsPotentialConflict(Node child, out AcceptedPath? selected)
                    {
                        LibraryRange range = child.Entry.Info.Key;
                        if (range.VersionRange == null
                            || !_acceptedPaths.TryGetValue(range.Name, out selected)
                            || selected.Node.Key.Version == null)
                        {
                            selected = null;
                            return false;
                        }

                        LibraryDependencyTarget selectedType = LibraryDependencyTargetUtils.Parse(selected.Node.Key.Type);
                        return (selectedType & (LibraryDependencyTarget.Project | LibraryDependencyTarget.ExternalProject)) == LibraryDependencyTarget.None
                            && (range.TypeConstraint & selectedType) != LibraryDependencyTarget.None
                            && !range.VersionRange.Satisfies(selected.Node.Key.Version);
                    }
                }

                private enum DowngradeState : byte
                {
                    Unknown,
                    Blocked,
                    Accepted,
                }

                public List<DowngradeResult<RemoteResolveResult>> GetDowngrades(GraphItem<RemoteResolveResult> projectItem)
                {
                    HashSet<LibraryRange> queries = new();
                    HashSet<Node> visited = new();
                    Stack<Node> discover = new();
                    discover.Push(_root);
                    while (discover.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = discover.Pop();
                        if (node.Disposition != Disposition.Accepted || !visited.Add(node))
                        {
                            continue;
                        }
                        foreach (Leaf leaf in node.Entry.Leaves)
                        {
                            if (!leaf.IsCycle)
                            {
                                queries.Add(leaf.Dependency.LibraryRange);
                            }
                        }
                        foreach (Node child in node.Children)
                        {
                            discover.Push(child);
                        }
                    }

                    List<(int[] Position, DowngradeResult<RemoteResolveResult> Downgrade)> results = new();
                    foreach (LibraryRange query in queries)
                    {
                        Dictionary<(Node Node, DowngradeState State), bool> containsDowngrade = new();
                        Stack<(Node Node, DowngradeState State, int NextChild)> stack = new();
                        stack.Push((_root, DowngradeState.Unknown, 0));
                        while (stack.Count > 0)
                        {
                            _token.ThrowIfCancellationRequested();
                            (Node node, DowngradeState incoming, int nextChild) = stack.Pop();
                            DowngradeState state = ApplyDeclarations(node, incoming, query, out _);
                            if (state == DowngradeState.Blocked)
                            {
                                containsDowngrade.Add((node, incoming), false);
                                continue;
                            }
                            if (nextChild < node.Children.Length)
                            {
                                stack.Push((node, incoming, nextChild + 1));
                                Node child = node.Children[nextChild];
                                if (child.Disposition == Disposition.Accepted && !containsDowngrade.ContainsKey((child, state)))
                                {
                                    stack.Push((child, state, 0));
                                }
                                continue;
                            }

                            bool contains = false;
                            if (state == DowngradeState.Accepted)
                            {
                                foreach (Leaf leaf in node.Entry.Leaves)
                                {
                                    contains |= !leaf.IsCycle && leaf.Dependency.LibraryRange.Equals(query);
                                }
                            }
                            foreach (Node child in node.Children)
                            {
                                if (child.Disposition == Disposition.Accepted)
                                {
                                    contains |= containsDowngrade[(child, state)];
                                }
                            }
                            containsDowngrade.Add((node, incoming), contains);
                        }

                        if (!containsDowngrade[(_root, DowngradeState.Unknown)])
                        {
                            continue;
                        }

                        Queue<(AcceptedPath Path, DowngradeState State, AcceptedPath? Target)> queue = new();
                        queue.Enqueue((new AcceptedPath(_root, null, 0), DowngradeState.Unknown, null));
                        while (queue.Count > 0)
                        {
                            _token.ThrowIfCancellationRequested();
                            (AcceptedPath path, DowngradeState incoming, AcceptedPath? target) = queue.Dequeue();
                            Node node = path.Node;
                            DowngradeState state = ApplyDeclarations(node, incoming, query, out int targetIndex);
                            if (targetIndex >= 0)
                            {
                                target = new AcceptedPath(node.Children[targetIndex], path, targetIndex);
                            }

                            if (state == DowngradeState.Accepted)
                            {
                                for (int i = 0; i < node.Entry.Leaves.Count; i++)
                                {
                                    Leaf leaf = node.Entry.Leaves[i];
                                    if (leaf.IsCycle || !leaf.Dependency.LibraryRange.Equals(query))
                                    {
                                        continue;
                                    }

                                    int[] position = new int[path.Depth + 1];
                                    for (AcceptedPath? step = path; step?.Parent != null; step = step.Parent)
                                    {
                                        position[step.Depth - 1] = step.Parent.Node.Entry.Leaves.Count + step.Index;
                                    }
                                    position[path.Depth] = i;
                                    GraphNode<RemoteResolveResult> downgradedTo = CreatePath(target!, projectItem);
                                    downgradedTo.Disposition = Disposition.Accepted;
                                    results.Add((position, new DowngradeResult<RemoteResolveResult>
                                    {
                                        DowngradedFrom = new GraphNode<RemoteResolveResult>(leaf.Dependency.LibraryRange)
                                        {
                                            Disposition = Disposition.PotentiallyDowngraded,
                                            OuterNode = CreatePath(path, projectItem),
                                        },
                                        DowngradedTo = downgradedTo,
                                    }));
                                }
                            }

                            for (int i = 0; i < node.Children.Length; i++)
                            {
                                Node child = node.Children[i];
                                if (child.Disposition == Disposition.Accepted && containsDowngrade[(child, state)])
                                {
                                    queue.Enqueue((new AcceptedPath(child, path, i), state, target));
                                }
                            }
                        }
                    }

                    results.Sort(static (left, right) => ComparePositions(left.Position, right.Position));
                    List<DowngradeResult<RemoteResolveResult>> downgrades = new(results.Count);
                    foreach (var result in results)
                    {
                        downgrades.Add(result.Downgrade);
                    }
                    return downgrades;
                }

                private static DowngradeState ApplyDeclarations(Node node, DowngradeState incoming, LibraryRange query, out int targetIndex)
                {
                    targetIndex = -1;
                    if (incoming != DowngradeState.Unknown)
                    {
                        return incoming;
                    }

                    DowngradeState state = incoming;
                    for (int i = 0; i < node.Children.Length; i++)
                    {
                        Node child = node.Children[i];
                        LibraryRange side = child.Entry.Info.Key;
                        if (!StringComparer.OrdinalIgnoreCase.Equals(side.Name, query.Name))
                        {
                            continue;
                        }

                        if (side.VersionRange != null && !RemoteDependencyWalker.IsGreaterThanOrEqualTo(side.VersionRange, query.VersionRange!))
                        {
                            NuGetVersion? resolvedVersion = child.Entry.Info.Item.Data?.Match?.Library?.Version;
                            if (resolvedVersion != null && query.VersionRange!.Satisfies(resolvedVersion))
                            {
                                continue;
                            }
                            state = child.Disposition == Disposition.Accepted ? DowngradeState.Accepted : DowngradeState.Blocked;
                            targetIndex = state == DowngradeState.Accepted ? i : -1;
                        }
                        else
                        {
                            state = DowngradeState.Blocked;
                            targetIndex = -1;
                        }
                    }
                    return state;
                }

                private static GraphNode<RemoteResolveResult> CreatePath(AcceptedPath path, GraphItem<RemoteResolveResult> projectItem)
                {
                    Stack<AcceptedPath> steps = new();
                    for (AcceptedPath? step = path; step != null; step = step.Parent)
                    {
                        steps.Push(step);
                    }

                    GraphNode<RemoteResolveResult>? outer = null;
                    while (steps.Count > 0)
                    {
                        AcceptedPath step = steps.Pop();
                        GraphItem<RemoteResolveResult> item = step.Parent == null ? projectItem : step.Node.Entry.Info.Item;
                        if (step.Node.Entry.Kind == NodeKind.CentralTransitive && !item.IsCentralTransitive)
                        {
                            item = new GraphItem<RemoteResolveResult>(item.Key) { Data = item.Data, IsCentralTransitive = true };
                        }
                        outer = new GraphNode<RemoteResolveResult>(step.Node.Entry.Info.Key) { Item = item, OuterNode = outer };
                    }
                    return outer!;
                }

                private LegacyConflictResolution(CancellationToken token)
                {
                    _token = token;
                }

                /// <summary>
                /// Gets a value indicating whether the legacy resolver accepts or rejects every item in the tree.
                /// </summary>
                public bool Settles { get; private set; }

                /// <summary>
                /// Gets a value indicating whether a name has unresolved items with different ranges that the legacy resolver does not reject, which it reports with every range.
                /// This is only exact when it settles, since then the items under a rejected item are rejected too.
                /// </summary>
                public bool HasUnresolvedItemsWithDifferentRanges { get; private set; }

                /// <summary>
                /// Finds whether the unresolved items of the nodes that are not rejected have different ranges, without visiting the subtrees of rejected nodes.
                /// </summary>
                private void InspectAccepted(Node root)
                {
                    Dictionary<int, LibraryRange> unresolvedRanges = new();

                    _visited.Clear();
                    _stack.Clear();
                    _stack.Push(root);

                    while (_stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = _stack.Pop();

                        if (node.Disposition == Disposition.Rejected || !_visited.Add(node))
                        {
                            continue;
                        }

                        if (node.Key.Type == LibraryType.Unresolved)
                        {
                            LibraryRange range = node.Entry.Info.Key;

                            if (unresolvedRanges.TryGetValue(node.Name, out LibraryRange? other))
                            {
                                HasUnresolvedItemsWithDifferentRanges |= !other.Equals(range);
                            }
                            else
                            {
                                unresolvedRanges.Add(node.Name, range);
                            }
                        }

                        foreach (Node child in node.Children)
                        {
                            _stack.Push(child);
                        }
                    }
                }

                private bool Run(ref Node root)
                {
                    // Like GraphOperations.TryResolveConflicts
                    int patience = MaxPasses + 1;
                    bool incomplete = true;

                    while (incomplete && --patience != 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        // Reject the nodes under rejected nodes, then the subtrees of the centrally managed versions whose declaring nodes are all rejected. The project is
                        // never rejected, because no other item has its name: an item with the name of an ancestor is a cycle, which is not a node.
                        _rejectUnderRejectedResults.Clear();
                        _rejectAllResults.Clear();

                        for (int i = 0; i < root.Children.Length; i++)
                        {
                            root.Children[i] = Apply(root.Children[i], Rewrite.RejectUnderRejected);
                        }

                        while (true)
                        {
                            Collect(root);

                            bool rejected = false;

                            // Every centrally managed version was declared by a node, so it has no declaring nodes that are not rejected when they are all rejected
                            for (int i = _centralStart; i < root.Children.Length; i++)
                            {
                                Node central = root.Children[i];

                                if (central.Disposition == Disposition.Acceptable && _declarers[central.Name].Count == 0)
                                {
                                    root.Children[i] = Apply(central, Rewrite.RejectAll);
                                    rejected = true;
                                }
                            }

                            if (!rejected)
                            {
                                break;
                            }
                        }

                        // Mark the names under disputed names as ambiguous, then the subtrees of the centrally managed versions whose declaring nodes are all rejected,
                        // disputed, or ambiguous
                        Array.Clear(_ambiguous, 0, _ambiguous.Length);

                        MarkAmbiguous(root);

                        while (_centralStart < root.Children.Length)
                        {
                            bool marked = false;

                            for (int i = _centralStart; i < root.Children.Length; i++)
                            {
                                Node central = root.Children[i];

                                if (central.Disposition == Disposition.Acceptable && AreDeclarersDisputedOrAmbiguous(central.Name) && !_ambiguous[central.Name])
                                {
                                    marked = true;
                                    MarkSubtreeAmbiguous(central);
                                }
                            }

                            if (!marked)
                            {
                                break;
                            }
                        }

                        // Accept or reject the nodes that are not ambiguous and have an accepted parent
                        _acceptResults.Clear();
                        _newlyAccepted.Clear();

                        root = Apply(root, Rewrite.Accept);

                        if (_trackAcceptedPaths && _newlyAccepted.Count != 0)
                        {
                            RecordAcceptedPaths(root);
                        }

                        incomplete = HasAcceptable(root);
                    }

                    return !incomplete;
                }

                private Node CreateNodes(Entry root, int entryCount)
                {
                    Dictionary<Entry, Node> nodes = new(entryCount);
                    Stack<(Entry Entry, bool IsExpanded)> stack = new();

                    stack.Push((root, false));

                    foreach (Child centralChild in root.CentralChildren)
                    {
                        stack.Push((centralChild.Entry, false));
                    }

                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Entry entry, bool isExpanded) = stack.Pop();

                        if (nodes.ContainsKey(entry))
                        {
                            continue;
                        }

                        if (!isExpanded)
                        {
                            stack.Push((entry, true));

                            for (int i = entry.Children.Length - 1; i >= 0; i--)
                            {
                                stack.Push((entry.Children[i].Entry, false));
                            }

                            continue;
                        }

                        Node[] children = new Node[entry == root ? entry.Children.Length + root.CentralChildren.Count : entry.Children.Length];

                        for (int i = 0; i < entry.Children.Length; i++)
                        {
                            children[i] = nodes[entry.Children[i].Entry];
                            children[i].References++;
                        }

                        LibraryIdentity key = entry.Info.Item.Key;

                        nodes.Add(entry, new Node(entry, GetNameIndex(key.Name), key, children));
                    }

                    Node rootNode = nodes[root];

                    _centralStart = root.Children.Length;

                    // A centrally managed version is only a child of the project, so it is never shared and its references are not counted. Every name that an item declares a
                    // centrally managed version for has one, so it already has an index.
                    for (int i = 0; i < root.CentralChildren.Count; i++)
                    {
                        rootNode.Children[_centralStart + i] = nodes[root.CentralChildren[i].Entry];
                    }

                    int nameCount = _nameIndexes.Count;

                    _tracked = new List<(LibraryIdentity, bool)>[nameCount];
                    _declarers = new List<int>[nameCount];
                    _ambiguous = new bool[nameCount];

                    for (int i = 0; i < nameCount; i++)
                    {
                        _tracked[i] = new List<(LibraryIdentity, bool)>(capacity: 0);
                        _declarers[i] = new List<int>(capacity: 0);
                    }

                    return rootNode;
                }

                private int GetNameIndex(string name)
                {
                    if (!_nameIndexes.TryGetValue(name, out int index))
                    {
                        index = _nameIndexes.Count;
                        _nameIndexes.Add(name, index);
                    }

                    return index;
                }

                /// <summary>
                /// Tracks the items of the nodes that are not rejected and the names of the nodes that are not rejected that declared each centrally managed version.
                /// </summary>
                private void Collect(Node root)
                {
                    foreach (List<(LibraryIdentity Identity, bool IsCentral)> tracked in _tracked)
                    {
                        tracked.Clear();
                    }

                    foreach (List<int> declarers in _declarers)
                    {
                        declarers.Clear();
                    }

                    _visited.Clear();
                    _stack.Push(root);

                    while (_stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = _stack.Pop();

                        if (node.Disposition == Disposition.Rejected || !_visited.Add(node))
                        {
                            continue;
                        }

                        List<(LibraryIdentity Identity, bool IsCentral)> tracked = _tracked[node.Name];
                        (LibraryIdentity Identity, bool IsCentral) identity = (node.Key, node.Entry.Kind == NodeKind.CentralTransitive || node.Entry.Info.Item.IsCentralTransitive);

                        if (!tracked.Contains(identity))
                        {
                            tracked.Add(identity);
                        }

                        if (node.Entry.CentralTransitiveDependencies != null)
                        {
                            foreach (LibraryDependency centralDependency in node.Entry.CentralTransitiveDependencies)
                            {
                                _declarers[_nameIndexes[centralDependency.Name]].Add(node.Name);
                            }
                        }

                        foreach (Node child in node.Children)
                        {
                            _stack.Push(child);
                        }
                    }
                }

                private bool IsDisputed(int name) => _tracked[name].Count > 1;

                private bool IsBestVersion(Node node)
                {
                    foreach ((LibraryIdentity known, _) in _tracked[node.Name])
                    {
                        if (node.Key.Version < known.Version)
                        {
                            return false;
                        }
                    }

                    return true;
                }

                private bool AreDeclarersDisputedOrAmbiguous(int name)
                {
                    foreach (int declarer in _declarers[name])
                    {
                        if (!IsDisputed(declarer) && !_ambiguous[declarer])
                        {
                            return false;
                        }
                    }

                    return true;
                }

                /// <summary>
                /// Marks the names of the nodes that are not rejected and have a disputed ancestor as ambiguous.
                /// </summary>
                private void MarkAmbiguous(Node root)
                {
                    _visited.Clear();
                    _visitedAmbiguous.Clear();

                    Stack<(Node Node, bool IsAmbiguous)> stack = new();
                    stack.Push((root, false));

                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Node node, bool isAmbiguous) = stack.Pop();

                        if (node.Disposition == Disposition.Rejected || !(isAmbiguous ? _visitedAmbiguous : _visited).Add(node))
                        {
                            continue;
                        }

                        if (isAmbiguous)
                        {
                            _ambiguous[node.Name] = true;
                        }

                        bool areChildrenAmbiguous = isAmbiguous || IsDisputed(node.Name);

                        foreach (Node child in node.Children)
                        {
                            stack.Push((child, areChildrenAmbiguous));
                        }
                    }
                }

                /// <summary>
                /// Marks the names in the subtree of a centrally managed version as ambiguous, skipping the subtrees of nodes whose names are already ambiguous.
                /// </summary>
                private void MarkSubtreeAmbiguous(Node central)
                {
                    _queue.Enqueue(central);

                    while (_queue.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = _queue.Dequeue();

                        if (_ambiguous[node.Name])
                        {
                            continue;
                        }

                        _ambiguous[node.Name] = true;

                        foreach (Node child in node.Children)
                        {
                            _queue.Enqueue(child);
                        }
                    }
                }

                private bool HasAcceptable(Node root)
                {
                    _visited.Clear();
                    _stack.Clear();
                    _stack.Push(root);

                    while (_stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = _stack.Pop();

                        if (node.IsAllRejected || !_visited.Add(node))
                        {
                            continue;
                        }

                        if (node.Disposition == Disposition.Acceptable)
                        {
                            _stack.Clear();
                            return true;
                        }

                        foreach (Node child in node.Children)
                        {
                            _stack.Push(child);
                        }
                    }

                    return false;
                }

                /// <summary>
                /// Applies a rewrite to the subtree of a node, returning the node that replaces it.
                /// </summary>
                /// <remarks>
                /// A node is copied before its disposition changes if it is shared, but its children are replaced in place, because every position of a node whose children change
                /// is rewritten the same way. Such a node is accepted or has an accepted descendant, so all of its ancestors are accepted, and the subtree of an accepted node whose
                /// name becomes ambiguous only has accepted nodes whose names are ambiguous too: a name only becomes ambiguous after it was accepted when the walk from a centrally
                /// managed version reaches it, and that walk either reaches an item with another version, which makes the name disputed, or continues under the item.
                /// </remarks>
                private Node Apply(Node start, Rewrite rewrite)
                {
                    Dictionary<Node, Node> results = rewrite switch
                    {
                        Rewrite.RejectUnderRejected => _rejectUnderRejectedResults,
                        Rewrite.RejectAll => _rejectAllResults,
                        _ => _acceptResults,
                    };

                    int bottom = _frames.Count;

                    Node? result = Enter(start, rewrite);

                    if (result != null)
                    {
                        results[start] = result;
                        return result;
                    }

                    while (true)
                    {
                        _token.ThrowIfCancellationRequested();
                        int top = _frames.Count - 1;
                        (Node original, Node target, int next) = _frames[top];

                        if (next < target.Children.Length)
                        {
                            _frames[top] = (original, target, next + 1);

                            Node child = target.Children[next];

                            if (!results.TryGetValue(child, out Node? childResult))
                            {
                                childResult = Enter(child, rewrite);

                                if (childResult == null)
                                {
                                    continue;
                                }

                                results[child] = childResult;
                            }

                            target.Children[next] = childResult;
                            continue;
                        }

                        _frames.RemoveAt(top);
                        results[original] = target;

                        if (top == bottom)
                        {
                            return target;
                        }

                        (_, Node parentTarget, int parentNext) = _frames[top - 1];
                        parentTarget.Children[parentNext - 1] = target;
                    }
                }

                /// <summary>
                /// Starts a rewrite of a node, returning the node that replaces it if the rewrite does not change its children, otherwise <see langword="null" /> after adding a
                /// frame for its children.
                /// </summary>
                private Node? Enter(Node node, Rewrite rewrite)
                {
                    Node target = node;

                    switch (rewrite)
                    {
                        case Rewrite.RejectUnderRejected:
                            if (node.Disposition == Disposition.Rejected)
                            {
                                return Apply(node, Rewrite.RejectAll);
                            }

                            break;

                        case Rewrite.RejectAll:
                            if (node.IsAllRejected)
                            {
                                return node;
                            }

                            target = GetWritable(node);
                            target.Disposition = Disposition.Rejected;
                            target.IsAllRejected = true;
                            break;

                        default:
                            if (node.Disposition == Disposition.Rejected || _ambiguous[node.Name])
                            {
                                return node;
                            }

                            if (node.Disposition == Disposition.Acceptable)
                            {
                                target = GetWritable(node);
                                target.Disposition = IsBestVersion(node) ? Disposition.Accepted : Disposition.Rejected;
                                if (_trackAcceptedPaths && target.Disposition == Disposition.Accepted)
                                {
                                    _newlyAccepted.Add(target);
                                }
                            }

                            // A node that is rejected here is not the best version of a disputed name, so the nodes under it are ambiguous or rejected and stay as they are
                            break;
                    }

                    if (target.Children.Length == 0)
                    {
                        return target;
                    }

                    _frames.Add((node, target, 0));

                    return null;
                }

                private static Node GetWritable(Node node) => node.References > 1 ? node.Copy() : node;

                private void RecordAcceptedPaths(Node root)
                {
                    Dictionary<Node, int> incoming = new() { [root] = 0 };
                    Queue<Node> discover = new();
                    discover.Enqueue(root);
                    while (discover.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = discover.Dequeue();
                        foreach (Node child in node.Children)
                        {
                            if (incoming.TryGetValue(child, out int count))
                            {
                                incoming[child] = count + 1;
                            }
                            else
                            {
                                incoming.Add(child, 1);
                                discover.Enqueue(child);
                            }
                        }
                    }

                    Dictionary<Node, AcceptedPath> paths = new() { [root] = new AcceptedPath(root, null, 0) };
                    Dictionary<string, AcceptedPath> acceptedThisPass = new(StringComparer.OrdinalIgnoreCase);
                    Queue<Node> ready = new();
                    ready.Enqueue(root);
                    while (ready.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        Node node = ready.Dequeue();
                        AcceptedPath path = paths[node];
                        if (_newlyAccepted.Contains(node)
                            && (!acceptedThisPass.TryGetValue(node.Entry.Info.Key.Name, out AcceptedPath? previous) || AcceptedPath.Compare(path, previous) > 0))
                        {
                            acceptedThisPass[node.Entry.Info.Key.Name] = path;
                        }

                        for (int i = 0; i < node.Children.Length; i++)
                        {
                            Node child = node.Children[i];
                            AcceptedPath candidate = new(child, path, i);
                            if (!paths.TryGetValue(child, out AcceptedPath? previousPath) || AcceptedPath.Compare(candidate, previousPath) > 0)
                            {
                                paths[child] = candidate;
                            }

                            if (--incoming[child] == 0)
                            {
                                ready.Enqueue(child);
                            }
                        }
                    }

                    foreach (KeyValuePair<string, AcceptedPath> accepted in acceptedThisPass)
                    {
                        _acceptedPaths[accepted.Key] = accepted.Value;
                    }
                }

                private sealed class AcceptedPath
                {
                    public AcceptedPath(Node node, AcceptedPath? parent, int index)
                    {
                        Node = node;
                        Parent = parent;
                        Index = index;
                        Depth = parent == null ? 0 : parent.Depth + 1;
                    }

                    public Node Node { get; }
                    public AcceptedPath? Parent { get; }
                    public int Index { get; }
                    public int Depth { get; }

                    public static int Compare(AcceptedPath left, AcceptedPath right)
                    {
                        int depth = left.Depth.CompareTo(right.Depth);
                        if (depth != 0)
                        {
                            return depth;
                        }

                        Stack<int> leftIndices = new();
                        Stack<int> rightIndices = new();
                        while (left.Parent != null && right.Parent != null)
                        {
                            leftIndices.Push(left.Index);
                            rightIndices.Push(right.Index);
                            left = left.Parent;
                            right = right.Parent;
                        }
                        while (leftIndices.Count > 0)
                        {
                            int comparison = leftIndices.Pop().CompareTo(rightIndices.Pop());
                            if (comparison != 0)
                            {
                                return comparison;
                            }
                        }
                        return 0;
                    }
                }

                /// <summary>
                /// Represents the positions in the tree that have the same entry and the same dispositions in their subtrees.
                /// </summary>
                private sealed class Node
                {
                    public Node(Entry entry, int name, LibraryIdentity key, Node[] children)
                    {
                        Entry = entry;
                        Name = name;
                        Key = key;
                        Children = children;
                    }

                    public Entry Entry { get; }

                    public int Name { get; }

                    public LibraryIdentity Key { get; }

                    public Node[] Children { get; }

                    public Disposition Disposition { get; set; }

                    /// <summary>
                    /// Gets or sets a value indicating whether every node in the subtree is rejected.
                    /// </summary>
                    public bool IsAllRejected { get; set; }

                    /// <summary>
                    /// Gets or sets the number of nodes that had this node as a child when they were created or copied, which does not count the nodes that a rewrite replaced a child with.
                    /// </summary>
                    public int References { get; set; }

                    /// <summary>
                    /// Copies the node before its disposition is set, which is only done for a node that is not rejected.
                    /// </summary>
                    public Node Copy()
                    {
                        foreach (Node child in Children)
                        {
                            child.References++;
                        }

                        return new Node(Entry, Name, Key, (Node[])Children.Clone());
                    }
                }
            }

            /// <summary>
            /// Creates the tree that the legacy resolver creates, with the items that are cycles or might be downgraded before the other items of their parent and the centrally
            /// managed versions after the other items of the project.
            /// </summary>
            private GraphNode<RemoteResolveResult> CreateLegacyTree(Entry root, GraphItem<RemoteResolveResult> projectItem)
            {
                GraphNode<RemoteResolveResult> rootNode = new(root.Info.Key) { Item = projectItem };
                Dictionary<string, List<GraphNode<RemoteResolveResult>>> declaringNodes = new(StringComparer.OrdinalIgnoreCase);
                List<GraphNode<RemoteResolveResult>> centralNodes = new(root.CentralChildren.Count);

                AddLegacyNodes(rootNode, root, declaringNodes);

                foreach (Child centralChild in root.CentralChildren)
                {
                    _token.ThrowIfCancellationRequested();
                    GraphItem<RemoteResolveResult> item = centralChild.Info.Item;

                    GraphNode<RemoteResolveResult> centralNode = new(centralChild.Info.Key)
                    {
                        Item = new GraphItem<RemoteResolveResult>(item.Key) { Data = item.Data, IsCentralTransitive = true },
                        OuterNode = rootNode,
                    };

                    rootNode.InnerNodes.Add(centralNode);
                    centralNodes.Add(centralNode);

                    AddLegacyNodes(centralNode, centralChild.Entry, declaringNodes);
                }

                foreach (GraphNode<RemoteResolveResult> centralNode in centralNodes)
                {
                    foreach (GraphNode<RemoteResolveResult> declaringNode in declaringNodes[centralNode.Item!.Key.Name])
                    {
                        _token.ThrowIfCancellationRequested();
                        centralNode.ParentNodes.Add(declaringNode);
                    }
                }

                return rootNode;
            }

            /// <summary>
            /// Adds the subtree of an entry under a node, in the order that the legacy resolver walks it, keeping track of the nodes that declared each centrally managed version.
            /// </summary>
            private void AddLegacyNodes(GraphNode<RemoteResolveResult> node, Entry entry, Dictionary<string, List<GraphNode<RemoteResolveResult>>> declaringNodes)
            {
                Stack<(GraphNode<RemoteResolveResult> Node, Entry Entry)> stack = new();
                stack.Push((node, entry));

                while (stack.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    (GraphNode<RemoteResolveResult> current, Entry currentEntry) = stack.Pop();

                    if (currentEntry.CentralTransitiveDependencies != null)
                    {
                        foreach (LibraryDependency centralDependency in currentEntry.CentralTransitiveDependencies)
                        {
                            if (!declaringNodes.TryGetValue(centralDependency.Name, out List<GraphNode<RemoteResolveResult>>? nodes))
                            {
                                nodes = new List<GraphNode<RemoteResolveResult>>();
                                declaringNodes.Add(centralDependency.Name, nodes);
                            }

                            nodes.Add(current);
                        }
                    }

                    foreach (Leaf leaf in currentEntry.Leaves)
                    {
                        current.InnerNodes.Add(new GraphNode<RemoteResolveResult>(leaf.Dependency.LibraryRange)
                        {
                            Disposition = leaf.IsCycle ? Disposition.Cycle : Disposition.PotentiallyDowngraded,
                            OuterNode = current,
                        });
                    }

                    int first = current.InnerNodes.Count;

                    foreach (Child child in currentEntry.Children)
                    {
                        current.InnerNodes.Add(new GraphNode<RemoteResolveResult>(child.Info.Key) { Item = child.Info.Item, OuterNode = current });
                    }

                    // The legacy resolver walks the tree depth first
                    for (int i = currentEntry.Children.Length - 1; i >= 0; i--)
                    {
                        stack.Push((current.InnerNodes[first + i], currentEntry.Children[i].Entry));
                    }
                }
            }

            /// <summary>
            /// Gets the subtree for an item at a position in the tree with the specified ancestors, reusing a subtree that was computed for ancestors that give the same answers.
            /// </summary>
            private async Task<Entry> GetEntryAsync(ItemInfo info, NodeKind kind, Frame? frames)
            {
                int count = 0;

                // The ancestors of the first entry are at most the project, so their order does not matter
                for (Frame? frame = frames; frame != null; frame = frame.Outer)
                {
                    AddFrame(frame);
                }

                _pending[count++] = StartEntry(info, kind, frames);

                while (true)
                {
                    _token.ThrowIfCancellationRequested();
                    Entry entry = _pending[count - 1].Entry;
                    int nextChild = _pending[count - 1].NextChild;

                    if (nextChild < entry.Children.Length)
                    {
                        ItemInfo childInfo = entry.Children[nextChild].Info;

                        if (!childInfo.IsLoaded)
                        {
                            await childInfo.LoadAsync();
                        }

                        // The children share the frames of their parent, which are only allocated for an entry with children
                        Frame? childFrames = _pending[count - 1].ChildFrames;

                        if (childFrames == null)
                        {
                            childFrames = _pending[count - 1].ChildFrames = new Frame(entry.Info, entry.Frames);
                            AddFrame(childFrames);
                        }

                        Entry? childEntry = FindEntry(childInfo, childFrames);

                        if (childEntry == null)
                        {
                            PendingEntry child = StartEntry(childInfo, NodeKind.Normal, childFrames);

                            if (count == _pending.Length)
                            {
                                Array.Resize(ref _pending, count * 2);
                            }

                            _pending[count++] = child;
                        }
                        else
                        {
                            entry.Children[nextChild] = new Child(childInfo, childEntry);
                            _pending[count - 1].NextChild++;
                        }

                        continue;
                    }

                    if (_pending[count - 1].ChildFrames is { } finishedFrames)
                    {
                        RemoveFrame(finishedFrames);
                    }

                    _pending[--count] = default;

                    if (entry.Info.LastEntry == null)
                    {
                        entry.Info.FirstEntry = entry;
                    }
                    else
                    {
                        entry.Info.LastEntry.NextEntry = entry;
                    }

                    entry.Info.LastEntry = entry;

                    if (count == 0)
                    {
                        for (Frame? frame = frames; frame != null; frame = frame.Outer)
                        {
                            RemoveFrame(frame);
                        }

                        return entry;
                    }

                    Entry parent = _pending[count - 1].Entry;
                    parent.Children[_pending[count - 1].NextChild++] = new Child(entry.Info, entry);
                }
            }

            /// <summary>
            /// Finds an entry of an item that was computed for ancestors that give the same answers as the specified ancestors.
            /// </summary>
            /// <remarks>
            /// Every entry of an item that is a dependency of another item is a transitive dependency: the project is not a dependency of any item, and a centrally managed
            /// version has the range that the project declares for its name, which eclipses every dependency with that range under the project.
            /// </remarks>
            private Entry? FindEntry(ItemInfo info, Frame frames)
            {
                for (Entry? variant = info.FirstEntry; variant != null; variant = variant.NextEntry)
                {
                    if (GivesSameAnswers(variant, frames))
                    {
                        return variant;
                    }
                }

                return null;
            }

            /// <summary>
            /// Determines whether the specified ancestors give the same answers as the ancestors of an entry to the dependencies declared in its subtree that are not answered
            /// in the subtree.
            /// </summary>
            /// <remarks>
            /// Both sets of ancestors end with the same ancestors, which give the same answers, and an ancestor only answers a dependency with its own name or the name of one
            /// of its dependencies, so only the dependencies with those names of the other ancestors are compared.  Collecting them for each comparison instead of collecting
            /// every dependency of the subtree once for each entry keeps the time and memory linear for a long chain of dependencies.
            /// </remarks>
            private bool GivesSameAnswers(Entry variant, Frame frames)
            {
                // Every entry that is compared is a dependency of another entry or a centrally managed version under the project, so it has ancestors
                Frame variantFrames = variant.Frames!;
                Frame? common = frames;
                Frame? variantCommon = variantFrames;
                int depth = frames.Depth;
                int variantDepth = variantFrames.Depth;

                for (; depth > variantDepth; depth--)
                {
                    common = common!.Outer;
                }

                for (; variantDepth > depth; variantDepth--)
                {
                    variantCommon = variantCommon!.Outer;
                }

                // The project has a different frame for its centrally managed versions, so the ancestors might not have a common frame
                while (!ReferenceEquals(common, variantCommon))
                {
                    common = common!.Outer;
                    variantCommon = variantCommon!.Outer;
                }

                HashSet<string> names = _answeredNames;
                names.Clear();
                AddAnsweredNames(names, frames, common);
                AddAnsweredNames(names, variantFrames, common);

                List<LibraryRange>? queries = CollectQueries(variant, names);

                if (queries != null)
                {
                    foreach (LibraryRange query in queries)
                    {
                        if (Evaluate(query, frames, out _) != Evaluate(query, variantFrames, out _))
                        {
                            return false;
                        }
                    }
                }

                return true;
            }

            /// <summary>
            /// Adds the names that the ancestors before a common ancestor answer, which are their own names and the names of their dependencies.
            /// </summary>
            private static void AddAnsweredNames(HashSet<string> names, Frame? frames, Frame? common)
            {
                for (Frame? frame = frames; !ReferenceEquals(frame, common); frame = frame.Outer)
                {
                    names.Add(frame!.Info.Item.Data.Match.Library.Name);

                    foreach (LibraryDependency dependency in frame.Info.Item.Data.Dependencies)
                    {
                        names.Add(dependency.Name);
                    }
                }
            }

            /// <summary>
            /// Collects the dependencies with the specified names that are declared in the subtree of an entry and not answered in the subtree, which are the dependencies of the
            /// entry and the collected dependencies of its children that the entry does not answer.
            /// </summary>
            private List<LibraryRange>? CollectQueries(Entry root, HashSet<string> names)
            {
                // The subtrees share entries, so the dependencies of each entry are collected once for each comparison
                int mark = ++_queryMark;
                Stack<(Entry Entry, int NextChild)> stack = _traversal;
                stack.Push((root, 0));
                root.QueryMark = mark;

                while (stack.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    (Entry current, int nextChild) = stack.Pop();

                    if (nextChild < current.Children.Length)
                    {
                        stack.Push((current, nextChild + 1));
                        Entry child = current.Children[nextChild].Entry;

                        if (child.QueryMark != mark)
                        {
                            child.QueryMark = mark;
                            stack.Push((child, 0));
                        }

                        continue;
                    }

                    List<LibraryRange>? queries = null;

                    foreach (LibraryDependency dependency in current.Info.Item.Data.Dependencies)
                    {
                        if (names.Contains(dependency.Name) && IsWalked(dependency, current.Kind))
                        {
                            AddQuery(ref queries, dependency.LibraryRange);
                        }
                    }

                    foreach (Child child in current.Children)
                    {
                        if (child.Entry.Queries != null)
                        {
                            foreach (LibraryRange query in child.Entry.Queries)
                            {
                                if (!current.Info.TryEvaluate(query, out _, out _))
                                {
                                    AddQuery(ref queries, query);
                                }
                            }
                        }
                    }

                    current.Queries = queries;
                }

                return root.Queries;

                static void AddQuery(ref List<LibraryRange>? queries, LibraryRange query)
                {
                    queries ??= new List<LibraryRange>();

                    // The same dependency is found through every path to an entry that is shared, so it is only added once
                    if (!queries.Contains(query))
                    {
                        queries.Add(query);
                    }
                }
            }

            private PendingEntry StartEntry(ItemInfo info, NodeKind kind, Frame? frames)
            {
                Entry entry = new(info, kind) { Frames = frames };
                List<ItemInfo> childInfos = _childInfos;
                childInfos.Clear();

                List<LibraryDependency> dependencies = info.Item.Data.Dependencies;

                for (int i = 0; i < dependencies.Count; i++)
                {
                    LibraryDependency dependency = dependencies[i];

                    if (!IsWalked(dependency, kind))
                    {
                        continue;
                    }

                    // A dependency with the same name as the item is always a cycle, even for the project
                    if (StringComparer.OrdinalIgnoreCase.Equals(dependency.Name, info.Key.Name))
                    {
                        entry.AddLeaf(dependency, isCycle: true);
                        continue;
                    }

                    // The answers to the dependencies of the item are computed again if the entry might be reused, since the ancestors give the same answers
                    byte answer = EvaluateOnPath(dependency.LibraryRange, out LibraryDependency? conflictingDependency);
                    if ((answer & CentralTransitiveMark) != 0)
                    {
                        entry.AddCentralTransitiveDependency(conflictingDependency!);
                    }

                    switch (answer & ResultMask)
                    {
                        case Acceptable:
                            childInfos.Add(GetItemInfo(dependency.LibraryRange));
                            break;
                        case PotentiallyDowngraded:
                            entry.AddLeaf(dependency, isCycle: false);
                            break;
                        case Cycle:
                            entry.AddLeaf(dependency, isCycle: true);
                            break;
                    }
                }

                if (childInfos.Count > 0)
                {
                    // The entries of the children are set as their subtrees are computed
                    entry.Children = new Child[childInfos.Count];

                    for (int i = 0; i < childInfos.Count; i++)
                    {
                        entry.Children[i] = new Child(childInfos[i], entry: null!);
                    }

                    childInfos.Clear();
                }

                return new PendingEntry(entry);
            }

            /// <summary>
            /// Determines whether a dependency of an item is walked. Centrally managed versions are not dependencies and PrivateAssets=All dependencies are only walked for
            /// the project and centrally managed versions.
            /// </summary>
            private static bool IsWalked(LibraryDependency dependency, NodeKind kind)
            {
                return dependency.ReferenceType != LibraryDependencyReferenceType.None
                    && (kind != NodeKind.Normal || dependency.SuppressParent != LibraryIncludeFlags.All);
            }

            /// <summary>
            /// Adds an ancestor of the entries that are being started to the ancestors of each name that it answers, which are its own name and the names of its dependencies.
            /// </summary>
            private void AddFrame(Frame frame)
            {
                AddFrame(frame.Info.Item.Data.Match.Library.Name, frame);

                foreach (LibraryDependency dependency in frame.Info.Item.Data.Dependencies)
                {
                    AddFrame(dependency.Name, frame);
                }
            }

            private void AddFrame(string name, Frame frame)
            {
                if (!_framesByName.TryGetValue(name, out List<Frame>? frames))
                {
                    frames = new List<Frame>();
                    _framesByName.Add(name, frames);
                }

                frames.Add(frame);
            }

            /// <summary>
            /// Removes the nearest ancestor of the entries that are being started, which was the last one added.
            /// </summary>
            private void RemoveFrame(Frame frame)
            {
                RemoveLast(frame.Info.Item.Data.Match.Library.Name);

                foreach (LibraryDependency dependency in frame.Info.Item.Data.Dependencies)
                {
                    RemoveLast(dependency.Name);
                }

                void RemoveLast(string name)
                {
                    List<Frame> frames = _framesByName[name];
                    frames.RemoveAt(frames.Count - 1);
                }
            }

            /// <summary>
            /// Determines what the ancestors of the entry that is being started do with one of its dependencies, like <see cref="Evaluate" />, but only asks the ancestors
            /// that answer its name, so that it does not take time proportional to the depth of the tree for each dependency.
            /// </summary>
            private byte EvaluateOnPath(LibraryRange dependency, out LibraryDependency? conflictingDependency)
            {
                if (_framesByName.TryGetValue(dependency.Name, out List<Frame>? frames))
                {
                    for (int i = frames.Count - 1; i >= 0; i--)
                    {
                        if (frames[i].Info.TryEvaluate(dependency, out byte answer, out conflictingDependency))
                        {
                            return answer;
                        }
                    }
                }

                conflictingDependency = null;
                return Acceptable;
            }

            /// <summary>
            /// Determines what the ancestors of an item do with a dependency that the item declares, which is the first answer from the nearest ancestor.
            /// </summary>
            private static byte Evaluate(LibraryRange dependency, Frame? frames, out LibraryDependency? conflictingDependency)
            {
                for (Frame? frame = frames; frame != null; frame = frame.Outer)
                {
                    if (frame.Info.TryEvaluate(dependency, out byte answer, out conflictingDependency))
                    {
                        return answer;
                    }
                }

                conflictingDependency = null;
                return Acceptable;
            }

            /// <summary>
            /// Gets the item of a declared dependency, which must be loaded with <see cref="ItemInfo.LoadAsync" /> before it is used unless it is already loaded.
            /// </summary>
            private ItemInfo GetItemInfo(LibraryRange declaredRange)
            {
                ItemInfo? info;

                if (_runtimeGraph == null || _runtimeIdentifier == null)
                {
                    // Without runtime dependencies, every range is its declared range
                    if (!_itemsByRange.TryGetValue(declaredRange, out info))
                    {
                        info = CreateItemInfo(declaredRange, runtimeDependencies: null);
                        _itemsByRange.Add(declaredRange, info);
                    }

                    return info;
                }

                if (_itemsByDeclaredRange.TryGetValue(declaredRange, out info))
                {
                    return info;
                }

                LibraryRange range = declaredRange;
                HashSet<LibraryDependency>? runtimeDependencies = null;

                RemoteDependencyWalker.EvaluateRuntimeDependencies(ref range, _runtimeIdentifier, _runtimeGraph, ref runtimeDependencies);

                if (!_itemsByRange.TryGetValue(range, out info))
                {
                    info = CreateItemInfo(range, runtimeDependencies);
                    _itemsByRange.Add(range, info);
                }

                _itemsByDeclaredRange.Add(declaredRange, info);

                return info;
            }

            private async Task<ItemInfo> GetLoadedItemInfoAsync(LibraryRange declaredRange)
            {
                ItemInfo info = GetItemInfo(declaredRange);

                if (!info.IsLoaded)
                {
                    await info.LoadAsync();
                }

                return info;
            }

            private ItemInfo CreateItemInfo(LibraryRange range, HashSet<LibraryDependency>? runtimeDependencies)
            {
                Task<GraphItem<RemoteResolveResult>> findLibraryTask = ResolverUtility.FindLibraryCachedAsync(
                    range,
                    _frameworkRuntimeDefinition.Framework,
                    _runtimeIdentifier,
                    _frameworkRuntimeDefinition.TargetAlias,
                    _context,
                    _token);

                // Without runtime dependencies or packages to prune, the item is the one that was found, which is what DependencyGraphItem.GetGraphItemAsync returns
                if (runtimeDependencies == null && _packagesToPrune.Count == 0)
                {
                    return new ItemInfo(range, findLibraryTask);
                }

                DependencyGraphItem dependencyGraphItem = new()
                {
                    FindLibraryTask = findLibraryTask,
                    LibraryDependency = new LibraryDependency(range),
                    RuntimeDependencies = runtimeDependencies,
                };

                // Apply the same pruning and runtime dependencies as when the graph was resolved
                return new ItemInfo(range, dependencyGraphItem.GetGraphItemAsync(
                    _projectRestoreMetadata,
                    _packagesToPrune,
                    enablePruningWarnings: false,
                    isRootProject: false,
                    _frameworkRuntimeDefinition.Name,
                    NullLogger.Instance));
            }

            /// <summary>
            /// Finds the centrally managed versions that eclipse a transitive dependency and the items that declare those dependencies, in the order that they are found when
            /// walking the tree depth first.
            /// </summary>
            private void CollectCentralTransitiveDependencies(
                Entry start,
                List<Entry> visited,
                List<LibraryDependency> centralDependencies,
                HashSet<string> centralNames)
            {
                Stack<Entry> stack = new();
                stack.Push(start);

                while (stack.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    Entry entry = stack.Pop();

                    // The subtree of an entry that was already visited only has dependencies that were already found
                    if (entry.IsVisited)
                    {
                        continue;
                    }

                    entry.IsVisited = true;
                    visited.Add(entry);

                    if (entry.CentralTransitiveDependencies != null)
                    {
                        foreach (LibraryDependency centralDependency in entry.CentralTransitiveDependencies)
                        {
                            if (centralNames.Add(centralDependency.Name))
                            {
                                centralDependencies.Add(centralDependency);
                            }
                        }
                    }

                    for (int i = entry.Children.Length - 1; i >= 0; i--)
                    {
                        stack.Push(entry.Children[i].Entry);
                    }
                }
            }

            /// <summary>
            /// Adds every dependency in breadth-first order, including the ones that were rejected.
            /// </summary>
            private void AddResolvedDependencies(Entry root, List<Entry> entries, HashSet<ResolvedDependencyKey> resolvedDependencies)
            {
                foreach (Entry entry in entries)
                {
                    entry.IsVisited = false;
                }

                entries.Clear();
                entries.Add(root);
                root.IsVisited = true;

                for (int position = 0; position < entries.Count; position++)
                {
                    _token.ThrowIfCancellationRequested();
                    Entry entry = entries[position];
                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);

                    for (int i = 0; i < count; i++)
                    {
                        Child child = GetChild(entry, i);

                        if (child.Info.Item.Key.Type != LibraryType.Unresolved)
                        {
                            resolvedDependencies.Add(new ResolvedDependencyKey(parent: entry.Info.Item.Key, range: child.Info.Key.VersionRange, child: child.Info.Item.Key));
                        }

                        if (!child.Entry.IsVisited)
                        {
                            child.Entry.IsVisited = true;
                            entries.Add(child.Entry);
                        }
                    }
                }
            }

            private bool IsSelected(ItemInfo info)
            {
                return _selected.TryGetValue(info.Key.Name, out GraphItem<RemoteResolveResult>? selected) && selected.Key.Equals(info.Item.Key);
            }

            private bool IsAcceptedChild(Entry parent, int index)
            {
                if (index < parent.Children.Length)
                {
                    return IsSelected(parent.Children[index].Info);
                }

                return IsSelected(parent.CentralChildren[index - parent.Children.Length].Info);
            }

            /// <summary>
            /// Adds every cycle in breadth first order of the tree.
            /// </summary>
            private void AddCycles(Entry root, AnalyzeResult<RemoteResolveResult> result)
            {
                PathStep? firstCycle = FindFirst(root, static entry => entry.HasCycle, static entry => entry.FirstCycle, static (entry, step) => entry.FirstCycle = step, FirstCycleInEntry, isAccepted: null, mark: 1);

                if (firstCycle == null)
                {
                    return;
                }

                Queue<(Entry Entry, GraphNode<RemoteResolveResult> Node)> queue = new();
                queue.Enqueue((root, CreateRootNode(root)));

                while (queue.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    (Entry entry, GraphNode<RemoteResolveResult> node) = queue.Dequeue();

                    foreach (Leaf leaf in entry.Leaves)
                    {
                        if (leaf.IsCycle)
                        {
                            result.Cycles.Add(new GraphNode<RemoteResolveResult>(leaf.Dependency.LibraryRange)
                            {
                                Disposition = Disposition.Cycle,
                                OuterNode = node,
                            });
                        }
                    }

                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);
                    for (int i = 0; i < count; i++)
                    {
                        Child child = GetChild(entry, i);
                        if (child.Entry.FirstCycle != null)
                        {
                            queue.Enqueue((child.Entry, CreateChildNode(child, node)));
                        }
                    }
                }

                static PathStep? FirstCycleInEntry(Entry entry)
                {
                    // Only entries with a cycle are searched, and a cycle is always one of their leaves
                    int i = entry.Leaves.FindIndex(static leaf => leaf.IsCycle);

                    return new PathStep(1, i, child: null, next: null);
                }
            }

            /// <summary>
            /// Adds every version conflict in breadth first order of the accepted tree.
            /// </summary>
            private void AddVersionConflicts(Entry root, AnalyzeResult<RemoteResolveResult> result)
            {
                PathStep? firstConflict = FindFirst(
                    root,
                    entry => FirstConflictInEntry(entry) != null,
                    static entry => entry.FirstConflict,
                    static (entry, step) => entry.FirstConflict = step,
                    FirstConflictInEntry,
                    isAccepted: IsAcceptedChild,
                    mark: 2);

                if (firstConflict == null)
                {
                    return;
                }

                Dictionary<string, GraphNode<RemoteResolveResult>> selectedNodes = new(StringComparer.OrdinalIgnoreCase);
                Queue<(Entry Entry, GraphNode<RemoteResolveResult> Node)> queue = new();
                queue.Enqueue((root, CreateRootNode(root)));

                while (queue.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    (Entry entry, GraphNode<RemoteResolveResult> node) = queue.Dequeue();
                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);

                    for (int i = 0; i < count; i++)
                    {
                        Child child = GetChild(entry, i);

                        if (IsConflict(child))
                        {
                            string name = child.Info.Key.Name;
                            if (!selectedNodes.TryGetValue(name, out GraphNode<RemoteResolveResult>? selected))
                            {
                                selected = CreateSelectedNode(root, FindLastAccepted(root, name)!);
                                selectedNodes.Add(name, selected);
                            }
                            result.VersionConflicts.Add(new VersionConflictResult<RemoteResolveResult>
                            {
                                Selected = selected,
                                Conflicting = CreateChildNode(child, node),
                            });
                        }
                        else if (IsAcceptedChild(entry, i) && child.Entry.FirstConflict != null)
                        {
                            queue.Enqueue((child.Entry, CreateChildNode(child, node)));
                        }
                    }
                }

                PathStep? FirstConflictInEntry(Entry entry)
                {
                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);

                    for (int i = 0; i < count; i++)
                    {
                        Child child = GetChild(entry, i);

                        if (IsConflict(child))
                        {
                            return new PathStep(1, i, child, next: null);
                        }
                    }

                    return null;
                }

                bool IsConflict(Child child)
                {
                    LibraryRange range = child.Info.Key;

                    if (range.VersionRange == null
                        || IsSelected(child.Info)
                        || !_selected.TryGetValue(range.Name, out GraphItem<RemoteResolveResult>? selectedItem)
                        || selectedItem.Key.Version == null)
                    {
                        return false;
                    }

                    LibraryIdentity selected = selectedItem.Key;
                    LibraryDependencyTarget selectedType = LibraryDependencyTargetUtils.Parse(selected.Type);

                    // A dependency that does not allow the selected type is not a conflict, so a selected project overrides a package dependency, and a dependency that
                    // allows a project resolves to the project whatever its range, so it is the selected item. Otherwise the selected item has an accepted entry, because
                    // the selected items are the items that the legacy resolver accepts whenever this analysis is used.
                    return (range.TypeConstraint & selectedType) != LibraryDependencyTarget.None
                        && !range.VersionRange.Satisfies(selected.Version);
                }
            }

            /// <summary>
            /// Finds the last accepted position of an item with the specified name in breadth first order, which is the deepest position with the largest path.
            /// </summary>
            private PathStep? FindLastAccepted(Entry root, string name)
            {
                Dictionary<Entry, PathStep?> results = new();

                // Visit the accepted subtree in post order so that every child is known before its parent
                Stack<(Entry Entry, int NextChild)> stack = new();
                stack.Push((root, 0));

                while (stack.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    (Entry entry, int nextChild) = stack.Pop();
                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);

                    if (nextChild < count)
                    {
                        stack.Push((entry, nextChild + 1));

                        Entry childEntry = GetChild(entry, nextChild).Entry;

                        // An entry is never its own descendant, so a child that is not known yet is not on the stack
                        if (IsAcceptedChild(entry, nextChild) && !results.ContainsKey(childEntry))
                        {
                            stack.Push((childEntry, 0));
                        }

                        continue;
                    }

                    PathStep? best = null;

                    for (int i = 0; i < count; i++)
                    {
                        Child child = GetChild(entry, i);

                        // Only the accepted children were visited, since whether a child is accepted only depends on its item
                        if (!results.TryGetValue(child.Entry, out PathStep? deeper))
                        {
                            continue;
                        }

                        PathStep? candidate = StringComparer.OrdinalIgnoreCase.Equals(child.Info.Key.Name, name)
                            ? new PathStep(1, i, child, next: null)
                            : null;

                        if (deeper != null)
                        {
                            candidate = new PathStep(deeper.Depth + 1, i, child, deeper);
                        }

                        if (candidate != null && (best == null || PathStep.Compare(candidate, best) > 0))
                        {
                            best = candidate;
                        }
                    }

                    results[entry] = best;
                }

                return results[root];
            }

            /// <summary>
            /// Adds the downgrades of the accepted tree in breadth first order. A dependency that was eclipsed by a lower version of an ancestor is downgraded to the farthest
            /// accepted item with the same name that its ancestors declared, unless a farther ancestor declared a version that is not lower.
            /// </summary>
            private void AddDowngrades(Entry root, AnalyzeResult<RemoteResolveResult> result)
            {
                if (!HasPotentialDowngrade(root))
                {
                    return;
                }

                List<(int[] Position, DowngradeResult<RemoteResolveResult> Downgrade)> downgrades = new();
                List<(Entry Entry, int Index)> path = new() { (root, -1) };
                List<int> nextChildren = new() { 0 };

                FindLeafDowngrades();

                // Walk the accepted tree depth first with an explicit stack, since the tree can be deeper than the call stack allows
                while (path.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    int top = path.Count - 1;
                    Entry entry = path[top].Entry;
                    int i = nextChildren[top];

                    if (i == entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0))
                    {
                        path.RemoveAt(top);
                        nextChildren.RemoveAt(top);
                        continue;
                    }

                    nextChildren[top] = i + 1;

                    if (IsAcceptedChild(entry, i) && HasPotentialDowngrade(GetChild(entry, i).Entry))
                    {
                        path.Add((GetChild(entry, i).Entry, i));
                        nextChildren.Add(0);
                        FindLeafDowngrades();
                    }
                }

                downgrades.Sort(static (x, y) => ComparePositions(x.Position, y.Position));

                foreach ((int[] _, DowngradeResult<RemoteResolveResult> downgrade) in downgrades)
                {
                    result.Downgrades.Add(downgrade);
                }

                void FindLeafDowngrades()
                {
                    Entry entry = path[path.Count - 1].Entry;

                    for (int leafIndex = 0; leafIndex < entry.Leaves.Count; leafIndex++)
                    {
                        Leaf leaf = entry.Leaves[leafIndex];

                        if (!IsPotentialDowngrade(leaf))
                        {
                            continue;
                        }

                        VersionRange leafRange = leaf.Dependency.LibraryRange.VersionRange!;
                        (int PathIndex, int ChildIndex)? downgradedTo = null;

                        for (int pathIndex = path.Count - 1; pathIndex >= 0; pathIndex--)
                        {
                            Entry ancestor = path[pathIndex].Entry;
                            int count = ancestor.Children.Length + (ancestor == root ? root.CentralChildren.Count : 0);

                            for (int i = 0; i < count; i++)
                            {
                                Child side = GetChild(ancestor, i);

                                if (!StringComparer.OrdinalIgnoreCase.Equals(side.Info.Key.Name, leaf.Dependency.Name))
                                {
                                    continue;
                                }

                                VersionRange? sideRange = side.Info.Key.VersionRange;

                                if (sideRange != null && !RemoteDependencyWalker.IsGreaterThanOrEqualTo(sideRange, leafRange))
                                {
                                    downgradedTo = (pathIndex, i);
                                }
                                else
                                {
                                    downgradedTo = null;
                                }
                            }
                        }

                        if (downgradedTo is (int toPathIndex, int toChildIndex)
                            && IsAcceptedChild(path[toPathIndex].Entry, toChildIndex))
                        {
                            AddDowngrade(leaf, leafIndex, toPathIndex, toChildIndex);
                        }
                    }
                }

                void AddDowngrade(Leaf leaf, int leafIndex, int toPathIndex, int toChildIndex)
                {
                    GraphNode<RemoteResolveResult> parentNode = CreatePathNodes(path.Count - 1);
                    GraphNode<RemoteResolveResult> toParentNode = parentNode;

                    for (int i = path.Count - 1; i > toPathIndex; i--)
                    {
                        toParentNode = toParentNode.OuterNode!;
                    }

                    Entry toParent = path[toPathIndex].Entry;
                    Child downgradedTo = GetChild(toParent, toChildIndex);

                    // Only the centrally managed versions are centrally managed, since every other dependency with the same name is eclipsed by them
                    bool isCentralTransitive = toChildIndex >= toParent.Children.Length;

                    int[] position = new int[path.Count];

                    for (int i = 1; i < path.Count; i++)
                    {
                        Entry parent = path[i - 1].Entry;
                        position[i - 1] = parent.Leaves.Count + path[i].Index;
                    }

                    position[path.Count - 1] = leafIndex;

                    downgrades.Add((position, new DowngradeResult<RemoteResolveResult>
                    {
                        DowngradedFrom = new GraphNode<RemoteResolveResult>(leaf.Dependency.LibraryRange)
                        {
                            Disposition = Disposition.PotentiallyDowngraded,
                            OuterNode = parentNode,
                        },
                        DowngradedTo = new GraphNode<RemoteResolveResult>(downgradedTo.Info.Key)
                        {
                            Disposition = Disposition.Accepted,
                            Item = new GraphItem<RemoteResolveResult>(downgradedTo.Info.Item.Key)
                            {
                                Data = downgradedTo.Info.Item.Data,
                                IsCentralTransitive = isCentralTransitive,
                            },
                            OuterNode = toParentNode,
                        },
                    }));
                }

                GraphNode<RemoteResolveResult> CreatePathNodes(int last)
                {
                    GraphNode<RemoteResolveResult> node = new(root.Info.Key) { Item = root.Info.Item, Disposition = Disposition.Accepted };

                    for (int i = 1; i <= last; i++)
                    {
                        Child child = GetChild(path[i - 1].Entry, path[i].Index);

                        node = new GraphNode<RemoteResolveResult>(child.Info.Key) { Item = child.Info.Item, Disposition = Disposition.Accepted, OuterNode = node };
                    }

                    return node;
                }

                bool IsPotentialDowngrade(Leaf leaf)
                {
                    // A downgrade to an accepted item needs a range that the selected version does not satisfy.  A leaf that is not a cycle was potentially downgraded, which needs a version range.
                    return !leaf.IsCycle
                        && _selected.TryGetValue(leaf.Dependency.Name, out GraphItem<RemoteResolveResult>? selected)
                        && selected.Key.Version != null
                        && !leaf.Dependency.LibraryRange.VersionRange!.Satisfies(selected.Key.Version);
                }

                bool HasPotentialDowngrade(Entry start)
                {
                    if (start.PotentialDowngrade != PotentialDowngrade.Unknown)
                    {
                        return start.PotentialDowngrade == PotentialDowngrade.Yes;
                    }

                    // Visit the accepted subtree in post order so that every child is known before its parent
                    Stack<(Entry Entry, int NextChild)> stack = _traversal;
                    stack.Push((start, 0));
                    start.PotentialDowngrade = PotentialDowngrade.No;

                    while (stack.Count > 0)
                    {
                        _token.ThrowIfCancellationRequested();
                        (Entry entry, int nextChild) = stack.Pop();
                        int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);

                        if (nextChild < count)
                        {
                            stack.Push((entry, nextChild + 1));

                            Entry childEntry = GetChild(entry, nextChild).Entry;

                            if (IsAcceptedChild(entry, nextChild) && childEntry.PotentialDowngrade == PotentialDowngrade.Unknown)
                            {
                                childEntry.PotentialDowngrade = PotentialDowngrade.No;
                                stack.Push((childEntry, 0));
                            }

                            continue;
                        }

                        bool hasPotential = false;

                        foreach (Leaf leaf in entry.Leaves)
                        {
                            if (IsPotentialDowngrade(leaf))
                            {
                                hasPotential = true;
                                break;
                            }
                        }

                        for (int i = 0; !hasPotential && i < count; i++)
                        {
                            hasPotential = IsAcceptedChild(entry, i) && GetChild(entry, i).Entry.PotentialDowngrade == PotentialDowngrade.Yes;
                        }

                        entry.PotentialDowngrade = hasPotential ? PotentialDowngrade.Yes : PotentialDowngrade.No;
                    }

                    return start.PotentialDowngrade == PotentialDowngrade.Yes;
                }
            }

            /// <summary>
            /// Finds the first position in breadth first order of the tree that matches, which is the shallowest position with the smallest path.
            /// </summary>
            private PathStep? FindFirst(
                Entry root,
                Func<Entry, bool> hasMatch,
                Func<Entry, PathStep?> getResult,
                Action<Entry, PathStep?> setResult,
                Func<Entry, PathStep?> firstInEntry,
                Func<Entry, int, bool>? isAccepted,
                int mark)
            {
                Stack<(Entry Entry, int NextChild)> stack = _traversal;
                stack.Push((root, 0));
                root.FindFirstMark = mark;

                while (stack.Count > 0)
                {
                    _token.ThrowIfCancellationRequested();
                    (Entry entry, int nextChild) = stack.Pop();
                    int count = entry.Children.Length + (entry == root ? root.CentralChildren.Count : 0);

                    if (nextChild < count)
                    {
                        stack.Push((entry, nextChild + 1));

                        Entry childEntry = GetChild(entry, nextChild).Entry;

                        if ((isAccepted == null || isAccepted(entry, nextChild)) && childEntry.FindFirstMark != mark)
                        {
                            childEntry.FindFirstMark = mark;
                            stack.Push((childEntry, 0));
                        }

                        continue;
                    }

                    PathStep? best = hasMatch(entry) ? firstInEntry(entry) : null;

                    for (int i = 0; i < count; i++)
                    {
                        if (isAccepted != null && !isAccepted(entry, i))
                        {
                            continue;
                        }

                        Child child = GetChild(entry, i);

                        // Every child was visited before its parent, since an entry is never its own descendant because a dependency with the name of an ancestor is a cycle leaf
                        PathStep? childBest = getResult(child.Entry);

                        if (childBest == null)
                        {
                            continue;
                        }

                        PathStep candidate = new(childBest.Depth + 1, entry.Leaves.Count + i, child, childBest);

                        if (best == null || PathStep.Compare(candidate, best) < 0)
                        {
                            best = candidate;
                        }
                    }

                    setResult(entry, best);
                }

                return getResult(root);
            }

            private static Child GetChild(Entry entry, int index)
            {
                return index < entry.Children.Length ? entry.Children[index] : entry.CentralChildren[index - entry.Children.Length];
            }

            /// <summary>
            /// Creates the nodes from the project to the last step of a path.
            /// </summary>
            private GraphNode<RemoteResolveResult> CreateSelectedNode(Entry root, PathStep path)
            {
                GraphNode<RemoteResolveResult> node = CreateRootNode(root);

                for (PathStep? step = path; step != null; step = step.Next)
                {
                    node = CreateChildNode(step.Child!.Value, node);
                }

                return node;
            }

            private static GraphNode<RemoteResolveResult> CreateRootNode(Entry root)
            {
                return new GraphNode<RemoteResolveResult>(root.Info.Key) { Item = root.Info.Item, Disposition = Disposition.Accepted };
            }

            private GraphNode<RemoteResolveResult> CreateChildNode(Child child, GraphNode<RemoteResolveResult> parent)
            {
                return new GraphNode<RemoteResolveResult>(child.Info.Key)
                {
                    Item = child.Info.Item,
                    OuterNode = parent,
                    Disposition = parent.Disposition == Disposition.Accepted && IsSelected(child.Info) ? Disposition.Accepted : Disposition.Rejected,
                };
            }

            private static int ComparePositions(int[] x, int[] y)
            {
                return x.Length != y.Length ? x.Length.CompareTo(y.Length) : x.AsSpan().SequenceCompareTo(y);
            }

            /// <summary>
            /// Represents an item and its declared dependencies after applying runtime dependencies and pruning.
            /// </summary>
            private sealed class ItemInfo
            {
                /// <summary>
                /// The number of dependencies up to which they are scanned instead of indexed by name.
                /// </summary>
                private const int MaxDependenciesToScan = 8;

                private Dictionary<string, List<LibraryDependency>>? _dependenciesByName;

                private GraphItem<RemoteResolveResult>? _item;

                private Task<GraphItem<RemoteResolveResult>>? _itemTask;

                public ItemInfo(LibraryRange key, GraphItem<RemoteResolveResult> item)
                {
                    Key = key;
                    _item = item;
                }

                /// <summary>
                /// Creates an item that is found by a task, which must be loaded with <see cref="LoadAsync" /> before it is used unless the task already completed.
                /// </summary>
                public ItemInfo(LibraryRange key, Task<GraphItem<RemoteResolveResult>> itemTask)
                {
                    Key = key;

                    if (itemTask.Status == TaskStatus.RanToCompletion)
                    {
                        _item = itemTask.Result;
                    }
                    else
                    {
                        _itemTask = itemTask;
                    }
                }

                /// <summary>
                /// Gets the <see cref="LibraryRange" /> used to find the item.
                /// </summary>
                public LibraryRange Key { get; }

                public GraphItem<RemoteResolveResult> Item => _item!;

                public bool IsLoaded => _item != null;

                /// <summary>
                /// Gets or sets the first entry of the item, which is followed by the other entries of the item in the order that they were created.
                /// </summary>
                public Entry? FirstEntry { get; set; }

                /// <summary>
                /// Gets or sets the last entry of the item.
                /// </summary>
                public Entry? LastEntry { get; set; }

                public async Task LoadAsync()
                {
                    _item = await _itemTask!;
                    _itemTask = null;
                }

                /// <summary>
                /// Determines what this item does with a dependency declared by one of its descendants.
                /// </summary>
                /// <param name="dependency">The <see cref="LibraryRange" /> of the dependency.</param>
                /// <param name="answer">The answer when the item decides.</param>
                /// <param name="conflictingDependency">The dependency of this item that decided.</param>
                /// <returns><see langword="true" /> if this item decides, otherwise <see langword="false" />.</returns>
                public bool TryEvaluate(LibraryRange dependency, out byte answer, out LibraryDependency? conflictingDependency)
                {
                    conflictingDependency = null;

                    if (StringComparer.OrdinalIgnoreCase.Equals(Item.Data.Match.Library.Name, dependency.Name))
                    {
                        answer = Cycle;
                        return true;
                    }

                    List<LibraryDependency> dependencies = Item.Data.Dependencies;

                    // Scanning a few dependencies in order finds the same declarations as the index, without allocating it
                    List<LibraryDependency>? declarations = dependencies.Count <= MaxDependenciesToScan
                        ? dependencies
                        : (_dependenciesByName ??= IndexDependencies(dependencies)).TryGetValue(dependency.Name, out List<LibraryDependency>? indexed) ? indexed : null;

                    if (declarations != null)
                    {
                        for (int i = 0; i < declarations.Count; i++)
                        {
                            LibraryDependency declaration = declarations[i];

                            if (StringComparer.OrdinalIgnoreCase.Equals(declaration.Name, dependency.Name) && TryDecide(dependency, declaration, out answer, out conflictingDependency))
                            {
                                return true;
                            }
                        }
                    }

                    answer = Acceptable;
                    return false;
                }

                private static bool TryDecide(LibraryRange dependency, LibraryDependency declaration, out byte answer, out LibraryDependency? conflictingDependency)
                {
                    conflictingDependency = null;

                    if (!dependency.IsEclipsedBy(declaration.LibraryRange))
                    {
                        answer = Acceptable;
                        return false;
                    }

                    answer = declaration.LibraryRange.VersionRange != null
                        && dependency.VersionRange != null
                        && !RemoteDependencyWalker.IsGreaterThanOrEqualTo(declaration.LibraryRange.VersionRange, dependency.VersionRange)
                            ? PotentiallyDowngraded
                            : Eclipsed;

                    // A centrally managed version is the only declaration without a reference type
                    if (declaration.ReferenceType == LibraryDependencyReferenceType.None)
                    {
                        answer |= CentralTransitiveMark;
                        conflictingDependency = declaration;
                    }

                    return true;
                }

                private static Dictionary<string, List<LibraryDependency>> IndexDependencies(List<LibraryDependency> dependencies)
                {
                    Dictionary<string, List<LibraryDependency>> dependenciesByName = new(dependencies.Count, StringComparer.OrdinalIgnoreCase);

                    foreach (LibraryDependency dependency in dependencies)
                    {
                        if (!dependenciesByName.TryGetValue(dependency.Name, out List<LibraryDependency>? declarations))
                        {
                            declarations = new List<LibraryDependency>(capacity: 1);
                            dependenciesByName.Add(dependency.Name, declarations);
                        }

                        declarations.Add(dependency);
                    }

                    return dependenciesByName;
                }
            }

            /// <summary>
            /// Represents an ancestor of a position in the tree.
            /// </summary>
            private sealed class Frame
            {
                public Frame(ItemInfo info, Frame? outer)
                {
                    Info = info;
                    Outer = outer;
                    Depth = outer == null ? 1 : outer.Depth + 1;
                }

                public ItemInfo Info { get; }

                public Frame? Outer { get; }

                /// <summary>
                /// Gets the number of ancestors, including this one.
                /// </summary>
                public int Depth { get; }
            }

            /// <summary>
            /// Represents a dependency that is a leaf in the tree because it is a cycle or might be downgraded.
            /// </summary>
            private readonly struct Leaf
            {
                public Leaf(LibraryDependency dependency, bool isCycle)
                {
                    Dependency = dependency;
                    IsCycle = isCycle;
                }

                public LibraryDependency Dependency { get; }

                public bool IsCycle { get; }
            }

            /// <summary>
            /// Represents a dependency that is walked and the subtree of its item.
            /// </summary>
            private readonly struct Child
            {
                public Child(ItemInfo info, Entry entry)
                {
                    Info = info;
                    Entry = entry;
                }

                public ItemInfo Info { get; }

                public Entry Entry { get; }
            }

            /// <summary>
            /// Represents the subtree of an item for every position in the tree where the ancestors give the same answers to the dependencies declared in the subtree.
            /// </summary>
            private sealed class Entry
            {
                private static readonly List<Leaf> NoLeaves = new(capacity: 0);

                // Only the project has centrally managed versions, which are set to a new list
                private static readonly List<Child> NoCentralChildren = new(capacity: 0);

                public Entry(ItemInfo info, NodeKind kind)
                {
                    Info = info;
                    Kind = kind;
                }

                public ItemInfo Info { get; }

                public NodeKind Kind { get; }

                /// <summary>
                /// Gets the ancestors of the item, which answer the dependencies declared in the subtree.
                /// </summary>
                public Frame? Frames { get; init; }

                /// <summary>
                /// Gets or sets the next entry of the same item, in the order that they were created.
                /// </summary>
                public Entry? NextEntry { get; set; }

                /// <summary>
                /// Gets or sets the last comparison of <see cref="CollectQueries" /> that visited the entry.
                /// </summary>
                public int QueryMark { get; set; }

                /// <summary>
                /// Gets or sets the dependencies that the last comparison of <see cref="CollectQueries" /> collected for the subtree.
                /// </summary>
                public List<LibraryRange>? Queries { get; set; }

                public List<Leaf> Leaves { get; private set; } = NoLeaves;

                public Child[] Children { get; set; } = Array.Empty<Child>();

                /// <summary>
                /// Gets or sets the centrally managed versions that are added under the project, which is only set for the project.
                /// </summary>
                public List<Child> CentralChildren { get; set; } = NoCentralChildren;

                /// <summary>
                /// Gets the centrally managed versions that eclipsed a dependency of this item.
                /// </summary>
                public List<LibraryDependency>? CentralTransitiveDependencies { get; private set; }

                public bool HasCycle { get; private set; }

                public PathStep? FirstCycle { get; set; }

                public PathStep? FirstConflict { get; set; }

                /// <summary>
                /// Gets or sets a value indicating whether the entry is in the subtree of the project, which marks the entries collected by <see cref="CollectCentralTransitiveDependencies" />.
                /// </summary>
                public bool IsVisited { get; set; }

                /// <summary>
                /// Gets or sets the last search of <see cref="FindFirst" /> that visited the entry.
                /// </summary>
                public int FindFirstMark { get; set; }

                /// <summary>
                /// Gets or sets whether the accepted subtree of the entry has a potential downgrade, which is computed by <c>AddDowngrades</c>.
                /// </summary>
                public PotentialDowngrade PotentialDowngrade { get; set; }

                public void AddLeaf(LibraryDependency dependency, bool isCycle)
                {
                    if (ReferenceEquals(Leaves, NoLeaves))
                    {
                        Leaves = new List<Leaf>();
                    }

                    Leaves.Add(new Leaf(dependency, isCycle));
                    HasCycle |= isCycle;
                }

                public void AddCentralTransitiveDependency(LibraryDependency dependency)
                {
                    CentralTransitiveDependencies ??= new List<LibraryDependency>();
                    CentralTransitiveDependencies.Add(dependency);
                }
            }

            /// <summary>
            /// An entry whose subtree is being computed.
            /// </summary>
            private struct PendingEntry
            {
                public PendingEntry(Entry entry)
                {
                    Entry = entry;
                    ChildFrames = null;
                    NextChild = 0;
                }

                public Entry Entry;

                public Frame? ChildFrames;

                public int NextChild;
            }

            /// <summary>
            /// Represents a path from an entry to a leaf or child in its subtree.
            /// </summary>
            private sealed class PathStep
            {
                public PathStep(int depth, int index, Child? child, PathStep? next)
                {
                    Depth = depth;
                    Index = index;
                    Child = child;
                    Next = next;
                }

                public int Depth { get; }

                /// <summary>
                /// Gets the position of the step in the children of its parent.
                /// </summary>
                public int Index { get; }

                public Child? Child { get; }

                public PathStep? Next { get; }

                /// <summary>
                /// Compares paths in breadth first order.
                /// </summary>
                public static int Compare(PathStep x, PathStep y)
                {
                    // Paths with the same depth from the same entry always start at different positions
                    return x.Depth != y.Depth ? x.Depth.CompareTo(y.Depth) : x.Index.CompareTo(y.Index);
                }
            }
        }
    }
}
