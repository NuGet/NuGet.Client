// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.Threading.Tasks;
using NuGet.Configuration;
using NuGet.Credentials;
using NuGet.Protocol;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StagePushCommand
    {
        internal static void Register(
            Command stageCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            Register(
                stageCommand,
                interactiveOption,
                getLogger,
                SetupSettingsAndRunAsync);
        }

        internal static Task<int> SetupSettingsAndRunAsync(StagePushCommandArgs args)
        {
            DefaultCredentialServiceUtility.SetupDefaultCredentialService(
                args.Logger,
                !args.StageOptions.Interactive);

            ISettings settings = XPlatUtility.ProcessConfigFile(args.StageOptions.ConfigFile);
            var packageSourceProvider = new PackageSourceProvider(settings);
            var sourceRepositoryProvider = new CachingSourceProvider(packageSourceProvider);

            return StagePushCommandRunner.RunAsync(
                args,
                settings,
                packageSourceProvider,
                sourceRepositoryProvider);
        }

        internal static void Register(
            Command stageCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger,
            Func<StagePushCommandArgs, Task<int>> action)
        {
            var pushCommand = new DocumentedCommand(
                "push",
                Strings.StagePushCommand_Description,
                "https://aka.ms/dotnet/package/stage");

            var packagePathArgument = new Argument<string>("PACKAGE_PATH")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StagePushCommand_PackagePathArgument_Description,
            };

            var commonOptions = new StageCommandOptions(Strings.Source_Description);

            var groupOption = new Option<string>("--group")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StagePushCommand_GroupOption_Description,
            };

            var noSymbolsOption = new Option<bool>("--no-symbols")
            {
                Arity = ArgumentArity.Zero,
                Description = Strings.StagePushCommand_NoSymbolsOption_Description,
            };

            pushCommand.Arguments.Add(packagePathArgument);
            pushCommand.Options.Add(commonOptions.SourceOption);
            pushCommand.Options.Add(commonOptions.ApiKeyOption);
            pushCommand.Options.Add(groupOption);
            pushCommand.Options.Add(noSymbolsOption);
            pushCommand.Options.Add(commonOptions.ConfigFileOption);
            pushCommand.Options.Add(interactiveOption);

            pushCommand.SetAction(async (parseResult, cancellationToken) =>
            {
                ILoggerWithColor logger = getLogger();

                try
                {
                    var args = new StagePushCommandArgs
                    {
                        PackagePath = parseResult.GetValue(packagePathArgument)!,
                        StageOptions = commonOptions.Bind(
                            parseResult,
                            parseResult.GetValue(interactiveOption)),
                        GroupId = parseResult.GetValue(groupOption),
                        NoSymbols = parseResult.GetValue(noSymbolsOption),
                        Logger = logger,
                        CancellationToken = cancellationToken,
                    };

                    return await action(args);
                }
                catch (ArgumentException ex)
                {
                    logger.LogError(ex.Message);
                    return ExitCodes.InvalidArguments;
                }
            });

            stageCommand.Subcommands.Add(pushCommand);
        }
    }
}
