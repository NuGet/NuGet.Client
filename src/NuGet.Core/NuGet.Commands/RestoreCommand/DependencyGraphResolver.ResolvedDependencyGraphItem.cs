// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using NuGet.DependencyResolver;
using NuGet.LibraryModel;

namespace NuGet.Commands
{
    internal sealed partial class DependencyGraphResolver
    {
        /// <summary>
        /// Represents a resolved dependency graph item for the dependency graph resolver.
        /// </summary>
        [DebuggerDisplay("{LibraryDependency}, RangeIndex={LibraryRangeIndex}")]
        public class ResolvedDependencyGraphItem
        {
            /// <summary>
            /// Stores an array containing all of the <see cref="LibraryDependencyIndex" /> of dependencies of this item. This allows fast lookup of their indices rather than having to convert the name to an index.
            /// </summary>
            private LibraryDependencyIndex[] _dependencyIndices;

            /// <summary>
            /// Stores an array containing all of the <see cref="LibraryRangeIndex" /> of dependencies of this item. This allows fast lookup of their range indices rather than having to convert the <see cref="LibraryRange" /> to an index.
            /// </summary>
            private LibraryRangeIndex[] _rangeIndices;

            /// <summary>
            /// Initializes a new instance of the <see cref="ResolvedDependencyGraphItem" /> class.
            /// </summary>
            /// <param name="item">The <see cref="GraphItem{TItem}" /> with a <see cref="RemoteResolveResult" /> of the resolved library.</param>
            /// <param name="dependencyGraphItem">The <see cref="DependencyGraphItem" /> that is being resolved.</param>
            /// <param name="indexingTable">The <see cref="DependencyGraphItemIndexer" /> to use when indexing dependencies.</param>
            public ResolvedDependencyGraphItem(
                GraphItem<RemoteResolveResult> item,
                DependencyGraphItem dependencyGraphItem,
                DependencyGraphItemIndexer indexingTable)
            {
                Item = item;

                LibraryDependency = dependencyGraphItem.LibraryDependency;
                LibraryDependencyIndex = dependencyGraphItem.LibraryDependencyIndex;
                LibraryRangeIndex = dependencyGraphItem.LibraryRangeIndex;
                Path = dependencyGraphItem.Path;

                // Keep track of parents if the item is transitively pinned.  An item that replaces a chosen item with the same version does not keep its parents, because a chosen
                // item with parents has no suppressions, so every later item with the same version is skipped instead of replacing it.
                if (dependencyGraphItem.IsCentrallyPinnedTransitivePackage && !dependencyGraphItem.IsRootPackageReference)
                {
                    Parents = new HashSet<LibraryRangeIndex> { dependencyGraphItem.Parent };
                }

                int dependencyCount = item.Data.Dependencies.Count;

                if (dependencyCount == 0)
                {
                    _dependencyIndices = Array.Empty<LibraryDependencyIndex>();
                    _rangeIndices = Array.Empty<LibraryRangeIndex>();
                }
                else
                {
                    // Index all of the dependencies ahead of time so that later on the value can be retrieved very quickly
                    _dependencyIndices = new LibraryDependencyIndex[dependencyCount];
                    _rangeIndices = new LibraryRangeIndex[dependencyCount];

                    for (int i = 0; i < dependencyCount; i++)
                    {
                        LibraryDependency dependency = item.Data.Dependencies[i];

                        _dependencyIndices[i] = indexingTable.Index(dependency);
                        _rangeIndices[i] = indexingTable.Index(dependency.LibraryRange);
                    }
                }
            }

            /// <summary>
            /// Gets or sets a value indicating whether or not the dependency graph item is transitively pinned.
            /// </summary>
            public bool IsCentrallyPinnedTransitivePackage { get; init; }

            /// <summary>
            /// Gets or sets a value indicating whether or not the dependency graph item is a direct package reference.
            /// </summary>
            public bool IsRootPackageReference { get; init; }

            /// <summary>
            /// Gets the <see cref="GraphItem{TItem}" /> with a <see cref="RemoteResolveResult" /> of the resolved library.
            /// </summary>
            public GraphItem<RemoteResolveResult> Item { get; }

            /// <summary>
            /// Gets the <see cref="LibraryDependency" /> of the declared dependency in the graph.
            /// </summary>
            public LibraryDependency LibraryDependency { get; }

            /// <summary>
            /// Gets the <see cref="LibraryDependencyIndex" /> of this dependency graph item.
            /// </summary>
            public LibraryDependencyIndex LibraryDependencyIndex { get; }

