// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NuGet.DependencyResolver;
using NuGet.LibraryModel;

namespace NuGet.Commands
{
    internal sealed partial class DependencyGraphResolver
    {
        /// <summary>
        /// Tracks the other paths to items whose children were only queued once.  A descendant of such an item can be skipped because of an ancestor on one path
        /// but not on another, in which case it needs to be queued again under the other paths.
        /// </summary>
        private sealed class AlternatePathTracker
        {
            /// <summary>
            /// Stores the other paths to items, keyed by the <see cref="LibraryRangeIndex" /> of the item, along with the suppressions of each path.
            /// </summary>
            private Dictionary<LibraryRangeIndex, List<(LibraryRangeIndex[] Path, Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> Suppressions)>>? _alternatePaths;

            /// <summary>
            /// Keeps track of the retained suffixes already tried for an item under an alternate path. Different suffixes can have different declarations and suppressions.
            /// </summary>
            private Dictionary<(LibraryRangeIndex Item, LibraryRangeIndex Parent, LibraryRangeIndex Ancestor, int Alternate), List<(LibraryRangeIndex[] Path, int Position)>>? _requeuedItems;

            /// <summary>
            /// Stores the items that were skipped below each item, keyed by the <see cref="LibraryRangeIndex" /> of the item, along with the position of the item in their path.
            /// An alternate path found after an item was skipped queues the item again under that path.
            /// </summary>
            private Dictionary<LibraryRangeIndex, List<(DependencyGraphItem Item, int Position)>>? _skippedItems;

            /// <summary>
            /// Stores the items whose alternate path made them a cycle, along with the position of the nearest ancestor with their name, which are queued again under the alternate
            /// paths of the items below that ancestor once the lists of skipped items are no longer being iterated.
            /// </summary>
            private readonly List<(DependencyGraphItem Item, int Position)> _cycles = new();

            /// <summary>
            /// Finds an item that was only declared on a path where it is a cycle, which is only done when it is queued.
            /// </summary>
            private readonly Func<LibraryRange, Task<GraphItem<RemoteResolveResult>>> _findLibrary;

            /// <summary>
            /// The path of the items that are queued as children of the project, which is the path of every centrally pinned item.
            /// </summary>
            private readonly LibraryRangeIndex[] _rootedPath;

            public AlternatePathTracker(Func<LibraryRange, Task<GraphItem<RemoteResolveResult>>> findLibrary, LibraryRangeIndex[] rootedPath)
            {
                _findLibrary = findLibrary;
                _rootedPath = rootedPath;
            }

            public void Clear()
            {
                _alternatePaths?.Clear();
                _requeuedItems?.Clear();
                _skippedItems?.Clear();
            }

            /// <summary>
            /// Records that the specified resolved item was also reached by the specified path with the specified suppressions, and queues any items that were already skipped below it again
            /// under that path.
            /// </summary>
            /// <returns>The number of items that were queued.</returns>
            public int Add(
                ResolvedDependencyGraphItem resolvedItem,
                LibraryRangeIndex[] path,
                Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> suppressions,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions,
                Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex)
            {
                if (PathsAreEqual(path, resolvedItem.Path))
                {
                    return 0;
                }

                _alternatePaths ??= new Dictionary<LibraryRangeIndex, List<(LibraryRangeIndex[] Path, Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> Suppressions)>>();

                if (!_alternatePaths.TryGetValue(resolvedItem.LibraryRangeIndex, out List<(LibraryRangeIndex[] Path, Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> Suppressions)>? paths))
                {
                    paths = new List<(LibraryRangeIndex[] Path, Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> Suppressions)>();
                    _alternatePaths.Add(resolvedItem.LibraryRangeIndex, paths);
                }

                paths.Add((path, suppressions));

                int count = 0;

                if (_skippedItems != null && _skippedItems.TryGetValue(resolvedItem.LibraryRangeIndex, out List<(DependencyGraphItem Item, int Position)>? skippedItems))
                {
                    // Enqueuing can't add to this list, so it is safe to iterate it here.
                    for (int i = 0; i < skippedItems.Count; i++)
                    {
                        if (TryEnqueue(skippedItems[i].Item, skippedItems[i].Position, path, suppressions, paths.Count - 1, queue, evictions, itemsByRangeIndex))
                        {
                            count++;
                        }
                    }
                }

                return count + RequeueCycles(queue, evictions, itemsByRangeIndex);
            }

