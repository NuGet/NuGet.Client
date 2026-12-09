// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#if IS_DESKTOP
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Configuration;
using NuGet.Test.Server;
using Xunit;
using Xunit.Abstractions;

namespace NuGet.Protocol.FuncTest
{
    public class AuthenticationHandlerTests
    {
        private readonly ITestOutputHelper _output;

        public AuthenticationHandlerTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SendAsync_WithCrossOriginRedirect_DoesNotSendSourceCredentialsToRedirectTarget(bool preAuthenticate)
        {
            // Arrange
            var portReserver = new PortReserver();
            await portReserver.ExecuteAsync(async (foreignPort, cancellationToken) =>
            {
                var foreignServer = new RequestCollectingServer(_output);
                foreignServer.Start(foreignPort);
                try
                {
                    return await portReserver.ExecuteAsync(async (sourcePort, _) =>
                    {
                        var sourceServer = new RequestCollectingServer(
                            _output,
                            redirectUrl: foreignServer.BaseUrl + "package.nupkg");
                        sourceServer.Start(sourcePort);
                        try
                        {
                            var packageSource = new PackageSource(sourceServer.BaseUrl + "start", "source")
                            {
                                Credentials = new PackageSourceCredential("source", "user", "password", isPasswordClearText: true)
                            };
                            using (var clientHandler = new HttpClientHandler
                            {
                                UseProxy = false,
                                PreAuthenticate = preAuthenticate
                            })
                            using (var handler = new HttpSourceAuthenticationHandler(packageSource, clientHandler, credentialService: null))
                            using (var client = new HttpClient(handler))
                            {
                                // Act
                                using (var response = await client.GetAsync(packageSource.SourceUri, cancellationToken))
                                {
                                    // Assert
                                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                                    var expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:password"));
                                    Assert.Contains(sourceServer.Requests, request => request.Headers["Authorization"] == expectedAuthorization);
                                    Assert.NotEmpty(foreignServer.Requests);
                                    Assert.All(foreignServer.Requests, request => Assert.Null(request.Headers["Authorization"]));
                                }
                            }
                        }
                        finally
                        {
                            sourceServer.Stop();
                        }

                        return (object)null;
                    }, cancellationToken);
                }
                finally
                {
                    foreignServer.Stop();
                }
            }, CancellationToken.None);
        }

        private class RequestCollectingServer
        {
            private string _baseUrl;
            private HttpListener _httpListener;
            private List<HttpListenerRequest> _requests = new List<HttpListenerRequest>();
            private ITestOutputHelper _output;
            private readonly string _redirectUrl;

            public RequestCollectingServer(ITestOutputHelper output, string redirectUrl = null)
            {
                _output = output;
                _redirectUrl = redirectUrl;
            }

            public string BaseUrl
            {
                get
                {
                    if (_baseUrl == null)
                    {
                        throw new InvalidOperationException("Start must be called first");
                    }
                    return _baseUrl;
                }
            }

            public IReadOnlyList<HttpListenerRequest> Requests
            {
                get
                {
                    return _requests;
                }
            }

            public void Start(int port)
            {
                if (_httpListener != null)
                {
                    throw new InvalidOperationException("Already started");
                }

                string baseUrl = $"http://localhost:{port}/";
                var listener = new HttpListener();
                listener.Prefixes.Add(baseUrl);
                listener.AuthenticationSchemes = AuthenticationSchemes.Basic | AuthenticationSchemes.Anonymous;
                listener.Start();
                _httpListener = listener;
                _baseUrl = baseUrl;

                listener.BeginGetContext(HandleHttpRequest, listener);
            }

            public void HandleHttpRequest(IAsyncResult result)
            {
                HttpListener httpListener = (HttpListener)result.AsyncState;
                if (httpListener.IsListening)
                {
                    HttpListenerContext context = null;
                    try
                    {
                        context = httpListener.EndGetContext(result);

                        _requests.Add(context.Request);

                        string authorization = context.Request.Headers["Authorization"];

                        if (authorization == null)
                        {
                            context.Response.StatusCode = 401;
                            context.Response.AddHeader("WWW-Authenticate", "Basic");
                        }
                        else if (_redirectUrl != null && context.Request.Url.AbsolutePath == "/start")
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.SeeOther;
                            context.Response.RedirectLocation = _redirectUrl;
                        }
                        else
                        {
                            context.Response.StatusCode = 200;
                        }

                        _output.WriteLine($"Got request for {context.Request.Url}. Auth: {authorization}");
                    }
                    catch (Exception ex)
                    {
                        if (context != null)
                        {
                            context.Response.StatusCode = 500;
                            using (var textStream = new StreamWriter(context.Response.OutputStream, Encoding.UTF8))
                            {
                                textStream.Write(ex.ToString());
                            }
                        }
                    }

                    context?.Response.Close();

                    try
                    {
                        httpListener.BeginGetContext(HandleHttpRequest, httpListener);
                    }
                    catch (ObjectDisposedException)
                    {
                        // .NET 5 throws here, whereas .NET Framework triggers the callback where we can check IsListening == false
                    }
                    catch (InvalidOperationException)
                    {
                        // Sometimes BeginGetContext throws when httpListener is stopped. Possibly race condition between this callback
                        // handler and the test stopping the httpListener at the end of the test. Appears to be .NET Framework only.
                    }
                }
            }

            public void Stop()
            {
                if (_httpListener == null)
                {
                    throw new InvalidOperationException("Not started");
                }

                var listener = _httpListener;
                _httpListener = null;
                _baseUrl = null;

                listener.Stop();
                listener.Close();
            }
        }
    }
}
#endif
