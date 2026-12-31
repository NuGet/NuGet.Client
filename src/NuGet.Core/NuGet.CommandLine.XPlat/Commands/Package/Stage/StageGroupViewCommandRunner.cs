// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageGroupViewCommandRunner(StageSource source)
    {
        internal async Task<int> RunAsync(
            string groupId,
            StageCommonArgs args,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            (PackageStagingResourceV3 resource, string? apiKey) = await source.ConnectAsync(
                args.Source,
                args.ApiKey,
                cancellationToken);
            PackageStagingGroupDetails? details = await resource.GetGroupAsync(
                groupId,
                apiKey,
                logger,
                cancellationToken);
            if (details is null)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageGroupCommand_NotFound,
                    groupId));
            }

            StageOutput.WriteGroup(logger, details.Group, StageOutputVerbosity.Detailed);
            logger.LogMinimal(Strings.StageGroupCommand_MembersHeading);
            if (details.Artifacts.Count == 0)
            {
                logger.LogMinimal(Strings.StageGroupCommand_NoMembers);
            }
            else
            {
                foreach (PackageStagingArtifact artifact in details.Artifacts)
                {
                    StageOutput.Write(logger, Strings.StageOutput_Artifact, artifact.Id, artifact.Version, artifact.Kind);
                    StageOutput.Write(logger, Strings.StageOutput_Status, artifact.Status);
                    // The service reports artifact blockers for individual promotion, not group promotion.
                    if (!details.Group.CanPromote)
                    {
                        StageOutput.WriteBlockers(logger, artifact.Blockers, Strings.StageOutput_IndividualPromotionBlocker);
                    }
                }
            }

            return ExitCodes.Success;
        }
    }
}
