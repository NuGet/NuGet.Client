// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using NuGet.Common;
using NuGet.Packaging.Core;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageViewCommand
    {
        internal static void Register(
            Command stageCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger,
            Func<StageCommonArgs, ILogger, StageViewCommandRunner>? createRunner = null)
        {
            createRunner ??= StageViewCommandRunner.Create;

            Argument<PackageIdentity?> identityArgument = StageCommand.CreateIdentityArgument();
            var commonOptions = new StageCommandOptions(Strings.StageCommand_SourceOption);

            var viewCommand = new DocumentedCommand(
                "view",
                Strings.StageArtifactCommand_View,
                "https://aka.ms/dotnet/package/stage");
            viewCommand.Arguments.Add(identityArgument);
            commonOptions.AddTo(viewCommand, interactiveOption);
            viewCommand.SetAction((result, cancellationToken) =>
            {
                ILogger logger = getLogger();
                return StageCommand.InvokeAsync(logger, () =>
                {
                    StageCommonArgs args = commonOptions.Bind(result, interactiveOption);
                    StageViewCommandRunner runner = createRunner(args, logger);
                    return runner.RunAsync(
                        result.GetValue(identityArgument)!,
                        args,
                        logger,
                        cancellationToken);
                });
            });

            stageCommand.Subcommands.Add(viewCommand);
        }
    }
}
