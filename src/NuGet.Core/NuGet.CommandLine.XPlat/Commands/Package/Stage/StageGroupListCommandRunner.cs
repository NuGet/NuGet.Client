// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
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

            StageOutput.WriteGroups(logger, groups, verbosity);
            return ExitCodes.Success;
        }
    }
}