            /// <summary>
            /// Queues an item that was skipped because of the ancestor at the specified position in its path again under the alternate paths of the items below that ancestor,
            /// since the item is only skipped on paths that go through that ancestor.  Alternate paths that go through an evicted item are skipped since that part of the graph is no longer walked.
            /// The ancestor can have the name of the item, in which case the item is a cycle on its path.
            /// </summary>
            /// <returns>The number of items that were queued.</returns>
            public int Requeue(
                DependencyGraphItem item,
                int ancestorPosition,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions,
                Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex)
            {
                return RequeueCore(item, ancestorPosition, queue, evictions, itemsByRangeIndex) + RequeueCycles(queue, evictions, itemsByRangeIndex);
            }

            /// <summary>
            /// Queues the items that an alternate path made a cycle again, which can make more items cycles until every combination of an item and an alternate path was tried once.
            /// </summary>
            private int RequeueCycles(
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions,
                Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex)
            {
                int count = 0;

                while (_cycles.Count > 0)
                {
                    (DependencyGraphItem item, int position) = _cycles[_cycles.Count - 1];
                    _cycles.RemoveAt(_cycles.Count - 1);

                    count += RequeueCore(item, position, queue, evictions, itemsByRangeIndex);
                }

                return count;
            }

            private int RequeueCore(
                DependencyGraphItem item,
                int ancestorPosition,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions,
                Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex)
            {
                int count = 0;
                LibraryRangeIndex[] path = item.Path;

                _skippedItems ??= new Dictionary<LibraryRangeIndex, List<(DependencyGraphItem Item, int Position)>>();

                for (int position = ancestorPosition + 1; position < path.Length; position++)
                {
                    if (!_skippedItems.TryGetValue(path[position], out List<(DependencyGraphItem Item, int Position)>? skippedItems))
                    {
                        skippedItems = new List<(DependencyGraphItem Item, int Position)>();
                        _skippedItems.Add(path[position], skippedItems);
                    }

                    skippedItems.Add((item, position));

                    if (_alternatePaths == null || !_alternatePaths.TryGetValue(path[position], out List<(LibraryRangeIndex[] Path, Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> Suppressions)>? alternates))
                    {
                        continue;
                    }

                    for (int i = 0; i < alternates.Count; i++)
                    {
                        if (TryEnqueue(item, position, alternates[i].Path, alternates[i].Suppressions, i, queue, evictions, itemsByRangeIndex))
                        {
                            count++;
                        }
                    }
                }

                return count;
            }

            /// <summary>
            /// Determines if an ancestor other than its parent declares the same dependency as the specified item, in which case the item is eclipsed by it and is queued again
            /// with <see cref="Requeue" />.
            /// </summary>
            /// <returns><see langword="true" /> if the item is eclipsed by an ancestor, otherwise <see langword="false" />.</returns>
            public bool RequeueIfEclipsed(
                DependencyGraphItem item,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions,
                Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex,
                ref int totalQueuedItemCount)
            {
                int eclipsingAncestorPosition = FindDeclaringAncestor(itemsByRangeIndex, item.Path, item.LibraryDependencyIndex, item.LibraryDependency.LibraryRange.TypeConstraint);

                if (eclipsingAncestorPosition < 0)
                {
                    return false;
                }

                totalQueuedItemCount += Requeue(item, eclipsingAncestorPosition, queue, evictions, itemsByRangeIndex);

                return true;
            }

