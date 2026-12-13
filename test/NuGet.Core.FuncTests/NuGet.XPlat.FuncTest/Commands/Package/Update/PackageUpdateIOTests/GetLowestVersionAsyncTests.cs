// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Update;
using NuGet.Common;
using NuGet.Test.Utility;
using NuGet.Versioning;
using Test.Utility;
using Xunit;

namespace NuGet.XPlat.FuncTest.Commands.Package.Update.PackageUpdateIOTests;

public class GetLowestVersionAsyncTests
{
    /// <summary>
    /// The lowest version that is at least the minimum version is returned, which is a prerelease version only when
    /// prerelease versions are included, and the versions below the minimum version aren't returned.
    /// </summary>
    [Theory]
    [InlineData(true, "1.2.0-beta")]
    [InlineData(false, "1.3.0")]
    public async Task GetLowestVersionAsync_WithPrereleaseVersionAboveMinimum_ReturnsPrereleaseOnlyWhenIncluded(bool includePrerelease, string expectedVersion)
    {
        // Arrange
        using var testContext = new SimpleTestPathContext();
        const string packageId = "TestPackage.Lowest";

        await SimpleTestPackageUtility.CreatePackagesAsync(
            testContext.PackageSource,
            new SimpleTestPackageContext(packageId, "1.0.0"),
            new SimpleTestPackageContext(packageId, "1.2.0-beta"),
            new SimpleTestPackageContext(packageId, "1.3.0"),
            new SimpleTestPackageContext(packageId, "1.4.0"));

        var msbuildUtility = new MSBuildAPIUtility(NullLogger.Instance, virtualProjectBuilder: null);
        using var packageUpdateIO = new PackageUpdateIO(testContext.SolutionRoot, msbuildUtility, TestEnvironmentVariableReader.EmptyInstance);

        // Act
        PackageVersionLookupResult result = await packageUpdateIO.GetLowestVersionAsync(
            packageId,
            new NuGetVersion("1.1.0"),
            includePrerelease,
            allowedSources: null,
            knownVulnerabilities: null,
            NullLogger.Instance,
            CancellationToken.None);

        // Assert
        result.Version.Should().Be(new NuGetVersion(expectedVersion));
        result.VersionInCooldown.Should().BeNull();
    }
}
