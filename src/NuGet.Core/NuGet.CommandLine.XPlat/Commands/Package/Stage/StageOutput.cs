// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Globalization;
using NuGet.Common;
using NuGet.Protocol;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageOutput
    {
        internal static void WriteGroups(ILogger logger, IReadOnlyList<PackageStagingGroup> groups, StageOutputVerbosity verbosity)
        {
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
        }

        internal static void WriteArtifact(
            ILogger logger,
            PackageStagingArtifact artifact,
            StageOutputVerbosity verbosity,
            bool showGroup)
        {
            Write(logger, Strings.StageOutput_Artifact, artifact.Id, artifact.Version, artifact.Kind);
            if (verbosity == StageOutputVerbosity.Minimal)
            {
                return;
            }

            Write(logger, Strings.StageOutput_Status, artifact.Status);
            if (showGroup)
            {
                WriteGroupReference(logger, artifact.Group);
            }

            Write(logger, Strings.StageOutput_CanPromote, YesOrNo(artifact.CanPromote));
            if (verbosity != StageOutputVerbosity.Detailed)
            {
                return;
            }

            WriteOptional(logger, Strings.StageOutput_Owner, artifact.Owner);
            WriteOptional(logger, Strings.StageOutput_Uploaded, artifact.Uploaded);
            WriteOptional(logger, Strings.StageOutput_Expires, artifact.Expires);
            if (artifact.Listed is bool listed)
            {
                Write(logger, Strings.StageOutput_Listed, YesOrNo(listed));
            }

            WriteBlockers(logger, artifact.Blockers, Strings.StageOutput_Blocker);
            WriteOptional(logger, Strings.StageOutput_ManagementUrl, artifact.ManagementUrl);
        }

        internal static void Write(ILogger logger, string format, params object?[] values)
        {
            logger.LogMinimal(string.Format(CultureInfo.CurrentCulture, format, values));
        }

        internal static void WriteGroup(ILogger logger, PackageStagingGroup group, StageOutputVerbosity verbosity)
        {
            logger.LogMinimal(group.Id);
            if (verbosity == StageOutputVerbosity.Minimal)
            {
                return;
            }

            Write(logger, Strings.StageOutput_GroupName, group.Name);
            Write(logger, Strings.StageOutput_ItemCount, group.ItemCount);
            Write(logger, Strings.StageOutput_CanPromote, YesOrNo(group.CanPromote));
            if (verbosity != StageOutputVerbosity.Detailed)
            {
                return;
            }

            WriteOptional(logger, Strings.StageOutput_Owner, group.Owner);
            WriteOptional(logger, Strings.StageOutput_Created, group.Created);
            WriteOptional(logger, Strings.StageOutput_Expires, group.Expires);
            WriteBlockers(logger, group.Blockers, Strings.StageOutput_Blocker);
            WriteOptional(logger, Strings.StageOutput_ManagementUrl, group.ManagementUrl);
        }

        internal static void WriteBlockers(ILogger logger, IReadOnlyList<PackageStagingPromotionBlocker>? blockers, string format)
        {
            if (blockers is not null)
            {
                foreach (PackageStagingPromotionBlocker blocker in blockers)
                {
                    Write(logger, format, blocker.Code, blocker.Message);
                }
            }
        }

        private static void WriteGroupReference(ILogger logger, PackageStagingGroupReference? group)
        {
            if (group is null)
            {
                Write(logger, Strings.StageOutput_Ungrouped);
            }
            else if (string.IsNullOrEmpty(group.Name))
            {
                Write(logger, Strings.StageOutput_GroupId, group.Id);
            }
            else
            {
                Write(logger, Strings.StageOutput_GroupNameAndId, group.Name, group.Id);
            }
        }

        private static void WriteOptional(ILogger logger, string format, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                Write(logger, format, value);
            }
        }

        private static string YesOrNo(bool value) => value ? Strings.StageOutput_Yes : Strings.StageOutput_No;
    }
}
