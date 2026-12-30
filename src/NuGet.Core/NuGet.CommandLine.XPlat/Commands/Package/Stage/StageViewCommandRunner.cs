// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Credentials;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageViewCommandRunner(
        ISettings settings,
        ISourceRepositoryProvider sourceRepositoryProvider,
        IEnvironmentVariableReader environmentVariableReader)
    {
        private const string ApiKeyEnvironmentVariableName = "NUGET_API_KEY";

        internal static StageViewCommandRunner Create(StageCommonArgs args, ILogger logger)
        {
            ISettings settings;
            try
            {
                settings = XPlatUtility.ProcessConfigFile(args.ConfigFile);
            }
            catch (Exception ex) when (ex is NuGetConfigurationException
                                       || (ex is InvalidOperationException && !string.IsNullOrEmpty(args.ConfigFile)))
            {
                throw new FatalProtocolException(ex.Message);
            }

            DefaultCredentialServiceUtility.SetupDefaultCredentialService(logger, !args.Interactive);
            var repositories = new SourceRepositoryProvider(
                new PackageSourceProvider(settings),
                Repository.Provider.GetCoreV3());
            return new StageViewCommandRunner(settings, repositories, EnvironmentVariableWrapper.Instance);
        }

        internal async Task<int> RunAsync(
            PackageIdentity identity,
            StageCommonArgs args,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            (PackageStagingResourceV3 resource, string? apiKey) = await ConnectAsync(
                args.Source,
                args.ApiKey,
                cancellationToken);

            PackageStagingArtifact? package = await resource.GetPackageStatusAsync(
                identity.Id,
                identity.Version,
                apiKey,
                logger,
                cancellationToken);

            PackageStagingArtifact? symbols = await resource.GetSymbolsStatusAsync(
                identity.Id,
                identity.Version,
                apiKey,
                logger,
                cancellationToken);

            if (package is null && symbols is null)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageArtifactCommand_NotFound,
                    identity.Id,
                    identity.Version.ToNormalizedString()));
            }

            WriteArtifact(logger, package, identity, Strings.StageArtifactCommand_PackageNotFound);
            WriteArtifact(logger, symbols, identity, Strings.StageArtifactCommand_SymbolsNotFound);
            return ExitCodes.Success;
        }

        internal async Task<(PackageStagingResourceV3 Resource, string? ApiKey)> ConnectAsync(
            string? source,
            string? apiKey,
            CancellationToken cancellationToken)
        {
            IPackageSourceProvider sourceProvider = sourceRepositoryProvider.PackageSourceProvider;
            source ??= sourceProvider.DefaultPushSource;
            if (string.IsNullOrEmpty(source))
            {
                throw new ArgumentException(Strings.StagePushCommand_Error_MissingSource);
            }

            PackageSource? packageSource = ResolveSource(sourceProvider, source);
            Uri? sourceUri = packageSource?.TrySourceAsUri;
            if (packageSource is null || !packageSource.IsHttp || sourceUri is null)
            {
                throw new ArgumentException(Strings.StageCommand_InvalidSource);
            }

            string displaySource = sourceUri.GetComponents(
                UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped);
            if (!packageSource.IsHttps)
            {
                throw new ArgumentException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageCommand_RequiresHttps,
                    "stage view",
                    displaySource));
            }

            PackageStagingResourceV3? resource;
            try
            {
                SourceRepository sourceRepository = sourceRepositoryProvider.CreateRepository(packageSource);
                resource = await sourceRepository.GetResourceAsync<PackageStagingResourceV3>(cancellationToken);
            }
            catch (FatalProtocolException)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StageCommand_ServiceIndexUnavailable,
                    displaySource));
            }

            if (resource is null)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.StagePushCommand_Error_ResourceNotFound,
                    displaySource));
            }

            apiKey ??= environmentVariableReader.GetEnvironmentVariable(ApiKeyEnvironmentVariableName);
            apiKey ??= SettingsUtility.GetApiKey(settings, resource.SourceUri.AbsoluteUri, packageSource.Source);
            return (resource, apiKey);
        }

        private static PackageSource? ResolveSource(IPackageSourceProvider sourceProvider, string source)
        {
            IEnumerable<PackageSource> enabledSources = sourceProvider.LoadPackageSources().Where(candidate => candidate.IsEnabled);
            if (Uri.TryCreate(source, UriKind.Absolute, out Uri? sourceUri) &&
                (sourceUri.Scheme == Uri.UriSchemeHttp || sourceUri.Scheme == Uri.UriSchemeHttps))
            {
                IEnumerable<PackageSource> equivalentSources = enabledSources.Where(candidate => string.Equals(
                    candidate.TrySourceAsUri?.AbsoluteUri, sourceUri.AbsoluteUri, StringComparison.Ordinal));
                return equivalentSources.FirstOrDefault(candidate => candidate.Source.Equals(source, StringComparison.Ordinal))
                    ?? equivalentSources.FirstOrDefault(candidate => candidate.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
                    ?? equivalentSources.FirstOrDefault()
                    ?? new PackageSource(source);
            }

            return enabledSources.FirstOrDefault(candidate => candidate.Name.Equals(source, StringComparison.OrdinalIgnoreCase));
        }

        private static void WriteArtifact(ILogger logger, PackageStagingArtifact? artifact, PackageIdentity identity, string notFound)
        {
            if (artifact is null)
            {
                Write(logger, notFound, identity.Id, identity.Version.ToNormalizedString());
                return;
            }

            Write(logger, Strings.StageOutput_Artifact, artifact.Id, artifact.Version, artifact.Kind);
            Write(logger, Strings.StageOutput_Status, artifact.Status);
            if (artifact.Group is null)
            {
                Write(logger, Strings.StageOutput_Ungrouped);
            }
            else if (string.IsNullOrEmpty(artifact.Group.Name))
            {
                Write(logger, Strings.StageOutput_GroupId, artifact.Group.Id);
            }
            else
            {
                Write(logger, Strings.StageOutput_GroupNameAndId, artifact.Group.Name, artifact.Group.Id);
            }

            Write(logger, Strings.StageOutput_CanPromote, YesOrNo(artifact.CanPromote));
            WriteOptional(logger, Strings.StageOutput_Owner, artifact.Owner);
            WriteOptional(logger, Strings.StageOutput_Uploaded, artifact.Uploaded);
            WriteOptional(logger, Strings.StageOutput_Expires, artifact.Expires);
            if (artifact.Listed is bool listed)
            {
                Write(logger, Strings.StageOutput_Listed, YesOrNo(listed));
            }
            if (artifact.Blockers is { } blockers)
            {
                foreach (PackageStagingPromotionBlocker blocker in blockers)
                {
                    Write(logger, Strings.StageOutput_Blocker, blocker.Code, blocker.Message);
                }
            }
            WriteOptional(logger, Strings.StageOutput_ManagementUrl, artifact.ManagementUrl);
        }

        private static void WriteOptional(ILogger logger, string format, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                Write(logger, format, value);
            }
        }

        private static string YesOrNo(bool value) => value ? Strings.StageOutput_Yes : Strings.StageOutput_No;

        private static void Write(ILogger logger, string format, params object?[] values)
        {
            logger.LogMinimal(string.Format(CultureInfo.CurrentCulture, format, values));
        }
    }
}
