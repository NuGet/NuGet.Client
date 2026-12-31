// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using NuGet.Common;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageGroupListCommand
    {
        internal static void Register(
            Command groupCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            var commonOptions = new StageCommandOptions(Strings.StageCommand_SourceOption);
            var verbosityOption = new Option<StageOutputVerbosity>("--verbosity", "-v")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StageListCommand_Verbosity,
                DefaultValueFactory = _ => StageOutputVerbosity.Normal,
            };
            verbosityOption.AcceptOnlyFromAmong("minimal", "normal", "detailed");

            var listCommand = new DocumentedCommand(
                "list",
                Strings.StageGroupCommand_ListDescription,
                StageCommand.HelpUrl);
            listCommand.Options.Add(verbosityOption);
            commonOptions.AddTo(listCommand, interactiveOption);
            listCommand.SetAction((result, cancellationToken) =>
            {
                ILogger logger = getLogger();
                return StageCommand.InvokeAsync(logger, () =>
                {
                    StageCommonArgs args = commonOptions.Bind(result, interactiveOption);
                    var runner = new StageGroupListCommandRunner(StageSource.Create(args, logger, "stage group list"));
                    return runner.RunAsync(
                        result.GetValue(verbosityOption),
                        args,
                        logger,
                        cancellationToken);
                });
            });

            groupCommand.Subcommands.Add(listCommand);
        }
    }
}
