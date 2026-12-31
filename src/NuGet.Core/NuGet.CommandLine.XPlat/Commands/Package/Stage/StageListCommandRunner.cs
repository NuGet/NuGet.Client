// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Protocol;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageListCommandRunner(StageSource source)
    {
        internal async Task<int> RunAsync(
            StageOutputVerbosity verbosity,
            StageCommonArgs args,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            (PackageStagingResourceV3 resource, string? apiKey) = await source.ConnectAsync(
                args.Source,
                args.ApiKey,
                cancellationToken);
            IReadOnlyList<PackageStagingGroup> groups = await resource.GetGroupsAsync(
                apiKey,
                logger,
                cancellationToken);
            IReadOnlyList<PackageStagingArtifact> packages = await resource.GetPackagesAsync(
                apiKey,
                logger,
                cancellationToken);
            IReadOnlyList<PackageStagingArtifact> symbols = await resource.GetSymbolsAsync(
                apiKey,
                logger,
                cancellationToken);

            StageOutput.WriteGroups(logger, groups, verbosity);
            logger.LogMinimal(Strings.StageListCommand_ArtifactsHeading);

            var visibleGroupIds = new HashSet<string>(groups.Select(group => group.Id), StringComparer.OrdinalIgnoreCase);
            bool hasUngroupedArtifacts = false;
            int omittedGroupedArtifacts = 0;
            foreach (PackageStagingArtifact artifact in packages.Concat(symbols))
            {
                if (artifact.Group is null)
                {
                    StageOutput.WriteArtifact(logger, artifact, verbosity, showGroup: false);
                    hasUngroupedArtifacts = true;
                }
                else if (!visibleGroupIds.Contains(artifact.Group.Id))
                {
                    omittedGroupedArtifacts++;
                }
            }

            if (!hasUngroupedArtifacts)
            {
                logger.LogMinimal(Strings.StageListCommand_NoArtifacts);
            }

            if (omittedGroupedArtifacts != 0)
            {
                StageOutput.Write(logger, Strings.StageListCommand_OmittedGroupedArtifacts, omittedGroupedArtifacts);
            }

            return ExitCodes.Success;
        }
    }
}
