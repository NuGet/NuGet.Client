// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.CommandLine.Help;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageGroupCommand
    {
        internal static void Register(
            Command stageCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            var groupCommand = new DocumentedCommand(
                "group",
                Strings.StageGroupCommand_Description,
                StageCommand.HelpUrl)
            {
                Action = new HelpAction(),
            };

            StageGroupListCommand.Register(groupCommand, interactiveOption, getLogger);
            StageGroupCreateCommand.Register(groupCommand, interactiveOption, getLogger);
            StageGroupViewCommand.Register(groupCommand, interactiveOption, getLogger);
            stageCommand.Subcommands.Add(groupCommand);
        }

        internal static Argument<string> CreateGroupIdArgument()
        {
            var argument = new Argument<string>("GROUP_ID")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StageGroupCommand_GroupIdArgument,
            };
            argument.Validators.Add(result =>
            {
                if (result.Tokens.Count == 1 && !StagePushCommandRunner.IsValidGroupId(result.Tokens[0].Value))
                {
                    result.AddError(Strings.StagePushCommand_Error_InvalidGroup);
                }
            });
            return argument;
        }
    }
}
