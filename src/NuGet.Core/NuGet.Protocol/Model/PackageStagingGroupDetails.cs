// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;

namespace NuGet.Protocol
{
    /// <summary>
    /// A staging group and its full collection of packages and symbols.
    /// </summary>
    public sealed class PackageStagingGroupDetails
    {
        internal PackageStagingGroupDetails(PackageStagingGroup group, IReadOnlyList<PackageStagingArtifact> artifacts)
        {
            Group = group;
            Artifacts = artifacts;
        }

        public PackageStagingGroup Group { get; }
        public IReadOnlyList<PackageStagingArtifact> Artifacts { get; }
    }
}
