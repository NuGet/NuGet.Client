// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal static class StageCommand
    {
        internal const string HelpUrl = "https://aka.ms/dotnet/package/stage";
        private const int FailureExitCode = 1;

        internal static void Register(
            Command rootCommand,
            Option<bool> interactiveOption,
            Func<ILoggerWithColor> getLogger)
        {
            var stageCommand = new DocumentedCommand(
                "stage",
                Strings.StageCommand_Description,
                HelpUrl);

            StagePushCommand.Register(stageCommand, interactiveOption, getLogger);
            StageViewCommand.Register(stageCommand, interactiveOption, getLogger);
            StageDeleteCommand.Register(stageCommand, interactiveOption, getLogger);
            StageListCommand.Register(stageCommand, interactiveOption, getLogger);
            StageGroupCommand.Register(stageCommand, interactiveOption, getLogger);
            rootCommand.Subcommands.Add(stageCommand);
        }

        internal static Argument<PackageIdentity?> CreateIdentityArgument()
        {
            return new Argument<PackageIdentity?>("PACKAGE_ID@VERSION")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StageArtifactCommand_IdentityArgument,
                CustomParser = ParseIdentity,
            };
        }

        internal static async Task<int> InvokeAsync(ILogger logger, Func<Task<int>> action)
        {
            try
            {
                return await action();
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
