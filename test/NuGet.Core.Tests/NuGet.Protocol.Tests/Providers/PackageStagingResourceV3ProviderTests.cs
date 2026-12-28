// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Protocol.Core.Types;
using NuGet.Protocol.Events;
using NuGet.Test.Utility;
using Test.Utility;
using Xunit;

namespace NuGet.Protocol.Tests.Providers
{
    public class PackageStagingResourceV3ProviderTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Discovery_OnlyRedactsSourceUrisForStaging(bool staging)
        {
            const string SourceUrl = "https://fixture-user:fixture-password@staging-discovery.test/index?token=fixture";
            const string RedactedUrl = "https://staging-discovery.test/index";
            using var pathContext = new SimpleTestPathContext();
            var packageSource = new PackageSource(SourceUrl) { ProtocolVersion = 3 };
            using var httpSource = new TestHttpSource(packageSource, new Dictionary<string, string>
            {
                [SourceUrl] = """
                    {"version":"3.0.0","resources":[
                    {"@id":"https://staging-discovery.test/staging","@type":"PackageStaging/1.0.0"},
                    {"@id":"http://staging-discovery.test/flat","@type":"PackageBaseAddress/3.0.0"}]}
                    """,
            })
            {
                HttpCacheDirectory = pathContext.WorkingDirectory,
            };
            var repository = new SourceRepository(packageSource, new INuGetResourceProvider[]
            {
                new TestHttpSourceProvider(new Dictionary<string, string>(), httpSource),
                new ServiceIndexResourceV3Provider(),
                new PackageStagingResourceV3Provider(),
            });
            var httpEvents = new List<ProtocolDiagnosticHttpEvent>();
            var entryEvents = new List<ProtocolDiagnosticServiceIndexEntryEvent>();

            ProtocolDiagnostics.HttpEvent += RecordHttpEvent;
            ProtocolDiagnostics.ServiceIndexEntryEvent += RecordEntryEvent;
            try
            {
                if (staging)
                {
                    Assert.NotNull(await repository.GetResourceAsync<PackageStagingResourceV3>());
                }
                else
                {
                    Assert.NotNull(await repository.GetResourceAsync<ServiceIndexResourceV3>());
                }
            }
            finally
            {
                ProtocolDiagnostics.HttpEvent -= RecordHttpEvent;
                ProtocolDiagnostics.ServiceIndexEntryEvent -= RecordEntryEvent;
            }

            string expectedUrl = staging ? RedactedUrl : SourceUrl;
            Assert.NotEmpty(httpEvents);
            Assert.All(httpEvents, diagnostic =>
            {
                Assert.Equal(expectedUrl, diagnostic.Source);
                Assert.Equal(expectedUrl, diagnostic.Url.AbsoluteUri);
            });
            Assert.Equal(expectedUrl, Assert.Single(entryEvents).Source);

            void RecordHttpEvent(ProtocolDiagnosticHttpEvent diagnostic)
            {
                if (diagnostic.Url.Host == "staging-discovery.test")
                {
                    httpEvents.Add(diagnostic);
                }
            }

            void RecordEntryEvent(ProtocolDiagnosticServiceIndexEntryEvent diagnostic)
            {
                if (Uri.TryCreate(diagnostic.Source, UriKind.Absolute, out Uri? uri) && uri.Host == "staging-discovery.test")
                {
                    entryEvents.Add(diagnostic);
                }
            }
        }

        [Theory]
        [InlineData("https://nuget.test/staging")]
        [InlineData("https://nuget.test/staging/")]
        public async Task TryCreate_WhenSupportedResourceExists_ShouldPreserveExactEndpoint(string endpoint)
        {
            // Arrange
            var entry = new ServiceIndexEntry(new Uri(endpoint), ServiceTypes.PackageStaging[0], MinClientVersionUtility.GetNuGetClientVersion());
            var serviceIndexProvider = MockServiceIndexResourceV3Provider.Create(entry);
            var target = new PackageStagingResourceV3Provider();
            INuGetResourceProvider[] providers =
            {
                serviceIndexProvider,
                new HttpSourceResourceProvider(),
                target
            };
            var sourceRepository = new SourceRepository(new PackageSource("https://nuget.test/v3/index.json"), providers);

            // Act
            Tuple<bool, INuGetResource?> result = await target.TryCreate(sourceRepository, CancellationToken.None);

            // Assert
            result.Item1.Should().BeTrue();
            PackageStagingResourceV3 resource = result.Item2.Should().BeOfType<PackageStagingResourceV3>().Subject;
            resource.SourceUri.AbsoluteUri.Should().Be(endpoint);
        }

        [Fact]
        public async Task TryCreate_WhenStagingResourceDoesNotExist_ShouldReturnFalse()
        {
            // Arrange
            var serviceIndexProvider = MockServiceIndexResourceV3Provider.Create();
            var target = new PackageStagingResourceV3Provider();
            INuGetResourceProvider[] providers = { serviceIndexProvider, target };
            var sourceRepository = new SourceRepository(
                new PackageSource("https://nuget.test/v3/index.json"),
                providers);

            // Act
            Tuple<bool, INuGetResource?> result = await target.TryCreate(
                sourceRepository,
                CancellationToken.None);

            // Assert
            result.Item1.Should().BeFalse();
            result.Item2.Should().BeNull();
        }

        [Fact]
        public async Task TryCreate_WhenStagingVersionIsUnsupported_ShouldNotUsePackagePublish()
        {
            // Arrange
            var unsupportedStaging = new ServiceIndexEntry(new Uri("https://nuget.test/staging"), "PackageStaging/2.0.0", MinClientVersionUtility.GetNuGetClientVersion());
            var packagePublish = new ServiceIndexEntry(new Uri("https://nuget.test/publish"), ServiceTypes.PackagePublish[1], MinClientVersionUtility.GetNuGetClientVersion());
            var serviceIndexProvider = MockServiceIndexResourceV3Provider.Create(unsupportedStaging, packagePublish);
            var target = new PackageStagingResourceV3Provider();
            INuGetResourceProvider[] providers = { serviceIndexProvider, target };
            var sourceRepository = new SourceRepository(new PackageSource("https://nuget.test/v3/index.json"), providers);

            // Act
            Tuple<bool, INuGetResource?> result = await target.TryCreate(
                sourceRepository,
                CancellationToken.None);

            // Assert
            result.Item1.Should().BeFalse();
            result.Item2.Should().BeNull();
        }
    }
}
