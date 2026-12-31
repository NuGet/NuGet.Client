// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Moq;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Stage;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Test.Utility;
using Test.Utility;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Stage
{
    internal sealed class StageTestSource : IDisposable
    {
        private const string SourceUrl = "https://unit.test/v3/index.json";
        private const string StagingUrl = "https://unit.test/staging/";
        private readonly SimpleTestPathContext _pathContext = new();
        private readonly Dictionary<string, Func<HttpRequestMessage, Task<HttpResponseMessage>>> _responses = new();
        private readonly TestHttpSource _httpSource;
        private readonly Mock<ILoggerWithColor> _logger = new();

        internal StageTestSource(
            string sourceUrl = SourceUrl,
            bool configureSource = true,
            string? configuredSourceUrl = null)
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

        internal StageSource CreateSource(
            IEnvironmentVariableReader? environment = null,
            ISettings? settings = null,
            string commandName = "stage view")
        {
            settings ??= Settings;
            var provider = new Lazy<INuGetResourceProvider>(
                () => new TestHttpSourceProvider(new Dictionary<string, string>(), _httpSource));
            var repositories = new SourceRepositoryProvider(
                new PackageSourceProvider(settings),
                new[] { provider }.Concat(Repository.Provider.GetCoreV3()));
            return new StageSource(
                settings,
                repositories,
                environment ?? TestEnvironmentVariableReader.EmptyInstance,
                commandName);
        }

        internal void Respond(string route, HttpStatusCode status, string? body = null)
        {
            Respond(route, _ => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = body is null ? null : new StringContent(body),
            }));
        }

        internal void Respond(string route, Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        {
            _responses[StagingUrl + route] = request =>
            {
                Requests.Add((request.Method, route, request.Headers.TryGetValues(ProtocolConstants.ApiKeyHeader, out var values)
                    ? values.Single() : null));
                return respond(request);
            };
        }

        public void Dispose()
        {
            _httpSource.Dispose();
            _pathContext.Dispose();
        }
    }
}
