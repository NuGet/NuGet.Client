// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Test.Apex.VisualStudio.Solution;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NuGet.Frameworks;
using NuGet.Test.Utility;

namespace NuGet.Tests.Apex
{
    [TestClass]
    public class NuGetConsoleScriptExecutionTestCase : SharedVisualStudioHostTestClass
    {
        [DataTestMethod]
        [DataRow("Fail")]
        [DataRow("Run")]
        [DataRow("RunWithInit")]
        [DataRow("Skip")]
        [Timeout(DefaultTimeout)]
        public async Task UninstallPackageScriptsFromPMCRespectsOperationPolicyAsync(string behavior)
        {
            using var pathContext = new SimpleTestPathContext();
            pathContext.Settings.SetPackageFormatToPackagesConfig();
            using var testContext = new ApexTestContext(VisualStudio, ProjectTemplate.ConsoleApplication, Logger, simpleTestPathContext: pathContext);
            var package = new SimpleTestPackageContext("ScriptPolicy", "1.0.0");
            package.AddFile("tools/init.ps1", "$global:PackageScriptLog += @('init')");
            package.AddFile("tools/uninstall.ps1", "$global:PackageScriptLog += @('uninstall')");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, package);
            var console = GetConsole(testContext.Project);
            console.Execute("$global:PackageScriptLog = @()");
            var source = pathContext.PackageSource.Replace("'", "''");
            console.Execute($"Install-Package ScriptPolicy -Version 1.0.0 -Source '{source}'");
            CommonUtility.AssertPackageInPackagesConfig(VisualStudio, testContext.Project, package.Id, package.Version, Logger);
            console.Execute("$global:PackageScriptLog = @()");
            // Omit the parameter for Fail to exercise the default policy.
            var argument = behavior == "Fail" ? "" : $" -PackageScripts {behavior}";
            console.Execute($"try {{ Uninstall-Package ScriptPolicy{argument} -ErrorAction Stop }} " +
                "catch { Write-Host ('uninstall-blocked:' + $_.Exception.Message) }");
            var isBlocked = ControlPowerShellScriptExecutionEnabled && behavior == "Fail";
            var expectedLog = !ControlPowerShellScriptExecutionEnabled || behavior == "Run"
                ? "uninstall"
                : behavior == "RunWithInit" ? "init,uninstall" : "";
            AssertState("after-uninstall", isBlocked ? 1 : 0, expectedLog);
            if (isBlocked)
            {
                Assert.IsTrue(console.IsMessageFoundInPMC("-PackageScripts Run"), console.GetText());
                Assert.IsTrue(console.IsMessageFoundInPMC("uninstall.ps1"), console.GetText());
                console.Execute("Uninstall-Package ScriptPolicy -PackageScripts Skip");
                AssertState("after-skipped-uninstall", 0, "");
            }

            void AssertState(string stage, int packageCount, string scriptLog)
            {
                console.Execute($"Write-Host ('{stage}-packages:' + @(Get-Package | Where-Object Id -eq ScriptPolicy).Count); " +
                    $"Write-Host ('{stage}-scripts:[' + ($global:PackageScriptLog -join ',') + ']')");
                Assert.IsTrue(console.IsMessageFoundInPMC($"{stage}-packages:{packageCount}"), console.GetText());
                Assert.IsTrue(console.IsMessageFoundInPMC($"{stage}-scripts:[{scriptLog}]"), console.GetText());
            }
        }

        [DataTestMethod]
        [DataRow("Fail")]
        [DataRow("Run")]
        [DataRow("RunWithInit")]
        [DataRow("Skip")]
        [Timeout(DefaultTimeout)]
        public async Task PackageScriptsFromPMCRespectsOperationPolicyAsync(string behavior)
        {
            using var pathContext = new SimpleTestPathContext();
            pathContext.Settings.SetPackageFormatToPackagesConfig();
            using var testContext = new ApexTestContext(VisualStudio, ProjectTemplate.ConsoleApplication, Logger, simpleTestPathContext: pathContext);
            var package = new SimpleTestPackageContext("ScriptPolicy", "1.0.0");
            package.AddFile("tools/init.ps1", "$global:PackageScriptLog += @('init')");
            package.AddFile("tools/install.ps1", "$global:PackageScriptLog += @('install')");
            package.AddFile("tools/uninstall.ps1", "$global:PackageScriptLog += @('uninstall')");
            var updated = new SimpleTestPackageContext("ScriptPolicy", "2.0.0");
            updated.AddFile("tools/init.ps1", "$global:PackageScriptLog += @('init-v2')");
            updated.AddFile("tools/install.ps1", "$global:PackageScriptLog += @('install-v2')");
            updated.AddFile("tools/uninstall.ps1", "$global:PackageScriptLog += @('uninstall-v2')");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, package, updated);
            var console = GetConsole(testContext.Project);
            console.Execute("$global:PackageScriptLog = @()");
            var source = pathContext.PackageSource.Replace("'", "''");
            // Omit the parameter for Fail to exercise the default policy.
            var argument = behavior == "Fail" ? "" : $" -PackageScripts {behavior}";
            var isBlocked = ControlPowerShellScriptExecutionEnabled && behavior == "Fail";

