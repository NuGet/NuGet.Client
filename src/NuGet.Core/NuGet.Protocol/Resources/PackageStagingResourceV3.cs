// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Common;
using NuGet.Protocol.Core.Types;
using NuGet.Protocol.Utility;
using NuGet.Versioning;

namespace NuGet.Protocol
{
    /// <summary>
    /// Provides operations for uploading and managing artifacts in a V3 package staging service.
    /// </summary>
    public sealed class PackageStagingResourceV3 : INuGetResource
    {
        private const string PackageRoute = "package";
        private const string SymbolsRoute = "symbols";
        private const string GroupsRoute = "groups";
        private const string ArtifactStatusPathFormat = "{0}/{1}/{2}/status";

        private static readonly TimeSpan ManagementRequestTimeout = TimeSpan.FromMinutes(5);
        private static readonly JsonContext StagingJsonContext = new JsonContext(
            new JsonSerializerOptions(JsonContext.Default.Options)
            {
                PropertyNameCaseInsensitive = false,
                RespectRequiredConstructorParameters = true,
            });

        private readonly Uri _endpoint;
        private readonly HttpSource _httpSource;

        internal PackageStagingResourceV3(Uri endpoint, HttpSource httpSource)
        {
            _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _httpSource = httpSource ?? throw new ArgumentNullException(nameof(httpSource));
        }

        /// <summary>
        /// Gets the exact package staging endpoint advertised by the service index.
        /// </summary>
        public Uri SourceUri => _endpoint;

