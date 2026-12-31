// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using NuGet.Common;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageGroupViewCommand
    {
        internal static void Register(
            Command groupCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            Argument<string> groupIdArgument = StageGroupCommand.CreateGroupIdArgument();
            var commonOptions = new StageCommandOptions(Strings.StageCommand_SourceOption);

            var viewCommand = new DocumentedCommand(
                "view",
                Strings.StageGroupCommand_ViewDescription,
                StageCommand.HelpUrl);
            viewCommand.Arguments.Add(groupIdArgument);
            commonOptions.AddTo(viewCommand, interactiveOption);
            viewCommand.SetAction((result, cancellationToken) =>
            {
                ILogger logger = getLogger();
                return StageCommand.InvokeAsync(logger, () =>
                {
                    StageCommonArgs args = commonOptions.Bind(result, interactiveOption);
                    var runner = new StageGroupViewCommandRunner(StageSource.Create(args, logger, "stage group view"));
                    return runner.RunAsync(
                        result.GetValue(groupIdArgument)!,
                        args,
                        logger,
                        cancellationToken);
                });
            });

            groupCommand.Subcommands.Add(viewCommand);
        }
    }
}
