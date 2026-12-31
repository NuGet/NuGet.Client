// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageViewCommandRunner(StageSource source)
    {
        internal static StageViewCommandRunner Create(StageCommonArgs args, ILogger logger)
            => new(StageSource.Create(args, logger, "stage view"));

        internal async Task<int> RunAsync(
            PackageIdentity identity,
            StageCommonArgs args,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            (PackageStagingResourceV3 resource, string? apiKey) = await source.ConnectAsync(
                args.Source,
                args.ApiKey,
                cancellationToken);

            PackageStagingArtifact? package = await resource.GetPackageStatusAsync(
                identity.Id,
                identity.Version,
                apiKey,
                logger,
                cancellationToken);

            PackageStagingArtifact? symbols = await resource.GetSymbolsStatusAsync(
                identity.Id,
                identity.Version,
                apiKey,
                logger,
                cancellationToken);

            if (package is null && symbols is null)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageArtifactCommand_NotFound,
                    identity.Id,
                    identity.Version.ToNormalizedString()));
            }

            WriteArtifact(logger, package, identity, Strings.StageArtifactCommand_PackageNotFound);
            WriteArtifact(logger, symbols, identity, Strings.StageArtifactCommand_SymbolsNotFound);
            return ExitCodes.Success;
        }

        private static void WriteArtifact(ILogger logger, PackageStagingArtifact? artifact, PackageIdentity identity, string notFound)
        {
            if (artifact is null)
            {
                Write(logger, notFound, identity.Id, identity.Version.ToNormalizedString());
                return;
            }

            Write(logger, Strings.StageOutput_Artifact, artifact.Id, artifact.Version, artifact.Kind);
            Write(logger, Strings.StageOutput_Status, artifact.Status);
            if (artifact.Group is null)
            {
                Write(logger, Strings.StageOutput_Ungrouped);
            }
            else if (string.IsNullOrEmpty(artifact.Group.Name))
            {
                Write(logger, Strings.StageOutput_GroupId, artifact.Group.Id);
            }
            else
            {
                Write(logger, Strings.StageOutput_GroupNameAndId, artifact.Group.Name, artifact.Group.Id);
            }

            Write(logger, Strings.StageOutput_CanPromote, YesOrNo(artifact.CanPromote));
            WriteOptional(logger, Strings.StageOutput_Owner, artifact.Owner);
            WriteOptional(logger, Strings.StageOutput_Uploaded, artifact.Uploaded);
            WriteOptional(logger, Strings.StageOutput_Expires, artifact.Expires);
            if (artifact.Listed is bool listed)
            {
                Write(logger, Strings.StageOutput_Listed, YesOrNo(listed));
            }
            if (artifact.Blockers is { } blockers)
            {
                foreach (PackageStagingPromotionBlocker blocker in blockers)
                {
                    Write(logger, Strings.StageOutput_Blocker, blocker.Code, blocker.Message);
                }
            }
            WriteOptional(logger, Strings.StageOutput_ManagementUrl, artifact.ManagementUrl);
        }

        private static void WriteOptional(ILogger logger, string format, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                Write(logger, format, value);
            }
        }

        private static string YesOrNo(bool value) => value ? Strings.StageOutput_Yes : Strings.StageOutput_No;

        private static void Write(ILogger logger, string format, params object?[] values)
        {
            logger.LogMinimal(string.Format(CultureInfo.CurrentCulture, format, values));
        }
    }
}
