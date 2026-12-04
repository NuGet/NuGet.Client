// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using NuGet.DependencyResolver;
using NuGet.LibraryModel;
using NuGet.Versioning;

namespace NuGet.Commands
{
    internal sealed partial class DependencyGraphResolver
    {
        /// <summary>
        /// Analyzes the paths through a resolved graph to determine whether a dependency is overridden by a nearer declaration and whether cycles are walked.
        /// </summary>
        /// <remarks>
        /// A dependency of an item is walked unless the item or one of its ancestors on the path is or declares a dependency with the same name. Since the resolved graph
        /// only stores one path for each item, this class finds all of the paths that lead to an item's selected version.
        /// </remarks>
        private sealed class ResolvedGraphAnalyzer
        {
            /// <summary>
            /// The maximum number of dependencies to examine when searching for cycles, which bounds the work for graphs with large strongly connected components.
            /// </summary>
            private const int MaxCycleDetectionSteps = 100_000;

            private readonly Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> _resolvedDependencyGraphItems;

            private readonly ResolvedDependencyGraphItem _projectResolvedDependencyGraphItem;

            private readonly bool _isCentralPackageTransitivePinningEnabled;

            /// <summary>
            /// Stores the parents of each item whose dependency leads to the item's selected version.
            /// </summary>
            private Dictionary<LibraryDependencyIndex, List<LibraryDependencyIndex>>? _acceptedParents;

            /// <summary>
            /// Stores the children of each item whose dependency leads to the child's selected version.
            /// </summary>
            private Dictionary<LibraryDependencyIndex, List<LibraryDependencyIndex>>? _acceptedChildren;

            /// <summary>
            /// Stores the resolved items by their <see cref="LibraryRangeIndex" /> so that the items on a path can be found.
            /// </summary>
            private Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem>? _itemsByRangeIndex;

            public ResolvedGraphAnalyzer(
                Dictionary<LibraryDependencyIndex, ResolvedDependencyGraphItem> resolvedDependencyGraphItems,
                ResolvedDependencyGraphItem projectResolvedDependencyGraphItem,
                bool isCentralPackageTransitivePinningEnabled)
            {
                _resolvedDependencyGraphItems = resolvedDependencyGraphItems;
                _projectResolvedDependencyGraphItem = projectResolvedDependencyGraphItem;
                _isCentralPackageTransitivePinningEnabled = isCentralPackageTransitivePinningEnabled;
            }

            /// <summary>
            /// Determines if every path from the root to the specified parent goes through an item that declares the dependency, which overrides the parent's version range.
            /// </summary>
            /// <returns><see langword="true" /> if the dependency is overridden on every path, or <see langword="false" /> if there is a path without an override or the parent is not reached.</returns>
            public bool IsOverriddenOnAllPaths(LibraryDependencyIndex parentIndex, LibraryDependencyIndex dependencyIndex)
            {
                if (parentIndex == LibraryDependencyIndex.Project)
                {
                    return false;
                }

                EnsureAcceptedGraph();

                if (!_acceptedParents!.TryGetValue(parentIndex, out List<LibraryDependencyIndex>? parents))
                {
                    return false;
                }

                HashSet<LibraryDependencyIndex> visited = new() { parentIndex };
                Queue<LibraryDependencyIndex> queue = new(parents);

                while (queue.Count > 0)
                {
                    LibraryDependencyIndex index = queue.Dequeue();

                    if (!visited.Add(index))
                    {
                        continue;
                    }

                    if (index == LibraryDependencyIndex.Project)
                    {
                        return RootDeclares(dependencyIndex);
                    }

                    if (index == dependencyIndex || Declares(_resolvedDependencyGraphItems[index], dependencyIndex))
                    {
                        continue;
                    }

                    if (_acceptedParents.TryGetValue(index, out parents))
                    {
                        foreach (LibraryDependencyIndex parent in parents)
                        {
                            queue.Enqueue(parent);
                        }
                    }
                }

                return true;
            }

