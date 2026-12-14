// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.CommandLine.XPlat.Utility;
using NuGet.Commands;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Protocol.Model;
using NuGet.Shared;
using NuGet.Versioning;
using static NuGet.CommandLine.XPlat.Commands.Package.Update.PackageUpdateCommandRunner;

namespace NuGet.CommandLine.XPlat.Commands.Package.Update;

/// <summary>
/// Implementation of IPackageUpdateIO that handles package updates by performing restore operations.
/// </summary>
internal class PackageUpdateIO : IPackageUpdateIO, IDisposable
{
    private readonly MSBuildAPIUtility _msbuildUtility;
    private readonly IEnvironmentVariableReader _environmentVariableReader;
    private readonly ISettings _settings;
    private readonly PackageSourceProvider _sourceProvider;
    private readonly CachingSourceProvider _cachingSourceProvider;
    private readonly IReadOnlyList<PackageSource> _enabledSources;
    private readonly MinPublishAgeExceptions _minPublishAgeExceptions;
    private readonly SourceCacheContext _sourceCacheContext;
    private readonly Func<DateTimeOffset> _utcNow;

    public PackageUpdateIO(
        string solutionDirectory,
        MSBuildAPIUtility msbuildUtility,
        IEnvironmentVariableReader environmentVariableReader,
        Func<DateTimeOffset>? utcNow = null)
    {
        _msbuildUtility = msbuildUtility;
        _environmentVariableReader = environmentVariableReader;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);

        // the CommandLine option validates that an existing filesystem object is provided, so we can be confident that
        // we either have a directory or a file here.
        string settingsRoot = Directory.Exists(solutionDirectory) ? solutionDirectory : Path.GetDirectoryName(solutionDirectory)!;
        _settings = Settings.LoadDefaultSettings(solutionDirectory);

