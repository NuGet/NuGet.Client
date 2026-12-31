// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using NuGet.Common;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageGroupCreateCommand
    {
        private const int MaxGroupNameLength = 128;

        internal static void Register(
            Command groupCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            Argument<string> groupIdArgument = CreateGroupIdArgument();
            var commonOptions = new StageCommandOptions(Strings.StageCommand_SourceOption);
            var nameOption = new Option<string?>("--name")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StageGroupCommand_NameOption,
                CustomParser = ParseName,
            };

            var createCommand = new DocumentedCommand(
                "create",
                Strings.StageGroupCommand_CreateDescription,
                StageCommand.HelpUrl);
            createCommand.Arguments.Add(groupIdArgument);
            createCommand.Options.Add(nameOption);
            commonOptions.AddTo(createCommand, interactiveOption);
            createCommand.SetAction((result, cancellationToken) =>
            {
                ILogger logger = getLogger();
                return StageCommand.InvokeAsync(logger, () =>
                {
                    StageCommonArgs args = commonOptions.Bind(result, interactiveOption);
                    var runner = new StageGroupCreateCommandRunner(StageSource.Create(args, logger, "stage group create"));
                    return runner.RunAsync(
                        result.GetValue(groupIdArgument)!,
                        result.GetValue(nameOption),
                        args,
                        logger,
                        cancellationToken);
                });
            });

            groupCommand.Subcommands.Add(createCommand);
        }

        private static Argument<string> CreateGroupIdArgument()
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

        private static string? ParseName(ArgumentResult result)
        {
            if (result.Tokens.Count == 1)
            {
                string name = result.Tokens[0].Value.Trim();
                if (name.Length > 0 && name.Length <= MaxGroupNameLength)
                {
                    return name;
                }

                result.AddError(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageGroupCommand_InvalidName,
                    MaxGroupNameLength));
            }

            return null;
        }
    }
}
