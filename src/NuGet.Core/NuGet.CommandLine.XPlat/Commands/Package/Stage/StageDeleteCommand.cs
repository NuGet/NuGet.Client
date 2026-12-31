// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using NuGet.Common;
using NuGet.Packaging.Core;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageDeleteCommand
    {
        internal static void Register(
            Command stageCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            Argument<PackageIdentity?> identityArgument = StageCommand.CreateIdentityArgument();
            var commonOptions = new StageCommandOptions(Strings.StageCommand_SourceOption);
            var symbolsOnlyOption = new Option<bool>("--symbols-only")
            {
                Arity = ArgumentArity.Zero,
                Description = Strings.StageArtifactCommand_SymbolsOnly,
            };

            var deleteCommand = new DocumentedCommand(
                "delete",
                Strings.StageArtifactCommand_Delete,
                "https://aka.ms/dotnet/package/stage");
            deleteCommand.Arguments.Add(identityArgument);
            commonOptions.AddTo(deleteCommand, interactiveOption);
            deleteCommand.Options.Add(symbolsOnlyOption);
            deleteCommand.SetAction((result, cancellationToken) =>
            {
                ILogger logger = getLogger();
                return StageCommand.InvokeAsync(logger, () =>
                {
                    StageCommonArgs args = commonOptions.Bind(result, interactiveOption);
                    var runner = new StageDeleteCommandRunner(StageSource.Create(args, logger, "stage delete"));
                    return runner.RunAsync(
                        result.GetValue(identityArgument)!,
                        result.GetValue(symbolsOnlyOption),
                        args,
                        logger,
                        cancellationToken);
                });
            });

            stageCommand.Subcommands.Add(deleteCommand);
        }
    }
}
