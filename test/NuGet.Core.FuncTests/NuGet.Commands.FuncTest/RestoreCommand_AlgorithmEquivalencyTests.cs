// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NuGet.Commands.Test;
using NuGet.Common;
using NuGet.LibraryModel;
using NuGet.Packaging;
using NuGet.ProjectModel;
using NuGet.Test.Utility;
using NuGet.Versioning;
using Xunit;

namespace NuGet.Commands.FuncTest
{
    public partial class RestoreCommandTests
    {
        // A -> - X - B/PrivateAssets=All -> C
        //        X -> D -> E-> B -> C
        // X, D & E
        [Fact]
        public async Task RestoreCommand_HigherLevelSuppressionsWin_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // Setup project
            var A = ProjectTestHelpers.GetPackageSpec("A", pathContext.SolutionRoot, framework: "net5.0");
            var X = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net5.0");
            var B = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net5.0");
            var C = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net5.0");
            var D = ProjectTestHelpers.GetPackageSpec("D", pathContext.SolutionRoot, framework: "net5.0");
            var E = ProjectTestHelpers.GetPackageSpec("E", pathContext.SolutionRoot, framework: "net5.0");

            X = X.WithTestProjectReference(B, LibraryIncludeFlags.All);
            X = X.WithTestProjectReference(D);
            D = D.WithTestProjectReference(E);
            E = E.WithTestProjectReference(B);
            B = B.WithTestProjectReference(C);
            A = A.WithTestProjectReference(X);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, A, X, B, C, D, E);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("D");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("E");
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("X");
        }

        // LightGbm (project) -> Microsoft.ML.LightGbm -> LightGBM 2.0.0 (package)
        // This should result in an error with the cycle
        [Fact]
        public async Task RestoreCommand_WithCycleContainingProject_FailsAndLogsMessage()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("Microsoft.ML.LightGbm", "4.0.1")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("LightGBM", "3.3.5"),
                    ]
                });

            PackageSpec projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "LightGbm",
                pathContext.SolutionRoot,
                @"
                {
                    ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""Microsoft.ML.LightGbm"": ""4.0.1""
                        }
                    }
                    }
                }");

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec);

            // Additional assert
            result.Success.Should().BeFalse();

            result.LogMessages.Should().HaveCount(1);

            IAssetsLogMessage logMessage = result.LogMessages.Single();
            logMessage.Code.Should().Be(NuGetLogCode.NU1108);
            logMessage.Message.Should().Contain("LightGbm -> Microsoft.ML.LightGbm 4.0.1 -> LightGBM (>= 3.3.5)");

            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("Microsoft.ML.LightGbm");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("4.0.1"));
        }

        // Project 1 -> a 1.0.0 -> b 1.0.0
        //           -> b 2.0.0
        // Does not install b 1.0.0 since it is eclipsed by a direct package reference
        [Fact]
        public async Task RestoreCommand_WithDirectDependency_DoesNotDownloadOtherVersions()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "1.0.0"),
                    ]
                },
                new SimpleTestPackageContext("b", "2.0.0"));

            var project1spec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "Project1",
                pathContext.SolutionRoot,
                @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": ""1.0.0"",
                                ""b"": ""2.0.0""
                        }
                    }
                  }
                }");

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1spec);

            // Additional assert
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));

            result.RestoreGraphs.Should().HaveCount(1);
            result.RestoreGraphs.First().Install.Should().HaveCount(2);

            string.Join(" ", result.RestoreGraphs.First().Install.Select(i => $"{i.Library.Name}/{i.Library.Version}").OrderBy(i => i)).Should().Be("a/1.0.0 b/2.0.0");
        }

        // Project 1 -> X 1.0 -> B 2.0 -> E 1.0
        //           -> C 2.0 -> D 1.0 -> B 3.0
        // Expected: X 1.0, B 3.0, C 2.0, D 1.0
        [Fact]
        public async Task RestoreCommand_WithNewPackageEvictedByVersionBump()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("e", "1.0"),
                        ]
                    },
                ]
            };

            var packageC = new SimpleTestPackageContext("c", "2.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("d", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "3.0.0")
                            {
                                Dependencies =
                                [
                                    /*new SimpleTestPackageContext("e", "1.0.0")*/
                                ]
                            },
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageC);

            var projectSpec = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"":  ""1.0.0"",
                                ""c"": ""2.0.0""
                        }
                    }
                  }
                }";
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, projectSpec));

            // Assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().HaveCount(0);

            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("3.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("2.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("d");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> Project 2 -> a (null)
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestoreCommand_WithNullPackageVersion_AndRaisesErrorForOneProjectAndNotTheOther(bool isCPMEnabled)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA);

            var project2spec = ProjectTestHelpers.GetPackageSpec("Project2",
                pathContext.SolutionRoot,
                framework: "net472");

            project2spec.TargetFrameworks[0] = new TargetFrameworkInformation(project2spec.TargetFrameworks[0])
            {
                Dependencies = [
                    new LibraryDependency(new LibraryRange(
                        "a",
                        versionRange: isCPMEnabled ? null : VersionRange.All,
                        LibraryDependencyTarget.PackageProjectExternal))
                    ]
            };

            var project1spec = ProjectTestHelpers.GetPackageSpec("Project1",
                pathContext.SolutionRoot,
                framework: "net472")
                .WithTestProjectReference(project2spec);

            project1spec.RestoreMetadata.CentralPackageVersionsEnabled = isCPMEnabled;
            project2spec.RestoreMetadata.CentralPackageVersionsEnabled = isCPMEnabled;

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1spec, project2spec);

            if (isCPMEnabled)
            {
                // Additional assert
                result.Success.Should().BeTrue();
                result.LogMessages.Should().BeEmpty();

                result.LockFile.Targets.Should().HaveCount(1);
                result.LockFile.Targets[0].Libraries.Should().HaveCount(1);
                result.LockFile.Targets[0].Libraries[0].Name.Should().Be("Project2");
                result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            }
            else
            {
                result.Success.Should().BeTrue();
                result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1602]);

                result.LockFile.Targets.Should().HaveCount(1);
                result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
                result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
                result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

                result.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project2");
                result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            }
        }

        // Project 1 -> a 1.0.0 -> b 1.0.0
        //                      -> c 1.0.0 -> b 2.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngrade_RespectsDowngrade_AndRaisesWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "2.0.0")
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA);

            var project1spec = ProjectTestHelpers.GetPackageSpec("Project1",
                pathContext.SolutionRoot,
                framework: "net472",
                dependencyName: "a");

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1spec);

            // Additional assert
            result.Success.Should().BeTrue();
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1605]);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> a 1.0.0 -> b 1.0.0
        //                      -> c 1.0.0 -> -> d 1.0.0 -> b 2.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeAndDepthDifferenceMoreThanOne_RespectsDowngrade_AndRaisesWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("d", "1.0.0")
                            {
                                Dependencies =
                                [
                                    new SimpleTestPackageContext("b", "2.0.0"),
                                ]
                            },
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA);

            var project1spec = ProjectTestHelpers.GetPackageSpec("Project1",
                pathContext.SolutionRoot,
                framework: "net472",
                dependencyName: "a");

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1spec);

            // Additional assert
            result.Success.Should().BeTrue();
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1605]);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("d");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> a 1.0.0 -> b 1.0.0
        //                      -> c 1.0.0 -> b 2.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeAndMissingVersion_RespectsDowngrade_AndRaisesWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var packageB100 = new SimpleTestPackageContext("b", "1.0.0");
            var packageB200 = new SimpleTestPackageContext("b", "2.0.0");
            var packageC = new SimpleTestPackageContext("c", "1.0.0")
            {
                Dependencies =
                [
                    packageB200,
                ]
            };

            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    packageB100,
                    packageC,
                ]
            };

            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                packageA,
                packageB200,
                packageC);

            var project1spec = ProjectTestHelpers.GetPackageSpec("Project1",
                pathContext.SolutionRoot,
                framework: "net472",
                dependencyName: "a");

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1spec);

            // Additional assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().HaveCount(1);
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1603]);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> a 1.0.0 -> b 1.0.0
        //                  c 1.0.0 -> b 3.0.0
        //       d 1.0.0 -> b 2.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeAndTransitivePinning_ElevatesTransitiveToDirect_AndDoesNotRaiseWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "3.0.0")
                        ]
                    },
                ]
            };

            var packageD = new SimpleTestPackageContext("d", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageD);

            var projectSpec = @"
                {
                  ""restore"": {
                    ""centralPackageVersionsManagementEnabled"": true,
                    ""CentralPackageTransitivePinningEnabled"": true,
                  },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""d"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[1.0.0,)"",
                            ""c"": ""[1.0.0,)"",
                        }
                    }
                  }
                }";

            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, projectSpec));

            // Assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("3.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("d");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> f 1.0.0 -> a 1.0.0 -> b 1.0.0
        //                                 -> c 1.0.0 -> b 2.0.0
        // Centrally managed versions f & a, f 1.0.0 and a 1.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeAndTransitivePinning_RespectsDowngrade_AndRaisesWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageF = new SimpleTestPackageContext("f", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("a", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("c", "1.0.0")
                            {
                                Dependencies =
                                [
                                    new SimpleTestPackageContext("b", "2.0.0"),
                                ]
                            },
                            new SimpleTestPackageContext("b", "1.0.0"),
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageF);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""f"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[1.0.0,)"",
                            ""f"": ""[1.0.0,)"",
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec);

            result.Success.Should().BeTrue();
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1605]);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("f");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> f 1.0.0 -> a 1.0.0 -> b 1.0.0
        //                                 -> c 1.0.0 -> b 2.0.0
        // Centrally managed versions f & a, b, f 1.0.0, a 2.0.0 and b 1.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeAndTransitivePinningToDowngradedVersion_Fails()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageF = new SimpleTestPackageContext("f", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("a", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "1.0.0"),
                            new SimpleTestPackageContext("c", "1.0.0")
                            {
                                Dependencies =
                                [
                                    new SimpleTestPackageContext("b", "2.0.0")
                                ]
                            },
                        ]
                    },
                ]
            };

            var packageA200 = new SimpleTestPackageContext("a", "2.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "2.0.0"),
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageF,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""f"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""f"": ""[1.0.0,)"",
                            ""b"": ""[1.0.0,)"",
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);

            // Act & Assert
            (RestoreResult result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec);

            result.Success.Should().BeFalse();
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1109]);

            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("f");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> f 1.0.0 -> a 1.0.0 -> b 1.0.0
        //                                 -> c 1.0.0 -> b 2.0.0
        // Centrally managed versions f & a, f 1.0.0 and a 2.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeAndTransitivePinningToHigherVersion_RespectsDowngrade_AndRaisesWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageF = new SimpleTestPackageContext("f", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("a", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "1.0.0"),
                            new SimpleTestPackageContext("c", "1.0.0")
                            {
                                Dependencies =
                                [
                                    new SimpleTestPackageContext("b", "2.0.0"),
                                ]
                            },
                        ]
                    },
                ]
            };

            var packageA200 = new SimpleTestPackageContext("a", "2.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "2.0.0"),
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageF,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""f"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""f"": ""[1.0.0,)"",
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec);

            result.Success.Should().BeTrue();
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1605]);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("f");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> d 1.0.0 -> b 1.0.0
        // Project 1 -> a 1.0.0 -> b 1.0.0
        //                      -> c 1.0.0 -> b 2.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeWithMultipleAncestors_RespectsDowngrade_AndRaisesWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "2.0.0"),
                        ]
                    },
                ]
            };

            var packageD = new SimpleTestPackageContext("d", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageD);

            var projectSpec = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""d"": ""1.0.0"",
                                ""a"":  ""1.0.0""
                        }
                    }
                  }
                }";

            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, projectSpec));

            // Assert
            result.Success.Should().BeTrue();
            result.LogMessages.Select(e => e.Code).Should().BeEquivalentTo([NuGetLogCode.NU1605]);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("d");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> d 1.0.0 -> e 1.0.0 -> b 3.0.0
        // Project 1 -> a 1.0.0 -> b 1.0.0
        //                      -> c 1.0.0 -> b 3.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeWithMultipleAncestorsAndCousin_CousinDependencyWins()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "3.0.0")
                        ]
                    },
                ]
            };

            var packageD = new SimpleTestPackageContext("d", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("e", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "3.0.0"),
                        ]
                    }
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageD);

            var projectSpec = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"":  ""1.0.0"",
                                ""d"": ""1.0.0""
                        }
                    }
                  }
                }";

            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, projectSpec));

            // Assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(5);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("3.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("d");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[4].Name.Should().Be("e");
            result.LockFile.Targets[0].Libraries[4].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project 1 -> d 1.0.0 -> b 2.0.0
        // Project 1 -> a 1.0.0 -> b 1.0.0
        //                      -> c 1.0.0 -> b 3.0.0
        [Fact]
        public async Task RestoreCommand_WithPackageDrivenDowngradeWithMultipleAncestorsAndCousin_RespectsDowngrade_AndDoesNotRaiseWarning()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                    new SimpleTestPackageContext("c", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("b", "3.0.0")
                        ]
                    },
                ]
            };

            var packageD = new SimpleTestPackageContext("d", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageD);

            var projectSpec = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""d"": ""1.0.0"",
                                ""a"": ""1.0.0""
                        }
                    }
                  }
                }";

            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, projectSpec));

            // Assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("d");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        [Fact]
        public async Task RestoreCommand_WithPackageWithAMissingDependencyVersion_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", null),
                    ],
                },
                new SimpleTestPackageContext("b", "2.0.0"));

            // Setup project
            var spec1 = @"
                {
                  ""runtimes"": {
                        ""win"": {}
                  },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            },
                            ""b"": {
                                ""version"": ""[2.0.0,)"",
                                ""target"": ""Package"",
                            }
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
        }

        // P1 -> P2 -> B 2.*-preview.*
        // P1 -> A -> B 2.0.0-preview.1
        [Theory]
        [InlineData("*-rc.*")]
        [InlineData("2.*-preview.*")]
        [InlineData("2.0.*-preview.*")]
        [InlineData("2.0.0.*-preview.*")]
        public async Task RestoreCommand_WithPrereleaseTransitiveVersion_VerifiesEquivalency(string floatingVersion)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var versionRange = VersionRange.Parse(floatingVersion);

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "2.0.0-preview.1"),
                    ],
                },
                new SimpleTestPackageContext("b", "2.0.0"));

            // Setup project
            var spec1 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            var spec2 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""b"": {
                                ""version"": """ + versionRange.ToString() + @""",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            var project2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, spec2);
            project1 = project1.WithTestProjectReference(project2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> A (VersionOverride) -> B
        // P1 -> P2 -> B (PrivateAssets) VersionOverride
        // P1 has 2.0.0 for both packages, P2 has 1.0.0 for both packages
        // Similar as RestoreCommand_WithVersionOverridePrivateAssetsAndTransitivePinningEnabled_VerifiesEquivalency, because of RestoreCommand_WithPrivateAssetsOfTransitivePackage_VerifiesEquivalency, the new algorithm is arguably more correct.
        [Fact]
        public async Task RestoreCommand_WithPrivateAssetsAndTransitivePinningEnabled_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                ]
            };
            var packageA200 = new SimpleTestPackageContext("a", "2.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""b"": ""[2.0.0,)""
                        }
                    }
                  }
                }";

            var project2 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                                ""b"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true,
                                    ""suppressParent"": ""All""
                                }
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[1.0.0,)"",
                            ""b"": ""[1.0.0,)""
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, project2);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> A 1.0.0 -> B 1.0.0
        // P1 -> P2 -> B (PrivateAssets) 1.0.0
        // P1 gets A and P2
        // P2 gets A & B
        [Fact]
        public async Task RestoreCommand_WithPrivateAssetsOfTransitivePackage_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA);

            var project1 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                        }
                    }
                  }
                }";

            var project2 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                },
                                ""b"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""suppressParent"": ""All""
                                }
                        },
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, project2);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project1 -> Project2 -> (PrivateAssets) X 1.0.0
        [Fact]
        public async Task RestoreCommand_WithProjectReferenceWithSuppressedDependencies_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpec("Project1", pathContext.SolutionRoot, framework: "net5.0");
            var projectSpec2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net5.0", dependencyName: "a");
            projectSpec2.TargetFrameworks[0] = new TargetFrameworkInformation(projectSpec2.TargetFrameworks[0])
            {
                Dependencies =
                [
                    new LibraryDependency(projectSpec2.TargetFrameworks[0].Dependencies[0])
                    {
                        SuppressParent = LibraryIncludeFlags.All
                    },
                ]
            };
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        [Fact]
        public async Task RestoreCommand_WithRuntimeSpecificPackage_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "1.0.0"),
                    ],
                    RuntimeJson = @"{
                  ""runtimes"": {
                    ""win"": {
                            ""a"": {
                                ""runtime.a"": ""1.0.0""
                            }
                          }
                        }
                  }"
                },
                new SimpleTestPackageContext("runtime.a", "1.0.0"));

            var spec1 = @"
                {
                  ""runtimes"": {
                        ""win"": {}
                  },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            }
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result.LockFile.Targets[1].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[1].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[1].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[1].Libraries[2].Name.Should().Be("runtime.a");
        }

        [Fact]
        public async Task RestoreCommand_WithRuntimeSpecificPackageAndALockFile_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "1.0.0"),
                    ],
                    RuntimeJson = @"{
                  ""runtimes"": {
                    ""win"": {
                            ""a"": {
                                ""runtime.a"": ""1.0.0""
                            }
                          }
                        }
                  }"
                },
                new SimpleTestPackageContext("runtime.a", "1.0.0"));

            var spec1 = @"
                {
                  ""runtimes"": {
                        ""win"": {}
                  },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            }
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            project1.RestoreMetadata.RestoreLockProperties = new RestoreLockProperties("true", null, false);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result.LockFile.Targets[1].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[1].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[1].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[1].Libraries[2].Name.Should().Be("runtime.a");

            await result.CommitAsync(NullLogger.Instance, CancellationToken.None);
            File.Delete(result.LockFilePath); // Ensure restore happens again.

            // Act & Assert
            (var resultWithLockFile, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1);
        }

        // Project1 -> (project) ProjectAndPackage 1.0.0 -> Project3 -> Project4 -> PackageB 2.0.0
        //          -> packageA 1.0.0 -> PackageB 1.0.0
        //                            -> ProjectAndPackage 2.0.0
        [Theory]
        [InlineData("3.0.0")]
        [InlineData("0.9.0")]
        public async Task RestoreCommand_WithSameIdProjectAndPackage_PrefersProject_AndVerifiesEquivalency(string projectAndPackageVersion)
        {
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("packageA", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("packageB", "1.0.0"),
                    new SimpleTestPackageContext("ProjectAndPackage", projectAndPackageVersion),
                ]
            };
            var packageB = new SimpleTestPackageContext("packageB", "2.0.0");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageB);

            var rootProject = @"
        {
          ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                        ""packageA"": {
                            ""version"": ""[1.0.0,)"",
                            ""target"": ""Package"",
                        },
                }
            }
          }
        }";

            var leafProject = @"
        {
          ""version"": ""4.0.0"",
          ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                        ""packageB"": {
                            ""version"": ""[2.0.0,)"",
                            ""target"": ""Package"",
                        },
                }
            }
          }
        }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, rootProject);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpec("ProjectAndPackage", framework: "net472");
            var projectSpec3 = ProjectTestHelpers.GetPackageSpec("Project3", framework: "net472");
            var projectSpec4 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project4", pathContext.SolutionRoot, leafProject);
            projectSpec3 = projectSpec3.WithTestProjectReference(projectSpec4);
            projectSpec2 = projectSpec2.WithTestProjectReference(projectSpec3);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2, projectSpec3, projectSpec4);
            result.LockFile.PackageSpec.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeFalse();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(5);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("packageA");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("packageB");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project3");
            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("Project4");
            result.LockFile.Targets[0].Libraries[4].Name.Should().Be("ProjectAndPackage");
            result.LockFile.Targets[0].Libraries[4].Type.Should().Be("project");
        }

        // Project1 -> Project2 -> X 3.0.0
        //          -> Project3 -> X 2.0.0 (project)
        // Project is chosen, despite package having higher version.
        [Fact]
        public async Task RestoreCommand_WithSameTransitiveProjectPackageId_ChoosesProject_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "3.0.0"));

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpec("Project1", pathContext.SolutionRoot, framework: "net5.0");
            var project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net5.0");
            var project3 = ProjectTestHelpers.GetPackageSpec("Project3", pathContext.SolutionRoot, framework: "net5.0", dependencyName: "a", dependencyVersion: "3.0.0");

            var projectA = ProjectTestHelpers.GetPackageSpec("a", pathContext.SolutionRoot, framework: "net5.0");
            projectA.Version = new NuGetVersion("2.0.0");

            project2 = project2.WithTestProjectReference(projectA);
            project1 = project1.WithTestProjectReference(project2);
            project1 = project1.WithTestProjectReference(project3);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2, project3, projectA);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[0].Type.Should().Be("project");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project3");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project1 -> Project2 -> X 1.0.0
        //          -> Project3 -> X 2.0.0 (project)
        // Project is chosen, cause higher.
        [Fact]
        public async Task RestoreCommand_WithSameTransitiveProjectPackageId_ChoosesProjectWithHigherVersion_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0"));

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpec("Project1", pathContext.SolutionRoot, framework: "net5.0");
            var project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net5.0");
            var project3 = ProjectTestHelpers.GetPackageSpec("Project3", pathContext.SolutionRoot, framework: "net5.0", dependencyName: "a");
            var projectA = ProjectTestHelpers.GetPackageSpec("a", pathContext.SolutionRoot, framework: "net5.0");
            projectA.Version = new NuGetVersion("2.0.0");

            project2 = project2.WithTestProjectReference(projectA);
            project1 = project1.WithTestProjectReference(project2);
            project1 = project1.WithTestProjectReference(project3);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2, project3, projectA);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[0].Type.Should().Be("project");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project3");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project1 -> Project2 -> a 1.0.0
        //          -> Project3 -> (PrivateAssets) a 2.0.0 (project)
        // This is an unintuitive scenario because we end up selecting a project that's actually suppressed, but the behavior is equivalent in both algorithms.
        [Fact]
        public async Task RestoreCommand_WithSameTransitiveProjectPackageId_SuppressedProject_ChoosesPackage_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0"));

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpec("Project1", pathContext.SolutionRoot, framework: "net5.0");
            var project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net5.0");
            var project3 = ProjectTestHelpers.GetPackageSpec("Project3", pathContext.SolutionRoot, framework: "net5.0", dependencyName: "a");

            var projectA = ProjectTestHelpers.GetPackageSpec("a", pathContext.SolutionRoot, framework: "net5.0");
            projectA.Version = new NuGetVersion("2.0.0");

            project2 = project2.WithTestProjectReference(projectA, LibraryIncludeFlags.All);
            project1 = project1.WithTestProjectReference(project2);
            project1 = project1.WithTestProjectReference(project3);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2, project3, projectA);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[0].Type.Should().Be("project");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project3");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project1 -> Project2 -> (PrivateAssets) Project3 -> X 1.0.0
        // Project1 expects Project2
        // Project2 expects Project3 and X
        // Project3 expects X
        [Fact]
        public async Task RestoreCommand_WithSuppressedProjectReferences_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA);

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpec("Project1", pathContext.SolutionRoot);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot);
            var projectSpec3 = ProjectTestHelpers.GetPackageSpec("Project3", pathContext.SolutionRoot, "net5.0", dependencyName: "a");
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);
            projectSpec2 = projectSpec2.WithTestProjectReference(projectSpec3, LibraryIncludeFlags.All); // With PrivateAssetsAll

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2, projectSpec3);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2, projectSpec3);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project3");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result3, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec3);
            result3.LockFile.Targets.Should().HaveCount(1);
            result3.LockFile.Targets[0].Libraries.Should().HaveCount(1);
            result3.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result3.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> A [1.0.0] -> B 1.0.0
        // P1 -> C 1.0.0 -> B 2.0.0
        [Fact]
        public async Task RestoreCommand_WithTransitiveExactVersionCausingVersionConflict_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var versionRange = VersionRange.Parse("2.0.0");

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "[1.0.0]"),
                    ],
                },
                new SimpleTestPackageContext("c", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "2.0.0"),
                    ],
                }
                );

            // Setup project
            var spec1 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""c"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            var spec2 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": """ + versionRange.ToString() + @""",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            var project2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, spec2);
            project1 = project1.WithTestProjectReference(project2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2);
            result.Success.Should().BeFalse();
        }

        // P1 -> P2 -> A [1.0.0] -> B 1.0.0
        // P1 -> C 1.0.0 -> B 2.0.0
        // P1 -> B 2.0.0
        [Fact]
        public async Task RestoreCommand_WithTransitiveExactVersionConflict_OverridenByDirectDependency_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var versionRange = VersionRange.Parse("2.0.0");

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "[1.0.0]"),
                    ],
                },
                new SimpleTestPackageContext("c", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "2.0.0"),
                    ],
                });

            // Setup project
            var spec1 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""c"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            },
                            ""c"": {
                                ""version"": ""[2.0.0,)"",
                                ""target"": ""Package"",
                            }
                        }
                    }
                  }
                }";

            var spec2 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": """ + versionRange.ToString() + @""",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            var project2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, spec2);
            project1 = project1.WithTestProjectReference(project2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2);
            result.Success.Should().BeFalse();
        }

        // Project1 -> A 1.0.*  -> C 1.0.0
        //             B 1.0.*  -> C 1.0.0
        //             Project2 -> C 1.0.*
        [Theory]
        [InlineData("*")]
        [InlineData("1.*")]
        [InlineData("1.0.*")]
        public async Task RestoreCommand_WithTransitiveFloatingVersion_ResolvesCorrectly(string floatingVersion)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var packageA = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("C", "1.0.0")
                ]
            };

            var packageB = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("C", "1.0.0")
                ]
            };

            var packageC101 = new SimpleTestPackageContext("C", "1.0.1");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageB,
                packageC101);

            var project2Spec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "Project2",
                pathContext.SolutionRoot,
                @"
                {
                  ""frameworks"": {
                    ""net472"": {
                      ""dependencies"": {
                        ""C"": """ + floatingVersion + @""",
                      }
                    }
                  }
                }");

            var project1Spec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "Project1",
                pathContext.SolutionRoot,
                @"
                {
                  ""frameworks"": {
                    ""net472"": {
                      ""dependencies"": {
                        ""A"": ""1.0.*"",
                        ""B"": ""1.0.*""
                      }
                    }
                  }
                }")
                .WithTestProjectReference(project2Spec);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1Spec, project2Spec);

            // Additional assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("A");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("B");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));

            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("C");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.1"));

            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> B *
        // P1 -> A -> B 1.0.0
        [Theory]
        [InlineData("*")]
        [InlineData("*-*")]
        [InlineData("*-rc.*")]
        [InlineData("2.*")]
        [InlineData("2.*-*")]
        [InlineData("2.0.*")]
        [InlineData("2.0.*-*")]
        public async Task RestoreCommand_WithTransitiveFloatingVersion_VerifiesEquivalency(string floatingVersion)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var versionRange = VersionRange.Parse(floatingVersion);

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("b", "1.0.0"),
                    ],
                },
                new SimpleTestPackageContext("b", "2.0.0"));

            // Setup project
            var spec1 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""a"": {
                                ""version"": ""[1.0.0,)"",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            var spec2 = @"
                {
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""b"": {
                                ""version"": """ + versionRange.ToString() + @""",
                                ""target"": ""Package"",
                            },
                        }
                    }
                  }
                }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            var project2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, spec2);
            project1 = project1.WithTestProjectReference(project2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> B 2.0.0-preview.*
        // P1 -> A -> B 2.0.0-preview.1
        [Fact]
        public async Task RestoreCommand_WithPrereleaseTransitiveVersionWithFullyMatchedReleaseLabel_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var versionRange = VersionRange.Parse("2.0.0-preview.*");

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies = [new SimpleTestPackageContext("b", "2.0.0-preview.1")],
                },
                new SimpleTestPackageContext("b", "2.0.0-preview.2")
                );

            // Setup project
            var spec1 = @"
        {
            ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                    ""a"": {
                        ""version"": ""[1.0.0,)"",
                        ""target"": ""Package"",
                    },
                }
            }
            }
        }";

            var spec2 = @"
        {
            ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                    ""b"": {
                        ""version"": """ + versionRange.ToString() + @""",
                        ""target"": ""Package"",
                    },
                }
            }
            }
        }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            var project2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, spec2);
            project1 = project1.WithTestProjectReference(project2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0-preview.2"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> P4 -> A 2.0.0-alpha*
        // P1 -> P3 -> A 2.0.0-alphabeta*
        [Fact]
        public async Task RestoreCommand_WithMultiplePrereleaseTransitiveVersionWithFullyMatchedReleaseLabel_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0"),
                new SimpleTestPackageContext("a", "2.0.0-alpha.1"),
                new SimpleTestPackageContext("a", "2.0.0-alpha.2"),
                new SimpleTestPackageContext("a", "2.0.0-alphabeta.1"),
                new SimpleTestPackageContext("a", "2.0.0-alphabeta.2"),
                new SimpleTestPackageContext("a", "2.0.0-alphagamma.2")
                );

            // Setup project
            var spec3 = @"
        {
            ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                    ""a"": {
                        ""version"": ""2.0.0-alpha*"",
                        ""target"": ""Package"",
                    },
                }
            }
            }
        }";

            var spec4 = @"
        {
            ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                    ""a"": {
                        ""version"": ""2.0.0-alphabeta*"",
                        ""target"": ""Package"",
                    },
                }
            }
            }
        }";
            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpec("Project1", pathContext.SolutionRoot, framework: "net472");
            var project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net472");
            var project3 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project3", pathContext.SolutionRoot, spec3);
            var project4 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project4", pathContext.SolutionRoot, spec4);
            project1 = project1.WithTestProjectReference(project2);
            project1 = project1.WithTestProjectReference(project3);
            project2 = project2.WithTestProjectReference(project4);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project3, project4, project2);
            result.Success.Should().BeTrue(string.Join(Environment.NewLine, result.LogMessages.Select(e => e.Message)));
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0-alphagamma.2"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project3");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("Project4");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> B 2.0.0-preview.*
        // P1 -> B 2.0.0-preview.2 
        [Fact]
        public async Task RestoreCommand_WithDirectVersionAndWithPrereleaseTransitiveVersion_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var versionRange = VersionRange.Parse("2.0.0-preview.*");

            await SimpleTestPackageUtility.CreatePackagesAsync(
                pathContext.PackageSource,
                new SimpleTestPackageContext("a", "1.0.0"),
                new SimpleTestPackageContext("b", "2.0.0-preview.1"),
                new SimpleTestPackageContext("b", "2.0.0-preview.2"),
                new SimpleTestPackageContext("b", "2.0.0-preview.3")
                );

            // Setup project
            var spec1 = @"
        {
            ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                    ""a"": {
                        ""version"": ""[1.0.0,)"",
                        ""target"": ""Package"",
                    },
                    ""b"": {
                        ""version"": ""[2.0.0-preview.2,)"",
                        ""target"": ""Package"",
                    },
                }
            }
            }
        }";

            var spec2 = @"
        {
            ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                    ""b"": {
                        ""version"": """ + versionRange.ToString() + @""",
                        ""target"": ""Package"",
                    },
                }
            }
            }
        }";

            // Setup project
            var project1 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, spec1);
            var project2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, spec2);
            project1 = project1.WithTestProjectReference(project2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project1, project2);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0-preview.2"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // Project1 -> Project3 -> (project) ProjectAndPackage 1.0.0 -> Project4 -> PackageB 2.0.0
        //          -> packageA 1.0.0 -> PackageB 1.0.0
        //                            -> ProjectAndPackage 2.0.0
        [Theory]
        [InlineData("3.0.0")]
        [InlineData("0.9.0")]
        public async Task RestoreCommand_WithTransitiveSameIdProjectAndPackage_PrefersProject_AndVerifiesEquivalency(string projectAndPackageVersion)
        {
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("packageA", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("packageB", "1.0.0"),
                    new SimpleTestPackageContext("ProjectAndPackage", projectAndPackageVersion),
                ]
            };
            var packageB = new SimpleTestPackageContext("packageB", "2.0.0");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageB);

            var rootProject = @"
        {
          ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                        ""packageA"": {
                            ""version"": ""[1.0.0,)"",
                            ""target"": ""Package"",
                        },
                }
            }
          }
        }";

            var leafProject = @"
        {
          ""version"": ""4.0.0"",
          ""frameworks"": {
            ""net472"": {
                ""dependencies"": {
                        ""packageB"": {
                            ""version"": ""[2.0.0,)"",
                            ""target"": ""Package"",
                        },
                }
            }
          }
        }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, rootProject);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpec("Project3", framework: "net472");
            var projectSpec3 = ProjectTestHelpers.GetPackageSpec("ProjectAndPackage", framework: "net472");
            var projectSpec4 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project4", pathContext.SolutionRoot, leafProject);
            projectSpec3 = projectSpec3.WithTestProjectReference(projectSpec4);
            projectSpec2 = projectSpec2.WithTestProjectReference(projectSpec3);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2, projectSpec3, projectSpec4);
            result.LockFile.PackageSpec.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeFalse();
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(5);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("packageA");
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("packageB");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project3");
            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("Project4");
            result.LockFile.Targets[0].Libraries[4].Name.Should().Be("ProjectAndPackage");
            result.LockFile.Targets[0].Libraries[4].Type.Should().Be("project");
        }

        // P1 -> P2 -> A (VersionOverride) -> B
        // P1 -> P2 -> B (VersionOverride)
        [Fact]
        public async Task RestoreCommand_WithVersionOverrideAndTransitivePinning_VerifiesEquivalency()
        {
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                ]
            };

            var packageA200 = new SimpleTestPackageContext("a", "2.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""b"": ""[2.0.0,)""
                        }
                    }
                  }
                }";

            var project2 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                },
                                ""b"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                }
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""b"": ""[2.0.0,)""
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, project2);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> A (VersionOverride) 1.0.0
        // P1 -> P2 -> B (VersionOverride) 1.0.0
        // P1 and P2 centrally manages A to 2.0.0-preview.1, but not B. No pinning means, only the version override versions are used.
        [Fact]
        public async Task RestoreCommand_WithVersionOverrideOfNotCentrallyManagedPackage_VerifiesEquivalency()
        {
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                ]
            };
            var packageA200 = new SimpleTestPackageContext("a", "2.0.0-preview.1")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0-preview.1"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""2.0.0-preview.1"",
                        }
                    }
                  }
                }";

            var project2 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                },
                                ""b"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                }
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""2.0.0-preview.1"",
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, project2);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> A (VersionOverride) 1.0.0
        // P1 -> P2 -> B (VersionOverride) 1.0.0
        // P1 and P2 centrally manages A to 2.0.0-preview.1, but not B.
        [Fact]
        public async Task RestoreCommand_WithVersionOverrideOfNotCentrallyManagedPackageAndTransitivePinning_VerifiesEquivalency()
        {
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("c", "1.0.0")
                        ]
                    },
                ]
            };
            var packageA200 = new SimpleTestPackageContext("a", "2.0.0-preview.1")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0-preview.1")
                    {
                        Dependencies =
                        [
                            new SimpleTestPackageContext("c", "2.0.0-preview.1")
                        ]
                    },
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""2.0.0-preview.1"",
                        }
                    }
                  }
                }";

            var project2 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                },
                                ""b"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                }
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""2.0.0-preview.1"",
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, project2);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(4);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0-preview.1"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0-preview.1"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("2.0.0-preview.1"));
            result.LockFile.Targets[0].Libraries[3].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[3].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[2].Name.Should().Be("c");
            result2.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P1 -> P2 -> A (VersionOverride) -> B
        // P1 -> P2 -> B (PrivateAssets) VersionOverride
        // Pinning is enabled for both P1 and P2, and P1s versions are higher than those of P2 (otherwise it'd be a downgrade error).
        // P1 gets P2, A & B in the old algorithm, but per RestoreCommand_WithPrivateAssetsOfTransitivePackage_VerifiesEquivalency, it likely shouldn't, since if you disable pinning, B is suppressed.
        // It's very likely that the old algorithm has a bug, likely a consequence of how the behavior was implemented to begin with.
        // Similar as RestoreCommand_WithPrivateAssetsAndTransitivePinningEnabled_VerifiesEquivalency, because of RestoreCommand_WithPrivateAssetsOfTransitivePackage_VerifiesEquivalency, the new algorithm is arguably more correct.
        [Fact]
        public async Task RestoreCommand_WithVersionOverridePrivateAssetsAndTransitivePinningEnabled_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            // Setup packages
            var packageA = new SimpleTestPackageContext("a", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "1.0.0"),
                ]
            };
            var packageA200 = new SimpleTestPackageContext("a", "2.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("b", "2.0.0"),
                ]
            };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageA200);

            var project1 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""b"": ""[2.0.0,)""
                        }
                    }
                  }
                }";

            var project2 = @"
                {
                    ""restore"": {
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": true,
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""a"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                },
                                ""b"": {
                                    ""version"": ""[1.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionOverride"": ""[1.0.0, )"",
                                    ""suppressParent"": ""All""
                                }
                        },
                        ""centralPackageVersions"": {
                            ""a"": ""[2.0.0,)"",
                            ""b"": ""[2.0.0,)""
                        }
                    }
                  }
                }";

            // Setup project
            var projectSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project1", pathContext.SolutionRoot, project1);
            var projectSpec2 = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project2", pathContext.SolutionRoot, project2);
            projectSpec = projectSpec.WithTestProjectReference(projectSpec2);

            // Act & Assert
            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec, projectSpec2);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(3);
            result.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LockFile.Targets[0].Libraries[2].Name.Should().Be("Project2");
            result.LockFile.Targets[0].Libraries[2].Version.Should().Be(new NuGetVersion("1.0.0"));

            (var result2, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, projectSpec2);
            result2.LockFile.Targets.Should().HaveCount(1);
            result2.LockFile.Targets[0].Libraries.Should().HaveCount(2);
            result2.LockFile.Targets[0].Libraries[0].Name.Should().Be("a");
            result2.LockFile.Targets[0].Libraries[0].Version.Should().Be(new NuGetVersion("1.0.0"));
            result2.LockFile.Targets[0].Libraries[1].Name.Should().Be("b");
            result2.LockFile.Targets[0].Libraries[1].Version.Should().Be(new NuGetVersion("1.0.0"));
        }

        // P -> A 1.0.0
        //      -> B (no version)
        // B is pinned to 1.0.0
        [Fact]
        public async Task RestoreCommand_WithTransitiveReferenceMissingVersion_VerifiesEquivalency()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();

            var P = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "P",
                pathContext.SolutionRoot,
                @"
{
  ""restore"": {
    ""centralPackageVersionsManagementEnabled"": true,
    ""CentralPackageTransitivePinningEnabled"": true,
  },
  ""frameworks"": {
    ""net472"": {
      ""centralPackageVersions"": {
            ""B"": ""[1.0.0,)"",
      }
    }
  }
}")
                .WithDependency(new LibraryDependency()
                {
                    LibraryRange = new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package),
                    VersionCentrallyManaged = true,
                });

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                new SimpleTestPackageContext("A", "1.0.0")
                {
                    Dependencies =
                    [
                        new SimpleTestPackageContext("B", "0.0.0"),
                    ]
                },
                new SimpleTestPackageContext("B", "1.0.0"));

            (var result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, P);
            result.LockFile.Targets.Should().HaveCount(1);
            result.LockFile.Targets[0].Libraries.Should().HaveCount(2);
        }

        // Project -> A -> D 1
        //         -> B -> D 1
        //              -> C -> D 2
        // https://github.com/NuGet/Home/issues/15151
        [Theory]
        [InlineData(false, false, 1)]
        [InlineData(false, true, 1)]
        [InlineData(true, false, 1)]
        [InlineData(true, true, 1)]
        [InlineData(false, false, 3)]
        [InlineData(false, true, 3)]
        [InlineData(true, false, 3)]
        [InlineData(true, true, 3)]
        public async Task ResolverRegression_SharedDependency_PreservesBothParents(
            bool reverseRoots, bool reverseChildren, int depth)
        {
            using var pathContext = new SimpleTestPathContext();
            var d1 = new SimpleTestPackageContext("D", "1.0.0");
            var d2 = new SimpleTestPackageContext("D", "2.0.0");
            var c = new SimpleTestPackageContext("C", "1.0.0") { Dependencies = [d2] };
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [d1] };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = reverseChildren ? [c, d1] : [d1, c]
            };
            var packages = new List<SimpleTestPackageContext> { a, b, c, d1, d2 };
            SimpleTestPackageContext tail = c;
            for (int level = 1; level < depth; level++)
            {
                var child = new SimpleTestPackageContext($"C{level}", "1.0.0") { Dependencies = [d2] };
                tail.Dependencies = [child];
                tail = child;
                packages.Add(child);
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, packages.ToArray());
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D")
                .Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D")
                .Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        public static IEnumerable<object[]> ResolverCycleRanges()
        {
            foreach (string version in new[] { "1.0.0", "2.0.0" })
            {
                foreach (string backEdge in new[] { "1.0.0", "[1.0.0]", "[1.0.0, 3.0.0)", "2.0.0" })
                {
                    yield return new object[] { version, backEdge };
                }
            }
        }

        // Project -> A -> B -> A (a different incoming range must not hide a cycle).
        // https://github.com/NuGet/Home/issues/15150
        [Theory]
        [MemberData(nameof(ResolverCycleRanges))]
        public async Task ResolverRegression_CycleWithDifferentRanges_ReportsNU1108(
            string version, string backEdge)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", version)
            {
                Dependencies = [new SimpleTestPackageContext("B", "1.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("A", backEdge)]
            };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0", dependencyName: "A", dependencyVersion: version);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Should().Contain(m => m.Code == NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Should().Contain(m => m.Code == NuGetLogCode.NU1108);
        }

        // Project -> A -> B -> C 2; centrally managed C 1 is either direct or transitively pinned.
        // https://github.com/NuGet/Home/issues/14737
        // https://github.com/NuGet/Home/issues/15110
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task ResolverRegression_CentralDowngrade_DistinguishesDirectReferenceFromPin(
            bool directReference, bool reverseRoots, bool deep)
        {
            using var pathContext = new SimpleTestPathContext();
            var c1 = new SimpleTestPackageContext("C", "1.0.0");
            var c2 = new SimpleTestPackageContext("C", "2.0.0");
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [c2] };
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = deep ? [b] : [c2] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, b, c1, c2);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            var centralVersions = new Dictionary<string, CentralPackageVersion>();
            foreach (string id in reverseRoots ? new[] { "C", "A" } : new[] { "A", "C" })
            {
                centralVersions.Add(id, new CentralPackageVersion(id, VersionRange.Parse("1.0.0")));
                if (id == "A" || directReference)
                {
                    project.WithDependency(new LibraryDependency(
                        new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package))
                    {
                        VersionCentrallyManaged = true
                    });
                }
            }
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = centralVersions
            };

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            NuGetLogCode expectedCode = directReference ? NuGetLogCode.NU1605 : NuGetLogCode.NU1109;
            legacy.LogMessages.Select(m => m.Code).Should().Equal(expectedCode);
            result.LogMessages.Select(m => m.Code).Should().Equal(expectedCode);
            result.LogMessages.Single().Level.Should().Be(directReference ? LogLevel.Warning : LogLevel.Error);
            result.Success.Should().Be(directReference);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Project -> D 2, A 2 -> C 2 -> D 2
        //         -> B 1 -> C [1,2), D [1,2), A [1,2)
        // https://github.com/NuGet/Home/issues/14675
        public static IEnumerable<object[]> ResolverConflictOrders()
        {
            foreach (string order in new[] { "D,A,B", "D,B,A", "A,D,B", "A,B,D", "B,D,A", "B,A,D" })
            {
                foreach (bool reverseChildren in new[] { false, true })
                {
                    foreach (string overrideKind in new[] { "None", "Direct", "Central" })
                    {
                        yield return new object[] { order, reverseChildren, overrideKind };
                    }
                }
            }
        }

        [Theory]
        [MemberData(nameof(ResolverConflictOrders))]
        public async Task ResolverRegression_ConflictingIncomingRange_IsNotSkipped(
            string rootOrder, bool reverseChildren, string overrideKind)
        {
            using var pathContext = new SimpleTestPathContext();
            var d = new SimpleTestPackageContext("D", "2.0.0");
            var c = new SimpleTestPackageContext("C", "2.0.0") { Dependencies = [d] };
            var a = new SimpleTestPackageContext("A", "2.0.0") { Dependencies = [c] };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies =
                [
                    new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)"),
                    new SimpleTestPackageContext("D", "[1.0.0, 2.0.0)"),
                    new SimpleTestPackageContext("A", "[1.0.0, 2.0.0)")
                ]
            };
            if (reverseChildren)
            {
                b.Dependencies.Reverse();
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b, c, d);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in rootOrder.Split(','))
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse(id == "B" ? "1.0.0" : "2.0.0"),
                        LibraryDependencyTarget.Package)));
            }
            if (overrideKind == "Direct")
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange("C", VersionRange.Parse("2.0.0"), LibraryDependencyTarget.Package)));
            }
            else if (overrideKind == "Central")
            {
                project.RestoreMetadata.CentralPackageVersionsEnabled = true;
                project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
                var centralVersions = new Dictionary<string, CentralPackageVersion>();
                foreach (string id in new[] { "A", "B", "C", "D" })
                {
                    centralVersions.Add(id, new CentralPackageVersion(id,
                        VersionRange.Parse(id == "B" ? "1.0.0" : "2.0.0")));
                }
                project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks[0])
                {
                    Dependencies =
                    [
                        .. project.TargetFrameworks[0].Dependencies.Select(d =>
                            new LibraryDependency(d) { VersionCentrallyManaged = true })
                    ],
                    CentralPackageVersions = centralVersions
                };
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            bool overridden = overrideKind != "None";
            legacy.Success.Should().Be(overridden);
            result.Success.Should().Be(overridden);
            result.LogMessages.Any(m => m.Code == NuGetLogCode.NU1107).Should().Be(!overridden);
            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
        }

        // Project -> A -> B [1,2); centrally pinned B 2 -> C 2.
        // Pinning outside an upper bound must warn, not discard B and its dependencies.
        // https://github.com/NuGet/Home/issues/14774
        [Theory]
        [InlineData("[1.0.0, 2.0.0)", true)]
        [InlineData("[1.0.0, 2.0.0]", false)]
        [InlineData("(,2.0.0)", true)]
        public async Task ResolverRegression_PinOutsideUpperBound_PreservesPinnedPackageAndChildren(
            string requestedRange, bool warning)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("B", requestedRange)]
            };
            var b1 = new SimpleTestPackageContext("B", "1.0.0");
            var c = new SimpleTestPackageContext("C", "2.0.0");
            var b2 = new SimpleTestPackageContext("B", "2.0.0") { Dependencies = [c] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, b1, b2, c);
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "Project", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": {
                        "A": { "version": "1.0.0", "target": "Package", "versionCentrallyManaged": true }
                      },
                      "centralPackageVersions": { "A": "1.0.0", "B": "2.0.0" }
                    }
                  }
                }
                """);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(
                warning ? new[] { NuGetLogCode.NU1608 } : []);
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}")
                .Should().BeEquivalentTo("A/1.0.0", "B/2.0.0", "C/2.0.0");
            // Legacy incorrectly reports NU1109 for an upper-only range.
            if (VersionRange.Parse(requestedRange).MinVersion != null)
            {
                RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);
                ValidateRestoreResults(result, legacy);
            }
        }

        // Root -> Intermediate -> B (project) -> C (PrivateAssets=All).
        //      -> A (package) -> B (package) -> C.
        // The central version for B must not promote the project's private C.
        // https://github.com/NuGet/Home/issues/14673
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PinnedPackageResolvedAsProject_PreservesPrivateAssets(bool publicPath)
        {
            using var pathContext = new SimpleTestPathContext();
            var c = new SimpleTestPackageContext("C", "1.0.0");
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [c] };
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [b] };
            if (publicPath)
            {
                a.Dependencies.Add(c);
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b, c);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": {
                        "A": { "version": "1.0.0", "target": "Package", "versionCentrallyManaged": true }
                      },
                      "centralPackageVersions": { "A": "1.0.0", "B": "1.0.0", "C": "1.0.0" }
                    }
                  }
                }
                """);
            PackageSpec projectB = ProjectTestHelpers.GetPackageSpec(
                "B", pathContext.SolutionRoot, framework: "net10.0");
            projectB.WithDependency(new LibraryDependency(
                new LibraryRange("C", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package))
            {
                SuppressParent = LibraryIncludeFlags.All
            });
            PackageSpec intermediate = ProjectTestHelpers.GetPackageSpec(
                "Intermediate", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(projectB);
            root = root.WithTestProjectReference(intermediate);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, intermediate, projectB);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Any(l => l.Name == "C").Should().Be(publicPath);
            result.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "B" && l.Type == "project");
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "B").Dependencies.Should().BeEmpty();

            RestoreResult definingProject = await RunResolverRegressionAsync(pathContext, useLegacy: false, projectB);
            definingProject.Success.Should().BeTrue();
            definingProject.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "C");
        }

        // Project -> A -> B; Project -> C -> B. B -> C closes a cycle across the shared paths.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_SharedPaths_DistinguishesCyclesFromDiamonds(bool reverseRoots, bool cycle)
        {
            using var pathContext = new SimpleTestPathContext();
            var b = new SimpleTestPackageContext("B", "1.0.0");
            if (cycle)
            {
                b.Dependencies.Add(new SimpleTestPackageContext("C", "1.0.0"));
            }
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [b] };
            var c = new SimpleTestPackageContext("C", "1.0.0") { Dependencies = [b] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b, c);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "C", "A" } : new[] { "A", "C" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().Be(!cycle);
            result.Success.Should().Be(!cycle);
            result.LogMessages.Any(m => m.Code == NuGetLogCode.NU1108).Should().Be(cycle);
            if (!cycle)
            {
                result.LogMessages.Should().BeEmpty();
                ValidateRestoreResults(result, legacy);
            }
        }

        // Project -> A -> C 2, B -> C [1,2) is a cousin conflict.
        // Project -> A -> C 2, A -> B -> C [1,2) is an intentional nearer override.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_UpperBoundConflict_RespectsNearerOverride(bool nearer, bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var c1 = new SimpleTestPackageContext("C", "1.0.0");
            var c2 = new SimpleTestPackageContext("C", "2.0.0");
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [c2] };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)")]
            };
            if (nearer)
            {
                a.Dependencies.Add(b);
                if (reverseRoots)
                {
                    a.Dependencies.Reverse();
                }
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b, c1, c2);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in nearer ? new[] { "A" } : reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            result.Success.Should().Be(nearer);
            result.LogMessages.Any(m => m.Code == NuGetLogCode.NU1107).Should().Be(!nearer);
            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
        }

        // Root -> A -> {C 2, X}, Root -> B -> X, X -> C [1,2).
        // X's path through A has a nearer C declaration, but the path through B still conflicts.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedPathConflict_IsNotMissed(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "2.0.0"), new SimpleTestPackageContext("X", "1.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("X", "1.0.0")]
            };
            var x = new SimpleTestPackageContext("X", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)")]
            };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                a,
                b,
                x,
                new SimpleTestPackageContext("C", "1.0.0"),
                new SimpleTestPackageContext("C", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Contain(NuGetLogCode.NU1107);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Contain(NuGetLogCode.NU1107);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
        }

        // Root -> A -> C 2, Root -> B -> {C 1, D}, D -> C [1,2).
        // B's nearer declaration of C overrides the range from D.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_MixedRangeNearerDeclaration_IsNotConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "2.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "1.0.0"), new SimpleTestPackageContext("D", "1.0.0")]
            };
            var d = new SimpleTestPackageContext("D", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)")]
            };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                a,
                b,
                d,
                new SimpleTestPackageContext("C", "1.0.0"),
                new SimpleTestPackageContext("C", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> {D 1, S}, Root -> B -> S, S -> D 2.
        // S must be expanded for B's path as well, where A's nearer D declaration does not override S's range.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedDependency_PreservesDistinctOverrideContexts(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("D", "1.0.0"), new SimpleTestPackageContext("S", "1.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("S", "1.0.0")]
            };
            var s = new SimpleTestPackageContext("S", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("D", "2.0.0")]
            };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                a,
                b,
                s,
                new SimpleTestPackageContext("D", "1.0.0"),
                new SimpleTestPackageContext("D", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(
                "Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 2
        //      -> P (project) -> B -> C [1,2)
        //                     -> C 1 (PrivateAssets=All)
        // P's private C is nearer to B's C than A's C, so B's range is overridden rather than a conflict.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_InheritedPrivateAssetsOverride_IsNotConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "2.0.0")] };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, b, new SimpleTestPackageContext("C", "1.0.0"), new SimpleTestPackageContext("C", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(new LibraryDependency(new LibraryRange("B", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            p.WithDependency(new LibraryDependency(new LibraryRange("C", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package))
            {
                SuppressParent = LibraryIncludeFlags.All
            });
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            LibraryDependency referenceA = new(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package));
            if (reverseRoots)
            {
                root = root.WithTestProjectReference(p);
                root.WithDependency(referenceA);
            }
            else
            {
                root.WithDependency(referenceA);
                root = root.WithTestProjectReference(p);
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> B -> A, Root -> B: Root's B is nearer than A's B, so A -> B is never walked.
        // Root -> X -> A -> B -> A, X -> B: X's B is nearer than A's B, so A -> B is never walked.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CycleEdgeOverriddenByNearerReference_IsNotCycle(bool nested)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [new SimpleTestPackageContext("B", "1.0.0")] };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("A", "1.0.0")] };
            var x = new SimpleTestPackageContext("X", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("A", "1.0.0"), new SimpleTestPackageContext("B", "1.0.0")]
            };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b, x);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in nested ? new[] { "X" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X <-> Y, A -> Y
        //      -> B -> C -> D -> X
        // A declares both X and Y, so the cycle is eclipsed on the shortest path through A,
        // but the longer path through B still walks X -> Y -> X.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CycleReachableOnlyThroughLongerPath_IsCycle(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("X", "1.0.0"), new SimpleTestPackageContext("Y", "1.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "1.0.0")] };
            var c = new SimpleTestPackageContext("C", "1.0.0") { Dependencies = [new SimpleTestPackageContext("D", "1.0.0")] };
            var d = new SimpleTestPackageContext("D", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "1.0.0")] };
            var x = new SimpleTestPackageContext("X", "1.0.0") { Dependencies = [new SimpleTestPackageContext("Y", "1.0.0")] };
            var y = new SimpleTestPackageContext("Y", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "1.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, a, b, c, d, x, y);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
        }

        // Root -> B 2 -> D 1 -> E 3
        //             -> E 1
        //      -> C 2 -> E 2
        // B declares E, which eclipses D's E 3 even though B's E 1 loses to its cousin E 2.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DependencyEclipsedByDeclarationOfLosingVersion_IsNotChosenOrDowngraded(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var b = new SimpleTestPackageContext("B", "2.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("D", "1.0.0"), new SimpleTestPackageContext("E", "1.0.0")]
            };
            var c = new SimpleTestPackageContext("C", "2.0.0") { Dependencies = [new SimpleTestPackageContext("E", "2.0.0")] };
            var d = new SimpleTestPackageContext("D", "1.0.0") { Dependencies = [new SimpleTestPackageContext("E", "3.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                b,
                c,
                d,
                new SimpleTestPackageContext("E", "1.0.0"),
                new SimpleTestPackageContext("E", "2.0.0"),
                new SimpleTestPackageContext("E", "3.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "C", "B" } : new[] { "B", "C" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("2.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "E").Version.Should().Be(new NuGetVersion("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "E").Version.Should().Be(new NuGetVersion("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> C 2
        //      -> X -> C 1
        //        X -> A -> C 3
        // X's C 1 is eclipsed by the root's C 2, so A's C 3 is downgraded by the root's C 2.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DowngradeBelowEclipsedDeclaration_ReportsDowngradeToFarthestDeclaration(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var x = new SimpleTestPackageContext("X", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "1.0.0"), new SimpleTestPackageContext("A", "1.0.0")]
            };
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "3.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                a,
                new SimpleTestPackageContext("C", "1.0.0"),
                new SimpleTestPackageContext("C", "2.0.0"),
                new SimpleTestPackageContext("C", "3.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach ((string id, string version) in reverseRoots ? new[] { ("X", "1.0.0"), ("C", "2.0.0") } : new[] { ("C", "2.0.0"), ("X", "1.0.0") })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse(version), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            legacy.LogMessages[0].Message.Should().Contain("C from 3.0.0 to 2.0.0");
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            result.LogMessages[0].Message.Should().Contain("C from 3.0.0 to 2.0.0");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> D 2 -> E [1,2)
        //      -> C 2 -> E 1 -> G 2
        //        C 2 -> G 1
        // Both ranges for E select E 1, and the path through D walks E's G 2 without C eclipsing it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SameVersionSelectedByDifferentRanges_WalksEveryPath(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var d = new SimpleTestPackageContext("D", "2.0.0") { Dependencies = [new SimpleTestPackageContext("E", "[1.0.0, 2.0.0)")] };
            var c = new SimpleTestPackageContext("C", "2.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("E", "1.0.0"), new SimpleTestPackageContext("G", "1.0.0")]
            };
            var e = new SimpleTestPackageContext("E", "1.0.0") { Dependencies = [new SimpleTestPackageContext("G", "2.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, d, c, e, new SimpleTestPackageContext("G", "1.0.0"), new SimpleTestPackageContext("G", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "C", "D" } : new[] { "D", "C" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("2.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "G").Version.Should().Be(new NuGetVersion("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "G").Version.Should().Be(new NuGetVersion("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B 2 -> D 1 -> B [1,2) (cycle)
        //                D 1 -> C 2 -> D [1,2) (cycle)
        // Every cycle is reported as an error, so D's range for B does not also produce NU1608 regardless of which cycle is found first.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_MultipleCycles_DoNotReportUpperBoundWarnings(bool reverseDependencies)
        {
            using var pathContext = new SimpleTestPathContext();
            var b = new SimpleTestPackageContext("B", "2.0.0") { Dependencies = [new SimpleTestPackageContext("D", "1.0.0")] };
            var bRange = new SimpleTestPackageContext("B", "[1.0.0, 2.0.0)");
            var c = new SimpleTestPackageContext("C", "2.0.0") { Dependencies = [new SimpleTestPackageContext("D", "[1.0.0, 2.0.0)")] };
            var d = new SimpleTestPackageContext("D", "1.0.0")
            {
                Dependencies = reverseDependencies ? [new SimpleTestPackageContext("C", "2.0.0"), bRange] : [bRange, new SimpleTestPackageContext("C", "2.0.0")]
            };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, b, c, d);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            project.WithDependency(new LibraryDependency(new LibraryRange("B", VersionRange.Parse("2.0.0"), LibraryDependencyTarget.Package)));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
        }

        // Root -> A -> D 1
        //        A -> S -> X -> D 2
        //      -> B -> E 1 -> S
        //      -> F -> G -> E 2
        // E 1 is evicted by E 2, so the path through E 1 to S must not be requeued and D 2 stays eclipsed by A's D 1.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathThroughEvictedItem_IsNotRequeued(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("D", "1.0.0"), new SimpleTestPackageContext("S", "1.0.0")]
            };
            var s = new SimpleTestPackageContext("S", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "1.0.0")] };
            var x = new SimpleTestPackageContext("X", "1.0.0") { Dependencies = [new SimpleTestPackageContext("D", "2.0.0")] };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("E", "1.0.0")] };
            var e1 = new SimpleTestPackageContext("E", "1.0.0") { Dependencies = [new SimpleTestPackageContext("S", "1.0.0")] };
            var f = new SimpleTestPackageContext("F", "1.0.0") { Dependencies = [new SimpleTestPackageContext("G", "1.0.0")] };
            var g = new SimpleTestPackageContext("G", "1.0.0") { Dependencies = [new SimpleTestPackageContext("E", "2.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                a,
                s,
                x,
                b,
                e1,
                f,
                g,
                new SimpleTestPackageContext("D", "1.0.0"),
                new SimpleTestPackageContext("D", "2.0.0"),
                new SimpleTestPackageContext("E", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "F", "B", "A" } : new[] { "A", "B", "F" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "D").Version.Should().Be(new NuGetVersion("1.0.0"));
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "E").Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "D").Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "E").Version.Should().Be(new NuGetVersion("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 1
        //        A -> E 1 -> X 2
        //      -> B -> C -> D -> E 1
        // A's X 1 eclipses E's X 2 only on the path through A; the longer path through B is found after X 2 was skipped, so X 2 must still be walked under it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathFoundAfterSkip_RequeuesSkippedItem(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("X", "1.0.0"), new SimpleTestPackageContext("E", "1.0.0")]
            };
            var e = new SimpleTestPackageContext("E", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "2.0.0")] };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "1.0.0")] };
            var c = new SimpleTestPackageContext("C", "1.0.0") { Dependencies = [new SimpleTestPackageContext("D", "1.0.0")] };
            var d = new SimpleTestPackageContext("D", "1.0.0") { Dependencies = [new SimpleTestPackageContext("E", "1.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, e, b, c, d, new SimpleTestPackageContext("X", "1.0.0"), new SimpleTestPackageContext("X", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "X").Version.Should().Be(new NuGetVersion("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "X").Version.Should().Be(new NuGetVersion("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> Z -> X
        //        Z -> I 2
        //      -> W -> X
        // X -> M1 -> P -> I 4
        //   M1 -> I 3
        // X -> M2 -> P
        // Z's I 2 eclipses I 4 only below Z, and M1's I 3 eclipses it only through M1, so the path W/X/M2/P must still be walked even though another copy of I 4 was queued under W through M1.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SkippedItemReachedThroughDifferentChildren_IsRequeuedForEachChild(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var z = new SimpleTestPackageContext("Z", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("X", "1.0.0"), new SimpleTestPackageContext("I", "2.0.0")]
            };
            var w = new SimpleTestPackageContext("W", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "1.0.0")] };
            var x = new SimpleTestPackageContext("X", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("M1", "1.0.0"), new SimpleTestPackageContext("M2", "1.0.0")]
            };
            var m1 = new SimpleTestPackageContext("M1", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("P", "1.0.0"), new SimpleTestPackageContext("I", "3.0.0")]
            };
            var m2 = new SimpleTestPackageContext("M2", "1.0.0") { Dependencies = [new SimpleTestPackageContext("P", "1.0.0")] };
            var p = new SimpleTestPackageContext("P", "1.0.0") { Dependencies = [new SimpleTestPackageContext("I", "4.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                z,
                w,
                x,
                m1,
                m2,
                p,
                new SimpleTestPackageContext("I", "2.0.0"),
                new SimpleTestPackageContext("I", "3.0.0"),
                new SimpleTestPackageContext("I", "4.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "W", "Z" } : new[] { "Z", "W" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "I").Version.Should().Be(new NuGetVersion("4.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "I").Version.Should().Be(new NuGetVersion("4.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B -> X 2 -> D 2
        //        B -> D 1
        //      -> A -> X 1
        //        A -> Y -> X 2
        // A's X 1 eclipses Y's X 2, so the path through A is not an alternate path for X 2 and D 2 stays downgraded by B's D 1.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_EclipsedPathToResolvedItem_IsNotUsedToRequeueChildren(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("X", "2.0.0"), new SimpleTestPackageContext("D", "1.0.0")]
            };
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("X", "1.0.0"), new SimpleTestPackageContext("Y", "1.0.0")]
            };
            var y = new SimpleTestPackageContext("Y", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "2.0.0")] };
            var x2 = new SimpleTestPackageContext("X", "2.0.0") { Dependencies = [new SimpleTestPackageContext("D", "2.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                b,
                a,
                y,
                x2,
                new SimpleTestPackageContext("X", "1.0.0"),
                new SimpleTestPackageContext("D", "1.0.0"),
                new SimpleTestPackageContext("D", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "A", "B" } : new[] { "B", "A" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            legacy.LogMessages[0].Message.Should().Contain("D from 2.0.0 to 1.0.0");
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "D").Version.Should().Be(new NuGetVersion("1.0.0"));
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "X").Version.Should().Be(new NuGetVersion("2.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            result.LogMessages[0].Message.Should().Contain("D from 2.0.0 to 1.0.0");
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "D").Version.Should().Be(new NuGetVersion("1.0.0"));
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "X").Version.Should().Be(new NuGetVersion("2.0.0"));
        }

        // Root -> A -> Y 1.0
        //        A -> X -> N -> M1 -> P -> Y 2.0
        //                      M1 -> Y 1.5
        //                 N -> M2 -> P
        //      -> Z -> X
        // Under A, the copies of Y below X are eclipsed by A's Y 1.0, so they must not be recorded as skipped items that block the copies reached through Z.
        // Through Z, M1's Y 1.5 and M2's P -> Y 2.0 are cousins, so Y 2.0 is selected.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SkippedItemAboveNearerEclipse_DoesNotBlockOtherPaths(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("Y", "1.0.0"), new SimpleTestPackageContext("X", "1.0.0")]
            };
            var z = new SimpleTestPackageContext("Z", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "1.0.0")] };
            var x = new SimpleTestPackageContext("X", "1.0.0") { Dependencies = [new SimpleTestPackageContext("N", "1.0.0")] };
            var n = new SimpleTestPackageContext("N", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("M1", "1.0.0"), new SimpleTestPackageContext("M2", "1.0.0")]
            };
            var m1 = new SimpleTestPackageContext("M1", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("P", "1.0.0"), new SimpleTestPackageContext("Y", "1.5.0")]
            };
            var m2 = new SimpleTestPackageContext("M2", "1.0.0") { Dependencies = [new SimpleTestPackageContext("P", "1.0.0")] };
            var p = new SimpleTestPackageContext("P", "1.0.0") { Dependencies = [new SimpleTestPackageContext("Y", "2.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                a,
                z,
                x,
                n,
                m1,
                m2,
                p,
                new SimpleTestPackageContext("Y", "1.0.0"),
                new SimpleTestPackageContext("Y", "1.5.0"),
                new SimpleTestPackageContext("Y", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "Z", "A" } : new[] { "A", "Z" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets[0].Libraries.Single(l => l.Name == "Y").Version.Should().Be(new NuGetVersion("2.0.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets[0].Libraries.Single(l => l.Name == "Y").Version.Should().Be(new NuGetVersion("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 2
        //        A -> X -> C [1,2)
        //      -> B -> X
        // A's C overrides X's range only on the path through A; the path through B is still a conflict.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedDependencyWithOverrideOnOnePath_ReportsConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "2.0.0"), new SimpleTestPackageContext("X", "1.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("X", "1.0.0")] };
            var x = new SimpleTestPackageContext("X", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, b, x, new SimpleTestPackageContext("C", "1.0.0"), new SimpleTestPackageContext("C", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1107);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1107);
        }

        // Root -> A -> C 2
        //      -> B -> C 1
        //        B -> D -> C [1,2)
        // B's C 1 is nearer to D's C, so D's range is overridden even though a cousin selected C 2.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_NearerOverrideWithDifferentRange_IsNotConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "2.0.0")] };
            var b = new SimpleTestPackageContext("B", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("C", "1.0.0"), new SimpleTestPackageContext("D", "1.0.0")]
            };
            var d = new SimpleTestPackageContext("D", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "[1.0.0, 2.0.0)")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, b, d, new SimpleTestPackageContext("C", "1.0.0"), new SimpleTestPackageContext("C", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> D 1
        //        A -> S -> D 2
        //      -> B -> S
        // A's D 1 overrides S's D 2 only under A; under B, S's D 2 is a cousin of A's D 1 and wins.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedDependencyInDifferentOverrideContexts_SelectsCousinVersion(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var a = new SimpleTestPackageContext("A", "1.0.0")
            {
                Dependencies = [new SimpleTestPackageContext("D", "1.0.0"), new SimpleTestPackageContext("S", "1.0.0")]
            };
            var b = new SimpleTestPackageContext("B", "1.0.0") { Dependencies = [new SimpleTestPackageContext("S", "1.0.0")] };
            var s = new SimpleTestPackageContext("S", "1.0.0") { Dependencies = [new SimpleTestPackageContext("D", "2.0.0")] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource, a, b, s, new SimpleTestPackageContext("D", "1.0.0"), new SimpleTestPackageContext("D", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "B", "A" } : new[] { "A", "B" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Repeated diamonds must be processed as a graph, not expanded into an exponential tree.
        // https://github.com/NuGet/Home/issues/14025
        // https://github.com/NuGet/Home/issues/14147
        [Theory]
        [InlineData(6, false)]
        [InlineData(10, false)]
        [InlineData(10, true)]
        public async Task ResolverRegression_RepeatedDiamonds_QueuesBoundedWork(int depth, bool multipleGraphs)
        {
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext>();
            for (int level = 0; level < depth; level++)
            {
                foreach (string side in new[] { "A", "B" })
                {
                    var package = new SimpleTestPackageContext($"{side}{level}", "1.0.0");
                    if (level + 1 < depth)
                    {
                        package.Dependencies.Add(new SimpleTestPackageContext($"A{level + 1}", "1.0.0"));
                        package.Dependencies.Add(new SimpleTestPackageContext($"B{level + 1}", "1.0.0"));
                    }
                    packages.Add(package);
                }
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec project = multipleGraphs
                ? ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                    "Project", pathContext.SolutionRoot, """
                    {
                      "runtimes": { "win-x64": {} },
                      "frameworks": { "net10.0": {}, "net472": {} }
                    }
                    """)
                : ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in new[] { "A0", "B0" })
            {
                project.WithDependency(new LibraryDependency(
                    new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }
            using var listener = new ResolverWorkListener();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(multipleGraphs ? 4 : 1);
            foreach (LockFileTarget target in result.LockFile.Targets)
            {
                target.Libraries.Should().HaveCount(2 * depth);
            }
            EventWrittenEventArgs[] completed = listener.Completed.Where(e => Equals(e.Payload![0], project.FilePath)).ToArray();
            completed.Should().HaveCount(result.LockFile.Targets.Count);
            foreach (EventWrittenEventArgs graph in completed)
            {
                ((int)graph.Payload![4]!).Should().BeLessThanOrEqualTo(8 * depth);
            }
        }

        // Project -> Intermediate -> B (package only) -> C 2
        //                         -> Deeper -> B (project 2.0.0) -> C 1
        // https://github.com/NuGet/Home/issues/13889
        [Theory]
        [InlineData("0.9.0")]
        [InlineData("3.0.0")]
        public async Task ResolverRegression_CloserPackageAndDeeperProject_MatchesLegacy(string packageVersion)
        {
            using var pathContext = new SimpleTestPathContext();
            var c1 = new SimpleTestPackageContext("C", "1.0.0");
            var c2 = new SimpleTestPackageContext("C", "2.0.0");
            var b = new SimpleTestPackageContext("B", packageVersion) { Dependencies = [c2] };
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, b, c1, c2);
            PackageSpec projectB = ProjectTestHelpers.GetPackageSpec(
                "B", pathContext.SolutionRoot, framework: "net10.0", dependencyName: "C", dependencyVersion: "1.0.0");
            projectB.Version = NuGetVersion.Parse("2.0.0");
            PackageSpec deeper = ProjectTestHelpers.GetPackageSpec(
                "Deeper", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(projectB);
            PackageSpec intermediate = ProjectTestHelpers.GetPackageSpec(
                "Intermediate", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(new LibraryDependency(new LibraryRange("B", VersionRange.Parse(packageVersion), LibraryDependencyTarget.Package)))
                .WithTestProjectReference(deeper);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec(
                "Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(intermediate);

            intermediate.TargetFrameworks.Single().Dependencies.Single().LibraryRange.TypeConstraint
                .Should().Be(LibraryDependencyTarget.Package, "the scenario requires a package-only reference to B");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, intermediate, deeper, projectB);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, intermediate, deeper, projectB);

            string expectedBType = packageVersion == "0.9.0" ? "project" : "package";
            NuGetVersion expectedCVersion = packageVersion == "0.9.0"
                ? NuGetVersion.Parse("1.0.0")
                : NuGetVersion.Parse("2.0.0");
            result.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "B" && l.Type == expectedBType);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(expectedCVersion);
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        private sealed class ResolverWorkListener : EventListener
        {
            public ConcurrentQueue<EventWrittenEventArgs> Completed { get; } = new();

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft-NuGet-Commands")
                {
                    EnableEvents(eventSource, EventLevel.Informational);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventId == 22)
                {
                    Completed.Enqueue(eventData);
                }
            }
        }

        private static Task<RestoreResult> RunResolverRegressionAsync(
            SimpleTestPathContext pathContext, bool useLegacy, params PackageSpec[] projects)
        {
            PackageSpec[] inputs = projects.Select(p => p.Clone()).ToArray();
            foreach (PackageSpec project in inputs)
            {
                project.RestoreMetadata.UseLegacyDependencyResolver = useLegacy;
            }

            var logger = new TestLogger();
            return new RestoreCommand(ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, inputs)).ExecuteAsync();
        }

        // Here's why package driven dependencies should flow.
        // Say we have P1 -> P2 -> P3 -> A 1.0.0 -> B 2.0.0
        //                            -> B 1.5.0
        // If downgrades didn't flow, the downgrade from project P3 would need to applied in P2 and P1. We should assume P3 did what they did intentionally.
        // Idea: Say downgrades flowed for projects, but not for packages.
        // Then, say you have a mono repo with the above structure. Say you split P1 in one repo and P2 and P3 in another repo.
        // The restore behavior for P2 and P3 for package B would be different than the one for Package A.
        // To promote package/project duality, downgrades must be equivalent for both.
        // Note that all of this downgrade logic should apply CPM or no CPM, VersionOverride or no VersionOverride, the rules are independent of how the version was specified.
        // Some of these behaviors are captured within tests, like package driven downgrade, we need to tests for the project one and the mixed one, the 2 repo case.

        // That leads to VersionOverride - VersionOverride as a concept is an input thing, not a resolver thing. When VersionOverride has a value, it's always translated to the Version property of the library dependency.
        // I think that there should be no VersionOverride checks in the DependencyGraphResolver, since the only reason is exists is
        // to raise a warning when you have VersionOverride but you have not enabled it, otherwise it would've never gone into the model.

        internal static PackageSpec[] DuplicateAndEnableLegacyAlgorithm(PackageSpec[] projects)
        {
            var result = new PackageSpec[projects.Length];
            for (int i = 0; i < projects.Length; i++)
            {
                var legacyResolverProject = projects[i].Clone();
                legacyResolverProject.RestoreMetadata.UseLegacyDependencyResolver = true;
                result[i] = legacyResolverProject;
            }

            return result;
        }

        internal static Task<RestoreResult> RunRestoreAsync(SimpleTestPathContext pathContext, params PackageSpec[] projects)
        {
            return new RestoreCommand(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), projects)).ExecuteAsync();
        }

        internal static async Task<(RestoreResult, RestoreResult)> ValidateRestoreAlgorithmEquivalency(SimpleTestPathContext pathContext, params PackageSpec[] projects)
        {
            var legacyResolverProjects = DuplicateAndEnableLegacyAlgorithm(projects);

            RestoreResult result = await RunRestoreAsync(pathContext, projects);
            RestoreResult legacyResult = await RunRestoreAsync(pathContext, legacyResolverProjects);

            // Assert
            ValidateRestoreResults(result, legacyResult);
            return (result, legacyResult);
        }

        internal static void ValidateRestoreResults(RestoreResult newAlgorithmResult, RestoreResult legacyResult)
        {
            var leftPackageSpec = newAlgorithmResult.LockFile.PackageSpec;
            var rightPackageSpec = legacyResult.LockFile.PackageSpec;

            newAlgorithmResult.Success.Should().Be(legacyResult.Success);
            newAlgorithmResult.LockFile.PackageSpec = null;
            legacyResult.LockFile.PackageSpec = null;
            newAlgorithmResult.LockFile.Should().Be(legacyResult.LockFile);

            //Reset package specs
            newAlgorithmResult.LockFile.PackageSpec = leftPackageSpec;
            legacyResult.LockFile.PackageSpec = rightPackageSpec;
        }
    }
}