            console.Execute($"try {{ Install-Package ScriptPolicy -Version 1.0.0 -Source '{source}'{argument} -ErrorAction Stop }} " +
                "catch { Write-Host ('install-blocked:' + $_.Exception.Message) }");
            AssertScriptPolicyBlockedIfExpected(@"\install.ps1");
            AssertState("after-install", isBlocked ? 0 : 1,
                !ControlPowerShellScriptExecutionEnabled || behavior == "RunWithInit" ? "init,install"
                    : behavior == "Run" ? "install" : "");

            if (isBlocked)
            {
                console.Execute($"Install-Package ScriptPolicy -Version 1.0.0 -Source '{source}' -PackageScripts Skip");
                AssertState("after-skipped-install", 1, "");
            }

            console.Execute($"try {{ Update-Package ScriptPolicy -Version 2.0.0 -Source '{source}'{argument} -ErrorAction Stop }} " +
                "catch { Write-Host ('update-blocked:' + $_.Exception.Message) }");
            AssertScriptPolicyBlockedIfExpected(@"\install.ps1");
            var updatedLog = !ControlPowerShellScriptExecutionEnabled || behavior == "RunWithInit" ? "init,install,uninstall,init-v2,install-v2"
                : behavior == "Run" ? "install,uninstall,install-v2" : "";
            AssertState("after-update", 1, updatedLog);
            console.Execute("Write-Host ('after-update-version:' + (Get-Package | Where-Object Id -eq ScriptPolicy).Version)");
            Assert.IsTrue(console.IsMessageFoundInPMC($"after-update-version:{(isBlocked ? "1.0.0" : "2.0.0")}"), console.GetText());

            console.Execute($"try {{ Uninstall-Package ScriptPolicy{argument} -ErrorAction Stop }} " +
                "catch { Write-Host ('uninstall-blocked:' + $_.Exception.Message) }");
            AssertScriptPolicyBlockedIfExpected(@"\uninstall.ps1");
            var expectedLog = !ControlPowerShellScriptExecutionEnabled || behavior == "RunWithInit" || behavior == "Run"
                ? updatedLog + ",uninstall-v2" : "";
            AssertState("after-uninstall", isBlocked ? 1 : 0, expectedLog);
            if (isBlocked)
            {
                console.Execute("Uninstall-Package ScriptPolicy -PackageScripts Skip");
                AssertState("after-skipped-uninstall", 0, "");
            }

            void AssertScriptPolicyBlockedIfExpected(string scriptPathSuffix)
            {
                if (isBlocked)
                {
                    Assert.IsTrue(console.IsMessageFoundInPMC("-PackageScripts Run"), console.GetText());
                    Assert.IsTrue(console.IsMessageFoundInPMC(scriptPathSuffix), console.GetText());
                }
            }