            /// <summary>
            /// Gets the <see cref="LibraryRangeIndex" /> of this dependency graph item.
            /// </summary>
            public LibraryRangeIndex LibraryRangeIndex { get; }

            /// <summary>
            /// Gets a <see cref="HashSet{T}" /> of all of the parent <see cref="LibraryRangeIndex" /> of this dependency graph item if it is a centrally pinned transitive item, otherwise <see langword="null" />.
            /// Centrally pinned transitive items are queued with a path from the project, so their parents are only known from this set.
            /// </summary>
            public HashSet<LibraryRangeIndex>? Parents { get; private set; }

            /// <summary>
            /// Gets an array containing the <see cref="LibraryRangeIndex" /> values of all parent dependency graph items and their parent up to the root.
            /// </summary>
            public LibraryRangeIndex[] Path { get; }

            /// <summary>
            /// Gets a <see cref="List{T}" /> of <see cref="LibraryRangeIndex" /> of other ranges that resolved to the same version and were replaced by this item. Children were queued
            /// under these ranges, so they must be evicted along with this item.
            /// </summary>
            public List<LibraryRangeIndex>? ReplacedRangeIndices { get; init; }

            /// <summary>
            /// Gets the <see cref="LibraryRangeIndex" /> values that a replacement for this item with the specified range must evict along with it.
            /// </summary>
            /// <param name="libraryRangeIndex">The <see cref="LibraryRangeIndex" /> of the item replacing this one.</param>
            public List<LibraryRangeIndex>? GetRangeIndicesToReplace(LibraryRangeIndex libraryRangeIndex)
            {
                if (libraryRangeIndex == LibraryRangeIndex)
                {
                    return ReplacedRangeIndices;
                }

                List<LibraryRangeIndex> rangeIndices = new((ReplacedRangeIndices?.Count ?? 0) + 1) { LibraryRangeIndex };

                if (ReplacedRangeIndices != null)
                {
                    foreach (LibraryRangeIndex rangeIndex in ReplacedRangeIndices)
                    {
                        if (rangeIndex != libraryRangeIndex)
                        {
                            rangeIndices.Add(rangeIndex);
                        }
                    }
                }

                return rangeIndices;
            }

            /// <summary>
            /// Gets or sets a <see cref="List{T}" /> of <see cref="Dictionary{TKey, TValue}" /> containing <see cref="LibraryDependencyIndex" /> representing dependencies that should be suppressed under this item,
            /// along with the combined type constraints of the declarations that suppress them.
            /// </summary>
            public required List<Dictionary<LibraryDependencyIndex, LibraryDependencyTarget>> Suppressions { get; init; }

            /// <summary>
            /// Adds a parent of this dependency graph item if it is a centrally pinned transitive item.
            /// </summary>
            public void AddParent(LibraryRangeIndex parent)
            {
                Parents?.Add(parent);
            }

            /// <summary>
            /// Gets the <see cref="LibraryDependencyIndex" /> of the dependency at the specified position.
            /// </summary>
            /// <param name="position">The position of the dependency to get the <see cref="LibraryDependencyIndex" /> of.</param>
            /// <returns>The <see cref="LibraryDependencyIndex" /> of the dependency at the specified position.</returns>
            public LibraryDependencyIndex GetDependencyIndexForDependencyAt(int position)
            {
                return _dependencyIndices[position];
            }

            /// <summary>
            /// Gets the <see cref="LibraryRangeIndex" /> of the dependency at the specified position.
            /// </summary>
            /// <param name="position">The position of the dependency to get the <see cref="LibraryRangeIndex" /> of.</param>
            /// <returns>The <see cref="LibraryRangeIndex" /> of the dependency at the specified position.</returns>
            public LibraryRangeIndex GetRangeIndexForDependencyAt(int position)
            {
                return _rangeIndices[position];
            }

            /// <summary>
            /// Sets the <see cref="LibraryRangeIndex" /> of the dependency at the specified position.
            /// </summary>
            /// <param name="position">The position of the dependency to set the <see cref="LibraryRangeIndex" /> of.</param>
            /// <param name="libraryRangeIndex">The new <see cref="LibraryRangeIndex" /> to set.</param>
            public void SetRangeIndexForDependencyAt(int position, LibraryRangeIndex libraryRangeIndex)
            {
                _rangeIndices[position] = libraryRangeIndex;
            }
        }
    }
}
