// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Net;
using System.Net.Http;
using NuGet.Configuration;
using NuGet.Protocol.Core.Types;

namespace NuGet.Protocol
{
    /// <summary>
    /// Resource wrapper for an HttpClient
    /// </summary>
    public class HttpHandlerResourceV3 : HttpHandlerResource
    {
        private readonly HttpClientHandler _clientHandler;
        private readonly HttpMessageHandler _messageHandler;

        /// <summary>
        /// Creates an HTTP handler resource with one pipeline.
        /// </summary>
        /// <remarks>
        /// Requests that cannot follow redirects, such as package staging requests, require this pipeline to
        /// have <see cref="HttpClientHandler.AllowAutoRedirect"/> disabled. To keep redirects enabled for other
        /// requests, use the overload that accepts a separate redirect-disabled pipeline factory.
        /// </remarks>
        public HttpHandlerResourceV3(HttpClientHandler clientHandler, HttpMessageHandler messageHandler)
            : this(clientHandler, messageHandler, createHandlerWithoutRedirects: null)
        {
        }

        /// <summary>
        /// Creates an HTTP handler resource with an optional separate pipeline for requests that cannot follow redirects.
        /// </summary>
        /// <param name="clientHandler">The primary client handler.</param>
        /// <param name="messageHandler">The primary handler pipeline.</param>
        /// <param name="createHandlerWithoutRedirects">A factory that creates a new pipeline with automatic redirects disabled.
        /// Requests that cannot follow redirects use this factory when supplied; otherwise they require redirects to be disabled on the primary pipeline.</param>
        public HttpHandlerResourceV3(
            HttpClientHandler clientHandler,
            HttpMessageHandler messageHandler,
            Func<HttpMessageHandler>? createHandlerWithoutRedirects)
        {
            if (clientHandler == null)
            {
                throw new ArgumentNullException(nameof(clientHandler));
            }

            if (messageHandler == null)
            {
                throw new ArgumentNullException(nameof(messageHandler));
            }

            _clientHandler = clientHandler;
            _messageHandler = messageHandler;
            CreateHandlerWithoutRedirects = createHandlerWithoutRedirects;
        }

        public override HttpClientHandler ClientHandler => _clientHandler;

        public override HttpMessageHandler MessageHandler => _messageHandler;

        internal Func<HttpMessageHandler>? CreateHandlerWithoutRedirects { get; }

        public static Lazy<ICredentialService>? CredentialService { get; set; }

        /// <summary>
        /// Gets or sets a delegate that is to be invoked when authenticated feed credentials are successfully
        /// used.
        /// </summary>
        public static Action<Uri, ICredentials>? CredentialsSuccessfullyUsed { get; set; }
    }
}