        /// <summary>
        /// Uploads a package to the staging service.
        /// </summary>
        public Task PushPackageAsync(
            string packagePath,
            string? apiKey,
            string? groupId,
            TimeSpan requestTimeout,
            bool allowInsecureConnections,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return PushAsync(
                packagePath: packagePath,
                apiKey: apiKey,
                groupId: groupId,
                requestTimeout: requestTimeout,
                route: PackageRoute,
                formFieldName: "package",
                allowInsecureConnections: allowInsecureConnections,
                logger: logger,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Uploads a symbol package to the staging service.
        /// </summary>
        public Task PushSymbolsAsync(
            string packagePath,
            string? apiKey,
            string? groupId,
            TimeSpan requestTimeout,
            bool allowInsecureConnections,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return PushAsync(
                packagePath: packagePath,
                apiKey: apiKey,
                groupId: groupId,
                requestTimeout: requestTimeout,
                route: SymbolsRoute,
                formFieldName: "symbols",
                allowInsecureConnections: allowInsecureConnections,
                logger: logger,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Gets the status of a staged package.
        /// </summary>
        public Task<PackageStagingArtifact?> GetPackageStatusAsync(
            string id,
            NuGetVersion version,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return GetStatusAsync(
                id: id,
                version: version,
                route: PackageRoute,
                apiKey: apiKey,
                logger: logger,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Gets the status of a staged symbols artifact.
        /// </summary>
        public Task<PackageStagingArtifact?> GetSymbolsStatusAsync(
            string id,
            NuGetVersion version,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return GetStatusAsync(
                id: id,
                version: version,
                route: SymbolsRoute,
                apiKey: apiKey,
                logger: logger,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Deletes a staged package.
        /// </summary>
        /// <returns><see langword="true"/> if deleted; <see langword="false"/> if not found.</returns>
        public Task<bool> DeletePackageAsync(
            string id,
            NuGetVersion version,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return DeleteAsync(id, version, PackageRoute, apiKey, logger, cancellationToken);
        }

        /// <summary>
        /// Deletes a staged symbols artifact.
        /// </summary>
        /// <returns><see langword="true"/> if deleted; <see langword="false"/> if not found.</returns>
        public Task<bool> DeleteSymbolsAsync(
            string id,
            NuGetVersion version,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return DeleteAsync(id, version, SymbolsRoute, apiKey, logger, cancellationToken);
        }

        /// <summary>
        /// Lists staged packages, including packages in groups.
        /// </summary>
        public Task<IReadOnlyList<PackageStagingArtifact>> GetPackagesAsync(
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return GetInventoryAsync(
                PackageRoute, StagingJsonContext.StagingArtifactPage, GetArtifactIdentity, apiKey, logger, cancellationToken);
        }

        /// <summary>
        /// Lists staged symbols, including symbols in groups.
        /// </summary>
        public Task<IReadOnlyList<PackageStagingArtifact>> GetSymbolsAsync(
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return GetInventoryAsync(
                SymbolsRoute, StagingJsonContext.StagingArtifactPage, GetArtifactIdentity, apiKey, logger, cancellationToken);
        }

        /// <summary>
        /// Lists staging groups without retrieving their members.
        /// </summary>
        public Task<IReadOnlyList<PackageStagingGroup>> GetGroupsAsync(
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            return GetInventoryAsync(
                GroupsRoute, StagingJsonContext.StagingGroupPage, static group => group.Id, apiKey, logger, cancellationToken);
        }

        /// <summary>
        /// Creates a staging group with an ID and display name.
        /// </summary>
        public async Task<PackageStagingGroup> CreateGroupAsync(
            string id,
            string name,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            ValidateGroupId(id);
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException(Strings.Argument_Cannot_Be_Null_Or_Empty, nameof(name));
            }

            cancellationToken.ThrowIfCancellationRequested();
            Uri requestUri = CreateRequestUri(GroupsRoute, requireHttps: true);
            string body = JsonSerializer.Serialize(
                new PackageStagingGroupCreateRequest(id, name), StagingJsonContext.PackageStagingGroupCreateRequest);
            var request = new HttpSourceRequest(() =>
            {
                HttpRequestMessage message = CreateRequest(HttpMethod.Post, requestUri, apiKey, logger);
                message.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return message;
            })
            {
                RequestTimeout = ManagementRequestTimeout,
                // An unconfirmed response does not mean the group was not created.
                MaxTries = 1,
            };

            PackageStagingGroup group = await _httpSource.ProcessResponseAsync(
                request,
                response => ReadManagementResponseAsync(
                    response, HttpStatusCode.Created, StagingJsonContext.PackageStagingGroup, cancellationToken),
                logger,
                cancellationToken);
            if (!string.Equals(group.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                throw new FatalProtocolException(Strings.Staging_InvalidResponse);
            }

            return group;
        }

        /// <summary>
        /// Gets the metadata and members of a staging group.
        /// </summary>
        /// <returns>The group and its members; <see langword="null"/> if the group was not found.</returns>
        public async Task<PackageStagingGroupDetails?> GetGroupAsync(
            string id,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            ValidateGroupId(id);
            string route = $"{GroupsRoute}/{Uri.EscapeDataString(id)}";
            bool? canPromote = null;
            string? created = null;
            var members = new PackageStagingPageAccumulator<PackageStagingArtifact>(GetArtifactIdentity);
            for (int page = 1; ; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackageStagingGroupDetailPage? result = await _httpSource.ProcessResponseAsync(
                    CreatePageRequest(route, page, apiKey, logger),
                    async response => page == 1 && response.StatusCode == HttpStatusCode.NotFound
                        ? null
                        : await ReadManagementResponseAsync(
                            response, HttpStatusCode.OK, StagingJsonContext.PackageStagingGroupDetailPage, cancellationToken),
                    logger,
                    cancellationToken);
                if (result is null)
                {
                    return null;
                }

                PackageStagingGroup group = result.Group;
                if (!string.Equals(group.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FatalProtocolException(Strings.Staging_InvalidResponse);
                }

                if (group.ItemCount != result.TotalCount
                    || (canPromote.HasValue && canPromote.Value != group.CanPromote)
                    || (created is not null && group.Created is not null
                        && !string.Equals(created, group.Created, StringComparison.Ordinal)))
                {
                    throw new FatalProtocolException(Strings.Staging_InconsistentPages);
                }

                canPromote ??= group.CanPromote;
                created ??= group.Created;
                if (!members.AddPageAndHasNext(result, page))
                {
                    return new PackageStagingGroupDetails(group, members.Items);
                }
            }
        }

        private static void ValidateGroupId(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id is "." or "..")
            {
                throw new ArgumentException(Strings.Staging_InvalidGroupId, nameof(id));
            }
        }

        private async Task<IReadOnlyList<T>> GetInventoryAsync<T>(
            string route,
            JsonTypeInfo<PackageStagingPage<T>> typeInfo,
            Func<T, string> getIdentity,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
            where T : class
        {
            var inventory = new PackageStagingPageAccumulator<T>(getIdentity);
            for (int page = 1; ; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackageStagingPage<T> result = await _httpSource.ProcessResponseAsync(
                    CreatePageRequest(route, page, apiKey, logger),
                    response => ReadManagementResponseAsync(response, HttpStatusCode.OK, typeInfo, cancellationToken),
                    logger,
                    cancellationToken);

                if (!inventory.AddPageAndHasNext(result, page))
                {
                    return inventory.Items;
                }
            }
        }

        private HttpSourceRequest CreatePageRequest(string route, int page, string? apiKey, ILogger logger)
        {
            var builder = new UriBuilder(CreateRequestUri(route, requireHttps: true));
            string query = builder.Query.TrimStart('?');
            var parameters = query.Split('&').Where(parameter =>
            {
                int separator = parameter.IndexOf('=');
                string key = separator < 0 ? parameter : parameter.Substring(0, separator);
                return parameter.Length != 0
                    && !string.Equals(Uri.UnescapeDataString(key), "page", StringComparison.OrdinalIgnoreCase);
            });
            builder.Query = string.Join("&", parameters.Append("page=" + page.ToString(CultureInfo.InvariantCulture)));
            Uri requestUri = builder.Uri;
            return new HttpSourceRequest(() => CreateRequest(HttpMethod.Get, requestUri, apiKey, logger))
            {
                RequestTimeout = ManagementRequestTimeout,
            };
        }

        private static string GetArtifactIdentity(PackageStagingArtifact artifact)
        {
            string version = NuGetVersion.TryParse(artifact.Version, out NuGetVersion? parsed)
                ? parsed.ToNormalizedString()
                : artifact.Version;
            return $"{artifact.Kind}/{artifact.Id}/{version}";
        }

        private async Task<bool> DeleteAsync(
            string id,
            NuGetVersion version,
            string route,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            PackageIdValidator.Validate(id);
            if (version is null)
            {
                throw new ArgumentNullException(nameof(version));
            }

            cancellationToken.ThrowIfCancellationRequested();
            string path = $"{route}/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(version.ToNormalizedString())}";
            Uri requestUri = CreateRequestUri(path, requireHttps: true);
            var request = new HttpSourceRequest(() => CreateRequest(HttpMethod.Delete, requestUri, apiKey, logger))
            {
                RequestTimeout = ManagementRequestTimeout,
                // A retry could delete content staged after an unconfirmed deletion.
                MaxTries = 1,
            };

            return await _httpSource.ProcessResponseAsync(
                request,
                response =>
                {
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return TaskResult.False;
                    }

                    EnsureManagementStatus(response, HttpStatusCode.NoContent);
                    return TaskResult.True;
                },
                logger,
                cancellationToken);
        }

        private async Task<PackageStagingArtifact?> GetStatusAsync(
            string id,
            NuGetVersion version,
            string route,
            string? apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException(Strings.Argument_Cannot_Be_Null_Or_Empty, nameof(id));
            }
            if (version is null)
            {
                throw new ArgumentNullException(nameof(version));
            }

            cancellationToken.ThrowIfCancellationRequested();
            string path = string.Format(
                CultureInfo.InvariantCulture,
                ArtifactStatusPathFormat,
                route,
                Uri.EscapeDataString(id),
                Uri.EscapeDataString(version.ToNormalizedString()));
            Uri requestUri = CreateRequestUri(path, requireHttps: true);

            var request = new HttpSourceRequest(
                () => CreateRequest(HttpMethod.Get, requestUri, apiKey, logger))
            {
                RequestTimeout = TimeSpan.FromMinutes(5),
            };

            return await _httpSource.ProcessResponseAsync(
                request,
                response => ReadArtifactResponseAsync(response, cancellationToken),
                logger,
                cancellationToken);
        }

        private async Task PushAsync(
            string packagePath,
            string? apiKey,
            string? groupId,
            TimeSpan requestTimeout,
            string route,
            string formFieldName,
            bool allowInsecureConnections,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            Uri requestUri = CreateRequestUri(
                route,
                requireHttps: false,
                allowInsecureConnections: allowInsecureConnections);

            var request = new HttpSourceRequest(
                () => CreateUploadRequest(requestUri, packagePath, apiKey, groupId, formFieldName, logger))
            {
                RequestTimeout = requestTimeout,
            };

            await _httpSource.ProcessResponseAsync(
                request,
                response =>
                {
                    response.EnsureSuccessStatusCode();

                    return TaskResult.Zero;
                },
                logger,
                cancellationToken);
        }

        private Uri CreateRequestUri(string route, bool requireHttps, bool allowInsecureConnections = false)
        {
            var builder = new UriBuilder(_endpoint)
            {
                Path = _endpoint.AbsolutePath.TrimEnd('/') + "/" + route,
            };
            Uri requestUri = builder.Uri;
            if (requireHttps && requestUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.Staging_RequiresHttps,
                    requestUri));
            }
            if (!allowInsecureConnections && requestUri.Scheme == Uri.UriSchemeHttp)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.Error_Insecure_HTTP,
                    _httpSource.PackageSource,
                    requestUri));
            }

            return requestUri;
        }

        private static HttpRequestMessage CreateRequest(
            HttpMethod method,
            Uri requestUri,
            string? apiKey,
            ILogger logger)
        {
            var request = HttpRequestMessageFactory.Create(
                method,
                requestUri,
                new HttpRequestMessageConfiguration(logger, promptOn403: string.IsNullOrEmpty(apiKey)));

            if (!string.IsNullOrEmpty(apiKey))
            {
                request.Headers.Add(ProtocolConstants.ApiKeyHeader, apiKey);
            }

            return request;
        }

        private static HttpRequestMessage CreateUploadRequest(
            Uri requestUri,
            string packagePath,
            string? apiKey,
            string? groupId,
            string formFieldName,
            ILogger logger)
        {
            HttpRequestMessage request = CreateRequest(HttpMethod.Put, requestUri, apiKey, logger);
            var content = new MultipartFormDataContent();
            var fileStream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var fileContent = new StreamContent(fileStream);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
            content.Add(fileContent, formFieldName, Path.GetFileName(packagePath));

            if (groupId is not null)
            {
                content.Add(new StringContent(groupId), "groupId");
            }

            request.Content = content;
            request.Headers.TransferEncodingChunked = true;

            return request;
        }

        private static async Task<PackageStagingArtifact?> ReadArtifactResponseAsync(
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            response.EnsureSuccessStatusCode();

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.Staging_UnexpectedStatus,
                    (int)response.StatusCode));
            }

