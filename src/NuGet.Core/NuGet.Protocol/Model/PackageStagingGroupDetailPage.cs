// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NuGet.Protocol
{
    internal sealed class PackageStagingGroupDetailPage : PackageStagingPage<PackageStagingArtifact>
    {
        [JsonConstructor]
        internal PackageStagingGroupDetailPage(
            PackageStagingGroup group,
            IReadOnlyList<PackageStagingArtifact> items,
            int page,
            int pageSize,
            int totalCount)
            : base(items, page, pageSize, totalCount)
        {
            Group = group ?? throw new JsonException();
        }

        public PackageStagingGroup Group { get; }
    }
}
