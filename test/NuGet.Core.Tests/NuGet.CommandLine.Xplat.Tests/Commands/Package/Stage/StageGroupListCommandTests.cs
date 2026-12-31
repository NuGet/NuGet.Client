// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.CommandLine;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    public class StageGroupListCommandTests
    {
        [Fact]
        public void Parse_WithGroupListAndOptions_Succeeds()
        {
            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), NullLoggerWithColor.GetInstance);

            Assert.Empty(root.Parse("stage group list -s staging -v minimal").Errors);
        }

        [Fact]
        public async Task RunAsync_WhenGroupsSpanPages_ListsOnlyGroupSummaries()
        {
            using var source = new StageTestSource();
            source.Respond("groups?page=1", HttpStatusCode.OK, GroupsPage(1, "first"));
            source.Respond("groups?page=2", HttpStatusCode.OK, GroupsPage(2, "second"));
            var runner = new StageGroupListCommandRunner(source.CreateSource(commandName: "stage group list"));

            int exitCode = await runner.RunAsync(
                StageOutputVerbosity.Minimal,
                new StageCommonArgs { Source = "staging" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(["groups?page=1", "groups?page=2"], source.Requests.Select(request => request.Route));
            Assert.Equal(["Groups", "first", "second"], source.Messages);
        }

        private static string GroupsPage(int page, string id)
        {
            return $$"""
                {"page":{{page}},"pageSize":1,"totalCount":2,"items":[
                    {"id":"{{id}}","name":"Release","itemCount":0,"canPromote":false}]}
                """;
        }
    }
}
