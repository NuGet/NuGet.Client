// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.CommandLine;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageCommandOptions(string sourceDescription)
    {
        internal Option<string> SourceOption { get; } = new("--source", "-s")
        {
            Arity = ArgumentArity.ExactlyOne,
            Description = sourceDescription,
        };

        internal Option<string> ApiKeyOption { get; } = new("--api-key", "-k")
        {
            Arity = ArgumentArity.ExactlyOne,
            Description = Strings.ApiKey_Description,
        };

        internal Option<string> ConfigFileOption { get; } = new("--configfile")
        {
            Arity = ArgumentArity.ExactlyOne,
            Description = Strings.Option_ConfigFile,
        };

        internal static Option<StageOutputVerbosity> CreateVerbosityOption()
        {
            var option = new Option<StageOutputVerbosity>("--verbosity", "-v")
            {
                Arity = ArgumentArity.ExactlyOne,
                Description = Strings.StageListCommand_Verbosity,
                DefaultValueFactory = _ => StageOutputVerbosity.Normal,
            };
            option.AcceptOnlyFromAmong("minimal", "normal", "detailed");
            return option;
        }

        internal void AddTo(Command command, Option<bool> interactiveOption)
        {
            command.Options.Add(SourceOption);
            command.Options.Add(ApiKeyOption);
            command.Options.Add(ConfigFileOption);
            command.Options.Add(interactiveOption);
        }

        internal StageCommonArgs Bind(ParseResult result, Option<bool> interactiveOption)
        {
            bool interactive = result.GetResult(interactiveOption) is { Implicit: false }
                && result.GetValue(interactiveOption);
            return Bind(result, interactive);
        }

        internal StageCommonArgs Bind(ParseResult result, bool interactive)
        {
            return new StageCommonArgs
            {
                Source = result.GetValue(SourceOption),
                ApiKey = result.GetValue(ApiKeyOption),
                ConfigFile = result.GetValue(ConfigFileOption),
                Interactive = interactive,
            };
        }
    }
}
