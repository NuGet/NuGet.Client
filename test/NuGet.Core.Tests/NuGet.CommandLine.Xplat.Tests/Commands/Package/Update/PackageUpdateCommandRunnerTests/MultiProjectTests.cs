// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NuGet.Configuration;
using NuGet.CommandLine.XPlat;
using NuGet.CommandLine.XPlat.Commands.Package.Update;
using NuGet.Common;
using NuGet.Frameworks;
using NuGet.ProjectModel;
using NuGet.Protocol;
using NuGet.Protocol.Model;
using NuGet.Versioning;
using Test.Utility;
using Xunit;

namespace NuGet.CommandLine.Xplat.Tests.Commands.Package.Update.PackageUpdateCommandRunnerTests;

using Pkg = XPlat.Commands.Package.PackageWithVersionRange;
using Strings = NuGet.CommandLine.XPlat.Strings;

public class MultiProjectTests
{
    [Fact]
    public async Task ProjectWithP2PReference_SinglePackage_UpdatesCorrectPackageVersion()
    {
        // Arrange
        var solutionDirectory = RuntimeEnvironmentHelper.IsWindows
            ? @"S:\path\to\repo\src"
            : @"/path/to/repo/src";
        var project1Path = Path.Combine(solutionDirectory, "ConsoleApp1", "ConsoleApp1.csproj");
        var project1 = new TestPackageSpecFactory(project1Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "Test.Package", [new("Version", "1.0.0")])
                   .WithItem("ProjectReference", @"..\ClassLib1\ClassLib1.csproj", []);
        }).Build();

        var project2Path = Path.Combine(solutionDirectory, "ClassLib1", "ClassLib1.csproj");
        var project2 = new TestPackageSpecFactory(project2Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0");
        }).Build();

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project1);
        dgSpec.AddProject(project2);
        dgSpec.AddRestore(project1Path);

        var packagesToUpdate = new List<Pkg>
        {
            new Pkg { Id = "Test.Package", VersionRange = new VersionRange(new NuGetVersion("1.2.3")) }
        };

        TestData testData = InitTest(project1Path, packagesToUpdate, dgSpec);

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);

        // Updated project1, but not project2
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project1Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Test.Package" && p.NewVersion.ToString() == "[1.2.3, )"),
            It.IsAny<ILogger>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project2Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);

        // preview restore must have both projects, but only project1 for restore
        testData.IoMock.Verify(x => x.PreviewUpdatePackageReferenceAsync(
            It.Is<DependencyGraphSpec>(d => d.Projects.Count == 2 && d.Restore.Count == 1 && d.Restore[0] == project1Path),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()),
            Times.Once);

        testData.LoggerMock.Verify(x => x.LogMinimal(
            It.Is<string>(s => s.Contains(string.Format(Strings.PackageUpdate_FinalSummary, 1, 1))),
            It.IsAny<ConsoleColor>()),
            Times.Once);
    }

    [Fact]
    public async Task UpgradeAllPackages_TwoProjectsWithSamePackageAndNewerVersionInCooldown_UpdatesBothProjectsAndReportsCooldownOnce()
    {
        // Arrange
        var solutionDirectory = RuntimeEnvironmentHelper.IsWindows
            ? @"S:\path\to\repo\src"
            : @"/path/to/repo/src";
        var project1Path = Path.Combine(solutionDirectory, "ConsoleApp1", "ConsoleApp1.csproj");
        var project1 = new TestPackageSpecFactory(project1Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "Test.Package", [new("Version", "1.0.0")]);
        }).Build();

        var project2Path = Path.Combine(solutionDirectory, "ClassLib1", "ClassLib1.csproj");
        var project2 = new TestPackageSpecFactory(project2Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "Test.Package", [new("Version", "1.0.0")]);
        }).Build();

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project1);
        dgSpec.AddProject(project2);
        dgSpec.AddRestore(project1Path);
        dgSpec.AddRestore(project2Path);

        // no packages defined means update all packages
        var packagesToUpdate = new List<Pkg>();

        var latestPackageVersions = new Dictionary<string, string>
        {
            { "Test.Package", "2.0.0" }
        };

        TestData testData = InitTest(project1Path, packagesToUpdate, dgSpec, latestPackageVersions: latestPackageVersions);
        testData.IoMock.Setup(x => x.GetLatestVersionAsync(
            "Test.Package",
            false,
            It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageVersionLookupResult(
                Version: new NuGetVersion("2.0.0"),
                VersionInCooldown: new NuGetVersion("3.0.0")));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);

        // Both projects should be updated
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project1Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Test.Package" && p.NewVersion.ToString() == "[2.0.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project2Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Test.Package" && p.NewVersion.ToString() == "[2.0.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);

        // preview restore must have both projects
        testData.IoMock.Verify(x => x.PreviewUpdatePackageReferenceAsync(
            It.Is<DependencyGraphSpec>(d => d.Projects.Count == 2 && d.Restore.Count == 2),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()),
            Times.Once);

        int packagesScanned = dgSpec.Projects
            .SelectMany(p => p.TargetFrameworks)
            .SelectMany(tf => tf.Dependencies)
            .Select(d => d.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        int packagesUpdated = latestPackageVersions.Count;
        testData.LoggerMock.Verify(x => x.LogMinimal(
            It.Is<string>(s => s.Contains(string.Format(Strings.PackageUpdate_FinalSummary, packagesUpdated, packagesScanned))),
            It.IsAny<ConsoleColor>()),
            Times.Once);
        testData.LoggerMock.Verify(x => x.LogMinimal(
            string.Format(Strings.PackageUpdate_PackagesAwaitingCooldown, "Test.Package"),
            ConsoleColor.Yellow),
            Times.Once);
    }

    [Fact]
    public async Task UpgradeAllPackages_MultipleProjectsAndPackagesInCooldown_ReportsDistinctSortedPackageNames()
    {
        // Arrange
        var solutionDirectory = RuntimeEnvironmentHelper.IsWindows
            ? @"S:\path\to\repo\src"
            : @"/path/to/repo/src";
        var project1Path = Path.Combine(solutionDirectory, "ConsoleApp1", "ConsoleApp1.csproj");
        var project1 = new TestPackageSpecFactory(project1Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "Test.Package", [new("Version", "1.0.0")]);
        }).Build();

        var project2Path = Path.Combine(solutionDirectory, "ClassLib1", "ClassLib1.csproj");
        var project2 = new TestPackageSpecFactory(project2Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "Test.Package", [new("Version", "1.0.0")])
                   .WithItem("PackageReference", "Another.Package", [new("Version", "1.0.0")]);
        }).Build();

        var dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project1);
        dgSpec.AddProject(project2);
        dgSpec.AddRestore(project1Path);
        dgSpec.AddRestore(project2Path);

        TestData testData = InitTest(project1Path, [], dgSpec);
        testData.IoMock.Setup(x => x.GetLatestVersionAsync(
            "Test.Package",
            false,
            It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageVersionLookupResult(
                Version: new NuGetVersion("1.0.0"),
                VersionInCooldown: new NuGetVersion("2.0.0")));
        testData.IoMock.Setup(x => x.GetLatestVersionAsync(
            "Another.Package",
            false,
            It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageVersionLookupResult(
                Version: new NuGetVersion("1.0.0"),
                VersionInCooldown: new NuGetVersion("2.0.0")));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.NoPackagesNeedUpdating);
        testData.LoggerMock.Verify(x => x.LogMinimal(
            string.Format(Strings.PackageUpdate_PackagesAwaitingCooldown, "Another.Package, Test.Package"),
            ConsoleColor.Yellow),
            Times.Once);
        testData.IoMock.Verify(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpgradePackageA_TwoProjectsWithPackageAOneWithout_UpdatesOnlyPackageA()
    {
        // Arrange
        var solutionDirectory = RuntimeEnvironmentHelper.IsWindows
            ? @"S:\path\to\repo\src"
            : @"/path/to/repo/src";
        var project1Path = Path.Combine(solutionDirectory, "ConsoleApp1", "ConsoleApp1.csproj");
        var project1 = new TestPackageSpecFactory(project1Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "PackageA", [new("Version", "1.0.0")]);
        }).Build();

        var project2Path = Path.Combine(solutionDirectory, "ClassLib1", "ClassLib1.csproj");
        var project2 = new TestPackageSpecFactory(project2Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "PackageA", [new("Version", "1.0.0")]);
        }).Build();

        var project3Path = Path.Combine(solutionDirectory, "ClassLib2", "ClassLib2.csproj");
        var project3 = new TestPackageSpecFactory(project3Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "PackageB", [new("Version", "2.0.0")]);
        }).Build();

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project1);
        dgSpec.AddProject(project2);
        dgSpec.AddProject(project3);
        dgSpec.AddRestore(project1Path);
        dgSpec.AddRestore(project2Path);
        dgSpec.AddRestore(project3Path);

        var packagesToUpdate = new List<Pkg>
        {
            new Pkg { Id = "PackageA", VersionRange = new VersionRange(new NuGetVersion("3.0.0")) }
        };

        TestData testData = InitTest(project1Path, packagesToUpdate, dgSpec);

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);

        // Projects 1 and 2 should be updated with PackageA
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project1Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "PackageA" && p.NewVersion.ToString() == "[3.0.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project2Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "PackageA" && p.NewVersion.ToString() == "[3.0.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);

        // Project 3 should not be updated (it doesn't have PackageA)
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project3Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);

        // preview restore must have all three projects
        testData.IoMock.Verify(x => x.PreviewUpdatePackageReferenceAsync(
            It.Is<DependencyGraphSpec>(d => d.Projects.Count == 3 && d.Restore.Count == 3),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()),
            Times.Once);

        int packagesScanned = testData.CommandArgs.Packages.Count;
        testData.LoggerMock.Verify(x => x.LogMinimal(
            It.Is<string>(s => s.Contains(string.Format(Strings.PackageUpdate_FinalSummary, 1, packagesScanned))),
            It.IsAny<ConsoleColor>()),
            Times.Once);
    }

    /// <summary>
    /// Verifies that the package updates of all projects are passed to <see cref="IPackageUpdateIO.UpdatePackages"/> in a single
    /// call, grouped by project, so each project is evaluated once per target framework rather than once per package.
    /// </summary>
    [Fact]
    public async Task UpgradeTwoPackages_TwoProjects_UpdatesAllProjectsInOneBatch()
    {
        // Arrange
        var solutionDirectory = RuntimeEnvironmentHelper.IsWindows
            ? @"S:\path\to\repo\src"
            : @"/path/to/repo/src";
        var project1Path = Path.Combine(solutionDirectory, "ConsoleApp1", "ConsoleApp1.csproj");
        var project1 = new TestPackageSpecFactory(project1Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "PackageA", [new("Version", "1.0.0")])
                   .WithItem("PackageReference", "PackageB", [new("Version", "1.0.0")]);
        }).Build();

        var project2Path = Path.Combine(solutionDirectory, "ClassLib1", "ClassLib1.csproj");
        var project2 = new TestPackageSpecFactory(project2Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "PackageA", [new("Version", "1.0.0")]);
        }).Build();

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project1);
        dgSpec.AddProject(project2);
        dgSpec.AddRestore(project1Path);
        dgSpec.AddRestore(project2Path);

        var packagesToUpdate = new List<Pkg>
        {
            new Pkg { Id = "PackageA", VersionRange = new VersionRange(new NuGetVersion("2.0.0")) },
            new Pkg { Id = "PackageB", VersionRange = new VersionRange(new NuGetVersion("2.0.0")) }
        };

        TestData testData = InitTest(project1Path, packagesToUpdate, dgSpec);

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);

        testData.IoMock.Verify(x => x.UpdatePackages(
            It.Is<IReadOnlyList<(PackageSpec UpdatedPackageSpec, IReadOnlyList<PackageUpdateCommandRunner.PackageUpdateResult> Packages)>>(projects =>
                projects.Count == 2 &&
                projects.Any(project => project.UpdatedPackageSpec.FilePath == project1Path &&
                    project.Packages.Select(p => p.Package.Id).OrderBy(id => id).SequenceEqual(new[] { "PackageA", "PackageB" })) &&
                projects.Any(project => project.UpdatedPackageSpec.FilePath == project2Path &&
                    project.Packages.Select(p => p.Package.Id).SequenceEqual(new[] { "PackageA" }))),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<ILogger>()),
            Times.Once);
    }

    [Fact]
    public async Task UpgradeVulnerable_TwoProjects_OneVulnerableOneNot_UpdatesOnlyVulnerablePackageToLowestSafeVersion()
    {
        // Arrange
        var solutionDirectory = RuntimeEnvironmentHelper.IsWindows
            ? @"S:\path\to\repo\src"
            : @"/path/to/repo/src";
        var project1Path = Path.Combine(solutionDirectory, "ConsoleApp1", "ConsoleApp1.csproj");
        var project1 = new TestPackageSpecFactory(project1Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "VulnerablePackage", [new("Version", "1.0.0")]);
        }).Build();

        var project2Path = Path.Combine(solutionDirectory, "ClassLib1", "ClassLib1.csproj");
        var project2 = new TestPackageSpecFactory(project2Path, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithItem("PackageReference", "SafePackage", [new("Version", "1.0.0")]);
        }).Build();

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project1);
        dgSpec.AddProject(project2);
        dgSpec.AddRestore(project1Path);
        dgSpec.AddRestore(project2Path);

        var packagesToUpdate = new List<Pkg>();

        TestData testData = InitTest(project1Path, packagesToUpdate, dgSpec);
        testData = testData with
        {
            CommandArgs = testData.CommandArgs with { Vulnerable = true }
        };

        var knownVulnerabilities = new List<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>
        {
            new Dictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    "VulnerablePackage",
                    new List<PackageVulnerabilityInfo>
                    {
                        new PackageVulnerabilityInfo(
                            new Uri("https://cve.test/vulnerability1"),
                            PackageVulnerabilitySeverity.High,
                            VersionRange.Parse("[1.0.0, 2.0.0)"))
                    }
                }
            }
        };

        testData.IoMock.Setup(x => x.GetKnownVulnerabilitiesAsync(
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(knownVulnerabilities);

        testData.IoMock.Setup(x => x.GetNonVulnerableAsync(
            "VulnerablePackage",
            It.IsAny<IReadOnlyList<string>>(),
            new NuGetVersion("1.0.0"),
            It.IsAny<ILogger>(),
            knownVulnerabilities,
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageVersionLookupResult(new NuGetVersion("2.0.0"), null));

        var lockFile = new LockFile
        {
            Version = 3,
            PackageSpec = project1,
            LogMessages = new List<IAssetsLogMessage>
            {
                new AssetsLogMessage(LogLevel.Warning, NuGetLogCode.NU1902, "Package 'VulnerablePackage' 1.0.0 has a known moderate severity vulnerability")
                {
                    LibraryId = "VulnerablePackage"
                }
            },
            Libraries = new List<LockFileLibrary>
            {
                new LockFileLibrary
                {
                    Name = "VulnerablePackage",
                    Version = new NuGetVersion("1.0.0"),
                    Type = "package"
                }
            },
            Targets = new List<LockFileTarget>
            {
                new LockFileTarget
                {
                    TargetFramework = NuGetFramework.Parse("net9.0"),
                    Libraries = new List<LockFileTargetLibrary>
                    {
                        new LockFileTargetLibrary
                        {
                            Name = "VulnerablePackage",
                            Version = new NuGetVersion("1.0.0"),
                            Type = "package"
                        }
                    }
                }
            }
        };

        var project2LockFile = new LockFile
        {
            Version = 3,
            PackageSpec = project2,
            LogMessages = new List<IAssetsLogMessage>(),
            Libraries = new List<LockFileLibrary>
            {
                new LockFileLibrary
                {
                    Name = "SafePackage",
                    Version = new NuGetVersion("1.0.0"),
                    Type = "package"
                }
            },
            Targets = new List<LockFileTarget>
            {
                new LockFileTarget
                {
                    TargetFramework = NuGetFramework.Parse("net9.0"),
                    Libraries = new List<LockFileTargetLibrary>
                    {
                        new LockFileTargetLibrary
                        {
                            Name = "SafePackage",
                            Version = new NuGetVersion("1.0.0"),
                            Type = "package"
                        }
                    }
                }
            }
        };

        testData.IoMock.Setup(x => x.GetProjectAssetsFileAsync(
            It.IsAny<DependencyGraphSpec>(),
            project1Path,
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(lockFile);

        testData.IoMock.Setup(x => x.GetProjectAssetsFileAsync(
            It.IsAny<DependencyGraphSpec>(),
            project2Path,
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(project2LockFile);

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);

        // Only project1 should be updated with VulnerablePackage to the safe version 2.0.0
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project1Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "VulnerablePackage" && p.NewVersion.ToString() == "[2.0.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);

        // Project2 should not be updated (SafePackage is not vulnerable)
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == project2Path),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);

        // Verify GetNonVulnerableAsync was called to find the lowest safe version
        testData.IoMock.Verify(x => x.GetNonVulnerableAsync(
            "VulnerablePackage",
            It.IsAny<IReadOnlyList<string>>(),
            new NuGetVersion("1.0.0"),
            It.IsAny<ILogger>(),
            knownVulnerabilities,
            It.IsAny<CancellationToken>()),
            Times.Once);

        var summaryMessage = string.Format(Strings.PackageUpdate_FinalSummary, 1, 2);
        testData.LoggerMock.Verify(x => x.LogMinimal(
            It.Is<string>(s => s.Contains(summaryMessage)),
            It.IsAny<ConsoleColor>()),
            Times.Once);
    }

    /// <summary>
    /// With central package management and transitive pinning, a project that pins a package only transitively, with the
    /// same central package version as a project that references the package, gets the new central package version in the
    /// preview restore, since both get the version from the same <c>PackageVersion</c> definition. A project that pins a
    /// different version of the package keeps its central package version.
    /// </summary>
    [Fact]
    public async Task CentralPackageManagement_TransitivePinning_ProjectsPinningSameVersion_GetNewCentralVersionInPreviewRestore()
    {
        // Arrange
        string solutionDirectory = GetSolutionDirectory();
        string libPath = Path.Combine(solutionDirectory, "Lib", "Lib.csproj");
        string appPath = Path.Combine(solutionDirectory, "App", "App.csproj");
        string otherPath = Path.Combine(solutionDirectory, "Other", "Other.csproj");

        PackageSpec lib = CreateCentralPackageManagementProject(libPath, packageVersion: "1.0.0", referencePackage: true);
        PackageSpec app = CreateCentralPackageManagementProject(appPath, packageVersion: "1.0.0", referencePackage: false, projectReference: @"..\Lib\Lib.csproj");
        PackageSpec other = CreateCentralPackageManagementProject(otherPath, packageVersion: "1.5.0", referencePackage: false);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(lib);
        dgSpec.AddProject(app);
        dgSpec.AddProject(other);
        dgSpec.AddRestore(libPath);
        dgSpec.AddRestore(appPath);
        dgSpec.AddRestore(otherPath);

        TestData testData = InitTest(libPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        CapturePreviewDgSpec(testData);

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);
        DependencyGraphSpec? previewDgSpec = testData.PreviewDgSpec;
        previewDgSpec.Should().NotBeNull();

        GetCentralPackageVersion(previewDgSpec!, libPath).Should().Be("[2.0.0, )");
        previewDgSpec!.GetProjectSpec(libPath).TargetFrameworks.Single().Dependencies.Single(d => d.Name == "Contoso.Lib")
            .LibraryRange.VersionRange!.ToString().Should().Be("[2.0.0, )");
        GetCentralPackageVersion(previewDgSpec, appPath).Should().Be("[2.0.0, )");
        previewDgSpec.GetProjectSpec(appPath).TargetFrameworks.Single().Dependencies.Should().NotContain(d => d.Name == "Contoso.Lib");
        GetCentralPackageVersion(previewDgSpec, otherPath).Should().Be("[1.5.0, )");

        // Only the project that references the package is updated; the others get the version from the shared definition.
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath != libPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);
    }

    /// <summary>
    /// With central package management and transitive pinning, updating a package whose version is specified by
    /// <c>VersionOverride</c> doesn't change the <c>PackageVersion</c> definition, so projects that pin the central package
    /// version keep it in the preview restore.
    /// </summary>
    [Fact]
    public async Task CentralPackageManagement_TransitivePinning_UpdateOfVersionOverride_KeepsCentralVersionOfOtherProjects()
    {
        // Arrange
        string solutionDirectory = GetSolutionDirectory();
        string libPath = Path.Combine(solutionDirectory, "Lib", "Lib.csproj");
        string appPath = Path.Combine(solutionDirectory, "App", "App.csproj");

        PackageSpec lib = CreateCentralPackageManagementProject(libPath, packageVersion: "1.0.0", referencePackage: true, versionOverride: "1.5.0");
        PackageSpec app = CreateCentralPackageManagementProject(appPath, packageVersion: "1.0.0", referencePackage: false, projectReference: @"..\Lib\Lib.csproj");

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(lib);
        dgSpec.AddProject(app);
        dgSpec.AddRestore(libPath);
        dgSpec.AddRestore(appPath);

        TestData testData = InitTest(libPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        CapturePreviewDgSpec(testData);

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);
        testData.PreviewDgSpec.Should().NotBeNull();
        GetCentralPackageVersion(testData.PreviewDgSpec!, appPath).Should().Be("[1.0.0, )");
    }

    private static string GetSolutionDirectory()
        => RuntimeEnvironmentHelper.IsWindows ? @"S:\path\to\repo\src" : @"/path/to/repo/src";

    /// <summary>
    /// With <c>--update-dependencies</c>, central package management and transitive pinning, when the updated package
    /// requires a higher version of a package that the projects only pin transitively, the preview restore reports a
    /// downgrade (NU1109). The pinned central package version is raised to the required version, without adding a package
    /// reference, and the preview restore is repeated with the new central version for all projects that share it.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_TransitivelyPinnedPackageDowngraded_RaisesCentralPackageVersion()
    {
        // Arrange
        string solutionDirectory = GetSolutionDirectory();
        string libPath = Path.Combine(solutionDirectory, "Lib", "Lib.csproj");
        string appPath = Path.Combine(solutionDirectory, "App", "App.csproj");

        PackageSpec lib = CreateProjectWithDependency(libPath, centralPackageManagement: true, referenceDependency: false);
        PackageSpec app = CreateProjectWithDependency(appPath, centralPackageManagement: true, referenceDependency: false);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(lib);
        dgSpec.AddProject(app);
        dgSpec.AddRestore(libPath);
        dgSpec.AddRestore(appPath);

        TestData testData = InitTest(libPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(testData, libPath, "Contoso.Dep", "1.2.0");

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);
        previewDgSpecs.Should().HaveCount(2);
        GetCentralPackageVersion(previewDgSpecs[0], libPath, "Contoso.Dep").Should().Be("[1.0.0, )");
        GetCentralPackageVersion(previewDgSpecs[1], libPath, "Contoso.Dep").Should().Be("[1.2.0, )");
        GetCentralPackageVersion(previewDgSpecs[1], appPath, "Contoso.Dep").Should().Be("[1.2.0, )");
        previewDgSpecs[1].GetProjectSpec(libPath).TargetFrameworks.Single().Dependencies.Should().NotContain(d => d.Name == "Contoso.Dep");

        testData.UpdatesMock.Verify(x => x.UpdateCentralPackageVersion(
            It.Is<PackageSpec>(p => p.FilePath == libPath),
            It.Is<List<string>>(aliases => aliases.SequenceEqual(new[] { "net9.0" })),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.CurrentVersion.ToString() == "[1.0.0, )" && p.NewVersion.ToString() == "[1.2.0, )")),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.IsAny<PackageSpec>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep"),
            It.IsAny<ILogger>()),
            Times.Never);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, when the updated package requires a higher version of another package that the
    /// project references directly, the preview restore reports a downgrade (NU1605). The package reference is updated to
    /// the required version, and the preview restore is repeated with it.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_DirectlyReferencedPackageDowngraded_UpdatesPackageReferenceToRequiredVersion()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(testData, projectPath, "Contoso.Dep", "1.2.0");

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);
        previewDgSpecs.Should().HaveCount(2);
        previewDgSpecs[1].GetProjectSpec(projectPath).TargetFrameworks.Single().Dependencies.Single(d => d.Name == "Contoso.Dep")
            .LibraryRange.VersionRange!.ToString().Should().Be("[1.2.0, )");

        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.Is<List<string>>(aliases => aliases.SequenceEqual(new[] { "net9.0" })),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.CurrentVersion.ToString() == "[1.0.0, )" && p.NewVersion.ToString() == "[1.2.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, the update of the project is prepared for the target frameworks of its package
    /// updates before each preview restore: before the first preview restore for the requested package, and before the second
    /// preview restore once the downgraded package is added to the updates.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_DowngradedPackageUpdated_PreparesUpdatesBeforeEachPreview()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(testData, projectPath, "Contoso.Dep", "1.2.0");

        var preparations = new List<(int PreviewCount, string ProjectPath, string Frameworks)>();
        testData.IoMock.Setup(x => x.StartPreparingUpdates(It.IsAny<string>(), It.IsAny<IEnumerable<string>>()))
            .Callback<string, IEnumerable<string>>((path, frameworks) => preparations.Add((previewDgSpecs.Count, path, string.Join(";", frameworks))));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(0);
        previewDgSpecs.Should().HaveCount(2);
        preparations.Should().Equal((0, projectPath, "net9.0"), (1, projectPath, "net9.0"));
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, a downgraded package whose version the user specified on the command line isn't
    /// changed, so the preview restore isn't repeated and the command fails without updating any project.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_DowngradedPackageHasSpecifiedVersion_FailsWithoutChangingIt()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(
            projectPath,
            [
                new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") },
                new Pkg { Id = "Contoso.Dep", VersionRange = VersionRange.Parse("1.1.0") },
            ],
            dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(testData, projectPath, "Contoso.Dep", "1.2.0");

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Error);
        previewDgSpecs.Should().HaveCount(1);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.IsAny<PackageSpec>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, when the requested package already references the requested version, the preview
    /// restore still runs, and a downgraded package that the project references is updated to the required version.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_PackageAlreadyAtRequestedVersion_UpdatesDowngradedPackage()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("1.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(testData, projectPath, "Contoso.Dep", "1.2.0");

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Success);
        previewDgSpecs.Should().HaveCount(2);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.Is<List<string>>(aliases => aliases.SequenceEqual(new[] { "net9.0" })),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.NewVersion.ToString() == "[1.2.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.IsAny<PackageSpec>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Lib"),
            It.IsAny<ILogger>()),
            Times.Never);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, when no packages need updating and the preview restore reports no downgrades,
    /// the command reports that the packages are up to date without changing any project or committing the restore.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_NoPackagesToUpdateAndNoDowngrades_ReportsUpToDate()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("1.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        testData.IoMock.Setup(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IPackageUpdateIO.RestoreResult>(r => r.Success && r.Downgrades == Array.Empty<PackageDowngrade>()));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.NoPackagesNeedUpdating);
        testData.IoMock.Verify(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.IsAny<PackageSpec>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);
        testData.IoMock.Verify(x => x.CommitAsync(It.IsAny<IPackageUpdateIO.RestoreResult>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, when the required version of a downgraded package isn't allowed, for example
    /// because it's unlisted, the package is updated to the lowest allowed version above it. The lookup is restricted to
    /// stable versions, since neither the referenced nor the required version is a prerelease, and doesn't exclude
    /// vulnerable versions, since vulnerable packages aren't being updated.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_RequiredVersionNotAllowed_UpdatesToLowestAllowedVersion()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(
            testData,
            projectPath,
            "Contoso.Dep",
            "1.2.0",
            new PackageVersionLookupResult(NuGetVersion.Parse("1.3.0"), null));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Success);
        previewDgSpecs.Should().HaveCount(2);
        testData.IoMock.Verify(x => x.GetLowestVersionAsync(
            "Contoso.Dep",
            NuGetVersion.Parse("1.2.0"),
            false,
            null,
            null,
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.NewVersion.ToString() == "[1.3.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, when the only versions of a downgraded package that are at least the required
    /// version haven't reached the configured minimum publish age, the package isn't updated, the preview restore isn't
    /// repeated, and the command fails, reporting the package as awaiting cooldown.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_RequiredVersionAwaitingCooldown_DoesNotUpdateDowngradedPackage()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [new Pkg { Id = "Contoso.Lib", VersionRange = VersionRange.Parse("2.0.0") }], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(
            testData,
            projectPath,
            "Contoso.Dep",
            "1.2.0",
            new PackageVersionLookupResult(null, NuGetVersion.Parse("1.2.0")));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Error);
        previewDgSpecs.Should().HaveCount(1);
        testData.LoggerMock.Verify(x => x.LogMinimal(
            string.Format(Strings.PackageUpdate_DowngradedPackagesAwaitingCooldown, "Contoso.Dep"),
            It.IsAny<ConsoleColor>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.IsAny<PackageSpec>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.IsAny<PackageUpdateCommandRunner.PackageToUpdate>(),
            It.IsAny<ILogger>()),
            Times.Never);
    }

    /// <summary>
    /// With <c>--update-dependencies</c> and <c>--vulnerable</c>, the lookup of the version that a downgraded package is
    /// updated to excludes the versions with known vulnerabilities, and the package is updated to the version found.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_Vulnerable_ExcludesVulnerableVersionsOfDowngradedPackage()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { Vulnerable = true, UpdateDependencies = true } };
        testData.IoMock.Setup(x => x.GetProjectAssetsFileAsync(
            It.IsAny<DependencyGraphSpec>(),
            projectPath,
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LockFile { Version = 3, PackageSpec = project });

        var knownVulnerabilities = new List<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>
        {
            new Dictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Contoso.Dep"] = [new PackageVulnerabilityInfo(new Uri("https://cve.test/1"), PackageVulnerabilitySeverity.High, VersionRange.Parse("[1.2.0]"))],
            },
        };
        testData.IoMock.Setup(x => x.GetKnownVulnerabilitiesAsync(It.IsAny<ILogger>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(knownVulnerabilities);

        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(
            testData,
            projectPath,
            "Contoso.Dep",
            "1.2.0",
            new PackageVersionLookupResult(NuGetVersion.Parse("1.3.0"), null));

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Success);
        previewDgSpecs.Should().HaveCount(2);
        testData.IoMock.Verify(x => x.GetLowestVersionAsync(
            "Contoso.Dep",
            NuGetVersion.Parse("1.2.0"),
            false,
            It.IsAny<IReadOnlyList<string>?>(),
            knownVulnerabilities,
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.NewVersion.ToString() == "[1.3.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
    }

    /// <summary>
    /// With <c>--update-dependencies</c> and no packages specified, the command doesn't look up the latest versions of the
    /// referenced packages. Only the package that the preview restore reports as downgraded is updated, to the version
    /// required by its dependents, while the other referenced packages keep their versions even when newer versions exist.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_NoPackagesSpecified_UpdatesOnlyDowngradedPackages()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };
        testData.IoMock.Setup(x => x.GetLatestVersionAsync(
            It.IsAny<string>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PackageVersionLookupResult(NuGetVersion.Parse("3.0.0"), null));
        List<DependencyGraphSpec> previewDgSpecs = SetupPreviewWithDowngrade(testData, projectPath, "Contoso.Dep", "1.2.0");

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Success);
        previewDgSpecs.Should().HaveCount(2);
        previewDgSpecs[0].GetProjectSpec(projectPath).TargetFrameworks.Single().Dependencies.Single(d => d.Name == "Contoso.Lib")
            .LibraryRange.VersionRange!.ToString().Should().Be("[1.0.0, )");
        testData.IoMock.Verify(x => x.GetLatestVersionAsync(
            It.IsAny<string>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()),
            Times.Never);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.NewVersion.ToString() == "[1.2.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.IsAny<PackageSpec>(),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Lib"),
            It.IsAny<ILogger>()),
            Times.Never);
        testData.LoggerMock.Verify(x => x.LogMinimal(
            string.Format(Strings.PackageUpdate_FinalSummary, 1, 1),
            It.IsAny<ConsoleColor>()),
            Times.Once);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, when the preview restore reports several downgraded packages, the versions they
    /// are updated to are looked up concurrently: the lookup for <c>Contoso.Dep</c> only completes once the lookup for
    /// <c>Contoso.Lib</c> has started. Both packages are updated to their required versions.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_SeveralDowngradedPackages_LooksUpVersionsConcurrently()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };

        var failedResult = new Mock<IPackageUpdateIO.RestoreResult>();
        failedResult.SetupGet(x => x.Success).Returns(false);
        failedResult.SetupGet(x => x.Downgrades).Returns(
        [
            new PackageDowngrade(projectPath, "net9.0", "Contoso.Dep", NuGetVersion.Parse("1.2.0")),
            new PackageDowngrade(projectPath, "net9.0", "Contoso.Lib", NuGetVersion.Parse("1.5.0")),
        ]);

        int previewCount = 0;
        testData.IoMock.Setup(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++previewCount == 1 ? failedResult.Object : Mock.Of<IPackageUpdateIO.RestoreResult>(r => r.Success));

        var libLookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        testData.IoMock.Setup(x => x.GetLowestVersionAsync(
            "Contoso.Dep",
            It.IsAny<NuGetVersion>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await libLookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return new PackageVersionLookupResult(NuGetVersion.Parse("1.2.0"), null);
            });
        testData.IoMock.Setup(x => x.GetLowestVersionAsync(
            "Contoso.Lib",
            It.IsAny<NuGetVersion>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                libLookupStarted.SetResult();
                return Task.FromResult(new PackageVersionLookupResult(NuGetVersion.Parse("1.5.0"), null));
            });

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Success);
        previewCount.Should().Be(2);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.NewVersion.ToString() == "[1.2.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Lib" && p.NewVersion.ToString() == "[1.5.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
    }

    /// <summary>
    /// With <c>--update-dependencies</c>, the version of a downgraded package is looked up as soon as the preview restore
    /// reports the downgrades of a project through the callback, before the whole preview restore completes: the first
    /// preview restore only completes once the lookup for <c>Contoso.Dep</c> has started. The package is updated to its
    /// required version.
    /// </summary>
    [Fact]
    public async Task UpdateDependencies_DowngradesReportedDuringPreview_LooksUpVersionBeforePreviewCompletes()
    {
        // Arrange
        string projectPath = Path.Combine(GetSolutionDirectory(), "App", "App.csproj");
        PackageSpec project = CreateProjectWithDependency(projectPath, centralPackageManagement: false, referenceDependency: true);

        DependencyGraphSpec dgSpec = new DependencyGraphSpec();
        dgSpec.AddProject(project);
        dgSpec.AddRestore(projectPath);

        TestData testData = InitTest(projectPath, [], dgSpec);
        testData = testData with { CommandArgs = testData.CommandArgs with { UpdateDependencies = true } };

        PackageDowngrade[] downgrades = [new PackageDowngrade(projectPath, "net9.0", "Contoso.Dep", NuGetVersion.Parse("1.2.0"))];
        var failedResult = new Mock<IPackageUpdateIO.RestoreResult>();
        failedResult.SetupGet(x => x.Success).Returns(false);
        failedResult.SetupGet(x => x.Downgrades).Returns(downgrades);

        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int previewCount = 0;
        testData.IoMock.Setup(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()))
            .Returns(async (DependencyGraphSpec _, ILogger _, Action<IReadOnlyList<PackageDowngrade>>? downgradesFound, CancellationToken _) =>
            {
                if (++previewCount > 1)
                {
                    return Mock.Of<IPackageUpdateIO.RestoreResult>(r => r.Success);
                }

                downgradesFound.Should().NotBeNull();
                downgradesFound!(downgrades);
                await lookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return failedResult.Object;
            });

        testData.IoMock.Setup(x => x.GetLowestVersionAsync(
            "Contoso.Dep",
            It.IsAny<NuGetVersion>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                lookupStarted.TrySetResult();
                return Task.FromResult(new PackageVersionLookupResult(NuGetVersion.Parse("1.2.0"), null));
            });

        // Act
        int exitCode = await RunCommand(testData, CancellationToken.None);

        // Assert
        exitCode.Should().Be(PackageUpdateCommandRunner.ExitCodes.Success);
        previewCount.Should().Be(2);
        testData.IoMock.Verify(x => x.GetLowestVersionAsync(
            "Contoso.Dep",
            It.IsAny<NuGetVersion>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()),
            Times.Once);
        testData.UpdatesMock.Verify(x => x.UpdatePackageReference(
            It.Is<PackageSpec>(p => p.FilePath == projectPath),
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<List<string>>(),
            It.Is<PackageUpdateCommandRunner.PackageToUpdate>(p => p.Id == "Contoso.Dep" && p.NewVersion.ToString() == "[1.2.0, )"),
            It.IsAny<ILogger>()),
            Times.Once);
    }

    /// <summary>
    /// Creates a project that references <c>Contoso.Lib</c> 1.0.0, and either references <c>Contoso.Dep</c> 1.0.0, or with
    /// central package management, only pins it transitively.
    /// </summary>
    private static PackageSpec CreateProjectWithDependency(string projectPath, bool centralPackageManagement, bool referenceDependency)
    {
        return new TestPackageSpecFactory(projectPath, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithProperty("RestoreProjectStyle", "PackageReference");

            if (centralPackageManagement)
            {
                builder.WithProperty("_CentralPackageVersionsEnabled", "true")
                       .WithProperty("CentralPackageTransitivePinningEnabled", "true")
                       .WithItem("PackageVersion", "Contoso.Lib", [new("Version", "1.0.0")])
                       .WithItem("PackageVersion", "Contoso.Dep", [new("Version", "1.0.0")])
                       .WithItem("PackageReference", "Contoso.Lib", []);

                if (referenceDependency)
                {
                    builder.WithItem("PackageReference", "Contoso.Dep", []);
                }
            }
            else
            {
                builder.WithItem("PackageReference", "Contoso.Lib", [new("Version", "1.0.0")]);

                if (referenceDependency)
                {
                    builder.WithItem("PackageReference", "Contoso.Dep", [new("Version", "1.0.0")]);
                }
            }
        }).Build();
    }

    /// <summary>
    /// Sets up the preview restore to fail with a downgrade of <paramref name="packageId"/> in the project at
    /// <paramref name="projectPath"/> the first time, and to succeed afterwards. The lookup of the lowest allowed version
    /// of the package returns <paramref name="lowestVersionLookup"/>, or by default, the required version.
    /// </summary>
    /// <returns>The dependency graph specs passed to the preview restores.</returns>
    private static List<DependencyGraphSpec> SetupPreviewWithDowngrade(
        TestData testData,
        string projectPath,
        string packageId,
        string requiredVersion,
        PackageVersionLookupResult? lowestVersionLookup = null)
    {
        var failedResult = new Mock<IPackageUpdateIO.RestoreResult>();
        failedResult.SetupGet(x => x.Success).Returns(false);
        failedResult.SetupGet(x => x.Downgrades).Returns([new PackageDowngrade(projectPath, "net9.0", packageId, NuGetVersion.Parse(requiredVersion))]);

        testData.IoMock.Setup(x => x.GetLowestVersionAsync(
            packageId,
            It.IsAny<NuGetVersion>(),
            It.IsAny<bool>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?>(),
            It.IsAny<ILogger>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(lowestVersionLookup ?? new PackageVersionLookupResult(NuGetVersion.Parse(requiredVersion), null));

        var previewDgSpecs = new List<DependencyGraphSpec>();
        testData.IoMock.Setup(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()))
            .Callback<DependencyGraphSpec, ILogger, Action<IReadOnlyList<PackageDowngrade>>?, CancellationToken>((dgSpec, _, _, _) => previewDgSpecs.Add(dgSpec))
            .ReturnsAsync(() => previewDgSpecs.Count == 1 ? failedResult.Object : Mock.Of<IPackageUpdateIO.RestoreResult>(r => r.Success));

        return previewDgSpecs;
    }

    private static string GetCentralPackageVersion(DependencyGraphSpec dgSpec, string projectPath, string packageId)
        => dgSpec.GetProjectSpec(projectPath).TargetFrameworks.Single().CentralPackageVersions[packageId].VersionRange.ToString();

    private static PackageSpec CreateCentralPackageManagementProject(
        string projectPath,
        string packageVersion,
        bool referencePackage,
        string? projectReference = null,
        string? versionOverride = null)
    {
        return new TestPackageSpecFactory(projectPath, builder =>
        {
            builder.WithProperty("TargetFramework", "net9.0")
                   .WithProperty("RestoreProjectStyle", "PackageReference")
                   .WithProperty("_CentralPackageVersionsEnabled", "true")
                   .WithProperty("CentralPackageTransitivePinningEnabled", "true")
                   .WithItem("PackageVersion", "Contoso.Lib", [new("Version", packageVersion)]);

            if (referencePackage)
            {
                builder.WithItem("PackageReference", "Contoso.Lib", versionOverride is null ? [] : [new("VersionOverride", versionOverride)]);
            }

            if (projectReference is not null)
            {
                builder.WithItem("ProjectReference", projectReference, []);
            }
        }).Build();
    }

    private static void CapturePreviewDgSpec(TestData testData)
    {
        testData.IoMock.Setup(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()))
            .Callback<DependencyGraphSpec, ILogger, Action<IReadOnlyList<PackageDowngrade>>?, CancellationToken>((dgSpec, _, _, _) => testData.PreviewDgSpec = dgSpec)
            .ReturnsAsync(Mock.Of<IPackageUpdateIO.RestoreResult>(r => r.Success));
    }

    private static string GetCentralPackageVersion(DependencyGraphSpec dgSpec, string projectPath)
        => dgSpec.GetProjectSpec(projectPath).TargetFrameworks.Single().CentralPackageVersions["Contoso.Lib"].VersionRange.ToString();
    private TestData InitTest(
        string updateTarget,
        IReadOnlyList<Pkg> packagesToUpdate,
        DependencyGraphSpec dgSpec,
        bool restoreSuccessful = true,
        bool disablePackageSourceMapping = true,
        Dictionary<string, string>? latestPackageVersions = null)
    {
        var commandArgs = new PackageUpdateArgs
        {
            Project = updateTarget,
            Packages = packagesToUpdate,
            Interactive = false,
            LogLevel = LogLevel.Information,
            Vulnerable = false,
        };

        var loggerMock = new Mock<ILoggerWithColor>();
        ILoggerWithColor logger = loggerMock.Object;

        var restoreResultMock = new Mock<IPackageUpdateIO.RestoreResult>();
        restoreResultMock.SetupGet(x => x.Success).Returns(restoreSuccessful);
        var restoreResult = restoreResultMock.Object;

        var ioMock = new Mock<IPackageUpdateIO>();

        ioMock.Setup(x => x.GetDependencyGraphSpec(commandArgs.Project)).Returns(dgSpec);

        ioMock.Setup(x => x.PreviewUpdatePackageReferenceAsync(
            It.IsAny<DependencyGraphSpec>(),
            It.IsAny<ILogger>(),
            It.IsAny<Action<IReadOnlyList<PackageDowngrade>>?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(restoreResult);
        ioMock.Setup(x => x.CommitAsync(
            It.IsAny<IPackageUpdateIO.RestoreResult>(),
            It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        if (disablePackageSourceMapping)
        {
            var noMappings = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            var packageSourceMapping = new PackageSourceMapping(noMappings);
            ioMock.Setup(x => x.GetPackageSourceMapping()).Returns(packageSourceMapping);
        }

        if (latestPackageVersions is not null)
        {
            ioMock.Setup(x => x.GetLatestVersionAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<ILogger>(),
                It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, bool prerelease, IReadOnlyList<string> sources, ILogger logger, CancellationToken ct) =>
                {
                    if (latestPackageVersions.TryGetValue(id, out var versionString))
                    {
                        var version = NuGetVersion.Parse(versionString);
                        return new PackageVersionLookupResult(version, null);
                    }
                    return default;
                });
        }

        var testData = new TestData
        {
            CommandArgs = commandArgs,
            IoMock = ioMock,
            UpdatesMock = PackageUpdateRecorder.Setup(ioMock),
            LoggerMock = loggerMock
        };
        return testData;
    }

    private Task<int> RunCommand(TestData testData, CancellationToken cancellationToken)
    {
        return PackageUpdateCommandRunner.Run(
            testData.CommandArgs,
            testData.LoggerMock.Object,
            testData.IoMock.Object,
            cancellationToken);
    }

    record TestData
    {
        public required PackageUpdateArgs CommandArgs { get; init; }
        public required Mock<IPackageUpdateIO> IoMock { get; init; }
        public required Mock<IPackageUpdateRecorder> UpdatesMock { get; init; }
        public required Mock<ILoggerWithColor> LoggerMock { get; init; }
        public DependencyGraphSpec? PreviewDgSpec { get; set; }
    }
}