            /// <summary>
            /// Determines if the farthest ancestor on a path that declares the dependency declared a version that was not selected.  A lower version is only a downgrade
            /// when it is compared against the declaration of the farthest ancestor and that declaration leads to the selected version, otherwise the dependency is
            /// eclipsed by a declaration that is not in the graph.
            /// </summary>
            /// <param name="path">The path to the item that depends on the dependency, not including the item itself.</param>
            /// <param name="dependencyIndex">The <see cref="LibraryDependencyIndex" /> of the dependency.</param>
            /// <param name="selectedItem">The <see cref="ResolvedDependencyGraphItem" /> of the dependency's selected version.</param>
            public bool IsEclipsedByUnselectedDeclaration(LibraryRangeIndex[] path, LibraryDependencyIndex dependencyIndex, ResolvedDependencyGraphItem selectedItem)
            {
                if (_itemsByRangeIndex == null)
                {
                    _itemsByRangeIndex = new Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem>(_resolvedDependencyGraphItems.Count);

                    foreach (ResolvedDependencyGraphItem item in _resolvedDependencyGraphItems.Values)
                    {
                        _itemsByRangeIndex[item.LibraryRangeIndex] = item;
                    }
                }

                for (int position = 0; position < path.Length; position++)
                {
                    if (!_itemsByRangeIndex.TryGetValue(path[position], out ResolvedDependencyGraphItem? ancestor))
                    {
                        continue;
                    }

                    for (int i = 0; i < ancestor.Item.Data.Dependencies.Count; i++)
                    {
                        if (ancestor.GetDependencyIndexForDependencyAt(i) != dependencyIndex)
                        {
                            continue;
                        }

                        if (ancestor.GetRangeIndexForDependencyAt(i) == selectedItem.LibraryRangeIndex)
                        {
                            return false;
                        }

                        NuGetVersion? declaredVersion = ancestor.Item.Data.Dependencies[i].LibraryRange.VersionRange?.MinVersion;

                        return declaredVersion == null || declaredVersion != selectedItem.Item.Key.Version;
                    }
                }

                return false;
            }

            /// <summary>
            /// Finds the cycles that are walked from the root, where an item depends on an item above it and no item in between declares that dependency.  Only the first
            /// cycle found for each dependency is returned, since the cycles are used to report the first one and to determine which dependencies have errors.
            /// </summary>
            /// <param name="rootGraphNode">The <see cref="GraphNode{TItem}" /> of the root project.</param>
            /// <param name="cycles">The list to add a <see cref="GraphNode{TItem}" /> representing each cycle to.</param>
            public void FindCycles(GraphNode<RemoteResolveResult> rootGraphNode, List<GraphNode<RemoteResolveResult>> cycles)
            {
                Dictionary<LibraryDependencyIndex, int>? components = FindCyclicComponents();

                if (components == null)
                {
                    return;
                }

                EnsureAcceptedGraph();

                int budget = MaxCycleDetectionSteps;

                Dictionary<int, List<LibraryDependencyIndex>> membersByComponent = new();
                foreach (KeyValuePair<LibraryDependencyIndex, int> member in components)
                {
                    if (!membersByComponent.TryGetValue(member.Value, out List<LibraryDependencyIndex>? members))
                    {
                        members = new List<LibraryDependencyIndex>();
                        membersByComponent.Add(member.Value, members);
                    }

                    members.Add(member.Key);
                }

                HashSet<LibraryDependencyIndex> cycleIndices = new();

                foreach (KeyValuePair<int, List<LibraryDependencyIndex>> component in membersByComponent)
                {
                    FindCyclesInComponent(component.Key, component.Value, components, rootGraphNode, cycles, cycleIndices, ref budget);

                    if (budget <= 0)
                    {
                        return;
                    }
                }
            }