        _sourceProvider = new PackageSourceProvider(_settings);
        _cachingSourceProvider = new CachingSourceProvider(_sourceProvider);
        _enabledSources = SettingsUtility.GetEnabledSources(_settings).AsList();
        _minPublishAgeExceptions = MinPublishAgeExceptions.GetMinPublishAgeExceptions(_settings);
        _sourceCacheContext = new SourceCacheContext();
    }

    public void Dispose()
    {
        _msbuildUtility.UnloadStartedEvaluations();
        _sourceCacheContext.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc cref="IPackageUpdateIO.GetDependencyGraphSpec(string)"/>
    public DependencyGraphSpec? GetDependencyGraphSpec(string project)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            if (!RunMsbuildTarget(project, tempFile))
            {
                return null;
            }

            DependencyGraphSpec result = DependencyGraphSpec.Load(tempFile);

            // Fixup virtual project paths.
            if (_msbuildUtility.VirtualProjectBuilder?.GetVirtualProjectPath(project) is { } virtualProjectPath)
            {
                foreach (var packageSpec in result.Projects)
                {
                    if (packageSpec.FilePath == virtualProjectPath)
                    {
                        packageSpec.FilePath = project;
                    }
                }
            }

            return result;
        }
        finally
        {
            File.Delete(tempFile);
        }

        bool RunMsbuildTarget(string project, string tempFile)
        {
            // When being run from the dotnet CLI, use the same dotnet executable, just in case the dotnet on the PATH is different
            // But when NuGet.CommandLine.XPlat is being called directly, call dotnet on the path, so this code is debuggable.
            string dotnetPath = _environmentVariableReader.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

            bool isFileBasedApp = _msbuildUtility.VirtualProjectBuilder?.IsValidEntryPointPath(project) == true;

            // don't redirect stdout or stderr, so errors are output. But use quiet verbosity, so that success has no output.
            ProcessStartInfo processStartInfo = new ProcessStartInfo(dotnetPath)
            {
                Arguments = (isFileBasedApp ? "build " : "msbuild ") +
                $"\"{project}\" " +
                (isFileBasedApp ? "--no-restore " : "-restore:false ") +
                "-target:GenerateRestoreGraphFile " +
                $"-property:RestoreGraphOutputPath=\"{tempFile}\" " +
                "-property:RestoreRecursive=false " +
                "-nologo " +
                "-verbosity:quiet " +
                (!isFileBasedApp ? $"-noautoresponse" : null), // currently not supported for file-based apps
                UseShellExecute = false,
                Environment =
                {
                    { "MSBUILDTERMINALLOGGER", "off" },
                },
            };

            using var process = Process.Start(processStartInfo);
            if (process is null) throw new System.Exception("Unexpected error starting child process. Process.Start returned null.");
            process.WaitForExit();

            return process.ExitCode == 0;
        }
    }

    /// <inheritdoc cref="IPackageUpdateIO.PreviewUpdatePackageReferenceAsync(DependencyGraphSpec, ILogger, Action{IReadOnlyList{PackageDowngrade}}?, CancellationToken)"/>
    public async Task<IPackageUpdateIO.RestoreResult> PreviewUpdatePackageReferenceAsync(
        DependencyGraphSpec dgSpec,
        ILogger logger,
        Action<IReadOnlyList<PackageDowngrade>>? downgradesFound,
        CancellationToken cancellationToken)
    {
        var providerCache = new RestoreCommandProvidersCache();

        // Restore outputs a lot of messages at normal verbosity, which update doesn't want.
        var restoreLogger = new RemappedLevelLogger(
            logger,
            new RemappedLevelLogger.Mapping
            {
                Information = LogLevel.Verbose,
                Minimal = LogLevel.Verbose,
            });

        // Pre-loaded request provider containing the graph file
        var providers = new List<IPreLoadedRestoreRequestProvider>
            {
                new DependencyGraphSpecRequestProvider(providerCache, dgSpec)
            };


        var restoreContext = new RestoreArgs()
        {
            CacheContext = _sourceCacheContext,
            Log = restoreLogger,
            MachineWideSettings = new XPlatMachineWideSetting(),
            PreLoadedRequestProviders = providers
            // Sources : No need to pass it, because SourceRepositories contains the already built SourceRepository objects
        };

        IReadOnlyList<RestoreSummaryRequest> restoreRequests = await RestoreRunner.GetRequests(restoreContext);

        // The requests are run one at a time, as many concurrently as restore runs them, so that the downgrades of each project
        // are reported as soon as its restore completes. The log of these arguments only receives the number of concurrent
        // restores, which doesn't apply to a single request; the restore of each request logs to the log of the request.
        var singleRequestArgs = new RestoreArgs { Log = NullLogger.Instance };
        int maxConcurrentRestores = Environment.ProcessorCount;
        var runningRestores = new List<Task<IReadOnlyList<RestoreResultPair>>>(maxConcurrentRestores);
        var restoreResultPairs = new List<RestoreResultPair>(restoreRequests.Count);

        foreach (RestoreSummaryRequest restoreRequest in restoreRequests)
        {
            if (runningRestores.Count == maxConcurrentRestores)
            {
                await CompleteRestoreAsync();
            }

            runningRestores.Add(RestoreRunner.RunWithoutCommitAsync([restoreRequest], singleRequestArgs, cancellationToken));
        }

        while (runningRestores.Count > 0)
        {
            await CompleteRestoreAsync();
        }

        return new RestoreResult
        {
            RestoreResultPairs = restoreResultPairs
        };

        async Task CompleteRestoreAsync()
        {
            Task<IReadOnlyList<RestoreResultPair>> completedRestore = await Task.WhenAny(runningRestores);
            runningRestores.Remove(completedRestore);

            foreach (RestoreResultPair restoreResultPair in await completedRestore)
            {
                restoreResultPairs.Add(restoreResultPair);

                if (downgradesFound is not null)
                {
                    List<PackageDowngrade> downgrades = RestoreResult.GetDowngrades([restoreResultPair]);
                    if (downgrades.Count > 0)
                    {
                        downgradesFound(downgrades);
                    }
                }
            }
        }
    }

    /// <inheritdoc cref="IPackageUpdateIO.CommitAsync(IPackageUpdateIO.RestoreResult, CancellationToken)"/>
    public async Task CommitAsync(IPackageUpdateIO.RestoreResult restorePreviewResult, CancellationToken none)
    {
        var restoreResult = (RestoreResult)restorePreviewResult;

        // Each result writes the outputs of its own project, so the results are committed concurrently, as restore does.
        await Parallel.ForEachAsync(
            restoreResult.RestoreResultPairs,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            async (restoreResultPair, _) => await RestoreRunner.CommitAsync(restoreResultPair, CancellationToken.None));
    }

    /// <inheritdoc cref="IPackageUpdateIO.StartPreparingUpdates(string, IEnumerable{string})"/>
    public void StartPreparingUpdates(string projectPath, IEnumerable<string> targetFrameworkAliases)
        => _msbuildUtility.StartEvaluatingForUpdates(projectPath, targetFrameworkAliases);

    /// <inheritdoc cref="IPackageUpdateIO.UpdatePackages(IReadOnlyList{ValueTuple{PackageSpec, IReadOnlyList{PackageUpdateResult}}}, IPackageUpdateIO.RestoreResult, ILogger)"/>
    public void UpdatePackages(IReadOnlyList<(PackageSpec UpdatedPackageSpec, IReadOnlyList<PackageUpdateResult> Packages)> projects, IPackageUpdateIO.RestoreResult restorePreviewResult, ILogger logger)
    {
        var projectUpdates = new List<(string ProjectPath, IReadOnlyList<PackageVersionUpdate> Updates)>(projects.Count);

        foreach (var (updatedPackageSpec, packages) in projects)
        {
            List<PackageVersionUpdate> updates = GetPackageVersionUpdates(updatedPackageSpec, restorePreviewResult, packages, logger);
            if (updates.Count > 0)
            {
                projectUpdates.Add((updatedPackageSpec.FilePath, updates));
            }
        }

        if (projectUpdates.Count > 0)
        {
            _msbuildUtility.UpdatePackageVersions(projectUpdates);
        }
    }

    private static List<PackageVersionUpdate> GetPackageVersionUpdates(PackageSpec updatedPackageSpec, IPackageUpdateIO.RestoreResult restorePreviewResult, IReadOnlyList<PackageUpdateResult> packages, ILogger logger)
    {
        var updates = new List<PackageVersionUpdate>(packages.Count);
        RestoreResultPair? restoreResultPair = null;

        foreach (PackageUpdateResult package in packages)
        {
            PackageToUpdate packageToUpdate = package.Package;
            List<string> packageTfmAliases = package.TargetFrameworkAliases;

            if (package.TransitivePin)
            {
                updates.Add(new CentralPackageVersionUpdate(packageToUpdate.Id, packageToUpdate.NewVersion, packageTfmAliases));
                continue;
            }

            PackageDependency packageDependency = new PackageDependency(packageToUpdate.Id, packageToUpdate.NewVersion);

            restoreResultPair ??= ((RestoreResult)restorePreviewResult).RestoreResultPairs.Single(pair =>
                string.Equals(pair.SummaryRequest.Request.Project.FilePath, updatedPackageSpec.FilePath, StringComparison.OrdinalIgnoreCase));

            if (!AddPackageReferenceCommandRunner.TryFindResolvedVersion(packageTfmAliases,
                packageDependency.Id,
                restoreResultPair.Result,
                logger,
                out NuGetVersion resolvedVersion))
            {
                continue;
            }

            // Generate the LibraryDependency using the same logic as AddPackageReferenceCommandRunner
            var libraryDependency = AddPackageReferenceCommandRunner.GenerateLibraryDependency(
                updatedPackageSpec,
                customPackagesPath: null,
                packageDependency,
                resolvedVersion);

            bool isAllFrameworks = packageTfmAliases.Count == updatedPackageSpec.TargetFrameworks.Count;
            updates.Add(new PackageReferenceVersionUpdate(libraryDependency, packageTfmAliases, isAllFrameworks));
        }

        return updates;
    }

    /// <inheritdoc cref="IPackageUpdateIO.GetLatestVersionAsync(string, bool, IReadOnlyList{string}?, ILogger, CancellationToken)"/>
    public async Task<PackageVersionLookupResult> GetLatestVersionAsync(
        string packageId,
        bool includePrerelease,
        IReadOnlyList<string>? allowedSources,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var sources = GetSourcesForPackage(packageId, allowedSources);
        var lookups = new Task<PackageVersionLookupResult>[sources.Count];
        DateTimeOffset utcNow = _utcNow();
        bool isCooldownExempt = _minPublishAgeExceptions.FindException(packageId) is not null;
        for (int source = 0; source < sources.Count; source++)
        {
            SourceRepository sourceRepository = sources[source];
            // If package source is a local folder feed, it might not actually be async
            lookups[source] = Task.Run(() => FindHighestPackageVersionAsync(
                sourceRepository,
                packageId,
                includePrerelease,
                isCooldownExempt,
                utcNow,
                logger,
                cancellationToken));
        }

        await Task.WhenAll(lookups);

        NuGetVersion? highestVersion = null;
        NuGetVersion? highestVersionInCooldown = null;
        foreach (var task in lookups)
        {
            if (task.Result.Version is not null &&
                (highestVersion is null || task.Result.Version > highestVersion))
            {
                highestVersion = task.Result.Version;
            }

            if (task.Result.VersionInCooldown is not null &&
                (highestVersionInCooldown is null || task.Result.VersionInCooldown > highestVersionInCooldown))
            {
                highestVersionInCooldown = task.Result.VersionInCooldown;
            }
        }

        if (highestVersion is not null && highestVersionInCooldown <= highestVersion)
        {
            highestVersionInCooldown = null;
        }

        return new PackageVersionLookupResult(highestVersion, highestVersionInCooldown);
    }

    /// <inheritdoc cref="IPackageUpdateIO.GetKnownVulnerabilitiesAsync(ILogger, CancellationToken)"/>
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>> GetKnownVulnerabilitiesAsync(ILogger logger, CancellationToken cancellationToken)
    {
        IReadOnlyList<PackageSource>? auditSources = _sourceProvider.LoadAuditSources()?.Where(s => s.IsEnabled).ToList();
        if (auditSources is null || auditSources.Count == 0)
        {
            auditSources = _enabledSources;
        }

        var tasks = new List<Task<GetVulnerabilityInfoResult?>>(auditSources.Count);
        foreach (var auditSource in auditSources)
        {
            tasks.Add(Task.Run(async () =>
            {
                var sourceRepository = Repository.Factory.GetCoreV3(auditSource.Source);
                var vulnerabilityResource = await sourceRepository.GetResourceAsync<IVulnerabilityInfoResource>(cancellationToken);
                if (vulnerabilityResource is not null)
                {
                    var vulnerabilities = await vulnerabilityResource.GetVulnerabilityInfoAsync(_sourceCacheContext, logger, cancellationToken);
                    return vulnerabilities;
                }
                return null;
            }, cancellationToken));
        }

        List<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>> allVulnerabilities = new();
        foreach (var task in tasks)
        {
            var result = await task;
            if (result is not null)
            {
                if (result.KnownVulnerabilities?.Count > 0)
                {
                    foreach (var vulnDict in result.KnownVulnerabilities)
                    {
                        allVulnerabilities.Add(vulnDict);
                    }
                }
            }
        }

        return allVulnerabilities;
    }

    /// <inheritdoc cref="IPackageUpdateIO.GetNonVulnerableAsync(string, IReadOnlyList{string}?, NuGetVersion, ILogger, IReadOnlyList{IReadOnlyDictionary{string, IReadOnlyList{PackageVulnerabilityInfo}}}, CancellationToken)"/>
    public Task<PackageVersionLookupResult> GetNonVulnerableAsync(
        string packageId,
        IReadOnlyList<string>? allowedSources,
        NuGetVersion minVersion,
        ILogger logger,
        IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>> knownVulnerabilities,
        CancellationToken cancellationToken)
    {
        return GetLowestVersionAsync(packageId, minVersion, includePrerelease: false, allowedSources, knownVulnerabilities, logger, cancellationToken);
    }

    /// <inheritdoc cref="IPackageUpdateIO.GetLowestVersionAsync(string, NuGetVersion, bool, IReadOnlyList{string}?, IReadOnlyList{IReadOnlyDictionary{string, IReadOnlyList{PackageVulnerabilityInfo}}}?, ILogger, CancellationToken)"/>
    public async Task<PackageVersionLookupResult> GetLowestVersionAsync(
        string packageId,
        NuGetVersion minVersion,
        bool includePrerelease,
        IReadOnlyList<string>? allowedSources,
        IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>? knownVulnerabilities,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var sources = GetSourcesForPackage(packageId, allowedSources);
        var lookups = new Task<PackageVersionLookupResult>[sources.Count];
        DateTimeOffset utcNow = _utcNow();
        bool isCooldownExempt = _minPublishAgeExceptions.FindException(packageId) is not null;
        for (int source = 0; source < sources.Count; source++)
        {
            SourceRepository sourceRepository = sources[source];
            // If package source is a local folder feed, it might not actually be async
            lookups[source] = Task.Run(() => FindLowestPackageVersionAsync(
                sourceRepository,
                packageId,
                minVersion,
                includePrerelease,
                isCooldownExempt,
                utcNow,
                knownVulnerabilities,
                logger,
                cancellationToken));
        }

        await Task.WhenAll(lookups);

        NuGetVersion? lowestVersion = null;
        NuGetVersion? lowestVersionInCooldown = null;
        foreach (var task in lookups)
        {
            if (task.Result.Version is not null &&
                (lowestVersion is null || task.Result.Version < lowestVersion))
            {
                lowestVersion = task.Result.Version;
            }

            if (task.Result.VersionInCooldown is not null &&
                (lowestVersionInCooldown is null || task.Result.VersionInCooldown < lowestVersionInCooldown))
            {
                lowestVersionInCooldown = task.Result.VersionInCooldown;
            }
        }

        if (lowestVersion is not null && lowestVersionInCooldown >= lowestVersion)
        {
            lowestVersionInCooldown = null;
        }

        return new PackageVersionLookupResult(lowestVersion, lowestVersionInCooldown);
    }

    public PackageSourceMapping GetPackageSourceMapping()
    {
        return PackageSourceMapping.GetPackageSourceMapping(_settings);
    }

    private List<SourceRepository> GetSourcesForPackage(string packageId, IReadOnlyList<string>? allowedSources)
    {
        IReadOnlyList<PackageSource> packageSources;

        // Apply package source mapping if enabled
        if (allowedSources is not null)
        {
            if (allowedSources.Count == 0)
            {
                throw new ArgumentException("The allowedSources list must contain at least one source if specified.", nameof(allowedSources));
            }

            List<PackageSource> sourceMappedSources = new List<PackageSource>(allowedSources.Count);
            sourceMappedSources.AddRange(_enabledSources.Where(ps => allowedSources.Contains(ps.Name, StringComparer.OrdinalIgnoreCase)));
            packageSources = sourceMappedSources;
        }
        else
        {
            packageSources = _enabledSources;
        }

        var sources = new List<SourceRepository>(packageSources.Count);
        for (int i = 0; i < packageSources.Count; i++)
        {
            SourceRepository sourceRepository = _cachingSourceProvider.CreateRepository(packageSources[i]);
            sources.Add(sourceRepository);
        }
        return sources;
    }

    private async Task<PackageVersionLookupResult> FindLowestPackageVersionAsync(
        SourceRepository source,
        string packageId,
        NuGetVersion minVersion,
        bool includePrerelease,
        bool isCooldownExempt,
        DateTimeOffset utcNow,
        IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<PackageVulnerabilityInfo>>>? knownVulnerabilities,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var packageMetadataResource = await source.GetResourceAsync<PackageMetadataResource>(cancellationToken);
        if (packageMetadataResource is null)
        {
            return default;
        }

        var packageDetails = await packageMetadataResource.GetMetadataAsync(
            packageId,
            includePrerelease: includePrerelease,
            includeUnlisted: false,
            _sourceCacheContext,
            logger,
            cancellationToken);

        if (packageDetails is null || !packageDetails.Any())
        {
            return default;
        }

        NuGetVersion? lowestVersion = null;
        NuGetVersion? lowestVersionInCooldown = null;
        foreach ((IPackageSearchMetadata package, bool isEligible) in GetPackageVersionsWithCooldownStatus(
            packageDetails,
            source.PackageSource,
            packageId,
            isCooldownExempt,
            utcNow))
        {
            PackageIdentity identity = package.Identity;
            if (identity.Version < minVersion || PackageHasKnownVulnerability(identity))
            {
                continue;
            }

            if (isEligible)
            {
                if (lowestVersion is null || identity.Version < lowestVersion)
                {
                    lowestVersion = identity.Version;
                }
            }
            else if (lowestVersionInCooldown is null || identity.Version < lowestVersionInCooldown)
            {
                lowestVersionInCooldown = identity.Version;
            }
        }

        return new PackageVersionLookupResult(lowestVersion, lowestVersionInCooldown);

        bool PackageHasKnownVulnerability(PackageIdentity package)
        {
            if (knownVulnerabilities is null)
            {
                return false;
            }

            foreach (var sourceVulnerabilities in knownVulnerabilities)
            {
                if (sourceVulnerabilities.TryGetValue(packageId, out var vulnerabilities))
                {
                    foreach (var vulnerability in vulnerabilities)
                    {
                        if (vulnerability.Versions.Satisfies(package.Version))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }
    }

    private async Task<PackageVersionLookupResult> FindHighestPackageVersionAsync(
        SourceRepository source,
        string packageId,
        bool includePrerelease,
        bool isCooldownExempt,
        DateTimeOffset utcNow,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var packageMetadataResource = await source.GetResourceAsync<PackageMetadataResource>(cancellationToken);
        if (packageMetadataResource is null)
        {
            return default;
        }

        var packageDetails = await packageMetadataResource.GetMetadataAsync(
            packageId,
            includePrerelease: includePrerelease,
            includeUnlisted: false,
            _sourceCacheContext,
            logger,
            cancellationToken);

        if (packageDetails is null || !packageDetails.Any())
        {
            return default;
        }

        NuGetVersion? highestVersion = null;
        NuGetVersion? highestVersionInCooldown = null;
        foreach ((IPackageSearchMetadata package, bool isEligible) in GetPackageVersionsWithCooldownStatus(
            packageDetails,
            source.PackageSource,
            packageId,
            isCooldownExempt,
            utcNow))
        {
            NuGetVersion version = package.Identity.Version;
            if (isEligible)
            {
                if (highestVersion is null || version > highestVersion)
                {
                    highestVersion = version;
                }
            }
            else if (highestVersionInCooldown is null || version > highestVersionInCooldown)
            {
                highestVersionInCooldown = version;
            }
        }

        return new PackageVersionLookupResult(highestVersion, highestVersionInCooldown);
    }

    internal static IEnumerable<(IPackageSearchMetadata Package, bool IsEligible)> GetPackageVersionsWithCooldownStatus(
        IEnumerable<IPackageSearchMetadata> packageDetails,
        PackageSource packageSource,
        string packageId,
        bool isCooldownExempt,
        DateTimeOffset utcNow)
    {
        TimeSpan minPublishAge = isCooldownExempt ? TimeSpan.Zero : packageSource.MinPublishAge;
        if (minPublishAge == TimeSpan.Zero)
        {
            foreach (IPackageSearchMetadata package in packageDetails)
            {
                yield return (package, true);
            }

            yield break;
        }

        DateTimeOffset cutoff = utcNow - minPublishAge;
        foreach (IPackageSearchMetadata package in packageDetails)
        {
            if (package.Published is null)
            {
                throw new PackageUpdateException(Messages.Error_PackagePublishDateMissing(
                    packageSource.Name,
                    packageId,
                    package.Identity.Version.ToNormalizedString()));
            }

            yield return (package, package.Published <= cutoff);
        }
    }

    /// <inheritdoc cref="IPackageUpdateIO.GetProjectAssetsFileAsync(DependencyGraphSpec, string, ILogger, CancellationToken)"/>
    public async Task<LockFile> GetProjectAssetsFileAsync(
        DependencyGraphSpec dgSpec,
        string projectPath,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var previewRestoreResult = (RestoreResult)await PreviewUpdatePackageReferenceAsync(dgSpec, NullLogger.Instance, downgradesFound: null, cancellationToken);
        if (!previewRestoreResult.Success)
        {
            logger.LogError("Restore failed");
            throw new NotSupportedException();
        }

        var restoreResultPair = previewRestoreResult.RestoreResultPairs.Single(pair =>
            string.Equals(pair.SummaryRequest.Request.Project.FilePath, projectPath, StringComparison.OrdinalIgnoreCase));
        LockFile? assetsFile = restoreResultPair.Result.LockFile;
        if (assetsFile is null)
        {
            var packageSpec = dgSpec.GetProjectSpec(projectPath);
            var assetsFilePath = Path.Combine(packageSpec.RestoreMetadata.OutputPath, LockFileFormat.AssetsFileName);
            assetsFile = new LockFileFormat().Read(assetsFilePath);
        }

        return assetsFile;
    }

    internal class RestoreResult : IPackageUpdateIO.RestoreResult
    {
        private IReadOnlyList<PackageDowngrade>? _downgrades;

        internal required IReadOnlyList<RestoreResultPair> RestoreResultPairs { get; init; }

        public override bool Success => RestoreResultPairs.All(pair => pair.Result.Success);

        public override IReadOnlyList<PackageDowngrade> Downgrades => _downgrades ??= GetDowngrades(RestoreResultPairs);

        /// <summary>Gets the downgrades in the results of restores, with the highest version required for each package,
        /// project, and target framework.</summary>
        /// <param name="restoreResultPairs">The results of the restores.</param>
        /// <returns>The downgrades.</returns>
        internal static List<PackageDowngrade> GetDowngrades(IEnumerable<RestoreResultPair> restoreResultPairs)
        {
            var downgrades = new Dictionary<(string ProjectPath, string TargetFrameworkAlias, string PackageId), NuGetVersion>(
                ProjectTargetFrameworkPackageComparer.Instance);

            foreach (RestoreResultPair pair in restoreResultPairs)
            {
                PackageSpec project = pair.SummaryRequest.Request.Project;

                // Downgrades whose warnings are suppressed, for example with NoWarn, don't have log messages and aren't reported.
                List<IAssetsLogMessage> downgradeMessages = pair.Result.LogMessages
                    .Where(message => (message.Code == NuGetLogCode.NU1605 || message.Code == NuGetLogCode.NU1109) && message.LibraryId is not null)
                    .ToList();
                if (downgradeMessages.Count == 0)
                {
                    continue;
                }

                foreach (RestoreTargetGraph graph in pair.Result.RestoreGraphs)
                {
                    if (graph.AnalyzeResult.Downgrades.Count == 0)
                    {
                        continue;
                    }

                    string? targetFrameworkAlias = graph.TargetAlias ?? AddPackageReferenceCommandRunner.GetAliasForFramework(project, graph.Framework);
                    if (targetFrameworkAlias is null)
                    {
                        continue;
                    }

                    // Restore doesn't report downgrades of dependencies that resolve to projects.
                    var nonPackageIds = new HashSet<string>(
                        graph.Flattened.Where(item => item.Key.Type != LibraryModel.LibraryType.Package).Select(item => item.Key.Name),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var downgrade in graph.AnalyzeResult.Downgrades)
                    {
                        string packageId = downgrade.DowngradedFrom.Key.Name;
                        NuGetVersion? requiredVersion = downgrade.DowngradedFrom.Key.VersionRange?.MinVersion;
                        if (requiredVersion is null
                            || nonPackageIds.Contains(packageId)
                            || !downgradeMessages.Any(message => IsMessageForGraph(message, packageId, graph.TargetGraphName)))
                        {
                            continue;
                        }

                        var key = (project.FilePath, targetFrameworkAlias, packageId);
                        if (!downgrades.TryGetValue(key, out NuGetVersion? existingVersion) || requiredVersion > existingVersion)
                        {
                            downgrades[key] = requiredVersion;
                        }
                    }
                }
            }

            return downgrades
                .Select(downgrade => new PackageDowngrade(downgrade.Key.ProjectPath, downgrade.Key.TargetFrameworkAlias, downgrade.Key.PackageId, downgrade.Value))
                .ToList();

            static bool IsMessageForGraph(IAssetsLogMessage message, string packageId, string targetGraphName)
                => string.Equals(message.LibraryId, packageId, StringComparison.OrdinalIgnoreCase)
                    && (message.TargetGraphs is null
                        || message.TargetGraphs.Count == 0
                        || message.TargetGraphs.Contains(targetGraphName, StringComparer.OrdinalIgnoreCase));
        }

        private sealed class ProjectTargetFrameworkPackageComparer : IEqualityComparer<(string ProjectPath, string TargetFrameworkAlias, string PackageId)>
        {
            public static readonly ProjectTargetFrameworkPackageComparer Instance = new();

            public bool Equals((string ProjectPath, string TargetFrameworkAlias, string PackageId) x, (string ProjectPath, string TargetFrameworkAlias, string PackageId) y)
                => StringComparer.OrdinalIgnoreCase.Equals(x.ProjectPath, y.ProjectPath)
                    && StringComparer.OrdinalIgnoreCase.Equals(x.TargetFrameworkAlias, y.TargetFrameworkAlias)
                    && StringComparer.OrdinalIgnoreCase.Equals(x.PackageId, y.PackageId);

            public int GetHashCode((string ProjectPath, string TargetFrameworkAlias, string PackageId) obj)
                => HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ProjectPath),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TargetFrameworkAlias),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PackageId));
        }
    }
}