            void AssertState(string stage, int packageCount, string scriptLog)
            {
                console.Execute($"Write-Host ('{stage}-packages:' + @(Get-Package | Where-Object Id -eq ScriptPolicy).Count); " +
                    $"Write-Host ('{stage}-scripts:[' + ($global:PackageScriptLog -join ',') + ']')");
                Assert.IsTrue(console.IsMessageFoundInPMC($"{stage}-packages:{packageCount}"), console.GetText());
                Assert.IsTrue(console.IsMessageFoundInPMC($"{stage}-scripts:[{scriptLog}]"), console.GetText());
            }
        }

        [DataTestMethod]
        [DataRow("Fail")]
        [DataRow("Run")]
        [DataRow("RunWithInit")]
        [DataRow("Skip")]
        [Timeout(DefaultTimeout)]
        public async Task SyncPackageScriptsFromPMCRespectsOperationPolicyAsync(string behavior)
        {
            using var pathContext = new SimpleTestPathContext();
            pathContext.Settings.SetPackageFormatToPackagesConfig();
            using var testContext = new ApexTestContext(VisualStudio, ProjectTemplate.ConsoleApplication, Logger, simpleTestPathContext: pathContext);
            var sourceProject = testContext.Project;
            var targetProject = testContext.SolutionService.AddProject(
                ProjectLanguage.CSharp, ProjectTemplate.ClassLibrary, CommonUtility.DefaultTargetFramework, "SyncTarget");
            targetProject.Build();
            testContext.SolutionService.Save();
            var package = new SimpleTestPackageContext("SyncScriptPolicy", "1.0.0");
            package.AddFile("tools/init.ps1", "$global:SyncScriptLog += @('init')");
            package.AddFile("tools/install.ps1", "$global:SyncScriptLog += @('install')");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, package);
            var console = GetConsole(sourceProject);
            var source = pathContext.PackageSource.Replace("'", "''");
            console.Execute("$global:SyncScriptLog = @()");
            var installPolicy = ControlPowerShellScriptExecutionEnabled ? " -PackageScripts Skip" : "";
            console.Execute($"Install-Package {package.Id} -ProjectName {sourceProject.Name} -Version {package.Version} -Source '{source}'{installPolicy}");
            console.Execute("$global:SyncScriptLog = @()");
            var argument = behavior == "Fail" ? "" : $" -PackageScripts {behavior}";
            console.Execute($"Sync-Package {package.Id} -ProjectName {sourceProject.Name} -Source '{source}'{argument}");

            var isBlocked = ControlPowerShellScriptExecutionEnabled && behavior == "Fail";
            if (isBlocked)
            {
                Assert.IsTrue(console.IsMessageFoundInPMC("install.ps1"), console.GetText());
                CommonUtility.AssertPackageNotInPackagesConfig(VisualStudio, targetProject, package.Id, package.Version, Logger);
                console.Execute($"Sync-Package {package.Id} -ProjectName {sourceProject.Name} -Source '{source}' -PackageScripts Skip");
            }

            CommonUtility.AssertPackageInPackagesConfig(VisualStudio, targetProject, package.Id, package.Version, Logger);
            var expectedLog = isBlocked || ControlPowerShellScriptExecutionEnabled && behavior == "Skip" ? ""
                : !ControlPowerShellScriptExecutionEnabled || behavior == "RunWithInit" ? "init,install"
                : behavior == "Run" ? "install" : "";
            console.Execute("Write-Host ('sync-scripts:[' + ($global:SyncScriptLog -join ',') + ']')");
            Assert.IsTrue(console.IsMessageFoundInPMC($"sync-scripts:[{expectedLog}]"), console.GetText());
        }

        [TestMethod]
        [Timeout(DefaultTimeout)]
        public async Task SyncPackageScriptsFromPMCFailDoesNotPartiallySyncAsync()
        {
            using var pathContext = new SimpleTestPathContext();
            pathContext.Settings.SetPackageFormatToPackagesConfig();
            using var testContext = new ApexTestContext(VisualStudio, ProjectTemplate.ConsoleApplication, Logger, simpleTestPathContext: pathContext);
            var sourceProject = testContext.Project;
            // Only the net48 project has an applicable install script, so a per-project check would sync the net472 project first.
            var noScriptProject = testContext.SolutionService.AddProject(
                ProjectLanguage.CSharp, ProjectTemplate.ClassLibrary, ProjectTargetFramework.V472, "SyncNoScript");
            var scriptProject = testContext.SolutionService.AddProject(
                ProjectLanguage.CSharp, ProjectTemplate.ClassLibrary, ProjectTargetFramework.V48, "SyncWithScript");
            noScriptProject.Build();
            scriptProject.Build();
            testContext.SolutionService.Save();
            var package = new SimpleTestPackageContext("SyncPartialPolicy", "1.0.0");
            package.AddFile("tools/net48/install.ps1", "Write-Host 'sync-partial-install'");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, package);
            var console = GetConsole(sourceProject);
            var source = pathContext.PackageSource.Replace("'", "''");
            var installPolicy = ControlPowerShellScriptExecutionEnabled ? " -PackageScripts Skip" : "";
            console.Execute($"Install-Package {package.Id} -ProjectName {sourceProject.Name} -Version {package.Version} -Source '{source}'{installPolicy}");

            console.Execute($"Sync-Package {package.Id} -ProjectName {sourceProject.Name} -Source '{source}'");

            if (ControlPowerShellScriptExecutionEnabled)
            {
                Assert.IsTrue(console.IsMessageFoundInPMC("install.ps1"), console.GetText());
                CommonUtility.AssertPackageNotInPackagesConfig(VisualStudio, noScriptProject, package.Id, package.Version, Logger);
                CommonUtility.AssertPackageNotInPackagesConfig(VisualStudio, scriptProject, package.Id, package.Version, Logger);
            }
            else
            {
                CommonUtility.AssertPackageInPackagesConfig(VisualStudio, noScriptProject, package.Id, package.Version, Logger);
                CommonUtility.AssertPackageInPackagesConfig(VisualStudio, scriptProject, package.Id, package.Version, Logger);
            }
        }

        [DataTestMethod]
        [DataRow(ProjectTemplate.ConsoleApplication)]
        [DataRow(ProjectTemplate.NetCoreConsoleApp)]
        [Timeout(DefaultTimeout)]
        public async Task ImportPackageInitScriptFromPMCRespectsFeatureAsync(ProjectTemplate projectTemplate)
        {
            using var pathContext = new SimpleTestPathContext();
            if (projectTemplate == ProjectTemplate.ConsoleApplication)
            {
                pathContext.Settings.SetPackageFormatToPackagesConfig();
            }

            using var testContext = new ApexTestContext(VisualStudio, projectTemplate, Logger, simpleTestPathContext: pathContext);
            // init.ps1 also logs to a file, so runs can be observed without a PMC command, which itself triggers legacy initialization.
            var initLogPath = Path.Combine(pathContext.WorkingDirectory, "init.log");
            var escapedInitLogPath = initLogPath.Replace("'", "''");
            var first = new SimpleTestPackageContext("ExplicitInitScript", "1.0.0");
            first.AddFile("tools/init.ps1", $"$global:ExplicitInitCount++; Add-Content -LiteralPath '{escapedInitLogPath}' -Value 'version-one'; function global:Get-ExplicitInitVersion {{ 'version-one' }}");
            var second = new SimpleTestPackageContext("ExplicitInitScript", "2.0.0");
            second.AddFile("tools/init.ps1", $"$global:ExplicitInitCount++; Add-Content -LiteralPath '{escapedInitLogPath}' -Value 'version-two'; function global:Get-ExplicitInitVersion {{ 'version-two' }}");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, first, second);

            var console = GetConsole(testContext.Project);
            console.Execute("$global:ExplicitInitCount = 0; Remove-Item function:\\Get-ExplicitInitVersion -ErrorAction Ignore");
            console.InstallPackageFromPMC(first.Id, first.Version);
            AssertInstalled(first);
            AssertInitState("after-install", ControlPowerShellScriptExecutionEnabled ? 0 : 1,
                ControlPowerShellScriptExecutionEnabled ? "not-initialized" : "version-one");

            if (ControlPowerShellScriptExecutionEnabled)
            {
                console.Execute("Get-PackageInitScript | Out-Null");
                AssertInitState("after-discovery", 0, "not-initialized");
                console.Execute("Get-PackageInitScript | Import-PackageInitScript");
            }
            else
            {
                console.Execute("try { Get-PackageInitScript -ErrorAction Stop } catch { Write-Host ('get-disabled:' + $_.FullyQualifiedErrorId) }");
                Assert.IsTrue(console.IsMessageFoundInPMC("get-disabled:NuGetPackageInitScriptFeatureDisabled"), console.GetText());

                console.Execute("try { Import-PackageInitScript -ErrorAction Stop } catch { Write-Host ('import-disabled:' + $_.FullyQualifiedErrorId) }");
                Assert.IsTrue(console.IsMessageFoundInPMC("import-disabled:NuGetPackageInitScriptFeatureDisabled"), console.GetText());
            }
            AssertInitState("after-commands", 1, "version-one");

            console.UpdatePackageFromPMC(second.Id, second.Version);
            AssertInstalled(second);
            AssertInitState("after-update", ControlPowerShellScriptExecutionEnabled ? 1 : 2,
                ControlPowerShellScriptExecutionEnabled ? "version-one" : "version-two");

            if (ControlPowerShellScriptExecutionEnabled)
            {
                console.Execute("Import-PackageInitScript -Packages ExplicitInitScript@2.0.0");
                AssertInitState("after-updated-import", 2, "version-two");
            }

            var solutionPath = testContext.SolutionService.FilePath;
            Assert.IsNotNull(solutionPath, console.GetText());
            testContext.SolutionService.SaveAndClose();
            console.Execute("$global:ExplicitInitCount = 0; Remove-Item function:\\Get-ExplicitInitVersion -ErrorAction Ignore");
            File.Delete(initLogPath);
            testContext.SolutionService.Open(solutionPath);
            GetNuGetTestService().WaitForAutoRestore();

            // Check solution-open initialization before running any PMC command.
            if (ControlPowerShellScriptExecutionEnabled)
            {
                Assert.IsFalse(File.Exists(initLogPath), "init.ps1 ran automatically when the solution was reopened.");
            }
            else
            {
                var stopwatch = Stopwatch.StartNew();
                while (!File.Exists(initLogPath) && stopwatch.Elapsed < TimeSpan.FromMinutes(1))
                {
                    await Task.Delay(500);
                }
                Assert.IsTrue(File.Exists(initLogPath), "init.ps1 didn't run automatically when the solution was reopened.");
            }

            AssertInitState("after-reopen", ControlPowerShellScriptExecutionEnabled ? 0 : 1,
                ControlPowerShellScriptExecutionEnabled ? "not-initialized" : "version-two");
            if (ControlPowerShellScriptExecutionEnabled)
            {
                Assert.IsFalse(File.Exists(initLogPath), "init.ps1 ran automatically before a PMC command.");
            }

            if (ControlPowerShellScriptExecutionEnabled)
            {
                console.Execute("Import-PackageInitScript -Packages ExplicitInitScript@2.0.0");
                AssertInitState("after-reopened-import", 1, "version-two");
            }

            void AssertInstalled(SimpleTestPackageContext package)
            {
                if (projectTemplate == ProjectTemplate.NetCoreConsoleApp)
                {
                    CommonUtility.AssertPackageInAssetsFile(VisualStudio, testContext.Project, package.Id, package.Version, Logger);
                }
                else
                {
                    CommonUtility.AssertPackageInPackagesConfig(VisualStudio, testContext.Project, package.Id, package.Version, Logger);
                }
            }

            void AssertInitState(string stage, int expectedCount, string expectedVersion)
            {
                console.Execute($"Write-Host ('{stage}-count:' + $global:ExplicitInitCount); " +
                    $"Write-Host ('{stage}-version:' + $(if (Test-Path function:\\Get-ExplicitInitVersion) {{ Get-ExplicitInitVersion }} else {{ 'not-initialized' }}))");
                Assert.IsTrue(console.IsMessageFoundInPMC($"{stage}-count:{expectedCount}"), console.GetText());
                Assert.IsTrue(console.IsMessageFoundInPMC($"{stage}-version:{expectedVersion}"), console.GetText());
            }
        }
    }

    [TestClass]
    public class NuGetConsoleLegacyScriptExecutionTestCase : NuGetConsoleScriptExecutionTestCase
    {
        protected override bool ControlPowerShellScriptExecutionEnabled => false;

        [TestMethod]
        [Timeout(DefaultTimeout)]
        public async Task SyncPackageFromPMCKeepsEarlierInstallWhenLaterDependencyResolutionFailsAsync()
        {
            using var pathContext = new SimpleTestPathContext();
            pathContext.Settings.SetPackageFormatToPackagesConfig();
            using var testContext = new ApexTestContext(
                VisualStudio, ProjectTemplate.ConsoleApplication, Logger, simpleTestPathContext: pathContext);
            var firstTarget = testContext.SolutionService.AddProject(
                ProjectLanguage.CSharp, ProjectTemplate.ClassLibrary, ProjectTargetFramework.V472, "FirstTarget");
            var secondTarget = testContext.SolutionService.AddProject(
                ProjectLanguage.CSharp, ProjectTemplate.ClassLibrary, ProjectTargetFramework.V48, "SecondTarget");
            testContext.SolutionService.Save();

            var package = new SimpleTestPackageContext("SyncLegacyPolicy", "1.0.0");
            var missingDependency = new SimpleTestPackageContext("SyncLegacyMissingDependency", "1.0.0");
            package.PerFrameworkDependencies.Add(NuGetFramework.Parse("net48"), [missingDependency]);
            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(pathContext.PackageSource, package);
            var console = GetConsole(testContext.Project);
            var source = pathContext.PackageSource.Replace("'", "''");

            console.Execute($"Sync-Package {package.Id} -Version {package.Version} " +
                $"-ProjectName {testContext.Project.Name} -Source '{source}'");

            Assert.IsTrue(
                console.IsMessageFoundInPMC($"Unable to resolve dependency '{missingDependency.Id}'"), console.GetText());
            CommonUtility.AssertPackageInPackagesConfig(VisualStudio, firstTarget, package.Id, package.Version, Logger);
            CommonUtility.AssertPackageNotInPackagesConfig(VisualStudio, secondTarget, package.Id, package.Version, Logger);
        }
    }
}
