// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.CommandLine;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    public class StageDeleteCommandTests
    {
        private const string PackageRoute = "package/Example/1.0.0";
        private const string SymbolsRoute = "symbols/Example/1.0.0";

        [Fact]
        public void Parse_WithDeleteCommandAndOptions_Succeeds()
        {
            RootCommand root = CreateRootCommand();

            Assert.Empty(root.Parse("stage delete Example@1.0 -s staging -k key --configfile NuGet.Config --interactive --symbols-only").Errors);
        }

        [Theory]
        [InlineData("stage delete Example@")]
        [InlineData("stage delete Example@1.0 Extra@1.0")]
        [InlineData("stage delete Example@1.0 --allow-insecure-connections")]
        public void Parse_WithInvalidIdentityOrUnsupportedOption_Fails(string commandLine)
        {
            RootCommand root = CreateRootCommand();

            Assert.NotEmpty(root.Parse(commandLine).Errors);
        }

        [Theory]
        [InlineData(false, HttpStatusCode.NoContent)]
        [InlineData(false, HttpStatusCode.NotFound)]
        [InlineData(true, HttpStatusCode.NoContent)]
        public async Task RunAsync_WhenSymbolsExist_DeletesPackageFirstUnlessSymbolsOnly(bool symbolsOnly, HttpStatusCode packageStatus)
        {
            using var source = new StageTestSource();
            source.Respond(PackageRoute, packageStatus);
            source.Respond(SymbolsRoute, HttpStatusCode.NoContent);
            var runner = new StageDeleteCommandRunner(source.CreateSource(commandName: "stage delete"));

            int exitCode = await runner.RunAsync(
                PackageIdentity.Parse("Example@1.0"),
                symbolsOnly,
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(symbolsOnly ? [SymbolsRoute] : new[] { PackageRoute, SymbolsRoute }, source.Requests.Select(request => request.Route));
            Assert.All(source.Requests, request => Assert.Equal(HttpMethod.Delete, request.Method));
            Assert.Contains("Deleted the staged symbols for 'Example@1.0.0'.", source.Messages);
        }

        [Fact]
        public async Task RunAsync_WhenSymbolsDeletionFails_ReportsPackageDeletionAndPropagatesError()
        {
            using var source = new StageTestSource();
            source.Respond(PackageRoute, HttpStatusCode.NoContent);
            source.Respond(SymbolsRoute, HttpStatusCode.Conflict);
            var runner = new StageDeleteCommandRunner(source.CreateSource(commandName: "stage delete"));

            await Assert.ThrowsAsync<FatalProtocolException>(() => runner.RunAsync(
                PackageIdentity.Parse("Example@1.0"),
                symbolsOnly: false,
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default));

            Assert.Equal("Deleted the staged package 'Example@1.0.0'.", Assert.Single(source.Messages));
        }

        private static RootCommand CreateRootCommand()
        {
            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), NullLoggerWithColor.GetInstance);
            return root;
        }
    }
}
