// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Protocol;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageGroupListCommandRunner(StageSource source)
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

            logger.LogMinimal(Strings.StageListCommand_GroupsHeading);
            if (groups.Count == 0)
            {
                logger.LogMinimal(Strings.StageListCommand_NoGroups);
            }
            else
            {
                foreach (PackageStagingGroup group in groups)
                {
                    WriteGroup(logger, group, verbosity);
                }
            }

            return ExitCodes.Success;
        }

        private static void WriteGroup(ILogger logger, PackageStagingGroup group, StageOutputVerbosity verbosity)
        {
            logger.LogMinimal(group.Id);
            if (verbosity == StageOutputVerbosity.Minimal)
            {
                return;
            }

            Write(logger, Strings.StageOutput_GroupName, group.Name);
            Write(logger, Strings.StageOutput_ItemCount, group.ItemCount);
            Write(logger, Strings.StageOutput_CanPromote, group.CanPromote ? Strings.StageOutput_Yes : Strings.StageOutput_No);
            if (verbosity != StageOutputVerbosity.Detailed)
            {
                return;
            }

            WriteOptional(logger, Strings.StageOutput_Owner, group.Owner);
            WriteOptional(logger, Strings.StageOutput_Created, group.Created);
            WriteOptional(logger, Strings.StageOutput_Expires, group.Expires);
            if (group.Blockers is { } blockers)
            {
                foreach (PackageStagingPromotionBlocker blocker in blockers)
                {
                    Write(logger, Strings.StageOutput_Blocker, blocker.Code, blocker.Message);
                }
            }
            WriteOptional(logger, Strings.StageOutput_ManagementUrl, group.ManagementUrl);
        }

        private static void WriteOptional(ILogger logger, string format, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                Write(logger, format, value);
            }
        }

        private static void Write(ILogger logger, string format, params object?[] values)
        {
            logger.LogMinimal(string.Format(CultureInfo.CurrentCulture, format, values));
        }
    }
}
