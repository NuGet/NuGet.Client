// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NuGet.Protocol
{
    internal sealed class PackageStagingPage<T> where T : class
    {
        [JsonConstructor]
        internal PackageStagingPage(IReadOnlyList<T> items, int page, int pageSize, int totalCount)
        {
            if (items is null || page < 1 || pageSize < 1 || totalCount < 0
                || items.Count > pageSize || items.Any(static item => item is null))
            {
                throw new JsonException();
            }

            Items = items;
            Page = page;
            PageSize = pageSize;
            TotalCount = totalCount;
        }

        public IReadOnlyList<T> Items { get; }
        public int Page { get; }
        public int PageSize { get; }
        public int TotalCount { get; }
    }
}
