// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace NuGet.Protocol.Events
{
    public static class ProtocolDiagnostics
    {
        private static readonly AsyncLocal<bool> RedactSourceUrisScope = new();

        public delegate void ProtocolDiagnosticHttpEventHandler(ProtocolDiagnosticHttpEvent pdEvent);

        public static event ProtocolDiagnosticHttpEventHandler? HttpEvent;

        public delegate void ProtocolDiagnosticResourceEventHandler(ProtocolDiagnosticResourceEvent pdrEvent);

        public static event ProtocolDiagnosticResourceEventHandler? ResourceEvent;

        public delegate void ProtocolDiagnosticsNupkgCopiedEventHandler(ProtocolDiagnosticNupkgCopiedEvent ncEvent);

        public static event ProtocolDiagnosticsNupkgCopiedEventHandler? NupkgCopiedEvent;

        public delegate void ProtocolDiagnosticServiceIndexEntryEventHandler(ProtocolDiagnosticServiceIndexEntryEvent pdEvent);

        public static event ProtocolDiagnosticServiceIndexEntryEventHandler? ServiceIndexEntryEvent;

        internal static bool RedactSourceUris => RedactSourceUrisScope.Value;

        internal static async Task<T> WithRedactedSourceUrisAsync<T>(Func<Task<T>> lookup)
        {
            bool previous = RedactSourceUrisScope.Value;
            RedactSourceUrisScope.Value = true;
            try
            {
                return await lookup();
            }
            finally
            {
                RedactSourceUrisScope.Value = previous;
            }
        }

        internal static void RaiseEvent(ProtocolDiagnosticHttpEvent pdEvent)
        {
            HttpEvent?.Invoke(pdEvent);
        }

        internal static void RaiseEvent(ProtocolDiagnosticResourceEvent pdrEvent)
        {
            ResourceEvent?.Invoke(pdrEvent);
        }

        internal static void RaiseEvent(ProtocolDiagnosticNupkgCopiedEvent ncEvent)
        {
            NupkgCopiedEvent?.Invoke(ncEvent);
        }

        internal static void RaiseEvent(ProtocolDiagnosticServiceIndexEntryEvent pdEvent)
        {
            if (RedactSourceUris)
            {
                pdEvent = new ProtocolDiagnosticServiceIndexEntryEvent(
                    HttpRequestMessageConfiguration.GetRedactedUri(new Uri(pdEvent.Source)).AbsoluteUri,
                    pdEvent.HttpsSourceHasHttpResource);
            }

            ServiceIndexEntryEvent?.Invoke(pdEvent);
        }
    }
}
