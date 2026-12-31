// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    public class StageListCommandTests
    {
        [Theory]
        [InlineData("minimal", false, false)]
        [InlineData("normal", true, false)]
        [InlineData("detailed", true, true)]
        public async Task RunAsync_WithMultiplePages_PrintsAllUngroupedItemsAtRequestedVerbosity(
            string level, bool expectSummary, bool expectDetail)
        {
            using var source = new StageTestSource();
            source.Respond("groups?page=1", HttpStatusCode.OK, Page(1, 2, Group("release1")));
            source.Respond("groups?page=2", HttpStatusCode.OK, Page(2, 2, Group("release2")));
            source.Respond("package?page=1", HttpStatusCode.OK, Page(1, 2, Artifact("Grouped", "package", """{"id":"release1"}""")));
            source.Respond("package?page=2", HttpStatusCode.OK, Page(2, 2, Artifact("PackageOnly", "package")));
            source.Respond("symbols?page=1", HttpStatusCode.OK, Page(1, 2, Artifact("Grouped", "symbols", """{"id":"release1"}""")));
            source.Respond("symbols?page=2", HttpStatusCode.OK, Page(2, 2, Artifact("SymbolsOnly", "symbols")));
            var runner = new StageListCommandRunner(source.CreateSource(commandName: "stage list"));

            int exitCode = await runner.RunAsync(
                Enum.Parse<StageOutputVerbosity>(level, ignoreCase: true),
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(
                ["groups?page=1", "groups?page=2", "package?page=1", "package?page=2", "symbols?page=1", "symbols?page=2"],
                source.Requests.Select(request => request.Route));
            string output = string.Join('\n', source.Messages);
            Assert.Contains("release1", output);
            Assert.Contains("release2", output);
            Assert.Contains("PackageOnly@1.0.0 (package)", output);
            Assert.Contains("SymbolsOnly@1.0.0 (symbols)", output);
            Assert.DoesNotContain("Grouped@", output);
            Assert.DoesNotContain("Group: ", output);
            Assert.Equal(expectSummary, output.Contains("Name: Release candidate", StringComparison.Ordinal));
            Assert.Equal(expectSummary, output.Contains("Artifacts: 3", StringComparison.Ordinal));
            Assert.Equal(expectSummary, output.Contains("Can promote: No", StringComparison.Ordinal));
            Assert.Equal(expectSummary, output.Contains("Status: validating", StringComparison.Ordinal));
            Assert.Equal(expectDetail, output.Contains("Owner: GroupOwner", StringComparison.Ordinal));
            Assert.Equal(expectDetail, output.Contains("Management URL: https://unit.test/group", StringComparison.Ordinal));
            Assert.Equal(expectDetail, output.Contains("Owner: ArtifactOwner", StringComparison.Ordinal));
            Assert.Equal(expectDetail, output.Contains("Management URL: https://unit.test/artifact", StringComparison.Ordinal));
        }

        [Fact]
        public async Task RunAsync_WhenEmpty_ReportsBothEmptySections()
        {
            using var source = new StageTestSource();
            source.Respond("groups?page=1", HttpStatusCode.OK, Page(1, 0));
            source.Respond("package?page=1", HttpStatusCode.OK, Page(1, 0));
            source.Respond("symbols?page=1", HttpStatusCode.OK, Page(1, 0));
            var runner = new StageListCommandRunner(source.CreateSource(commandName: "stage list"));

            int exitCode = await runner.RunAsync(
                StageOutputVerbosity.Normal,
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Contains("No staging groups found.", source.Messages);
            Assert.Contains("No ungrouped packages or symbols found.", source.Messages);
        }

        [Fact]
        public async Task RunAsync_WhenGroupsAreNotVisible_ReportsOmittedArtifactsWithoutListingThemAsUngrouped()
        {
            using var source = new StageTestSource();
            source.Respond("groups?page=1", HttpStatusCode.OK, Page(1, 1, Group("Visible")));
            source.Respond("package?page=1", HttpStatusCode.OK, Page(1, 2, Artifact("VisibleArtifact", "package", """{"id":"visible"}""")));
            source.Respond("package?page=2", HttpStatusCode.OK, Page(2, 2, Artifact("PackageOnly", "package")));
            source.Respond("symbols?page=1", HttpStatusCode.OK, Page(1, 1, Artifact("HiddenArtifact", "symbols", """{"id":"hidden"}""")));
            var runner = new StageListCommandRunner(source.CreateSource(commandName: "stage list"));

            int exitCode = await runner.RunAsync(
                StageOutputVerbosity.Minimal,
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Contains("PackageOnly@1.0.0 (package)", source.Messages);
            Assert.Contains("Grouped artifacts not shown because their groups were not returned: 1.", source.Messages);
            Assert.DoesNotContain(source.Messages, message => message.Contains("VisibleArtifact") || message.Contains("HiddenArtifact"));
        }

        [Theory]
        [InlineData("stage list --verbosity minimal", true)]
        [InlineData("stage list -v detailed", true)]
        [InlineData("stage list --verbosity 1", false)]
        [InlineData("stage list --verbosity diagnostic", false)]
        public void Parse_ListRecognizesOnlyDocumentedVerbosityLevels(string commandLine, bool expectedSuccess)
        {
            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), NullLoggerWithColor.GetInstance);

            ParseResult result = root.Parse(commandLine);

            Assert.Equal(expectedSuccess, result.Errors.Count == 0);
        }

        private static string Page(int page, int totalCount, string? item = null)
            => $$"""{"page":{{page}},"pageSize":1,"totalCount":{{totalCount}},"items":[{{item}}]}""";

        private static string Group(string id)
            => $$"""{"id":"{{id}}","name":"Release candidate","itemCount":3,"canPromote":false,"owner":"GroupOwner","managementUrl":"https://unit.test/group"}""";

        private static string Artifact(string id, string kind, string group = "null")
            => $$"""{"id":"{{id}}","version":"1.0.0","kind":"{{kind}}","status":"validating","canPromote":false,"group":{{group}},"owner":"ArtifactOwner","managementUrl":"https://unit.test/artifact"}""";
    }
}
