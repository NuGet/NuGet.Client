// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO;
using System.Net.Http;
using NuGet.Common;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageViewCommand
    {
        private const int FailureExitCode = 1;

        internal static void Register(
            Command stageCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger,
            Func<StageCommonArgs, ILogger, StageViewCommandRunner>? createRunner = null)
        {
            createRunner ??= StageViewCommandRunner.Create;

            var identityArgument = new Argument<PackageIdentity?>("PACKAGE_ID@VERSION")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StageArtifactCommand_IdentityArgument,
                CustomParser = ParseIdentity,
            };

            var commonOptions = new StageCommandOptions(Strings.StageCommand_SourceOption);

            var viewCommand = new DocumentedCommand(
                "view", Strings.StageArtifactCommand_View, "https://aka.ms/dotnet/package/stage");
            viewCommand.Arguments.Add(identityArgument);
            viewCommand.Options.Add(commonOptions.SourceOption);
            viewCommand.Options.Add(commonOptions.ApiKeyOption);
            viewCommand.Options.Add(commonOptions.ConfigFileOption);
            viewCommand.Options.Add(interactiveOption);
            viewCommand.SetAction(async (result, cancellationToken) =>
            {
                ILogger logger = getLogger();
                try
                {
                    bool interactive = result.GetResult(interactiveOption) is { Implicit: false }
                        && result.GetValue(interactiveOption);
                    StageCommonArgs args = commonOptions.Bind(result, interactive);
                    StageViewCommandRunner runner = createRunner(args, logger);
                    return await runner.RunAsync(result.GetValue(identityArgument)!, args, logger, cancellationToken);
                }
                catch (ArgumentException ex)
                {
                    logger.LogError(ex.Message);
                    return ExitCodes.InvalidArguments;
                }
                catch (HttpRequestException ex)
                {
                    logger.LogError(ex.StatusCode is { } code
                        ? string.Format(CultureInfo.CurrentCulture, Strings.StageCommand_HttpStatus, (int)code)
                        : Strings.StageCommand_RequestFailed);
                }
                catch (Exception ex) when (ex is FatalProtocolException or IOException or TimeoutException or UnauthorizedAccessException)
                {
                    logger.LogError(ex.Message);
                }

                return FailureExitCode;
            });

            stageCommand.Subcommands.Add(viewCommand);
        }

        private static PackageIdentity? ParseIdentity(ArgumentResult result)
        {
            if (result.Tokens.Count == 1
                && PackageIdentity.TryParse(result.Tokens[0].Value, out PackageIdentity? identity)
                && identity.HasVersion)
            {
                return identity;
            }

            result.AddError(Strings.StageArtifactCommand_InvalidIdentity);
            return null;
        }
    }
}
