// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.CommandLine;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    public class StageGroupCreateCommandTests
    {
        [Theory]
        [InlineData(null, "Release_1")]
        [InlineData("  Release candidate  ", "Release candidate")]
        public async Task RunAsync_WhenNameIsOmittedOrHasOuterWhitespace_PostsExpectedGroup(string? name, string expectedName)
        {
            using var source = new StageTestSource();
            source.Respond("groups", async request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
                JsonNode? json = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("Release_1", json?["id"]?.GetValue<string>());
                Assert.Equal(expectedName, json?["name"]?.GetValue<string>());
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(new JsonObject
                    {
                        ["id"] = "Release_1",
                        ["name"] = expectedName,
                        ["itemCount"] = 0,
                        ["canPromote"] = false,
                    }.ToJsonString()),
                };
            });
            var runner = new StageGroupCreateCommandRunner(source.CreateSource(commandName: "stage group create"));
            string[] arguments = ["stage", "group", "create", "Release_1"];
            if (name is not null)
            {
                arguments = [.. arguments, "--name", name];
            }

            ParseResult result = CreateRootCommand().Parse(arguments);
            Assert.Empty(result.Errors);
            int exitCode = await runner.RunAsync(
                result.GetValue<string>("GROUP_ID")!,
                result.GetValue<string?>("--name"),
                new StageCommonArgs { Source = "staging", ApiKey = "key" },
                source.Logger,
                default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal((HttpMethod.Post, "groups", "key"), Assert.Single(source.Requests));
            Assert.Contains($"Created staging group 'Release_1' ({expectedName}).", source.Messages);
        }

        [Fact]
        public void Parse_WithInvalidGroupIdOrName_FailsBeforeExecution()
        {
            RootCommand root = CreateRootCommand();
            string[] groupId = ["stage", "group", "create", "release\n"];
            string[] blankName = ["stage", "group", "create", "release", "--name", "   "];
            string[] longName = ["stage", "group", "create", "release", "--name", new string('a', 129)];
            string[] maxName = ["stage", "group", "create", "release", "--name", " " + new string('a', 128) + " "];

            Assert.NotEmpty(root.Parse(groupId).Errors);
            Assert.NotEmpty(root.Parse(blankName).Errors);
            Assert.NotEmpty(root.Parse(longName).Errors);
            Assert.Empty(root.Parse(maxName).Errors);
        }

        private static RootCommand CreateRootCommand()
        {
            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), NullLoggerWithColor.GetInstance);
            return root;
        }
    }
}