            /// <summary>
            /// Finds the cycles in a component by walking from the root to each item where the walk enters the component.
            /// </summary>
            /// <remarks>
            /// Whether a dependency in the component is walked depends on which items above it declare members of the component, so each distinct set of declared members
            /// is a separate context to search.  A context is skipped when another path already reached the same item with a subset of its declared members,
            /// since anything walked in the larger context is also walked in the smaller one.
            /// </remarks>
            private void FindCyclesInComponent(
                int component,
                List<LibraryDependencyIndex> members,
                Dictionary<LibraryDependencyIndex, int> components,
                GraphNode<RemoteResolveResult> rootGraphNode,
                List<GraphNode<RemoteResolveResult>> cycles,
                HashSet<LibraryDependencyIndex> cycleIndices,
                ref int budget)
            {
                Dictionary<LibraryDependencyIndex, int> memberBits = new(members.Count);
                for (int i = 0; i < members.Count; i++)
                {
                    memberBits.Add(members[i], i);
                }

                List<(LibraryDependencyIndex Index, ulong[] Declared, int Parent)> contexts = new()
                {
                    (LibraryDependencyIndex.Project, GetDeclaredMembers(LibraryDependencyIndex.Project, memberBits, baseline: null), -1)
                };

                Dictionary<LibraryDependencyIndex, List<ulong[]>> visitedContexts = new();
                Dictionary<LibraryDependencyIndex, List<ulong[]>> visitedEntries = new();
                Queue<int> queue = new();
                queue.Enqueue(0);

                while (queue.Count > 0)
                {
                    int contextIndex = queue.Dequeue();
                    (LibraryDependencyIndex index, ulong[] declared, _) = contexts[contextIndex];

                    if (!_acceptedChildren!.TryGetValue(index, out List<LibraryDependencyIndex>? children))
                    {
                        continue;
                    }

                    foreach (LibraryDependencyIndex childIndex in children)
                    {
                        if (--budget < 0)
                        {
                            return;
                        }

                        if (memberBits.ContainsKey(childIndex))
                        {
                            if (!TryAddContext(visitedEntries, childIndex, declared))
                            {
                                continue;
                            }

                            List<LibraryDependencyIndex> ancestors = new();
                            for (int i = contextIndex; i >= 0; i = contexts[i].Parent)
                            {
                                ancestors.Add(contexts[i].Index);
                            }

                            FindCycles(childIndex, ancestors, component, components, rootGraphNode, cycles, cycleIndices, ref budget);

                            if (budget <= 0)
                            {
                                return;
                            }

                            continue;
                        }

                        ulong[] childDeclared = GetDeclaredMembers(childIndex, memberBits, declared);

                        if (TryAddContext(visitedContexts, childIndex, childDeclared))
                        {
                            contexts.Add((childIndex, childDeclared, contextIndex));
                            queue.Enqueue(contexts.Count - 1);
                        }
                    }
                }
            }

            /// <summary>
            /// Gets the members of a component declared by the specified item, combined with the members declared by its ancestors.
            /// </summary>
            private ulong[] GetDeclaredMembers(LibraryDependencyIndex index, Dictionary<LibraryDependencyIndex, int> memberBits, ulong[]? baseline)
            {
                ulong[] declared = baseline == null ? new ulong[(memberBits.Count + 63) / 64] : (ulong[])baseline.Clone();

                foreach (KeyValuePair<LibraryDependencyIndex, int> member in memberBits)
                {
                    if (Declares(index, member.Key))
                    {
                        declared[member.Value / 64] |= 1UL << (member.Value % 64);
                    }
                }

                return declared;
            }

            /// <summary>
            /// Records a context for an item unless the item was already reached with a subset of the declared members.
            /// </summary>
            /// <returns><see langword="true" /> if the context was recorded, otherwise <see langword="false" />.</returns>
            private static bool TryAddContext(Dictionary<LibraryDependencyIndex, List<ulong[]>> visited, LibraryDependencyIndex index, ulong[] declared)
            {
                if (!visited.TryGetValue(index, out List<ulong[]>? contexts))
                {
                    visited.Add(index, new List<ulong[]> { declared });
                    return true;
                }

                foreach (ulong[] context in contexts)
                {
                    if (IsSubset(context, declared))
                    {
                        return false;
                    }
                }

                contexts.RemoveAll(context => IsSubset(declared, context));
                contexts.Add(declared);

                return true;
            }

            private static bool IsSubset(ulong[] subset, ulong[] superset)
            {
                for (int i = 0; i < subset.Length; i++)
                {
                    if ((subset[i] & ~superset[i]) != 0)
                    {
                        return false;
                    }
                }

                return true;
            }

