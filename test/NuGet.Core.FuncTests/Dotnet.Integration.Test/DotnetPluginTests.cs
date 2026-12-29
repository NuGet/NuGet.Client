// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NuGet.Test.Utility;
using Test.Utility;
using Xunit;
using Xunit.Abstractions;

namespace Dotnet.Integration.Test
{
    [Collection(DotnetIntegrationCollection.Name)]
    public class DotnetPluginTests
    {
        private readonly DotnetIntegrationTestFixture _fixture;
        private readonly ITestOutputHelper _testOutputHelper;

        public DotnetPluginTests(DotnetIntegrationTestFixture fixture, ITestOutputHelper testOutputHelper)
        {
            _fixture = fixture;
            _testOutputHelper = testOutputHelper;
        }

        // Not for Windows, because the plugin is a shell script.
        [PlatformFact(Platform.Linux, Platform.Darwin)]
        public async Task DotnetMSBuild_WhenPluginIsStartingAtProcessExit_EndsPlugin()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // MSBuild gets the project's SDK from a package. Its NuGet SDK resolver runs outside of the restore task.
            var sdkPackage = new SimpleTestPackageContext("Test.Sdk", "1.0.0");
            sdkPackage.AddFile("Sdk/Sdk.props", "<Project />");
            sdkPackage.AddFile("Sdk/Sdk.targets", "<Project><Target Name=\"Build\" /></Project>");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, sdkPackage);
            File.WriteAllText(Path.Combine(pathContext.SolutionRoot, "test.proj"), "<Project Sdk=\"Test.Sdk/1.0.0\" />");

            // The plugin never answers. It inherits the error output of dotnet, so if it isn't ended, reading that output
            // takes as long as the plugin runs.
            TimeSpan pluginDuration = TimeSpan.FromMinutes(2);
            string pluginPath = Path.Combine(pathContext.WorkingDirectory, "nuget-plugin-test");
            string pluginStartedPath = Path.Combine(pathContext.WorkingDirectory, "plugin-started");
            File.WriteAllText(pluginPath, $"#!/bin/sh\necho > '{pluginStartedPath}'\nexec /bin/sleep {pluginDuration.TotalSeconds}\n");
            File.SetUnixFileMode(pluginPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            // The private source always asks for credentials, so NuGet starts the plugin. The public source has everything that
            // is needed, but only provides it once the plugin has started. That way, dotnet is done while the plugin is still
            // starting. NuGet loads the service indexes one after the other, so the public source has to come first.
            using var privateSource = new MockServer();
            privateSource.Get.Add("/", _ => HttpStatusCode.Unauthorized);
            using var publicSource = new FileSystemBackedV3MockServer(pathContext.PackageSource, sourceReportsVulnerabilities: true)
            {
                RequestObserver = _ => SpinWait.SpinUntil(() => File.Exists(pluginStartedPath), pluginDuration)
            };
            pathContext.Settings.RemoveSource("source");
            pathContext.Settings.AddSource("public", publicSource.ServiceIndexUri, allowInsecureConnectionsValue: "true");
            pathContext.Settings.AddSource("private", $"{privateSource.Uri}index.json", allowInsecureConnectionsValue: "true");
            pathContext.Settings.AddAuditSource("public", publicSource.ServiceIndexUri, allowInsecureConnectionsValue: "true");
            privateSource.Start();
            publicSource.Start();

            // NuGet searches the PATH for plugins.
            var environmentVariables = new Dictionary<string, string> { ["PATH"] = pathContext.WorkingDirectory };
            var stopwatch = Stopwatch.StartNew();

            // Act
            _fixture.RunDotnetExpectSuccess(pathContext.SolutionRoot, "msbuild test.proj", environmentVariables, _testOutputHelper);

            // Assert
            File.Exists(pluginStartedPath).Should().BeTrue("otherwise there was no plugin to end");
            stopwatch.Elapsed.Should().BeLessThan(pluginDuration, "the plugin has to end together with dotnet");
        }
    }
}