            try
            {
                using Stream stream = await ReadResponseStreamAsync(response, cancellationToken);
                return await JsonSerializer.DeserializeAsync(
                    stream,
                    StagingJsonContext.PackageStagingArtifact,
                    cancellationToken)
                    ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new FatalProtocolException(Strings.Staging_InvalidResponse);
            }
        }

        private static async Task<T> ReadManagementResponseAsync<T>(
            HttpResponseMessage response,
            HttpStatusCode expectedStatusCode,
            JsonTypeInfo<T> typeInfo,
            CancellationToken cancellationToken)
            where T : class
        {
            EnsureManagementStatus(response, expectedStatusCode);
            try
            {
                using Stream stream = await ReadResponseStreamAsync(response, cancellationToken);
                return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken)
                    ?? throw new JsonException();
            }
            catch (JsonException)
            {
                throw new FatalProtocolException(Strings.Staging_InvalidResponse);
            }
        }

        private static void EnsureManagementStatus(HttpResponseMessage response, HttpStatusCode expectedStatusCode)
        {
            if (response.StatusCode != expectedStatusCode)
            {
                throw new FatalProtocolException(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.Staging_ExpectedStatus,
                    (int)response.StatusCode,
                    (int)expectedStatusCode));
            }
        }

        private static Task<Stream> ReadResponseStreamAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.Content is null)
            {
                throw new JsonException();
            }
#if NETFRAMEWORK
            return response.Content.ReadAsStreamAsync();
#else
            return response.Content.ReadAsStreamAsync(cancellationToken);
#endif
        }
    }
}