            /// <summary>
            /// Determines if the dependency at the specified position is walked when resolving the graph, ignoring versions.
            /// </summary>
            private bool IsEffectiveEdge(LibraryDependencyIndex index, ResolvedDependencyGraphItem item, int position, out LibraryDependencyIndex childIndex)
            {
                LibraryDependency dependency = item.Item.Data.Dependencies[position];
                childIndex = item.GetDependencyIndexForDependencyAt(position);

                if (dependency.LibraryRange.VersionRange == null
                    || childIndex == LibraryDependencyIndex.Project
                    || childIndex == index
                    || !_resolvedDependencyGraphItems.ContainsKey(childIndex))
                {
                    return false;
                }

                if (index == LibraryDependencyIndex.Project
                    || (item.IsCentrallyPinnedTransitivePackage && item.Item.Key.Type == LibraryType.Package))
                {
                    return true;
                }

                if (dependency.SuppressParent == LibraryIncludeFlags.All)
                {
                    return false;
                }

                if (item.Suppressions.Count == 0)
                {
                    return true;
                }

                foreach (HashSet<LibraryDependencyIndex> suppression in item.Suppressions)
                {
                    if (!suppression.Contains(childIndex))
                    {
                        return true;
                    }
                }

                return false;
            }

            /// <summary>
            /// Determines if an effective edge leads to the selected version of its child, which means the child's dependencies are the ones declared by the selected item.
            /// </summary>
            private bool IsAcceptedEdge(LibraryDependencyIndex index, ResolvedDependencyGraphItem item, int position, LibraryDependencyIndex childIndex)
            {
                if (index == LibraryDependencyIndex.Project)
                {
                    return true;
                }

                // Anything declared by the root project eclipses transitive references to it
                if (RootDeclares(childIndex))
                {
                    return false;
                }

                ResolvedDependencyGraphItem child = _resolvedDependencyGraphItems[childIndex];

                if (child.Item.Key.Type == LibraryType.Project
                    || child.Item.Key.Type == LibraryType.ExternalProject
                    || child.LibraryRangeIndex == item.GetRangeIndexForDependencyAt(position))
                {
                    return true;
                }

                VersionRange range = item.Item.Data.Dependencies[position].LibraryRange.VersionRange!;
                NuGetVersion selectedVersion = child.Item.Key.Version;

                return range.Satisfies(selectedVersion)
                    && (range.MinVersion == null || range.IsFloating || !range.IsMinInclusive || range.MinVersion == selectedVersion);
            }

            private static bool Declares(ResolvedDependencyGraphItem item, LibraryDependencyIndex dependencyIndex)
            {
                for (int i = 0; i < item.Item.Data.Dependencies.Count; i++)
                {
                    if (item.GetDependencyIndexForDependencyAt(i) == dependencyIndex)
                    {
                        return true;
                    }
                }

                return false;
            }

            private bool Declares(LibraryDependencyIndex index, LibraryDependencyIndex dependencyIndex)
            {
                return index == LibraryDependencyIndex.Project
                    ? RootDeclares(dependencyIndex)
                    : Declares(_resolvedDependencyGraphItems[index], dependencyIndex);
            }

            private bool RootDeclares(LibraryDependencyIndex dependencyIndex)
            {
                ResolvedDependencyGraphItem item = _resolvedDependencyGraphItems[dependencyIndex];

                return item.IsRootPackageReference
                    || item.IsCentrallyPinnedTransitivePackage
                    || Declares(_projectResolvedDependencyGraphItem, dependencyIndex);
            }

            /// <summary>
            /// Computes the accepted edges of the resolved graph and the shortest path from the root to each item.
            /// </summary>
            private void EnsureAcceptedGraph()
            {
                if (_acceptedParents != null)
                {
                    return;
                }

                Dictionary<LibraryDependencyIndex, List<LibraryDependencyIndex>> acceptedParents = new();
                Dictionary<LibraryDependencyIndex, List<LibraryDependencyIndex>> acceptedChildren = new();
                HashSet<LibraryDependencyIndex> reached = new() { LibraryDependencyIndex.Project };

                Queue<LibraryDependencyIndex> queue = new();
                queue.Enqueue(LibraryDependencyIndex.Project);

                if (_isCentralPackageTransitivePinningEnabled)
                {
                    // Transitively pinned packages are treated as children of the root
                    foreach (KeyValuePair<LibraryDependencyIndex, ResolvedDependencyGraphItem> entry in _resolvedDependencyGraphItems)
                    {
                        if (entry.Value.IsCentrallyPinnedTransitivePackage && !entry.Value.IsRootPackageReference)
                        {
                            AddAcceptedEdge(LibraryDependencyIndex.Project, entry.Key);
                            reached.Add(entry.Key);
                            queue.Enqueue(entry.Key);
                        }
                    }
                }

                while (queue.Count > 0)
                {
                    LibraryDependencyIndex index = queue.Dequeue();
                    ResolvedDependencyGraphItem item = _resolvedDependencyGraphItems[index];

                    for (int i = 0; i < item.Item.Data.Dependencies.Count; i++)
                    {
                        if (!IsEffectiveEdge(index, item, i, out LibraryDependencyIndex childIndex) || !IsAcceptedEdge(index, item, i, childIndex))
                        {
                            continue;
                        }

                        AddAcceptedEdge(index, childIndex);

                        if (reached.Add(childIndex))
                        {
                            queue.Enqueue(childIndex);
                        }
                    }
                }

                _acceptedParents = acceptedParents;
                _acceptedChildren = acceptedChildren;

                void AddAcceptedEdge(LibraryDependencyIndex parentIndex, LibraryDependencyIndex childIndex)
                {
                    if (!acceptedParents.TryGetValue(childIndex, out List<LibraryDependencyIndex>? parents))
                    {
                        parents = new List<LibraryDependencyIndex>();
                        acceptedParents.Add(childIndex, parents);
                    }

                    if (parents.Contains(parentIndex))
                    {
                        return;
                    }

                    parents.Add(parentIndex);

                    if (!acceptedChildren.TryGetValue(parentIndex, out List<LibraryDependencyIndex>? children))
                    {
                        children = new List<LibraryDependencyIndex>();
                        acceptedChildren.Add(parentIndex, children);
                    }

                    children.Add(childIndex);
                }
            }

