// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

#pragma warning disable CS1591

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Internal.NuGet.Testing.SignedPackages.TestServer;
using NuGet.Common;

namespace Microsoft.Internal.NuGet.Testing.SignedPackages
{
    public sealed class SigningTestServer : ISigningTestServer, IDisposable
    {
        private static readonly object SharedHostLock = new object();
        private static ListenerHost SharedHost;

        private readonly ListenerHost _host;
        private bool _isDisposed;

        public Uri Url => _host.Url;

        private SigningTestServer(ListenerHost host)
        {
            _host = host;
        }

        public void Dispose()
        {
            if (!_isDisposed)
            {
                if (_host.IsShared)
                {
                    lock (SharedHostLock)
                    {
                        if (--_host.ReferenceCount == 0)
                        {
                            _host.Stop();
                            SharedHost = null;
                        }
                    }
                }
                else
                {
                    _host.Stop();
                }

                GC.SuppressFinalize(this);

                _isDisposed = true;
            }
        }

        public IDisposable RegisterResponder(IHttpResponder responder)
        {
            if (responder == null)
            {
                throw new ArgumentNullException(nameof(responder));
            }

            return new Responder(_host.Responders, responder.Url.AbsolutePath, responder);
        }

        public static Task<SigningTestServer> CreateAsync()
        {
            if (RuntimeEnvironmentHelper.IsMacOSX)
            {
                lock (SharedHostLock)
                {
                    SharedHost ??= TryStartMacOSHost();

                    if (SharedHost != null)
                    {
                        ++SharedHost.ReferenceCount;

                        return Task.FromResult(new SigningTestServer(SharedHost));
                    }
                }
            }

            var portReserver = new PortReserver();

            return portReserver.ExecuteAsync(
                (port, token) =>
                {
                    var url = new Uri($"http://127.0.0.1:{port}/");
                    var httpListener = new HttpListener();

                    httpListener.IgnoreWriteExceptions = true;
                    httpListener.Prefixes.Add(url.OriginalString);
                    httpListener.Start();

                    return Task.FromResult(new SigningTestServer(ListenerHost.Start(httpListener, url, isShared: false, token)));
                },
                CancellationToken.None);
        }

        // Starting in macOS 15.8 and 26.7, trustd skips AIA and OCSP fetches to IP address literals and to ports
        // other than 80 and 8080 (see https://github.com/dotnet/runtime/pull/139456). trustd on macOS 15 also
        // doesn't resolve *.localhost subdomains, so the URLs must use localhost on one of those ports. Only one
        // listener can use that prefix, so all servers in this process share it. Responder paths are random, so
        // they don't collide.
        private static ListenerHost TryStartMacOSHost()
        {
            const int AttemptsOnPort8080 = 5;
            Exception lastException = null;

            for (int attempt = 0; attempt <= AttemptsOnPort8080; ++attempt)
            {
                if (attempt > 0 && attempt < AttemptsOnPort8080)
                {
                    Thread.Sleep(100);
                }

                int port = attempt < AttemptsOnPort8080 ? 8080 : 80;
                var url = new Uri($"http://localhost:{port}/");
                var httpListener = new HttpListener();

                httpListener.IgnoreWriteExceptions = true;
                httpListener.Prefixes.Add(url.OriginalString);

                try
                {
                    httpListener.Start();
                }
                catch (Exception ex) when (ex is HttpListenerException || ex is SocketException)
                {
                    httpListener.Close();
                    lastException = ex;
                    continue;
                }

                return ListenerHost.Start(httpListener, url, isShared: true, CancellationToken.None);
            }

            Console.WriteLine($"{nameof(SigningTestServer)} could not listen on port 8080 or 80, so macOS will not fetch certificates or OCSP responses from it. {lastException}");

            return null;
        }

        private static string GetBaseAbsolutePath(Uri url)
        {
            var path = url.PathAndQuery;

            return path.Substring(0, path.IndexOf('/', 1) + 1);
        }

        private static void HandleRequest(ListenerHost host, ManualResetEventSlim mutex, CancellationToken cancellationToken)
        {
            mutex.Set();

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var context = host.Listener.GetContext();
                    var path = GetBaseAbsolutePath(context.Request.Url);

                    IHttpResponder responder;

                    if (host.Responders.TryGetValue(path, out responder))
                    {
                        try
                        {
                            responder.Respond(context);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Unexpected exception in a {nameof(SigningTestServer)} HTTP responder:  {ex.ToString()}");
                        }
                    }
                    else
                    {
                        context.Response.StatusCode = 404;
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (HttpListenerException ex)
                {
                    if (ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED ||
                        ex.ErrorCode == ErrorConstants.ERROR_INVALID_HANDLE ||
                        ex.ErrorCode == ErrorConstants.ERROR_INVALID_FUNCTION ||
                        RuntimeEnvironmentHelper.IsMono && ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED_UNIX ||
                        RuntimeEnvironmentHelper.IsLinux && ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED_UNIX ||
                        RuntimeEnvironmentHelper.IsMacOSX && ex.ErrorCode == ErrorConstants.ERROR_OPERATION_ABORTED_UNIX)
                    {
                        return;
                    }

                    Console.WriteLine($"Unexpected error code:  {ex.ErrorCode}.  Exception:  {ex.ToString()}");

                    throw;
                }
            }
        }

        private sealed class ListenerHost
        {
            internal HttpListener Listener { get; }
            internal Uri Url { get; }
            internal bool IsShared { get; }
            internal int ReferenceCount { get; set; }
            internal ConcurrentDictionary<string, IHttpResponder> Responders { get; } = new ConcurrentDictionary<string, IHttpResponder>();

            private ListenerHost(HttpListener listener, Uri url, bool isShared)
            {
                Listener = listener;
                Url = url;
                IsShared = isShared;
            }

            internal static ListenerHost Start(HttpListener listener, Uri url, bool isShared, CancellationToken token)
            {
                var host = new ListenerHost(listener, url, isShared);

                using (var taskStartedEvent = new ManualResetEventSlim())
                {
                    Task.Factory.StartNew(() => HandleRequest(host, taskStartedEvent, token), token);

                    taskStartedEvent.Wait(token);
                }

                return host;
            }

            internal void Stop()
            {
                Listener.Stop();
                Listener.Abort();
            }
        }

        private sealed class Responder : IDisposable
        {
            private readonly ConcurrentDictionary<string, IHttpResponder> _responders;
            private readonly string _key;

            internal Responder(ConcurrentDictionary<string, IHttpResponder> responders, string key, IHttpResponder responder)
            {
                _responders = responders;
                _key = key;
                _responders[key] = responder;
            }

            public void Dispose()
            {
                _responders.TryRemove(_key, out IHttpResponder _);
            }
        }
    }
}
