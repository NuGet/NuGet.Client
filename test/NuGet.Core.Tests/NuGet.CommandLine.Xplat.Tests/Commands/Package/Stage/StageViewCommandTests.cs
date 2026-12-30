// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Moq;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Test.Utility;
using Test.Utility;
using Xunit;
using Strings = NuGet.CommandLine.XPlat.Strings;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    public class StageViewCommandTests
    {
        private const string PackageRoute = "package/Example/1.0.0";
        private const string SymbolsRoute = "symbols/Example/1.0.0";

        [Theory]
        [InlineData("stage view Example@1.0 -s staging -k key --configfile NuGet.Config --interactive")]
        public void Parse_WithViewCommandAndOptions_Succeeds(string commandLine)
        {
            RootCommand root = CreateRootCommand();

            Assert.Empty(root.Parse(commandLine).Errors);
        }

        [Theory]
        [InlineData("stage view Example")]
        [InlineData("stage view Example@[1.0,2.0)")]
        [InlineData("stage view Example@1.0 --symbols-only")]
        public void Parse_WithInvalidIdentityOrUnsupportedOption_Fails(string commandLine)
        {
            RootCommand root = CreateRootCommand();

            Assert.NotEmpty(root.Parse(commandLine).Errors);
        }

        [Fact]
        public async Task ConnectAsync_WithUnconfiguredExtensionlessUrl_DoesNotProbeServiceIndex()
        {
            const string SourceUrl = "https://unit.test/feed/v3?format=json";
            using var source = new StageTestSource(SourceUrl, configureSource: false);

            await Assert.ThrowsAsync<FatalProtocolException>(() => source.CreateRunner().ConnectAsync(SourceUrl, null, default));

            Assert.Empty(source.ServiceIndexRequests);
        }

        [Fact]
        public async Task ConnectAsync_WithConfiguredV3ExtensionlessUrl_FindsStagingResource()
        {
            const string SourceUrl = "https://unit.test/feed/v3?format=json";
            using var source = new StageTestSource(SourceUrl, configureSource: false);
            source.Settings.AddOrUpdate(ConfigurationConstants.PackageSources, new SourceItem("staging", SourceUrl, protocolVersion: "3"));

            var (resource, _) = await source.CreateRunner().ConnectAsync("staging", null, default);

            Assert.Equal(new Uri("https://unit.test/staging/"), resource.SourceUri);
        }

        [Fact]
        public async Task ConnectAsync_WithCaseDistinctSourceUrl_UsesExplicitUrl()
        {
            const string SourceUrl = "https://unit.test/v3/INDEX.json";
            const string ConfiguredUrl = "https://unit.test/v3/index.json";
            using var source = new StageTestSource(SourceUrl, configuredSourceUrl: ConfiguredUrl);

            await source.CreateRunner().ConnectAsync(SourceUrl, null, default);

            Assert.Equal(SourceUrl, Assert.Single(source.ServiceIndexRequests));
        }

        [Theory]
        [InlineData("STAGING")]
        [InlineData("https://unit.test/v3/index.json")]
        public async Task ConnectAsync_WithConfiguredSource_UsesConfiguredUrl(string argument)
        {
            const string ConfiguredUrl = "https://UNIT.TEST:443/v3/index.json";
            const string RequestUrl = "https://unit.test/v3/index.json";
            using var source = new StageTestSource(RequestUrl, configuredSourceUrl: ConfiguredUrl);

            await source.CreateRunner().ConnectAsync(argument, null, default);

            Assert.Equal(ConfiguredUrl, Assert.Single(source.ServiceIndexRequests));
        }

        [Theory]
        [InlineData("https://unit.test/v3/index.json")]
        [InlineData("https://UNIT.TEST/v3/index.json")]
        public async Task ConnectAsync_WithEquivalentConfiguredUrls_PrefersSameUrlSpelling(string argument)
        {
            const string SourceUrl = "https://unit.test/v3/index.json";
            using var source = new StageTestSource(SourceUrl, configuredSourceUrl: "https://UNIT.TEST:443/v3/index.json");
            source.Settings.AddOrUpdate(ConfigurationConstants.PackageSources, new SourceItem("exact", SourceUrl));

            await source.CreateRunner().ConnectAsync(argument, null, default);

            Assert.Equal(SourceUrl, Assert.Single(source.ServiceIndexRequests));
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("https://www.nuget.org")]
        [InlineData("https://WWW.NUGET.ORG")]
        public async Task ConnectAsync_WithNuGetOrgKeyAlias_UsesSameUrlSpelling(string keyUrl)
        {
            using var source = new StageTestSource("https://api.nuget.org/v3/index.json");
            StageViewCommandRunner runner = source.CreateRunner();
            SettingsUtility.SetEncryptedValueForAddItem(
                source.Settings, ConfigurationConstants.ApiKeys, NuGetConstants.DefaultGalleryServerUrl + "/", "alias-key");

            var (_, unmatchedKey) = await runner.ConnectAsync("staging", null, default);

            SettingsUtility.SetEncryptedValueForAddItem(
                source.Settings, ConfigurationConstants.ApiKeys, keyUrl, "replacement-key");
            var (_, matchedKey) = await runner.ConnectAsync("staging", null, default);

            Assert.Null(unmatchedKey);
            Assert.Equal("replacement-key", matchedKey);
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("https://unit.test/staging/")]
        [InlineData("https://UNIT.TEST/staging/")]
        public async Task ConnectAsync_WithRepositoryApiKey_PrefersItOverUserAlias(string repositoryUrl)
        {
            using var source = new StageTestSource();
            using var userConfig = new SimpleTestPathContext();
            ISettings userSettings = Settings.LoadSettingsGivenConfigPaths([userConfig.NuGetConfig]);
            SettingsUtility.SetEncryptedValueForAddItem(
                userSettings, ConfigurationConstants.ApiKeys, "https://unit.test:443/staging/", "user-key");
            SettingsUtility.SetEncryptedValueForAddItem(
                source.Settings, ConfigurationConstants.ApiKeys, repositoryUrl, "repository-key");
            ISettings mergedSettings = Settings.LoadSettingsGivenConfigPaths(
                [Assert.Single(source.Settings.GetConfigFilePaths()), userConfig.NuGetConfig]);

            var (_, apiKey) = await source.CreateRunner(settings: mergedSettings).ConnectAsync("staging", null, default);

            Assert.Equal("repository-key", apiKey);
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData(false, "configured-key")]
        [InlineData(true, "endpoint-key")]
        public async Task ConnectAsync_WithEquivalentRequestedSource_UsesEndpointOrResolvedSourceKey(
            bool hasEndpointKey,
            string expectedKey)
        {
            const string ConfiguredUrl = "https://unit.test/v3/index.json";
            const string RequestedUrl = "https://unit.test:443/v3/index.json";
            using var source = new StageTestSource(ConfiguredUrl);
            SettingsUtility.SetEncryptedValueForAddItem(source.Settings, ConfigurationConstants.ApiKeys, ConfiguredUrl, "configured-key");
            SettingsUtility.SetEncryptedValueForAddItem(source.Settings, ConfigurationConstants.ApiKeys, RequestedUrl, "requested-key");
            if (hasEndpointKey)
            {
                SettingsUtility.SetEncryptedValueForAddItem(source.Settings, ConfigurationConstants.ApiKeys, "https://unit.test/staging/", "endpoint-key");
            }

            var (_, apiKey) = await source.CreateRunner().ConnectAsync(RequestedUrl, null, default);

            Assert.Equal(ConfiguredUrl, Assert.Single(source.ServiceIndexRequests));
            Assert.Equal(expectedKey, apiKey);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Invoke_WithInvalidConfigFile_ReportsAnOperationalFailure(bool malformed)
        {
            using var source = new StageTestSource();
            using var pathContext = new SimpleTestPathContext();
            string configFile = Path.Combine(pathContext.WorkingDirectory, "staging.config");
            if (malformed)
            {
                File.WriteAllText(configFile, "<configuration>");
            }

            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), () => source.Logger);

            int exitCode = await root.Parse(["stage", "view", "Example@1.0", "--configfile", configFile])
                .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });

            Assert.Equal(1, exitCode);
            Assert.Contains(configFile, Assert.Single(source.Errors));
            Assert.Empty(source.Requests);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Invoke_OnlyEnablesPromptingWhenInteractiveIsExplicit(bool interactive)
        {
            using var source = new StageTestSource();
            source.Respond(PackageRoute + "/status", HttpStatusCode.NotFound);
            source.Respond(SymbolsRoute + "/status", HttpStatusCode.NotFound);
            var interactiveOption = new Option<bool>("--interactive") { DefaultValueFactory = _ => true };
            StageCommonArgs? actual = null;
            RootCommand root = CreateViewRoot(source, (args, _) =>
            {
                actual = args;
                return source.CreateRunner();
            }, interactiveOption);

            string commandLine = "view Example@1.0 -s staging -k key --configfile NuGet.Config";
            await root.Parse(interactive ? commandLine + " --interactive" : commandLine)
                .InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });

            Assert.NotNull(actual);
            Assert.Equal(interactive, actual.Interactive);
            Assert.Equal("staging", actual.Source);
            Assert.Equal("key", actual.ApiKey);
            Assert.Equal("NuGet.Config", actual.ConfigFile);
        }

        [Theory]
        [InlineData("ftp://fixture-user:fixture-password@unit.test/feed?token=fixture")]
        [InlineData("https://[invalid]/feed?token=fixture")]
        public async Task ConnectAsync_WithAnUnsupportedSource_DoesNotEchoSourceUri(string sourceUrl)
        {
            using var source = new StageTestSource();

            var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
                source.CreateRunner().ConnectAsync(sourceUrl, null, default));

            Assert.Equal(Strings.StageCommand_InvalidSource, exception.Message);
            Assert.Empty(source.ServiceIndexRequests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Invoke_WhenRequestFails_LogsErrorAndReturnsFailure(bool transportFailure)
        {
            const string Failure = "Expected staging failure.";
            using var source = new StageTestSource();
            Exception failure = transportFailure ? new HttpRequestException("Transport details") : new FatalProtocolException(Failure);
            RootCommand root = CreateViewRoot(source, (_, _) => throw failure);

            int exitCode = await root.Parse("view Example@1.0").InvokeAsync(
                new InvocationConfiguration { EnableDefaultExceptionHandler = false });

            Assert.Equal(1, exitCode);
            Assert.Equal(transportFailure ? Strings.StageCommand_RequestFailed : Failure, Assert.Single(source.Errors));
        }

        [Fact]
        public async Task Invoke_WhenCanceled_PropagatesCancellation()
        {
            using var source = new StageTestSource();
            RootCommand root = CreateViewRoot(source, (_, _) => throw new OperationCanceledException());

            await Assert.ThrowsAsync<OperationCanceledException>(() => root.Parse("view Example@1.0").InvokeAsync(
                new InvocationConfiguration { EnableDefaultExceptionHandler = false }));
            Assert.Empty(source.Errors);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RunAsync_WhenOneArtifactExists_ShowsDetailsAndIdentifiesMissingArtifact(bool symbolsOnly)
        {
            using var source = new StageTestSource();
            string kind = symbolsOnly ? "symbols" : "package";
            source.Respond((symbolsOnly ? SymbolsRoute : PackageRoute) + "/status", HttpStatusCode.OK, $$"""
                {"id":"Example","version":"1.0.0","kind":"{{kind}}","status":"validating","canPromote":false,
                 "group":{"id":"release","name":"Release candidates"},"owner":"owner","listed":false,
                 "uploaded":"2026-01-01T00:00:00Z","expires":"2026-01-08T00:00:00Z",
                 "managementUrl":"https://unit.test/manage","blockers":[{"code":"Pending","message":"Await validation"}]}
                """);
            source.Respond((symbolsOnly ? PackageRoute : SymbolsRoute) + "/status", HttpStatusCode.NotFound);
            var environment = new TestEnvironmentVariableReader(new Dictionary<string, string> { ["NUGET_API_KEY"] = "environment" });

            int exitCode = await source.CreateRunner(environment).RunAsync(
                PackageIdentity.Parse("Example@1.0"),
                new StageCommonArgs { Source = "staging", ApiKey = "explicit" }, source.Logger, default);

            Assert.Equal(ExitCodes.Success, exitCode);
            Assert.Equal(
                [(HttpMethod.Get, PackageRoute + "/status", "explicit"), (HttpMethod.Get, SymbolsRoute + "/status", "explicit")],
                source.Requests);
            string output = string.Join('\n', source.Messages);
            foreach (string value in new[] { $"Example@1.0.0 ({kind})", "validating", "Release candidates (release)", "owner",
                "2026-01-01T00:00:00Z", "2026-01-08T00:00:00Z", "Listed: No", "Can promote: No",
                "https://unit.test/manage", "Pending: Await validation",
                symbolsOnly ? "No staged package found" : "No staged symbols found" })
            {
                Assert.Contains(value, output);
            }
        }

        [Fact]
        public async Task RunAsync_WhenNeitherArtifactExists_Fails()
        {
            using var source = new StageTestSource();
            source.Respond(PackageRoute + "/status", HttpStatusCode.NotFound);
            source.Respond(SymbolsRoute + "/status", HttpStatusCode.NotFound);

            var exception = await Assert.ThrowsAsync<FatalProtocolException>(() => source.CreateRunner().RunAsync(
                PackageIdentity.Parse("Example@1.0"), new StageCommonArgs { Source = "staging" }, source.Logger, default));

            Assert.Contains("No staged package or symbols found", exception.Message);
        }

        private static RootCommand CreateRootCommand()
        {
            var root = new RootCommand();
            StageCommand.Register(root, new Option<bool>("--interactive"), NullLoggerWithColor.GetInstance);
            return root;
        }

        private static RootCommand CreateViewRoot(
            StageTestSource source,
            Func<StageCommonArgs, ILogger, StageViewCommandRunner> createRunner,
            Option<bool>? interactiveOption = null)
        {
            var root = new RootCommand();
            StageViewCommand.Register(root, interactiveOption ?? new Option<bool>("--interactive"), () => source.Logger, createRunner);
            return root;
        }

        private sealed class StageTestSource : IDisposable
        {
            private const string SourceUrl = "https://unit.test/v3/index.json";
            private const string StagingUrl = "https://unit.test/staging/";
            private readonly SimpleTestPathContext _pathContext = new();
            private readonly Dictionary<string, Func<HttpRequestMessage, Task<HttpResponseMessage>>> _responses = new();
            private readonly TestHttpSource _httpSource;
            private readonly Mock<ILoggerWithColor> _logger = new();

            internal StageTestSource(string sourceUrl = SourceUrl, bool configureSource = true, string? configuredSourceUrl = null)
            {
                if (configureSource)
                {
                    _pathContext.Settings.AddSource("staging", configuredSourceUrl ?? sourceUrl);
                }
                Settings = XPlatUtility.ProcessConfigFile(_pathContext.NuGetConfig);
                _responses[sourceUrl] = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"version":"3.0.0","resources":[{"@id":"{{StagingUrl}}","@type":"PackageStaging/1.0.0"}]}"""),
                });
                _httpSource = new TestHttpSource(new PackageSource(sourceUrl), _responses)
                {
                    HttpSourceCachedRequestInspector = request => ServiceIndexRequests.Add(request.Uri),
                };
                _logger.Setup(logger => logger.LogMinimal(It.IsAny<string>())).Callback<string>(Messages.Add);
                _logger.Setup(logger => logger.LogError(It.IsAny<string>())).Callback<string>(Errors.Add);
            }

            internal ISettings Settings { get; }
            internal ILoggerWithColor Logger => _logger.Object;
            internal List<string> Messages { get; } = new();
            internal List<string> Errors { get; } = new();
            internal List<string> ServiceIndexRequests { get; } = new();
            internal List<(HttpMethod Method, string Route, string? ApiKey)> Requests { get; } = new();

            internal StageViewCommandRunner CreateRunner(IEnvironmentVariableReader? environment = null, ISettings? settings = null)
            {
                settings ??= Settings;
                var provider = new Lazy<INuGetResourceProvider>(() => new TestHttpSourceProvider(new Dictionary<string, string>(), _httpSource));
                var repositories = new SourceRepositoryProvider(new PackageSourceProvider(settings),
                    new[] { provider }.Concat(Repository.Provider.GetCoreV3()));
                return new(settings, repositories, environment ?? TestEnvironmentVariableReader.EmptyInstance);
            }

            internal void Respond(string route, HttpStatusCode status, string? body = null)
            {
                _responses[StagingUrl + route] = request =>
                {
                    Requests.Add((request.Method, route, request.Headers.TryGetValues(ProtocolConstants.ApiKeyHeader, out var values)
                        ? values.Single() : null));
                    return Task.FromResult(new HttpResponseMessage(status)
                    {
                        Content = body is null ? null : new StringContent(body),
                    });
                };
            }

            public void Dispose()
            {
                _httpSource.Dispose();
                _pathContext.Dispose();
            }
        }
    }
}