            /// <summary>
            /// Finds the items that are part of a strongly connected component of the graph using Tarjan's algorithm.
            /// </summary>
            /// <returns>The items in a component with more than one item, keyed by the component they belong to, or <see langword="null" /> if there are none.</returns>
            private Dictionary<LibraryDependencyIndex, int>? FindCyclicComponents()
            {
                Dictionary<LibraryDependencyIndex, int> order = new();
                Dictionary<LibraryDependencyIndex, int> lowLink = new();
                HashSet<LibraryDependencyIndex> onStack = new();
                Stack<LibraryDependencyIndex> componentStack = new();
                Stack<(LibraryDependencyIndex Index, int NextChild)> work = new();
                Dictionary<LibraryDependencyIndex, int>? components = null;
                int componentCount = 0;

                order.Add(LibraryDependencyIndex.Project, 0);
                lowLink.Add(LibraryDependencyIndex.Project, 0);
                onStack.Add(LibraryDependencyIndex.Project);
                componentStack.Push(LibraryDependencyIndex.Project);
                work.Push((LibraryDependencyIndex.Project, 0));

                while (work.Count > 0)
                {
                    (LibraryDependencyIndex index, int nextChild) = work.Pop();
                    ResolvedDependencyGraphItem item = _resolvedDependencyGraphItems[index];
                    bool descended = false;

                    for (int i = nextChild; i < item.Item.Data.Dependencies.Count; i++)
                    {
                        if (!IsEffectiveEdge(index, item, i, out LibraryDependencyIndex childIndex))
                        {
                            continue;
                        }

                        if (!order.TryGetValue(childIndex, out int childOrder))
                        {
                            childOrder = order.Count;
                            order.Add(childIndex, childOrder);
                            lowLink.Add(childIndex, childOrder);
                            onStack.Add(childIndex);
                            componentStack.Push(childIndex);
                            work.Push((index, i + 1));
                            work.Push((childIndex, 0));
                            descended = true;
                            break;
                        }

                        if (onStack.Contains(childIndex) && childOrder < lowLink[index])
                        {
                            lowLink[index] = childOrder;
                        }
                    }

                    if (descended)
                    {
                        continue;
                    }

                    if (lowLink[index] == order[index])
                    {
                        LibraryDependencyIndex member = componentStack.Pop();
                        onStack.Remove(member);

                        if (member != index)
                        {
                            components ??= new();
                            components.Add(member, componentCount);

                            do
                            {
                                member = componentStack.Pop();
                                onStack.Remove(member);
                                components.Add(member, componentCount);
                            }
                            while (member != index);

                            componentCount++;
                        }
                    }

                    if (work.Count > 0)
                    {
                        LibraryDependencyIndex parentIndex = work.Peek().Index;

                        if (lowLink[index] < lowLink[parentIndex])
                        {
                            lowLink[parentIndex] = lowLink[index];
                        }
                    }
                }

                return components;
            }

