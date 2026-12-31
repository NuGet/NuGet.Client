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
    internal sealed class StageDeleteCommandRunner(StageSource source)
    {
        internal async Task<int> RunAsync(
            PackageIdentity identity,
            bool symbolsOnly,
            StageCommonArgs args,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            (PackageStagingResourceV3 resource, string? apiKey) = await source.ConnectAsync(
                args.Source,
                args.ApiKey,
                cancellationToken);

            string version = identity.Version.ToNormalizedString();
            bool deletedPackage = !symbolsOnly && await resource.DeletePackageAsync(
                identity.Id,
                identity.Version,
                apiKey,
                logger,
                cancellationToken);
            if (deletedPackage)
            {
                logger.LogMinimal(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageArtifactCommand_PackageDeleted,
                    identity.Id,
                    version));
            }

            bool deletedSymbols = await resource.DeleteSymbolsAsync(
                identity.Id,
                identity.Version,
                apiKey,
                logger,
                cancellationToken);
            if (deletedSymbols)
            {
                logger.LogMinimal(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageArtifactCommand_SymbolsDeleted,
                    identity.Id,
                    version));
            }

            if (!deletedPackage && !deletedSymbols)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    symbolsOnly ? Strings.StageArtifactCommand_SymbolsNotFound : Strings.StageArtifactCommand_NotFound,
                    identity.Id,
                    version));
            }

            return ExitCodes.Success;
        }
    }
}
