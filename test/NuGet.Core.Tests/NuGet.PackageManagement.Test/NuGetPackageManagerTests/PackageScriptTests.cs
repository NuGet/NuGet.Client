// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.ProjectManagement;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Test.Utility;
using Test.Utility;
using Xunit;

namespace NuGet.PackageManagement.Test.NuGetPackageManagerTests
{
    [Collection(nameof(NotThreadSafeResourceCollection))]
    public class PackageScriptTests
    {
        [Fact]
        public async Task Install_FailPolicy_ChecksDependenciesBeforeChangingProject()
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var project = solution.AddNewMSBuildProject();
            var dependency = CreatePackage("Dependency", "tools/install.ps1");
            var root = CreatePackage("Root", "tools/init.ps1");
            root.Dependencies.Add(dependency);
            await SimpleTestPackageUtility.CreatePackagesAsync(source, root);
            var context = CreateFailContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.InstallPackageAsync(project, "Root", new ResolutionContext(), context,
                    provider.GetRepositories().Single(), null, CancellationToken.None));

            var scriptPath = Path.Combine(source.Path, "global-packages", "dependency", "1.0.0", "tools", "install.ps1");
            Assert.Contains(scriptPath, exception.Message);
            Assert.True(File.Exists(scriptPath));
            Assert.Contains("-PackageScripts Run", exception.Message);
            Assert.Contains("-PackageScripts Skip", exception.Message);
            Assert.Empty(await project.GetInstalledPackagesAsync(CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(project.ProjectSystem.ProjectFullPath, "marker.txt")));
            Assert.False(Directory.Exists(Path.Combine(solution.PackagesFolder, "Dependency.1.0.0")));
            Assert.False(Directory.Exists(Path.Combine(solution.PackagesFolder, "Root.1.0.0")));
        }

        [Theory]
        [InlineData("tools/init.ps1")]
        [InlineData("tools/net46/install.ps1")]
        [InlineData("tools/uninstall.ps1")]
        public async Task Install_FailPolicy_AllowsPackagesWithoutApplicableInstallScripts(string script)
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var project = solution.AddNewMSBuildProject();
            var package = CreatePackage("Package", script);
            await SimpleTestPackageUtility.CreatePackagesAsync(source, package);

            await manager.InstallPackageAsync(project, "Package", new ResolutionContext(), CreateFailContext(),
                provider.GetRepositories().Single(), null, CancellationToken.None);

            Assert.Single(await project.GetInstalledPackagesAsync(CancellationToken.None));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecuteActions_FailPolicy_ChecksAllProjectsAndReportsAllScripts(bool replacingInstalledPackage)
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var repository = provider.GetRepositories().Single();
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var projects = new[] { solution.AddNewMSBuildProject("First"), solution.AddNewMSBuildProject("Second") };
            var plain = CreatePackage("Plain", "tools/init.ps1");
            var scripted = CreatePackage("Scripted", "tools/install.ps1");
            var another = CreatePackage("Another", "tools/install.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(source, plain, scripted, another);
            var context = new TestNuGetProjectContext
            {
                TestExecutionContext = new TestExecutionContext(null) { PackageScripts = PackageScriptBehavior.Skip }
            };
            if (replacingInstalledPackage)
            {
                await manager.InstallPackageAsync(projects[0], plain.Id, new ResolutionContext(), context, repository, null, CancellationToken.None);
            }
            context.ExecutionContext.PackageScripts = PackageScriptBehavior.Fail;
            var actions = new[]
            {
                NuGetProjectAction.CreateInstallProjectAction(plain.Identity, repository, projects[0]),
                NuGetProjectAction.CreateInstallProjectAction(scripted.Identity, repository, projects[1]),
                NuGetProjectAction.CreateInstallProjectAction(another.Identity, repository, projects[1])
            }.AsEnumerable();
            if (replacingInstalledPackage)
            {
                actions = new[] { NuGetProjectAction.CreateUninstallProjectAction(plain.Identity, projects[0]) }.Concat(actions);
            }
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ExecuteNuGetProjectActionsAsync(projects, actions, context, cache, CancellationToken.None));

            foreach (var package in new[] { scripted, another })
            {
                var path = Path.Combine(source.Path, "global-packages", package.Id.ToLowerInvariant(), "1.0.0", "tools", "install.ps1");
                Assert.Contains(path, exception.Message);
                Assert.True(File.Exists(path));
                Assert.False(Directory.Exists(Path.Combine(solution.PackagesFolder, package.Id + ".1.0.0")));
            }
            Assert.Equal(replacingInstalledPackage ? 1 : 0, (await projects[0].GetInstalledPackagesAsync(CancellationToken.None)).Count());
            Assert.Empty(await projects[1].GetInstalledPackagesAsync(CancellationToken.None));
        }

        [Fact]
        public async Task ExecuteActions_WithUnselectedScriptedProject_IgnoresItsActions()
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var repository = provider.GetRepositories().Single();
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var selected = solution.AddNewMSBuildProject("Selected");
            var unselected = solution.AddNewMSBuildProject("Unselected");
            var plain = CreatePackage("Plain", "tools/init.ps1");
            var scripted = CreatePackage("Scripted", "tools/install.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(source, plain, scripted);
            var actions = new[]
            {
                NuGetProjectAction.CreateInstallProjectAction(plain.Identity, repository, selected),
                NuGetProjectAction.CreateInstallProjectAction(scripted.Identity, repository, unselected)
            };
            using var cache = new SourceCacheContext();

            await manager.ExecuteNuGetProjectActionsAsync(
                new[] { selected }, actions, CreateFailContext(), cache, CancellationToken.None);

            Assert.Single(await selected.GetInstalledPackagesAsync(CancellationToken.None));
            Assert.Empty(await unselected.GetInstalledPackagesAsync(CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(solution.PackagesFolder, "Scripted.1.0.0")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecuteActions_FailPolicy_ReusesPreflightDownload(bool reinstall)
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var project = solution.AddNewMSBuildProject();
            var package = CreatePackage("Plain", "tools/init.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(source, package);
            var context = new TestNuGetProjectContext
            {
                TestExecutionContext = new TestExecutionContext(null) { PackageScripts = PackageScriptBehavior.Skip }
            };
            if (reinstall)
            {
                await manager.InstallPackageAsync(project, package.Id, new ResolutionContext(), context,
                    provider.GetRepositories().Single(), null, CancellationToken.None);
            }
            context.ExecutionContext.PackageScripts = PackageScriptBehavior.Fail;
            using var stream = await package.CreateAsStreamAsync();
            using var download = new DownloadResourceResult(stream, source.Path) { SignatureVerified = true };
            var resource = CreateDownloadResource(download);
            var repository = CreateDownloadRepository(source.Path, resource);
            var actions = new[] { NuGetProjectAction.CreateInstallProjectAction(package.Identity, repository, project) }.AsEnumerable();
            if (reinstall)
            {
                actions = new[] { NuGetProjectAction.CreateUninstallProjectAction(package.Identity, project) }.Concat(actions);
            }
            using var cache = new SourceCacheContext();

            await manager.ExecuteNuGetProjectActionsAsync(project, actions, context, cache, CancellationToken.None);

            resource.Verify(resource => resource.GetDownloadResourceResultAsync(
                package.Identity, It.IsAny<PackageDownloadContext>(), It.IsAny<string>(),
                It.IsAny<ILogger>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(package.Identity, (await project.GetInstalledPackagesAsync(CancellationToken.None)).Single().PackageIdentity);
            Assert.Equal(package.Id, File.ReadAllText(Path.Combine(project.ProjectSystem.ProjectFullPath, "marker.txt")));
            Assert.False(stream.CanRead);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecuteActions_FailPolicy_SharedPackageRemainsReadableForEveryProject(bool usePackagesFolder)
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var projects = new[] { solution.AddNewMSBuildProject("First"), solution.AddNewMSBuildProject("Second") };
            var package = CreatePackage("Plain", "tools/init.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(source, package);
            if (usePackagesFolder)
            {
                var owner = solution.AddNewMSBuildProject("Owner");
                await manager.InstallPackageAsync(owner, package.Id, new ResolutionContext(), CreateFailContext(),
                    provider.GetRepositories().Single(), null, CancellationToken.None);
            }
            using var stream = await package.CreateAsStreamAsync();
            using var download = new DownloadResourceResult(stream, source.Path) { SignatureVerified = true };
            var resource = CreateDownloadResource(download);
            var repository = CreateDownloadRepository(source.Path, resource);
            var actions = projects.Select(project => NuGetProjectAction.CreateInstallProjectAction(package.Identity, repository, project));
            using var cache = new SourceCacheContext();

            await manager.ExecuteNuGetProjectActionsAsync(
                projects, actions, CreateFailContext(), cache, CancellationToken.None);

            resource.Verify(resource => resource.GetDownloadResourceResultAsync(
                package.Identity, It.IsAny<PackageDownloadContext>(), It.IsAny<string>(),
                It.IsAny<ILogger>(), It.IsAny<CancellationToken>()), Times.Exactly(usePackagesFolder ? 0 : 1));
            foreach (var project in projects)
            {
                Assert.Equal(package.Identity, (await project.GetInstalledPackagesAsync(CancellationToken.None)).Single().PackageIdentity);
                Assert.Equal(package.Id, File.ReadAllText(Path.Combine(project.ProjectSystem.ProjectFullPath, "marker.txt")));
            }
            Assert.Equal(usePackagesFolder, stream.CanRead);
        }

        [Fact]
        public async Task ExecuteActions_FailPolicy_MixedProjects_UseTheirOwnDownloads()
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            using var folder = TestDirectory.Create();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var repository = provider.GetRepositories().Single();
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var msBuildProject = solution.AddNewMSBuildProject();
            var folderProject = new FolderNuGetProject(folder);
            var msBuildPackage = CreatePackage("ProjectPackage", "tools/init.ps1");
            var folderPackage = CreatePackage("FolderPackage", "tools/install.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(source, msBuildPackage, folderPackage);
            var actions = new[]
            {
                NuGetProjectAction.CreateInstallProjectAction(msBuildPackage.Identity, repository, msBuildProject),
                NuGetProjectAction.CreateInstallProjectAction(folderPackage.Identity, repository, folderProject)
            };
            using var cache = new SourceCacheContext();

            await manager.ExecuteNuGetProjectActionsAsync(
                new NuGetProject[] { msBuildProject, folderProject }, actions, CreateFailContext(), cache, CancellationToken.None);

            Assert.Equal(msBuildPackage.Identity, (await msBuildProject.GetInstalledPackagesAsync(CancellationToken.None)).Single().PackageIdentity);
            Assert.True(File.Exists(folderProject.GetInstalledPackageFilePath(folderPackage.Identity)));
        }

        [Fact]
        public async Task ExecuteActions_BlockedPreflight_DisposesDownload()
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var project = solution.AddNewMSBuildProject();
            var package = CreatePackage("Scripted", "tools/install.ps1");
            using var stream = await package.CreateAsStreamAsync();
            using var download = new DownloadResourceResult(stream, source.Path) { SignatureVerified = true };
            var resource = CreateDownloadResource(download);
            var repository = CreateDownloadRepository(source.Path, resource);
            var actions = new[] { NuGetProjectAction.CreateInstallProjectAction(package.Identity, repository, project) };
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ExecuteNuGetProjectActionsAsync(project, actions, CreateFailContext(), cache, CancellationToken.None));

            Assert.Contains("install.ps1", exception.Message);
            var scriptPath = Path.Combine(source.Path, "global-packages", "scripted", "1.0.0", "tools", "install.ps1");
            Assert.Contains(scriptPath, exception.Message);
            Assert.True(File.Exists(scriptPath));
            Assert.False(Directory.Exists(Path.Combine(solution.PackagesFolder, "Scripted.1.0.0")));
            Assert.False(stream.CanRead);
            Assert.Empty(await project.GetInstalledPackagesAsync(CancellationToken.None));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecuteActions_StreamlessDownload_ReportsGlobalScriptPath(bool alreadyCached)
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var settings = CreateSettings(source.Path);
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, settings, solution, new TestDeleteOnRestartManager());
            var project = solution.AddNewMSBuildProject();
            var package = CreatePackage("Scripted", "tools/net45/install.ps1");
            using var stream = await package.CreateAsStreamAsync();
            if (alreadyCached)
            {
                using var cachedDownload = await GlobalPackagesFolderUtility.AddPackageAsync(
                    source.Path, package.Identity, stream, SettingsUtility.GetGlobalPackagesFolder(settings),
                    Guid.Empty, null, NullLogger.Instance, CancellationToken.None);
            }
            stream.Seek(0, SeekOrigin.Begin);
            var reader = new Mock<PackageArchiveReader>(stream) { CallBase = true };
            using var download = new DownloadResourceResult(reader.Object, source.Path);
            var resource = CreateDownloadResource(download);
            var repository = CreateDownloadRepository(source.Path, resource);
            var actions = new[] { NuGetProjectAction.CreateInstallProjectAction(package.Identity, repository, project) };
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ExecuteNuGetProjectActionsAsync(project, actions, CreateFailContext(), cache, CancellationToken.None));

            var scriptPath = Path.Combine(source.Path, "global-packages", "scripted", "1.0.0", "tools", "net45", "install.ps1");
            Assert.Contains(scriptPath, exception.Message);
            Assert.True(File.Exists(scriptPath));
            Assert.False(Directory.Exists(Path.Combine(solution.PackagesFolder, "Scripted.1.0.0")));
            Assert.Empty(await project.GetInstalledPackagesAsync(CancellationToken.None));
            reader.Verify(reader => reader.CopyNupkgAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
                alreadyCached ? Times.Never() : Times.Once());
        }

        [Fact]
        public async Task ExecuteActions_ExistingSolutionPackage_ReportsGlobalScriptPathWithoutChangingProjects()
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var installedProject = solution.AddNewMSBuildProject("Installed");
            var targetProject = solution.AddNewMSBuildProject("Target");
            var package = CreatePackage("Scripted", "tools/install.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(source, package);
            var context = new TestNuGetProjectContext
            {
                TestExecutionContext = new TestExecutionContext(null) { PackageScripts = PackageScriptBehavior.Skip }
            };
            await manager.InstallPackageAsync(installedProject, package.Id, new ResolutionContext(), context,
                provider.GetRepositories().Single(), null, CancellationToken.None);
            var configPath = Path.Combine(installedProject.ProjectSystem.ProjectFullPath, "packages.config");
            var originalConfig = File.ReadAllText(configPath);
            var originalFiles = Directory.GetFiles(solution.PackagesFolder, "*", SearchOption.AllDirectories).OrderBy(path => path).ToArray();
            var resource = new Mock<DownloadResource>(MockBehavior.Strict);
            var repository = CreateDownloadRepository(source.Path, resource);
            var actions = new[] { NuGetProjectAction.CreateInstallProjectAction(package.Identity, repository, targetProject) };
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ExecuteNuGetProjectActionsAsync(targetProject, actions, CreateFailContext(), cache, CancellationToken.None));

            var scriptPath = Path.Combine(source.Path, "global-packages", "scripted", "1.0.0", "tools", "install.ps1");
            Assert.Contains(scriptPath, exception.Message);
            Assert.True(File.Exists(scriptPath));
            Assert.Equal(originalFiles, Directory.GetFiles(solution.PackagesFolder, "*", SearchOption.AllDirectories).OrderBy(path => path));
            Assert.Equal(originalConfig, File.ReadAllText(configPath));
            Assert.Empty(await targetProject.GetInstalledPackagesAsync(CancellationToken.None));
            resource.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task ExecuteActions_ExecutionFailure_DisposesSharedDownload()
        {
            using var feature = new PowerShellScriptExecutionFeatureScope("1");
            using var source = TestDirectory.Create();
            using var solution = new TestSolutionManager();
            var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(source.Path) });
            var manager = new NuGetPackageManager(provider, CreateSettings(source.Path), solution, new TestDeleteOnRestartManager());
            var originalProject = solution.AddNewMSBuildProject();
            var project = new Mock<MSBuildNuGetProject>(
                originalProject.ProjectSystem, solution.PackagesFolder, originalProject.ProjectSystem.ProjectFullPath)
            {
                CallBase = true
            };
            var failure = new InvalidOperationException("Preprocessing failed.");
            project.Setup(project => project.PreProcessAsync(It.IsAny<INuGetProjectContext>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
            var package = CreatePackage("Plain", "tools/init.ps1");
            using var stream = await package.CreateAsStreamAsync();
            using var download = new DownloadResourceResult(stream, source.Path) { SignatureVerified = true };
            var resource = CreateDownloadResource(download);
            var repository = CreateDownloadRepository(source.Path, resource);
            var actions = new[] { NuGetProjectAction.CreateInstallProjectAction(package.Identity, repository, project.Object) };
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ExecuteNuGetProjectActionsAsync(project.Object, actions, CreateFailContext(), cache, CancellationToken.None));

            Assert.Same(failure, exception);
            Assert.False(stream.CanRead);
            Assert.Empty(await project.Object.GetInstalledPackagesAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Uninstall_FailPolicy_DoesNotRemoveEarlierDependencyOrContent()
        {
            using var test = new PackageScriptTestContext();
            var project = test.Solution.AddNewMSBuildProject();
            var dependency = CreatePackage("Dependency", "tools/uninstall.ps1");
            var root = CreatePackage("Root", "tools/init.ps1");
            root.Dependencies.Add(dependency);
            await SimpleTestPackageUtility.CreatePackagesAsync(test.Source, root);
            await test.InstallAsync(project, root);
            var configPath = Path.Combine(test.Solution.SolutionDirectory, project.ProjectSystem.ProjectName, "packages.config");
            var originalConfig = File.ReadAllText(configPath);
            test.Context.ExecutionContext.PackageScripts = PackageScriptBehavior.Fail;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                test.Manager.UninstallPackageAsync(project, root.Id, new UninstallationContext(removeDependencies: true, forceRemove: false),
                    test.Context, CancellationToken.None));

            Assert.Contains("uninstall.ps1", exception.Message);
            Assert.Equal(originalConfig, File.ReadAllText(configPath));
            Assert.Equal(2, (await project.GetInstalledPackagesAsync(CancellationToken.None)).Count());
        }

        [Theory]
        [InlineData(false, "tools/install.ps1")]
        [InlineData(false, "tools/uninstall.ps1")]
        [InlineData(true, "tools/install.ps1")]
        [InlineData(true, "tools/uninstall.ps1")]
        public async Task UpdateOrReinstall_FailPolicy_PreservesInstalledVersion(bool reinstall, string script)
        {
            using var test = new PackageScriptTestContext();
            var project = test.Solution.AddNewMSBuildProject();
            var oldPackage = CreatePackage("Package", script);
            var newPackage = CreatePackage("Package", script);
            newPackage.Version = "2.0.0";
            await SimpleTestPackageUtility.CreatePackagesAsync(test.Source, oldPackage, newPackage);
            await test.InstallAsync(project, oldPackage);
            var installedPackage = (await project.GetInstalledPackagesAsync(CancellationToken.None)).Single().PackageIdentity;
            var configPath = Path.Combine(project.ProjectSystem.ProjectFullPath, "packages.config");
            var originalConfig = File.ReadAllText(configPath);
            var actions = new[]
            {
                NuGetProjectAction.CreateUninstallProjectAction(installedPackage, project),
                NuGetProjectAction.CreateInstallProjectAction(reinstall ? installedPackage : newPackage.Identity, test.Repository, project)
            };
            test.Context.ExecutionContext.PackageScripts = PackageScriptBehavior.Fail;
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                test.Manager.ExecuteNuGetProjectActionsAsync(project, actions, test.Context, cache, CancellationToken.None));

            Assert.Contains(script.Replace('/', Path.DirectorySeparatorChar), exception.Message);
            Assert.Equal(originalConfig, File.ReadAllText(configPath));
            Assert.Equal(installedPackage, (await project.GetInstalledPackagesAsync(CancellationToken.None)).Single().PackageIdentity);
            Assert.False(Directory.Exists(Path.Combine(test.Solution.PackagesFolder, "Package.2.0.0")));
        }

        [Fact]
        public async Task Uninstall_FailPolicy_UsesInstalledFrameworkAfterRetargeting()
        {
            using var test = new PackageScriptTestContext();
            var project = test.Solution.AddNewMSBuildProject();
            var package = CreatePackage("Package", "tools/net45/uninstall.ps1");
            await SimpleTestPackageUtility.CreatePackagesAsync(test.Source, package);
            await test.InstallAsync(project, package);
            var projectDirectory = project.ProjectSystem.ProjectFullPath;
            var originalConfig = File.ReadAllText(Path.Combine(projectDirectory, "packages.config"));
            var retargetedSystem = new TestMSBuildNuGetProjectSystem(NuGetFramework.Parse("net40"), test.Context, projectFullPath: projectDirectory);
            var retargeted = new TestMSBuildNuGetProject(retargetedSystem, test.Solution.PackagesFolder, projectDirectory);
            test.Context.ExecutionContext.PackageScripts = PackageScriptBehavior.Fail;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                test.Manager.UninstallPackageAsync(retargeted, package.Id, new UninstallationContext(),
                    test.Context, CancellationToken.None));

            Assert.Contains(Path.Combine("tools", "net45", "uninstall.ps1"), exception.Message);
            Assert.Equal(originalConfig, File.ReadAllText(Path.Combine(projectDirectory, "packages.config")));
            Assert.Single(await retargeted.GetInstalledPackagesAsync(CancellationToken.None));
        }

        [Fact]
        public async Task ExecuteActions_UninstallRunWithMissingScript_PreservesAllProjects()
        {
            using var test = new PackageScriptTestContext();
            var projects = new[] { test.Solution.AddNewMSBuildProject("First"), test.Solution.AddNewMSBuildProject("Second") };
            var packages = new[] { CreatePackage("Plain", "tools/init.ps1"), CreatePackage("Scripted", "tools/uninstall.ps1") };
            await SimpleTestPackageUtility.CreatePackagesAsync(test.Source, packages);
            for (var i = 0; i < projects.Length; i++)
            {
                await test.InstallAsync(projects[i], packages[i]);
            }
            var originalConfigs = projects.Select(project => File.ReadAllText(Path.Combine(project.ProjectSystem.ProjectFullPath, "packages.config"))).ToArray();
            var installedPath = projects[1].FolderNuGetProject.GetInstalledPath(packages[1].Identity);
            File.Delete(Path.Combine(installedPath, "tools", "uninstall.ps1"));
            test.Context.ExecutionContext.PackageScripts = PackageScriptBehavior.Run;
            var actions = projects.Select((project, i) => NuGetProjectAction.CreateUninstallProjectAction(packages[i].Identity, project));
            using var cache = new SourceCacheContext();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                test.Manager.ExecuteNuGetProjectActionsAsync(projects, actions, test.Context, cache, CancellationToken.None));

            Assert.Contains(packages[1].Identity.ToString(), exception.Message);
            Assert.Contains("Restore packages before continuing", exception.Message);
            Assert.Contains("-PackageScripts Skip", exception.Message);
            for (var i = 0; i < projects.Length; i++)
            {
                Assert.Equal(originalConfigs[i], File.ReadAllText(Path.Combine(projects[i].ProjectSystem.ProjectFullPath, "packages.config")));
                Assert.True(File.Exists(Path.Combine(projects[i].ProjectSystem.ProjectFullPath, "marker.txt")));
                Assert.Equal(packages[i].Identity, (await projects[i].GetInstalledPackagesAsync(CancellationToken.None)).Single().PackageIdentity);
            }
        }

        private sealed class PackageScriptTestContext : IDisposable
        {
            private readonly PowerShellScriptExecutionFeatureScope _feature = new PowerShellScriptExecutionFeatureScope("1");

            public TestDirectory Source { get; } = TestDirectory.Create();
            public TestSolutionManager Solution { get; } = new TestSolutionManager();
            public TestNuGetProjectContext Context { get; } = new TestNuGetProjectContext
            {
                TestExecutionContext = new TestExecutionContext(null) { PackageScripts = PackageScriptBehavior.Skip }
            };
            public SourceRepository Repository { get; }
            public NuGetPackageManager Manager { get; }

            public PackageScriptTestContext()
            {
                var provider = TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new[] { new PackageSource(Source.Path) });
                Repository = provider.GetRepositories().Single();
                Manager = new NuGetPackageManager(provider, CreateSettings(Source.Path), Solution, new TestDeleteOnRestartManager());
            }

            public Task InstallAsync(NuGetProject project, SimpleTestPackageContext package) =>
                Manager.InstallPackageAsync(project, package.Identity, new ResolutionContext(), Context,
                    new[] { Repository }, null, CancellationToken.None);

            public void Dispose()
            {
                Solution.Dispose();
                Source.Dispose();
                _feature.Dispose();
            }
        }

        private static TestNuGetProjectContext CreateFailContext() => new TestNuGetProjectContext
        {
            TestExecutionContext = new TestExecutionContext(null) { PackageScripts = PackageScriptBehavior.Fail }
        };

        private static ISettings CreateSettings(string root)
        {
            var settings = new Settings(root);
            settings.AddOrUpdate(ConfigurationConstants.Config, new AddItem("globalPackagesFolder", Path.Combine(root, "global-packages")));
            return settings;
        }

        private static SimpleTestPackageContext CreatePackage(string id, string script)
        {
            var package = new SimpleTestPackageContext(id);
            package.AddFile("lib/net45/_._");
            package.AddFile("content/marker.txt", id);
            package.AddFile(script);
            return package;
        }

        private static Mock<DownloadResource> CreateDownloadResource(DownloadResourceResult download)
        {
            var resource = new Mock<DownloadResource>();
            resource.Setup(resource => resource.GetDownloadResourceResultAsync(
                It.IsAny<PackageIdentity>(), It.IsAny<PackageDownloadContext>(), It.IsAny<string>(),
                It.IsAny<ILogger>(), It.IsAny<CancellationToken>())).ReturnsAsync(download);
            return resource;
        }

        private static SourceRepository CreateDownloadRepository(string source, Mock<DownloadResource> resource)
        {
            var provider = new Mock<INuGetResourceProvider>();
            provider.SetupGet(provider => provider.Name).Returns(nameof(DownloadResource) + "Provider");
            provider.SetupGet(provider => provider.ResourceType).Returns(typeof(DownloadResource));
            provider.Setup(provider => provider.TryCreate(It.IsAny<SourceRepository>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Tuple.Create<bool, INuGetResource?>(true, resource.Object));
            return new SourceRepository(new PackageSource(source), new[] { provider.Object });
        }
    }
}
