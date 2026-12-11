// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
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
            /// Stores the other paths to items, keyed by the <see cref="LibraryRangeIndex" /> of the item.
            /// </summary>
            private Dictionary<LibraryRangeIndex, List<LibraryRangeIndex[]>>? _alternatePaths;

            /// <summary>
            /// Keeps track of the items that were queued again under an alternate path so that each one is only queued once.  The item below the replaced part of the path is part of the key so that
            /// copies of an item that reach it through different children are queued separately, while the number of copies stays bounded.
            /// </summary>
            private HashSet<(LibraryRangeIndex Item, LibraryRangeIndex Parent, LibraryRangeIndex Ancestor, LibraryRangeIndex Next, int Alternate)>? _requeuedItems;

            /// <summary>
            /// Stores the items that were skipped below each item, keyed by the <see cref="LibraryRangeIndex" /> of the item, along with the position of the item in their path.
            /// An alternate path found after an item was skipped queues the item again under that path.
            /// </summary>
            private Dictionary<LibraryRangeIndex, List<(DependencyGraphItem Item, int Position)>>? _skippedItems;

            public void Clear()
            {
                _alternatePaths?.Clear();
                _requeuedItems?.Clear();
                _skippedItems?.Clear();
            }

            /// <summary>
            /// Records that the specified resolved item was also reached by the specified path, and queues any items that were already skipped below it again under that path.
            /// </summary>
            /// <returns>The number of items that were queued.</returns>
            public int Add(
                ResolvedDependencyGraphItem resolvedItem,
                LibraryRangeIndex[] path,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions)
            {
                if (ReferenceEquals(path, resolvedItem.Path) || (path.Length == resolvedItem.Path.Length && HasCommonAncestor(path, resolvedItem.Path)))
                {
                    return 0;
                }

                _alternatePaths ??= new Dictionary<LibraryRangeIndex, List<LibraryRangeIndex[]>>();

                if (!_alternatePaths.TryGetValue(resolvedItem.LibraryRangeIndex, out List<LibraryRangeIndex[]>? paths))
                {
                    paths = new List<LibraryRangeIndex[]>();
                    _alternatePaths.Add(resolvedItem.LibraryRangeIndex, paths);
                }

                paths.Add(path);

                int count = 0;

                if (_skippedItems != null && _skippedItems.TryGetValue(resolvedItem.LibraryRangeIndex, out List<(DependencyGraphItem Item, int Position)>? skippedItems))
                {
                    // Enqueuing can't add to this list, so it is safe to iterate it here.
                    for (int i = 0; i < skippedItems.Count; i++)
                    {
                        if (TryEnqueue(skippedItems[i].Item, skippedItems[i].Position, path, paths.Count - 1, queue, evictions))
                        {
                            count++;
                        }
                    }
                }

                return count;
            }

            /// <summary>
            /// Queues an item that was skipped because of the ancestor at the specified position in its path again under the alternate paths of the items below that ancestor,
            /// since the item is only skipped on paths that go through that ancestor.  Alternate paths that go through an evicted item are skipped since that part of the graph is no longer walked.
            /// </summary>
            /// <returns>The number of items that were queued.</returns>
            public int Requeue(
                DependencyGraphItem item,
                int ancestorPosition,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions)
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

                    if (_alternatePaths == null || !_alternatePaths.TryGetValue(path[position], out List<LibraryRangeIndex[]>? alternates))
                    {
                        continue;
                    }

                    for (int i = 0; i < alternates.Count; i++)
                    {
                        if (TryEnqueue(item, position, alternates[i], i, queue, evictions))
                        {
                            count++;
                        }
                    }
                }

                return count;
            }

            /// <summary>
            /// Queues the specified item again with the part of its path above the specified position replaced by the specified alternate path.
            /// </summary>
            private bool TryEnqueue(
                DependencyGraphItem item,
                int position,
                LibraryRangeIndex[] alternate,
                int alternateIndex,
                Queue<DependencyGraphItem> queue,
                Dictionary<LibraryRangeIndex, (LibraryRangeIndex[], LibraryDependencyIndex, LibraryDependencyTarget)> evictions)
            {
                LibraryRangeIndex[] path = item.Path;
                LibraryRangeIndex next = position + 1 < path.Length ? path[position + 1] : item.LibraryRangeIndex;

                _requeuedItems ??= new();

                if (!_requeuedItems.Add((item.LibraryRangeIndex, item.Parent, path[position], next, alternateIndex)))
                {
                    return false;
                }

                if (IsEvicted(alternate, 0, evictions) || IsEvicted(path, position, evictions))
                {
                    return false;
                }

                LibraryRangeIndex[] alternatePath = new LibraryRangeIndex[alternate.Length + path.Length - position];
                Array.Copy(alternate, alternatePath, alternate.Length);
                Array.Copy(path, position, alternatePath, alternate.Length, path.Length - position);

                queue.Enqueue(new DependencyGraphItem
                {
                    FindLibraryTask = item.FindLibraryTask,
                    IsCentrallyPinnedTransitivePackage = item.IsCentrallyPinnedTransitivePackage,
                    IsRootPackageReference = item.IsRootPackageReference,
                    LibraryDependency = item.LibraryDependency,
                    LibraryDependencyIndex = item.LibraryDependencyIndex,
                    LibraryRangeIndex = item.LibraryRangeIndex,
                    Parent = item.Parent,
                    Path = alternatePath,
                    RuntimeDependencies = item.RuntimeDependencies,
                    Suppressions = item.Suppressions,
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
