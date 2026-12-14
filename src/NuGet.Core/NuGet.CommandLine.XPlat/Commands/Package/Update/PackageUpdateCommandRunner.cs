// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat.Utility;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Credentials;
using NuGet.LibraryModel;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Protocol.Model;
using NuGet.Versioning;

namespace NuGet.CommandLine.XPlat.Commands.Package.Update;

internal static class PackageUpdateCommandRunner
{
    private static readonly NuGetLogCode[] AuditWarningCodes =
    {
        NuGetLogCode.NU1901,
        NuGetLogCode.NU1902,
        NuGetLogCode.NU1903,
        NuGetLogCode.NU1904,
    };

    /// <summary>
    /// The maximum number of times that downgraded packages are updated and the preview restore is repeated, since updated
    /// packages can require higher versions of other packages.
    /// </summary>
    private const int MaxDowngradedPackageUpdatePasses = 10;

    // This overload sets static state, so should not be used in tests.
    internal static Task<int> Run(PackageUpdateArgs args, IVirtualProjectBuilder? virtualProjectBuilder, CancellationToken cancellationToken)
    {
        ILoggerWithColor logger = new CommandOutputLogger(args.LogLevel)
        {
            HidePrefixForInfoAndMinimal = true
        };

        XPlatUtility.ConfigureProtocol();
        DefaultCredentialServiceUtility.SetupDefaultCredentialService(logger, nonInteractive: !args.Interactive);

        // MSBuildAPIUtility's output is different to what we want for package update.
        // While it would probably be a good idea to align the output of all commands using MSBuildAPIUtility,
        // in order to meet deadlines, we'll suppress its output, and leave improvements for later.
        MSBuildAPIUtility msBuild = new(NullLogger.Instance, virtualProjectBuilder);

        var restoreHelper = new PackageUpdateIO(args.Project, msBuild, EnvironmentVariableWrapper.Instance);

        return Run(args, logger, restoreHelper, cancellationToken);
    }

    internal static async Task<int> Run(PackageUpdateArgs args, ILoggerWithColor logger, IPackageUpdateIO packageUpdateIO, CancellationToken cancellationToken)
    {
        // 1. Get DGSpec for project/solution
        // 2. Find suitable version of package(s) to update
        // 3. Preview restore to validate changes
        // 4. Update MSBuild files
        // 5. Commit restore if everything successful

        // 1. Get DGSpec for project/solution
        logger.LogVerbose(Strings.PackageUpdate_LoadingDGSpec);
        var dgSpec = packageUpdateIO.GetDependencyGraphSpec(args.Project);

        if (dgSpec is null || dgSpec.Restore is null || dgSpec.Restore.Count == 0)
        {
            logger.LogMinimal(
                string.Format(CultureInfo.CurrentCulture, Strings.Error_PathIsMissingOrInvalid, args.Project),
                ConsoleColor.Red);
            return ExitCodes.Error;
        }

        if (args.Vulnerable)
        {
            logger.LogInformation(Format.PackageUpdate_UpdatingVulnerablePackages(args.Project));
        }
        else if (UpdatesDowngradedPackagesOnly(args))
        {
            logger.LogInformation(Format.PackageUpdate_UpdatingDowngradedPackagesInProject(args.Project));
        }
        else
        {
            logger.LogInformation(Format.PackageUpdate_UpdatingOutdatedPackages(args.Project));
        }

        // 2. Find suitable version of package(s) to update
        // Source provider will be needed to find the package version and to restore, so create it here.
        logger.LogVerbose(Strings.PackageUpdate_FindingUpdateVersions);

        var (exitCode, projectPackageUpdates, totalPackagesScanned, _) = await SelectPackagesToUpdateAsync(args, dgSpec, logger, packageUpdateIO, cancellationToken);
        if (exitCode.HasValue)
        {
            return exitCode.Value;
        }

        // 3. Preview restore to validate changes
        logger.LogDebug(Strings.PackageUpdate_PreviewRestore);
        var updatedDgSpec = GetUpdatedDependencyGraphSpec(dgSpec, projectPackageUpdates);

        // When downgraded packages are updated, only the diagnostics of the last preview restore are output.
        var previewLogger = args.UpdateDependencies ? new BufferingLogger() : null;
        var packagesWithSpecifiedVersion = new HashSet<string>(
            args.Packages.Where(package => package.VersionRange is not null).Select(package => package.Id),
            StringComparer.OrdinalIgnoreCase);
        var versionResolver = new DowngradedPackageVersionResolver(packageUpdateIO, excludeVulnerableVersions: args.Vulnerable, logger);

        // The versions that the downgrades of each project need are looked up while other projects are still restored.
        Action<IReadOnlyList<PackageDowngrade>>? startDowngradedPackageLookups = previewLogger is null
            ? null
            : downgrades => StartDowngradedPackageLookups(dgSpec, projectPackageUpdates, downgrades, packagesWithSpecifiedVersion, versionResolver, cancellationToken);
        StartPreparingUpdates(packageUpdateIO, projectPackageUpdates);
        var restorePreviewResult = await packageUpdateIO.PreviewUpdatePackageReferenceAsync(updatedDgSpec, (ILogger?)previewLogger ?? logger, startDowngradedPackageLookups, cancellationToken);

        if (previewLogger is not null)
        {
            var downgradedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int pass = 0; !restorePreviewResult.Success && pass < MaxDowngradedPackageUpdatePasses; pass++)
            {
                downgradedPackages.UnionWith(restorePreviewResult.Downgrades.Select(downgrade => downgrade.PackageId));

                int downgradedPackageCount = await AddDowngradedPackageUpdatesAsync(
                    dgSpec,
                    projectPackageUpdates,
                    restorePreviewResult.Downgrades,
                    packagesWithSpecifiedVersion,
                    versionResolver,
                    cancellationToken);
                if (downgradedPackageCount == 0)
                {
                    break;
                }

                logger.LogInformation(Format.PackageUpdate_UpdatingDowngradedPackages(downgradedPackageCount));
                updatedDgSpec = GetUpdatedDependencyGraphSpec(dgSpec, projectPackageUpdates);
                previewLogger.Clear();
                StartPreparingUpdates(packageUpdateIO, projectPackageUpdates);
                restorePreviewResult = await packageUpdateIO.PreviewUpdatePackageReferenceAsync(updatedDgSpec, previewLogger, startDowngradedPackageLookups, cancellationToken);
            }

            versionResolver.LogPackagesAwaitingCooldown();
            previewLogger.ReplayTo(logger);

            // Without packages to update, the downgraded packages are the only packages that the command examines.
            if (UpdatesDowngradedPackagesOnly(args))
            {
                totalPackagesScanned = downgradedPackages.Count;
            }
        }

        if (!restorePreviewResult.Success)
        {
            logger.LogMinimal(Strings.PackageUpdate_PreviewRestoreFailed, ConsoleColor.Red);
            return ExitCodes.Error;
        }

        if (projectPackageUpdates.Count == 0)
        {
            return LogNoPackagesToUpdate(args, logger);
        }

        // 4. Update MSBuild files
        HashSet<string> uniquePackagesUpdated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectsToUpdate = new List<(PackageSpec UpdatedPackageSpec, IReadOnlyList<PackageUpdateResult> Packages)>(projectPackageUpdates.Count);

        foreach (var (projectPath, packagesToUpdate) in projectPackageUpdates)
        {
            var projectName = Path.GetFileNameWithoutExtension(projectPath);
            logger.LogInformation($"  {projectName}:");

            var updatedPackageSpec = updatedDgSpec.GetProjectSpec(projectPath);

            foreach (var packageResult in packagesToUpdate)
            {
                logger.LogInformation($"    {Format.PackageUpdate_UpdatedMessage(packageResult.Package.Id, packageResult.Package.CurrentVersion.ToShortString(), packageResult.Package.NewVersion.ToShortString())}");
                uniquePackagesUpdated.Add(packageResult.Package.Id);
            }

            projectsToUpdate.Add((updatedPackageSpec, packagesToUpdate));
        }

        packageUpdateIO.UpdatePackages(projectsToUpdate, restorePreviewResult, logger);

        // 5. Commit restore if everything successful
        await packageUpdateIO.CommitAsync(restorePreviewResult, CancellationToken.None);

        int uniquePackageCount = uniquePackagesUpdated.Count;
        logger.LogInformation("");
        logger.LogMinimal(Format.PackageUpdate_FinalSummary(uniquePackageCount, totalPackagesScanned), ConsoleColor.Green);

