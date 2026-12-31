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
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;

namespace NuGet.CommandLine.XPlat.Commands.Package.Stage
{
    internal sealed class StageSource(
        ISettings settings,
        ISourceRepositoryProvider sourceRepositoryProvider,
        IEnvironmentVariableReader environmentVariableReader,
        string commandName)
    {
        private const string ApiKeyEnvironmentVariableName = "NUGET_API_KEY";

        internal static StageSource Create(
            StageCommonArgs args,
            ILogger logger,
            string commandName)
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
            return new StageSource(settings, repositories, EnvironmentVariableWrapper.Instance, commandName);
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
                    commandName,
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
    }
}
