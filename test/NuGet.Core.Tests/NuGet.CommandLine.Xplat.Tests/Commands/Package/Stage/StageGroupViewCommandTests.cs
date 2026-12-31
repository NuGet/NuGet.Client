// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.CommandLine;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using NuGet.Protocol.Core.Types;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    public class StageGroupViewCommandTests
    {
        [Fact]
        public void Parse_WithInvalidGroupId_FailsBeforeExecution()
        {
            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), NullLoggerWithColor.GetInstance);

            Assert.Empty(root.Parse("stage group view Release_1 -s staging").Errors);
            Assert.NotEmpty(root.Parse(["stage", "group", "view", "release\n"]).Errors);
        }

        [Theory]
        [InlineData(true, "Yes")]
        [InlineData(false, "No")]
        public async Task RunAsync_WhenMembersSpanPages_ShowsGroupEligibilityAndBothArtifactKinds(bool groupCanPromote, string eligibility)
        {
            using var source = new StageTestSource();
            source.Respond("groups/Release_1?page=1", HttpStatusCode.OK, Page(1, "package", groupCanPromote));
            source.Respond("groups/Release_1?page=2", HttpStatusCode.OK, Page(2, "symbols", groupCanPromote));
            var runner = new StageGroupViewCommandRunner(source.CreateSource(commandName: "stage group view"));

            int exitCode = await runner.RunAsync(
                "Release_1",
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(["groups/Release_1?page=1", "groups/Release_1?page=2"], source.Requests.Select(request => request.Route));
            string output = string.Join('\n', source.Messages);
            Assert.Contains("Release candidate", output);
            Assert.Contains("Artifacts: 2", output);
            Assert.Contains("GroupOwner", output);
            Assert.Equal($"  Can promote: {eligibility}", Assert.Single(source.Messages,
                message => message.StartsWith("  Can promote:", StringComparison.Ordinal)));
            Assert.Contains("Example@1.0.0 (package)", output);
            Assert.Contains("Example@1.0.0 (symbols)", output);
            Assert.Contains("Status: ready", output);
            if (groupCanPromote)
            {
                Assert.DoesNotContain("Individual promotion blocker", output);
            }
            else
            {
                Assert.Contains("Blocker Pending: Await validation", output);
                Assert.Contains("Status: validationFailed", output);
                Assert.Contains("Individual promotion blocker ValidationFailed: Package validation failed.", output);
            }
        }

        [Theory]
        [InlineData(3, 3, false, false)]
        [InlineData(2, 3, false, false)]
        [InlineData(2, 2, true, false)]
        [InlineData(2, 2, false, true)]
        public async Task RunAsync_WhenPageCountsOrGroupEligibilityDisagree_FailsWithoutListing(
            int totalCount, int groupItemCount, bool firstPageCanPromote, bool secondPageCanPromote)
        {
            using var source = new StageTestSource();
            source.Respond("groups/Release_1?page=1", HttpStatusCode.OK, Page(1, "package", firstPageCanPromote));
            source.Respond("groups/Release_1?page=2", HttpStatusCode.OK,
                Page(2, "symbols", secondPageCanPromote, totalCount, groupItemCount));
            var runner = new StageGroupViewCommandRunner(source.CreateSource(commandName: "stage group view"));

            var exception = await Assert.ThrowsAsync<FatalProtocolException>(() => runner.RunAsync(
                "Release_1",
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default));

            Assert.Contains("inconsistent pages", exception.Message);
            Assert.Empty(source.Messages);
        }

        [Fact]
        public async Task RunAsync_WhenGroupIsMissing_FailsWithoutListing()
        {
            using var source = new StageTestSource();
            source.Respond("groups/missing?page=1", HttpStatusCode.NotFound);
            var runner = new StageGroupViewCommandRunner(source.CreateSource(commandName: "stage group view"));

            var exception = await Assert.ThrowsAsync<FatalProtocolException>(() => runner.RunAsync(
                "missing",
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default));

            Assert.Contains("Staging group 'missing' was not found", exception.Message);
            Assert.Empty(source.Messages);
        }

        private static string Page(int page, string kind, bool groupCanPromote, int totalCount = 2, int? groupItemCount = null)
        {
            string groupBlockers = groupCanPromote ? "[]" : """[{"code":"Pending","message":"Await validation"}]""";
            bool packageFailed = !groupCanPromote && kind == "package";
            string status = packageFailed ? "validationFailed" : "ready";
            string blocker = packageFailed
                ? """{"code":"ValidationFailed","message":"Package validation failed."}"""
                : """{"code":"GroupPromotionRequired","message":"Promote this artifact with its staging group."}""";
            return $$$"""
                {"group":{"id":"release_1","name":"Release candidate","itemCount":{{{groupItemCount ?? totalCount}}},
                 "canPromote":{{{(groupCanPromote ? "true" : "false")}}},"owner":"GroupOwner","blockers":{{{groupBlockers}}}},
                 "page":{{{page}}},"pageSize":1,"totalCount":{{{totalCount}}},"items":[
                 {"id":"Example","version":"1.0.0","kind":"{{{kind}}}","status":"{{{status}}}","canPromote":false,
                 "group":{"id":"release_1"},"blockers":[{{{blocker}}}]}
                 ]}
                """;
        }
    }
}
