// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#if !IS_CORECLR
#nullable disable
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Xunit;

namespace NuGet.Protocol.Tests
{
    public class HttpSourceRedirectHandlerTests
    {
        [Fact]
        public async Task SendAsync_CrossOriginRedirect_RemovesSensitiveHeaders()
        {
            var targetSawStsToken = true;
            var targetSawAuthorization = true;
            var targetSawProxyAuthorization = true;
            var targetSawApiKey = true;

            var handler = new HttpSourceRedirectHandler
            {
                InnerHandler = new LambdaMessageHandler(request =>
                {
                    if (request.RequestUri.Host == "package.source.net")
                    {
                        Assert.True(request.Headers.Contains(StsAuthenticationHandler.STSTokenHeader));
                        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                        redirect.Headers.Location = new Uri("https://different.source.net/final");
                        return redirect;
                    }

                    targetSawStsToken = request.Headers.Contains(StsAuthenticationHandler.STSTokenHeader);
                    targetSawAuthorization = request.Headers.Authorization != null;
                    targetSawProxyAuthorization = request.Headers.Contains("Proxy-Authorization");
                    targetSawApiKey = request.Headers.Contains(ProtocolConstants.ApiKeyHeader);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                })
            };

            using (var client = new HttpClient(handler))
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "https://package.source.net/index.json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "CONTROL");
                request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic CONTROL");
                request.Headers.TryAddWithoutValidation(StsAuthenticationHandler.STSTokenHeader, "TOKEN");
                request.Headers.TryAddWithoutValidation(ProtocolConstants.ApiKeyHeader, "KEY");

                var response = await client.SendAsync(request);

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.False(targetSawStsToken);
            Assert.False(targetSawAuthorization);
            Assert.False(targetSawProxyAuthorization);
            Assert.False(targetSawApiKey);
        }

        [Fact]
        public async Task SendAsync_SameOriginRedirect_KeepsSensitiveHeaders()
        {
            var targetSawStsToken = false;
            var targetSawAuthorization = false;

            var handler = new HttpSourceRedirectHandler
            {
                InnerHandler = new LambdaMessageHandler(request =>
                {
                    if (request.RequestUri.AbsolutePath == "/index.json")
                    {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                        redirect.Headers.Location = new Uri("https://package.source.net/final");
                        return redirect;
                    }

                    targetSawStsToken = request.Headers.Contains(StsAuthenticationHandler.STSTokenHeader);
                    targetSawAuthorization = request.Headers.Authorization != null;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                })
            };

            using (var client = new HttpClient(handler))
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "https://package.source.net/index.json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "CONTROL");
                request.Headers.TryAddWithoutValidation(StsAuthenticationHandler.STSTokenHeader, "TOKEN");

                var response = await client.SendAsync(request);

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.True(targetSawStsToken);
            Assert.True(targetSawAuthorization);
        }

        [Fact]
        public async Task SendAsync_PostCrossOriginRedirect_ConvertsToGetAndRemovesContentAndHeaders()
        {
            var targetMethod = (HttpMethod)null;
            var targetHadContent = true;
            var targetSawStsToken = true;

            var handler = new HttpSourceRedirectHandler
            {
                InnerHandler = new LambdaMessageHandler(request =>
                {
                    if (request.RequestUri.Host == "package.source.net")
                    {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                        redirect.Headers.Location = new Uri("https://different.source.net/final");
                        return redirect;
                    }

                    targetMethod = request.Method;
                    targetHadContent = request.Content != null;
                    targetSawStsToken = request.Headers.Contains(StsAuthenticationHandler.STSTokenHeader);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                })
            };

            using (var client = new HttpClient(handler))
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "https://package.source.net/push")
                {
                    Content = new StringContent("payload")
                };
                request.Headers.TryAddWithoutValidation(StsAuthenticationHandler.STSTokenHeader, "TOKEN");

                var response = await client.SendAsync(request);

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.Equal(HttpMethod.Get, targetMethod);
            Assert.False(targetHadContent);
            Assert.False(targetSawStsToken);
        }
    }
}
#endif