        return ExitCodes.Success;
    }

    private static async Task<(List<PackageUpdateResult>? vulnerablePackages, HashSet<string> packagesScanned, HashSet<string> packagesAwaitingCooldown)> SelectVulnerablePackagesToUpdateAsync(
        IReadOnlyList<PackageWithVersionRange>? packages,
        DependencyGraphSpec dgSpec,
        string projectPath,
        ILoggerWithColor logger,
        IPackageUpdateIO packageUpdateIO,
        CancellationToken cancellationToken)
    {
        // A lot of people use TreatWarningsAsErrors, and when restore failed because of audit warnings, we need a way for them to fix it.
        // If the project's restore is already up to date, disabling warnings as errors will cause no-op checks to fail, making the restore longer than
        // necessary. But if there's a real failure, the assets file might be stale, and we don't want to use it. While it's possible
        // there are non-vulnerability related warnings that be treated as errors, customers are unlikely to run dotnet package update --vulnerable when
        // restore fails for other reasons. So, it's a good enough compromise.
        DependencyGraphSpec scanDgSpec = CreateDgSpecForVulnerabilityScan(dgSpec);
        LockFile assetsFile = await packageUpdateIO.GetProjectAssetsFileAsync(scanDgSpec, projectPath, logger, cancellationToken);
        PackageSpec projectSpec = assetsFile.PackageSpec;

        bool auditModeAll = IsNuGetAuditModeSetToAll(projectSpec);
        if (!auditModeAll)
        {
            logger.LogWarning(Strings.PackageUpdate_AuditModeIsDirect);
        }

        // Log messages don't have package version in a usable way, so we have to first find the list of package ids,
        // then check each TFM's package list against that list.
        HashSet<string> packageIdsWithVulnerabilities = assetsFile
            .LogMessages
            .Where(log => log.Code >= NuGetLogCode.NU1901 && log.Code <= NuGetLogCode.NU1904 && !string.IsNullOrEmpty(log.LibraryId))
            .Select(log => log.LibraryId!)
            .Where(id => packages is null || packages.Count == 0 || packages.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        HashSet<string> scannedPackages =
            auditModeAll
            ? assetsFile.Libraries
                .Where(l => l.Type == "package" && (packages is null || packages.Count == 0 || packages.Any(p => string.Equals(p.Id, l.Name, StringComparison.OrdinalIgnoreCase))))
                .Select(l => l.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : assetsFile.PackageSpec.TargetFrameworks
                .SelectMany(tfm => tfm.Dependencies)
                .Where(d => d.LibraryRange.TypeConstraint == LibraryDependencyTarget.Package && (packages is null || packages.Count == 0 || packages.Any(p => string.Equals(p.Id, d.Name, StringComparison.OrdinalIgnoreCase))))
                .Select(d => d.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var packagesToUpdateResult = new List<PackageUpdateResult>();
        var packagesAwaitingCooldown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (packageIdsWithVulnerabilities.Count > 0)
        {
            var remappedLogger = new RemappedLevelLogger(
                logger,
                new RemappedLevelLogger.Mapping
                {
                    Information = LogLevel.Verbose,
                });
            IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>> knownVulnerabilities =
                await packageUpdateIO.GetKnownVulnerabilitiesAsync(remappedLogger, cancellationToken);

            List<(PackageIdentity package, List<string> targetFrameworkAliases)> packagesToUpdate = assetsFile
                .Targets
                .SelectMany(tf => tf.Libraries.Select(library => (tf.TargetFramework, library)))
                .Where(tuple => tuple.library.Type == "package" && packageIdsWithVulnerabilities.Contains(tuple.library.Name!) && PackageHasVulnerability(tuple.library.Name!, tuple.library.Version!, knownVulnerabilities))
                .GroupBy(
                    pair => new PackageIdentity(pair.library.Name!, pair.library.Version),
                    pair => assetsFile.PackageSpec.TargetFrameworks.Single(tfm => tfm.FrameworkName == pair.TargetFramework).TargetAlias,
                    (key, g) => (key, g.Distinct().ToList()))
                .ToList();

            PackageSourceMapping sourceMapping = packageUpdateIO.GetPackageSourceMapping();
            bool successful = true;
            foreach (var (packageIdentity, tfmAliases) in packagesToUpdate)
            {
                IReadOnlyList<string>? mappedSources = sourceMapping.IsEnabled ? sourceMapping.GetConfiguredPackageSources(packageIdentity.Id) : null;
                if (mappedSources is not null && mappedSources.Count == 0)
                {
                    logger.LogError(Messages.Error_PackageSourceMappingNotFound(packageIdentity.Id));
                    successful = false;
                    continue;
                }

                PackageVersionLookupResult versionLookup;
                try
                {
                    versionLookup = await packageUpdateIO.GetNonVulnerableAsync(packageIdentity.Id, mappedSources, packageIdentity.Version, NullLogger.Instance, knownVulnerabilities, cancellationToken);
                }
                catch (PackageUpdateException exception)
                {
                    logger.LogError(exception.Message);
                    successful = false;
                    continue;
                }

                if (versionLookup.Version is null)
                {
                    if (versionLookup.VersionInCooldown is not null)
                    {
                        packagesAwaitingCooldown.Add(packageIdentity.Id);
                    }
                    else
                    {
                        logger.LogMinimal(Format.PackageUpdate_AllVersionsHaveAdvisories(packageIdentity.Id), ConsoleColor.Yellow);
                    }
                }
                else
                {
                    if (versionLookup.VersionInCooldown is not null && versionLookup.VersionInCooldown < versionLookup.Version)
                    {
                        packagesAwaitingCooldown.Add(packageIdentity.Id);
                    }

                    packagesToUpdateResult.Add(new PackageUpdateResult
                    {
                        Package = new PackageToUpdate
                        {
                            Id = packageIdentity.Id,
                            CurrentVersion = new VersionRange(packageIdentity.Version),
                            NewVersion = VersionRange.Parse(versionLookup.Version.OriginalVersion!)
                        },
                        TargetFrameworkAliases = tfmAliases
                    });
                }
            }

            if (!successful)
            {
                return (null, scannedPackages, packagesAwaitingCooldown);
            }
        }

        return (packagesToUpdateResult, scannedPackages, packagesAwaitingCooldown);

        bool PackageHasVulnerability(string packageId, NuGetVersion version, IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>> knownVulnerabilities)
        {
            if (version is null)
            {
                throw new ArgumentException("Package version must be specified when checking for vulnerabilities.");
            }

            foreach (var vulnDict in knownVulnerabilities)
            {
                if (vulnDict.TryGetValue(packageId, out var vulnInfoList))
                {
                    foreach (var vulnInfo in vulnInfoList)
                    {
                        if (vulnInfo.Versions.Satisfies(version))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }
    }

    internal static DependencyGraphSpec CreateDgSpecForVulnerabilityScan(DependencyGraphSpec dgSpec)
    {
        if (!dgSpec.Projects.Any(ProjectWillFailOnAuditWarnings))
        {
            return dgSpec;
        }

        var scanDgSpec = new DependencyGraphSpec();

        foreach (PackageSpec project in dgSpec.Projects)
        {
            if (ProjectWillFailOnAuditWarnings(project))
            {
                PackageSpec projectClone = project.Clone();
                WarningProperties warningProperties = projectClone.RestoreMetadata.ProjectWideWarningProperties;
                warningProperties.AllWarningsAsErrors = false;
                warningProperties.WarningsAsErrors.ExceptWith(AuditWarningCodes);
                scanDgSpec.AddProject(projectClone);
            }
            else
            {
                scanDgSpec.AddProject(project);
            }
        }

        foreach (string restoreEntry in dgSpec.Restore)
        {
            scanDgSpec.AddRestore(restoreEntry);
        }

        return scanDgSpec;

        bool ProjectWillFailOnAuditWarnings(PackageSpec project)
        {
            WarningProperties warningProperties = project.RestoreMetadata.ProjectWideWarningProperties;

            bool allAuditWarningsAreNotErrors =
                warningProperties.WarningsNotAsErrors.Contains(NuGetLogCode.NU1901) &&
                warningProperties.WarningsNotAsErrors.Contains(NuGetLogCode.NU1902) &&
                warningProperties.WarningsNotAsErrors.Contains(NuGetLogCode.NU1903) &&
                warningProperties.WarningsNotAsErrors.Contains(NuGetLogCode.NU1904);

            if (allAuditWarningsAreNotErrors)
            {
                return false;
            }

            if (warningProperties.AllWarningsAsErrors)
            {
                return true;
            }

            return warningProperties.WarningsAsErrors.Overlaps(AuditWarningCodes);
        }
    }

    private static async Task<(int? exitCode, Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates, int totalPackagesScanned, HashSet<string> packagesAwaitingCooldown)>
        SelectPackagesToUpdateAsync(
            PackageUpdateArgs args,
            DependencyGraphSpec dgSpec,
            ILoggerWithColor logger,
            IPackageUpdateIO packageUpdateIO,
            CancellationToken cancellationToken)
    {
        bool noPackagesSpecified = args.Packages is null || args.Packages.Count == 0;
        var projectPackageUpdates = new Dictionary<string, List<PackageUpdateResult>>(StringComparer.OrdinalIgnoreCase);

        int? exitCode;
        int totalPackagesScanned;
        HashSet<string> packagesAwaitingCooldown;

        if (UpdatesDowngradedPackagesOnly(args))
        {
            // The packages that need updating are only known after the preview restore reports the downgrades.
            return (null, projectPackageUpdates, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        if (args.Vulnerable)
        {
            foreach (var projectPath in dgSpec.Restore)
            {
                PackageSpec projectSpec = dgSpec.GetProjectSpec(projectPath);
                if (!NuGetAuditEnabled(projectSpec))
                {
                    logger.LogError(Strings.PackageUpdate_AuditDisabled);
                    return (ExitCodes.InvalidArgs, projectPackageUpdates, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
            }

            (exitCode, totalPackagesScanned, packagesAwaitingCooldown) = await ProcessProjectsInParallelAsync(
                dgSpec,
                projectPackageUpdates,
                async (projectPath, ct) =>
                {
                    (List<PackageUpdateResult>? packagesToUpdate, HashSet<string> scannedPackages, HashSet<string> awaitingCooldown) =
                        await SelectVulnerablePackagesToUpdateAsync(args.Packages, dgSpec, projectPath, logger, packageUpdateIO, ct);

                    int? errorCode = packagesToUpdate is null ? ExitCodes.Error : null;
                    return (packagesToUpdate, scannedPackages, awaitingCooldown, errorCode);
                },
                cancellationToken);

            if (exitCode.HasValue)
            {
                return (exitCode.Value, projectPackageUpdates, totalPackagesScanned, packagesAwaitingCooldown);
            }
        }
        else if (noPackagesSpecified)
        {
            (exitCode, totalPackagesScanned, packagesAwaitingCooldown) = await ProcessProjectsInParallelAsync(
                dgSpec,
                projectPackageUpdates,
                async (projectPath, ct) =>
                {
                    PackageSpec projectSpec = dgSpec.GetProjectSpec(projectPath);
                    (List<PackageUpdateResult>? packagesToUpdate, HashSet<string> scannedPackages, HashSet<string> awaitingCooldown) =
                        await SelectAllPackagesWithUpdatesAsync(projectSpec, logger, packageUpdateIO, ct);

                    // SelectAllPackagesWithUpdatesAsync logs the error when returning null
                    int? errorCode = packagesToUpdate is null ? ExitCodes.Error : null;
                    return (packagesToUpdate, scannedPackages, awaitingCooldown, errorCode);
                },
                cancellationToken);

            if (exitCode.HasValue)
            {
                return (exitCode.Value, projectPackageUpdates, totalPackagesScanned, packagesAwaitingCooldown);
            }
        }
        else
        {
            (exitCode, totalPackagesScanned, packagesAwaitingCooldown) = await ProcessProjectsInParallelAsync(
                dgSpec,
                projectPackageUpdates,
                async (projectPath, ct) =>
                {
                    PackageSpec projectSpec = dgSpec.GetProjectSpec(projectPath);
                    (List<PackageUpdateResult>? packagesToUpdate, HashSet<string> scannedPackages, HashSet<string> awaitingCooldown) =
                        await SelectSpecificPackagesToUpdateAsync(args.Packages!, projectSpec, logger, packageUpdateIO, ct);

                    int? errorCode = packagesToUpdate is null ? ExitCodes.Error : null;
                    return (packagesToUpdate, scannedPackages, awaitingCooldown, errorCode);
                },
                cancellationToken);

            if (exitCode.HasValue)
            {
                return (exitCode.Value, projectPackageUpdates, totalPackagesScanned, packagesAwaitingCooldown);
            }
        }

        if (packagesAwaitingCooldown.Count > 0)
        {
            logger.LogMinimal(Format.PackageUpdate_PackagesAwaitingCooldown(packagesAwaitingCooldown), ConsoleColor.Yellow);
        }

        // Check if any packages were found to update. Downgraded dependencies can need updates even when none are found.
        if (projectPackageUpdates.Count == 0 && !args.UpdateDependencies)
        {
            return (LogNoPackagesToUpdate(args, logger), projectPackageUpdates, totalPackagesScanned, packagesAwaitingCooldown);
        }

        return (null, projectPackageUpdates, totalPackagesScanned, packagesAwaitingCooldown);
    }

    /// <summary>
    /// Returns true when <c>--update-dependencies</c> is specified without package names or <c>--vulnerable</c>, so the
    /// command only updates the packages that restore would downgrade, instead of updating all packages to their latest versions.
    /// </summary>
    private static bool UpdatesDowngradedPackagesOnly(PackageUpdateArgs args)
    {
        return args.UpdateDependencies && !args.Vulnerable && (args.Packages is null || args.Packages.Count == 0);
    }

    private static int LogNoPackagesToUpdate(PackageUpdateArgs args, ILoggerWithColor logger)
    {
        if (args.Vulnerable)
        {
            logger.LogMinimal(Strings.PackageUpdate_NoVulnerablePackages, ConsoleColor.Green);
            return ExitCodes.Success;
        }

        logger.LogMinimal(Strings.PackageUpdate_AlreadyUpToDate, ConsoleColor.Green);
        return ExitCodes.NoPackagesNeedUpdating;
    }

    private static async Task<(int? exitCode, int totalPackagesScanned, HashSet<string> packagesAwaitingCooldown)> ProcessProjectsInParallelAsync(
        DependencyGraphSpec dgSpec,
        Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates,
        Func<string, CancellationToken, Task<(List<PackageUpdateResult>? packagesToUpdate, HashSet<string> scannedPackages, HashSet<string> packagesAwaitingCooldown, int? errorExitCode)>> processProject,
        CancellationToken cancellationToken)
    {
        var scannedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packagesAwaitingCooldown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lockObject = new object();
        int? exitCode = null;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(dgSpec.Restore, parallelOptions, async (projectPath, ct) =>
        {
            (List<PackageUpdateResult>? packagesToUpdate, HashSet<string> projectScannedPackages, HashSet<string> projectPackagesAwaitingCooldown, int? errorExitCode) =
                await processProject(projectPath, ct);

            lock (lockObject)
            {
                if (errorExitCode.HasValue)
                {
                    exitCode = errorExitCode.Value;
                    return;
                }

                scannedPackages.UnionWith(projectScannedPackages);
                packagesAwaitingCooldown.UnionWith(projectPackagesAwaitingCooldown);

                if (packagesToUpdate is not null && packagesToUpdate.Count > 0)
                {
                    projectPackageUpdates[projectPath] = packagesToUpdate;
                }
            }
        });

        return (exitCode, scannedPackages.Count, packagesAwaitingCooldown);
    }

    internal static async Task<(List<PackageUpdateResult>?, HashSet<string> scannedPackages, HashSet<string> packagesAwaitingCooldown)> SelectSpecificPackagesToUpdateAsync(
        IReadOnlyList<PackageWithVersionRange> packages,
        PackageSpec project,
        ILoggerWithColor logger,
        IPackageUpdateIO packageUpdateIO,
        CancellationToken cancellationToken)
    {
        if (packages is null || packages.Count == 0)
        {
            throw new ArgumentException(Strings.ArgumentNullOrEmpty, nameof(packages));
        }

        var sourceMapping = packageUpdateIO.GetPackageSourceMapping();
        var packagesToUpdate = new List<PackageUpdateResult>();
        var scannedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packagesAwaitingCooldown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasErrors = false;

        foreach (var package in packages)
        {
            IReadOnlyList<string>? mappedSources = sourceMapping.IsEnabled ? sourceMapping.GetConfiguredPackageSources(package.Id) : null;
            if (mappedSources is not null && mappedSources.Count == 0)
            {
                logger.LogError(Messages.Error_PackageSourceMappingNotFound(package.Id));
                hasErrors = true;
                continue;
            }

            List<ReferencedVersion>? referencedVersions = GetReferencedVersions(package.Id, project, logger);
            if (referencedVersions is null)
            {
                hasErrors = true;
                continue;
            }

            if (referencedVersions.Count == 0)
            {
                continue;
            }

            scannedPackages.Add(package.Id);

            if (package.VersionRange is not null)
            {
                bool anyUpdated = false;
                foreach (ReferencedVersion referencedVersion in referencedVersions)
                {
                    if (package.VersionRange.Equals(referencedVersion.Version))
                    {
                        continue;
                    }

                    packagesToUpdate.Add(CreatePackageUpdateResult(package.Id, referencedVersion, package.VersionRange));
                    anyUpdated = true;
                }

                if (!anyUpdated)
                {
                    logger.LogMinimal(Messages.Warning_AlreadyUsingSameVersion(package.Id, package.VersionRange.OriginalString!), ConsoleColor.Yellow);
                }

                continue;
            }

            (bool success, NuGetVersion? upToDateVersion) = await AddLatestVersionUpdatesAsync(
                package.Id,
                referencedVersions,
                mappedSources,
                packagesToUpdate,
                packagesAwaitingCooldown,
                logger,
                packageUpdateIO,
                cancellationToken);

            if (!success)
            {
                hasErrors = true;
            }
            else if (upToDateVersion is not null)
            {
                logger.LogMinimal(Messages.Warning_AlreadyHighestVersion(package.Id, upToDateVersion.OriginalVersion!, project.FilePath), ConsoleColor.Yellow);
            }
        }

        return (hasErrors ? null : packagesToUpdate, scannedPackages, packagesAwaitingCooldown);
    }

    /// <summary>Gets the package's referenced version ranges, each with the target frameworks that reference it.</summary>
    /// <param name="packageId">The package identifier to find.</param>
    /// <param name="project">The project's restore inputs.</param>
    /// <param name="logger">The logger to output errors.</param>
    /// <returns>
    /// <para>The distinct version ranges that the project references, each with the list of target framework aliases
    /// that reference it. The list is empty when the project does not reference the package.</para>
    /// <para><see langword="null"/> when there was an error, which the method will have logged.</para>
    /// </returns>
    private static List<ReferencedVersion>? GetReferencedVersions(string packageId, PackageSpec project, ILoggerWithColor logger)
    {
        List<ReferencedVersion> referencedVersions = new();

        foreach (var tfm in project.TargetFrameworks)
        {
            foreach (var dependency in tfm.Dependencies)
            {
                if (string.Equals(packageId, dependency.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (dependency.AutoReferenced)
                    {
                        logger.LogMinimal(
                            Messages.Error_CannotUpgradeAutoReferencedPackage(project.FilePath, packageId),
                            ConsoleColor.Red);
                        return null;
                    }

                    VersionRange tfmVersionRange;
                    if (project.RestoreMetadata.CentralPackageFloatingVersionsEnabled)
                    {
                        if (!tfm.CentralPackageVersions.TryGetValue(
                            packageId,
                            out CentralPackageVersion? centralVersion))
                        {
                            logger.LogMinimal(
                                Messages.Error_CouldNotFindPackageVersionForCpmPackage(packageId),
                                ConsoleColor.Red);
                            return null;
                        }
                        tfmVersionRange = centralVersion.VersionRange;
                    }
                    else
                    {
                        tfmVersionRange = dependency.LibraryRange.VersionRange ?? VersionRange.All;
                    }

                    AddReferencedVersion(referencedVersions, tfmVersionRange, tfm.TargetAlias);
                }
            }
        }

        return referencedVersions;
    }

    /// <summary>Adds a target framework to the referenced version with a matching version range, or adds a new
    /// referenced version when no existing one matches.</summary>
    private static void AddReferencedVersion(List<ReferencedVersion> referencedVersions, VersionRange version, string targetFrameworkAlias)
    {
        foreach (ReferencedVersion referencedVersion in referencedVersions)
        {
            if (referencedVersion.Version.Equals(version))
            {
                referencedVersion.TargetFrameworkAliases.Add(targetFrameworkAlias);
                return;
            }
        }

        referencedVersions.Add(new ReferencedVersion(version, [targetFrameworkAlias]));
    }

    private static PackageUpdateResult CreatePackageUpdateResult(string packageId, ReferencedVersion referencedVersion, VersionRange newVersion)
    {
        return new PackageUpdateResult
        {
            Package = new PackageToUpdate
            {
                Id = packageId,
                CurrentVersion = referencedVersion.Version,
                NewVersion = newVersion
            },
            TargetFrameworkAliases = referencedVersion.TargetFrameworkAliases
        };
    }

    /// <summary>Looks up the latest version of a package, and adds an update for each referenced version range that
    /// is lower than the latest version.</summary>
    /// <returns>
    /// <para><c>success</c> is <see langword="false"/> when the lookup failed, which the method will have logged.</para>
    /// <para><c>upToDateVersion</c> is the latest version when none of the referenced version ranges are updated and
    /// no newer version is awaiting cooldown, otherwise <see langword="null"/>.</para>
    /// </returns>
    private static async Task<(bool success, NuGetVersion? upToDateVersion)> AddLatestVersionUpdatesAsync(
        string packageId,
        List<ReferencedVersion> referencedVersions,
        IReadOnlyList<string>? mappedSources,
        List<PackageUpdateResult> packagesToUpdate,
        HashSet<string> packagesAwaitingCooldown,
        ILoggerWithColor logger,
        IPackageUpdateIO packageUpdateIO,
        CancellationToken cancellationToken)
    {
        // Referenced versions are looked up separately depending on whether they are prerelease, but each lookup is done only once.
        var versionLookups = new Dictionary<bool, PackageVersionLookupResult>();
        bool anyUpdatedOrAwaitingCooldown = false;
        NuGetVersion? upToDateVersion = null;

        foreach (ReferencedVersion referencedVersion in referencedVersions)
        {
            VersionRange existingVersion = referencedVersion.Version;
            bool usePrerelease = existingVersion.HasLowerBound && existingVersion.MinVersion.IsPrerelease;
            if (!versionLookups.TryGetValue(usePrerelease, out PackageVersionLookupResult versionLookup))
            {
                try
                {
                    versionLookup = await packageUpdateIO.GetLatestVersionAsync(packageId, usePrerelease, mappedSources, NullLogger.Instance, cancellationToken);
                }
                catch (PackageUpdateException exception)
                {
                    logger.LogError(exception.Message);
                    return (false, null);
                }

                if (versionLookup.Version is null && versionLookup.VersionInCooldown is null)
                {
                    logger.LogMinimal(Messages.Error_NoVersionsAvailable(packageId), ConsoleColor.Red);
                    return (false, null);
                }

                versionLookups.Add(usePrerelease, versionLookup);
            }

            VersionRange? upgradeVersion = GetLatestVersionUpdate(existingVersion, versionLookup, out bool awaitingCooldown);

            if (awaitingCooldown)
            {
                packagesAwaitingCooldown.Add(packageId);
                anyUpdatedOrAwaitingCooldown = true;
            }

            if (upgradeVersion is not null)
            {
                packagesToUpdate.Add(CreatePackageUpdateResult(packageId, referencedVersion, upgradeVersion));
                anyUpdatedOrAwaitingCooldown = true;
            }
            else if (!awaitingCooldown && versionLookup.Version is not null)
            {
                upToDateVersion = versionLookup.Version;
            }
        }

        return (true, anyUpdatedOrAwaitingCooldown ? null : upToDateVersion);
    }

    /// <summary>Gets the version that a referenced version range should be updated to, given the result of a latest version lookup.</summary>
    /// <param name="existingVersion">The referenced version range.</param>
    /// <param name="versionLookup">The latest version lookup result.</param>
    /// <param name="awaitingCooldown">Set to <see langword="true"/> when a version newer than the one returned (or the
    /// referenced version, if no update is returned) is still in cooldown.</param>
    /// <returns>The version to update to, or <see langword="null"/> when the referenced version is already the latest eligible version.</returns>
    private static VersionRange? GetLatestVersionUpdate(VersionRange existingVersion, PackageVersionLookupResult versionLookup, out bool awaitingCooldown)
    {
        NuGetVersion? versionInCooldown = versionLookup.VersionInCooldown;

        if (versionLookup.Version is null)
        {
            awaitingCooldown = versionInCooldown is not null && (!existingVersion.HasLowerBound || versionInCooldown > existingVersion.MinVersion);
            return null;
        }

        if (existingVersion.HasLowerBound && versionLookup.Version <= existingVersion.MinVersion)
        {
            awaitingCooldown = versionInCooldown is not null && versionInCooldown > existingVersion.MinVersion;
            return null;
        }

        awaitingCooldown = versionInCooldown is not null && versionInCooldown > versionLookup.Version;
        return VersionRange.Parse(versionLookup.Version.OriginalVersion!);
    }

    internal static async Task<(List<PackageUpdateResult>? packagesToUpdate, HashSet<string> scannedPackages, HashSet<string> packagesAwaitingCooldown)> SelectAllPackagesWithUpdatesAsync(
        PackageSpec project,
        ILoggerWithColor logger,
        IPackageUpdateIO packageUpdateIO,
        CancellationToken cancellationToken)
    {
        Dictionary<string, List<ReferencedVersion>> allProjectPackages = GetAllPackagesReferencedByProject(project);

        var sourceMapping = packageUpdateIO.GetPackageSourceMapping();
        var packagesToUpdate = new List<PackageUpdateResult>();
        var scannedPackages = new HashSet<string>(allProjectPackages.Keys, StringComparer.OrdinalIgnoreCase);
        var packagesAwaitingCooldown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool successful = true;

        foreach (var (packageId, referencedVersions) in allProjectPackages)
        {
            IReadOnlyList<string>? mappedSources = sourceMapping.IsEnabled ? sourceMapping.GetConfiguredPackageSources(packageId) : null;
            if (mappedSources is not null && mappedSources.Count == 0)
            {
                logger.LogError(Messages.Error_PackageSourceMappingNotFound(packageId));
                successful = false;
                continue;
            }

            (bool success, _) = await AddLatestVersionUpdatesAsync(
                packageId,
                referencedVersions,
                mappedSources,
                packagesToUpdate,
                packagesAwaitingCooldown,
                logger,
                packageUpdateIO,
                cancellationToken);

            if (!success)
            {
                successful = false;
            }
        }

        return successful
            ? (packagesToUpdate, scannedPackages, packagesAwaitingCooldown)
            : (null, scannedPackages, packagesAwaitingCooldown);
    }

    /// <summary>Gets all packages that the project references, each with the distinct version ranges that the project
    /// references, and the target frameworks that reference each version range.</summary>
    private static Dictionary<string, List<ReferencedVersion>> GetAllPackagesReferencedByProject(PackageSpec project)
    {
        var allPackages = new Dictionary<string, List<ReferencedVersion>>(StringComparer.OrdinalIgnoreCase);

        foreach (var tfm in project.TargetFrameworks)
        {
            foreach (var dependency in tfm.Dependencies)
            {
                if (!string.IsNullOrEmpty(dependency.Name) && !dependency.AutoReferenced)
                {
                    if (!allPackages.TryGetValue(dependency.Name, out List<ReferencedVersion>? referencedVersions))
                    {
                        referencedVersions = new List<ReferencedVersion>();
                        allPackages.Add(dependency.Name, referencedVersions);
                    }

                    AddReferencedVersion(referencedVersions, dependency.LibraryRange.VersionRange ?? VersionRange.All, tfm.TargetAlias);
                }
            }
        }

        return allPackages;
    }

    /// <summary>
    /// Starts preparing the update of each project for the target frameworks of its package updates, so that the preparation
    /// runs alongside the preview restore.
    /// </summary>
    private static void StartPreparingUpdates(IPackageUpdateIO packageUpdateIO, Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates)
    {
        foreach (var (projectPath, packagesToUpdate) in projectPackageUpdates)
        {
            packageUpdateIO.StartPreparingUpdates(
                projectPath,
                packagesToUpdate.SelectMany(package => package.TargetFrameworkAliases).Distinct(StringComparer.OrdinalIgnoreCase));
        }
    }

    private static DependencyGraphSpec GetUpdatedDependencyGraphSpec(DependencyGraphSpec currentDgSpec, Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates)
    {
        var updatedDgSpec = new DependencyGraphSpec();
        Dictionary<string, Dictionary<VersionRange, VersionRange>> centralPackageVersionUpdates = GetCentralPackageVersionUpdates(currentDgSpec, projectPackageUpdates);

        // Add all projects from the current dgSpec, replacing those with updates
        foreach (var project in currentDgSpec.Projects)
        {
            PackageSpec updatedPackageSpec = project;

            if (projectPackageUpdates.TryGetValue(project.FilePath, out var packagesToUpdate))
            {
                // Clone and update this project
                updatedPackageSpec = project.Clone();

                foreach (var packageResult in packagesToUpdate)
                {
                    // A transitively pinned package only changes the central package version, which is applied below.
                    if (packageResult.TransitivePin)
                    {
                        continue;
                    }

                    // Only update the target frameworks of this result, since the package can reference different
                    // versions in different target frameworks.
                    PackageDependency packageDependency = new PackageDependency(packageResult.Package.Id, packageResult.Package.NewVersion);
                    PackageSpecOperations.AddOrUpdateDependency(updatedPackageSpec, packageDependency, packageResult.TargetFrameworkAliases);
                }
            }

            updatedPackageSpec = UpdateSharedCentralPackageVersions(project, updatedPackageSpec, centralPackageVersionUpdates);
            updatedDgSpec.AddProject(updatedPackageSpec);
        }

        // Add restore entries for all projects from the current dgSpec
        foreach (var restorePath in currentDgSpec.Restore)
        {
            updatedDgSpec.AddRestore(restorePath);
        }

        return updatedDgSpec;
    }

    /// <summary>
    /// Gets the central package versions that change because of the updates, as a map from package ID to a map from the
    /// current central package version to the new version.
    /// </summary>
    /// <remarks>
    /// Updating a package that is centrally managed changes its <c>PackageVersion</c> definition, which is usually shared by
    /// other projects and target frameworks, including those that only pin the package transitively. Updates of packages
    /// whose version is specified by <c>VersionOverride</c> don't change the central package version.
    /// </remarks>
    private static Dictionary<string, Dictionary<VersionRange, VersionRange>> GetCentralPackageVersionUpdates(
        DependencyGraphSpec dgSpec,
        Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates)
    {
        var result = new Dictionary<string, Dictionary<VersionRange, VersionRange>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (projectPath, packagesToUpdate) in projectPackageUpdates)
        {
            PackageSpec? project = dgSpec.GetProjectSpec(projectPath);
            if (project?.RestoreMetadata?.CentralPackageVersionsEnabled != true)
            {
                continue;
            }

            foreach (var packageResult in packagesToUpdate)
            {
                string packageId = packageResult.Package.Id;
                VersionRange newVersion = packageResult.Package.NewVersion;

                foreach (var targetFramework in project.TargetFrameworks)
                {
                    if (!packageResult.TargetFrameworkAliases.Contains(targetFramework.TargetAlias, StringComparer.OrdinalIgnoreCase)
                        || !targetFramework.CentralPackageVersions.TryGetValue(packageId, out CentralPackageVersion? centralPackageVersion)
                        || targetFramework.Dependencies.Any(d => string.Equals(d.Name, packageId, StringComparison.OrdinalIgnoreCase) && d.VersionOverride is not null))
                    {
                        continue;
                    }

                    if (!result.TryGetValue(packageId, out Dictionary<VersionRange, VersionRange>? versionUpdates))
                    {
                        versionUpdates = [];
                        result.Add(packageId, versionUpdates);
                    }

                    // The same central package version can be updated to different versions by different projects.
                    // Use the highest one, which is what the shared definition gets when the project files are updated.
                    VersionRange currentVersion = centralPackageVersion.VersionRange;
                    if (!versionUpdates.TryGetValue(currentVersion, out VersionRange? existingNewVersion)
                        || IsHigherVersion(newVersion, existingNewVersion))
                    {
                        versionUpdates[currentVersion] = newVersion;
                    }
                }
            }
        }

        return result;

        static bool IsHigherVersion(VersionRange version, VersionRange other)
            => version.MinVersion is not null && (other.MinVersion is null || version.MinVersion > other.MinVersion);
    }

    /// <summary>
    /// Applies <paramref name="centralPackageVersionUpdates"/> to the target frameworks of a project that uses central package
    /// management, and whose central package version for an updated package equals the version being updated.
    /// This keeps the restore preview consistent with the shared <c>PackageVersion</c> definition after the update, for
    /// example for projects that pin a package transitively.
    /// </summary>
    /// <param name="originalSpec">The project, as it is before any updates.</param>
    /// <param name="spec">The project, after the updates of its package references. Can be <paramref name="originalSpec"/>.</param>
    /// <param name="centralPackageVersionUpdates">Updates from <see cref="GetCentralPackageVersionUpdates"/>.</param>
    /// <returns><paramref name="spec"/>, or an updated clone of it.</returns>
    private static PackageSpec UpdateSharedCentralPackageVersions(
        PackageSpec originalSpec,
        PackageSpec spec,
        Dictionary<string, Dictionary<VersionRange, VersionRange>> centralPackageVersionUpdates)
    {
        if (centralPackageVersionUpdates.Count == 0 || originalSpec.RestoreMetadata?.CentralPackageVersionsEnabled != true)
        {
            return spec;
        }

        PackageSpec result = spec;

        for (int i = 0; i < originalSpec.TargetFrameworks.Count; i++)
        {
            TargetFrameworkInformation originalTargetFramework = originalSpec.TargetFrameworks[i];
            TargetFrameworkInformation targetFramework = result.TargetFrameworks[i];
            Dictionary<string, CentralPackageVersion>? newCentralPackageVersions = null;
            Dictionary<string, (VersionRange CurrentVersion, VersionRange NewVersion)>? updatedPackages = null;

            foreach (var (packageId, versionUpdates) in centralPackageVersionUpdates)
            {
                // Central package versions already changed by the updates of this project's package references are kept.
                if (!originalTargetFramework.CentralPackageVersions.TryGetValue(packageId, out CentralPackageVersion? originalVersion)
                    || !targetFramework.CentralPackageVersions.TryGetValue(packageId, out CentralPackageVersion? currentVersion)
                    || !currentVersion.VersionRange.Equals(originalVersion.VersionRange)
                    || !versionUpdates.TryGetValue(currentVersion.VersionRange, out VersionRange? newVersion))
                {
                    continue;
                }

                newCentralPackageVersions ??= new Dictionary<string, CentralPackageVersion>(targetFramework.CentralPackageVersions, StringComparer.OrdinalIgnoreCase);
                newCentralPackageVersions[packageId] = new CentralPackageVersion(currentVersion.Name, newVersion);

                updatedPackages ??= new Dictionary<string, (VersionRange, VersionRange)>(StringComparer.OrdinalIgnoreCase);
                updatedPackages[packageId] = (currentVersion.VersionRange, newVersion);
            }

            if (newCentralPackageVersions is null)
            {
                continue;
            }

            // Package references that get their version from the updated central package versions are updated too.
            var dependencies = targetFramework.Dependencies.Select(dependency =>
                dependency.VersionCentrallyManaged
                    && dependency.VersionOverride is null
                    && updatedPackages!.TryGetValue(dependency.Name, out var update)
                    && update.CurrentVersion.Equals(dependency.LibraryRange.VersionRange)
                    ? new LibraryDependency(dependency) { LibraryRange = new LibraryRange(dependency.LibraryRange) { VersionRange = update.NewVersion } }
                    : dependency);

            if (ReferenceEquals(result, originalSpec))
            {
                result = originalSpec.Clone();
            }

            result.TargetFrameworks[i] = new TargetFrameworkInformation(targetFramework)
            {
                CentralPackageVersions = newCentralPackageVersions,
                Dependencies = [.. dependencies],
            };
        }

        return result;
    }

    private static bool NuGetAuditEnabled(PackageSpec projectSpec) =>
        bool.TryParse(projectSpec?.RestoreMetadata?.RestoreAuditProperties?.EnableAudit, out bool result)
            ? result
            : true;

    private static bool IsNuGetAuditModeSetToAll(PackageSpec projectSpec) =>
        string.Equals(projectSpec?.RestoreMetadata?.RestoreAuditProperties?.AuditMode, "all", StringComparison.OrdinalIgnoreCase);

    internal record PackageToUpdate
    {
        public required string Id { get; init; }
        public required VersionRange CurrentVersion { get; init; }
        public required VersionRange NewVersion { get; init; }
    }

    internal record PackageUpdateResult
    {
        public required PackageToUpdate Package { get; init; }

        public required List<string> TargetFrameworkAliases { get; init; }

        /// <summary>
        /// Whether the project doesn't reference the package, but pins its version transitively with a central package
        /// version, which is the version that is updated.
        /// </summary>
        public bool TransitivePin { get; init; }
    }

    /// <summary>
    /// Adds updates of the packages that a preview restore reports as downgraded, to the lowest versions that are at least
    /// the versions that their dependents require, and that <paramref name="versionResolver"/> allows.
    /// </summary>
    /// <remarks>
    /// <para>An update of the package that already applies to the target framework is raised. Otherwise, a package that
    /// the target framework references, or a central package version that the target framework pins transitively, is
    /// updated. Downgrades that would require a new package reference, or for which no allowed version is found, aren't
    /// fixed.</para>
    /// <para>Updates of the same package from the same current version in a project are merged into one update that
    /// has the highest new version, since they can be written to the same version definition.</para>
    /// </remarks>
    /// <param name="dgSpec">The dependency graph spec before any updates.</param>
    /// <param name="projectPackageUpdates">The updates, by project path, which are modified.</param>
    /// <param name="downgrades">The downgrades reported by the preview restore.</param>
    /// <param name="packagesWithSpecifiedVersion">IDs of packages whose versions were specified by the user, which aren't changed.</param>
    /// <param name="versionResolver">Finds the versions that downgraded packages are updated to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of distinct packages whose updates were added or raised.</returns>
    private static async Task<int> AddDowngradedPackageUpdatesAsync(
        DependencyGraphSpec dgSpec,
        Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates,
        IReadOnlyList<PackageDowngrade> downgrades,
        HashSet<string> packagesWithSpecifiedVersion,
        DowngradedPackageVersionResolver versionResolver,
        CancellationToken cancellationToken)
    {
        // The versions that the downgrades need are looked up concurrently, unless they already are. The downgrades are then
        // processed in order, which can change the updates, so a downgrade might need a version that wasn't looked up yet, or
        // not need one that was.
        StartDowngradedPackageLookups(dgSpec, projectPackageUpdates, downgrades, packagesWithSpecifiedVersion, versionResolver, cancellationToken);

        var updatedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (PackageDowngrade downgrade in downgrades)
        {
            if (GetDowngradeFix(downgrade, dgSpec, projectPackageUpdates, packagesWithSpecifiedVersion) is not { } fix)
            {
                continue;
            }

            NuGetVersion? resolvedVersion = await versionResolver.GetVersionAsync(downgrade.PackageId, downgrade.RequiredVersion, fix.IncludePrerelease, cancellationToken);
            if (resolvedVersion is null)
            {
                continue;
            }

            VersionRange newVersion = ToVersionRange(resolvedVersion);
            string targetFrameworkAlias = fix.TargetFramework.TargetAlias;
            projectPackageUpdates.TryGetValue(fix.Project.FilePath, out List<PackageUpdateResult>? results);

            if (fix.ExistingIndex >= 0)
            {
                PackageUpdateResult existing = results![fix.ExistingIndex];
                results[fix.ExistingIndex] = existing with { Package = existing.Package with { NewVersion = newVersion } };
                updatedPackages.Add(downgrade.PackageId);
                continue;
            }

            if (results is null)
            {
                results = [];
                projectPackageUpdates.Add(fix.Project.FilePath, results);
            }

            int mergeIndex = results.FindIndex(result =>
                string.Equals(result.Package.Id, downgrade.PackageId, StringComparison.OrdinalIgnoreCase)
                && result.Package.CurrentVersion.Equals(fix.CurrentVersion)
                && result.TransitivePin == fix.TransitivePin);
            if (mergeIndex >= 0)
            {
                PackageUpdateResult existing = results[mergeIndex];
                results[mergeIndex] = existing with
                {
                    Package = IsLowerThan(existing.Package.NewVersion, resolvedVersion) ? existing.Package with { NewVersion = newVersion } : existing.Package,
                    TargetFrameworkAliases = [.. existing.TargetFrameworkAliases, targetFrameworkAlias],
                };
            }
            else
            {
                results.Add(new PackageUpdateResult
                {
                    Package = new PackageToUpdate
                    {
                        Id = downgrade.PackageId,
                        CurrentVersion = fix.CurrentVersion,
                        NewVersion = newVersion,
                    },
                    TargetFrameworkAliases = [targetFrameworkAlias],
                    TransitivePin = fix.TransitivePin,
                });
            }

            updatedPackages.Add(downgrade.PackageId);
        }

        return updatedPackages.Count;
    }

    /// <summary>
    /// Starts looking up the versions that downgraded packages are updated to, given the current updates.
    /// </summary>
    /// <param name="dgSpec">The dependency graph spec before any updates.</param>
    /// <param name="projectPackageUpdates">The current updates, by project path.</param>
    /// <param name="downgrades">The downgrades reported by a preview restore.</param>
    /// <param name="packagesWithSpecifiedVersion">IDs of packages whose versions were specified by the user, which aren't changed.</param>
    /// <param name="versionResolver">Finds the versions that downgraded packages are updated to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static void StartDowngradedPackageLookups(
        DependencyGraphSpec dgSpec,
        Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates,
        IReadOnlyList<PackageDowngrade> downgrades,
        HashSet<string> packagesWithSpecifiedVersion,
        DowngradedPackageVersionResolver versionResolver,
        CancellationToken cancellationToken)
    {
        foreach (PackageDowngrade downgrade in downgrades)
        {
            if (GetDowngradeFix(downgrade, dgSpec, projectPackageUpdates, packagesWithSpecifiedVersion) is { } fix)
            {
                versionResolver.StartLookup(downgrade.PackageId, downgrade.RequiredVersion, fix.IncludePrerelease, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Determines how a downgrade is fixed given the current updates.
    /// </summary>
    /// <param name="downgrade">The downgrade.</param>
    /// <param name="dgSpec">The dependency graph spec before any updates.</param>
    /// <param name="projectPackageUpdates">The current updates, by project path.</param>
    /// <param name="packagesWithSpecifiedVersion">IDs of packages whose versions were specified by the user, which aren't changed.</param>
    /// <returns>How the downgrade is fixed, or <see langword="null"/> when it isn't fixed.</returns>
    private static DowngradeFix? GetDowngradeFix(
        PackageDowngrade downgrade,
        DependencyGraphSpec dgSpec,
        Dictionary<string, List<PackageUpdateResult>> projectPackageUpdates,
        HashSet<string> packagesWithSpecifiedVersion)
    {
        if (packagesWithSpecifiedVersion.Contains(downgrade.PackageId))
        {
            return null;
        }

        PackageSpec? project = dgSpec.GetProjectSpec(downgrade.ProjectPath);
        TargetFrameworkInformation? targetFramework = project?.TargetFrameworks.FirstOrDefault(
            tfm => string.Equals(tfm.TargetAlias, downgrade.TargetFrameworkAlias, StringComparison.OrdinalIgnoreCase));
        if (project is null || targetFramework is null)
        {
            return null;
        }

        NuGetVersion requiredVersion = downgrade.RequiredVersion;
        projectPackageUpdates.TryGetValue(project.FilePath, out List<PackageUpdateResult>? results);

        int existingIndex = results?.FindIndex(result =>
            string.Equals(result.Package.Id, downgrade.PackageId, StringComparison.OrdinalIgnoreCase)
            && result.TargetFrameworkAliases.Contains(targetFramework.TargetAlias, StringComparer.OrdinalIgnoreCase)) ?? -1;
        if (existingIndex >= 0)
        {
            PackageUpdateResult existing = results![existingIndex];
            return IsLowerThan(existing.Package.NewVersion, requiredVersion)
                ? new DowngradeFix(project, targetFramework, existingIndex, existing.Package.CurrentVersion, existing.TransitivePin,
                    IncludePrerelease: IsPrerelease(existing.Package.CurrentVersion) || IsPrerelease(existing.Package.NewVersion))
                : null;
        }

        VersionRange currentVersion;
        bool transitivePin;
        LibraryDependency? dependency = targetFramework.Dependencies.FirstOrDefault(
            d => string.Equals(d.Name, downgrade.PackageId, StringComparison.OrdinalIgnoreCase));
        if (dependency is not null)
        {
            if (dependency.AutoReferenced)
            {
                return null;
            }

            currentVersion = project.RestoreMetadata.CentralPackageFloatingVersionsEnabled
                && targetFramework.CentralPackageVersions.TryGetValue(downgrade.PackageId, out CentralPackageVersion? centralVersion)
                ? centralVersion.VersionRange
                : dependency.LibraryRange.VersionRange ?? VersionRange.All;
            transitivePin = false;
        }
        else if (project.RestoreMetadata.CentralPackageVersionsEnabled
            && project.RestoreMetadata.CentralPackageTransitivePinningEnabled
            && targetFramework.CentralPackageVersions.TryGetValue(downgrade.PackageId, out CentralPackageVersion? pinnedVersion))
        {
            currentVersion = pinnedVersion.VersionRange;
            transitivePin = true;
        }
        else
        {
            return null;
        }

        return IsLowerThan(currentVersion, requiredVersion)
            ? new DowngradeFix(project, targetFramework, ExistingIndex: -1, currentVersion, transitivePin, IncludePrerelease: IsPrerelease(currentVersion))
            : null;
    }

    private static bool IsLowerThan(VersionRange version, NuGetVersion other)
        => version.MinVersion is null || version.MinVersion < other;

    private static bool IsPrerelease(VersionRange version)
        => version.MinVersion?.IsPrerelease == true;

    private static VersionRange ToVersionRange(NuGetVersion version)
        => VersionRange.Parse(version.OriginalVersion ?? version.ToNormalizedString());

    /// <summary>
    /// How a downgrade is fixed: by raising the update at <paramref name="ExistingIndex"/> in the updates of
    /// <paramref name="Project"/>, or, when it's -1, by adding or merging an update from <paramref name="CurrentVersion"/>.
    /// </summary>
    private readonly record struct DowngradeFix(
        PackageSpec Project,
        TargetFrameworkInformation TargetFramework,
        int ExistingIndex,
        VersionRange CurrentVersion,
        bool TransitivePin,
        bool IncludePrerelease);

    /// <summary>
    /// Finds the versions that downgraded packages are updated to. The same restrictions apply as to the versions that
    /// packages are updated to otherwise: the versions are listed, come from the sources that package source mapping
    /// allows, have reached the configured minimum publish age, are prerelease only when the required or referenced
    /// version is, and, when updating vulnerable packages, have no known vulnerabilities.
    /// </summary>
    private sealed class DowngradedPackageVersionResolver
    {
        private readonly IPackageUpdateIO _packageUpdateIO;
        private readonly bool _excludeVulnerableVersions;
        private readonly ILoggerWithColor _logger;
        private readonly Dictionary<string, Dictionary<(NuGetVersion RequiredVersion, bool IncludePrerelease), NuGetVersion?>> _versions =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<(NuGetVersion RequiredVersion, bool IncludePrerelease), Task<VersionLookup>>> _lookups =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _packagesAwaitingCooldown = new(StringComparer.OrdinalIgnoreCase);
        private PackageSourceMapping? _sourceMapping;
        private Task<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?>? _knownVulnerabilities;

        public DowngradedPackageVersionResolver(IPackageUpdateIO packageUpdateIO, bool excludeVulnerableVersions, ILoggerWithColor logger)
        {
            _packageUpdateIO = packageUpdateIO;
            _excludeVulnerableVersions = excludeVulnerableVersions;
            _logger = logger;
        }

        /// <summary>Starts looking up the lowest allowed version of a package that is at least the required version,
        /// so that <see cref="GetVersionAsync"/> doesn't wait for the lookup, or not as long. Nothing is logged
        /// until <see cref="GetVersionAsync"/> gets the version.</summary>
        /// <param name="packageId">The ID of the package.</param>
        /// <param name="requiredVersion">The version that the dependents of the package require.</param>
        /// <param name="includePrerelease">Whether prerelease versions are allowed, which they also are when
        /// <paramref name="requiredVersion"/> is a prerelease version.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public void StartLookup(string packageId, NuGetVersion requiredVersion, bool includePrerelease, CancellationToken cancellationToken)
        {
            includePrerelease |= requiredVersion.IsPrerelease;
            GetOrStartLookup(packageId, requiredVersion, includePrerelease, cancellationToken);
        }

        /// <summary>Gets the lowest allowed version of a package that is at least the required version.</summary>
        /// <param name="packageId">The ID of the package.</param>
        /// <param name="requiredVersion">The version that the dependents of the package require.</param>
        /// <param name="includePrerelease">Whether prerelease versions are allowed, which they also are when
        /// <paramref name="requiredVersion"/> is a prerelease version.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The version, or <see langword="null"/> when no allowed version is found, which is logged, or for
        /// versions that are awaiting cooldown, logged by <see cref="LogPackagesAwaitingCooldown"/>.</returns>
        public async Task<NuGetVersion?> GetVersionAsync(string packageId, NuGetVersion requiredVersion, bool includePrerelease, CancellationToken cancellationToken)
        {
            includePrerelease |= requiredVersion.IsPrerelease;

            if (!_versions.TryGetValue(packageId, out Dictionary<(NuGetVersion, bool), NuGetVersion?>? packageVersions))
            {
                packageVersions = [];
                _versions.Add(packageId, packageVersions);
            }

            if (!packageVersions.TryGetValue((requiredVersion, includePrerelease), out NuGetVersion? version))
            {
                VersionLookup lookup = await GetOrStartLookup(packageId, requiredVersion, includePrerelease, cancellationToken);
                version = GetVersion(packageId, requiredVersion, lookup);
                packageVersions.Add((requiredVersion, includePrerelease), version);
            }

            return version;
        }

        /// <summary>Logs the packages that weren't updated because the versions that their dependents require are
        /// awaiting cooldown.</summary>
        public void LogPackagesAwaitingCooldown()
        {
            if (_packagesAwaitingCooldown.Count > 0)
            {
                _logger.LogMinimal(Format.PackageUpdate_DowngradedPackagesAwaitingCooldown(_packagesAwaitingCooldown), ConsoleColor.Yellow);
            }
        }

        private Task<VersionLookup> GetOrStartLookup(string packageId, NuGetVersion requiredVersion, bool includePrerelease, CancellationToken cancellationToken)
        {
            if (!_lookups.TryGetValue(packageId, out Dictionary<(NuGetVersion, bool), Task<VersionLookup>>? packageLookups))
            {
                packageLookups = [];
                _lookups.Add(packageId, packageLookups);
            }

            if (!packageLookups.TryGetValue((requiredVersion, includePrerelease), out Task<VersionLookup>? lookup))
            {
                lookup = LookUpVersionAsync(packageId, requiredVersion, includePrerelease, cancellationToken);
                packageLookups.Add((requiredVersion, includePrerelease), lookup);
            }

            return lookup;
        }

        private async Task<VersionLookup> LookUpVersionAsync(string packageId, NuGetVersion requiredVersion, bool includePrerelease, CancellationToken cancellationToken)
        {
            _sourceMapping ??= _packageUpdateIO.GetPackageSourceMapping();
            IReadOnlyList<string>? mappedSources = _sourceMapping.IsEnabled ? _sourceMapping.GetConfiguredPackageSources(packageId) : null;
            if (mappedSources is not null && mappedSources.Count == 0)
            {
                return new VersionLookup(Result: default, Error: Messages.Error_PackageSourceMappingNotFound(packageId));
            }

            IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>? knownVulnerabilities = null;
            if (_excludeVulnerableVersions)
            {
                _knownVulnerabilities ??= GetKnownVulnerabilitiesAsync(cancellationToken);
                knownVulnerabilities = await _knownVulnerabilities;
            }

            try
            {
                PackageVersionLookupResult result = await _packageUpdateIO.GetLowestVersionAsync(
                    packageId,
                    requiredVersion,
                    includePrerelease,
                    mappedSources,
                    knownVulnerabilities,
                    NullLogger.Instance,
                    cancellationToken);
                return new VersionLookup(result, Error: null);
            }
            catch (PackageUpdateException exception)
            {
                return new VersionLookup(Result: default, exception.Message);
            }
        }

        private async Task<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>?> GetKnownVulnerabilitiesAsync(CancellationToken cancellationToken)
        {
            var remappedLogger = new RemappedLevelLogger(
                _logger,
                new RemappedLevelLogger.Mapping
                {
                    Information = LogLevel.Verbose,
                });
            return await _packageUpdateIO.GetKnownVulnerabilitiesAsync(remappedLogger, cancellationToken);
        }

        private NuGetVersion? GetVersion(string packageId, NuGetVersion requiredVersion, VersionLookup lookup)
        {
            if (lookup.Error is not null)
            {
                _logger.LogError(lookup.Error);
                return null;
            }

            if (lookup.Result.Version is null)
            {
                if (lookup.Result.VersionInCooldown is not null)
                {
                    _packagesAwaitingCooldown.Add(packageId);
                }
                else
                {
                    _logger.LogMinimal(Format.PackageUpdate_NoVersionForDowngradedPackage(packageId, requiredVersion), ConsoleColor.Yellow);
                }
            }

            return lookup.Result.Version;
        }

        /// <summary>The result of looking up a version, or the error that the lookup failed with.</summary>
        private readonly record struct VersionLookup(PackageVersionLookupResult Result, string? Error);
    }

    /// <summary>
    /// A logger that stores messages, so that only the messages of the last of several preview restores are output.
    /// </summary>
    private sealed class BufferingLogger : LoggerBase
    {
        private readonly List<ILogMessage> _messages = [];

        public BufferingLogger()
            : base(LogLevel.Debug)
        {
        }

        public override void Log(ILogMessage message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }
        }

        public override Task LogAsync(ILogMessage message)
        {
            Log(message);
            return Task.CompletedTask;
        }

        public void Clear()
        {
            lock (_messages)
            {
                _messages.Clear();
            }
        }

        public void ReplayTo(ILogger logger)
        {
            lock (_messages)
            {
                foreach (ILogMessage message in _messages)
                {
                    logger.Log(message);
                }

                _messages.Clear();
            }
        }
    }

    /// <summary>A version range that a project references for a package, and the target frameworks that reference it.</summary>
    private sealed record ReferencedVersion(VersionRange Version, List<string> TargetFrameworkAliases);

    private static class Format
    {
        internal static string PackageUpdate_UpdatingOutdatedPackages(string projectPath)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_UpdatingOutdatedPackages, projectPath);
        }

        internal static string PackageUpdate_UpdatingVulnerablePackages(string projectPath)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_UpdatingVulnerablePackages, projectPath);
        }

        internal static string PackageUpdate_UpdatingDowngradedPackages(int packageCount)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_UpdatingDowngradedPackages, packageCount);
        }

        internal static string PackageUpdate_UpdatingDowngradedPackagesInProject(string projectPath)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_UpdatingDowngradedPackagesInProject, projectPath);
        }

        internal static string PackageUpdate_UpdatedMessage(string packageId, string currentVersion, string newVersion)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_UpdatedMessage, packageId, currentVersion, newVersion);
        }

        internal static string PackageUpdate_FinalSummary(int updatedCount, int scannedCount)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_FinalSummary, updatedCount, scannedCount);
        }

        internal static string PackageUpdate_PackagesAwaitingCooldown(IEnumerable<string> packageIds)
        {
            string packageList = string.Join(", ", packageIds.OrderBy(packageId => packageId, StringComparer.OrdinalIgnoreCase));
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_PackagesAwaitingCooldown, packageList);
        }

        internal static string PackageUpdate_AllVersionsHaveAdvisories(string packageId)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_AllVersionsHaveAdvisories, packageId);
        }

        internal static string PackageUpdate_DowngradedPackagesAwaitingCooldown(IEnumerable<string> packageIds)
        {
            string packageList = string.Join(", ", packageIds.OrderBy(packageId => packageId, StringComparer.OrdinalIgnoreCase));
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_DowngradedPackagesAwaitingCooldown, packageList);
        }

        internal static string PackageUpdate_NoVersionForDowngradedPackage(string packageId, NuGetVersion requiredVersion)
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.PackageUpdate_NoVersionForDowngradedPackage, packageId, requiredVersion.ToNormalizedString());
        }
    }

    // These exit codes are documented, so consider changing them or adding new ones a breaking change.
    internal static class ExitCodes
    {
        public const int Success = 0;
        // System.CommandLine returns 1 on parse ererors, so even if this const isn't used, the value 1 is still returned.
        public const int InvalidArgs = 1;
        public const int NoPackagesNeedUpdating = 2;
        public const int Error = 3;
    }
}
