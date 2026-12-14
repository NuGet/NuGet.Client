// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Collections.Generic;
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

public class PreviewUpdatePackageReferenceAsyncTests
{
    private static PackageUpdateIO CreatePackageUpdateIO(string solutionRoot)
    {
        var msbuildUtility = new MSBuildAPIUtility(NullLogger.Instance, virtualProjectBuilder: null);
        var packageUpdateIO = new PackageUpdateIO(solutionRoot, msbuildUtility, TestEnvironmentVariableReader.EmptyInstance);
        return packageUpdateIO;
    }

    [Fact]
    public async Task PreviewUpdatePackageReferenceAsync_WithValidProjects_ReturnsSuccessfulResult()
    {
        // Arrange
        using var testContext = new SimpleTestPathContext();

        var packageA = new SimpleTestPackageContext("PackageA", "1.0.0");
        await SimpleTestPackageUtility.CreatePackagesAsync(testContext.PackageSource, packageA);

        var projectA = SimpleTestProjectContext.CreateNETCore(
            "ProjectA",
            testContext.SolutionRoot,
            "net9.0");
        projectA.AddPackageToAllFrameworks(packageA);
        projectA.GlobalPackagesFolder = testContext.UserPackagesFolder;
        projectA.Sources = new List<NuGet.Configuration.PackageSource> { new NuGet.Configuration.PackageSource(testContext.PackageSource) };
        projectA.FallbackFolders = new List<string> { testContext.FallbackFolder };
        projectA.Save();

        var projectB = SimpleTestProjectContext.CreateNETCore(
            "ProjectB",
            testContext.SolutionRoot,
            "net9.0");
        projectB.AddPackageToAllFrameworks(packageA);
        projectB.GlobalPackagesFolder = testContext.UserPackagesFolder;
        projectB.Sources = new List<NuGet.Configuration.PackageSource> { new NuGet.Configuration.PackageSource(testContext.PackageSource) };
        projectB.FallbackFolders = new List<string> { testContext.FallbackFolder };
        projectB.Save();

        var dgSpec = new NuGet.ProjectModel.DependencyGraphSpec();
        var projectSpecA = projectA.PackageSpec;
        var projectSpecB = projectB.PackageSpec;
        dgSpec.AddProject(projectSpecA);
        dgSpec.AddProject(projectSpecB);
        dgSpec.AddRestore(projectSpecA.RestoreMetadata.ProjectUniqueName);
        dgSpec.AddRestore(projectSpecB.RestoreMetadata.ProjectUniqueName);

        using var packageUpdateIO = CreatePackageUpdateIO(testContext.SolutionRoot);

        // Act
        var result = await packageUpdateIO.PreviewUpdatePackageReferenceAsync(
            dgSpec,
            NullLogger.Instance,
            downgradesFound: null,
            CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeTrue();

        var restoreResult = result.Should().BeOfType<PackageUpdateIO.RestoreResult>().Subject;
        restoreResult.RestoreResultPairs.Should().HaveCount(2);
        restoreResult.RestoreResultPairs.Should().Contain(pair =>
            pair.SummaryRequest.Request.Project.Name == "ProjectA");
        restoreResult.RestoreResultPairs.Should().Contain(pair =>
            pair.SummaryRequest.Request.Project.Name == "ProjectB");
    }

    [Fact]
    public async Task PreviewUpdatePackageReferenceAsync_WithMissingPackage_ReturnsFailedResult()
    {
        // Arrange
        using var testContext = new SimpleTestPathContext();

        var packageA = new SimpleTestPackageContext("MissingPackage", "1.0.0");

        var project = SimpleTestProjectContext.CreateNETCore(
            "TestProject",
            testContext.SolutionRoot,
            "net9.0");

        project.AddPackageToAllFrameworks(packageA);
        project.GlobalPackagesFolder = testContext.UserPackagesFolder;
        project.Sources = new List<NuGet.Configuration.PackageSource> { new NuGet.Configuration.PackageSource(testContext.PackageSource) };
        project.FallbackFolders = new List<string> { testContext.FallbackFolder };
        project.Save();

        var dgSpec = new NuGet.ProjectModel.DependencyGraphSpec();
        var projectSpec = project.PackageSpec;
        dgSpec.AddProject(projectSpec);
        dgSpec.AddRestore(projectSpec.RestoreMetadata.ProjectUniqueName);

        using var packageUpdateIO = CreatePackageUpdateIO(testContext.SolutionRoot);

        // Act
        var result = await packageUpdateIO.PreviewUpdatePackageReferenceAsync(
            dgSpec,
            NullLogger.Instance,
            downgradesFound: null,
            CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Success.Should().BeFalse();
    }

    /// <summary>
    /// A project references PackageX 1.0.0 and PackageB 1.0.0, which depends on PackageX 2.0.0, so the restore downgrades
    /// PackageX (NU1605). The preview restore result reports the downgrade with the version that PackageB requires,
    /// unless the project suppresses the NU1605 warning.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewUpdatePackageReferenceAsync_WithDowngradedPackage_ReportsUnsuppressedDowngrade(bool suppressDowngradeWarning)
    {
        // Arrange
        using var testContext = new SimpleTestPathContext();

        var packageX1 = new SimpleTestPackageContext("PackageX", "1.0.0");
        var packageX2 = new SimpleTestPackageContext("PackageX", "2.0.0");
        var packageB = new SimpleTestPackageContext("PackageB", "1.0.0");
        packageB.Dependencies.Add(packageX2);
        await SimpleTestPackageUtility.CreatePackagesAsync(testContext.PackageSource, packageX1, packageX2, packageB);

        var project = SimpleTestProjectContext.CreateNETCore(
            "TestProject",
            testContext.SolutionRoot,
            "net9.0");
        project.AddPackageToAllFrameworks(packageX1);
        project.AddPackageToAllFrameworks(packageB);
        project.GlobalPackagesFolder = testContext.UserPackagesFolder;
        project.Sources = new List<NuGet.Configuration.PackageSource> { new NuGet.Configuration.PackageSource(testContext.PackageSource) };
        project.FallbackFolders = new List<string> { testContext.FallbackFolder };
        project.Save();

        var dgSpec = new NuGet.ProjectModel.DependencyGraphSpec();
        var projectSpec = project.PackageSpec;
        if (suppressDowngradeWarning)
        {
            projectSpec.RestoreMetadata.ProjectWideWarningProperties.NoWarn.Add(NuGetLogCode.NU1605);
        }

        dgSpec.AddProject(projectSpec);
        dgSpec.AddRestore(projectSpec.RestoreMetadata.ProjectUniqueName);

        using var packageUpdateIO = CreatePackageUpdateIO(testContext.SolutionRoot);

        // Act
        var result = await packageUpdateIO.PreviewUpdatePackageReferenceAsync(
            dgSpec,
            NullLogger.Instance,
            downgradesFound: null,
            CancellationToken.None);

        // Assert
        if (suppressDowngradeWarning)
        {
            result.Downgrades.Should().BeEmpty();
        }
        else
        {
            result.Downgrades.Should().Equal(new PackageDowngrade(projectSpec.FilePath, "net9.0", "PackageX", NuGetVersion.Parse("2.0.0")));
        }
    }
}