            /// <summary>
            /// Walks the paths within a component starting at the specified item with the specified ancestors, using the same rules as the walk of the graph, and adds
            /// the first cycle found for each dependency that has not already been found.
            /// </summary>
            private void FindCycles(
                LibraryDependencyIndex start,
                List<LibraryDependencyIndex> ancestors,
                int component,
                Dictionary<LibraryDependencyIndex, int> components,
                GraphNode<RemoteResolveResult> rootGraphNode,
                List<GraphNode<RemoteResolveResult>> cycles,
                HashSet<LibraryDependencyIndex> cycleIndices,
                ref int budget)
            {
                List<LibraryDependencyIndex> path = new() { start };
                Stack<(LibraryDependencyIndex Index, int NextChild)> work = new();
                work.Push((start, 0));

                while (work.Count > 0)
                {
                    (LibraryDependencyIndex index, int nextChild) = work.Pop();
                    ResolvedDependencyGraphItem item = _resolvedDependencyGraphItems[index];
                    bool descended = false;

                    for (int i = nextChild; i < item.Item.Data.Dependencies.Count; i++)
                    {
                        if (!IsEffectiveEdge(index, item, i, out LibraryDependencyIndex childIndex)
                            || !components.TryGetValue(childIndex, out int childComponent)
                            || childComponent != component)
                        {
                            continue;
                        }

                        if (--budget < 0)
                        {
                            return;
                        }

                        bool? isCycle = IsCycle(path, ancestors, childIndex);

                        if (isCycle == true)
                        {
                            if (cycleIndices.Add(childIndex))
                            {
                                cycles.Add(CreateCycle(rootGraphNode, ancestors, path, item.Item.Data.Dependencies[i]));
                            }

                            continue;
                        }

                        if (isCycle == false || path.Contains(childIndex) || !IsAcceptedEdge(index, item, i, childIndex))
                        {
                            continue;
                        }

                        work.Push((index, i + 1));
                        work.Push((childIndex, 0));
                        path.Add(childIndex);
                        descended = true;
                        break;
                    }

                    if (!descended)
                    {
                        path.RemoveAt(path.Count - 1);
                    }
                }
            }

            /// <summary>
            /// Walks up from the parent of the last item in the path, where the nearest item that is or declares the dependency determines how it is treated.
            /// </summary>
            /// <returns><see langword="true" /> if the dependency is a cycle, <see langword="false" /> if it is eclipsed, or <see langword="null" /> if it is walked.</returns>
            private bool? IsCycle(List<LibraryDependencyIndex> path, List<LibraryDependencyIndex> ancestors, LibraryDependencyIndex dependencyIndex)
            {
                for (int i = path.Count - 2; i >= 0; i--)
                {
                    if (path[i] == dependencyIndex)
                    {
                        return true;
                    }

                    if (Declares(path[i], dependencyIndex))
                    {
                        return false;
                    }
                }

                foreach (LibraryDependencyIndex ancestor in ancestors)
                {
                    if (ancestor == dependencyIndex)
                    {
                        return true;
                    }

                    if (Declares(ancestor, dependencyIndex))
                    {
                        return false;
                    }
                }

                return null;
            }

            private GraphNode<RemoteResolveResult> CreateCycle(
                GraphNode<RemoteResolveResult> rootGraphNode,
                List<LibraryDependencyIndex> ancestors,
                List<LibraryDependencyIndex> path,
                LibraryDependency dependency)
            {
                GraphNode<RemoteResolveResult> parent = rootGraphNode;

                // Skip the root, which is the last ancestor
                for (int i = ancestors.Count - 2; i >= 0; i--)
                {
                    parent = CreateNode(ancestors[i], parent);
                }

                foreach (LibraryDependencyIndex index in path)
                {
                    parent = CreateNode(index, parent);
                }

                return new GraphNode<RemoteResolveResult>(dependency.LibraryRange)
                {
                    OuterNode = parent,
                    Disposition = Disposition.Cycle
                };
            }

            private GraphNode<RemoteResolveResult> CreateNode(LibraryDependencyIndex index, GraphNode<RemoteResolveResult> parent)
            {
                ResolvedDependencyGraphItem item = _resolvedDependencyGraphItems[index];

                return new GraphNode<RemoteResolveResult>(item.LibraryDependency.LibraryRange)
                {
                    Item = item.Item,
                    OuterNode = parent
                };
            }
        }
    }
}
