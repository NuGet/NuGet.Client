// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NuGet.Protocol
{
    /// <summary>
    /// Describes a group in a package staging service.
    /// </summary>
    public sealed class PackageStagingGroup
    {
        [JsonConstructor]
        internal PackageStagingGroup(
            string id,
            string name,
            int itemCount,
            bool canPromote,
            string? owner = null,
            string? created = null,
            string? expires = null,
            IReadOnlyList<PackageStagingPromotionBlocker>? blockers = null,
            string? managementUrl = null)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || itemCount < 0)
            {
                throw new JsonException();
            }

            var promotionBlockers = blockers is null ? null : new List<PackageStagingPromotionBlocker>(blockers);
            promotionBlockers?.RemoveAll(static blocker => blocker is null);

            Id = id;
            Name = name;
            ItemCount = itemCount;
            CanPromote = canPromote;
            Owner = owner;
            Created = created;
            Expires = expires;
            Blockers = promotionBlockers?.AsReadOnly();
            ManagementUrl = managementUrl;
        }

        public string Id { get; }
        public string Name { get; }
        public int ItemCount { get; }
        public bool CanPromote { get; }
        public string? Owner { get; }
        public string? Created { get; }
        public string? Expires { get; }
        public IReadOnlyList<PackageStagingPromotionBlocker>? Blockers { get; }
        public string? ManagementUrl { get; }
    }
}