            /// <summary>
            /// Queues the specified item again with the part of its path above the specified position replaced by the specified alternate path.  The item is not queued if the alternate path
            /// suppresses any item between it and the replaced part of its path or has the name of one of them, since it is never reached along that path.  When the alternate path has the
            /// name of the item, the item is a cycle on the new path, so it is queued again under the alternate paths of the items below the nearest ancestor with its name instead.
            /// </summary>
            private bool TryEnqueue(
                DependencyGraphItem item,
                int position,
                LibraryRangeIndex[] alternate,
                Dictionary<LibraryDependencyIndex, LibraryDependencyTarget> alternateSuppressions,
                int alternateIndex,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions,
                Dictionary<LibraryRangeIndex, ResolvedDependencyGraphItem> itemsByRangeIndex)
            {
                LibraryRangeIndex[] path = item.Path;
                if (IsEvicted(alternate, 0, evictions) || IsEvicted(path, position, evictions))
                {
                    return false;
                }

                // An item suppressed by the alternate path is still queued, since the ancestor on that path that suppresses it also declares it, so it is eclipsed and handled like
                // any other eclipsed item when it is processed.
                for (int i = position + 1; i < path.Length; i++)
                {
                    ResolvedDependencyGraphItem intermediate = itemsByRangeIndex[path[i]];

                    if (IsSuppressedBy(alternateSuppressions, intermediate.LibraryDependencyIndex, intermediate.LibraryDependency.LibraryRange.TypeConstraint)
                        || FindDeclaringAncestor(itemsByRangeIndex, alternate, intermediate.LibraryDependencyIndex, intermediate.LibraryDependency.LibraryRange.TypeConstraint, includeLastAncestor: true) >= 0)
                    {
                        return false;
                    }
                }

                _requeuedItems ??= new();
                var key = (item.LibraryRangeIndex, item.Parent, path[position], alternateIndex);
                if (!_requeuedItems.TryGetValue(key, out List<(LibraryRangeIndex[] Path, int Position)>? triedPaths))
                {
                    triedPaths = new();
                    _requeuedItems.Add(key, triedPaths);
                }

                foreach ((LibraryRangeIndex[] triedPath, int triedPosition) in triedPaths)
                {
                    if (PathsAreEqual(path.AsSpan(position), triedPath.AsSpan(triedPosition)))
                    {
                        return false;
                    }
                }

                triedPaths.Add((path, position));

                // The item has the suppressions of the alternate path and of the items that stay on its path, but not those of the replaced part of its path.  The items that stay on
                // its path are below the project and any centrally pinned item, so they all add their suppressions.
                Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>? suppressions = null;

                for (int i = position; i < path.Length; i++)
                {
                    ResolvedDependencyGraphItem ancestor = itemsByRangeIndex[path[i]];

                    for (int j = 0; j < ancestor.Item.Data.Dependencies.Count; j++)
                    {
                        LibraryDependency dependency = ancestor.Item.Data.Dependencies[j];

                        if (dependency.SuppressParent == LibraryIncludeFlags.All)
                        {
                            suppressions ??= new(alternateSuppressions);

                            AddSuppression(suppressions, ancestor.GetDependencyIndexForDependencyAt(j), dependency.LibraryRange.TypeConstraint);
                        }
                    }
                }

                suppressions ??= alternateSuppressions;

                LibraryRangeIndex[] alternatePath = new LibraryRangeIndex[alternate.Length + path.Length - position];
                Array.Copy(alternate, alternatePath, alternate.Length);
                Array.Copy(path, position, alternatePath, alternate.Length, path.Length - position);

                bool isPinned = item.IsCentrallyPinnedTransitivePackage && !item.IsRootPackageReference;
                int cyclePosition = FindCycle(itemsByRangeIndex, alternatePath, alternate.Length, item.LibraryDependencyIndex);

                if (cyclePosition >= 0)
                {
                    _cycles.Add((new DependencyGraphItem
                    {
                        FindLibraryTask = item.FindLibraryTask,
                        EvaluateCentralPin = item.EvaluateCentralPin,
                        IsCentrallyPinnedTransitivePackage = item.IsCentrallyPinnedTransitivePackage,
                        IsRootPackageReference = item.IsRootPackageReference,
                        LibraryDependency = item.LibraryDependency,
                        LibraryDependencyIndex = item.LibraryDependencyIndex,
                        LibraryRangeIndex = item.LibraryRangeIndex,
                        Parent = item.Parent,
                        Path = alternatePath,
                        RuntimeDependencies = item.RuntimeDependencies,
                        Suppressions = suppressions,
                    }, cyclePosition));

                    return false;
                }

                // A centrally pinned item is queued like a child of the project, so its path and suppressions are only used to find whether it is a cycle
                queue.Enqueue(new DependencyGraphItem
                {
                    FindLibraryTask = item.EvaluateCentralPin ? null : item.FindLibraryTask ?? _findLibrary(item.LibraryDependency.LibraryRange),
                    EvaluateCentralPin = item.EvaluateCentralPin,
                    IsCentrallyPinnedTransitivePackage = item.IsCentrallyPinnedTransitivePackage,
                    IsRootPackageReference = item.IsRootPackageReference,
                    LibraryDependency = item.LibraryDependency,
                    LibraryDependencyIndex = item.LibraryDependencyIndex,
                    LibraryRangeIndex = item.LibraryRangeIndex,
                    Parent = item.Parent,
                    Path = isPinned ? _rootedPath : alternatePath,
                    RuntimeDependencies = item.RuntimeDependencies,
                    Suppressions = isPinned ? new Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>() : suppressions,
                });

                return true;
            }

            private static bool IsEvicted(LibraryRangeIndex[] path, int start, Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions)
            {
                if (evictions.Count == 0)
                {
                    return false;
                }

                for (int i = start; i < path.Length; i++)
                {
                    if (evictions.ContainsKey(path[i]))
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }
}
