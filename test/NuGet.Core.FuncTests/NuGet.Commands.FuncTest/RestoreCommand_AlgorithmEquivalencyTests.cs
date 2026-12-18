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
using NuGet.DependencyResolver;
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

            b.Dependencies.Select(d => d.Id).Should().Equal(reverseChildren ? ["C", "D"] : ["D", "C"]);
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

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
            ValidateRestoreResults(result, legacy);
        }

        // Project -> A -> B -> C 2; centrally managed C 1 is either direct or transitively pinned.
        // https://github.com/NuGet/Home/issues/14737
        // https://github.com/NuGet/Home/issues/15110
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, true)]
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name)
                .Should().Equal(directReference ? (reverseRoots ? ["C", "A"] : ["A", "C"]) : ["A"]);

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

            b.Dependencies.Select(d => d.Id).Should().Equal(reverseChildren ? ["A", "D", "C"] : ["C", "D", "A"]);
            project.TargetFrameworks.Single().Dependencies.Take(3).Select(d => d.Name).Should().Equal(rootOrder.Split(','));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            bool overridden = overrideKind != "None";
            legacy.Success.Should().Be(overridden);
            result.Success.Should().Be(overridden);
            result.LogMessages.Any(m => m.Code == NuGetLogCode.NU1107).Should().Be(!overridden);
            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Project -> A -> B [1,2); centrally pinned B 2 -> C 2.
        // Legacy reports NU1109 for an upper-only range, even when the central pin is an upgrade.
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

            bool upperOnly = VersionRange.Parse(requestedRange).MinVersion == null;
            NuGetLogCode[] expectedCodes = upperOnly
                ? [NuGetLogCode.NU1109, NuGetLogCode.NU1608]
                : warning ? [NuGetLogCode.NU1608] : [];
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);
            legacy.Success.Should().Be(!upperOnly);
            legacy.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(expectedCodes);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);

            result.Success.Should().Be(!upperOnly);
            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(expectedCodes);
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}")
                .Should().BeEquivalentTo("A/1.0.0", "B/2.0.0", "C/2.0.0");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> Intermediate -> B (project) -> C (PrivateAssets=All).
        //      -> A (package) -> B (package) -> C.
        // The central version for B names a project, so the restore matches the legacy resolver, which reports NU1106 for C unless A also references C.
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
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, intermediate, projectB);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, root, intermediate, projectB);
            ValidateRestoreResults(result, legacy);
            if (publicPath)
            {
                result.Success.Should().BeTrue();
                result.LogMessages.Should().BeEmpty();
            }
            else
            {
                result.Success.Should().BeFalse();
                result.LogMessages.Should().ContainSingle()
                    .Which.Message.Should().Be("Unable to satisfy conflicting requests for 'C': C (>= 1.0.0) (via project/Root 1.0.0) Framework: (.NETCoreApp,Version=v10.0)");
            }
            result.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "B" && l.Type == "project");

            RestoreResult definingProject = await RunResolverRegressionAsync(pathContext, useLegacy: false, projectB);
            definingProject.Success.Should().BeTrue();
            definingProject.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "C");
        }

        // A root with one alias references a project with two aliases and has an unused central version named after it.
        [Fact]
        public async Task ResolverRegression_ReferencedProjectWithAliasedFrameworks_PreservesSelectedAlias()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("AppleOnly", "1.0.0"),
                ResolverPackage("BananaOnly", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("P", pathContext.SolutionRoot, """
                {
                  "frameworks": {
                    "apple": {
                      "framework": "net10.0",
                      "targetAlias": "apple",
                      "dependencies": { "AppleOnly": { "version": "1.0.0", "target": "Package" } }
                    },
                    "banana": {
                      "framework": "net10.0",
                      "targetAlias": "banana",
                      "dependencies": { "BananaOnly": { "version": "1.0.0", "target": "Package" } }
                    }
                  }
                }
                """);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "apple": {
                      "framework": "net10.0",
                      "targetAlias": "apple",
                      "centralPackageVersions": { "P": "1.0.0" }
                    }
                  }
                }
                """).WithTestProjectReference(p);

            RestoreCommand.HasDuplicateFrameworks(root).Should().BeFalse();
            RestoreCommand.HasDuplicateFrameworks(p).Should().BeTrue();
            RestoreCommand.HasPackageOrCentralVersionWithProjectName(
                [new ExternalProjectReference("Root", root, root.FilePath, ["P"]), new ExternalProjectReference("P", p, p.FilePath, [])])
                .Should().BeTrue();

            PackageSpec control = root.Clone();
            control.TargetFrameworks[0] = new TargetFrameworkInformation(control.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>()
            };
            RestoreResult controlResult = await RunResolverRegressionAsync(pathContext, useLegacy: false, control, p);
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            controlResult.Success.Should().BeTrue(because: string.Join(", ", controlResult.LogMessages.Select(m => m.Code)));
            controlResult.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().Contain("AppleOnly").And.NotContain("BananaOnly");
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1201);
            result.Success.Should().BeTrue(because: string.Join(", ", result.LogMessages.Select(m => m.Code)));
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().Contain("AppleOnly").And.NotContain("BananaOnly");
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["C", "A"] : ["A", "C"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().Be(!cycle);
            result.Success.Should().Be(!cycle);
            result.LogMessages.Any(m => m.Code == NuGetLogCode.NU1108).Should().Be(cycle);
            if (!cycle)
            {
                result.LogMessages.Should().BeEmpty();
            }
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name)
                .Should().Equal(nearer ? ["A"] : reverseRoots ? ["B", "A"] : ["A", "B"]);
            if (nearer)
            {
                a.Dependencies.Select(d => d.Id).Should().Equal(reverseRoots ? ["B", "C"] : ["C", "B"]);
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            result.Success.Should().Be(nearer);
            result.LogMessages.Any(m => m.Code == NuGetLogCode.NU1107).Should().Be(!nearer);
            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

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
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D")
                .Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> PA (project) -> A -> C 2.0.0
        //      -> P (project) -> B -> C [1,2)
        //                     -> C 1 (PrivateAssets=All)
        // P's private C is nearer to B's C than A's C, so B's range is overridden rather than a conflict.
        // Project references keep their relative order, so reversing PA and P changes the root declaration order.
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
            PackageSpec pa = ProjectTestHelpers.GetPackageSpec("PA", pathContext.SolutionRoot, framework: "net10.0");
            pa.WithDependency(new LibraryDependency(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (PackageSpec reference in reverseRoots ? new[] { p, pa } : new[] { pa, p })
            {
                root = root.WithTestProjectReference(reference);
            }

            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.First().ProjectUniqueName
                .Should().Be(reverseRoots ? p.RestoreMetadata.ProjectUniqueName : pa.RestoreMetadata.ProjectUniqueName);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, pa, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, pa, p);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["C", "B"] : ["B", "C"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["X", "C"] : ["C", "X"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["C", "D"] : ["D", "C"]);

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
            d.Dependencies.Select(dependency => dependency.Id).Should().Equal(reverseDependencies ? ["C", "B"] : ["B", "C"]);

            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, b, c, d);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            project.WithDependency(new LibraryDependency(new LibraryRange("B", VersionRange.Parse("2.0.0"), LibraryDependencyTarget.Package)));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["F", "B", "A"] : ["A", "B", "F"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["W", "Z"] : ["Z", "W"]);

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

        // Root -> P -> M, X 1
        //      -> Q -> M, N 1
        // M -> N 2 -> L -> X 2
        // Q's N 1 eclipses N 2, so the alternate path through Q cannot make X 2 reachable.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathEclipsingIntermediate_DoesNotRequeueDescendant(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("M", "1.0.0"), ("X", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("M", "1.0.0"), ("N", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("N", "2.0.0")),
                ResolverPackage("N", "1.0.0"),
                ResolverPackage("N", "2.0.0", ("L", "1.0.0")),
                ResolverPackage("L", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"));
            string[] roots = reverseRoots ? ["Q", "P"] : ["P", "Q"];
            PackageSpec root = ResolverProject(pathContext, "Root", roots);

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().NotBeEmpty().And.OnlyContain(m => m.Code == NuGetLogCode.NU1605);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("1.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().NotBeEmpty().And.OnlyContain(m => m.Code == NuGetLogCode.NU1605);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P (project) -> A, X 1
        //      -> Q (project) -> A, C (PrivateAssets=All)
        // A -> B -> C, D -> E -> X 2
        // Below Q, the suffix through C is suppressed but the suffix through D must still be tried.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathSuppressingOneDeepSuffix_StillRequeuesAnother(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("C", "1.0.0"), ("D", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"));
            PackageSpec p = ResolverProject(pathContext, "P", ["A", "X"]);
            PackageSpec q = ResolverProject(pathContext, "Q", ["A"]);
            q.WithDependency(ResolverReference("C", privateAssets: true));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(q).WithTestProjectReference(p) : root.WithTestProjectReference(p).WithTestProjectReference(q);

            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(reverseProjects
                    ? [q.RestoreMetadata.ProjectUniqueName, p.RestoreMetadata.ProjectUniqueName]
                    : [p.RestoreMetadata.ProjectUniqueName, q.RestoreMetadata.ProjectUniqueName]);
            q.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "C").SuppressParent.Should().Be(LibraryIncludeFlags.All);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, q);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, q);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P -> M, X 1
        //      -> Q -> M, N 1
        // M -> N 2 -> X 2
        // Q's N 1 eclipses M's N 2 along the alternate M path, so X 2 must not be requeued through Q.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_FirstSuffixIntermediateIsCheckedOnAlternatePath_MatchesLegacy(
            bool reverseRoots,
            bool reversePSiblings)
        {
            using var pathContext = new SimpleTestPathContext();

            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                reversePSiblings
                    ? ResolverPackage("P", "1.0.0", ("X", "1.0.0"), ("M", "1.0.0"))
                    : ResolverPackage("P", "1.0.0", ("M", "1.0.0"), ("X", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("M", "1.0.0"), ("N", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("N", "2.0.0")),
                ResolverPackage("N", "1.0.0"),
                ResolverPackage("N", "2.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"));

            string[] roots = reverseRoots ? ["Q", "P"] : ["P", "Q"];
            PackageSpec root = ResolverProject(pathContext, "Root", roots);

            root.TargetFrameworks.Single().Dependencies.Select(dependency => dependency.Name).Should().Equal(roots);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);

            foreach (RestoreResult restore in new[] { legacy, result })
            {
                restore.Success.Should().BeTrue();
                restore.LogMessages.Should().NotBeEmpty()
                    .And.OnlyContain(message => message.Code == NuGetLogCode.NU1605);
                restore.LockFile.Targets.Single().Libraries.Single(library => library.Name == "X").Version
                    .Should().Be(NuGetVersion.Parse("1.0.0"));
            }

            result.LogMessages.Select(message => (message.Code, message.Message))
                .Should().Equal(legacy.LogMessages.Select(message => (message.Code, message.Message)));
            AssertCreatedWithoutLegacyTree(result);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P -> A, X 1
        //      -> Q -> A
        // A -> B -> C, D -> E -> X 2 -> Y 2
        // C also declares Y 1. Both suffixes reach X 2 through Q, but only the suffix through D reaches Y 2.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathWithDifferentDeepDeclarations_PreservesBothSuffixes(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("A", "1.0.0"), ("X", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("C", "1.0.0"), ("D", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("E", "1.0.0"), ("Y", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0", ("Y", "2.0.0")),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Y", "2.0.0"));
            string[] roots = reverseRoots ? ["Q", "P"] : ["P", "Q"];
            PackageSpec root = ResolverProject(pathContext, "Root", roots);

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "Y").Version.Should().Be(NuGetVersion.Parse("2.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "Y").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["A", "B"] : ["B", "A"]);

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
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["Z", "A"] : ["A", "Z"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1107);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1107);
            ValidateRestoreResults(result, legacy);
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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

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

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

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

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);
            ValidateRestoreResults(result, legacy);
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
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, root, intermediate, deeper, projectB);

            string expectedBType = packageVersion == "0.9.0" ? "project" : "package";
            NuGetVersion expectedCVersion = packageVersion == "0.9.0"
                ? NuGetVersion.Parse("1.0.0")
                : NuGetVersion.Parse("2.0.0");
            result.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "B" && l.Type == expectedBType);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(expectedCVersion);
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);

            // Restoring Intermediate itself puts the package one level above the project
            RestoreResult intermediateResult = await RunResolverRegressionAsync(pathContext, useLegacy: false, intermediate, deeper, projectB);
            RestoreResult intermediateLegacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, intermediate, deeper, projectB);

            intermediateResult.LockFile.Targets.Single().Libraries.Should().Contain(l => l.Name == "B" && l.Type == expectedBType);
            intermediateResult.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(expectedCVersion);
            intermediateResult.LogMessages.Select(m => m.Code).Should().Equal(intermediateLegacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(intermediateResult, intermediateLegacy);
        }

        // Root -> {A0, B0, ..., A224, B224, Z} with Ai <-> Bi and Z <-> W.
        // Every Ai -> Bi edge is eclipsed by Root's Bi, so the only cycle is Z -> W -> Z, wherever Z is declared.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CycleAfterManyEclipsedCycles_ReportsNU1108(bool cycleFirst)
        {
            using var pathContext = new SimpleTestPathContext();
            const int Pairs = 225;
            var packages = new List<SimpleTestPackageContext>
            {
                ResolverPackage("Z", "1.0.0", ("W", "1.0.0")),
                ResolverPackage("W", "1.0.0", ("Z", "1.0.0")),
            };
            for (int i = 0; i < Pairs; i++)
            {
                packages.Add(ResolverPackage($"A{i}", "1.0.0", ($"B{i}", "1.0.0")));
                packages.Add(ResolverPackage($"B{i}", "1.0.0", ($"A{i}", "1.0.0")));
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            if (cycleFirst)
            {
                project.WithDependency(ResolverReference("Z"));
            }
            for (int i = 0; i < Pairs; i++)
            {
                project.WithDependency(ResolverReference($"A{i}"));
                project.WithDependency(ResolverReference($"B{i}"));
            }
            if (!cycleFirst)
            {
                project.WithDependency(ResolverReference("Z"));
            }

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(cycleFirst ? "Z" : "A0");
            project.TargetFrameworks.Single().Dependencies.Last().Name.Should().Be(cycleFirst ? $"B{Pairs - 1}" : "Z");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.LogMessages.Single().Message.Should().Contain("Z 1.0.0 -> W 1.0.0 -> Z (>= 1.0.0)");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X >= 1.0.0
        //      -> B -> X >= 1.5.0
        //           -> C 2.0.0
        // Only X 2.0.0 exists, so both ranges resolve X 2.0.0, and X 2.0.0 -> C [1.0.0, 2.0.0) conflicts with B's C 2.0.0.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_InclusiveLowerBoundResolvedToHigherVersion_ReportsConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "1.5.0"), ("C", "2.0.0")),
                ResolverPackage("X", "2.0.0", ("C", "[1.0.0, 2.0.0)")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1603, NuGetLogCode.NU1603, NuGetLogCode.NU1107]);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X (1.0.0, )
        //      -> B -> X 2.0.0
        //           -> C 2.0.0
        // A's exclusive range resolves X 1.5.0, which loses to B's X 2.0.0, so A's edge never reaches X 2.0.0 -> C [1.0.0, 2.0.0).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ExclusiveLowerBoundResolvedToLosingVersion_IsNotConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "(1.0.0, )")),
                ResolverPackage("B", "1.0.0", ("X", "2.0.0"), ("C", "2.0.0")),
                ResolverPackage("X", "1.5.0"),
                ResolverPackage("X", "2.0.0", ("C", "[1.0.0, 2.0.0)")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1602, NuGetLogCode.NU1608]);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X >= 1.0.0
        //           -> D -> X >= 3.0.0
        //      -> B -> X >= 2.0.0
        // X 1.0.0 doesn't exist, so A's range resolves X 2.0.0, which loses to D's X 3.0.0: legacy reports the downgrade.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DowngradeOfUnavailableLowerBound_ReportsDowngrade(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0"), ("D", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("X", "3.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("X", "3.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1603, NuGetLogCode.NU1605]);
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 1.0.0
        //           -> Y -> X 2.0.0
        //      -> B -> X 2.0.0 -> D [1.0.0, 2.0.0)
        //           -> D 2.0.0
        // A's X 1.0.0 eclipses Y's X, so the only path to X 2.0.0 -> D is through B, where B's D 2.0.0 is nearer.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PathThroughEclipsedDeclaration_IsNotConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0"), ("Y", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "2.0.0"), ("D", "2.0.0")),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0", ("D", "[1.0.0, 2.0.0)")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 1.0.0
        //           -> M -> X 2.0.0
        //      -> B -> X 2.0.0 -> Y -> X 2.0.0
        //           -> Y
        // B's Y eclipses X's Y, and A's X eclipses M's X, so no path walks X -> Y -> X.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CycleThroughEclipsedDeclaration_IsNotCycle(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "2.0.0"), ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X -> Y -> C 1.0.0 -> E 3.0.0
        //      -> Z -> W -> C 2.0.0 -> E 2.0.0
        //      -> P (project) -> C [1.0.0, 3.0.0)
        //                     -> K (PrivateAssets=All)
        // C 1.0.0, C 2.0.0 and P's C [1.0.0, 3.0.0) are cousins, so C 2.0.0 wins and E 2.0.0 is selected.
        // C 2.0.0 is selected through ranges with different suppressions; replacing the selected range must not keep
        // C 1.0.0's children queued under the old one.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SameVersionWithDifferentSuppressions_DropsStaleChildren(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("Z", "1.0.0", ("W", "1.0.0")),
                ResolverPackage("W", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0", ("E", "3.0.0")),
                ResolverPackage("C", "2.0.0", ("E", "2.0.0")),
                ResolverPackage("E", "2.0.0"),
                ResolverPackage("E", "3.0.0"),
                ResolverPackage("K", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("C", "[1.0.0, 3.0.0)"));
            p.WithDependency(ResolverReference("K", privateAssets: true));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["Z", "X"] : ["X", "Z"]).WithTestProjectReference(p);

            root.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "Z" : "X");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "E").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "E").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C >= 1.0.0
        //           -> X -> C >= 3.0.0
        // C is centrally pinned to 2.0.0 with transitive pinning, so X's C >= 3.0.0 is downgraded by the pin: NU1109.
        [Fact]
        public async Task ResolverRegression_PinBelowDeeperDeclaration_ReportsNU1109()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("C", "3.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("C", "3.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "restore": { "centralPackageVersionsManagementEnabled": true, "CentralPackageTransitivePinningEnabled": true },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "A": { "version": "1.0.0", "target": "Package", "versionCentrallyManaged": true } },
                      "centralPackageVersions": { "A": "1.0.0", "C": "2.0.0" }
                    }
                  }
                }
                """);

            project.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1109);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1109);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 2.0.0
        //           -> X -> S -> C [1.0.0, 2.0.0)
        //      -> P (project) -> S (PrivateAssets=All)
        //                     -> X
        // P's private S doesn't flow to Root, so the only path to S is Root -> A -> X -> S, where A's C 2.0.0 is nearer.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PrivateAssetsPathToConflict_IsNotConflict(bool reverseProjectDependencies)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "2.0.0"), ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("S", "1.0.0")),
                ResolverPackage("S", "1.0.0", ("C", "[1.0.0, 2.0.0)")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            foreach (LibraryDependency dependency in reverseProjectDependencies
                ? new[] { ResolverReference("X"), ResolverReference("S", privateAssets: true) }
                : new[] { ResolverReference("S", privateAssets: true), ResolverReference("X") })
            {
                p.WithDependency(dependency);
            }
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(p);

            p.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseProjectDependencies ? "X" : "S");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> D 2.0.0
        //      -> A 2.0.0 -> C 1.0.0
        //                 -> B 1.0.0 -> C [2.0.0]
        //      -> P (project) -> B 1.0.0
        //                     -> D 1.0.0 (PrivateAssets=All)
        // B is reached through A first, where A's C 1.0.0 eclipses B's C [2.0.0]. It is then reached through P with D suppressed,
        // where nothing eclipses C [2.0.0], so C 2.0.0 is selected and A's C 1.0.0 only gets NU1608.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SkippedItemBelowPathWithMoreSuppressions_IsRequeued(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "2.0.0", ("C", "1.0.0"), ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("C", "[2.0.0]"), ("E", "2.0.0"), ("D", "2.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0", ("D", "[1.0.0, 2.0.0)"), ("E", "1.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("E", "1.0.0"),
                ResolverPackage("E", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("B"));
            p.WithDependency(ResolverReference("D", privateAssets: true));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "A", "D" } : new[] { "D", "A" })
            {
                root.WithDependency(ResolverReference(id, "2.0.0"));
            }
            root = root.WithTestProjectReference(p);

            root.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "A" : "D");
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Should().ContainSingle();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C >= 1.0.0
        //           -> C >= 2.0.0
        // Dependencies declared by the same package do not eclipse each other, so the higher version is chosen in either declaration order.
        // With sharedParent, A is reached through X and through Y -> Q, so the second declaration arrives along a different path.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ResolverRegression_SameDependencyDeclaredTwiceByOnePackage_ChoosesHigherVersion(bool reverseDeclarations, bool sharedParent)
        {
            using var pathContext = new SimpleTestPathContext();
            (string Id, string Range)[] declarations = reverseDeclarations ? [("C", "2.0.0"), ("C", "1.0.0")] : [("C", "1.0.0"), ("C", "2.0.0")];
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", declarations),
                ResolverPackage("X", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("Q", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", sharedParent ? ["X", "Y"] : ["A"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B -> C 2.0.0
        //      -> A -> C 1.0.0
        //           -> C 3.0.0
        // A's C 1.0.0 loses to B's C 2.0.0, but that does not eclipse A's own C 3.0.0, which is chosen in either declaration order.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_LosingDeclarationDoesNotEclipseSiblingDeclaration(bool reverseDeclarations)
        {
            using var pathContext = new SimpleTestPathContext();
            (string Id, string Range)[] declarations = reverseDeclarations ? [("C", "3.0.0"), ("C", "1.0.0")] : [("C", "1.0.0"), ("C", "3.0.0")];
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("A", "1.0.0", declarations),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("C", "3.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", ["B", "A"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B -> C 1.0.0
        //      -> A -> C 1.0.0
        //           -> C 2.0.0
        // C 1.0.0 is reached through B and A, but A's own C 2.0.0 is not eclipsed by A's other declaration, so C 2.0.0 is chosen in either root order.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedVersionDoesNotEclipseSiblingDeclaration(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["A", "B"] : ["B", "A"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "A" : "B");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X (project) -> Z (PrivateAssets=All)
        //                     -> C (project, 1.0.0)
        //      -> [V (project) ->] W (project) -> C <packageVersion> (PackageReference)
        // Project C is reached first with Z suppressed. A package reference to the same version must not replace the project, even though its path has no suppressions,
        // but a package reference to a higher version still wins.
        [Theory]
        [InlineData("1.0.0", false)]
        [InlineData("1.0.0", true)]
        [InlineData("2.0.0", false)]
        [InlineData("2.0.0", true)]
        public async Task ResolverRegression_PackageWithSameVersionDoesNotReplaceSuppressedProject(string packageVersion, bool deeper)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            x.WithDependency(ResolverReference("Z", privateAssets: true));
            x = x.WithTestProjectReference(c);
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("C", packageVersion));
            PackageSpec v = ProjectTestHelpers.GetPackageSpec("V", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(x)
                .WithTestProjectReference(deeper ? v : w);
            PackageSpec[] projects = deeper ? [root, c, x, w, v] : [root, c, x, w];

            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath))
                .Should().Equal("X", deeper ? "V" : "W");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            LibraryType expectedType = packageVersion == "1.0.0" ? LibraryType.Project : LibraryType.Package;
            LockFileTargetLibrary legacyC = legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            legacy.Success.Should().BeTrue();
            legacyC.Type.Should().Be(expectedType);
            legacyC.Version.Should().Be(NuGetVersion.Parse(packageVersion));
            LockFileTargetLibrary resultC = result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            result.Success.Should().BeTrue();
            resultC.Type.Should().Be(expectedType);
            resultC.Version.Should().Be(NuGetVersion.Parse(packageVersion));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> C (project, 1.0.0)
        //      -> [V (project) ->] W (project) -> C >= 1.0.0 (PackageReference), where only package C 2.0.0 exists
        // The project reference and the package reference have the same range, but the package reference resolves to 2.0.0, which is higher than the project, so the package wins.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageResolvedAboveEqualProjectRange_ChoosesPackage(bool deeper)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "2.0.0", ("D", "1.0.0")),
                ResolverPackage("D", "1.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("C", "1.0.0"));
            PackageSpec v = ProjectTestHelpers.GetPackageSpec("V", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(c)
                .WithTestProjectReference(deeper ? v : w);
            PackageSpec[] projects = deeper ? [root, c, w, v] : [root, c, w];

            c.Version.Should().Be(NuGetVersion.Parse("1.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
            LockFileTargetLibrary legacyC = legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            legacyC.Type.Should().Be(LibraryType.Package);
            legacyC.Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
            LockFileTargetLibrary resultC = result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            resultC.Type.Should().Be(LibraryType.Package);
            resultC.Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C (no lower bound)
        //      -> B -> C 1.5.0
        // A range without a lower bound resolves to the lowest version, C 1.0.0, so B's C 1.5.0 is the higher version in either root order.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_RangeWithoutLowerBound_LosesToHigherResolvedVersion(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "(, 2.0.0)")),
                ResolverPackage("B", "1.0.0", ("C", "1.5.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "1.5.0"),
                ResolverPackage("C", "1.9.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.5.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.5.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 1.0.0 -> P 1.0.0 (centrally pinned) -> Q 2.0.0
        //      -> B [-> M] -> X 2.0.0
        //      -> D -> Q 1.0.0
        //     [-> C -> P 1.0.0]
        // X 2.0.0 evicts X 1.0.0, so P is only in the graph when C references it, and Q 2.0.0 only comes with P.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_PinnedChildOfEvictedItem_IsEvicted(bool otherParent, bool deeper)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                deeper ? ResolverPackage("B", "1.0.0", ("M", "1.0.0")) : ResolverPackage("B", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("M", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("C", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("Q", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("P", "1.0.0", ("Q", "2.0.0")),
                ResolverPackage("Q", "1.0.0"),
                ResolverPackage("Q", "2.0.0"));
            string[] roots = otherParent ? ["A", "C", "B", "D"] : ["A", "B", "D"];
            string dependencies = string.Join(", ", roots.Select(r => $@"""{r}"": {{ ""version"": ""1.0.0"", ""target"": ""Package"", ""versionCentrallyManaged"": true }}"));
            string versions = string.Join(", ", roots.Select(r => $@"""{r}"": ""1.0.0""")) + @", ""P"": ""1.0.0""";
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, $$"""
                {
                  "restore": { "centralPackageVersionsManagementEnabled": true, "CentralPackageTransitivePinningEnabled": true },
                  "frameworks": { "net10.0": { "dependencies": { {{dependencies}} }, "centralPackageVersions": { {{versions}} } } }
                }
                """);

            project.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string[] expected = otherParent ? ["P 1.0.0", "Q 2.0.0", "X 2.0.0"] : ["Q 1.0.0", "X 2.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Where(l => l.Name is "P" or "Q" or "X").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Where(l => l.Name is "P" or "Q" or "X").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            ValidateRestoreResults(result, legacy);
        }
        // Project -> a 1.0.0 -> b 1.0.0
        // a's runtime.json raises b to 2.0.0 for win, either by redirecting b itself or by declaring b as a runtime
        // dependency of a which replaces a's declared dependency, so only the win graph gets b 2.0.0.
        [Theory]
        [InlineData("b")]
        [InlineData("a")]
        public async Task ResolverRegression_RuntimeJsonRaisesDependencyVersion_MatchesLegacy(string runtimeDependencyParent)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies = [new SimpleTestPackageContext("b", "1.0.0")],
                    RuntimeJson = """{ "runtimes": { "win": { "PARENT": { "b": "2.0.0" } } } }""".Replace("PARENT", runtimeDependencyParent)
                },
                new SimpleTestPackageContext("b", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "runtimes": { "win": {} },
                  "frameworks": { "net472": { "dependencies": { "a": { "version": "1.0.0", "target": "Package" } } } }
                }
                """);

            (RestoreResult result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].RuntimeIdentifier.Should().BeNull();
            result.LockFile.Targets[0].Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("a 1.0.0", "b 1.0.0");
            result.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
            result.LockFile.Targets[1].Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("a 1.0.0", "b 2.0.0");
        }

        // Root pins B 2.0.0, while A requests B 1.0.0. A's runtime.json can add R to Root for win.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralPinningWithRuntimeDependencies_MatchesLegacy(bool includeRuntimeDependency)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("A", "1.0.0")
                {
                    Dependencies = [new SimpleTestPackageContext("B", "1.0.0")],
                    RuntimeJson = includeRuntimeDependency
                        ? """{ "runtimes": { "win": { "Root": { "R": "1.0.0" } } } }"""
                        : """{ "runtimes": { "win": {} } }"""
                },
                new SimpleTestPackageContext("B", "1.0.0"),
                new SimpleTestPackageContext("B", "2.0.0"),
                new SimpleTestPackageContext("R", "1.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "runtimes": { "win": {} },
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

            root.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();
            root.TargetFrameworks.Single().CentralPackageVersions["B"].VersionRange.Should().Be(VersionRange.Parse("2.0.0"));
            root.RuntimeGraph.Runtimes.Should().ContainKey("win");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach ((string algorithm, RestoreResult restore) in new[] { ("legacy", legacy), ("new", result) })
            {
                restore.Success.Should().BeTrue();
                restore.LogMessages.Should().BeEmpty();
                restore.LockFile.Targets.Should().HaveCount(2);
                restore.LockFile.Targets[0].RuntimeIdentifier.Should().BeNull();
                restore.LockFile.Targets[0].Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal("A/1.0.0", "B/2.0.0");
                restore.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
                restore.RestoreGraphs.Single(g => g.RuntimeIdentifier == "win").RuntimeGraph.FindRuntimeDependencies("win", "Root")
                    .Select(d => d.Id).Should().Equal(includeRuntimeDependency ? ["R"] : []);
                restore.LockFile.Targets[1].Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal(
                    includeRuntimeDependency ? ["A/1.0.0", "B/2.0.0", "R/1.0.0"] : ["A/1.0.0", "B/2.0.0"],
                    because: "{0} resolved the runtime target", algorithm);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1; central C 2 redirects itself to C 3 for win.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ResolverRegression_RuntimeRedirectOnCentralPin_UsesRuntimeVersion(bool reverseRoots, bool runtimeVersionAvailable)
        {
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext>
            {
                new("A", "1.0.0") { Dependencies = [new SimpleTestPackageContext("C", "1.0.0")] },
                new("B", "1.0.0"),
                new("C", "1.0.0"),
                new("C", "2.0.0")
                {
                    RuntimeJson = """{ "runtimes": { "win": { "C": { "C": "3.0.0" } } } }"""
                },
            };
            if (runtimeVersionAvailable)
            {
                packages.Add(new SimpleTestPackageContext("C", "3.0.0"));
            }
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(pathContext.PackageSource, PackageSaveMode.Defaultv3, packages.ToArray());
            string[] roots = reverseRoots ? ["B", "A"] : ["A", "B"];
            PackageSpec root = ResolverProject(pathContext, "Root", roots);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.RuntimeGraph = new NuGet.RuntimeModel.RuntimeGraph([new NuGet.RuntimeModel.RuntimeDescription("win")]);
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks[0])
            {
                Dependencies = [.. root.TargetFrameworks[0].Dependencies.Select(d => new LibraryDependency(d) { VersionCentrallyManaged = true })],
                CentralPackageVersions = new[] { "A", "B", "C" }.ToDictionary(
                    id => id, id => new CentralPackageVersion(id, VersionRange.Parse(id == "C" ? "2.0.0" : "1.0.0"))),
            };
            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);
            root.TargetFrameworks.Single().CentralPackageVersions["C"].VersionRange.Should().Be(VersionRange.Parse("2.0.0"));

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            legacy.Success.Should().Be(runtimeVersionAvailable);
            legacy.LogMessages.Select(m => m.Code).Should().Equal(runtimeVersionAvailable ? [] : [NuGetLogCode.NU1102]);
            legacy.LockFile.Targets.Single(t => t.RuntimeIdentifier == null).Libraries.Select(l => $"{l.Name}/{l.Version}")
                .Should().Equal("A/1.0.0", "B/1.0.0", "C/2.0.0");
            legacy.LockFile.Targets.Single(t => t.RuntimeIdentifier == "win").Libraries.Select(l => $"{l.Name}/{l.Version}")
                .Should().Equal(runtimeVersionAvailable ? ["A/1.0.0", "B/1.0.0", "C/3.0.0"] : ["A/1.0.0", "B/1.0.0"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            result.Success.Should().Be(runtimeVersionAvailable);
            result.LogMessages.Select(m => m.Code).Should().Equal(runtimeVersionAvailable ? [] : [NuGetLogCode.NU1102]);
            ValidateRestoreResults(result, legacy);
        }

        // A's runtime.json adds or replaces Root's dependency on R for win.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_RuntimeJsonAddsOrReplacesRootDependency_MatchesLegacy(bool replaceExisting, bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("A", "1.0.0")
                {
                    RuntimeJson = """{ "runtimes": { "win": { "Root": { "R": "2.0.0" } } } }"""
                },
                new SimpleTestPackageContext("R", "1.0.0"),
                new SimpleTestPackageContext("R", "2.0.0"));
            string[] roots = replaceExisting ? (reverseRoots ? ["R", "A"] : ["A", "R"]) : ["A"];
            PackageSpec root = ResolverProject(pathContext, "Root", roots);
            root.RuntimeGraph = new NuGet.RuntimeModel.RuntimeGraph([new NuGet.RuntimeModel.RuntimeDescription("win")]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach ((string algorithm, RestoreResult restore) in new[] { ("legacy", legacy), ("new", result) })
            {
                restore.Success.Should().BeTrue(because: "{0} resolved the graph", algorithm);
                restore.LogMessages.Select(m => m.Code).Should().Equal(
                    replaceExisting ? [NuGetLogCode.NU1601] : [], because: "{0} resolved the graph", algorithm);
                restore.LockFile.Targets.Should().HaveCount(2);
                restore.LockFile.Targets[0].RuntimeIdentifier.Should().BeNull();
                restore.LockFile.Targets[0].Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal(
                    replaceExisting ? ["A/1.0.0", "R/1.0.0"] : ["A/1.0.0"]);
                restore.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
                restore.RestoreGraphs.Single(g => g.RuntimeIdentifier == "win").RuntimeGraph.FindRuntimeDependencies("win", "Root")
                    .Select(d => d.Id).Should().Equal("R");
                restore.LockFile.Targets[1].Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal(
                    ["A/1.0.0", "R/2.0.0"], because: "{0} resolved the runtime target", algorithm);
            }
            ValidateRestoreResults(result, legacy);
        }

        // A's runtime.json can redirect Root's own range and add R to Root for win.
        [Theory]
        [InlineData("1.0.0")]
        [InlineData("2.0.0")]
        public async Task ResolverRegression_RuntimeJsonRedirectsRootRange_MatchesLegacy(string rootRuntimeVersion)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("A", "1.0.0")
                {
                    RuntimeJson = $$"""{ "runtimes": { "win": { "Root": { "Root": "{{rootRuntimeVersion}}", "R": "2.0.0" } } } }"""
                },
                new SimpleTestPackageContext("R", "2.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]);
            root.RuntimeGraph = new NuGet.RuntimeModel.RuntimeGraph([new NuGet.RuntimeModel.RuntimeDescription("win")]);
            root.Version.Should().Be(NuGetVersion.Parse("1.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach ((string algorithm, RestoreResult restore) in new[] { ("legacy", legacy), ("new", result) })
            {
                restore.Success.Should().BeTrue(because: "{0} resolved the graph", algorithm);
                restore.LogMessages.Should().BeEmpty();
                RestoreTargetGraph runtimeGraph = restore.RestoreGraphs.Single(g => g.RuntimeIdentifier == "win");
                runtimeGraph.RuntimeGraph.FindRuntimeDependencies("win", "Root").Select(d => d.Id).Should().Equal("Root", "R");
                runtimeGraph.Graphs.Single().Key.VersionRange.Should().Be(VersionRange.Parse(rootRuntimeVersion));
                restore.LockFile.Targets.Single(t => t.RuntimeIdentifier == "win").Libraries.Select(l => $"{l.Name}/{l.Version}")
                    .Should().Equal(["A/1.0.0", "R/2.0.0"], because: "{0} resolved the runtime target", algorithm);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Project (myrid) -> a 1.0.0, a's runtime.json adds runtime.a for win.
        // The project's RuntimeIdentifierGraphPath file makes myrid import win, so runtime.a is only added when the file is used.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ResolverRegression_ProjectRuntimeIdentifierGraph_MatchesLegacy(bool useRuntimeIdentifierGraphPath)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    RuntimeJson = """{ "runtimes": { "win": { "a": { "runtime.a": "1.0.0" } } } }"""
                },
                new SimpleTestPackageContext("runtime.a", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "runtimes": { "myrid": {} },
                  "frameworks": { "net472": { "dependencies": { "a": { "version": "1.0.0", "target": "Package" } } } }
                }
                """);
            if (useRuntimeIdentifierGraphPath)
            {
                string runtimeIdentifierGraphPath = Path.Combine(pathContext.SolutionRoot, "runtime.json");
                File.WriteAllText(runtimeIdentifierGraphPath, """{ "runtimes": { "myrid": { "#import": [ "win" ] } } }""");
                project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks[0]) { RuntimeIdentifierGraphPath = runtimeIdentifierGraphPath };
            }

            (RestoreResult result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Select(l => l.Name).Should().Equal("a");
            result.LockFile.Targets[1].RuntimeIdentifier.Should().Be("myrid");
            result.LockFile.Targets[1].Libraries.Select(l => l.Name).Should().Equal(useRuntimeIdentifierGraphPath ? ["a", "runtime.a"] : ["a"]);
        }

        // Project -> a 1.0.0 (net472)
        //         -> missing 1.0.0 (net48)
        [Fact]
        public async Task ResolverRegression_UnresolvedPackageWithEventSourceEnabled_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, new SimpleTestPackageContext("a", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "frameworks": {
                    "net472": { "dependencies": { "a": { "version": "1.0.0", "target": "Package" } } },
                    "net48": { "dependencies": { "missing": { "version": "1.0.0", "target": "Package" } } }
                  }
                }
                """);
            using var listener = new ResolverWorkListener();

            (RestoreResult result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project);

            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1101);
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Select(l => l.Name).Should().Equal("a");
            result.LockFile.Targets[1].Libraries.Should().BeEmpty();
            // Payload: filePath, frameworkRuntimeDefinition, success, resolvedPackageCount, unresolvedPackageCount
            listener.RestoreTargetGraphsCreated
                .Where(e => Equals(e.Payload![0], project.FilePath))
                .Select(e => $"{e.Payload![2]} {e.Payload[3]} {e.Payload[4]}")
                .Should().BeEquivalentTo("1 1 0", "0 0 1");
        }

        // Project -> a 1.0.0 -> c 2.0.0
        //         -> d 1.0.0
        //         -> Project2 -> Project3
        // Prune entries for c (,1.0.0], d, Project2 and Project3 never apply: c 2.0.0 is out of range, d is a direct
        // PackageReference and project references are never pruned. net472 does not raise pruning warnings.
        [Fact]
        public async Task ResolverRegression_PruneEntriesThatDoNotApply_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0") { Dependencies = [new SimpleTestPackageContext("c", "2.0.0")] },
                new SimpleTestPackageContext("d", "1.0.0"));
            PackageSpec project3 = ProjectTestHelpers.GetPackageSpec("Project3", pathContext.SolutionRoot, framework: "net472");
            PackageSpec project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net472").WithTestProjectReference(project3);
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "frameworks": {
                    "net472": {
                      "dependencies": {
                        "a": { "version": "1.0.0", "target": "Package" },
                        "d": { "version": "1.0.0", "target": "Package" }
                      },
                      "packagesToPrune": { "c": "(,1.0.0]", "d": "(,1.0.0]", "Project2": "(,1.0.0]", "Project3": "(,1.0.0]" }
                    }
                  }
                }
                """).WithTestProjectReference(project2);

            (RestoreResult result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project, project2, project3);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().Equal(
                "a 1.0.0 package", "c 2.0.0 package", "d 1.0.0 package", "Project2 1.0.0 project", "Project3 1.0.0 project");
        }

        // Project -> a 1.0.0 -> b 1.0.0
        //                    -> (win) r 1.0.0, s 1.0.0
        //         -> Project2
        // Prune b, r and Project2. The legacy resolver does not support pruning, so it keeps b and r and doesn't warn about Project2.
        [Fact]
        public async Task ResolverRegression_PrunesTransitiveAndRuntimeDependencies_LegacyDoesNotPrune()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies = [new SimpleTestPackageContext("b", "1.0.0")],
                    RuntimeJson = """{ "runtimes": { "win": { "a": { "r": "1.0.0", "s": "1.0.0" } } } }"""
                },
                new SimpleTestPackageContext("r", "1.0.0"),
                new SimpleTestPackageContext("s", "1.0.0"));
            PackageSpec project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "runtimes": { "win": {} },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "a": { "version": "1.0.0", "target": "Package" } },
                      "packagesToPrune": { "b": "(,1.0.0]", "r": "(,1.0.0]", "Project2": "(,1.0.0]" }
                    }
                  }
                }
                """).WithTestProjectReference(project2);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project, project2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project, project2);

            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1511 Project2", "NU1511 Project2");
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Select(l => l.Name).Should().Equal("a", "Project2");
            result.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
            result.LockFile.Targets[1].Libraries.Select(l => l.Name).Should().Equal("a", "s", "Project2");
            result.LockFile.Targets[1].Libraries[0].Dependencies.Select(d => d.Id).Should().Equal("s");

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets[0].Libraries.Select(l => l.Name).Should().Equal("a", "b", "Project2");
            legacy.LockFile.Targets[1].Libraries.Select(l => l.Name).Should().Equal("a", "b", "r", "s", "Project2");
        }

        // Root -> A -> C 1.0.0
        //           -> M -> I -> C 2.0.0
        //      -> P (project) -> I (PrivateAssets=All)
        //                     -> [Q ->] M
        // M is chosen through A, where A's C 1.0.0 eclipses C 2.0.0. M is reached again through P, which suppresses I, so C 2.0.0 is never
        // reached along that path and is not queued again under it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SkippedItemBelowSuppressedIntermediateOnAlternatePath_IsNotRequeued(bool throughPackage)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("I", "1.0.0")),
                ResolverPackage("I", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("I", privateAssets: true));
            p.WithDependency(ResolverReference(throughPackage ? "Q" : "M"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(p);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0
        //           -> M -> C 2.0.0
        //      -> P (project) -> Z (PrivateAssets=All)
        //                     -> C 1.0.0
        //                     -> M
        // M is reached through P with more suppressions than through A, so its children are not walked again, but C 2.0.0 is still eclipsed
        // by P's C 1.0.0 along that path.
        [Fact]
        public async Task ResolverRegression_SkippedItemBelowPathWithMoreSuppressions_IsStillEclipsedByAlternateAncestor()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("Z", privateAssets: true));
            p.WithDependency(ResolverReference("C"));
            p.WithDependency(ResolverReference("M"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(p);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605, NuGetLogCode.NU1605);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605, NuGetLogCode.NU1605);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> X, Y (PrivateAssets=All)
        //                      -> M -> X, Y
        //      -> P2 (project) -> X (PrivateAssets=All)
        //                      -> M
        // M is reached through P2 with fewer suppressions, so Y flows to Root through P2 -> M.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SameVersionWithSubsetOfSuppressions_WalksChildren(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("M", "1.0.0", ("X", "1.0.0"), ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("Y", "1.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0");
            p1.WithDependency(ResolverReference("X", privateAssets: true));
            p1.WithDependency(ResolverReference("Y", privateAssets: true));
            p1.WithDependency(ResolverReference("M"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0");
            p2.WithDependency(ResolverReference("X", privateAssets: true));
            p2.WithDependency(ResolverReference("M"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);

            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(reverseProjects
                    ? [p2.RestoreMetadata.ProjectUniqueName, p1.RestoreMetadata.ProjectUniqueName]
                    : [p1.RestoreMetadata.ProjectUniqueName, p2.RestoreMetadata.ProjectUniqueName]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p2);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo("M", "Y", "P1", "P2");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo("M", "Y", "P1", "P2");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> [P3 (project) -> X, Y (PrivateAssets=All) -> M]
        //      -> P1 (project) -> X (PrivateAssets=All) -> M
        //      -> P2 (project) -> Y (PrivateAssets=All) -> M
        // M -> X -> XX
        //   -> Y -> YY
        // M is reached with incomparable suppressions, so it is walked with both and X, XX, Y and YY all flow to Root.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ResolverRegression_SameVersionWithIncomparableSuppressions_WalksChildrenWithEach(bool reverseProjects, bool mostSuppressedFirst)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("M", "1.0.0", ("X", "1.0.0"), ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("XX", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("YY", "1.0.0")),
                ResolverPackage("XX", "1.0.0"),
                ResolverPackage("YY", "1.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0");
            p1.WithDependency(ResolverReference("X", privateAssets: true));
            p1.WithDependency(ResolverReference("M"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0");
            p2.WithDependency(ResolverReference("Y", privateAssets: true));
            p2.WithDependency(ResolverReference("M"));
            PackageSpec p3 = ProjectTestHelpers.GetPackageSpec("P3", pathContext.SolutionRoot, framework: "net10.0");
            p3.WithDependency(ResolverReference("X", privateAssets: true));
            p3.WithDependency(ResolverReference("Y", privateAssets: true));
            p3.WithDependency(ResolverReference("M"));
            var references = new List<PackageSpec>();
            if (mostSuppressedFirst)
            {
                references.Add(p3);
            }
            references.AddRange(reverseProjects ? [p2, p1] : [p1, p2]);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (PackageSpec reference in references)
            {
                root = root.WithTestProjectReference(reference);
            }
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(references.Select(p => p.RestoreMetadata.ProjectUniqueName));
            PackageSpec[] projects = [root, .. references];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            string[] expected = ["M", "X", "XX", "Y", "YY", .. references.Select(r => r.Name)];
            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> X (PrivateAssets=All)
        //                      -> M -> X
        //      -> P2 (project) -> N -> M
        // M is chosen through P1 with X suppressed, then reached through N without suppressions, so X flows to Root.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ResolvedChildWithSuppressionsReachedWithout_WalksChildren(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("M", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0");
            p1.WithDependency(ResolverReference("X", privateAssets: true));
            p1.WithDependency(ResolverReference("M"));
            PackageSpec p2 = ResolverProject(pathContext, "P2", ["N"]);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p2);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo("M", "N", "X", "P1", "P2");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo("M", "N", "X", "P1", "P2");
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning) -> P (project) -> X (PrivateAssets=All)
        //                                               -> [U ->] T (centrally pinned) -> X
        // A centrally pinned transitive package is promoted to Root, so P's suppression of X does not apply to its children.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ResolverRegression_CentrallyPinnedTransitivePackageBelowSuppression_WalksSuppressedChild(bool pinChild, bool deep)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("T", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("U", "1.0.0", ("T", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("X", privateAssets: true));
            p.WithDependency(ResolverReference(deep ? "U" : "T"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            var centralVersions = new Dictionary<string, CentralPackageVersion>
            {
                ["T"] = new CentralPackageVersion("T", VersionRange.Parse("1.0.0"))
            };
            if (pinChild)
            {
                centralVersions["X"] = new CentralPackageVersion("X", VersionRange.Parse("1.0.0"));
            }
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = centralVersions
            };

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            string[] expected = deep ? ["T", "U", "X", "P"] : ["T", "X", "P"];
            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> K -> Q 1.0.0 ; Root -> A -> X 1.0.0 -> Q 2.0.0 ; Root -> B -> B2 -> B3 -> X 2.0.0
        // Q 2.0.0 evicts Q 1.0.0, then X 2.0.0 evicts X 1.0.0.  The eviction of Q 1.0.0 was made under X 1.0.0, so it must be undone and Q 1.0.0 chosen.
        [Fact]
        public async Task ResolverRegression_EvictionUnderEvictedItem_IsUndone()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("K", "1.0.0", ("Q", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("B2", "1.0.0")),
                ResolverPackage("B2", "1.0.0", ("B3", "1.0.0")),
                ResolverPackage("B3", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("Q", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Q", "1.0.0"),
                ResolverPackage("Q", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Project", ["K", "A", "B"]);

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal("K", "A", "B");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "Q").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "Q").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> K -> Q 1.0.0 ; Root -> P (Z private) -> X 1.0.0 -> Q 2.0.0 ; Root -> P2 (Q private) -> X [1.0.0, 3.0.0) ; Root -> B -> B2 -> B3 -> X 2.0.0
        // P2's range resolves to the same X 1.0.0 with different suppressions, so it replaces P's X.  Q 2.0.0 is only reached under P's range, and evicts Q 1.0.0.
        // When X 2.0.0 evicts X 1.0.0, the eviction of Q 1.0.0 made under the replaced range must be undone so that Q 1.0.0 is chosen.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_EvictionUnderReplacedRange_IsUndone(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("K", "1.0.0", ("Q", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("B2", "1.0.0")),
                ResolverPackage("B2", "1.0.0", ("B3", "1.0.0")),
                ResolverPackage("B3", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("Q", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Q", "1.0.0"),
                ResolverPackage("Q", "2.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithDependency(ResolverReference("X"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Q", privateAssets: true))
                .WithDependency(ResolverReference("X", "[1.0.0, 3.0.0)"));
            PackageSpec project = ResolverProject(pathContext, "Project", ["K", "B"]);
            project = reverseProjects ? project.WithTestProjectReference(p2).WithTestProjectReference(p) : project.WithTestProjectReference(p).WithTestProjectReference(p2);

            project.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath))
                .Should().Equal(reverseProjects ? ["P2", "P"] : ["P", "P2"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project, p, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project, p, p2);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "Q").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "Q").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P (Z private) -> X 1.0.0 -> Y ; Root -> P2 (Y private) -> X [1.0.0, 3.0.0) ; Root -> B -> B2 -> B3 -> X 2.0.0
        // P2's range resolves to the same X 1.0.0 with different suppressions, so it replaces P's X.  Y is only chosen under P's range, so it must be removed
        // when X 2.0.0 evicts X 1.0.0.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ChildChosenUnderReplacedRange_IsEvicted(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("B2", "1.0.0")),
                ResolverPackage("B2", "1.0.0", ("B3", "1.0.0")),
                ResolverPackage("B3", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithDependency(ResolverReference("X"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Y", privateAssets: true))
                .WithDependency(ResolverReference("X", "[1.0.0, 3.0.0)"));
            PackageSpec project = ResolverProject(pathContext, "Project", ["B"]);
            project = reverseProjects ? project.WithTestProjectReference(p2).WithTestProjectReference(p) : project.WithTestProjectReference(p).WithTestProjectReference(p2);

            project.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath))
                .Should().Equal(reverseProjects ? ["P2", "P"] : ["P", "P2"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project, p, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project, p, p2);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Y");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Y");
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> K -> {D -> E -> H 2.0.0, H 1.0.0} ; Root -> P (Z private) -> X 1.0.0 -> D ; Root -> P2 (W private) -> X [1.0.0, 3.0.0) ; Root -> B -> B2 -> X 2.0.0
        // H 2.0.0 is eclipsed by K's H 1.0.0, but D was also reached under both of X's ranges, which are alternate paths without K.  Once X 2.0.0 evicts X 1.0.0,
        // neither of those paths exists, so H 2.0.0 must not be queued under them.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathUnderReplacedRange_IsEvicted(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("K", "1.0.0", ("D", "1.0.0"), ("H", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("H", "2.0.0")),
                ResolverPackage("B", "1.0.0", ("B2", "1.0.0")),
                ResolverPackage("B2", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("H", "1.0.0"),
                ResolverPackage("H", "2.0.0"),
                ResolverPackage("W", "1.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithDependency(ResolverReference("X"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("W", privateAssets: true))
                .WithDependency(ResolverReference("X", "[1.0.0, 3.0.0)"));
            PackageSpec project = ResolverProject(pathContext, "Project", ["K", "B"]);
            project = reverseProjects ? project.WithTestProjectReference(p2).WithTestProjectReference(p) : project.WithTestProjectReference(p).WithTestProjectReference(p2);

            project.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath))
                .Should().Equal(reverseProjects ? ["P2", "P"] : ["P", "P2"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project, p, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project, p, p2);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "H").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "H").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0
        //           -> M -> C 2.0.0 -> Y
        //      -> P (project, Y PrivateAssets=All) -> [Q ->] M
        // C 2.0.0 is eclipsed by A below A, but is reached through P, where Y is eclipsed by P's private reference, so Y is not part of the graph.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathSuppressions_ApplyToRequeuedDescendants(bool throughQ)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("Y", privateAssets: true));
            p.WithDependency(ResolverReference(throughQ ? "Q" : "M"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(p);

            p.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "Y").SuppressParent.Should().Be(LibraryIncludeFlags.All);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Y");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Y");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0
        //           -> M -> N -> C 2.0.0 -> Z
        //      -> P (project, N PrivateAssets=All) -> M
        //      -> W (project, Z PrivateAssets=All) -> X -> Y -> C 2.0.0
        // N is eclipsed by P's private reference below P, so C 2.0.0 is not reached through P and is only reached through W, where Z is eclipsed.
        [Fact]
        public async Task ResolverRegression_AlternatePathSuppressingIntermediate_DoesNotRequeueDescendant()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("N", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0", ("Z", "1.0.0")),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("N", privateAssets: true));
            p.WithDependency(ResolverReference("M"));
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("Z", privateAssets: true));
            w.WithDependency(ResolverReference("X"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(p).WithTestProjectReference(w);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, w);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, w);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Z");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Z");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0
        //           -> M -> C 2.0.0 -> Z
        //      -> W (project, Z PrivateAssets=All) -> C 2.0.0
        // C 2.0.0 below M is eclipsed by A, so the same version reached through it does not replace W's C 2.0.0, where Z is eclipsed.
        [Fact]
        public async Task ResolverRegression_EclipsedSameVersion_DoesNotReplaceSuppressedChoice()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0", ("Z", "1.0.0")),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("Z", privateAssets: true));
            w.WithDependency(ResolverReference("C", "2.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(w);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, w);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, w);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Z");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Z");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0
        //           -> M -> C 2.0.0 -> Z
        //      -> P (project, C PrivateAssets=All) -> M
        //      -> W (project, Z PrivateAssets=All) -> X -> C 2.0.0
        // C 2.0.0 is eclipsed by A below M and by P's private reference below P, so it is only reached through W, where Z is eclipsed.
        [Fact]
        public async Task ResolverRegression_AlternatePathSuppressingItem_DoesNotReplaceSuppressedChoice()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0", ("Z", "1.0.0")),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.WithDependency(ResolverReference("C", privateAssets: true));
            p.WithDependency(ResolverReference("M"));
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("Z", privateAssets: true));
            w.WithDependency(ResolverReference("X"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]).WithTestProjectReference(p).WithTestProjectReference(w);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, w);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, w);

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Z");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "Z");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0 (package dependency, resolves to project C 1.0.0)
        //      -> W (project) -> C 1.0.0 (PackageReference, package C 1.0.0 exists)
        //      -> [V2 (project) ->] V1 (project) -> C (project, 1.0.0)
        // The project is chosen over the package with the same version, regardless of which is reached first.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageDependencyResolvedToProject_NotReplacedBySameVersionPackageReference(bool deeperProject)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec v1 = ProjectTestHelpers.GetPackageSpec("V1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec v2 = ProjectTestHelpers.GetPackageSpec("V2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(v1);
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("C", "1.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]);
            root = deeperProject ? root.WithTestProjectReference(v2).WithTestProjectReference(w) : root.WithTestProjectReference(w).WithTestProjectReference(v1);
            PackageSpec[] projects = deeperProject ? [root, c, v1, v2, w] : [root, c, v1, w];

            c.Version.Should().Be(NuGetVersion.Parse("1.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            legacy.Success.Should().BeTrue();
            LockFileTargetLibrary legacyC = legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            legacyC.Type.Should().Be(LibraryType.Project);
            legacyC.Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            result.Success.Should().BeTrue();
            LockFileTargetLibrary resultC = result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            resultC.Type.Should().Be(LibraryType.Project);
            resultC.Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C >= 1.0.0 (package dependency, resolves to project C 1.0.0)
        //      -> [V2 (project) ->] V1 (project) -> C (project, 1.0.0)
        //      -> [U2 (project) ->] W (project) -> C >= 1.0.0 (PackageReference), where only package C 2.0.0 exists
        // The package reference has the same range as A's dependency but resolves to 2.0.0, which is higher than the project, so the package wins.
        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, false, true, false)]
        [InlineData(false, true, false, false)]
        [InlineData(false, true, true, false)]
        [InlineData(true, false, false, false)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, false, false)]
        [InlineData(true, true, true, false)]
        [InlineData(false, false, false, true)]
        [InlineData(false, false, true, true)]
        [InlineData(true, true, false, true)]
        [InlineData(true, true, true, true)]
        public async Task ResolverRegression_PackageReferenceWithSameRangeAsProjectResolvedDependency_ChoosesHigherPackage(bool deeperProject, bool deeperPackage, bool packageFirst, bool unusedPruning)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "2.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec v1 = ProjectTestHelpers.GetPackageSpec("V1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec v2 = ProjectTestHelpers.GetPackageSpec("V2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(v1);
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("C", "1.0.0"));
            PackageSpec u2 = ProjectTestHelpers.GetPackageSpec("U2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);
            PackageSpec projectPath = deeperProject ? v2 : v1;
            PackageSpec packagePath = deeperPackage ? u2 : w;
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]);
            root = packageFirst ? root.WithTestProjectReference(packagePath).WithTestProjectReference(projectPath) : root.WithTestProjectReference(projectPath).WithTestProjectReference(packagePath);
            if (unusedPruning)
            {
                root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
                {
                    PackagesToPrune = new Dictionary<string, PrunePackageReference>
                    {
                        ["Unused"] = new PrunePackageReference("Unused", VersionRange.Parse("(,1.0.0]"))
                    }
                };
            }
            PackageSpec[] projects = [root, c, v1, w, .. (deeperProject ? new[] { v2 } : []), .. (deeperPackage ? new[] { u2 } : [])];

            c.Version.Should().Be(NuGetVersion.Parse("1.0.0"));
            root.TargetFrameworks.Single().PackagesToPrune.ContainsKey("Unused").Should().Be(unusedPruning);
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(packageFirst
                    ? [packagePath.RestoreMetadata.ProjectUniqueName, projectPath.RestoreMetadata.ProjectUniqueName]
                    : [projectPath.RestoreMetadata.ProjectUniqueName, packagePath.RestoreMetadata.ProjectUniqueName]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);
            await AssertReferencedAliasesMatchLegacyAsync(pathContext, legacy, "C", projects);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
            LockFileTargetLibrary legacyC = legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            legacyC.Type.Should().Be(LibraryType.Package);
            legacyC.Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
            LockFileTargetLibrary resultC = result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C");
            resultC.Type.Should().Be(LibraryType.Package);
            resultC.Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B -> A 1.0.0 -> X [1.0.0]
        //      -> C -> A 2.0.0
        //      -> M -> X 2.0.0
        //           -> N -> X [1.0.0, 1.5.0]
        //      -> P -> Y [1.0.0]
        //      -> Q -> Y [2.0.0]
        // A 2.0.0 evicts A 1.0.0, so its X [1.0.0] is not a conflict and doesn't suppress the NU1608 for N -> X. Only Y conflicts.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ConflictUnderEvictedParent_DoesNotSuppressUpperBoundWarning(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("A", "2.0.0")),
                ResolverPackage("A", "1.0.0", ("X", "[1.0.0]")),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("M", "1.0.0", ("X", "2.0.0"), ("N", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("X", "[1.0.0, 1.5.0]")),
                ResolverPackage("P", "1.0.0", ("Y", "[1.0.0]")),
                ResolverPackage("Q", "1.0.0", ("Y", "[2.0.0]")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Y", "2.0.0"));
            string[] roots = reverseRoots ? ["Q", "P", "M", "C", "B"] : ["B", "C", "M", "P", "Q"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string[] expected = ["A 2.0.0", "X 2.0.0", "Y 2.0.0"];
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1608 X", "NU1107 Y");
            legacy.LockFile.Targets.Single().Libraries.Where(l => l.Name is "A" or "X" or "Y").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1608 X", "NU1107 Y");
            result.LockFile.Targets.Single().Libraries.Where(l => l.Name is "A" or "X" or "Y").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> K -> L -> Y [2.0.0]
        //      -> G1 -> H
        //      -> G2 -> H
        //      -> P -> Y [1.0.0]
        //      -> Q -> Y [2.0.0]
        //      -> P2 -> Z [1.0.0]
        //      -> Q2 -> Z [2.0.0]
        // Y and Z both conflict, but only the conflict on the first declared package is reported, along with the first path to each version.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_MultipleConflicts_ReportsFirstConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("K", "1.0.0", ("L", "1.0.0")),
                ResolverPackage("L", "1.0.0", ("Y", "[2.0.0]")),
                ResolverPackage("G1", "1.0.0", ("H", "1.0.0")),
                ResolverPackage("G2", "1.0.0", ("H", "1.0.0")),
                ResolverPackage("H", "1.0.0"),
                ResolverPackage("P", "1.0.0", ("Y", "[1.0.0]")),
                ResolverPackage("Q", "1.0.0", ("Y", "[2.0.0]")),
                ResolverPackage("P2", "1.0.0", ("Z", "[1.0.0]")),
                ResolverPackage("Q2", "1.0.0", ("Z", "[2.0.0]")),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Y", "2.0.0"),
                ResolverPackage("Z", "1.0.0"),
                ResolverPackage("Z", "2.0.0"));
            string[] roots = reverseRoots ? ["Q2", "P2", "Q", "P", "G2", "G1", "K"] : ["K", "G1", "G2", "P", "Q", "P2", "Q2"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string expectedMessage = reverseRoots
                ? string.Join(
                    $" {Environment.NewLine}",
                    "NU1107 Version conflict detected for Z. Install/reference Z 2.0.0 directly to project Root to resolve this issue.",
                    " Root -> Q2 1.0.0 -> Z (= 2.0.0)",
                    " Root -> P2 1.0.0 -> Z (= 1.0.0).")
                : string.Join(
                    $" {Environment.NewLine}",
                    "NU1107 Version conflict detected for Y. Install/reference Y 2.0.0 directly to project Root to resolve this issue.",
                    " Root -> K 1.0.0 -> L 1.0.0 -> Y (= 2.0.0)",
                    " Root -> P 1.0.0 -> Y (= 1.0.0).");
            string[] expected = ["Y 2.0.0", "Z 2.0.0"];
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => $"{m.Code} {m.Message}").Should().Equal(expectedMessage);
            legacy.LockFile.Targets.Single().Libraries.Where(l => l.Name is "Y" or "Z").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => $"{m.Code} {m.Message}").Should().Equal(expectedMessage);
            result.LockFile.Targets.Single().Libraries.Where(l => l.Name is "Y" or "Z").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            ValidateRestoreResults(result, legacy);

            var legacyConflicts = legacy.RestoreGraphs.Single().AnalyzeResult.VersionConflicts;
            var newConflicts = result.RestoreGraphs.Single().AnalyzeResult.VersionConflicts;
            legacyConflicts.Should().HaveCount(2);
            newConflicts.Select(c => (Selected: GetPath(c.Selected), Conflicting: GetPath(c.Conflicting)))
                .Should().BeEquivalentTo(legacyConflicts.Select(c => (Selected: GetPath(c.Selected), Conflicting: GetPath(c.Conflicting))));

            static string GetPath(GraphNode<RemoteResolveResult> node)
            {
                var path = new List<string>();
                for (GraphNode<RemoteResolveResult>? current = node; current != null; current = current.OuterNode)
                {
                    path.Add($"{current.Key.Name}/{current.Item?.Key.Version}");
                }
                path.Reverse();
                return string.Join(" -> ", path);
            }
        }

        // Root -> P -> X [1.0.0]; Root -> Q -> X [1.0.0]; Root -> R -> X [2.0.0].
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_RepeatedConflict_ReportsEachConflictingPath(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("X", "[1.0.0]")),
                ResolverPackage("Q", "1.0.0", ("X", "[1.0.0]")),
                ResolverPackage("R", "1.0.0", ("X", "[2.0.0]")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"));
            string[] roots = reverseRoots ? ["R", "Q", "P"] : ["P", "Q", "R"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1107);
            result.Success.Should().BeFalse();
            ValidateRestoreResults(result, legacy);
            var legacyConflicts = legacy.RestoreGraphs.Single().AnalyzeResult.VersionConflicts;
            var newConflicts = result.RestoreGraphs.Single().AnalyzeResult.VersionConflicts;
            legacyConflicts.Should().HaveCount(2);
            newConflicts.Select(c => (c.Selected.GetPathWithLastRange(), c.Conflicting.GetPathWithLastRange()))
                .Should().Equal(legacyConflicts.Select(c => (c.Selected.GetPathWithLastRange(), c.Conflicting.GetPathWithLastRange())));
            foreach (VersionConflictResult<RemoteResolveResult> conflict in newConflicts)
            {
                conflict.Selected.Disposition.Should().Be(Disposition.Accepted);
                conflict.Conflicting.Disposition.Should().Be(Disposition.Rejected);
            }
        }

        // Root -> P -> A -> B -> A; Root -> Q -> A -> B -> A.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_RepeatedCycle_ReportsEachCyclePath(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("A", "1.0.0")));
            string[] roots = reverseRoots ? ["Q", "P"] : ["P", "Q"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            ValidateRestoreResults(result, legacy);
            var legacyCycles = legacy.RestoreGraphs.Single().AnalyzeResult.Cycles;
            var newCycles = result.RestoreGraphs.Single().AnalyzeResult.Cycles;
            legacyCycles.Should().HaveCount(2);
            newCycles.Select(c => c.GetPath()).Should().Equal(legacyCycles.Select(c => c.GetPath()));
            foreach (GraphNode<RemoteResolveResult> cycle in newCycles)
            {
                cycle.Disposition.Should().Be(Disposition.Cycle);
                for (GraphNode<RemoteResolveResult>? parent = cycle.OuterNode; parent != null; parent = parent.OuterNode)
                {
                    parent.Disposition.Should().Be(Disposition.Accepted);
                }
            }
        }

        // Root -> repeated diamonds -> X 2.0.0, Root -> X 1.0.0, Root -> Z -> W -> Z.
        [Theory]
        [InlineData(4)]
        [InlineData(8)]
        public async Task ResolverRegression_RepeatedDiamondsWithCycle_PreserveDowngradePaths(int depth)
        {
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext>
            {
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Z", "1.0.0", ("W", "1.0.0")),
                ResolverPackage("W", "1.0.0", ("Z", "1.0.0"))
            };
            for (int level = 0; level < depth; level++)
            {
                foreach (string side in new[] { "A", "B" })
                {
                    packages.Add(level + 1 < depth
                        ? ResolverPackage($"{side}{level}", "1.0.0", ($"A{level + 1}", "1.0.0"), ($"B{level + 1}", "1.0.0"))
                        : ResolverPackage($"{side}{level}", "1.0.0", ("X", "2.0.0")));
                }
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec project = ResolverProject(pathContext, "Root", ["A0", "B0", "X", "Z"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            ValidateRestoreResults(result, legacy);
            legacy.RestoreGraphs.Single().AnalyzeResult.Downgrades.Should().HaveCount(1 << depth);
            result.RestoreGraphs.Single().AnalyzeResult.Downgrades.Select(d => d.DowngradedFrom.GetPathWithLastRange())
                .Should().Equal(legacy.RestoreGraphs.Single().AnalyzeResult.Downgrades.Select(d => d.DowngradedFrom.GetPathWithLastRange()));
        }

        [Fact]
        public async Task ResolverRegression_CancellationAfterResolve_StopsAnalysis()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("A", "1.0.0")));
            PackageSpec project = ResolverProject(pathContext, "Root", ["A"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            ValidateRestoreResults(result, legacy);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var listener = new ResolverWorkListener
            {
                OnCompleted = e =>
                {
                    if (Equals(e.Payload![0], project.FilePath))
                    {
                        cancellation.Cancel();
                    }
                }
            };
            Func<Task> action = async () => await new RestoreCommand(
                ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), project)).ExecuteAsync(cancellation.Token);

            await action.Should().ThrowAsync<OperationCanceledException>();
            listener.Completed.Where(e => Equals(e.Payload![0], project.FilePath)).Should().ContainSingle();
        }

        // Root -> A -> E 1.0.0 (rejected)
        //      -> B -> F -> E 2.0.0 -> U 3.0.0 (missing)
        //      -> C -> D -> V 3.0.0 (missing)
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedDiagnosticsFollowAcceptedGraphOrder(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("V", "3.0.0")),
                ResolverPackage("E", "1.0.0"),
                ResolverPackage("E", "2.0.0", ("U", "3.0.0")),
                ResolverPackage("F", "1.0.0", ("E", "2.0.0")),
                ResolverPackage("U", "1.0.0"),
                ResolverPackage("V", "1.0.0"));
            string[] roots = reverseRoots ? ["C", "B", "A"] : ["A", "B", "C"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.RestoreGraphs.Single().Unresolved.Select(d => d.Name).Should().Equal("V", "U");
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1102, NuGetLogCode.NU1102);
                r.LogMessages.Select(m => m.LibraryId).Should().Equal("V", "U");
                r.LockFile.LogMessages.Select(m => m.LibraryId).Should().Equal("V", "U");
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}")
                    .Should().BeEquivalentTo("A/1.0.0", "B/1.0.0", "C/1.0.0", "D/1.0.0", "E/2.0.0", "F/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> B -> F 1.0.0 -> G (1.0.0,)
        //      -> C -> F 2.0.0 -> G 1.5.0
        // Only G 2.0.0 exists, so both F versions produce a missing-minimum warning.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_MissingMinimumWarningsFollowBreadthFirstOrder(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("F", "2.0.0")),
                ResolverPackage("F", "1.0.0", ("G", "(1.0.0,)")),
                ResolverPackage("F", "2.0.0", ("G", "1.5.0")),
                ResolverPackage("G", "2.0.0"));
            string[] roots = reverseRoots ? ["C", "A"] : ["A", "C"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1602);
                r.LogMessages.Select(m => m.Message).Should().SatisfyRespectively(
                    message => message.Should().StartWith("F 2.0.0"),
                    message => message.Should().StartWith("F 1.0.0"));
                r.LockFile.LogMessages.Select(m => m.Message).Should().Equal(r.LogMessages.Select(m => m.Message));
                r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "F").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
                r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "G").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P -> E 1.0.0 (rejected) and C 1.0.0 -> Y [1.0.0, 2.0.0)
        //      -> Q -> E 2.0.0 -> X [1.0.0, 2.0.0)
        //      -> X 2.0.0 and Y 2.0.0
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UpperBoundWarningsFollowAcceptedGraphOrder(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext packageP = ResolverPackage("P", "1.0.0", ("E", "1.0.0"), ("C", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                packageP,
                ResolverPackage("Q", "1.0.0", ("E", "2.0.0")),
                ResolverPackage("E", "1.0.0"),
                ResolverPackage("E", "2.0.0", ("X", "[1.0.0, 2.0.0)")),
                ResolverPackage("C", "1.0.0", ("Y", "[1.0.0, 2.0.0)")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "2.0.0"));

            using (var packageReader = new PackageArchiveReader(filePath: Path.Combine(pathContext.PackageSource, packageP.PackageName)))
            {
                packageReader.GetPackageDependencies().Single().Packages.Select(dependency => dependency.Id).Should().Equal("E", "C");
            }

            PackageSpec project = ResolverProject(pathContext, "Root", reverseRoots ? ["Q", "P"] : ["P", "Q"]);
            project.WithDependency(ResolverReference("X", "2.0.0"));
            project.WithDependency(ResolverReference("Y", "2.0.0"));
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name)
                .Should().Equal(reverseRoots ? ["Q", "P", "X", "Y"] : ["P", "Q", "X", "Y"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);
            string[] expectedOrder = reverseRoots ? ["X", "Y"] : ["Y", "X"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608, NuGetLogCode.NU1608);
                r.LogMessages.Select(m => m.LibraryId).Should().Equal(expectedOrder);
                r.LockFile.LogMessages.Select(m => m.LibraryId).Should().Equal(expectedOrder);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}")
                    .Should().BeEquivalentTo("P/1.0.0", "Q/1.0.0", "E/2.0.0", "C/1.0.0", "X/2.0.0", "Y/2.0.0");
            }

            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> B -> D 4.0.0
        //                -> A
        //      -> D 3.0.0
        //      -> F -> D [1.0.0, 2.0.0)
        // The downgraded D 4.0.0 under the cycle is not part of the cycle, so the NU1608 for F -> D is still reported.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DowngradeBelowCycle_ReportsUpperBoundWarning(bool reverseDependencies)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext b = reverseDependencies
                ? ResolverPackage("B", "1.0.0", ("A", "1.0.0"), ("D", "4.0.0"))
                : ResolverPackage("B", "1.0.0", ("D", "4.0.0"), ("A", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                b,
                ResolverPackage("F", "1.0.0", ("D", "[1.0.0, 2.0.0)")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "3.0.0"),
                ResolverPackage("D", "4.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["A", "F"]);
            project.WithDependency(ResolverReference("D", "3.0.0"));

            b.Dependencies.Select(d => d.Id).Should().Equal(reverseDependencies ? ["A", "D"] : ["D", "A"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1608 D", "NU1108 A");
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1608 D", "NU1108 A");
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "D").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X -> C 1.* (resolves 1.9.0)
        //           -> C 1.1.0 (resolves 1.3.0)
        //           -> V -> C [1.2.0, 1.4.0]
        // The floating C 1.* wins, so C 1.9.0 is selected, and V's C is outside its range.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_FloatingSiblingDeclaration_ReportsUpperBoundWarning(bool reverseDeclarations)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = reverseDeclarations
                ? ResolverPackage("X", "1.0.0", ("C", "1.1.0"), ("C", "1.*"), ("V", "1.0.0"))
                : ResolverPackage("X", "1.0.0", ("C", "1.*"), ("C", "1.1.0"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                ResolverPackage("V", "1.0.0", ("C", "[1.2.0, 1.4.0]")),
                ResolverPackage("C", "1.3.0"),
                ResolverPackage("C", "1.9.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["X"]);

            x.Dependencies.First().Version.Should().Be(reverseDeclarations ? "1.1.0" : "1.*");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1608);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.9.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.9.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X -> C 1.0.5
        //           -> C (1.0.5, ) (resolves 1.3.0)
        //           -> V -> C [1.2.0, 1.4.0]
        // The exclusive range resolves the higher C 1.3.0, which wins and satisfies V's range, so there is no downgrade.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ExclusiveSiblingDeclarationWithinUpperBound_IsNotDowngrade(bool reverseDeclarations)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = reverseDeclarations
                ? ResolverPackage("X", "1.0.0", ("C", "(1.0.5, )"), ("C", "1.0.5"), ("V", "1.0.0"))
                : ResolverPackage("X", "1.0.0", ("C", "1.0.5"), ("C", "(1.0.5, )"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                ResolverPackage("V", "1.0.0", ("C", "[1.2.0, 1.4.0]")),
                ResolverPackage("C", "1.0.5"),
                ResolverPackage("C", "1.3.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["X"]);

            x.Dependencies.First().Version.Should().Be(reverseDeclarations ? "(1.0.5, )" : "1.0.5");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1602);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.3.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1602);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.3.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> C 1.0.0 (resolves 2.0.0 when 1.0.0 is unavailable)
        //      -> X -> C 2.0.0
        //           -> C 3.0.0
        //           -> V -> C 3.0.0
        // Both C dependencies of X are potentially downgraded leaves at the same depth. X's first
        // C declaration determines whether V -> C is a potential downgrade or is eclipsed.
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task ResolverRegression_DowngradedSiblingLeaves_MatchLegacy(bool reverseRoots, bool reverseSiblings, bool missingLowerVersion)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = reverseSiblings
                ? ResolverPackage("X", "1.0.0", ("C", "3.0.0"), ("C", "2.0.0"), ("V", "1.0.0"))
                : ResolverPackage("X", "1.0.0", ("C", "2.0.0"), ("C", "3.0.0"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                ResolverPackage("V", "1.0.0", ("C", "3.0.0")),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("C", "3.0.0"));
            if (!missingLowerVersion)
            {
                await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("C", "1.0.0"));
            }

            string[] roots = reverseRoots ? ["X", "C"] : ["C", "X"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);
            using (var packageReader = new PackageArchiveReader(filePath: Path.Combine(pathContext.PackageSource, x.PackageName)))
            {
                packageReader.GetPackageDependencies().Single().Packages.Select(d => $"{d.Id} {d.VersionRange}")
                    .Should().Equal(reverseSiblings ? ["C [3.0.0, )", "C [2.0.0, )", "V [1.0.0, )"] : ["C [2.0.0, )", "C [3.0.0, )", "V [1.0.0, )"]);
            }

            List<Disposition> siblingDispositions = new();
            List<string> downgradePaths = new();
            bool deeperLeafExists = false;
            RestoreRequest request = ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), project.Clone());
            RestoreResult result = await ExecuteCheckingLegacyTreesAsync(request, observeTree: tree =>
            {
                GraphNode<RemoteResolveResult> xNode = tree.InnerNodes.Single(node => node.Key.Name == "X");
                siblingDispositions.AddRange(xNode.InnerNodes.Where(node => node.Key.Name == "C").Select(node => node.Disposition));
                deeperLeafExists = xNode.InnerNodes.Single(node => node.Key.Name == "V").InnerNodes
                    .Any(node => node.Key.Name == "C" && node.Disposition == Disposition.PotentiallyDowngraded);
            }, observeDowngrades: downgrades => downgradePaths.AddRange(downgrades.Select(d => d.DowngradedFrom.GetPathWithLastRange())));
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            siblingDispositions.Should().Equal(Disposition.PotentiallyDowngraded, Disposition.PotentiallyDowngraded);
            deeperLeafExists.Should().Be(!reverseSiblings);
            downgradePaths.Should().Contain(path => path.Contains("X 1.0.0 -> C (>= 3.0.0)"));
            if (reverseSiblings)
            {
                downgradePaths.Should().NotContain(path => path.Contains("V 1.0.0 -> C (>= 3.0.0)"));
            }
            else
            {
                downgradePaths.Should().Contain(path => path.Contains("V 1.0.0 -> C (>= 3.0.0)"));
            }
            if (missingLowerVersion)
            {
                downgradePaths.Should().NotContain(path => path.Contains("X 1.0.0 -> C (>= 2.0.0)"));
            }
            else
            {
                downgradePaths.Should().Contain(path => path.Contains("X 1.0.0 -> C (>= 2.0.0)"));
            }
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().Contain(m => m.Code == NuGetLogCode.NU1605 && m.LibraryId == "C");
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse(missingLowerVersion ? "2.0.0" : "1.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().Contain(m => m.Code == NuGetLogCode.NU1605 && m.LibraryId == "C");
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse(missingLowerVersion ? "2.0.0" : "1.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> C 1.0.0 -> X -> C 2.0.0 (cycle)
        //                       -> V -> C 3.0.0 (potential downgrade)
        // The cycle leaf is removed before the deeper downgrade is analyzed.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CycleLeafBesideDowngradePath_MatchesLegacy(bool reverseSiblings)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = reverseSiblings
                ? ResolverPackage("X", "1.0.0", ("V", "1.0.0"), ("C", "2.0.0"))
                : ResolverPackage("X", "1.0.0", ("C", "2.0.0"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("C", "3.0.0"),
                x,
                ResolverPackage("V", "1.0.0", ("C", "3.0.0")));
            PackageSpec project = ResolverProject(pathContext, "Root", ["C"]);
            using (var packageReader = new PackageArchiveReader(filePath: Path.Combine(pathContext.PackageSource, x.PackageName)))
            {
                packageReader.GetPackageDependencies().Single().Packages.Select(d => d.Id).Should().Equal(reverseSiblings ? ["V", "C"] : ["C", "V"]);
            }

            List<Disposition> dispositions = new();
            RestoreRequest request = ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), project.Clone());
            RestoreResult result = await ExecuteCheckingLegacyTreesAsync(request, observeTree: tree =>
            {
                GraphNode<RemoteResolveResult> c = tree.InnerNodes.Single(node => node.Key.Name == "C");
                GraphNode<RemoteResolveResult> xNode = c.InnerNodes.Single(node => node.Key.Name == "X");
                dispositions.Add(xNode.InnerNodes.Single(node => node.Key.Name == "C").Disposition);
                dispositions.Add(xNode.InnerNodes.Single(node => node.Key.Name == "V").InnerNodes.Single(node => node.Key.Name == "C").Disposition);
            });
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            dispositions.Should().Equal(Disposition.Cycle, Disposition.PotentiallyDowngraded);
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> A1 [-> A2] -> A
        //      -> B -> B1 -> B
        // Only one cycle is reported. When the A cycle is longer, the shallower B cycle is reported regardless of declaration order;
        // when both cycles have the same depth, the first declared one is reported.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ResolverRegression_MultipleCycles_ReportsShallowerCycle(bool reverseRoots, bool sameDepth)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("A1", "1.0.0")),
                ResolverPackage("A1", "1.0.0", (sameDepth ? "A" : "A2", "1.0.0")),
                ResolverPackage("A2", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("B1", "1.0.0")),
                ResolverPackage("B1", "1.0.0", ("B", "1.0.0")));
            PackageSpec project = ResolverProject(pathContext, "Root", reverseRoots ? ["B", "A"] : ["A", "B"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "B" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string cycle = sameDepth && !reverseRoots ? "A 1.0.0 -> A1 1.0.0 -> A" : "B 1.0.0 -> B1 1.0.0 -> B";
            string expectedMessage = $"NU1108 Cycle detected. {Environment.NewLine}  Root -> {cycle} (>= 1.0.0).";
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => $"{m.Code} {m.Message}").Should().Equal(expectedMessage);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => $"{m.Code} {m.Message}").Should().Equal(expectedMessage);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X -> C 1.0.0 (resolves 3.0.0)
        //           -> C 3.0.0
        //           -> V -> C [2.0.0, 2.5.0]
        // Only C 3.0.0 exists, so both declarations resolve it and there is no downgrade, only the NU1608 for V.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SiblingDeclarationsResolvedToSameVersion_IsNotDowngrade(bool reverseDeclarations)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = reverseDeclarations
                ? ResolverPackage("X", "1.0.0", ("C", "3.0.0"), ("C", "1.0.0"), ("V", "1.0.0"))
                : ResolverPackage("X", "1.0.0", ("C", "1.0.0"), ("C", "3.0.0"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                ResolverPackage("V", "1.0.0", ("C", "[2.0.0, 2.5.0]")),
                ResolverPackage("C", "3.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["X"]);

            x.Dependencies.First().Version.Should().Be(reverseDeclarations ? "3.0.0" : "1.0.0");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1608);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X -> C 1.0.0
        //           -> C 3.0.0
        //           -> V -> C [2.0.0, 2.5.0]
        // C 3.0.0 evicts the sibling C 1.0.0, so there is no downgrade, only the NU1608 for V.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_LowerSiblingDeclarationEvicted_IsNotDowngrade(bool reverseDeclarations)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = reverseDeclarations
                ? ResolverPackage("X", "1.0.0", ("C", "3.0.0"), ("C", "1.0.0"), ("V", "1.0.0"))
                : ResolverPackage("X", "1.0.0", ("C", "1.0.0"), ("C", "3.0.0"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                ResolverPackage("V", "1.0.0", ("C", "[2.0.0, 2.5.0]")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "3.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["X"]);

            x.Dependencies.First().Version.Should().Be(reverseDeclarations ? "3.0.0" : "1.0.0");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X -> C 1.0.0
        //           -> C 3.0.0
        //           -> C 1.5.0
        //           -> V -> C [2.0.0, 2.5.0]
        // The last lower declaration C 1.5.0 is evicted by C 3.0.0, so there is no downgrade, only the NU1608 for V.
        [Fact]
        public async Task ResolverRegression_LastLowerSiblingDeclarationEvicted_IsNotDowngrade()
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext x = ResolverPackage("X", "1.0.0", ("C", "1.0.0"), ("C", "3.0.0"), ("C", "1.5.0"), ("V", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                x,
                ResolverPackage("V", "1.0.0", ("C", "[2.0.0, 2.5.0]")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "1.5.0"),
                ResolverPackage("C", "3.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["X"]);

            x.Dependencies.Select(d => $"{d.Id} {d.Version}").Should().Equal("C 1.0.0", "C 3.0.0", "C 1.5.0", "V 1.0.0");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A 1.0.0
        //      -> E 1.0.0
        //      -> B -> A 2.0.0
        //           -> C 1.0.0 -> E 2.0.0
        //      -> D -> C 2.0.0
        // C 2.0.0 rejects C 1.0.0, so only the downgrade of A under B is reported and the downgrade of E under the rejected C 1.0.0 is not.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DowngradeBelowRejectedItem_IsNotReported(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0"),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("B", "1.0.0", ("A", "2.0.0"), ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("E", "2.0.0")),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("D", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("E", "1.0.0"),
                ResolverPackage("E", "2.0.0"));
            string[] roots = reverseRoots ? ["D", "B", "E", "A"] : ["A", "E", "B", "D"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string[] expected = ["A 1.0.0", "B 1.0.0", "C 2.0.0", "D 1.0.0", "E 1.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1605 A");
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal("NU1605 A");
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> S -> S
        // or
        // Root -> Root (package)
        // A package that depends on itself, or a project that references a package with its own name, is a cycle.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SelfDependency_ReportsNU1108(bool referenceProjectName)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("S", "1.0.0", ("S", "1.0.0")),
                ResolverPackage("Root", "1.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", [referenceProjectName ? "Root" : "S"]);

            project.TargetFrameworks.Single().Dependencies.Single().Name.Should().Be(referenceProjectName ? project.Name : "S");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string[] expected = referenceProjectName ? [] : ["S 1.0.0"];
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> W (project) -> Z 1.0.0 (PrivateAssets=All)
        //                     -> A -> Z 2.0.0
        // W's private Z 1.0.0 eclipses A's Z 2.0.0 but doesn't flow to Root, so Z is not in Root's graph and nothing is downgraded.
        [Fact]
        public async Task ResolverRegression_PrivateDeclarationEclipsesTransitiveDeclaration_IsNotDowngrade()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("Z", "2.0.0")),
                ResolverPackage("Z", "1.0.0"),
                ResolverPackage("Z", "2.0.0"));
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w.WithDependency(ResolverReference("Z", privateAssets: true));
            w.WithDependency(ResolverReference("A"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);

            w.TargetFrameworks.Single().Dependencies.First().SuppressParent.Should().Be(LibraryIncludeFlags.All);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, w);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, w);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("A 1.0.0", "W 1.0.0");
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("A 1.0.0", "W 1.0.0");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> A1 -> D 2.0.0
        //      -> B2 -> F 2.0.0
        //      -> B -> E 2.0.0
        //      -> D 1.0.0
        //      -> E 1.0.0
        //      -> F 1.0.0
        // Each of D, E and F is downgraded, and the downgrades are reported in the same order as legacy.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_MultipleDowngrades_ReportedInLegacyOrder(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("A1", "1.0.0")),
                ResolverPackage("A1", "1.0.0", ("D", "2.0.0")),
                ResolverPackage("B", "1.0.0", ("E", "2.0.0")),
                ResolverPackage("B2", "1.0.0", ("F", "2.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("E", "1.0.0"),
                ResolverPackage("E", "2.0.0"),
                ResolverPackage("F", "1.0.0"),
                ResolverPackage("F", "2.0.0"));
            string[] roots = reverseRoots ? ["F", "E", "D", "B", "B2", "A"] : ["A", "B2", "B", "D", "E", "F"];
            PackageSpec project = ResolverProject(pathContext, "Root", roots);

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            string[] expectedMessages = reverseRoots ? ["NU1605 E", "NU1605 F", "NU1605 D"] : ["NU1605 F", "NU1605 E", "NU1605 D"];
            string[] expected = ["D 1.0.0", "E 1.0.0", "F 1.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal(expectedMessages);
            legacy.LockFile.Targets.Single().Libraries.Where(l => l.Name is "D" or "E" or "F").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => $"{m.Code} {m.LibraryId}").Should().Equal(expectedMessages);
            result.LockFile.Targets.Single().Libraries.Where(l => l.Name is "D" or "E" or "F").Select(l => $"{l.Name} {l.Version}").Should().Equal(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B -> A 1.0.0 -> R 1.0.0 -> P 1.0.0
        //      -> C -> A 2.0.0
        // R and P are centrally pinned to 2.0.0 with transitive pinning. A 2.0.0 evicts A 1.0.0, so neither pin is in the graph.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PinUnderEvictedParent_IsNotSelected(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("A", "2.0.0")),
                ResolverPackage("A", "1.0.0", ("R", "1.0.0")),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("R", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("R", "2.0.0", ("P", "1.0.0")),
                ResolverPackage("P", "1.0.0"),
                ResolverPackage("P", "2.0.0"));
            string[] roots = reverseRoots ? ["C", "B"] : ["B", "C"];
            string dependencies = string.Join(", ", roots.Select(r => $@"""{r}"": {{ ""version"": ""1.0.0"", ""target"": ""Package"", ""versionCentrallyManaged"": true }}"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, $$"""
                {
                  "restore": { "centralPackageVersionsManagementEnabled": true, "CentralPackageTransitivePinningEnabled": true },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { {{dependencies}} },
                      "centralPackageVersions": { "B": "1.0.0", "C": "1.0.0", "R": "2.0.0", "P": "2.0.0" }
                    }
                  }
                }
                """);

            project.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();
            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("A 2.0.0", "B 1.0.0", "C 1.0.0");
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("A 2.0.0", "B 1.0.0", "C 1.0.0");
            ValidateRestoreResults(result, legacy);
        }

        // Project -> C 1.0.0 -> D (, 2.0.0]
        //         -> D 3.0.0
        // The range without a lower bound is a potential downgrade from 0.0.0, which legacy reports alongside NU1608.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UpperOnlyRangeBelowDirectReference_ReportsDowngradeFromZero(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "1.0.0", ("D", "(, 2.0.0]")),
                ResolverPackage("D", "3.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            LibraryDependency[] dependencies = [ResolverReference("C"), ResolverReference("D", "3.0.0")];
            foreach (LibraryDependency dependency in reverseRoots ? Enumerable.Reverse(dependencies) : dependencies)
            {
                project.WithDependency(dependency);
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["D", "C"] : ["C", "D"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1608, NuGetLogCode.NU1605]);
                r.LogMessages.Single(m => m.Code == NuGetLogCode.NU1605).Message.Should().Contain("D from 0.0.0 to 3.0.0");
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("C/1.0.0", "D/3.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Project -> D [1.0.0, 2.0.0)
        //         -> B 1.0.0 -> D 1.5.0
        // No version of D exists, so D is unresolved, but legacy still reports the downgrade between the declared versions.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedPackage_ReportsDowngrade(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("D", "1.5.0")));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            LibraryDependency[] dependencies = [ResolverReference("D", "[1.0.0, 2.0.0)"), ResolverReference("B")];
            foreach (LibraryDependency dependency in reverseRoots ? Enumerable.Reverse(dependencies) : dependencies)
            {
                project.WithDependency(dependency);
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "D"] : ["D", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1101, NuGetLogCode.NU1605]);
                r.LogMessages.Single(m => m.Code == NuGetLogCode.NU1605).Message.Should().Contain("D from 1.5.0 to 1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, E 1.0.0) -> Intermediate -> A 1.0.0 -> E 1.0.0 -> F 1.0.0 -> G 2.0.0
        //                                     -> G 1.0.0 (PrivateAssets=All)
        // With transitive pinning, E is promoted to Root, so Intermediate's suppression of G does not apply below it and G 2.0.0 flows to Root.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PinnedPackageBelowPrivateAssetsParent_DoesNotInheritSuppressions(bool pinning)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("F", "1.0.0", ("G", "2.0.0")),
                ResolverPackage("G", "1.0.0"),
                ResolverPackage("G", "2.0.0"));
            PackageSpec intermediate = ProjectTestHelpers.GetPackageSpec("Intermediate", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("A"))
                .WithDependency(ResolverReference("G", privateAssets: true));
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(
                "Root", pathContext.SolutionRoot, $$"""
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": {{(pinning ? "true" : "false")}}
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "E": "1.0.0" }
                    }
                  }
                }
                """).WithTestProjectReference(intermediate);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, intermediate);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, intermediate);

            string[] expected = pinning ? ["A/1.0.0", "E/1.0.0", "F/1.0.0", "G/2.0.0", "Intermediate/1.0.0"] : ["A/1.0.0", "E/1.0.0", "F/1.0.0", "Intermediate/1.0.0"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(expected);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> [P2 -> B 1.0.0 (PackageReference)]
        //      -> P1 -> B (project, 1.0.0)
        //      [-> P2 -> B 1.0.0 (PackageReference)]
        // or Root -> B 1.0.0 (PackageReference)
        //         -> P1 -> B (project, 1.0.0)
        // A project beats a package with the same version, regardless of which is reached first.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task ResolverRegression_ProjectAndPackageWithSameVersion_ChoosesProject(bool direct, bool packageFirst)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("B", "1.0.0"));
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(b);
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("B"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec[] projects;
            if (direct)
            {
                root = root.WithDependency(ResolverReference("B")).WithTestProjectReference(p1);
                projects = [root, p1, b];
            }
            else
            {
                root = packageFirst ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
                projects = [root, p1, p2, b];
            }

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                LockFileTargetLibrary resolvedB = r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "B");
                resolvedB.Type.Should().Be(LibraryType.Project);
                r.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Type == LibraryType.Package);
            }
            ValidateRestoreResults(result, legacy);
            AssertExposedGraphMatchesLegacy(legacy, result);
            fallbackGraphs.Should().BeEmpty();
        }

        // C (CPM with transitive pinning: E 1.5.0, F 2.0.0) -> E 1.5.0 -> F 2.0.0
        //                                                   -> [Q ->] F (project)
        // Like legacy, the pin only allows a package, so the package wins over the deeper project F. When C references project F directly, the
        // project replaces the central package version, so F is not pinned and the transitive dependency is eclipsed by the project.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PinnedTransitiveDependencyWithSameNameAsProject_ResolvesPackageUnlessReferencedDirectly(bool direct)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("E", "1.5.0", ("F", "2.0.0")),
                ResolverPackage("F", "2.0.0"));
            PackageSpec f = ProjectTestHelpers.GetPackageSpec("F", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(f);
            PackageSpec c = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("C", pathContext.SolutionRoot, """
                {
                  "restore": { "centralPackageVersionsManagementEnabled": true, "CentralPackageTransitivePinningEnabled": true },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "E": { "version": "1.5.0", "target": "Package", "versionCentrallyManaged": true } },
                      "centralPackageVersions": { "E": "1.5.0", "F": "2.0.0" }
                    }
                  }
                }
                """).WithTestProjectReference(direct ? f : q);
            PackageSpec[] projects = direct ? [c, f] : [c, q, f];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            string[] expected = direct ? ["package:E/1.5.0", "project:F/1.0.0"] : ["package:E/1.5.0", "package:F/2.0.0", "project:Q/1.0.0"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(expected);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM with transitive pinning: A 2.0.0, D 2.0.0) -> A 2.0.0 -> E 1.5.0 -> F 1.0.0
        //                                                                  -> C 2.0.0 -> E 3.0.0 (missing)
        //                                                                  -> D 1.0.0 (pinned to 2.0.0) -> E [2.0.0]
        // The pinned D is a root dependency, so its E [2.0.0] evicts A's E 1.5.0.  E 3.0.0 is still eclipsed by A's declaration of E, regardless of the order A declares them.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DependencyEclipsedByEvictedDeclaration_IsNotChosen(bool pinnedDependencyFirst)
        {
            using var pathContext = new SimpleTestPathContext();
            (string Id, string Range)[] dependencies = [("E", "1.5.0"), ("C", "2.0.0"), ("D", "1.0.0")];
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "2.0.0", pinnedDependencyFirst ? Enumerable.Reverse(dependencies).ToArray() : dependencies),
                ResolverPackage("C", "2.0.0", ("E", "3.0.0")),
                ResolverPackage("D", "2.0.0", ("E", "[2.0.0]")),
                ResolverPackage("E", "1.5.0", ("F", "1.0.0")),
                ResolverPackage("E", "2.0.0"),
                ResolverPackage("F", "1.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": { "centralPackageVersionsManagementEnabled": true, "CentralPackageTransitivePinningEnabled": true },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "A": { "version": "2.0.0", "target": "Package", "versionCentrallyManaged": true } },
                      "centralPackageVersions": { "A": "2.0.0", "D": "2.0.0" }
                    }
                  }
                }
                """);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("A/2.0.0", "C/2.0.0", "D/2.0.0", "E/2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 -> C 1.5.0 (PrivateAssets=All, package)
        //            -> P2 -> C (project)
        // Like legacy, a suppressed package reference only eclipses dependencies that can be a package, so the transitive project C is not hidden by it.
        [Fact]
        public async Task ResolverRegression_PrivateAssetsPackageReference_DoesNotHideTransitiveProject()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("C", "2.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("C", "1.5.0", privateAssets: true))
                .WithTestProjectReference(p2);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p1);
            PackageSpec[] projects = [root, p1, p2, c];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo("project:C/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> E *
        //      -> A (project) -> E [1.0.0, 2.0.0)
        //                     -> P2 (project) -> A 2.0.0 (package, missing)
        // Like legacy, a dependency with the same name as any ancestor is a cycle and does not evict that ancestor, so project A stays in the graph and its E range is checked.
        [Fact]
        public async Task ResolverRegression_DependencyWithSameNameAsAncestor_IsCycle()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("E", "2.0.0"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("A", "2.0.0"));
            PackageSpec a = ProjectTestHelpers.GetPackageSpec("A", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("E", "[1.0.0, 2.0.0)"))
                .WithTestProjectReference(p2);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("E", "*"))
                .WithTestProjectReference(a);
            PackageSpec[] projects = [root, a, p2];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1108, NuGetLogCode.NU1608]);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo("project:A/1.0.0", "project:P2/1.0.0", "package:E/2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> C 1.0.0 (package, missing)
        //      -> A 1.0.0 -> C [2.0.0]
        //      -> P1 (project) -> P2 (project) -> C (project 1.0.0)
        // Like legacy, the project C with the same version as the unresolved direct package reference is part of the graph, so C is still reported as unresolved
        // but not as a downgrade of the package A depends on.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedDirectPackageWithSameVersionAsProject_ReportsUnresolvedWithoutDowngrade(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("A", "1.0.0", ("C", "[2.0.0]")));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p2);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseReferences
                ? root.WithDependency(ResolverReference("A")).WithDependency(ResolverReference("C"))
                : root.WithDependency(ResolverReference("C")).WithDependency(ResolverReference("A"));
            root = root.WithTestProjectReference(p1);
            PackageSpec[] projects = [root, p1, p2, c];

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseReferences ? ["A", "C"] : ["C", "A"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1101]);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo("package:A/1.0.0", "project:C/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Project (win) -> a 1.0.0 -> b 1.0.0 ; Project -> c 1.0.0 -> b 1.5.0
        // a's runtime.json raises b to 2.0.0 for win, so both declared ranges of b become the same range, which is only found once.
        [Fact]
        public async Task ResolverRegression_RuntimeJsonRaisesTwoRangesToSameRange_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0")
                {
                    Dependencies = [new SimpleTestPackageContext("b", "1.0.0")],
                    RuntimeJson = """{ "runtimes": { "win": { "b": { "b": "2.0.0" } } } }"""
                },
                new SimpleTestPackageContext("c", "1.0.0") { Dependencies = [new SimpleTestPackageContext("b", "1.5.0")] },
                new SimpleTestPackageContext("b", "1.0.0"),
                new SimpleTestPackageContext("b", "1.5.0"),
                new SimpleTestPackageContext("b", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Project", pathContext.SolutionRoot, """
                {
                  "runtimes": { "win": {} },
                  "frameworks": { "net472": { "dependencies": {
                    "a": { "version": "1.0.0", "target": "Package" },
                    "c": { "version": "1.0.0", "target": "Package" }
                  } } }
                }
                """);

            (RestoreResult result, _) = await ValidateRestoreAlgorithmEquivalency(pathContext, project);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Should().HaveCount(2);
            result.LockFile.Targets[0].Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("a 1.0.0", "b 1.5.0", "c 1.0.0");
            result.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
            result.LockFile.Targets[1].Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("a 1.0.0", "b 2.0.0", "c 1.0.0");
        }

        // Root -> P1 -> Z1 (PrivateAssets=All), X 1.0.0
        //      -> P2 -> Z2 (PrivateAssets=All), X [1.0.0]
        //      -> P3 -> Z3 (PrivateAssets=All), X [1.0.0, 2.0.0)
        //      -> P4 -> X 1.0.0
        // Every range of X resolves to 1.0.0 with different suppressions, so each one replaces the previous one, and the last one replaces the ranges replaced before it.
        [Fact]
        public async Task ResolverRegression_SameVersionReplacedByManyRanges_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Z1", "1.0.0"),
                ResolverPackage("Z2", "1.0.0"),
                ResolverPackage("Z3", "1.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z1", privateAssets: true))
                .WithDependency(ResolverReference("X", "1.0.0"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z2", privateAssets: true))
                .WithDependency(ResolverReference("X", "[1.0.0]"));
            PackageSpec p3 = ProjectTestHelpers.GetPackageSpec("P3", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z3", privateAssets: true))
                .WithDependency(ResolverReference("X", "[1.0.0, 2.0.0)"));
            PackageSpec p4 = ProjectTestHelpers.GetPackageSpec("P4", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", "1.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(p1)
                .WithTestProjectReference(p2)
                .WithTestProjectReference(p3)
                .WithTestProjectReference(p4);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p2, p3, p4);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p2, p3, p4);

            string[] expected = ["P1 1.0.0", "P2 1.0.0", "P3 1.0.0", "P4 1.0.0", "X 1.0.0", "Y 1.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning of P) -> P1 -> Z (PrivateAssets=All), X 1.0.0 -> P
        //                                     -> P2 -> X [1.0.0] -> P
        // X [1.0.0] replaces X 1.0.0 since its suppressions differ, so the pinned P has a parent range that no node was created for.
        [Fact]
        public async Task ResolverRegression_PinnedItemWithReplacedParentRange_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("P", "1.0.0"),
                ResolverPackage("P", "2.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithDependency(ResolverReference("X", "1.0.0"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", "[1.0.0]"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(p1)
                .WithTestProjectReference(p2);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["P"] = new CentralPackageVersion("P", VersionRange.Parse("2.0.0"))
                }
            };

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p2);

            string[] expected = ["P 2.0.0", "P1 1.0.0", "P2 1.0.0", "X 1.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X (PackageReference)
        //      -> P -> X (ProjectReference)
        // The package reference does not allow a project, so the project X is not eclipsed by it.
        [Theory]
        [InlineData("1.0.0")]
        [InlineData("2.0.0")]
        public async Task ResolverRegression_RootPackageReferenceAndDeeperProjectWithSameName_MatchesLegacy(string projectVersion)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            x.Version = NuGetVersion.Parse(projectVersion);
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", "1.0.0"))
                .WithTestProjectReference(p);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, x);
            using var listener = new ResolverWorkListener();
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, x);
            listener.RestoreTargetGraphsCreated.Should().Contain(
                e => e.Payload != null && Equals(e.Payload[0], root.FilePath),
                "the requested new resolver must handle the root project rather than falling back");
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, root, p, x);

            string[] expected = ["P 1.0.0 project", $"X {projectVersion} project"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X 1.0.0 (PackageReference, unavailable)
        //      -> P -> X (ProjectReference)
        // The project X replaces the unresolved package reference when its version is not lower, and the package reference is reported as unresolved only when the project has its version.
        [Theory]
        [InlineData("1.0.0")]
        [InlineData("2.0.0")]
        public async Task ResolverRegression_UnresolvedRootPackageReferenceAndDeeperProjectWithSameName_MatchesLegacy(string projectVersion)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("Y", "1.0.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            x.Version = NuGetVersion.Parse(projectVersion);
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", "1.0.0"))
                .WithTestProjectReference(p);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, x);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, x);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, root, p, x);

            bool unresolved = projectVersion == "1.0.0";
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().Be(!unresolved);
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(unresolved ? [NuGetLogCode.NU1101] : Array.Empty<NuGetLogCode>());
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo("P 1.0.0 project", $"X {projectVersion} project");
            }

            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 3.0.0 (ProjectReference)
        //      -> B -> X [2.0.0] (PackageReference)
        // The project is selected over the package of the same name.  The package reference does not allow a project, so like the legacy resolver it is not reported as a
        // conflict even though the project's version does not satisfy it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageReferenceNotSatisfiedBySelectedProject_IsNotConflict(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("X", "2.0.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            x.Version = NuGetVersion.Parse("3.0.0");
            PackageSpec a = ProjectTestHelpers.GetPackageSpec("A", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
            PackageSpec b = ResolverProject(pathContext, "B", []).WithDependency(ResolverReference("X", "[2.0.0]"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(b).WithTestProjectReference(a) : root.WithTestProjectReference(a).WithTestProjectReference(b);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, a, b, x);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, a, b, x);

            string[] expected = ["A 1.0.0 project", "B 1.0.0 project", "X 3.0.0 project"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo(expected);
            }

            await AssertAliasesMatchLegacyAsync(pathContext, legacy, root, a, b, x);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P (not a PackageReference project) -> X (ProjectReference)
        // The legacy provider gives the references of a project that is not a PackageReference project the range 1.0.0, which the project X does not satisfy when its version is
        // lower.  Like the legacy resolver, a dependency is not a conflict when a project is selected.
        [Theory]
        [InlineData("0.5.0")]
        [InlineData("2.0.0")]
        public async Task ResolverRegression_ProjectReferenceNotSatisfiedByProjectVersion_IsNotConflict(string projectVersion)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("Y", "1.0.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            x.Version = NuGetVersion.Parse(projectVersion);
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
            p.RestoreMetadata.ProjectStyle = ProjectStyle.PackagesConfig;
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, x);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, x);

            string[] expected = ["P 1.0.0 project", $"X {projectVersion} project"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> C 1.0.0
        //           -> Y -> P 1.0.0 -> C 2.0.0
        //      -> B -> B2 -> B3 -> B4 -> P 2.0.0
        //      -> Z -> Z2 -> Z3 -> Z4 -> Z5 -> Y
        // C 2.0.0 is skipped since A declares C, then P 2.0.0 evicts P 1.0.0.  When Y is reached again through Z, C 2.0.0 is not queued again under that path since it goes
        // through the evicted P 1.0.0, so like the legacy resolver C 1.0.0 is selected.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SkippedItemBelowEvictedItem_IsNotRequeuedUnderAlternatePath(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0"), ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("P", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("P", "2.0.0"),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("B", "1.0.0", ("B2", "1.0.0")),
                ResolverPackage("B2", "1.0.0", ("B3", "1.0.0")),
                ResolverPackage("B3", "1.0.0", ("B4", "1.0.0")),
                ResolverPackage("B4", "1.0.0", ("P", "2.0.0")),
                ResolverPackage("Z", "1.0.0", ("Z2", "1.0.0")),
                ResolverPackage("Z2", "1.0.0", ("Z3", "1.0.0")),
                ResolverPackage("Z3", "1.0.0", ("Z4", "1.0.0")),
                ResolverPackage("Z4", "1.0.0", ("Z5", "1.0.0")),
                ResolverPackage("Z5", "1.0.0", ("Y", "1.0.0")));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in reverseRoots ? new[] { "Z", "B", "A" } : new[] { "A", "B", "Z" })
            {
                root.WithDependency(ResolverReference(id));
            }

            root.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "Z" : "A");

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Version.Should().Be(NuGetVersion.Parse("1.0.0"));
                r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "P").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            }

            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X >= 1.0.0
        //      -> P (project) -> X (project 0.5.0)
        // A package dependency allows a project, so A's dependency resolves to the project X even though its version does not satisfy the range.  Like the legacy resolver,
        // it is not a conflict since it is the selected item.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageDependencyResolvedToProjectOutsideRange_IsNotConflict(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("A", "1.0.0", ("X", "1.0.0")));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            x.Version = NuGetVersion.Parse("0.5.0");
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseRoots
                ? root.WithTestProjectReference(p).WithDependency(ResolverReference("A"))
                : root.WithDependency(ResolverReference("A")).WithTestProjectReference(p);

            root.TargetFrameworks.Single().Dependencies.Single().Name.Should().Be("A");
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Should().ContainSingle();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p, x);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p, x);

            string[] expected = ["A 1.0.0 package", "P 1.0.0 project", "X 0.5.0 project"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version} {l.Type}").Should().BeEquivalentTo(expected);
            }

            result.LogMessages.Select(m => m.Code).Should().Equal(legacy.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 1.0.0
        //      -> B -> B2 -> X 2.0.0
        //      -> C -> C2 -> C3 -> X 3.0.0
        //      -> D -> D2 -> D3 -> D4 -> X 4.0.0
        // X 2.0.0 evicts X 1.0.0 and starts over, X 3.0.0 evicts X 2.0.0, which undoes the eviction of X 1.0.0 and starts over, and then X 4.0.0 evicts X 3.0.0, which
        // undoes it again and starts over with other evictions.  The walk settles after starting over three times, since the evictions differ each time, and like the legacy resolver X 4.0.0 is selected.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_StartingOverWithDifferentEvictions_SettlesWalk(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("B2", "1.0.0")),
                ResolverPackage("B2", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("C", "1.0.0", ("C2", "1.0.0")),
                ResolverPackage("C2", "1.0.0", ("C3", "1.0.0")),
                ResolverPackage("C3", "1.0.0", ("X", "3.0.0")),
                ResolverPackage("D", "1.0.0", ("D2", "1.0.0")),
                ResolverPackage("D2", "1.0.0", ("D3", "1.0.0")),
                ResolverPackage("D3", "1.0.0", ("D4", "1.0.0")),
                ResolverPackage("D4", "1.0.0", ("X", "4.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("X", "3.0.0"),
                ResolverPackage("X", "4.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", reverseRoots ? ["D", "C", "B", "A"] : ["A", "B", "C", "D"]);

            project.TargetFrameworks.Single().Dependencies.First().Name.Should().Be(reverseRoots ? "D" : "A");

            using var listener = new ResolverWorkListener();
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("4.0.0"));
            }

            ValidateRestoreResults(result, legacy);

            // Payload: filePath, frameworkRuntimeDefinition, resolvedPackagesCount, restartCount, totalQueuedItemCount
            listener.Completed.Where(e => Equals(e.Payload![0], project.FilePath)).Select(e => (int)e.Payload![3]!).Should().Equal(3);
        }

        // Root -> A -> X 1.0.0
        //      -> B -> C -> X 2.0.0
        //      -> D -> E -> F -> X 3.0.0
        // X 2.0.0 evicts X 1.0.0 and X 3.0.0 evicts X 2.0.0, which undoes the eviction of X 1.0.0 and starts over, so X 3.0.0 is chosen.  X 1.0.0 is either a package or a project referenced by project A.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_EvictionChainOfSameDependency_ChoosesHighest(bool firstIsProject)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("D", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("F", "1.0.0", ("X", "3.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("X", "3.0.0"));
            PackageSpec project;
            PackageSpec[] projects;
            if (firstIsProject)
            {
                // Root -> A (project) -> X (project 1.0.0)
                //      -> B (project) -> B2 (project) -> X 2.0.0 (PackageReference)
                //      -> D (project) -> D2 (project) -> D3 (project) -> X 3.0.0 (PackageReference)
                PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
                PackageSpec a = ProjectTestHelpers.GetPackageSpec("A", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
                PackageSpec b2 = ResolverProject(pathContext, "B2", []).WithDependency(ResolverReference("X", "2.0.0"));
                PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(b2);
                PackageSpec d3 = ResolverProject(pathContext, "D3", []).WithDependency(ResolverReference("X", "3.0.0"));
                PackageSpec d2 = ProjectTestHelpers.GetPackageSpec("D2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(d3);
                PackageSpec d = ProjectTestHelpers.GetPackageSpec("D", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(d2);
                project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0")
                    .WithTestProjectReference(a)
                    .WithTestProjectReference(b)
                    .WithTestProjectReference(d);
                projects = [project, a, x, b, b2, d, d2, d3];
            }
            else
            {
                project = ResolverProject(pathContext, "Project", ["A", "B", "D"]);
                projects = [project];
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            if (firstIsProject)
            {
                await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);
            }

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("3.0.0"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 -> Z (PrivateAssets=All), Q (ProjectReference)
        //      -> P2 -> Q (ProjectReference)
        // The second reference to project Q has different suppressions, so it replaces the first one.
        [Fact]
        public async Task ResolverRegression_ProjectReachedWithDifferentSuppressions_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Y"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithTestProjectReference(q);
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(q);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(p1)
                .WithTestProjectReference(p2);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p2, q);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p2, q);

            string[] expected = ["P1 1.0.0", "P2 1.0.0", "Q 1.0.0", "Y 1.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X 1.0.0 -> K
        //           -> E -> F -> X 2.0.0
        //      -> Q -> Q2 -> Q3 -> P -> S (PrivateAssets=All)
        //                            -> E
        // X 2.0.0 is skipped below A, which declares X, and queued again under P once P is found to reach E.  When S is X, P suppresses X so it is not queued again.
        // When A is a project that also suppresses Y, the alternate path's suppressions are already part of the item's suppressions.
        [Theory]
        [InlineData("Y", false)]
        [InlineData("Y", true)]
        [InlineData("X", false)]
        public async Task ResolverRegression_SkippedItemQueuedUnderSuppressingAlternatePath_MatchesLegacy(string suppressedId, bool firstPathIsProject)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0"), ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("F", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("K", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("K", "1.0.0"),
                ResolverPackage("Y", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference(suppressedId, privateAssets: true))
                .WithDependency(ResolverReference("E"));
            PackageSpec q3 = ProjectTestHelpers.GetPackageSpec("Q3", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p);
            PackageSpec q2 = ProjectTestHelpers.GetPackageSpec("Q2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(q3);
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(q2);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            List<PackageSpec> projects = [q, q2, q3, p];
            if (firstPathIsProject)
            {
                PackageSpec a = ProjectTestHelpers.GetPackageSpec("A", pathContext.SolutionRoot, framework: "net10.0")
                    .WithDependency(ResolverReference("Y", privateAssets: true))
                    .WithDependency(ResolverReference("X"))
                    .WithDependency(ResolverReference("E"));
                root = root.WithTestProjectReference(a);
                projects.Add(a);
            }
            else
            {
                root = root.WithDependency(ResolverReference("A"));
            }
            root = root.WithTestProjectReference(q);
            projects.Insert(0, root);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, [.. projects]);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, [.. projects]);

            // When P suppresses X, X 2.0.0 is only reachable below A, where A's X 1.0.0 is nearer, so it is a downgrade.
            string expectedX = suppressedId == "X" ? "1.0.0" : "2.0.0";
            string[] expectedCodes = suppressedId == "X" ? ["NU1605"] : [];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code.ToString()).Should().Equal(expectedCodes);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse(expectedX));
            legacy.LockFile.Targets.Single().Libraries.Any(l => l.Name == "K").Should().Be(suppressedId == "X");
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code.ToString()).Should().Equal(expectedCodes);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse(expectedX));
            result.LockFile.Targets.Single().Libraries.Any(l => l.Name == "K").Should().Be(suppressedId == "X");
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning of P, R and T) -> B -> X 1.0.0 -> T
        //                                              -> D -> X 2.0.0
        //                                              -> A -> P -> R
        // X 2.0.0 evicts X 1.0.0 while the pinned items are still queued below items that are not evicted.
        [Fact]
        public async Task ResolverRegression_EvictionWhilePinnedItemsAreQueued_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("T", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("P", "1.0.0", ("R", "1.0.0")),
                ResolverPackage("R", "1.0.0"),
                ResolverPackage("T", "1.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", ["B", "D", "A"]);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                Dependencies = [.. root.TargetFrameworks[0].Dependencies.Select(d => new LibraryDependency(d) { VersionCentrallyManaged = true })],
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["D"] = new CentralPackageVersion("D", VersionRange.Parse("1.0.0")),
                    ["P"] = new CentralPackageVersion("P", VersionRange.Parse("1.0.0")),
                    ["R"] = new CentralPackageVersion("R", VersionRange.Parse("1.0.0")),
                    ["T"] = new CentralPackageVersion("T", VersionRange.Parse("1.0.0")),
                }
            };

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            string[] expected = ["A 1.0.0", "B 1.0.0", "D 1.0.0", "P 1.0.0", "R 1.0.0", "X 2.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P (project) -> N (no version)
        //                    -> A -> N 1.0.0
        //                         -> B -> N 2.0.0
        // N 2.0.0 is potentially downgraded by A, but P's dependency without a version is nearer to the project.
        [Fact]
        public async Task ResolverRegression_ProjectDependencyWithoutVersionAboveDowngrade_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("N", "1.0.0"), ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("N", "2.0.0")),
                ResolverPackage("M", "1.0.0", ("N", "1.5.0")),
                ResolverPackage("N", "1.0.0"),
                ResolverPackage("N", "1.5.0"),
                ResolverPackage("N", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(new LibraryDependency(new LibraryRange("N", versionRange: null, LibraryDependencyTarget.Package)))
                .WithDependency(ResolverReference("A"));
            p.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "N").LibraryRange.VersionRange.Should().BeNull();
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(p)
                .WithDependency(ResolverReference("M"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            string[] expected = ["A 1.0.0", "B 1.0.0", "M 1.0.0", "N 1.5.0", "P 1.0.0"];
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo(expected);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> X 1.0.0
        //      -> x 2.0.0
        // The project declares the same package twice with names that differ only by case, so the second one is eclipsed by the first.
        [Fact]
        public async Task ResolverRegression_ProjectDeclaresSamePackageTwice_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", "1.0.0"))
                .WithDependency(ResolverReference("x", "2.0.0"));
            root.TargetFrameworks.Single().Dependencies.Should().HaveCount(2);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("X 1.0.0");
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().Equal("X 1.0.0");
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning of T and R) -> P1 -> Z (PrivateAssets=All), X 1.0.0
        //                                           -> P2 -> X [1.0.0]
        //                                           -> D -> E -> F -> G -> X 2.0.0
        // X 1.0.0 -> T (pinned) -> R (pinned)
        // X [1.0.0] replaces X 1.0.0, then X 2.0.0 evicts it, so the pinned items reached through either range are evicted, including the ones still in the queue.
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task ResolverRegression_PinnedItemsBelowReplacedRangeAreEvicted_MatchesLegacy(int extraDepth)
        {
            using var pathContext = new SimpleTestPathContext();
            string[] chain = ["D", "E", "F", "G"];
            var packages = new List<SimpleTestPackageContext>
            {
                ResolverPackage("X", "1.0.0", ("T", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("T", "1.0.0", ("R", "1.0.0")),
                ResolverPackage("R", "1.0.0"),
                ResolverPackage("Z", "1.0.0"),
            };
            for (int i = 0; i < extraDepth; i++)
            {
                packages.Add(ResolverPackage(chain[i], "1.0.0", (chain[i + 1], "1.0.0")));
            }
            packages.Add(ResolverPackage(chain[extraDepth], "1.0.0", ("X", "2.0.0")));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, [.. packages]);
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithDependency(ResolverReference("X", "1.0.0"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", "[1.0.0, 5.0.0)"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(new LibraryDependency(new LibraryRange("D", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true })
                .WithTestProjectReference(p1)
                .WithTestProjectReference(p2);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["D"] = new CentralPackageVersion("D", VersionRange.Parse("1.0.0")),
                    ["R"] = new CentralPackageVersion("R", VersionRange.Parse("1.0.0")),
                    ["T"] = new CentralPackageVersion("T", VersionRange.Parse("1.0.0")),
                }
            };

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p2);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p2);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            legacy.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "T" || l.Name == "R");
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Should().NotContain(l => l.Name == "T" || l.Name == "R");
            ValidateRestoreResults(result, legacy);
        }

        // Project (win) -> B 1.0.0
        //               -> A -> B 2.0.0 or B (, 0.5.0]
        // B's runtime.json adds B.win under B for win, so the B that the dependency of A is downgraded to is a copy with runtime dependencies in the win graph.
        [Theory]
        [InlineData("2.0.0")]
        [InlineData("(, 0.5.0]")]
        public async Task ResolverRegression_DowngradeToItemWithRuntimeDependencies_MatchesLegacy(string range)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext b = ResolverPackage("B", "1.0.0");
            b.RuntimeJson = """{ "runtimes": { "win": { "B": { "B.win": "1.0.0" } } } }""";
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("B", range)),
                b,
                ResolverPackage("B", "2.0.0"),
                ResolverPackage("B.win", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("B"))
                .WithDependency(ResolverReference("A"));
            project.RuntimeGraph = new NuGet.RuntimeModel.RuntimeGraph([new NuGet.RuntimeModel.RuntimeDescription("win")]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            NuGetLogCode[] expectedCodes = range == "2.0.0" ? [NuGetLogCode.NU1605] : [NuGetLogCode.NU1608, NuGetLogCode.NU1605];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().Equal(expectedCodes);
                r.LockFile.Targets.Should().HaveCount(2);
                r.LockFile.Targets[0].Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo("A 1.0.0", "B 1.0.0");
                r.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
                r.LockFile.Targets[1].Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo("A 1.0.0", "B 1.0.0", "B.win 1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Project (CPM, transitive pinning) -> A -> T 1.0.0 (pinned to 2.0.0)
        //                                   -> B 1.0.0
        //                                   -> C -> B 2.0.0
        // B 2.0.0 is downgraded to the project's B, which is not a centrally managed transitive version.
        [Fact]
        public async Task ResolverRegression_DowngradeToDirectReferenceWithCentralTransitiveVersions_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("T", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("B", "2.0.0")),
                ResolverPackage("B", "1.0.0"),
                ResolverPackage("B", "2.0.0"),
                ResolverPackage("T", "1.0.0"),
                ResolverPackage("T", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Project", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            var centralVersions = new Dictionary<string, CentralPackageVersion>();
            foreach ((string id, string version, bool direct) in new[] { ("A", "1.0.0", true), ("B", "1.0.0", true), ("C", "1.0.0", true), ("T", "2.0.0", false) })
            {
                centralVersions.Add(id, new CentralPackageVersion(id, VersionRange.Parse(version)));
                if (direct)
                {
                    project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse(version), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
                }
            }
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = centralVersions
            };

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name} {l.Version}").Should().BeEquivalentTo("A 1.0.0", "B 1.0.0", "C 1.0.0", "T 2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (win) -> C 1.0.0 (package, missing)
        //            -> A 1.0.0 -> C [2.0.0]
        //            -> P (project) -> C (project 1.0.0)
        // The direct package reference replaced by the project with the same version is still reported as unresolved in the runtime graph.
        [Fact]
        public async Task ResolverRegression_UnresolvedDirectPackageWithSameVersionAsProjectWithRuntime_ReportsUnresolved()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("A", "1.0.0", ("C", "[2.0.0]")));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("C"))
                .WithDependency(ResolverReference("A"))
                .WithTestProjectReference(p);
            root.RuntimeGraph = new NuGet.RuntimeModel.RuntimeGraph([new NuGet.RuntimeModel.RuntimeDescription("win")]);
            PackageSpec[] projects = [root, p, c];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LockFile.Targets.Should().HaveCount(2);
                r.LockFile.Targets[1].RuntimeIdentifier.Should().Be("win");
                r.LogMessages.Select(m => m.Code).Should().AllBeEquivalentTo(NuGetLogCode.NU1101);
                r.LockFile.Targets[1].Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo("package:A/1.0.0", "project:C/1.0.0", "project:P/1.0.0");
            }
            legacy.LogMessages.Select(m => m.Code).Should().Equal(result.LogMessages.Select(m => m.Code));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B 1.0.0 (package) -> D 3.0.0
        //      -> D 2.0.0
        //      -> P1 (project) -> B (project 1.0.0)
        // The legacy resolver lets the package B and the project B compete, so the package's dependency still reports a downgrade.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageReferenceWithNameOfTransitiveProject_MatchesLegacy(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("D", "3.0.0")),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("D", "3.0.0"));
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(b);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (LibraryDependency reference in reverseReferences ? new[] { ResolverReference("D", "2.0.0"), ResolverReference("B") } : new[] { ResolverReference("B"), ResolverReference("D", "2.0.0") })
            {
                root.WithDependency(reference);
            }
            root = root.WithTestProjectReference(p1);
            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseReferences ? ["D", "B"] : ["B", "D"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, b);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, b);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().ContainSingle().Which.Message.Should().StartWith("Detected package downgrade: D from 3.0.0 to 2.0.0.");
                r.LogMessages.Single().Code.Should().Be(NuGetLogCode.NU1605);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal("project:B/1.0.0", "package:D/2.0.0", "project:P1/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: G 2.0.0) -> E (project)
        //                                        -> P2 (project) -> E 2.0.0 (package, E 3.0.0 resolved) -> G (, 2.0.0]
        // The legacy resolver applies the include flags of the rejected project E to the package E, and reports NU1000 for the pinned G.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageWithNameOfDirectProjectAndPinnedDependency_MatchesLegacy(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("E", "3.0.0", ("G", "(, 2.0.0]")),
                ResolverPackage("G", "2.0.0"));
            PackageSpec e = ProjectTestHelpers.GetPackageSpec("E", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("E", "2.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion> { ["G"] = new CentralPackageVersion("G", VersionRange.Parse("2.0.0")) }
            };
            foreach (PackageSpec reference in reverseReferences ? new[] { p2, e } : new[] { e, p2 })
            {
                root = root.WithTestProjectReference(reference);
            }
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath)).Should().Equal(reverseReferences ? ["P2", "E"] : ["E", "P2"]);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, e, p2);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root, e, p2);

            legacy.RestoreGraphs.Single().Graphs.Single().InnerNodes
                .Single(node => node.Key.Name == "E").Item?.Key.Type.Should().Be(LibraryType.Project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code + " " + m.Message).Should().Equal(
                    "NU1603 P2 depends on E (>= 2.0.0) but E 2.0.0 was not found. E 3.0.0 was resolved instead.",
                    "NU1000 The centrally pinned dependency 'G' was not found in the resolved graph unexpectedly for node 'package/G 2.0.0'. Please file an issue at https://github.com/NuGet/Home");
                r.Success.Should().BeFalse();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal("package:E/3.0.0", "package:G/2.0.0", "project:P2/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root (CPM, transitive pinning: C > 1.0.0) -> B (project) -> A 3.0.0 -> C [1.0.0, 2.0.0)
        //                                                            -> C (project 1.0.0)
        [Fact]
        public async Task ResolverRegression_CentralPinWithNameOfTransitiveProject_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "3.0.0", ("C", "[1.0.0,2.0.0)")),
                ResolverPackage("C", "1.5.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net8.0");
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net8.0")
                .WithDependency(ResolverReference("A", "[2.0.0,)"))
                .WithTestProjectReference(c);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net8.0")
                .WithTestProjectReference(b);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("(1.0.0,)")),
                },
            };
            b.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal("A");
            b.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath)).Should().Equal("C");

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, b, c);
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}")
                .Should().Equal("package:A/3.0.0", "project:B/1.0.0", "project:C/1.0.0");

            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root, b, c);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}")
                .Should().Equal("package:A/3.0.0", "project:B/1.0.0", "project:C/1.0.0");
            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root (CPM, transitive pinning: C > 1.0.0) -> B (project) -> A 3.0.0 -> C [1.0.0, 2.0.0)
        //                                                            -> C (project 1.0.0)
        //                                            -> D (project) -> A 3.0.0
        // B's project reference eclipses A's dependency on one path; D's path still reaches the central pin.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralPinEclipsedOnOnlyOnePath_MatchesLegacy(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "3.0.0", ("C", "[1.0.0,2.0.0)")),
                ResolverPackage("C", "1.5.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net8.0");
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net8.0")
                .WithDependency(ResolverReference("A", "[2.0.0,)"))
                .WithTestProjectReference(c);
            PackageSpec d = ProjectTestHelpers.GetPackageSpec("D", pathContext.SolutionRoot, framework: "net8.0")
                .WithDependency(ResolverReference("A", "[2.0.0,)"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net8.0");
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("(1.0.0,)")),
                },
            };
            foreach (PackageSpec reference in reverseReferences ? new[] { d, b } : new[] { b, d })
            {
                root = root.WithTestProjectReference(reference);
            }
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath))
                .Should().Equal(reverseReferences ? ["D", "B"] : ["B", "D"]);
            b.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath)).Should().Equal("C");

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, b, c, d);
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1603, NuGetLogCode.NU1602);
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}")
                .Should().Equal("package:A/3.0.0", "package:C/1.5.0", "project:B/1.0.0", "project:D/1.0.0");

            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root, b, c, d);
            result.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603, NuGetLogCode.NU1603, NuGetLogCode.NU1602);
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}")
                .Should().Equal("package:A/3.0.0", "package:C/1.5.0", "project:B/1.0.0", "project:D/1.0.0");
            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root -> D 1.0.0 -> F 1.5.0 (F 2.0.0 resolved)
        //      -> B (project, CPM with transitive pinning: F [1.0.0, 2.0.0))
        // The legacy resolver gives B its central version of F as a dependency, which is checked for the resolved F.
        [Fact]
        public async Task ResolverRegression_CentralVersionOfReferencedPinningProject_ReportsVersionAboveUpperBound()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("D", "1.0.0", ("F", "1.5.0")),
                ResolverPackage("F", "2.0.0"));
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0");
            b.RestoreMetadata.CentralPackageVersionsEnabled = true;
            b.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            b.TargetFrameworks[0] = new TargetFrameworkInformation(b.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion> { ["F"] = new CentralPackageVersion("F", VersionRange.Parse("[1.0.0, 2.0.0)")) }
            };
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("D"))
                .WithTestProjectReference(b);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, b);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, b);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code + " " + m.Message).Should().Equal(
                    "NU1603 D 1.0.0 depends on F (>= 1.5.0) but F 1.5.0 was not found. F 2.0.0 was resolved instead.",
                    "NU1608 Detected package version outside of dependency constraint: B requires F (>= 1.0.0 && < 2.0.0) but version F 2.0.0 was resolved.");
                r.Success.Should().BeTrue();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal("package:D/1.0.0", "package:F/2.0.0", "project:B/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> B (project, CPM with transitive pinning: F 1.0.0, Y 1.0.0) -> Y 1.0.0 -> F 1.0.0
        // F 1.0.0 -> Z 1.0.0
        // The legacy resolver gives B its central version of F as a dependency, and also adds it under the project since it eclipses the dependency of Y.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralVersionOfReferencedPinningProjectAlsoPinnedUnderProject_MatchesLegacy(bool withChild)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("Y", "1.0.0", ("F", "1.0.0")),
                withChild ? ResolverPackage("F", "1.0.0", ("Z", "1.0.0")) : ResolverPackage("F", "1.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0");
            b.RestoreMetadata.CentralPackageVersionsEnabled = true;
            b.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            b.TargetFrameworks[0] = new TargetFrameworkInformation(b.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["F"] = new CentralPackageVersion("F", VersionRange.Parse("1.0.0")),
                    ["Y"] = new CentralPackageVersion("Y", VersionRange.Parse("1.0.0")),
                }
            };
            b = b.WithDependency(new LibraryDependency(new LibraryRange("Y", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(b);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, b);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, b);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Should().BeEmpty();
                r.Success.Should().BeTrue();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal(
                    withChild ? ["package:F/1.0.0", "package:Y/1.0.0", "package:Z/1.0.0", "project:B/1.0.0"] : ["package:F/1.0.0", "package:Y/1.0.0", "project:B/1.0.0"]);
            }

            ValidateRestoreResults(result, legacy);
        }

        // Root -> A 1.0.0 -> F 1.0.0
        //      -> P (project) -> F 1.0.0 (project reference that does not exist)
        // With central package management, the central version of F is added under the project instead of A's F.
        // The legacy resolver accepts every item of F with the highest version, so it reports the unresolved project reference even when F 1.0.0 is a package. When F is
        // not found as a package, it reports both ranges of F, whether they are the same unresolved item or the central version is a different item.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_UnresolvedProjectReferenceWithSameVersionAsPackage_IsReportedLikeLegacy(bool centralVersion, bool packageExists)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("A", "1.0.0", ("F", "1.0.0")));
            if (packageExists)
            {
                await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("F", "1.0.0"));
            }
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(new LibraryDependency(new LibraryRange("F", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.ExternalProject)));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            if (centralVersion)
            {
                root.RestoreMetadata.CentralPackageVersionsEnabled = true;
                root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
                root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
                {
                    CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                    {
                        ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                        ["F"] = new CentralPackageVersion("F", VersionRange.Parse("1.0.0")),
                    }
                };
            }
            LibraryDependency a = new(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = centralVersion };
            root = root.WithDependency(a).WithTestProjectReference(p);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root, p);

            LibraryDependency missingProject = p.TargetFrameworks.Single().Dependencies.Single();
            missingProject.Name.Should().Be("F");
            missingProject.LibraryRange.TypeConstraint.Should().Be(LibraryDependencyTarget.ExternalProject);
            missingProject.LibraryRange.VersionRange.Should().Be(VersionRange.Parse("1.0.0"));
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().Be(centralVersion);
            if (centralVersion && !packageExists)
            {
                List<GraphNode<RemoteResolveResult>> nodes = new();
                legacy.RestoreGraphs.Single().Graphs.Single().ForEach(nodes.Add);
                GraphNode<RemoteResolveResult> central = nodes.Single(node => node.Item?.Key.Name == "F" && node.Item.IsCentralTransitive);
                GraphNode<RemoteResolveResult> ordinary = nodes.Single(node => node.Item?.Key.Name == "F" && !node.Item.IsCentralTransitive);
                central.Item!.Key.Should().Be(ordinary.Item!.Key);
            }
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code).Should().Equal(packageExists ? [NuGetLogCode.NU1104] : [NuGetLogCode.NU1101, NuGetLogCode.NU1104]);
                r.Success.Should().BeFalse();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal(
                    packageExists ? ["package:A/1.0.0", "package:F/1.0.0", "project:P/1.0.0"] : ["package:A/1.0.0", "project:P/1.0.0"]);
            }
            ValidateRestoreResults(result, legacy);
            AssertExposedGraphMatchesLegacy(legacy, result);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root -> A 1.0.0 -> F 1.0.0
        //      -> B 1.0.0 -> F [1.0.0, 2.0.0)
        // F 1.0.0 is not found, so both dependencies are the same unresolved item, which the legacy resolver accepts at both positions and reports with both ranges.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedItemWithDifferentRanges_ReportsEveryRangeLikeLegacy(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("F", "[1.0.0, 2.0.0)")),
                ResolverPackage("F", "0.5.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseReferences
                ? root.WithDependency(ResolverReference("B")).WithDependency(ResolverReference("A"))
                : root.WithDependency(ResolverReference("A")).WithDependency(ResolverReference("B"));

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseReferences ? ["B", "A"] : ["A", "B"]);
            root.TargetFrameworks.Single().Dependencies.Should().HaveCount(2);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1102, NuGetLogCode.NU1102);
                r.RestoreGraphs.Single().Unresolved.Select(range => range.VersionRange!.ToString()).Should().BeEquivalentTo("[1.0.0, )", "[1.0.0, 2.0.0)");
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal("A/1.0.0", "B/1.0.0");
            }
            result.LogMessages.Select(m => m.Message).Should().Equal(legacy.LogMessages.Select(m => m.Message));
            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root -> A 1.0.0 -> F 1.0.0
        //      -> B 1.0.0 -> F [1.0.0, 2.0.0)
        //      -> C 1.0.0 -> D 1.0.0
        //      -> E 1.0.0 -> D 2.0.0
        // The same unresolved item with two ranges, but D is a disputed name, so whether the legacy resolver accepts F at both positions is only known by resolving its
        // conflicts, even though it can't leave items unsettled.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedItemWithDifferentRangesAndDisputedName_ReportsEveryRangeLikeLegacy(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("F", "[1.0.0, 2.0.0)")),
                ResolverPackage("C", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("D", "2.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("F", "0.5.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseReferences ? ["E", "C", "B", "A"] : ["A", "B", "C", "E"]);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1102, NuGetLogCode.NU1102);
                r.RestoreGraphs.Single().Unresolved.Select(range => range.VersionRange!.ToString()).Should().BeEquivalentTo("[1.0.0, )", "[1.0.0, 2.0.0)");
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal("A/1.0.0", "B/1.0.0", "C/1.0.0", "D/2.0.0", "E/1.0.0");
            }
            result.LogMessages.Select(m => m.Message).Should().Equal(legacy.LogMessages.Select(m => m.Message));
            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root -> B (project) -> X 2.0.0 -> D 2.0.0
        //                     -> D 1.0.0
        //      -> A (project) -> X 1.0.0 (project reference that does not exist)
        //                     -> P (project) -> X 2.0.0
        // A's project reference to X does not eclipse P's package reference to X, so the path through P is an alternate path for X 2.0.0, where D 2.0.0 is not eclipsed and
        // is a cousin of B's D 1.0.0.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ResolvedPackageBelowProjectReferenceWithSameName_IsRequeuedAlongPath(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "2.0.0", ("D", "2.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("X", "2.0.0"));
            PackageSpec a = ProjectTestHelpers.GetPackageSpec("A", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(new LibraryDependency(new LibraryRange("X", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.ExternalProject)))
                .WithTestProjectReference(p);
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("X", "2.0.0")).WithDependency(ResolverReference("D", "1.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseReferences ? root.WithTestProjectReference(a).WithTestProjectReference(b) : root.WithTestProjectReference(b).WithTestProjectReference(a);
            p.TargetFrameworks.Single().Dependencies.Single().LibraryRange.TypeConstraint.Should().Be(LibraryDependencyTarget.Package);
            PackageSpec[] projects = [root, a, b, p];
            RestoreCommand.HasPackageOrCentralVersionWithProjectName(projects.Select(spec => new ExternalProjectReference(spec.Name, spec, spec.FilePath, [])).ToList()).Should().BeFalse();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal(
                    "package:D/2.0.0", "package:X/2.0.0", "project:A/1.0.0", "project:B/1.0.0", "project:P/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // P (CPM, transitive pinning: A 1.0.0, B 1.0.0) -> A 1.0.0 -> B 3.0.0
        //                                               -> Q (project) -> B (project)
        // The legacy resolver applies the central version of B as a package, although B is a transitive project.
        [Fact]
        public async Task ResolverRegression_CentralVersionWithNameOfTransitiveProject_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("A", "1.0.0", ("B", "3.0.0")));
            PackageSpec b = ProjectTestHelpers.GetPackageSpec("B", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(b);
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            p.RestoreMetadata.CentralPackageVersionsEnabled = true;
            p.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            p.TargetFrameworks[0] = new TargetFrameworkInformation(p.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                }
            };
            p.WithDependency(new LibraryDependency(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            p = p.WithTestProjectReference(q);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, p, q, b);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, p, q, b);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Should().ContainSingle().Which.Message.Should().StartWith("Unable to find package B. No packages exist with this id");
                r.LogMessages.Single().Code.Should().Be(NuGetLogCode.NU1101);
                r.Success.Should().BeFalse();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal("package:A/1.0.0", "project:B/1.0.0", "project:Q/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Crossed:     Root -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //                   -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        // Not crossed: Root -> T 1.0.0 -> P 1.0.0 -> X 1.0.0 -> Y 1.0.0
        //                   -> Q 1.0.0 -> Y 2.0.0 -> X 1.0.0 -> Y (cycle)
        //                   -> S 1.0.0 -> P 2.0.0
        // When the versions of X and Y are each disputed under the other, the legacy resolver can't accept or reject them, so it gives up, reports NU1106 for each,
        // and keeps every version in the graph. When the dispute under X goes away because P 1.0.0 is rejected, it settles every version.
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task ResolverRegression_DisputedVersionsUnderEachOther_ReportsNU1106LikeLegacy(bool crossed, bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext[] packages = crossed
                ? [
                    ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                    ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                    ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                    ResolverPackage("X", "2.0.0"),
                    ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                    ResolverPackage("Y", "2.0.0"),
                ]
                : [
                    ResolverPackage("T", "1.0.0", ("P", "1.0.0")),
                    ResolverPackage("P", "1.0.0", ("X", "1.0.0")),
                    ResolverPackage("P", "2.0.0"),
                    ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                    ResolverPackage("Y", "1.0.0"),
                    ResolverPackage("Q", "1.0.0", ("Y", "2.0.0")),
                    ResolverPackage("Y", "2.0.0", ("X", "1.0.0")),
                    ResolverPackage("S", "1.0.0", ("P", "2.0.0")),
                ];
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            LibraryDependency[] dependencies = crossed ? [ResolverReference("A"), ResolverReference("B")] : [ResolverReference("T"), ResolverReference("Q"), ResolverReference("S")];
            foreach (LibraryDependency dependency in reverseRoots ? Enumerable.Reverse(dependencies) : dependencies)
            {
                project.WithDependency(dependency);
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name)
                .Should().Equal((reverseRoots ? Enumerable.Reverse(dependencies) : dependencies).Select(d => d.Name));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                if (crossed)
                {
                    r.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(
                        "NU1106 Unable to satisfy conflicting requests for 'X': X (>= 1.0.0) (via package/A 1.0.0), X (>= 2.0.0) (via package/Y 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                        "NU1106 Unable to satisfy conflicting requests for 'Y': Y (>= 1.0.0) (via package/B 1.0.0), Y (>= 2.0.0) (via package/X 1.0.0) Framework: (.NETCoreApp,Version=v10.0)");
                    r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("A/1.0.0", "B/1.0.0", "X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0");
                }
                else
                {
                    r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
                    r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal("P/2.0.0", "Q/1.0.0", "S/1.0.0", "T/1.0.0", "X/1.0.0", "Y/2.0.0");
                }
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //      -> B 1.0.0 -> Y 1.0.0 -> Z 2.0.0
        //      -> C 1.0.0 -> Z 1.0.0 -> X 2.0.0
        // Each disputed version brings the higher version of the next name, so choosing any version evicts the item that brought the higher version of the previous name.
        // The new resolver would start over forever, and the legacy resolver gives up, reports NU1106 for each name, and keeps every version in the graph.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DisputedVersionsInCycleOfThree_ReportsNU1106LikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("Z", "2.0.0")),
                ResolverPackage("Y", "2.0.0"),
                ResolverPackage("Z", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Z", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            LibraryDependency[] dependencies = [ResolverReference("A"), ResolverReference("B"), ResolverReference("C")];
            foreach (LibraryDependency dependency in reverseRoots ? Enumerable.Reverse(dependencies) : dependencies)
            {
                project.WithDependency(dependency);
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["C", "B", "A"] : ["A", "B", "C"]);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            RestoreResult result = await Task.Run(() => RunResolverRegressionAsync(pathContext, useLegacy: false, cancellation.Token, project));
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(
                    "NU1106 Unable to satisfy conflicting requests for 'X': X (>= 1.0.0) (via package/A 1.0.0), X (>= 2.0.0) (via package/Z 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                    "NU1106 Unable to satisfy conflicting requests for 'Y': Y (>= 1.0.0) (via package/B 1.0.0), Y (>= 2.0.0) (via package/X 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                    "NU1106 Unable to satisfy conflicting requests for 'Z': Z (>= 1.0.0) (via package/C 1.0.0), Z (>= 2.0.0) (via package/Y 1.0.0) Framework: (.NETCoreApp,Version=v10.0)");
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "A/1.0.0", "B/1.0.0", "C/1.0.0", "X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0", "Z/1.0.0", "Z/2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A 1.0.0 -> X (> 1.0.0), which doesn't exist
        //      -> B 1.0.0 -> X 1.0.0 -> Y 1.0.0
        // The unresolved X and X 1.0.0 have the same version, so the legacy resolver accepts both, never settles Y, and reports NU1106 for it.
        // Whether it reports NU1107 for X depends on the order of the references.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedVersionEqualToResolvedVersion_ReportsNU1106LikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "(1.0.0, )")),
                ResolverPackage("B", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            LibraryDependency[] dependencies = [ResolverReference("A"), ResolverReference("B")];
            foreach (LibraryDependency dependency in reverseRoots ? Enumerable.Reverse(dependencies) : dependencies)
            {
                project.WithDependency(dependency);
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code).Should().Equal(reverseRoots
                    ? [NuGetLogCode.NU1106, NuGetLogCode.NU1102]
                    : [NuGetLogCode.NU1106, NuGetLogCode.NU1102, NuGetLogCode.NU1107]);
                r.LogMessages.Single(m => m.Code == NuGetLogCode.NU1106).Message.Should().Be(
                    "Unable to satisfy conflicting requests for 'Y': Y (>= 1.0.0) (via package/X 1.0.0) Framework: (.NETCoreApp,Version=v10.0)");
                r.Success.Should().BeFalse();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Equal("A/1.0.0", "B/1.0.0", "X/1.0.0", "Y/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
            AssertExposedGraphMatchesLegacy(legacy, result);
            fallbackGraphs.Should().BeEmpty();
        }

        // A's unresolved X and B's X 1 have the same version; C's Z 1 loses to D's Z 2.
        [Fact]
        public async Task ResolverRegression_SharedGraph_InstallsRejectedPackagesLikeLegacy()
        {
            using var legacyContext = new SimpleTestPathContext();
            using var newContext = new SimpleTestPathContext();
            SimpleTestPackageContext[] packages =
            [
                ResolverPackage("A", "1.0.0", ("X", "(1.0.0,)")),
                ResolverPackage("B", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("Z", "2.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Z", "1.0.0"),
                ResolverPackage("Z", "2.0.0")
            ];
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(legacyContext.PackageSource, packages);
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(newContext.PackageSource, packages);

            PackageSpec legacyProject = ResolverProject(legacyContext, "Root", ["A", "B", "C", "D"]);
            PackageSpec newProject = ResolverProject(newContext, "Root", ["A", "B", "C", "D"]);
            RestoreResult legacy = await RunResolverRegressionAsync(legacyContext, useLegacy: true, legacyProject);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(newContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), newProject);

            List<GraphNode<RemoteResolveResult>> nodes = new();
            legacy.RestoreGraphs.Single().Graphs.Single().ForEach(nodes.Add);
            nodes.Should().Contain(node => node.Item != null && node.Item.Key.Name == "Z"
                && node.Item.Key.Version == NuGetVersion.Parse("1.0.0") && node.Disposition == Disposition.Rejected);
            legacy.RestoreGraphs.Single().Install.Select(match => match.Library.ToString()).Should().Contain("package/Z 1.0.0");
            result.RestoreGraphs.Single().Install.Select(match => match.Library.ToString())
                .Should().BeEquivalentTo(legacy.RestoreGraphs.Single().Install.Select(match => match.Library.ToString()));
            fallbackGraphs.Should().BeEmpty();
        }

        // Root (CPM, transitive pinning: Z 2.0.0) -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0 -> Z 1.0.0
        //                                                            -> Z 1.0.0
        //                                        -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        // Z 2.0.0 -> W 1.0.0
        // The legacy resolver can't settle X and Y, which are disputed under each other, nor the central version of Z, whose declarations are under them,
        // so it reports NU1106 for the central version and its dependencies too.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralVersionDeclaredUnderDisputedVersions_ReportsNU1106LikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0"), ("Z", "1.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0", ("Z", "1.0.0")),
                ResolverPackage("Z", "1.0.0"),
                ResolverPackage("Z", "2.0.0", ("W", "1.0.0")),
                ResolverPackage("W", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["Z"] = new CentralPackageVersion("Z", VersionRange.Parse("2.0.0")),
                }
            };
            string[] ids = reverseRoots ? ["B", "A"] : ["A", "B"];
            foreach (string id in ids)
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(ids);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(
                    "NU1106 Unable to satisfy conflicting requests for 'Z': Z (>= 2.0.0) (via project/Root 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                    "NU1106 Unable to satisfy conflicting requests for 'X': X (>= 1.0.0) (via package/A 1.0.0), X (>= 2.0.0) (via package/Y 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                    "NU1106 Unable to satisfy conflicting requests for 'Y': Y (>= 1.0.0) (via package/B 1.0.0), Y (>= 2.0.0) (via package/X 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                    "NU1106 Unable to satisfy conflicting requests for 'W': W (>= 1.0.0) (via package/Z 2.0.0) Framework: (.NETCoreApp,Version=v10.0)");
                r.Success.Should().BeFalse();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "A/1.0.0", "B/1.0.0", "W/1.0.0", "X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0", "Z/2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: Z 2.0.0) -> C 1.0.0 -> Z 1.0.0
        // Z 2.0.0 -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //         -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        // The central version of Z is declared only by C, which is accepted, so it is not rejected, and the legacy resolver can't settle X and Y, which are disputed
        // under each other in its subtree.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralVersionWithOneDeclarerAndDisputesInSubtree_ReportsNU1106LikeLegacy(bool reverseDependencies)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext z = reverseDependencies
                ? ResolverPackage("Z", "2.0.0", ("B", "1.0.0"), ("A", "1.0.0"))
                : ResolverPackage("Z", "2.0.0", ("A", "1.0.0"), ("B", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"),
                ResolverPackage("Z", "1.0.0"),
                z);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                    ["Z"] = new CentralPackageVersion("Z", VersionRange.Parse("2.0.0")),
                }
            };
            project.WithDependency(new LibraryDependency(new LibraryRange("C", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });

            z.Dependencies.Select(d => d.Id).Should().Equal(reverseDependencies ? ["B", "A"] : ["A", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Contain(NuGetLogCode.NU1106);
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Contain(["X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0", "Z/2.0.0"]);
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code + " " + m.Message));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}"));
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: C 1.0.0) -> A 1.0.0 -> C 1.0.0 (pinned) [-> D 1.0.0]
        //                                         -> [V2 (project) ->] V1 (project) -> C (project, 1.0.0) [-> D 1.0.0]
        // The project reference is not eclipsed by the centrally managed version, which is a package dependency, so C has two items with the same version, which the
        // legacy resolver both accepts. C stays disputed, so a dependency under it stays ambiguous and is never settled. Only aliases restore this with the new resolver.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_CentralVersionResolvedToReferencedProject_MatchesLegacy(bool deeperProject, bool projectHasDependency)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("D", "1.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            if (projectHasDependency)
            {
                c = c.WithDependency(ResolverReference("D", "1.0.0"));
            }
            PackageSpec v1 = ProjectTestHelpers.GetPackageSpec("V1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec v2 = ProjectTestHelpers.GetPackageSpec("V2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(v1);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                }
            };
            root.WithDependency(new LibraryDependency(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            root = root.WithTestProjectReference(deeperProject ? v2 : v1);
            PackageSpec[] projects = deeperProject ? [root, c, v1, v2] : [root, c, v1];

            c.Version.Should().Be(NuGetVersion.Parse("1.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "C").Type.Should().Be(LibraryType.Project);
            legacy.LogMessages.Any(m => m.Code == NuGetLogCode.NU1106).Should().Be(projectHasDependency);
            result.Success.Should().Be(legacy.Success);
            result.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code + " " + m.Message));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}/{l.Name}/{l.Version}").Should().BeEquivalentTo(legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}/{l.Name}/{l.Version}"));
            result.LockFile.CentralTransitiveDependencyGroups.SelectMany(g => g.TransitiveDependencies).Select(d => d.Name)
                .Should().BeEquivalentTo(legacy.LockFile.CentralTransitiveDependencyGroups.SelectMany(g => g.TransitiveDependencies).Select(d => d.Name));
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: C and D) -> A 1.0.0 -> X 1.0.0 -> C 1.0.0 -> D 1.0.0
        //                                        -> B 1.0.0 -> X 1.0.0 -> C 1.0.0 -> D 1.0.0
        // D is only referenced when chain is true; A and B have different PrivateAssets.
        [Theory]
        [InlineData(false, LibraryIncludeFlags.All, LibraryIncludeFlags.None, false)]
        [InlineData(true, LibraryIncludeFlags.All, LibraryIncludeFlags.None, false)]
        [InlineData(false, LibraryIncludeFlags.All, LibraryIncludeFlags.All, false)]
        [InlineData(true, LibraryIncludeFlags.All, LibraryIncludeFlags.All, false)]
        [InlineData(false, LibraryIncludeFlags.Compile, LibraryIncludeFlags.Runtime, false)]
        [InlineData(true, LibraryIncludeFlags.Compile, LibraryIncludeFlags.Runtime, false)]
        [InlineData(false, LibraryIncludeFlags.All, LibraryIncludeFlags.Compile, true)]
        [InlineData(true, LibraryIncludeFlags.All, LibraryIncludeFlags.Compile, true)]
        [InlineData(false, LibraryIncludeFlags.All, LibraryIncludeFlags.All, true)]
        [InlineData(true, LibraryIncludeFlags.All, LibraryIncludeFlags.All, true)]
        public async Task ResolverRegression_CentralPinThroughSharedPrivateAndPublicPaths_MatchesLegacy(
            bool aFirst,
            LibraryIncludeFlags aSuppressParent,
            LibraryIncludeFlags bSuppressParent,
            bool chain)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("C", "1.0.0")),
                chain ? ResolverPackage("C", "1.0.0", ("D", "1.0.0")) : ResolverPackage("C", "1.0.0"),
                ResolverPackage("D", "1.0.0"));

            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                    ["D"] = new CentralPackageVersion("D", VersionRange.Parse("1.0.0")),
                }
            };
            LibraryDependency referenceA = new(ResolverReference("A", centrallyManaged: true)) { SuppressParent = aSuppressParent };
            LibraryDependency referenceB = new(ResolverReference("B", centrallyManaged: true)) { SuppressParent = bSuppressParent };
            foreach (LibraryDependency dependency in aFirst ? [referenceA, referenceB] : new[] { referenceB, referenceA })
            {
                root.WithDependency(dependency);
            }

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(aFirst ? ["A", "B"] : ["B", "A"]);
            root.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "A").SuppressParent.Should().Be(aSuppressParent);
            root.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "B").SuppressParent.Should().Be(bSuppressParent);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            string[] expectedLibraries = chain
                ? ["A/1.0.0", "B/1.0.0", "C/1.0.0", "D/1.0.0", "X/1.0.0"]
                : ["A/1.0.0", "B/1.0.0", "C/1.0.0", "X/1.0.0"];
            LibraryIncludeFlags expectedSuppressParent = aSuppressParent & bSuppressParent;
            string[] expectedCentralDependencies = expectedSuppressParent == LibraryIncludeFlags.All ? [] : chain ? ["C", "D"] : ["C"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(expectedLibraries);
                r.LockFile.CentralTransitiveDependencyGroups.SelectMany(g => g.TransitiveDependencies).Select(d => d.Name)
                    .Should().Equal(expectedCentralDependencies);
                r.LockFile.CentralTransitiveDependencyGroups.SelectMany(g => g.TransitiveDependencies).Select(d => d.SuppressParent)
                    .Should().OnlyContain(flags => flags == expectedSuppressParent);
            }
            ValidateRestoreResults(result, legacy);
        }

        // A and B share H -> C -> D, while U and V leave X and Y unsettled.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnsettledGraphWithSharedChainedCentralPins_MatchesLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("H", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("H", "1.0.0")),
                ResolverPackage("H", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("U", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("V", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"));

            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                    ["D"] = new CentralPackageVersion("D", VersionRange.Parse("1.0.0")),
                    ["U"] = new CentralPackageVersion("U", VersionRange.Parse("1.0.0")),
                    ["V"] = new CentralPackageVersion("V", VersionRange.Parse("1.0.0")),
                }
            };
            LibraryDependency a = ResolverReference("A", privateAssets: true, centrallyManaged: true);
            LibraryDependency b = ResolverReference("B", centrallyManaged: true);
            LibraryDependency u = ResolverReference("U", centrallyManaged: true);
            LibraryDependency v = ResolverReference("V", centrallyManaged: true);
            foreach (LibraryDependency dependency in reverseRoots ? [b, a, v, u] : new[] { a, b, u, v })
            {
                root.WithDependency(dependency);
            }

            root.TargetFrameworks.Single().Dependencies.Select(dependency => dependency.Name)
                .Should().Equal(reverseRoots ? ["B", "A", "V", "U"] : ["A", "B", "U", "V"]);
            a.SuppressParent.Should().Be(LibraryIncludeFlags.All);
            b.SuppressParent.Should().Be(LibraryIncludeFlags.None);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            GraphNode<RemoteResolveResult> legacyRoot = legacy.RestoreGraphs.Single().Graphs.Single();
            GraphNode<RemoteResolveResult> centralC = legacyRoot.InnerNodes.Single(node => node.Item?.Key.Name == "C" && node.Item.IsCentralTransitive);
            GraphNode<RemoteResolveResult> centralD = legacyRoot.InnerNodes.Single(node => node.Item?.Key.Name == "D" && node.Item.IsCentralTransitive);
            centralC.ParentNodes.Select(node => node.Key.Name).Should().Equal("H", "H");
            centralC.ParentNodes.Select(node => node.OuterNode!.Key.Name).Should().Equal(reverseRoots ? ["B", "A"] : ["A", "B"]);
            centralD.ParentNodes.Should().ContainSingle().Which.Should().BeSameAs(centralC);
            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(message => message.Code).Should().BeEquivalentTo<NuGetLogCode>([NuGetLogCode.NU1106, NuGetLogCode.NU1106]);
            legacy.LockFile.CentralTransitiveDependencyGroups.SelectMany(group => group.TransitiveDependencies)
                .Select(dependency => (dependency.Name, dependency.SuppressParent))
                .Should().Equal(("C", LibraryIncludeFlags.None), ("D", LibraryIncludeFlags.None));

            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root);
            ValidateRestoreResults(result, legacy);
            AssertExposedGraphMatchesLegacy(legacy, result);
            fallbackGraphs.Should().BeEmpty();

            RestoreResult withoutObserver = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            ValidateRestoreResults(withoutObserver, legacy);
            AssertExposedGraphMatchesLegacy(legacy, withoutObserver);
        }

        // Root -> A (PrivateAssets=All) -> E -> P and Q
        //      -> B                     -> X -> P
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DifferentCentralPinsKeepTheirOwnSuppressions_MatchesLegacy(bool publicFirst)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("P", "1.0.0"), ("Q", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("P", "1.0.0")),
                ResolverPackage("P", "1.0.0"),
                ResolverPackage("Q", "1.0.0"));

            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["P"] = new CentralPackageVersion("P", VersionRange.Parse("1.0.0")),
                    ["Q"] = new CentralPackageVersion("Q", VersionRange.Parse("1.0.0")),
                }
            };
            LibraryDependency privateReference = ResolverReference("A", privateAssets: true, centrallyManaged: true);
            LibraryDependency publicReference = ResolverReference("B", centrallyManaged: true);
            foreach (LibraryDependency dependency in publicFirst ? [publicReference, privateReference] : new[] { privateReference, publicReference })
            {
                root.WithDependency(dependency);
            }

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(publicFirst ? ["B", "A"] : ["A", "B"]);
            root.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "A").SuppressParent.Should().Be(LibraryIncludeFlags.All);
            root.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "B").SuppressParent.Should().Be(LibraryIncludeFlags.None);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}")
                    .Should().BeEquivalentTo("A/1.0.0", "B/1.0.0", "E/1.0.0", "P/1.0.0", "Q/1.0.0", "X/1.0.0");
                r.LockFile.CentralTransitiveDependencyGroups.SelectMany(g => g.TransitiveDependencies).Select(d => d.Name).Should().Equal("P");
            }

            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: E 1.0.0) -> P1 -> B 1.0.0 (PrivateAssets=All, missing)
        //                                              -> P3 -> E 2.0.0 (pinned to 1.0.0) -> P3 1.0.0
        // P3 is first reached through P1, whose suppressions include B, and then through E without suppressions, so it is replaced by an item with the same version.
        // E's parent is the replaced P3, which must still be linked so the central transitive dependency group contains E like legacy.
        [Fact]
        public async Task ResolverRegression_CentralTransitiveDependencyWithParentReplacedBySameVersion_WritesCentralTransitiveGroupLikeLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("E", "1.0.0", ("P3", "1.0.0")));
            PackageSpec p3 = ProjectTestHelpers.GetPackageSpec("P3", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("E", "2.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("B", "1.0.0", true))
                .WithTestProjectReference(p3);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p1);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["E"] = new CentralPackageVersion("E", VersionRange.Parse("1.0.0")),
                }
            };

            p1.TargetFrameworks.Single().Dependencies.Single().SuppressParent.Should().Be(LibraryIncludeFlags.All);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p1, p3);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p1, p3);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().Contain(NuGetLogCode.NU1108);
                r.LockFile.CentralTransitiveDependencyGroups.SelectMany(g => g.TransitiveDependencies).Select(d => d.Name).Should().Equal("E");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: Z 2.0.0) -> P1 1.0.0 -> C 1.0.0 -> Z 1.0.0
        //                                         -> P2 1.0.0 -> C 2.0.0 -> Z 1.0.0
        // Z 2.0.0 -> A 1.0.0 -> D 1.0.0
        //         -> B 1.0.0 -> D 1.0.0
        // The central version of Z is only declared by C, which is disputed, so the legacy resolver marks the subtree of Z as ambiguous until C is settled, reaching D under
        // both A and B, and then accepts it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralVersionDeclaredByDisputedNameWithSharedDependencyInSubtree_MatchesLegacy(bool reverseDependencies)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext z = reverseDependencies
                ? ResolverPackage("Z", "2.0.0", ("B", "1.0.0"), ("A", "1.0.0"))
                : ResolverPackage("Z", "2.0.0", ("A", "1.0.0"), ("B", "1.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P1", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("P2", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("C", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("C", "2.0.0", ("Z", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("Z", "1.0.0"),
                z);
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["P1"] = new CentralPackageVersion("P1", VersionRange.Parse("1.0.0")),
                    ["P2"] = new CentralPackageVersion("P2", VersionRange.Parse("1.0.0")),
                    ["Z"] = new CentralPackageVersion("Z", VersionRange.Parse("2.0.0")),
                }
            };
            project.WithDependency(new LibraryDependency(new LibraryRange("P1", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            project.WithDependency(new LibraryDependency(new LibraryRange("P2", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });

            z.Dependencies.Select(d => d.Id).Should().Equal(reverseDependencies ? ["B", "A"] : ["A", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "A/1.0.0", "B/1.0.0", "C/2.0.0", "D/1.0.0", "P1/1.0.0", "P2/1.0.0", "Z/2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: Z 2.0.0) -> C 1.0.0 -> Z 1.0.0
        // Z 2.0.0 -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //         -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        // Without anything observing the trees that the legacy resolver would create, the new resolver creates the tree like the legacy resolver only when it is needed,
        // which it is here, since the legacy resolver can't settle X and Y.
        [Fact]
        public async Task ResolverRegression_WithoutLegacyTreeObserver_ReportsNU1106LikeLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"),
                ResolverPackage("Z", "1.0.0"),
                ResolverPackage("Z", "2.0.0", ("A", "1.0.0"), ("B", "1.0.0")));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                    ["Z"] = new CentralPackageVersion("Z", VersionRange.Parse("2.0.0")),
                }
            };
            project.WithDependency(new LibraryDependency(new LibraryRange("C", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });

            DependencyGraphResolver.LegacyTreeObserver.Value.Should().BeNull();
            RestoreResult result = await new RestoreCommand(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), project.Clone())).ExecuteAsync();
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            legacy.Success.Should().BeFalse();
            legacy.LogMessages.Select(m => m.Code).Should().Contain(NuGetLogCode.NU1106);
            result.LockFile.PackageSpec.RestoreMetadata.UseLegacyDependencyResolver.Should().BeFalse();
            result.Success.Should().BeFalse();
            result.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code + " " + m.Message));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> a 1.0.0
        //      -> Project2 (CPM) -> a (no version)
        // The dependency of Project2 without a version is eclipsed by the dependency of the project that declares the same package with a version.
        [Fact]
        public async Task ResolverRegression_DependencyWithoutVersionEclipsedByAncestor_MatchesLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("a", "1.0.0"));
            PackageSpec project2 = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, framework: "net10.0");
            project2.TargetFrameworks[0] = new TargetFrameworkInformation(project2.TargetFrameworks[0])
            {
                Dependencies = [new LibraryDependency(new LibraryRange("a", versionRange: null, LibraryDependencyTarget.PackageProjectExternal))]
            };
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = root.WithDependency(ResolverReference("a")).WithTestProjectReference(project2);
            project2.RestoreMetadata.CentralPackageVersionsEnabled = true;
            PackageSpec[] projects = [root, project2];

            project2.TargetFrameworks.Single().Dependencies.Single().LibraryRange.VersionRange.Should().BeNull();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo("package:a/1.0.0", "project:Project2/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }
        // Root -> X 1.0.0 (PrivateAssets=All) -> D 2.0.0
        //      -> D 1.0.0
        // The dependencies of the project are walked even when they have PrivateAssets=All, so the downgrade under X is reported.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DowngradeUnderPrivateAssetsDependencyOfProject_IsReportedLikeLegacy(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0", ("D", "2.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"));
            LibraryDependency[] references = [ResolverReference("X", privateAssets: true), ResolverReference("D")];
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (LibraryDependency reference in reverseReferences ? Enumerable.Reverse(references) : references)
            {
                project.WithDependency(reference);
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseReferences ? ["D", "X"] : ["X", "D"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
                r.LogMessages.Single().Message.Should().Contain("D from 2.0.0 to 1.0.0");
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("D/1.0.0", "X/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: Z 2.0.0) -> A 1.0.0 -> E 1.0.0 -> Z 1.0.0
        //                                         -> B 1.0.0 -> E 2.0.0
        //                                         -> F 1.0.0
        // Z 2.0.0 -> F 2.0.0
        // E 1.0.0 is rejected, so the centrally managed version of Z that only it declared is rejected too, and the downgrade of F under it is not reported.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CentralVersionDeclaredOnlyByRejectedItem_IsNotAccepted(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("E", "2.0.0")),
                ResolverPackage("E", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("E", "2.0.0"),
                ResolverPackage("F", "1.0.0"),
                ResolverPackage("F", "2.0.0"),
                ResolverPackage("Z", "1.0.0"),
                ResolverPackage("Z", "2.0.0", ("F", "2.0.0")));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["F"] = new CentralPackageVersion("F", VersionRange.Parse("1.0.0")),
                    ["Z"] = new CentralPackageVersion("Z", VersionRange.Parse("2.0.0")),
                }
            };
            string[] ids = reverseRoots ? ["B", "A", "F"] : ["A", "B", "F"];
            foreach (string id in ids)
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(ids);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("A/1.0.0", "B/1.0.0", "E/2.0.0", "F/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P0 -> D1 1.0.0
        //      -> Q0 -> D1 2.0.0 -> P1 -> D2 1.0.0
        //                        -> Q1 -> D2 2.0.0 -> P2 -> ...
        // The items under a disputed name are ambiguous, so each pass of the legacy resolver settles one more level of disputes. With 999 levels it settles every
        // item on its last pass.
        [Fact]
        public async Task ResolverRegression_DisputesSettledOneLevelPerPass_SettleOnLastPassLikeLegacy()
        {
            const int Levels = 999;
            using var pathContext = new SimpleTestPathContext();
            List<SimpleTestPackageContext> packages = new();
            for (int level = 1; level <= Levels; level++)
            {
                packages.Add(ResolverPackage($"P{level - 1}", "1.0.0", ($"D{level}", "1.0.0")));
                packages.Add(ResolverPackage($"Q{level - 1}", "1.0.0", ($"D{level}", "2.0.0")));
                packages.Add(ResolverPackage($"D{level}", "1.0.0"));
                packages.Add(level < Levels ? ResolverPackage($"D{level}", "2.0.0", ($"P{level}", "1.0.0"), ($"Q{level}", "1.0.0")) : ResolverPackage($"D{level}", "2.0.0"));
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("P0")).WithDependency(ResolverReference("Q0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            string[] expected = Enumerable.Range(1, Levels).SelectMany(level => new[] { $"D{level}/2.0.0", $"P{level - 1}/1.0.0", $"Q{level - 1}/1.0.0" }).ToArray();
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(expected);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> X (PrivateAssets=All)
        //                      -> A -> M -> X
        //      -> P2 (project) -> N0 -> N -> M
        // M is chosen below A with X suppressed, and then N declares M with the same range while M is already chosen, so M's children are walked again without suppressions.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SameRangeReachedWithoutSuppressions_WalksSuppressedChild(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("N0", "1.0.0", ("N", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", privateAssets: true))
                .WithDependency(ResolverReference("A"));
            PackageSpec p2 = ResolverProject(pathContext, "P2", ["N0"]);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            PackageSpec[] projects = [root, p1, p2];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "package:M/1.0.0", "package:N/1.0.0", "package:N0/1.0.0", "package:X/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> Pa (project) -> A -> C 1.0.0 (package dependency, resolves to project C)
        //      -> Q (project) -> D (PrivateAssets=All)
        //                     -> P (project) -> C (project) -> D
        // The package dependency on C resolves to the project that is also referenced, so both are the same item and their suppressions are combined rather than one replacing the other.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageDependencyResolvedToReferencedProject_CombinesSuppressions(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("D", "1.0.0"));
            PackageSpec c = ResolverProject(pathContext, "C", ["D"]);
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("D", privateAssets: true))
                .WithTestProjectReference(p);
            PackageSpec pa = ResolverProject(pathContext, "Pa", ["A"]);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(q).WithTestProjectReference(pa) : root.WithTestProjectReference(pa).WithTestProjectReference(q);
            PackageSpec[] projects = [root, pa, q, p, c];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "package:D/1.0.0", "project:C/1.0.0", "project:P/1.0.0", "project:Pa/1.0.0", "project:Q/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> W (project) -> C (project)
        //                     -> V (project) -> C 2.0.0 (package reference)
        // W's project reference to C does not eclipse V's package reference to C since they do not share a type constraint, so the higher package version replaces the project.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageReferenceBelowProjectReferenceWithSameName_IsNotEclipsed(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("C", "2.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec v = ProjectTestHelpers.GetPackageSpec("V", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("C", "2.0.0"));
            PackageSpec w = ProjectTestHelpers.GetPackageSpec("W", pathContext.SolutionRoot, framework: "net10.0");
            w = reverseReferences ? w.WithTestProjectReference(v).WithTestProjectReference(c) : w.WithTestProjectReference(c).WithTestProjectReference(v);
            w.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(reverseReferences
                    ? [v.RestoreMetadata.ProjectUniqueName, c.RestoreMetadata.ProjectUniqueName]
                    : [c.RestoreMetadata.ProjectUniqueName, v.RestoreMetadata.ProjectUniqueName]);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);
            PackageSpec[] projects = [root, w, v, c];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:C/2.0.0", "project:V/1.0.0", "project:W/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> W (project) -> C (project)
        //                     -> V (project) -> A 1.0.0 -> C 1.0.0 (package dependency, resolves to project C)
        //                     -> P0 ... P8 1.0.0
        // W has enough dependencies to be looked up by name, which finds the project reference to C that does not eclipse A's package dependency on C.  Only a package declares
        // a dependency with the name of a project, so the restore is not left to the legacy resolver.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageDependencyBelowProjectReferenceWithSameNameAndManyDependencies_IsNotEclipsed(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            string[] padding = Enumerable.Range(0, 9).Select(i => $"P{i}").ToArray();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                [ResolverPackage("A", "1.0.0", ("C", "1.0.0")), .. padding.Select(id => ResolverPackage(id, "1.0.0"))]);
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec v = ResolverProject(pathContext, "V", ["A"]);
            PackageSpec w = ResolverProject(pathContext, "W", padding);
            w = reverseReferences ? w.WithTestProjectReference(v).WithTestProjectReference(c) : w.WithTestProjectReference(c).WithTestProjectReference(v);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);
            PackageSpec[] projects = [root, w, v, c];

            w.TargetFrameworks.Single().Dependencies.Length.Should().BeGreaterThan(8);
            RestoreCommand.HasPackageOrCentralVersionWithProjectName(projects.Select(spec => new ExternalProjectReference(spec.Name, spec, spec.FilePath, [])).ToList()).Should().BeFalse();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    ["package:A/1.0.0", "project:C/1.0.0", "project:V/1.0.0", "project:W/1.0.0", .. padding.Select(id => $"package:{id}/1.0.0")]);
            }
            ValidateRestoreResults(result, legacy);
        }
        // Root -> P (project) -> E (PrivateAssets=All)
        //                     -> C (project) -> E
        //      -> Q (project) -> D (PrivateAssets=All)
        //                     -> C 0.5.0 (package reference)
        //                     -> A -> C 1.0.0 (package dependency, resolves to project C)
        // Q's package reference to C eclipses A's package dependency on C even though that dependency resolves to the project, so C's children are not walked without E suppressed.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageDependencyResolvedToProject_IsEclipsedByPackageReference(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "0.5.0"),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("E", "1.0.0"));
            PackageSpec c = ResolverProject(pathContext, "C", ["E"]);
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("E", privateAssets: true))
                .WithTestProjectReference(c);
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("D", privateAssets: true))
                .WithDependency(ResolverReference("C", "0.5.0"))
                .WithDependency(ResolverReference("A"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(q).WithTestProjectReference(p) : root.WithTestProjectReference(p).WithTestProjectReference(q);
            PackageSpec[] projects = [root, p, q, c];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "project:C/1.0.0", "project:P/1.0.0", "project:Q/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> K (project) -> X (project reference, PrivateAssets=All)
        //                     -> Y (project) -> X (project reference)
        //      -> Z (project) -> X 1.0.0 (package reference, PrivateAssets=All)
        //                     -> Y (project)
        // Z's suppression of the package X does not eclipse Y's project reference to X, so the project X is still reached through Z.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageReferenceSuppression_DoesNotHideTransitiveProjectReference(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("X", "1.0.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec y = ProjectTestHelpers.GetPackageSpec("Y", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(x);
            PackageSpec k = ProjectTestHelpers.GetPackageSpec("K", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(x, privateAssets: LibraryIncludeFlags.All)
                .WithTestProjectReference(y);
            PackageSpec z = ProjectTestHelpers.GetPackageSpec("Z", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", privateAssets: true))
                .WithTestProjectReference(y);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(z).WithTestProjectReference(k) : root.WithTestProjectReference(k).WithTestProjectReference(z);
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(reverseProjects
                    ? [z.RestoreMetadata.ProjectUniqueName, k.RestoreMetadata.ProjectUniqueName]
                    : [k.RestoreMetadata.ProjectUniqueName, z.RestoreMetadata.ProjectUniqueName]);
            PackageSpec[] projects = [root, k, z, y, x];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "project:K/1.0.0", "project:X/1.0.0", "project:Y/1.0.0", "project:Z/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }
        // Root -> A -> C >= 1.0.0 (package dependency, resolves to project C 1.0.0) -> D
        //      -> V2 (project) -> V1 (project) -> C (project, 1.0.0)
        //      -> U2 (project) -> W (project) -> C >= 1.0.0 (PackageReference), where only package C 2.0.0 exists
        // The package reference evicts the project C that A's dependency resolved to, which was chosen with D below it, so the resolver starts over.  The package
        // reference shares a range with A's evicted dependency but is still chosen after starting over.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PackageReferenceEvictingProjectResolvedDependency_IsChosenAfterStartingOver(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "2.0.0"),
                ResolverPackage("D", "1.0.0"));
            PackageSpec c = ResolverProject(pathContext, "C", ["D"]);
            PackageSpec v1 = ProjectTestHelpers.GetPackageSpec("V1", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(c);
            PackageSpec v2 = ProjectTestHelpers.GetPackageSpec("V2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(v1);
            PackageSpec w = ResolverProject(pathContext, "W", ["C"]);
            PackageSpec u2 = ProjectTestHelpers.GetPackageSpec("U2", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(w);
            PackageSpec root = ResolverProject(pathContext, "Root", ["A"]);
            root = reverseProjects ? root.WithTestProjectReference(u2).WithTestProjectReference(v2) : root.WithTestProjectReference(v2).WithTestProjectReference(u2);
            PackageSpec[] projects = [root, c, v1, v2, w, u2];

            c.Version.Should().Be(NuGetVersion.Parse("1.0.0"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1603);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "package:C/2.0.0", "project:U2/1.0.0", "project:V1/1.0.0", "project:V2/1.0.0", "project:W/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P (project) -> E (PrivateAssets=All)
        //                     -> C (project) -> D (PrivateAssets=All)
        //                                    -> A -> D, E
        // C's suppressions include those of its parent P, so A's dependencies on both D and E are suppressed.  When D and E are centrally pinned, they are queued with a path
        // from the project, so no ancestor eclipses them and only the combined suppressions skip them.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SuppressionsOfParentProject_AreCombinedWithOwnSuppressions(bool pinned)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("D", "1.0.0"), ("E", "1.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("E", "1.0.0"));
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("D", privateAssets: true))
                .WithDependency(ResolverReference("A"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("E", privateAssets: true))
                .WithTestProjectReference(c);
            PackageSpec root = pinned
                ? ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                    {
                      "restore": {
                        "centralPackageVersionsManagementEnabled": true,
                        "CentralPackageTransitivePinningEnabled": true
                      },
                      "frameworks": {
                        "net10.0": {
                          "centralPackageVersions": { "D": "1.0.0", "E": "1.0.0" }
                        }
                      }
                    }
                    """)
                : ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = root.WithTestProjectReference(p);
            PackageSpec[] projects = [root, p, c];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "project:C/1.0.0", "project:P/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> T -> D 1.0.0
        //           -> W -> C 1.0.0 (resolves 3.0.0)
        //                -> C 3.0.0 -> D 2.0.0
        // Both of W's declarations resolve C 3.0.0 along the same path, so that path is not an alternate path to C, and D 2.0.0, which is eclipsed by T, is not queued again along it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SiblingDeclarationsResolvedToSameVersion_AreNotAlternatePaths(bool reverseDeclarations)
        {
            using var pathContext = new SimpleTestPathContext();
            SimpleTestPackageContext w = reverseDeclarations
                ? ResolverPackage("W", "1.0.0", ("C", "3.0.0"), ("C", "1.0.0"))
                : ResolverPackage("W", "1.0.0", ("C", "1.0.0"), ("C", "3.0.0"));
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("T", "1.0.0", ("D", "1.0.0"), ("W", "1.0.0")),
                w,
                ResolverPackage("C", "3.0.0", ("D", "2.0.0")),
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"));
            PackageSpec project = ResolverProject(pathContext, "Root", ["T"]);

            w.Dependencies.Select(d => d.Version).Should().Equal(reverseDeclarations ? ["3.0.0", "1.0.0"] : ["1.0.0", "3.0.0"]);

            using var listener = new ResolverWorkListener();
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1603, NuGetLogCode.NU1605]);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("C/3.0.0", "D/1.0.0", "T/1.0.0", "W/1.0.0");
            }
            ValidateRestoreResults(result, legacy);

            // T, D 1.0.0, W, both declarations of C, and D 2.0.0 are each queued once.
            listener.Completed.Where(e => Equals(e.Payload![0], project.FilePath)).Select(e => (int)e.Payload![4]!).Should().Equal(6);
        }

        // self:     Root -> A -> B -> B [1.0.0]
        // ancestor: Root -> A -> B -> C -> B [1.0.0]
        // pinned:   Root -> C -> A (pinned) -> B -> A
        // The dependency has the same name as the item declaring it or as an ancestor in its path, so it is a cycle that is not queued, even when the ancestor is not
        // declared by the project, like the pinned A that is at the top of B's path.
        [Theory]
        [InlineData("self")]
        [InlineData("ancestor")]
        [InlineData("pinned")]
        public async Task ResolverRegression_CycleToAncestor_IsNotQueued(string cycle)
        {
            using var pathContext = new SimpleTestPathContext();
            PackageSpec project;
            if (cycle == "pinned")
            {
                await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                    pathContext.PackageSource,
                    ResolverPackage("C", "1.0.0", ("A", "1.0.0")),
                    ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                    ResolverPackage("B", "1.0.0", ("A", "1.0.0")));
                project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                    {
                      "restore": {
                        "centralPackageVersionsManagementEnabled": true,
                        "CentralPackageTransitivePinningEnabled": true
                      },
                      "frameworks": {
                        "net10.0": {
                          "dependencies": {
                            "C": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true }
                          },
                          "centralPackageVersions": { "A": "1.0.0", "C": "1.0.0" }
                        }
                      }
                    }
                    """);
            }
            else
            {
                await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                    pathContext.PackageSource,
                    ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                    cycle == "self" ? ResolverPackage("B", "1.0.0", ("B", "[1.0.0]")) : ResolverPackage("B", "1.0.0", ("C", "1.0.0")),
                    ResolverPackage("C", "1.0.0", ("B", "[1.0.0]")));
                project = ResolverProject(pathContext, "Root", ["A"]);
            }

            using var listener = new ResolverWorkListener();
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1108);
            }
            ValidateRestoreResults(result, legacy);

            // Every package is queued once, and the dependency that is a cycle is not queued.
            listener.Completed.Where(e => Equals(e.Payload![0], project.FilePath)).Select(e => (int)e.Payload![4]!).Should().Equal(cycle == "self" ? 2 : 3);
        }

        // Root -> A -> E 1.0.0 -> P1 (pinned) -> P2 (pinned) -> X 2.0.0
        //      -> Y -> X 1.0.0
        //      -> B -> C -> D -> F -> E 2.0.0
        // X 2.0.0 evicts X 1.0.0, and then E 2.0.0 evicts E 1.0.0.  P2 was only reached through P1, which was only reached through E 1.0.0, so the eviction of X 1.0.0,
        // whose path goes through P2, is removed too, and X 1.0.0 is chosen again.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PinnedItemReachedThroughEvictedPinnedItem_IsEvicted(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("P1", "1.0.0")),
                ResolverPackage("P1", "1.0.0", ("P2", "1.0.0")),
                ResolverPackage("P2", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("B", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("F", "1.0.0", ("E", "2.0.0")),
                ResolverPackage("E", "2.0.0"));
            string roots = reverseRoots
                ? """
                    "Y": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true },
                    "B": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true },
                    "A": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true }
                  """
                : """
                    "A": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true },
                    "B": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true },
                    "Y": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true }
                  """;
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, $$"""
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": {
                        {{roots}}
                      },
                      "centralPackageVersions": { "A": "1.0.0", "B": "1.0.0", "Y": "1.0.0", "P1": "1.0.0", "P2": "1.0.0" }
                    }
                  }
                }
                """);

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseRoots ? ["Y", "B", "A"] : ["A", "B", "Y"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "A/1.0.0", "B/1.0.0", "C/1.0.0", "D/1.0.0", "E/2.0.0", "F/1.0.0", "X/1.0.0", "Y/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM with transitive pinning: A [2.0.0,)) -> A [1.0.0,) (VersionOverride) -> B 1.0.0
        // A direct package reference is not pinned to the central package version, so its VersionOverride is used.
        [Fact]
        public async Task ResolverRegression_DirectPackageReferenceWithVersionOverride_IsNotPinned()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("B", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": {
                        "A": { "version": "[1.0.0,)", "target": "Package", "versionOverride": "[1.0.0,)" }
                      },
                      "centralPackageVersions": { "A": "[2.0.0,)" }
                    }
                  }
                }
                """);

            LibraryDependency a = project.TargetFrameworks.Single().Dependencies.Single();
            a.LibraryRange.VersionRange.Should().Be(VersionRange.Parse("[1.0.0,)"));
            project.TargetFrameworks.Single().CentralPackageVersions["A"].VersionRange.Should().Be(VersionRange.Parse("[2.0.0,)"));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("A/1.0.0", "B/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> S (project reference)                         Root -> P1 (project) -> T 1.0.0
        //                      -> M (project) -> S (project reference)                               -> M (project) -> I (project) -> T 1.0.0
        //                                     -> Y (PrivateAssets=All)                                               -> Y (PrivateAssets=All)
        //                      -> Z (PrivateAssets=All)                                              -> Z (PrivateAssets=All)
        //      -> P2 (project) -> M (project)                                        -> P2 (project) -> M (project)
        //                      -> S 1.0.0 (package reference, PrivateAssets=All)                     -> I 1.0.0 (package reference, PrivateAssets=All)
        //                      -> Z (PrivateAssets=All)                                              -> Z (PrivateAssets=All)
        // The item below M has more suppressions than the one P1 declares and is eclipsed by P1, so it is queued again along P2's path to M, which suppresses everything P1's path to M does.
        // P2 also suppresses the package with the name of the project S or I, which does not suppress the project along that path, so the item is still queued again.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ResolverRegression_AlternatePathSuppressingPackage_DoesNotSuppressProjectWithSameName(bool throughIntermediate, bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("T", "1.0.0"), ResolverPackage("Y", "1.0.0"));
            string suppressedName = throughIntermediate ? "I" : "S";
            PackageSpec suppressedProject = ProjectTestHelpers.GetPackageSpec(suppressedName, pathContext.SolutionRoot, framework: "net10.0");
            if (throughIntermediate)
            {
                suppressedProject.WithDependency(ResolverReference("T"));
            }
            PackageSpec m = ProjectTestHelpers.GetPackageSpec("M", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("Y", privateAssets: true))
                .WithTestProjectReference(suppressedProject);
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("Z", privateAssets: true));
            p1 = throughIntermediate ? p1.WithDependency(ResolverReference("T")).WithTestProjectReference(m) : p1.WithTestProjectReference(suppressedProject).WithTestProjectReference(m);
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference(suppressedName, privateAssets: true))
                .WithDependency(ResolverReference("Z", privateAssets: true))
                .WithTestProjectReference(m);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            PackageSpec[] projects = [root, p1, p2, m, suppressedProject];

            p2.TargetFrameworks.Single().Dependencies.Single(d => d.Name == suppressedName).LibraryRange.TypeConstraint.Should().Be(LibraryDependencyTarget.Package);

            using var listener = new ResolverWorkListener();
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            int queuedItemCount = throughIntermediate ? (reverseProjects ? 9 : 8) : 7;
            listener.Completed.Where(e => Equals(e.Payload![0], root.FilePath)).Select(e => (int)e.Payload![4]!).Should().Equal(queuedItemCount);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    throughIntermediate
                        ? ["package:T/1.0.0", "project:I/1.0.0", "project:M/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0"]
                        : ["project:M/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0", "project:S/1.0.0"]);
            }
            ValidateRestoreResults(result, legacy);

            // Both aliases and the original graph use the new resolver; each queues the item below M again along P2's path when P1 comes first.
            listener.Completed.Where(e => Equals(e.Payload![0], root.FilePath)).Select(e => (int)e.Payload![4]!).Should().Equal(queuedItemCount, queuedItemCount, queuedItemCount);
        }

        // Root -> P (project) -> X 1.0.0
        // Root prunes X from P's dependencies; legacy does not implement transitive pruning.
        [Fact]
        public async Task ResolverRegression_PrunedDependencyOfProject_IsNotADependencyOfProject()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("X", "1.0.0"));
            PackageSpec p = ResolverProject(pathContext, "P", ["X"]);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "frameworks": {
                    "net10.0": {
                      "packagesToPrune": { "X": "(,1.0.0]" }
                    }
                  }
                }
                """).WithTestProjectReference(p);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal("package:X/1.0.0", "project:P/1.0.0");
            legacy.LockFile.Targets.Single().Libraries[1].Dependencies.Select(d => d.Id).Should().Equal("X");

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().Equal("project:P/1.0.0");
            result.LockFile.Targets.Single().Libraries.Single().Dependencies.Should().BeEmpty();
        }

        // An unused central version named P must not make a restore retain a pruned dependency.
        [Fact]
        public async Task ResolverRegression_ProjectNameCollision_DoesNotDisablePruning()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "A": { "version": "1.0.0", "target": "Package", "versionCentrallyManaged": true } },
                      "centralPackageVersions": { "A": "1.0.0", "P": "1.0.0" },
                      "packagesToPrune": { "X": "(,1.0.0]" }
                    }
                  }
                }
                """).WithTestProjectReference(p);

            RestoreCommand.HasPackageOrCentralVersionWithProjectName(
                [new ExternalProjectReference("Root", root, root.FilePath, ["P"]), new ExternalProjectReference("P", p, p.FilePath, [])])
                .Should().BeTrue();
            root.TargetFrameworks.Single().PackagesToPrune.Should().ContainKey("X");

            PackageSpec control = root.Clone();
            TargetFrameworkInformation framework = control.TargetFrameworks.Single();
            control.TargetFrameworks[0] = new TargetFrameworkInformation(framework)
            {
                CentralPackageVersions = framework.CentralPackageVersions
                    .Where(pair => pair.Key != "P")
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            };
            RestoreResult controlResult = await RunResolverRegressionAsync(pathContext, useLegacy: false, control, p);
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            controlResult.Success.Should().BeTrue();
            controlResult.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().NotContain("X");
            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().Contain("X");
            result.Success.Should().BeTrue();
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name).Should().NotContain("X");
        }

        // Root prunes X from the referenced CPM project's declarations; legacy does not implement transitive pruning.
        [Fact]
        public async Task ResolverRegression_PrunedDependencyOfCentralPinningProject_IsNotADependencyOfProject()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "3.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("P", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "X": { "version": "[1.0.0, 2.0.0)", "target": "Package", "versionCentrallyManaged": true } },
                      "centralPackageVersions": { "X": "[1.0.0, 2.0.0)" }
                    }
                  }
                }
                """);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { "X": { "version": "3.0.0", "target": "Package" } },
                      "packagesToPrune": { "X": "(,1.0.0]" }
                    }
                  }
                }
                """).WithTestProjectReference(p);

            p.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();
            root.TargetFrameworks.Single().PackagesToPrune.Should().ContainKey("X");

            PackageSpec control = p.Clone();
            control.RestoreMetadata.CentralPackageTransitivePinningEnabled = false;
            RestoreResult controlResult = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, control);
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root, p);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, p);

            controlResult.LogMessages.Select(m => m.Code).Should().NotContain(NuGetLogCode.NU1608);
            controlResult.LockFile.Targets.Single().Libraries.Single(l => l.Name == "P").Dependencies.Should().BeEmpty();
            legacy.LogMessages.Select(m => m.Code).Should().Contain(NuGetLogCode.NU1608);
            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "P").Dependencies.Select(d => d.Id).Should().Contain("X");
            result.LogMessages.Select(m => m.Code).Should().NotContain(NuGetLogCode.NU1608);
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "P").Dependencies.Should().BeEmpty();
        }

        // Root -> P 1.0.0 (package reference)
        //      -> Q (project) -> P (project reference, PrivateAssets=All), which uses central package management with transitive pinning and has a central version of Z
        // The legacy resolver gives the project P a dependency on Z, but the package P that is chosen instead keeps its own dependencies.
        [Fact]
        public async Task ResolverRegression_PackageWithNameOfCentralTransitivePinningProject_KeepsItsDependencies()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("P", "1.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("P", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "Z": "1.0.0" }
                    }
                  }
                }
                """);
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p, privateAssets: LibraryIncludeFlags.All);
            PackageSpec root = ResolverProject(pathContext, "Root", ["P"]).WithTestProjectReference(q);
            PackageSpec[] projects = [root, q, p];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo("package:P/1.0.0", "project:Q/1.0.0");
                r.LockFile.Targets.Single().Libraries.Single(l => l.Name == "P").Dependencies.Should().BeEmpty();
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P (project) -> X (project reference, PrivateAssets=All)
        //                     -> C (project) -> X 1.0.0 (PrivateAssets=All)
        //                                    -> A -> X 1.0.0
        // X is centrally pinned, so A's dependency on the package X is queued with a path from the project and is only skipped because C suppresses the package X.  C's suppression
        // of the package is combined with P's suppression of the project X rather than replaced by it.
        [Fact]
        public async Task ResolverRegression_SuppressionsOfSameDependencyWithDifferentTypes_AreCombined()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec c = ProjectTestHelpers.GetPackageSpec("C", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("X", privateAssets: true))
                .WithDependency(ResolverReference("A"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(x, privateAssets: LibraryIncludeFlags.All)
                .WithTestProjectReference(c);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "X": "1.0.0" }
                    }
                  }
                }
                """)
                .WithTestProjectReference(p);
            PackageSpec[] projects = [root, p, c, x];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "project:C/1.0.0", "project:P/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> S 1.0.0
        //                      -> M -> S 2.0.0 -> X 1.0.0
        //      -> P2 (project) -> M
        //                      -> X 1.0.0 (PrivateAssets=All)
        // S 2.0.0 is eclipsed below P1 by its declaration of S, so it is only walked along P2's path to M, which suppresses X.  X is centrally pinned, so S's dependency on it
        // is queued with a path from the project and is only skipped because of the suppressions of that path.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ItemQueuedAlongAlternatePath_HasSuppressionsOfThatPath(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("M", "1.0.0", ("S", "2.0.0")),
                ResolverPackage("S", "1.0.0"),
                ResolverPackage("S", "2.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec p1 = ResolverProject(pathContext, "P1", ["S", "M"]);
            PackageSpec p2 = ResolverProject(pathContext, "P2", ["M"])
                .WithDependency(ResolverReference("X", privateAssets: true));
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "X": "1.0.0" }
                    }
                  }
                }
                """);
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            PackageSpec[] projects = [root, p1, p2];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:M/1.0.0", "package:S/2.0.0", "project:P1/1.0.0", "project:P2/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> S 1.0.0
        //                      -> M (project) -> S 2.0.0 -> X 1.0.0
        //                                                -> Y 1.0.0
        //                                                -> Z 1.0.0
        //                                     -> X 1.0.0 (PrivateAssets=All)
        //                                     -> Z 1.0.0 (PrivateAssets=All, when mSuppressesZ)
        //      -> P2 (project) -> M (project)
        //                      -> Y 1.0.0 (PrivateAssets=All)
        // S 2.0.0 is eclipsed below P1 by its declaration of S, so it is only walked along P2's path to M.  X, Y and Z are centrally pinned, so S's dependencies on them are queued with a
        // path from the project and are only skipped because M, which is still on that path, suppresses X (and Z) and P2 suppresses Y.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ResolverRegression_ItemQueuedAlongAlternatePath_KeepsSuppressionsBelowThatPath(bool reverseProjects, bool mSuppressesZ)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("S", "1.0.0"),
                ResolverPackage("S", "2.0.0", ("X", "1.0.0"), ("Y", "1.0.0"), ("Z", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec m = ProjectTestHelpers.GetPackageSpec("M", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("S", "2.0.0"))
                .WithDependency(ResolverReference("X", privateAssets: true));
            if (mSuppressesZ)
            {
                m = m.WithDependency(ResolverReference("Z", privateAssets: true));
            }
            PackageSpec p1 = ResolverProject(pathContext, "P1", ["S"]).WithTestProjectReference(m);
            PackageSpec p2 = ResolverProject(pathContext, "P2", [])
                .WithDependency(ResolverReference("Y", privateAssets: true))
                .WithTestProjectReference(m);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "X": "1.0.0", "Y": "1.0.0", "Z": "1.0.0" }
                    }
                  }
                }
                """);
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            PackageSpec[] projects = [root, p1, p2, m];

            m.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "X").SuppressParent.Should().Be(LibraryIncludeFlags.All);
            p2.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "Y").SuppressParent.Should().Be(LibraryIncludeFlags.All);
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    new[] { "package:S/2.0.0", "project:M/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0" }.Concat(mSuppressesZ ? Array.Empty<string>() : new[] { "package:Z/1.0.0" }));
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P1 (project) -> S 1.0.0 (when p1DeclaresS)
        //                      -> M (project) -> S 2.0.0 -> X 1.0.0
        //                                     -> X (no version, PrivateAssets=All when privateAssets)
        //      -> P2 (project) -> M (project)
        // X is centrally pinned, so S's dependency on it is queued with a path from the project.  Like the legacy resolver, where M's dependency on X eclipses S's dependency on it
        // whatever its version, M's private dependency on X without a version suppresses it, both when S is walked directly below M and when S is eclipsed below P1 by its
        // declaration of S and is only walked along P2's path to M.  When it is not private, X is still in the graph, so S's dependency on it is not suppressed on either path.
        [Theory]
        [InlineData(false, false, true)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        [InlineData(false, false, false)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        public async Task ResolverRegression_CentrallyPinnedDependencyBelowDependencyWithoutVersion_IsSuppressedOnlyIfPrivateLikeLegacy(bool reverseProjects, bool p1DeclaresS, bool privateAssets)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("S", "1.0.0"),
                ResolverPackage("S", "2.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"));
            PackageSpec m = ProjectTestHelpers.GetPackageSpec("M", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(ResolverReference("S", "2.0.0"))
                .WithDependency(new LibraryDependency(new LibraryRange("X", versionRange: null, LibraryDependencyTarget.Package)) { SuppressParent = privateAssets ? LibraryIncludeFlags.All : LibraryIncludeFlags.None });
            PackageSpec p1 = ResolverProject(pathContext, "P1", p1DeclaresS ? ["S"] : []).WithTestProjectReference(m);
            PackageSpec p2 = ResolverProject(pathContext, "P2", []).WithTestProjectReference(m);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "X": "1.0.0" }
                    }
                  }
                }
                """);
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            PackageSpec[] projects = [root, p1, p2, m];

            LibraryDependency x = m.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "X");
            x.LibraryRange.VersionRange.Should().BeNull();
            x.SuppressParent.Should().Be(privateAssets ? LibraryIncludeFlags.All : LibraryIncludeFlags.None);
            p1.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().BeEquivalentTo(p1DeclaresS ? ["S"] : Array.Empty<string>());
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled.Should().BeTrue();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            string[] expected = privateAssets
                ? ["package:S/2.0.0", "project:M/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0"]
                : ["package:S/2.0.0", "package:X/1.0.0", "project:M/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0"];
            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(expected);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: X 1.0.0) -> M (project) -> X (no version)
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_VersionlessDeclarationReachesCentralPin_MatchesLegacy(bool privateAssets)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, ResolverPackage("X", "1.0.0"));
            PackageSpec m = ProjectTestHelpers.GetPackageSpec("M", pathContext.SolutionRoot, framework: "net10.0")
                .WithDependency(new LibraryDependency(new LibraryRange("X", versionRange: null, LibraryDependencyTarget.Package))
                {
                    SuppressParent = privateAssets ? LibraryIncludeFlags.All : LibraryIncludeFlags.None,
                });
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0")
                .WithTestProjectReference(m);
            root.RestoreMetadata.CentralPackageVersionsEnabled = true;
            root.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            root.TargetFrameworks[0] = new TargetFrameworkInformation(root.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["X"] = new CentralPackageVersion("X", VersionRange.Parse("1.0.0")),
                },
            };
            LibraryDependency declaration = m.TargetFrameworks.Single().Dependencies.Single();
            declaration.LibraryRange.VersionRange.Should().BeNull();
            declaration.SuppressParent.Should().Be(privateAssets ? LibraryIncludeFlags.All : LibraryIncludeFlags.None);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root, m);
            legacy.Success.Should().BeTrue();
            legacy.LogMessages.Should().BeEmpty();
            legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}")
                .Should().Equal(privateAssets ? ["project:M/1.0.0"] : ["package:X/1.0.0", "project:M/1.0.0"]);

            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root, m);
            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}")
                .Should().Equal(privateAssets ? ["project:M/1.0.0"] : ["package:X/1.0.0", "project:M/1.0.0"]);
            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root -> P1 (project) -> S 1.0.0
        //                      -> X 1.0.0 (PrivateAssets=All)
        //                      -> M (project) -> S 2.0.0 -> X 1.0.0
        //      -> P2 (project) -> S 1.0.0
        //                      -> Z 1.0.0 (PrivateAssets=All)
        //                      -> M (project)
        //      -> P3 (project) -> Z 1.0.0 (PrivateAssets=All)
        //                      -> M (project)
        // S 2.0.0 is eclipsed below P1 and P2 by their declarations of S, so it is only walked along P3's path to M, which suppresses what P2's path does but not X.  X is centrally
        // pinned, so S's dependency on it is queued with a path from the project, and it is not skipped because of P1's suppression of X, which is not on P3's path.
        [Theory]
        [InlineData(new[] { 1, 2, 3 })]
        [InlineData(new[] { 1, 3, 2 })]
        [InlineData(new[] { 2, 1, 3 })]
        [InlineData(new[] { 2, 3, 1 })]
        [InlineData(new[] { 3, 1, 2 })]
        [InlineData(new[] { 3, 2, 1 })]
        public async Task ResolverRegression_ItemQueuedAlongAlternatePath_DoesNotKeepSuppressionsOfReplacedPath(int[] order)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("S", "1.0.0"),
                ResolverPackage("S", "2.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("Z", "1.0.0"));
            PackageSpec m = ResolverProject(pathContext, "M", []).WithDependency(ResolverReference("S", "2.0.0"));
            PackageSpec p1 = ResolverProject(pathContext, "P1", ["S"]).WithDependency(ResolverReference("X", privateAssets: true)).WithTestProjectReference(m);
            PackageSpec p2 = ResolverProject(pathContext, "P2", ["S"]).WithDependency(ResolverReference("Z", privateAssets: true)).WithTestProjectReference(m);
            PackageSpec p3 = ResolverProject(pathContext, "P3", []).WithDependency(ResolverReference("Z", privateAssets: true)).WithTestProjectReference(m);
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "X": "1.0.0" }
                    }
                  }
                }
                """);
            PackageSpec[] referenced = [p1, p2, p3];
            foreach (int index in order)
            {
                root = root.WithTestProjectReference(referenced[index - 1]);
            }
            PackageSpec[] projects = [root, p1, p2, p3, m];

            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath)).Should().Equal(order.Select(index => "P" + index));
            p1.TargetFrameworks.Single().Dependencies.Single(d => d.Name == "X").SuppressParent.Should().Be(LibraryIncludeFlags.All);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:S/2.0.0", "package:X/1.0.0", "project:M/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0", "project:P3/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //      -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        //                 -> C 1.0.0 -> B (cycle)      (cycle)
        //      -> Q 2.0.0, P (project, CPM with transitive pinning: Q [1.0.0, 2.0.0))      (project)
        // The legacy resolver gives up on X and Y, and the graph it creates still reports the cycle below B and gives P its central version of Q as a dependency, which is checked for the resolved Q.
        [Theory]
        [InlineData("cycle", false)]
        [InlineData("cycle", true)]
        [InlineData("project", false)]
        [InlineData("project", true)]
        public async Task ResolverRegression_GraphLeftUnsettled_IsCreatedLikeLegacy(string extra, bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                extra == "cycle" ? ResolverPackage("B", "1.0.0", ("Y", "1.0.0"), ("C", "1.0.0")) : ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("Q", "2.0.0"),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"));
            PackageSpec p = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("P", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "Q": "[1.0.0, 2.0.0)" }
                    }
                  }
                }
                """);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            string[] ids = reverseRoots ? ["B", "A"] : ["A", "B"];
            foreach (string id in ids)
            {
                root.WithDependency(ResolverReference(id));
            }
            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(ids);
            PackageSpec[] projects = extra == "project" ? [root.WithDependency(ResolverReference("Q", "2.0.0")).WithTestProjectReference(p), p] : [root];

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo<NuGetLogCode>(extra == "cycle"
                    ? [NuGetLogCode.NU1106, NuGetLogCode.NU1106, NuGetLogCode.NU1108]
                    : [NuGetLogCode.NU1106, NuGetLogCode.NU1106, NuGetLogCode.NU1608]);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo<string>(extra == "cycle"
                    ? ["A/1.0.0", "B/1.0.0", "C/1.0.0", "X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0"]
                    : ["A/1.0.0", "B/1.0.0", "P/1.0.0", "Q/2.0.0", "X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0"]);
            }
            ValidateRestoreResults(result, legacy);
            AssertExposedGraphMatchesLegacy(legacy, result);
            fallbackGraphs.Should().BeEmpty();
        }

        // A and C both reach X 1.0.0 -> Y 2.0.0, while B reaches Y 1.0.0 -> X 2.0.0.
        // X and Y remain unsettled, and both occurrences of X's request for Y must be reported.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnsettledSharedPaths_PreserveEveryConflictRequest(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"));
            string[] order = reverseRoots ? ["C", "B", "A"] : ["A", "B", "C"];
            PackageSpec root = ResolverProject(pathContext, "Root", order);
            root.TargetFrameworks.Single().Dependencies.Select(dependency => dependency.Name).Should().Equal(order);

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
            ConcurrentQueue<string> fallbackGraphs = new();
            RestoreResult result = await RunResolverRegressionObservingFallbackAsync(pathContext, () => fallbackGraphs.Enqueue("Legacy graph analysis selected"), root);

            foreach (RestoreResult restore in new[] { legacy, result })
            {
                restore.Success.Should().BeFalse();
                restore.LogMessages.Select(message => message.Code).Should().BeEquivalentTo([NuGetLogCode.NU1106, NuGetLogCode.NU1106]);
                ResolverConflict conflict = restore.RestoreGraphs.Single().Conflicts.Single(conflict => conflict.Name == "Y");
                conflict.Requests.Should().HaveCount(3);
                conflict.Requests.Count(request => request.Requestor.Name == "X" && request.Requestor.Version.Equals(NuGetVersion.Parse("1.0.0"))
                    && request.Request.VersionRange?.Equals(VersionRange.Parse("2.0.0")) == true).Should().Be(2);
                restore.LockFile.Targets.Single().Libraries.Select(library => $"{library.Name}/{library.Version}").Should().BeEquivalentTo(
                    "A/1.0.0", "B/1.0.0", "C/1.0.0", "X/1.0.0", "X/2.0.0", "Y/1.0.0", "Y/2.0.0");
            }

            ValidateRestoreResults(result, legacy);
            fallbackGraphs.Should().BeEmpty();
        }

        // Root (CPM with transitive pinning: C 1.0.0, F 1.0.0) -> P1 (project) -> B 1.0.0 -> F 3.0.0 (pinned to 1.0.0) -> C 2.0.0 (pinned to 1.0.0)
        //                                                     -> P2 (project) -> D 1.0.0 -> C 2.0.0 (pinned to 1.0.0)
        // C 1.0.0 -> B 2.0.0 (unavailable), D 2.0.0 (unavailable), F 3.0.0 (pinned to 1.0.0)
        // The unresolved B and D that C declares evict the items that C and F were reached through, so the walk starts over with the same evictions and is left unsettled.
        // The legacy resolver reports no conflicts for this graph, but loses B and D, so the graph is still created like the legacy resolver creates it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_WalkLeftUnsettledWithoutLegacyConflicts_IsCreatedLikeLegacy(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("F", "3.0.0")),
                ResolverPackage("C", "1.0.0", ("B", "2.0.0"), ("D", "2.0.0"), ("F", "3.0.0")),
                ResolverPackage("D", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("F", "1.0.0", ("C", "2.0.0")));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("B"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("D"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "C": "1.0.0", "F": "1.0.0" }
                    }
                  }
                }
                """);
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            PackageSpec[] projects = [root, p1, p2];

            DependencyGraphResolver.LegacyTreeObserver.Value.Should().BeNull();
            RestoreResult resultWithoutObserver = await new RestoreCommand(
                ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), projects.Select(p => p.Clone()).ToArray())).ExecuteAsync();
            resultWithoutObserver.LogMessages.Count(m => m.Code == NuGetLogCode.NU1109).Should().Be(2);
            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            root.TargetFrameworks.Single().Dependencies.Should().BeEmpty();
            root.TargetFrameworks.Single().CentralPackageVersions.Keys.Should().BeEquivalentTo("C", "F");
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => Path.GetFileNameWithoutExtension(r.ProjectPath)).Should().Equal(reverseProjects ? ["P2", "P1"] : ["P1", "P2"]);

            foreach (RestoreResult r in new[] { legacy, result, resultWithoutObserver })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1102, NuGetLogCode.NU1102, NuGetLogCode.NU1000, NuGetLogCode.NU1000, NuGetLogCode.NU1109, NuGetLogCode.NU1109]);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:C/1.0.0", "package:F/1.0.0", "project:P1/1.0.0", "project:P2/1.0.0");
            }

            ValidateRestoreResults(result, legacy);
            ValidateRestoreResults(resultWithoutObserver, legacy);
        }

        // Root -> X 0.5.0 (package reference)
        //      -> A 1.0.0 -> X 1.0.0 (package dependency, resolves to project X)
        //                 -> P 1.0.0 (package dependency, resolves to project P) -> X (project reference)
        //      -> Q (project) -> P (project reference, PrivateAssets=All)
        // A's dependency on X eclipses P's project reference to X even though the project X has a higher version than the chosen package X, so the package X is kept and
        // A's dependency on X is reported as a downgrade.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_ProjectReferenceEclipsedByPackageDependency_DoesNotReplaceLowerPackage(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0"), ("P", "1.0.0")),
                ResolverPackage("X", "0.5.0"));
            PackageSpec x = ProjectTestHelpers.GetPackageSpec("X", pathContext.SolutionRoot, framework: "net10.0");
            PackageSpec p = ProjectTestHelpers.GetPackageSpec("P", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(x);
            PackageSpec q = ProjectTestHelpers.GetPackageSpec("Q", pathContext.SolutionRoot, framework: "net10.0").WithTestProjectReference(p, privateAssets: LibraryIncludeFlags.All);
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            root = reverseReferences
                ? root.WithDependency(ResolverReference("A")).WithDependency(ResolverReference("X", "0.5.0")).WithTestProjectReference(q)
                : root.WithTestProjectReference(q).WithDependency(ResolverReference("X", "0.5.0")).WithDependency(ResolverReference("A"));
            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(reverseReferences ? ["A", "X"] : ["X", "A"]);
            PackageSpec[] projects = [root, q, p, x];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);
            await AssertAliasesMatchLegacyAsync(pathContext, legacy, projects);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Select(m => m.Code).Should().Equal(NuGetLogCode.NU1605);
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "package:A/1.0.0", "package:X/0.5.0", "project:P/1.0.0", "project:Q/1.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A -> X -> Y 2.0
        //           -> B -> X
        //           -> Y 1.0
        //      -> C -> B
        // X below A -> B is eclipsed by A, but B is also reached through C, where X is not eclipsed, so Y 2.0 below X is a cousin of Y 1.0 and wins.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_EclipsedItemWithSameVersionAsChosen_IsWalkedAlongAlternatePathOfIntermediate(bool reverseReferences)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "1.0.0"), ("B", "1.0.0"), ("Y", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("Y", "1.0.0"),
                ResolverPackage("Y", "2.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseReferences ? ["C", "A"] : ["A", "C"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            legacy.Success.Should().BeTrue();
            result.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => l.Name + " " + l.Version).Should().BeEquivalentTo(legacy.LockFile.Targets.Single().Libraries.Select(l => l.Name + " " + l.Version));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P0 (project) -> A (PrivateAssets=All), M -> C1 -> ... -> Cn
        //      -> P1 (project) -> B (PrivateAssets=All), M
        //      -> P2 (project) -> A (PrivateAssets=All), M
        //      ...
        // M is reached with incomparable suppressions, alternating between them.  It is walked once with each set of suppressions, not again whenever it is reached with a set
        // that it was already walked with.
        [Fact]
        public async Task ResolverRegression_AlternatingIncomparableSuppressions_QueuesBoundedWork()
        {
            const int projectCount = 10;
            const int chainLength = 10;
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext> { ResolverPackage("A", "1.0.0"), ResolverPackage("B", "1.0.0"), ResolverPackage("M", "1.0.0", ("C1", "1.0.0")) };
            for (int i = 1; i <= chainLength; i++)
            {
                packages.Add(i < chainLength ? ResolverPackage($"C{i}", "1.0.0", ($"C{i + 1}", "1.0.0")) : ResolverPackage($"C{i}", "1.0.0"));
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec root = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            var projects = new List<PackageSpec> { root };
            for (int i = 0; i < projectCount; i++)
            {
                PackageSpec project = ProjectTestHelpers.GetPackageSpec($"P{i}", pathContext.SolutionRoot, framework: "net10.0");
                project.WithDependency(ResolverReference(i % 2 == 0 ? "A" : "B", privateAssets: true));
                project.WithDependency(ResolverReference("M"));
                root = root.WithTestProjectReference(project);
                projects.Add(project);
            }
            projects[0] = root;
            RestoreResult result;
            EventWrittenEventArgs completed;
            using (var listener = new ResolverWorkListener())
            {
                result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects.ToArray());
                completed = listener.Completed.Single(e => Equals(e.Payload![0], root.FilePath));
            }

            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects.ToArray());

            legacy.Success.Should().BeTrue();
            legacy.LockFile.Targets.Single().Libraries.Should().HaveCount(projectCount + chainLength + 1);
            ValidateRestoreResults(result, legacy);
            ((int)completed.Payload![4]!).Should().BeLessThanOrEqualTo(3 * (projectCount + chainLength));
        }

        // Root -> D 1.0.0 -> Z 1.0.0 -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //                           -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        //      -> E 1.0.0 -> Z 2.0.0
        // X and Y would never settle, but they are only under Z 1.0.0, which the legacy resolver rejects because Z 2.0.0 has a higher version, so it settles every item.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnsettledItemsUnderRejectedVersion_AreSettledLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("D", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("Z", "2.0.0")),
                ResolverPackage("Z", "1.0.0", ("A", "1.0.0"), ("B", "1.0.0")),
                ResolverPackage("Z", "2.0.0"),
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["E", "D"] : ["D", "E"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("D/1.0.0", "E/1.0.0", "Z/2.0.0");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> D 1.0.0 -> Z 1.0.0 -> W 1.0.0 -> A 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //      -> E 1.0.0 -> Z 2.0.0            -> B 1.0.0 -> Y 1.0.0 -> X 2.0.0
        //      -> F 1.0.0 -> W 1.0.0
        // W is under both the rejected Z 1.0.0 and the accepted F 1.0.0, so only the position under Z 1.0.0 is rejected, and X and Y under the other position are never settled.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedItemUnderRejectedAndAcceptedParents_IsOnlyRejectedUnderRejectedParent(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("D", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("Z", "2.0.0")),
                ResolverPackage("F", "1.0.0", ("W", "1.0.0")),
                ResolverPackage("Z", "1.0.0", ("W", "1.0.0")),
                ResolverPackage("Z", "2.0.0"),
                ResolverPackage("W", "1.0.0", ("A", "1.0.0"), ("B", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["F", "E", "D"] : ["D", "E", "F"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1106, NuGetLogCode.NU1106]);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: C 1.0.0) -> E 1.0.0 -> N 1.0.0 -> P 1.0.0 -> X 1.0.0 -> Y 2.0.0
        //                                                            -> Q 1.0.0 -> Y 1.0.0 -> X 2.0.0
        //                                                  -> D 1.0.0 -> K 1.0.0, M 1.0.0, C 1.0.0
        //                                         -> F 1.0.0 -> D 2.0.0
        //                                         -> G 1.0.0 -> M 1.0.0 -> N 1.0.0
        // C 1.0.0 -> K 1.0.0 -> N 2.0.0
        // N 1.0.0 is rejected under E on the first pass, because of N 2.0.0 under the central version of C, but under G it is only settled after D 1.0.0 is rejected,
        // which rejects the central version of C and N 2.0.0, so it is accepted there and the cycle under it is left unsettled.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedItemRejectedBeforeHigherVersionIsRejected_IsAcceptedUnderOtherParentLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("E", "1.0.0", ("N", "1.0.0"), ("D", "1.0.0")),
                ResolverPackage("F", "1.0.0", ("D", "2.0.0")),
                ResolverPackage("G", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("D", "1.0.0", ("K", "1.0.0"), ("M", "1.0.0"), ("C", "1.0.0")),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("C", "1.0.0", ("K", "1.0.0")),
                ResolverPackage("K", "1.0.0", ("N", "2.0.0")),
                ResolverPackage("M", "1.0.0", ("N", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("P", "1.0.0"), ("Q", "1.0.0")),
                ResolverPackage("N", "2.0.0"),
                ResolverPackage("P", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Y", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Y", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["E"] = new CentralPackageVersion("E", VersionRange.Parse("1.0.0")),
                    ["F"] = new CentralPackageVersion("F", VersionRange.Parse("1.0.0")),
                    ["G"] = new CentralPackageVersion("G", VersionRange.Parse("1.0.0")),
                    ["H"] = new CentralPackageVersion("H", VersionRange.Parse("1.0.0")),
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                }
            };
            string[] ids = reverseRoots ? ["G", "F", "E"] : ["E", "F", "G"];
            foreach (string id in ids)
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(ids);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code + " " + m.Message).Should().BeEquivalentTo(
                    "NU1106 Unable to satisfy conflicting requests for 'X': X (>= 1.0.0) (via package/P 1.0.0), X (>= 2.0.0) (via package/Y 1.0.0) Framework: (.NETCoreApp,Version=v10.0)",
                    "NU1106 Unable to satisfy conflicting requests for 'Y': Y (>= 1.0.0) (via package/Q 1.0.0), Y (>= 2.0.0) (via package/X 1.0.0) Framework: (.NETCoreApp,Version=v10.0)");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Repeated diamonds that are too deep to expand into a tree, so they are restored without the legacy tree checks, which create the legacy tree.  The analyzer computes the
        // queries of each entry once, not once for every position of the entry in the tree.
        [Fact]
        public async Task ResolverRegression_DeepRepeatedDiamonds_AreAnalyzedWithoutExpandingTree()
        {
            const int depth = 40;
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext>();
            for (int level = 0; level < depth; level++)
            {
                foreach (string side in new[] { "A", "B" })
                {
                    packages.Add(level + 1 < depth
                        ? ResolverPackage($"{side}{level}", "1.0.0", ($"A{level + 1}", "1.0.0"), ($"B{level + 1}", "1.0.0"))
                        : ResolverPackage($"{side}{level}", "1.0.0"));
                }
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec project = ResolverProject(pathContext, "Project", ["A0", "B0"]);
            project.RestoreMetadata.UseLegacyDependencyResolver = false;

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            RestoreResult result = await new RestoreCommand(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), project))
                .ExecuteAsync(cancellation.Token);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Should().HaveCount(2 * depth);
        }

        // Root -> A 1.0.0 -> I 1.0.0 -> C 1.0.0
        //                            -> D 1.0.0 -> A 1.0.0
        //      -> B 1.0.0 -> I 1.0.0
        // D declares A, which is a cycle under A but is eclipsed by the project under B, so I is analyzed again for the second parent even though only its second child declares A.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedItemWithCycleBelowSecondChild_IsReportedLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("I", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("I", "1.0.0")),
                ResolverPackage("I", "1.0.0", ("C", "1.0.0"), ("D", "1.0.0")),
                ResolverPackage("C", "1.0.0"),
                ResolverPackage("D", "1.0.0", ("A", "1.0.0")));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["B", "A"] : ["A", "B"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1108]);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: C 1.0.0) -> A 1.0.0 -> K 1.0.0 -> D 1.0.0 -> C 1.0.0
        // C 1.0.0 -> K 2.0.0
        // D is ambiguous because it is below K 1.0.0, so the central version of C, which only D declares, is ambiguous too, which makes K 2.0.0 below it ambiguous,
        // so K is never settled and the legacy resolver gives up.
        [Fact]
        public async Task ResolverRegression_CentralVersionDeclaredOnlyByAmbiguousItem_IsAmbiguousLikeLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("K", "1.0.0")),
                ResolverPackage("K", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("K", "2.0.0"),
                ResolverPackage("D", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("K", "2.0.0")));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                }
            };
            project.WithDependency(new LibraryDependency(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Distinct().Should().BeEquivalentTo([NuGetLogCode.NU1106]);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: B 1.0.0, C 1.0.0) -> F 1.0.0 -> E 1.0.0 -> B 1.0.0 -> K 2.0.0
        //                                                  -> A 1.0.0 -> K 1.0.0 -> D 1.0.0 -> C 1.0.0 -> E 1.0.0
        // The central version of B is found before the one of C. D is ambiguous because K is disputed, so the central version of C is ambiguous, which makes E ambiguous,
        // so the central version of B, which only E declares, is ambiguous too. Then K 2.0.0 is ambiguous, K 1.0.0 is never rejected, and the legacy resolver gives up.
        [Fact]
        public async Task ResolverRegression_CentralVersionDeclaredByItemUnderLaterAmbiguousCentralVersion_IsAmbiguousLikeLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("F", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("K", "2.0.0")),
                ResolverPackage("A", "1.0.0", ("K", "1.0.0")),
                ResolverPackage("K", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("K", "2.0.0"),
                ResolverPackage("D", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("E", "1.0.0")));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["A"] = new CentralPackageVersion("A", VersionRange.Parse("1.0.0")),
                    ["B"] = new CentralPackageVersion("B", VersionRange.Parse("1.0.0")),
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                    ["F"] = new CentralPackageVersion("F", VersionRange.Parse("1.0.0")),
                }
            };
            project.WithDependency(new LibraryDependency(new LibraryRange("F", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            project.WithDependency(new LibraryDependency(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Distinct().Should().BeEquivalentTo([NuGetLogCode.NU1106]);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: C, H, U) -> G 1.0.0 -> V 1.0.0 -> U 1.0.0 -> Y 1.0.0 -> E 1.0.0 -> W 1.0.0 -> Z 1.0.0 (E is a cycle)
        //                                                                -> H 1.0.0 -> Z 1.0.0 -> E 1.0.0 -> W 1.0.0 -> Y 1.0.0 (E is a cycle)
        //                                                                                                 -> C 1.0.0 -> N 1.0.0 -> P 1.0.0 -> S 2.0.0 -> T 1.0.0
        //                                                                                                                       -> Q 1.0.0 -> T 2.0.0 -> S 1.0.0
        //                                         -> M 1.0.0 -> V 2.0.0, W 2.0.0
        // The central versions of U and H are ambiguous because V is disputed, but Y and Z are already ambiguous because they are under W 1.0.0, so E is not, and the
        // central version of C, which only E declares, is accepted. Then V 1.0.0 is rejected, so the central versions of U and H are rejected with every E, but the
        // accepted central version of C is kept without a declaring item (NU1000), and S and T below it are never settled (NU1106).
        [Fact]
        public async Task ResolverRegression_AcceptedCentralVersionWhoseDeclarersAreRejected_IsKeptLikeLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("G", "1.0.0", ("V", "1.0.0")),
                ResolverPackage("V", "1.0.0", ("U", "1.0.0"), ("H", "1.0.0")),
                ResolverPackage("V", "2.0.0"),
                ResolverPackage("M", "1.0.0", ("V", "2.0.0"), ("W", "2.0.0")),
                ResolverPackage("U", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("Y", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("H", "1.0.0", ("Z", "1.0.0")),
                ResolverPackage("Z", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("W", "1.0.0"), ("C", "1.0.0")),
                ResolverPackage("W", "1.0.0", ("Y", "1.0.0"), ("Z", "1.0.0")),
                ResolverPackage("W", "2.0.0"),
                ResolverPackage("C", "1.0.0", ("N", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("P", "1.0.0"), ("Q", "1.0.0")),
                ResolverPackage("P", "1.0.0", ("S", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("T", "2.0.0")),
                ResolverPackage("S", "2.0.0", ("T", "1.0.0")),
                ResolverPackage("T", "2.0.0", ("S", "1.0.0")),
                ResolverPackage("S", "1.0.0"),
                ResolverPackage("T", "1.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = new Dictionary<string, CentralPackageVersion>
                {
                    ["C"] = new CentralPackageVersion("C", VersionRange.Parse("1.0.0")),
                    ["G"] = new CentralPackageVersion("G", VersionRange.Parse("1.0.0")),
                    ["H"] = new CentralPackageVersion("H", VersionRange.Parse("1.0.0")),
                    ["M"] = new CentralPackageVersion("M", VersionRange.Parse("1.0.0")),
                    ["U"] = new CentralPackageVersion("U", VersionRange.Parse("1.0.0")),
                }
            };
            project.WithDependency(new LibraryDependency(new LibraryRange("G", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            project.WithDependency(new LibraryDependency(new LibraryRange("M", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Should().BeEquivalentTo([NuGetLogCode.NU1106, NuGetLogCode.NU1106, NuGetLogCode.NU1000, NuGetLogCode.NU1108]);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> G 1.0.0 -> Q 1.0.0 -> R 1.0.0 -> A 1.0.0 -> X 0.1.0
        //                            -> S 1.0.0 -> X 1.0.0 -> A 0.1.0
        //      -> H 1.0.0 -> Q 2.0.0
        //      -> J 1.0.0 -> A 2.0.0, K 1.0.0 -> A 3.0.0
        //      -> L 1.0.0 -> X 2.0.0, M 1.0.0 -> X 3.0.0
        // A and X are ambiguous while Q 1.0.0 is in the graph. Once it is rejected, the items under it are rejected too, so they no longer make A and X ambiguous, even
        // though A and X are still disputed, and the legacy resolver settles them.
        [Fact]
        public async Task ResolverRegression_RejectedItemsUnderDisputedNames_DoNotKeepNamesAmbiguous()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("G", "1.0.0", ("Q", "1.0.0")),
                ResolverPackage("H", "1.0.0", ("Q", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("R", "1.0.0"), ("S", "1.0.0")),
                ResolverPackage("R", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("S", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("Q", "2.0.0"),
                ResolverPackage("A", "1.0.0", ("X", "0.1.0")),
                ResolverPackage("X", "1.0.0", ("A", "0.1.0")),
                ResolverPackage("A", "0.1.0"),
                ResolverPackage("X", "0.1.0"),
                ResolverPackage("J", "1.0.0", ("A", "2.0.0")),
                ResolverPackage("K", "1.0.0", ("A", "3.0.0")),
                ResolverPackage("L", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("M", "1.0.0", ("X", "3.0.0")),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("A", "3.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("X", "3.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in new[] { "G", "H", "J", "K", "L", "M" })
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root -> A 1.0.0 -> X 2.0.0 -> M 1.0.0 -> Y 2.0.0
        //      -> B 1.0.0 -> Y 1.0.0 -> X 1.0.0
        // Y 2.0.0 is ambiguous because it is below the disputed X 2.0.0, even though its parent is not disputed, so Y 1.0.0 is never rejected, X stays disputed,
        // and the legacy resolver gives up.
        [Fact]
        public async Task ResolverRegression_GrandchildOfDisputedItem_IsAmbiguousLikeLegacy()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("B", "1.0.0", ("Y", "1.0.0")),
                ResolverPackage("X", "2.0.0", ("M", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("Y", "2.0.0")),
                ResolverPackage("Y", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("Y", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.WithDependency(new LibraryDependency(new LibraryRange("A", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));
            project.WithDependency(new LibraryDependency(new LibraryRange("B", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)));

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => m.Code).Distinct().Should().BeEquivalentTo([NuGetLogCode.NU1106]);
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM, transitive pinning: C 1.0.0) -> A 1.0.0 -> D 1.0.0 -> C 1.0.0 -> V [1.0.0]
        //                                          -> B 1.0.0 -> E 1.0.0 -> F 1.0.0 -> H 1.0.0 -> D 2.0.0
        //                                          -> P 1.0.0 -> W [1.0.0]
        //                                          -> Q 1.0.0 -> W 2.0.0
        //                                          -> R 1.0.0 -> V 2.0.0
        // D 1.0.0 is rejected, so the central version of C is rejected too, and only W has a version conflict, not V.
        [Fact]
        public async Task ResolverRegression_CentralVersionWhoseDeclarerIsRejected_DoesNotReportVersionConflict()
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("A", "1.0.0", ("D", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("E", "1.0.0")),
                ResolverPackage("E", "1.0.0", ("F", "1.0.0")),
                ResolverPackage("F", "1.0.0", ("H", "1.0.0")),
                ResolverPackage("H", "1.0.0", ("D", "2.0.0")),
                ResolverPackage("D", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("C", "1.0.0", ("V", "[1.0.0]")),
                ResolverPackage("P", "1.0.0", ("W", "[1.0.0]")),
                ResolverPackage("Q", "1.0.0", ("W", "2.0.0")),
                ResolverPackage("R", "1.0.0", ("V", "2.0.0")),
                ResolverPackage("V", "1.0.0"),
                ResolverPackage("V", "2.0.0"),
                ResolverPackage("W", "1.0.0"),
                ResolverPackage("W", "2.0.0"));
            PackageSpec project = ProjectTestHelpers.GetPackageSpec("Root", pathContext.SolutionRoot, framework: "net10.0");
            project.RestoreMetadata.CentralPackageVersionsEnabled = true;
            project.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
            string[] direct = ["A", "B", "P", "Q", "R"];
            project.TargetFrameworks[0] = new TargetFrameworkInformation(project.TargetFrameworks.Single())
            {
                CentralPackageVersions = direct.Append("C").ToDictionary(id => id, id => new CentralPackageVersion(id, VersionRange.Parse("1.0.0")))
            };
            foreach (string id in direct)
            {
                project.WithDependency(new LibraryDependency(new LibraryRange(id, VersionRange.Parse("1.0.0"), LibraryDependencyTarget.Package)) { VersionCentrallyManaged = true });
            }

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, project);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, project);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeFalse();
                r.LogMessages.Select(m => (m.Code, m.LibraryId)).Should().BeEquivalentTo([(NuGetLogCode.NU1107, "W")]);
                r.RestoreGraphs.Single().AnalyzeResult.VersionConflicts.Select(c => c.Selected.Key.Name).Should().Equal("W");
            }
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM with transitive pinning: C 1.0.0, F 1.0.0) -> P1 (project) -> B 1.0.0 -> F 3.0.0 (pinned to 1.0.0) -> C 2.0.0 (pinned to 1.0.0)
        //                                                     -> P2 (project) -> D 1.0.0 -> C 2.0.0 (pinned to 1.0.0)
        //                                                                     -> F 3.0.0 (pinned to 1.0.0)
        // C 1.0.0 -> B 2.0.0 (unavailable), D 2.0.0 (unavailable), F 3.0.0 (pinned to 1.0.0)
        // The walk is left unsettled after the item that a centrally pinned item was reached through was evicted, so that parent has no node, and the graph is created like the
        // legacy resolver creates it without looking for the parents of the centrally pinned items.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_WalkLeftUnsettledWithEvictedParentOfPinnedItem_IsCreatedLikeLegacy(bool reverseProjects)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("B", "1.0.0", ("F", "3.0.0")),
                ResolverPackage("C", "1.0.0", ("B", "2.0.0"), ("D", "2.0.0"), ("F", "3.0.0")),
                ResolverPackage("D", "1.0.0", ("C", "2.0.0")),
                ResolverPackage("F", "1.0.0", ("C", "2.0.0")));
            PackageSpec p1 = ProjectTestHelpers.GetPackageSpec("P1", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("B"));
            PackageSpec p2 = ProjectTestHelpers.GetPackageSpec("P2", pathContext.SolutionRoot, framework: "net10.0").WithDependency(ResolverReference("D")).WithDependency(ResolverReference("F", "3.0.0"));
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, """
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "centralPackageVersions": { "C": "1.0.0", "F": "1.0.0" }
                    }
                  }
                }
                """);
            root = reverseProjects ? root.WithTestProjectReference(p2).WithTestProjectReference(p1) : root.WithTestProjectReference(p1).WithTestProjectReference(p2);
            root.RestoreMetadata.TargetFrameworks.Single().ProjectReferences.Select(r => r.ProjectUniqueName)
                .Should().Equal(reverseProjects
                    ? [p2.RestoreMetadata.ProjectUniqueName, p1.RestoreMetadata.ProjectUniqueName]
                    : [p1.RestoreMetadata.ProjectUniqueName, p2.RestoreMetadata.ProjectUniqueName]);
            PackageSpec[] projects = [root, p1, p2];

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, projects);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, projects);

            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}").Should().BeEquivalentTo(
                legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Type}:{l.Name}/{l.Version}"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P 1.0.0 -> A 1.0.0 -> B 1.0.0 -> A 2.0.0 (cycle)
        //      -> Q 1.0.0 -> Q2 1.0.0 -> Q3 1.0.0 -> B 1.0.0 -> A 2.0.0
        // A 2.0.0 is a cycle below P, but not below Q, where it is walked like the legacy resolver walks it and evicts A 1.0.0.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_CycleOnlyOnOnePath_IsWalkedOnAlternatePathLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("B", "1.0.0", ("A", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("Q2", "1.0.0")),
                ResolverPackage("Q2", "1.0.0", ("Q3", "1.0.0")),
                ResolverPackage("Q3", "1.0.0", ("B", "1.0.0")));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["Q", "P"] : ["P", "Q"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                    "A/2.0.0", "B/1.0.0", "P/1.0.0", "Q/1.0.0", "Q2/1.0.0", "Q3/1.0.0");
            }
            AssertCreatedWithoutLegacyTree(result);
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P 1.0.0 -> A 2.0.0
        //      -> Q 1.0.0 -> A 1.0.0 -> L0a/L0b 1.0.0 -> ... -> L(d-1)a/L(d-1)b 1.0.0 -> U 1.0.0 -> M [1.0.0] (unavailable)
        //                                                                               -> V 1.0.0 -> M [2.0.0] (unavailable)
        // A 1.0.0 is rejected, so the unresolved ranges of M below it are not reported, and the tree below it is never created.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_UnresolvedRangesOnlyBelowRejectedItem_AreNotReportedLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, UnresolvedRangesBelowRejectedItemPackages(depth: 3));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["Q", "P"] : ["P", "Q"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            foreach (RestoreResult r in new[] { legacy, result })
            {
                r.Success.Should().BeTrue();
                r.LogMessages.Should().BeEmpty();
                r.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("A/2.0.0", "P/1.0.0", "Q/1.0.0");
            }
            AssertCreatedWithoutLegacyTree(result);
            ValidateRestoreResults(result, legacy);
        }

        // The same graph with diamonds that are too deep to expand into a tree, so it is restored without the legacy tree checks, which create the legacy tree.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_DeepUnresolvedRangesBelowRejectedItem_AreAnalyzedWithoutExpandingTree(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, UnresolvedRangesBelowRejectedItemPackages(depth: 40));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["Q", "P"] : ["P", "Q"]);
            root.RestoreMetadata.UseLegacyDependencyResolver = false;

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            RestoreResult result = await new RestoreCommand(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), root))
                .ExecuteAsync(cancellation.Token);

            result.Success.Should().BeTrue();
            result.LogMessages.Should().BeEmpty();
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo("A/2.0.0", "P/1.0.0", "Q/1.0.0");
        }

        private static SimpleTestPackageContext[] UnresolvedRangesBelowRejectedItemPackages(int depth)
        {
            var packages = new List<SimpleTestPackageContext>
            {
                ResolverPackage("P", "1.0.0", ("A", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("A", "1.0.0")),
                ResolverPackage("A", "1.0.0", ("L0a", "1.0.0"), ("L0b", "1.0.0")),
                ResolverPackage("A", "2.0.0"),
                ResolverPackage("U", "1.0.0", ("M", "[1.0.0]")),
                ResolverPackage("V", "1.0.0", ("M", "[2.0.0]")),
            };
            for (int level = 0; level < depth; level++)
            {
                foreach (string side in new[] { "a", "b" })
                {
                    packages.Add(level + 1 < depth
                        ? ResolverPackage($"L{level}{side}", "1.0.0", ($"L{level + 1}a", "1.0.0"), ($"L{level + 1}b", "1.0.0"))
                        : ResolverPackage($"L{level}{side}", "1.0.0", ("U", "1.0.0"), ("V", "1.0.0")));
                }
            }

            return packages.ToArray();
        }

        // Downgrade -> C1 1.0.0 -> C2 1.0.0 -> ... -> Cn 1.0.0 -> D 2.0.0
        //           -> D 1.0.0
        // Conflict -> C1 1.0.0 -> ... -> Cn 1.0.0 -> D 2.0.0
        //          -> W 1.0.0 -> X [1.0.0]
        //          -> Y 1.0.0 -> X [2.0.0]
        // The downgrade of D and the version conflict of X are found without recursing once for every item of the chain.
        [Theory]
        [InlineData(5)]
        [InlineData(5000)]
        public async Task ResolverRegression_DeepChain_IsAnalyzedWithoutRecursion(int depth)
        {
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext>
            {
                ResolverPackage("D", "1.0.0"),
                ResolverPackage("D", "2.0.0"),
                ResolverPackage("W", "1.0.0", ("X", "[1.0.0]")),
                ResolverPackage("Y", "1.0.0", ("X", "[2.0.0]")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
            };
            for (int level = 1; level <= depth; level++)
            {
                packages.Add(level < depth ? ResolverPackage($"C{level}", "1.0.0", ($"C{level + 1}", "1.0.0")) : ResolverPackage($"C{level}", "1.0.0", ("D", "2.0.0")));
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.UserPackagesFolder,
                PackageSaveMode.Defaultv3,
                Directory.GetFiles(pathContext.PackageSource, "*.nupkg"));
            PackageSpec downgrade = ResolverProject(pathContext, "Downgrade", ["C1", "D"]);
            PackageSpec conflict = ResolverProject(pathContext, "Conflict", ["C1", "W", "Y"]);

            foreach ((PackageSpec root, bool success, NuGetLogCode code, string id, int libraries) in new[] { (downgrade, true, NuGetLogCode.NU1605, "D", depth + 1), (conflict, false, NuGetLogCode.NU1107, "X", depth + 4) })
            {
                root.RestoreMetadata.UseLegacyDependencyResolver = false;
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                RestoreResult result = await new RestoreCommand(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), root))
                    .ExecuteAsync(cancellation.Token);

                result.Success.Should().Be(success);
                result.LogMessages.Select(m => (m.Code, m.LibraryId)).Should().BeEquivalentTo([(code, id)]);
                result.LockFile.Targets.Single().Libraries.Should().HaveCount(libraries);
                if (depth < 100)
                {
                    RestoreResult checkedResult = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
                    RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);
                    legacy.LogMessages.Select(m => (m.Code, m.LibraryId)).Should().BeEquivalentTo([(code, id)]);
                    ValidateRestoreResults(checkedResult, legacy);
                }
            }
        }

        // Root -> P 1.0.0 -> C1 1.0.0 -> ... -> C19 1.0.0 -> C20 1.0.0 -> Y1 1.0.0 -> X 1.0.0
        //                                                -> F1 ... F8 -> Y2 1.0.0 -> X 1.0.0
        //      -> Q 1.0.0 -> C1 1.0.0
        //                 -> X 2.0.0
        //      -> S 1.0.0 -> C1 1.0.0
        // The subtree of C1 is reused under S, whose ancestors give the same answers, but not under Q, which declares X.  X 1.0.0 is found once below C20 through both of
        // its children, and C19 has too many dependencies to scan for X, which it does not declare.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_SharedChain_IsReusedOnlyWhereAncestorsGiveSameAnswers(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            var packages = new List<SimpleTestPackageContext>
            {
                ResolverPackage("P", "1.0.0", ("C1", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("C1", "1.0.0"), ("X", "2.0.0")),
                ResolverPackage("S", "1.0.0", ("C1", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("C19", "1.0.0", [("C20", "1.0.0"), .. Enumerable.Range(1, 8).Select(i => ($"F{i}", "1.0.0"))]),
                ResolverPackage("C20", "1.0.0", ("Y1", "1.0.0"), ("Y2", "1.0.0")),
                ResolverPackage("Y1", "1.0.0", ("X", "1.0.0")),
                ResolverPackage("Y2", "1.0.0", ("X", "1.0.0")),
            };
            for (int level = 1; level <= 18; level++)
            {
                packages.Add(ResolverPackage($"C{level}", "1.0.0", ($"C{level + 1}", "1.0.0")));
            }
            for (int i = 1; i <= 8; i++)
            {
                packages.Add(ResolverPackage($"F{i}", "1.0.0"));
            }
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, packages.ToArray());
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["S", "Q", "P"] : ["P", "Q", "S"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().Contain("X/2.0.0");
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P 1.0.0 -> M 1.0.0 -> N 1.0.0 -> X 2.0.0
        //                                       -> L 1.0.0 -> M 1.0.0 (cycle)
        //                 -> X 1.0.0
        //      -> Q 1.0.0 -> Q2 1.0.0 -> Q3 1.0.0 -> N 1.0.0
        // X 2.0.0, which P eclipses, is queued again below Q3, where M is also reached again through N and L, but X 2.0.0 is not queued again below M there, since N is a
        // cycle on that path.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathWithNameOfIntermediateItem_IsSkippedLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("M", "1.0.0"), ("X", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("N", "1.0.0")),
                ResolverPackage("N", "1.0.0", ("X", "2.0.0"), ("L", "1.0.0")),
                ResolverPackage("L", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "2.0.0"),
                ResolverPackage("Q", "1.0.0", ("Q2", "1.0.0")),
                ResolverPackage("Q2", "1.0.0", ("Q3", "1.0.0")),
                ResolverPackage("Q3", "1.0.0", ("N", "1.0.0")));
            PackageSpec root = ResolverProject(pathContext, "Root", reverseRoots ? ["Q", "P"] : ["P", "Q"]);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}"));
            ValidateRestoreResults(result, legacy);
        }

        // Root -> P 1.0.0 -> M 1.0.0 -> X 2.0.0
        //                 -> X 1.0.0
        //      -> Q 1.0.0 -> X 1.5.0 -> K 1.0.0 -> M 1.0.0 -> X 2.0.0 (cycle)
        //      -> R 1.0.0 -> R2 1.0.0 -> R3 1.0.0 -> K 1.0.0 -> M 1.0.0 -> X 2.0.0
        // X 2.0.0, which P eclipses, is a cycle on the alternate path of M through X 1.5.0, so it is queued again under the alternate paths of the items below X 1.5.0, which
        // reaches it through R where it is selected like legacy.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_AlternatePathMakingSkippedItemCycle_QueuesItemBelowCycleLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("M", "1.0.0"), ("X", "1.0.0")),
                ResolverPackage("M", "1.0.0", ("X", "2.0.0")),
                ResolverPackage("Q", "1.0.0", ("X", "1.5.0")),
                ResolverPackage("K", "1.0.0", ("M", "1.0.0")),
                ResolverPackage("R", "1.0.0", ("R2", "1.0.0")),
                ResolverPackage("R2", "1.0.0", ("R3", "1.0.0")),
                ResolverPackage("R3", "1.0.0", ("K", "1.0.0")),
                ResolverPackage("X", "1.0.0"),
                ResolverPackage("X", "1.5.0", ("K", "1.0.0")),
                ResolverPackage("X", "2.0.0"));
            string[] roots = reverseRoots ? ["R", "Q", "P"] : ["P", "Q", "R"];
            PackageSpec root = ResolverProject(pathContext, "Root", roots);

            root.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(roots);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            legacy.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LockFile.Targets.Single().Libraries.Single(l => l.Name == "X").Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            result.LogMessages.Select(m => $"{m.Code} {m.Message}").Should().Equal(legacy.LogMessages.Select(m => $"{m.Code} {m.Message}"));
            ValidateRestoreResults(result, legacy);
        }

        // Root (CPM with transitive pinning: C 1.0.0) -> P 1.0.0 -> C 1.0.0 (pinned) -> B 1.0.0 -> C 1.0.0 (cycle)
        //                                             -> Q 1.0.0 -> Q2 1.0.0 -> Q3 1.0.0 -> B 1.0.0 -> C 1.0.0
        // C is a cycle below B on the path through P, but not on the path through Q3, where it is queued again like the other centrally pinned items.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResolverRegression_PinnedCycleOnlyOnOnePath_IsQueuedAgainLikeLegacy(bool reverseRoots)
        {
            using var pathContext = new SimpleTestPathContext();
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                ResolverPackage("P", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("C", "1.0.0", ("B", "1.0.0")),
                ResolverPackage("B", "1.0.0", ("C", "1.0.0")),
                ResolverPackage("Q", "1.0.0", ("Q2", "1.0.0")),
                ResolverPackage("Q2", "1.0.0", ("Q3", "1.0.0")),
                ResolverPackage("Q3", "1.0.0", ("B", "1.0.0")));
            string p = """ "P": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true } """;
            string q = """ "Q": { "version": "[1.0.0,)", "target": "Package", "versionCentrallyManaged": true } """;
            PackageSpec root = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("Root", pathContext.SolutionRoot, $$"""
                {
                  "restore": {
                    "centralPackageVersionsManagementEnabled": true,
                    "CentralPackageTransitivePinningEnabled": true
                  },
                  "frameworks": {
                    "net10.0": {
                      "dependencies": { {{(reverseRoots ? q + "," + p : p + "," + q)}} },
                      "centralPackageVersions": { "P": "1.0.0", "Q": "1.0.0", "C": "1.0.0" }
                    }
                  }
                }
                """);

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, root);
            RestoreResult legacy = await RunResolverRegressionAsync(pathContext, useLegacy: true, root);

            result.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code));
            result.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}").Should().BeEquivalentTo(
                legacy.LockFile.Targets.Single().Libraries.Select(l => $"{l.Name}/{l.Version}"));
            ValidateRestoreResults(result, legacy);
        }

        // The graph of a restore is created from the selected items, which have no rejected nodes, unless it is created from the tree that the legacy resolver creates.
        private static void AssertCreatedWithoutLegacyTree(RestoreResult result)
        {
            List<GraphNode<RemoteResolveResult>> nodes = new();
            foreach (GraphNode<RemoteResolveResult> graph in result.RestoreGraphs.Single().Graphs)
            {
                graph.ForEach(nodes.Add);
            }
            nodes.Should().NotBeEmpty();
            nodes.Should().NotContain(node => node.Disposition == Disposition.Rejected);
        }

        private static SimpleTestPackageContext ResolverPackage(string id, string version, params (string Id, string Range)[] dependencies)
        {
            var package = new SimpleTestPackageContext(id, version);
            foreach ((string dependencyId, string range) in dependencies)
            {
                package.Dependencies.Add(new SimpleTestPackageContext(dependencyId, range));
            }

            return package;
        }

        private static LibraryDependency ResolverReference(string id, string range = "1.0.0", bool privateAssets = false, bool centrallyManaged = false)
        {
            return new LibraryDependency(new LibraryRange(id, VersionRange.Parse(range), LibraryDependencyTarget.Package))
            {
                SuppressParent = privateAssets ? LibraryIncludeFlags.All : LibraryIncludeFlags.None,
                VersionCentrallyManaged = centrallyManaged
            };
        }

        private static PackageSpec ResolverProject(SimpleTestPathContext pathContext, string name, string[] packageIds)
        {
            PackageSpec project = ProjectTestHelpers.GetPackageSpec(name, pathContext.SolutionRoot, framework: "net10.0");
            foreach (string id in packageIds)
            {
                project.WithDependency(ResolverReference(id));
            }

            project.TargetFrameworks.Single().Dependencies.Select(d => d.Name).Should().Equal(packageIds);
            return project;
        }

        private sealed class ResolverWorkListener : EventListener
        {
            public ConcurrentQueue<EventWrittenEventArgs> Completed { get; } = new();

            public ConcurrentQueue<EventWrittenEventArgs> RestoreTargetGraphsCreated { get; } = new();

            public Action<EventWrittenEventArgs>? OnCompleted { get; init; }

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
                    OnCompleted?.Invoke(eventData);
                }
                else if (eventData.EventId == 20)
                {
                    RestoreTargetGraphsCreated.Enqueue(eventData);
                }
            }
        }

        private static void AssertExposedGraphMatchesLegacy(RestoreResult legacy, RestoreResult result)
        {
            List<(LibraryRange Range, LibraryIdentity? Item, bool Central, Disposition Disposition, LibraryRange? Parent, string Declarers)> legacyNodes = new();
            List<(LibraryRange Range, LibraryIdentity? Item, bool Central, Disposition Disposition, LibraryRange? Parent, string Declarers)> resultNodes = new();
            legacy.RestoreGraphs.Single().Graphs.Single().ForEach(node => legacyNodes.Add((node.Key, node.Item?.Key, node.Item?.IsCentralTransitive == true, node.Disposition, node.OuterNode?.Key, string.Join(" | ", node.ParentNodes.Select(parent => parent.GetPath())))));
            result.RestoreGraphs.Single().Graphs.Single().ForEach(node => resultNodes.Add((node.Key, node.Item?.Key, node.Item?.IsCentralTransitive == true, node.Disposition, node.OuterNode?.Key, string.Join(" | ", node.ParentNodes.Select(parent => parent.GetPath())))));
            resultNodes.Should().Equal(legacyNodes);
        }

        private static Task<RestoreResult> RunResolverRegressionAsync(
            SimpleTestPathContext pathContext, bool useLegacy, params PackageSpec[] projects)
        {
            return RunResolverRegressionAsync(pathContext, useLegacy, CancellationToken.None, projects);
        }

        private static Task<RestoreResult> RunResolverRegressionAsync(
            SimpleTestPathContext pathContext, bool useLegacy, CancellationToken token, params PackageSpec[] projects)
        {
            PackageSpec[] inputs = projects.Select(p => p.Clone()).ToArray();
            foreach (PackageSpec project in inputs)
            {
                project.RestoreMetadata.UseLegacyDependencyResolver = useLegacy;
            }

            var logger = new TestLogger();
            return ExecuteCheckingLegacyTreesAsync(ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, inputs), token);
        }

        private static Task<RestoreResult> RunResolverRegressionObservingFallbackAsync(
            SimpleTestPathContext pathContext, Action observeFallback, params PackageSpec[] projects)
        {
            PackageSpec[] inputs = projects.Select(p => p.Clone()).ToArray();
            foreach (PackageSpec project in inputs)
            {
                project.RestoreMetadata.UseLegacyDependencyResolver = false;
            }

            return ExecuteCheckingLegacyTreesAsync(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), inputs), observeFallback: observeFallback);
        }

        // Restore the first project with two aliases and verify that each matches the legacy result for the original framework.
        private static async Task AssertAliasesMatchLegacyAsync(SimpleTestPathContext pathContext, RestoreResult legacy, params PackageSpec[] projects)
        {
            PackageSpec[] inputs = projects.Select(p => p.Clone()).ToArray();
            PackageSpec root = inputs[0];
            TargetFrameworkInformation framework = root.TargetFrameworks.Single();
            ProjectRestoreMetadataFrameworkInfo restoreFramework = root.RestoreMetadata.TargetFrameworks.Single();
            string[] aliases = ["apple", "banana"];
            root.TargetFrameworks.Clear();
            root.RestoreMetadata.TargetFrameworks.Clear();
            foreach (string alias in aliases)
            {
                root.TargetFrameworks.Add(new TargetFrameworkInformation(framework) { TargetAlias = alias });
                ProjectRestoreMetadataFrameworkInfo aliasedRestoreFramework = restoreFramework.Clone();
                aliasedRestoreFramework.TargetAlias = alias;
                root.RestoreMetadata.TargetFrameworks.Add(aliasedRestoreFramework);
            }
            root.RestoreMetadata.SdkAnalysisLevel = NuGetVersion.Parse("10.0.300");
            root.RestoreMetadata.UsingMicrosoftNETSdk = true;
            RestoreCommand.HasPackageOrCentralVersionWithProjectName(inputs.Select(p => new ExternalProjectReference(p.Name, p, p.FilePath, [])).ToList()).Should().BeTrue();

            RestoreResult result = await ExecuteCheckingLegacyTreesAsync(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), inputs));

            result.Success.Should().Be(legacy.Success);
            result.LogMessages.Select(m => m.Code + " " + m.Message).Distinct().Should().BeEquivalentTo(legacy.LogMessages.Select(m => m.Code + " " + m.Message));
            foreach (string alias in aliases)
            {
                LockFileTarget[] targets = result.LockFile.Targets.Where(t => t.TargetAlias == alias).OrderBy(t => t.RuntimeIdentifier).ToArray();
                targets.Select(t => t.RuntimeIdentifier).Should().Equal(legacy.LockFile.Targets.Select(t => t.RuntimeIdentifier).OrderBy(r => r));
                for (int i = 0; i < targets.Length; i++)
                {
                    targets[i].Libraries.Should().BeEquivalentTo(legacy.LockFile.Targets.Single(t => t.RuntimeIdentifier == targets[i].RuntimeIdentifier).Libraries);
                }
            }
        }

        private static async Task AssertReferencedAliasesMatchLegacyAsync(SimpleTestPathContext pathContext, RestoreResult legacy, string projectName, params PackageSpec[] projects)
        {
            PackageSpec[] inputs = projects.Select(p => p.Clone()).ToArray();
            PackageSpec referenced = inputs.Single(p => p.Name == projectName);
            TargetFrameworkInformation framework = referenced.TargetFrameworks.Single();
            ProjectRestoreMetadataFrameworkInfo restoreFramework = referenced.RestoreMetadata.TargetFrameworks.Single();
            const string AlternateAlias = "alternate";
            referenced.TargetFrameworks.Add(new TargetFrameworkInformation(framework) { TargetAlias = AlternateAlias });
            ProjectRestoreMetadataFrameworkInfo alternateRestoreFramework = restoreFramework.Clone();
            alternateRestoreFramework.TargetAlias = AlternateAlias;
            referenced.RestoreMetadata.TargetFrameworks.Add(alternateRestoreFramework);
            referenced.RestoreMetadata.OriginalTargetFrameworks.Add(AlternateAlias);
            referenced.RestoreMetadata.CrossTargeting = true;
            referenced.RestoreMetadata.SdkAnalysisLevel = NuGetVersion.Parse("10.0.300");
            referenced.RestoreMetadata.UsingMicrosoftNETSdk = true;
            RestoreCommand.HasDuplicateFrameworks(inputs[0]).Should().BeFalse();
            RestoreCommand.HasDuplicateFrameworks(referenced).Should().BeTrue();

            RestoreResult result = await RunResolverRegressionAsync(pathContext, useLegacy: false, inputs);

            ValidateRestoreResults(result, legacy);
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

        // Restores while checking every graph of the new resolver against the tree that the legacy resolver creates for it: the analyzer must predict like the legacy resolver
        // whether it accepts or rejects every item in the tree, and the checks that skip that prediction must match the properties of the tree that they are defined by.
        private static async Task<RestoreResult> ExecuteCheckingLegacyTreesAsync(RestoreRequest request, CancellationToken token = default, Action? observeFallback = null, Action<GraphNode<RemoteResolveResult>>? observeTree = null, Action<IReadOnlyList<DowngradeResult<RemoteResolveResult>>>? observeDowngrades = null)
        {
            ConcurrentQueue<string> failures = new();
            DependencyGraphResolver.LegacyTreeObserver.Value = (tree, hasUnresolvedItemsWithDifferentRanges, mightHaveDisputedNames, mightLeaveItemsUnsettled, hasItemsWithSameVersion, settles, hasAcceptedUnresolvedItemsWithDifferentRanges, selected, createLegacyTree, legacyTreeSelected, dispositions, reducedGraph, requests, analysis, acceptedPaths, historyAnalysis) =>
            {
                observeTree?.Invoke(tree);
                observeDowngrades?.Invoke(historyAnalysis.Downgrades);
                if (legacyTreeSelected)
                {
                    observeFallback?.Invoke();
                }
                CheckLegacyTree(tree, hasUnresolvedItemsWithDifferentRanges, mightHaveDisputedNames, mightLeaveItemsUnsettled, hasItemsWithSameVersion, settles, hasAcceptedUnresolvedItemsWithDifferentRanges, selected, createLegacyTree, dispositions, reducedGraph, requests, analysis, acceptedPaths, historyAnalysis, failures);
            };

            RestoreResult result = await new RestoreCommand(request).ExecuteAsync(token);

            failures.Should().BeEmpty();
            return result;
        }

        private static void CheckLegacyTree(GraphNode<RemoteResolveResult> tree, bool hasUnresolvedItemsWithDifferentRanges, bool mightHaveDisputedNames, bool mightLeaveItemsUnsettled, bool hasItemsWithSameVersion, bool settles, bool hasAcceptedUnresolvedItemsWithDifferentRanges, IReadOnlyCollection<LibraryIdentity> selected, bool createLegacyTree, IReadOnlyList<(LibraryRange Range, LibraryIdentity Identity, bool IsCentral, Disposition Disposition)> dispositions, (HashSet<GraphItem<RemoteResolveResult>> Flattened, HashSet<LibraryRange> Unresolved, HashSet<ResolvedDependencyKey> ResolvedDependencies) reducedGraph, Dictionary<string, List<(LibraryIdentity Requestor, LibraryRange Range)>> requests, AnalyzeResult<RemoteResolveResult> analysis, Dictionary<string, (LibraryIdentity Identity, bool IsCentral, string Path)> acceptedPaths, (List<VersionConflictResult<RemoteResolveResult>> Conflicts, List<DowngradeResult<RemoteResolveResult>> Downgrades) historyAnalysis, ConcurrentQueue<string> failures)
        {
            List<GraphNode<RemoteResolveResult>> nodes = new();
            tree.ForEach(nodes.Add);
            List<GraphNode<RemoteResolveResult>> items = nodes.Where(node => node.Item != null).ToList();
            List<GraphNode<RemoteResolveResult>> centralNodes = tree.InnerNodes.Where(node => node.Item?.IsCentralTransitive == true).ToList();
            IGrouping<string, GraphNode<RemoteResolveResult>>[] itemsByName = items.GroupBy(node => node.Item!.Key.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            string TreeText() => string.Join(", ", items.Select(node => $"{node.GetPath()}{(node.Item!.IsCentralTransitive ? " (central)" : "")}"));

            // The legacy resolver reports the range of every unresolved item that it accepts
            bool hasUnresolvedItemsWithDifferentRangesInTree = itemsByName.Any(group => group.Where(node => node.Item!.Key.Type == LibraryType.Unresolved).Select(node => node.Key).Distinct().Count() > 1);

            // A name can only have more than one item that is not rejected if the tree has more than one item of a name or a centrally managed version
            bool hasNameWithItems = centralNodes.Count > 0 || itemsByName.Any(group => group.Select(node => node.Item!.Key).Distinct().Count() > 1);

            // A dependency without a version is in the tree, but the new resolver never selects it, so the analyzer can't tell that its name only has one item
            bool mightHaveDisputedNamesInTree = hasNameWithItems || items.Any(node => node.Key.VersionRange == null);

            // The legacy resolver can only leave items unsettled if a name has two items with the same version, or the graph where a name points to the names of the items that it
            // is under, other than the project, and a centrally managed version points to the names of the items that declared it, has a cycle or a path longer than 997 steps
            Dictionary<string, HashSet<string>> outerNames = new(StringComparer.OrdinalIgnoreCase);
            void AddOuterName(string name, string outerName)
            {
                if (!outerNames.TryGetValue(name, out HashSet<string>? names))
                {
                    outerNames[name] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                names.Add(outerName);
            }

            foreach (GraphNode<RemoteResolveResult> node in items.Where(node => node != tree))
            {
                foreach (GraphNode<RemoteResolveResult> inner in node.InnerNodes.Where(inner => inner.Item != null))
                {
                    AddOuterName(inner.Item!.Key.Name, node.Item!.Key.Name);
                }
            }

            foreach (GraphNode<RemoteResolveResult> centralNode in centralNodes)
            {
                foreach (GraphNode<RemoteResolveResult> declaringNode in centralNode.ParentNodes)
                {
                    AddOuterName(centralNode.Item!.Key.Name, declaringNode.Item!.Key.Name);
                }
            }

            Dictionary<string, int> lengths = new(StringComparer.OrdinalIgnoreCase);
            int GetLongestPath(string name, HashSet<string> path)
            {
                if (lengths.TryGetValue(name, out int length))
                {
                    return length;
                }

                if (!path.Add(name))
                {
                    return int.MaxValue;
                }

                int longest = 0;
                foreach (string outerName in outerNames.TryGetValue(name, out HashSet<string>? names) ? names : [])
                {
                    int outerLength = GetLongestPath(outerName, path);
                    longest = outerLength == int.MaxValue ? int.MaxValue : Math.Max(longest, outerLength + 1);
                }

                path.Remove(name);
                lengths[name] = longest;
                return longest;
            }

            bool hasItemsWithSameVersionInTree = itemsByName.Any(group =>
            {
                var distinct = group.Select(node => (node.Item!.Key, node.Item!.IsCentralTransitive)).Distinct().ToArray();
                return distinct.Any(x => distinct.Any(y => !Equals(x, y) && !(x.Key.Version < y.Key.Version) && !(y.Key.Version < x.Key.Version)));
            });
            bool mightLeaveItemsUnsettledInTree = hasItemsWithSameVersionInTree || outerNames.Keys.ToArray().Any(name => GetLongestPath(name, new HashSet<string>(StringComparer.OrdinalIgnoreCase)) > 997);

            AnalyzeResult<RemoteResolveResult> legacyAnalysis = tree.Analyze();
            bool legacySettles = !nodes.Any(node => node.Disposition == Disposition.Acceptable);

            foreach (VersionConflictResult<RemoteResolveResult> conflict in legacyAnalysis.VersionConflicts)
            {
                GraphNode<RemoteResolveResult> accepted = conflict.Selected;
                if (!acceptedPaths.TryGetValue(accepted.Key.Name, out var actual)
                    || !actual.Identity.Equals(accepted.Item!.Key)
                    || actual.IsCentral != accepted.Item.IsCentralTransitive
                    || actual.Path != accepted.GetPath())
                {
                    failures.Enqueue($"Accepted conflict target differs from legacy for {TreeText()}: expected {accepted.GetPath()}, actual {actual.Path}");
                }
            }

            var legacyVersionConflicts = legacyAnalysis.VersionConflicts.Select(conflict => (conflict.Selected.GetPath(), conflict.Conflicting.GetPathWithLastRange())).ToArray();
            var versionConflicts = analysis.VersionConflicts.Select(conflict => (conflict.Selected.GetPath(), conflict.Conflicting.GetPathWithLastRange())).ToArray();
            var historyVersionConflicts = historyAnalysis.Conflicts.Select(conflict => (conflict.Selected.GetPath(), conflict.Conflicting.GetPathWithLastRange())).ToArray();
            if (!legacyVersionConflicts.SequenceEqual(historyVersionConflicts))
            {
                failures.Enqueue($"History version conflicts differ from legacy for {TreeText()}: expected [{string.Join(", ", legacyVersionConflicts)}], actual [{string.Join(", ", historyVersionConflicts)}]");
            }
            if (!legacyVersionConflicts.SequenceEqual(versionConflicts))
            {
                failures.Enqueue($"Version conflicts differ from legacy for {TreeText()}: expected [{string.Join(", ", legacyVersionConflicts)}], actual [{string.Join(", ", versionConflicts)}]");
            }

            var legacyCycles = legacyAnalysis.Cycles.Select(cycle => cycle.GetPathWithLastRange()).ToArray();
            var cycles = analysis.Cycles.Select(cycle => cycle.GetPathWithLastRange()).ToArray();
            if (!legacyCycles.SequenceEqual(cycles))
            {
                failures.Enqueue($"Cycles differ from legacy for {TreeText()}: expected [{string.Join(", ", legacyCycles)}], actual [{string.Join(", ", cycles)}]");
            }

            var legacyDowngrades = legacyAnalysis.Downgrades.Select(downgrade => (downgrade.DowngradedFrom.GetPathWithLastRange(), downgrade.DowngradedTo.GetPathWithLastRange())).ToArray();
            var downgrades = analysis.Downgrades.Select(downgrade => (downgrade.DowngradedFrom.GetPathWithLastRange(), downgrade.DowngradedTo.GetPathWithLastRange())).ToArray();
            var historyDowngrades = historyAnalysis.Downgrades.Select(downgrade => (downgrade.DowngradedFrom.GetPathWithLastRange(), downgrade.DowngradedTo.GetPathWithLastRange())).ToArray();
            if (!legacyDowngrades.SequenceEqual(historyDowngrades))
            {
                failures.Enqueue($"History downgrades differ from legacy for {TreeText()}: expected [{string.Join(", ", legacyDowngrades)}], actual [{string.Join(", ", historyDowngrades)}]");
            }
            if (!legacyDowngrades.SequenceEqual(downgrades))
            {
                failures.Enqueue($"Downgrades differ from legacy for {TreeText()}: expected [{string.Join(", ", legacyDowngrades)}], actual [{string.Join(", ", downgrades)}]");
            }

            HashSet<GraphItem<RemoteResolveResult>> flattened = new();
            HashSet<LibraryRange> unresolved = new();
            HashSet<ResolvedDependencyKey> resolvedDependencies = new();
            Dictionary<string, List<(LibraryIdentity Requestor, LibraryRange Range)>> legacyRequests = new();
            tree.ForEach(node =>
            {
                if (node.Disposition == Disposition.Acceptable)
                {
                    if (!legacyRequests.TryGetValue(node.Key.Name, out List<(LibraryIdentity Requestor, LibraryRange Range)>? ranges))
                    {
                        ranges = new();
                        legacyRequests.Add(node.Key.Name, ranges);
                    }
                    ranges.Add((node.OuterNode?.Item!.Key ?? node.Item!.Key, node.Key));
                }

                if (node.Disposition != Disposition.Rejected)
                {
                    if (node.Item!.Key.Type == LibraryType.Unresolved)
                    {
                        if (node.Key.VersionRange != null)
                        {
                            unresolved.Add(node.Key);
                        }
                    }
                    else
                    {
                        flattened.Add(node.Item);
                    }
                }

                if (node.OuterNode != null && node.Item!.Key.Type != LibraryType.Unresolved)
                {
                    resolvedDependencies.Add(new ResolvedDependencyKey(node.OuterNode.Item!.Key, node.Key.VersionRange, node.Item.Key));
                }
            });

            if (!flattened.SetEquals(reducedGraph.Flattened)
                || !unresolved.SetEquals(reducedGraph.Unresolved)
                || !resolvedDependencies.SetEquals(reducedGraph.ResolvedDependencies)
                || flattened.Any(item => !reducedGraph.Flattened.TryGetValue(item, out GraphItem<RemoteResolveResult>? actual) || !ReferenceEquals(item.Data, actual.Data)))
            {
                failures.Enqueue($"Reduced graph differs from legacy for {TreeText()}");
            }

            if (legacyRequests.Count != requests.Count
                || legacyRequests.Any(pair => !requests.TryGetValue(pair.Key, out List<(LibraryIdentity Requestor, LibraryRange Range)>? actual) || !pair.Value.SequenceEqual(actual)))
            {
                failures.Enqueue($"Conflict requests differ from legacy for {TreeText()}");
            }

            if (!items.Select(node => (node.Key, node.Item!.Key, node.Item.IsCentralTransitive, node.Disposition)).SequenceEqual(dispositions))
            {
                failures.Enqueue($"Predicted dispositions differ from legacy for {TreeText()}");
            }

            if (mightHaveDisputedNames != mightHaveDisputedNamesInTree)
            {
                failures.Enqueue($"MightHaveDisputedNames is {mightHaveDisputedNames} for {TreeText()}");
            }

            if (mightLeaveItemsUnsettled != mightLeaveItemsUnsettledInTree)
            {
                failures.Enqueue($"MightLeaveItemsUnsettled is {mightLeaveItemsUnsettled} for {TreeText()}");
            }

            if (hasUnresolvedItemsWithDifferentRanges != hasUnresolvedItemsWithDifferentRangesInTree)
            {
                failures.Enqueue($"HasUnresolvedItemsWithDifferentRanges is {hasUnresolvedItemsWithDifferentRanges} for {TreeText()}");
            }

            if (hasItemsWithSameVersion != hasItemsWithSameVersionInTree)
            {
                failures.Enqueue($"HasItemsWithSameVersion is {hasItemsWithSameVersion} for {TreeText()}");
            }

            if (settles != legacySettles || (!legacySettles && !(hasNameWithItems && mightLeaveItemsUnsettledInTree)))
            {
                failures.Enqueue($"Settles is {settles} but the legacy resolver settles is {legacySettles} for {TreeText()}");
            }

            // The unresolved items that the legacy resolver does not reject are only predicted when it settles
            bool hasAcceptedUnresolvedItemsWithDifferentRangesInTree = items
                .Where(node => node.Disposition != Disposition.Rejected && node.Item!.Key.Type == LibraryType.Unresolved)
                .GroupBy(node => node.Item!.Key.Name, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Select(node => node.Key).Distinct().Count() > 1);

            if (legacySettles && hasAcceptedUnresolvedItemsWithDifferentRanges != hasAcceptedUnresolvedItemsWithDifferentRangesInTree)
            {
                failures.Enqueue($"HasAcceptedUnresolvedItemsWithDifferentRanges is {hasAcceptedUnresolvedItemsWithDifferentRanges} for {TreeText()}");
            }

            // When the legacy resolver settles, a walk that settles must select exactly the items that it accepts, so the legacy tree is never needed to correct the walk.  A walk
            // that would start over forever selects no graph, and a dependency without a version is accepted by the legacy resolver but never selected.
            if (!hasItemsWithSameVersionInTree && legacySettles && !createLegacyTree && !items.Any(node => node.Key.VersionRange == null)
                && !items.Where(node => node.Disposition != Disposition.Rejected).Select(node => node.Item!.Key).ToHashSet().SetEquals(selected))
            {
                failures.Enqueue($"The selected items are not the items that the legacy resolver accepts for {TreeText()}");
            }
        }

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
            return ExecuteCheckingLegacyTreesAsync(ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), projects));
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
            newAlgorithmResult.LogMessages.Select(m => m.Code).Should().BeEquivalentTo(legacyResult.LogMessages.Select(m => m.Code));
            newAlgorithmResult.LockFile.PackageSpec = null;
            legacyResult.LockFile.PackageSpec = null;
            newAlgorithmResult.LockFile.Should().Be(legacyResult.LockFile);

            //Reset package specs
            newAlgorithmResult.LockFile.PackageSpec = leftPackageSpec;
            legacyResult.LockFile.PackageSpec = rightPackageSpec;
        }
    }
}
