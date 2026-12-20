// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#if !IS_CORECLR
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace NuGet.Protocol
{
    /// <summary>
    /// Follows redirects for the desktop HTTP handler pipeline. HttpClientHandler strips
    /// Authorization on redirects, but it forwards custom headers, including NuGet's STS token.
    /// Following redirects here lets NuGet remove authentication headers before they are sent to
    /// a different origin.
    /// </summary>
    internal sealed class HttpSourceRedirectHandler : DelegatingHandler
    {
        internal const int MaxAutomaticRedirections = 50;

        private static readonly string[] SensitiveHeaders =
        {
            "Authorization",
            "Proxy-Authorization",
            StsAuthenticationHandler.STSTokenHeader,
            ProtocolConstants.ApiKeyHeader,
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var currentUri = request.RequestUri ?? throw new ArgumentException("request.RequestUri must not be null", nameof(request));
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var redirectCount = 0;

            while (IsRedirect(response.StatusCode) && redirectCount < MaxAutomaticRedirections)
            {
                var location = response.Headers.Location;
                if (location == null)
                {
                    break;
                }

                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                {
                    break;
                }

                var method = request.Method;
                var removeContent = false;
                if (response.StatusCode == HttpStatusCode.SeeOther ||
                    ((response.StatusCode == HttpStatusCode.MovedPermanently || response.StatusCode == HttpStatusCode.Found) &&
                     method == HttpMethod.Post))
                {
                    method = HttpMethod.Get;
                    removeContent = true;
                }

                var nextRequest = request.Clone();
                nextRequest.Method = method;
                nextRequest.RequestUri = nextUri;
                if (removeContent)
                {
                    nextRequest.Content = null;
                }

                if (Uri.Compare(
                    currentUri,
                    nextUri,
                    UriComponents.SchemeAndServer,
                    UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase) != 0)
                {
                    foreach (var headerName in SensitiveHeaders)
                    {
                        nextRequest.Headers.Remove(headerName);
                    }
                }

                response.Dispose();
                request = nextRequest;
                currentUri = nextUri;
                redirectCount++;
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            return response;
        }

        private static bool IsRedirect(HttpStatusCode statusCode)
        {
            switch ((int)statusCode)
            {
                case 301:
                case 302:
                case 303:
                case 307:
                case 308:
                    return true;
                default:
                    return false;
            }
        }
    }
}
#endif
