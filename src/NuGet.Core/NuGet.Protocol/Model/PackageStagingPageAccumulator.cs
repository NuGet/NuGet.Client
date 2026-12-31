// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using NuGet.Protocol.Core.Types;

namespace NuGet.Protocol
{
    internal sealed class PackageStagingPageAccumulator<T>(Func<T, string> getIdentity) where T : class
    {
        private readonly List<T> _items = new();
        private readonly HashSet<string> _identities = new(StringComparer.OrdinalIgnoreCase);
        private int _pageSize;
        private int _totalCount;

        internal IReadOnlyList<T> Items => _items.AsReadOnly();

        internal bool AddPageAndHasNext(PackageStagingPage<T> page, int requestedPage)
        {
            if (page.Page != requestedPage)
            {
                throw new FatalProtocolException(Strings.Staging_InvalidResponse);
            }

            if (requestedPage == 1)
            {
                _pageSize = page.PageSize;
                _totalCount = page.TotalCount;
            }

            // Offset paging cannot guarantee a snapshot, but observable changes must not yield partial results.
            if (page.PageSize != _pageSize || page.TotalCount != _totalCount
                || page.Items.Count != Math.Min(_pageSize, _totalCount - _items.Count))
            {
                throw new FatalProtocolException(Strings.Staging_InconsistentPages);
            }

            foreach (T item in page.Items)
            {
                if (!_identities.Add(getIdentity(item)))
                {
                    throw new FatalProtocolException(Strings.Staging_InconsistentPages);
                }

                _items.Add(item);
            }

            return _items.Count < _totalCount;
        }
    }
}
