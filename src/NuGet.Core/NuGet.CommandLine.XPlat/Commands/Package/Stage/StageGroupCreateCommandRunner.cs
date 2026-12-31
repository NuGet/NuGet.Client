// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Protocol;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageGroupCreateCommandRunner(StageSource source)
    {
        internal async Task<int> RunAsync(
            string groupId,
            string? name,
            StageCommonArgs args,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            (PackageStagingResourceV3 resource, string? apiKey) = await source.ConnectAsync(
                args.Source,
                args.ApiKey,
                cancellationToken);
            PackageStagingGroup group = await resource.CreateGroupAsync(
                groupId,
                name ?? groupId,
                apiKey,
                logger,
                cancellationToken);

            StageOutput.Write(logger, Strings.StageGroupCommand_Created, group.Id, group.Name);
            return ExitCodes.Success;
        }
    }
}
