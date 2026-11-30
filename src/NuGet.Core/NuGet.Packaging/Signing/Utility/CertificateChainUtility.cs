// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NuGet.Common;

namespace NuGet.Packaging.Signing
{
    public static class CertificateChainUtility
    {
        /// <summary>
        /// Create a list of certificates in chain order with the leaf first and root last.
        /// </summary>
        /// <param name="certificate">The certificate for which a chain should be built.</param>
        /// <param name="extraStore">A certificate store containing additional certificates necessary
        /// for chain building.</param>
        /// <param name="logger">A logger.</param>
        /// <param name="certificateType">The certificate type.</param>
        /// <returns>A certificate chain.</returns>
        /// <remarks>This is intended to be used only during signing and timestamping operations,
        /// not verification.</remarks>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="certificate" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="extraStore" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="logger" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">Thrown if <paramref name="certificateType" /> is undefined.</exception>
        public static IX509CertificateChain GetCertificateChain(
            X509Certificate2 certificate,
            X509Certificate2Collection extraStore,
            ILogger logger,
            CertificateType certificateType)
        {
            return GetCertificateChain(certificate, extraStore, logger, certificateType, allowUntrustedRoot: false);
        }

        /// <summary>
        /// Create a list of certificates in chain order with the leaf first and root last.
        /// </summary>
        /// <param name="certificate">The certificate for which a chain should be built.</param>
        /// <param name="extraStore">A certificate store containing additional certificates necessary
        /// for chain building.</param>
        /// <param name="logger">A logger.</param>
        /// <param name="certificateType">The certificate type.</param>
        /// <param name="allowUntrustedRoot">When <see langword="true" />, an <see cref="X509ChainStatusFlags.UntrustedRoot" />
        /// chain status is treated as a warning instead of an error for signature certificates.
        /// This has no effect for timestamp certificate chains.</param>
        /// <returns>A certificate chain.</returns>
        /// <remarks>This is intended to be used only during signing and timestamping operations,
        /// not verification.</remarks>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="certificate" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="extraStore" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="logger" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">Thrown if <paramref name="certificateType" /> is undefined.</exception>
        public static IX509CertificateChain GetCertificateChain(
            X509Certificate2 certificate,
            X509Certificate2Collection extraStore,
            ILogger logger,
            CertificateType certificateType,
            bool allowUntrustedRoot)
        {
            if (certificate == null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            if (extraStore == null)
            {
                throw new ArgumentNullException(nameof(extraStore));
            }

            if (logger == null)
            {
                throw new ArgumentNullException(nameof(logger));
            }

            if (!Enum.IsDefined(typeof(CertificateType), certificateType))
            {
                throw new ArgumentException(Strings.InvalidArgument, nameof(certificateType));
            }

            using (X509ChainHolder chainHolder = certificateType == CertificateType.Signature
                ? X509ChainHolder.CreateForCodeSigning() : X509ChainHolder.CreateForTimestamping())
            {
                IX509Chain chain = chainHolder.Chain2;

                SetCertBuildChainPolicy(
                    chain.ChainPolicy,
                    extraStore,
                    DateTime.Now,
                    certificateType);

                chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;

                if (BuildWithPolicy(chain, certificate))
                {
                    return GetCertificateChain(chain.PrivateReference);
                }

                X509ChainStatusFlags errorStatusFlags;
                X509ChainStatusFlags warningStatusFlags;

                GetChainStatusFlags(certificate, certificateType, allowUntrustedRoot, out errorStatusFlags, out warningStatusFlags);

                var fatalStatuses = new List<X509ChainStatus>();
                var logCode = certificateType == CertificateType.Timestamp ? NuGetLogCode.NU3028 : NuGetLogCode.NU3018;

                LogAdditionalContext(chain, logger);

                foreach (var chainStatus in chain.ChainStatus)
                {
                    if ((chainStatus.Status & errorStatusFlags) != 0)
                    {
                        fatalStatuses.Add(chainStatus);
                        logger.Log(LogMessage.CreateError(logCode, $"{chainStatus.Status}: {chainStatus.StatusInformation?.Trim()}"));
                    }
                    else if ((chainStatus.Status & warningStatusFlags) != 0)
                    {
                        logger.Log(LogMessage.CreateWarning(logCode, $"{chainStatus.Status}: {chainStatus.StatusInformation?.Trim()}"));
                    }
                }

                if (chain.ChainStatus.Length == 0 || fatalStatuses.Count > 0)
                {
                    string? diagnosticPath = EnvironmentVariableWrapper.Instance.GetEnvironmentVariable("NUGET_CHAIN_DIAGNOSTICS");
                    if (!string.IsNullOrEmpty(diagnosticPath))
                    {
                        var diagnostic = new System.Text.StringBuilder();
                        diagnostic.AppendLine(FormattableString.Invariant($"Type: {certificateType}; Subject: {certificate.Subject}; Issuer: {certificate.Issuer}"));
                        diagnostic.AppendLine(FormattableString.Invariant($"Statuses: {string.Join("; ", chain.ChainStatus.Select(status => $"{status.Status}: {status.StatusInformation}"))}"));
                        diagnostic.AppendLine(FormattableString.Invariant($"ExtraStore certificates: {extraStore.Count}"));
#if NET5_0_OR_GREATER
                        diagnostic.AppendLine(FormattableString.Invariant($"TrustMode: {chain.ChainPolicy.TrustMode}; CustomTrustStore certificates: {chain.ChainPolicy.CustomTrustStore.Count}"));
#endif
                        foreach (X509ChainElement element in chain.ChainElements)
                        {
                            diagnostic.AppendLine(FormattableString.Invariant($"Element: {element.Certificate.Subject}; Issuer: {element.Certificate.Issuer}; Valid: {element.Certificate.NotBefore:O} - {element.Certificate.NotAfter:O}"));
                            diagnostic.AppendLine(FormattableString.Invariant($"Element statuses: {string.Join("; ", element.ChainElementStatus.Select(status => $"{status.Status}: {status.StatusInformation}"))}"));
                        }
                        System.IO.File.AppendAllText(diagnosticPath, diagnostic.ToString());
#if NET9_0_OR_GREATER
                        if (EnvironmentVariableWrapper.Instance.GetEnvironmentVariable("NUGET_DIAGNOSTIC_FETCH_ISSUER") == "true")
                        {
                            using var client = new System.Net.Http.HttpClient();
                            var downloadedIssuers = new List<X509Certificate2>();
                            try
                            {
                                X509Certificate2 current = certificate;
                                for (int depth = 0; depth < 4; depth++)
                                {
                                    X509Extension? extension = current.Extensions.Cast<X509Extension>()
                                        .FirstOrDefault(value => value.Oid?.Value == "1.3.6.1.5.5.7.1.1");
                                    if (extension is null)
                                    {
                                        break;
                                    }
                                    var aia = new X509AuthorityInformationAccessExtension(extension.RawData, extension.Critical);
                                    string? uri = aia.EnumerateCAIssuersUris().FirstOrDefault();
                                    if (uri is null)
                                    {
                                        break;
                                    }
                                    byte[] bytes = client.GetByteArrayAsync(uri).GetAwaiter().GetResult();
                                    X509Certificate2 issuer = X509CertificateLoader.LoadCertificate(bytes);
                                    downloadedIssuers.Add(issuer);
                                    chain.ChainPolicy.ExtraStore.Add(issuer);
                                    System.IO.File.AppendAllText(diagnosticPath, "Explicitly downloaded issuer: " + uri + "; " + issuer.Subject + Environment.NewLine);
                                    if (issuer.Subject == issuer.Issuer)
                                    {
                                        break;
                                    }
                                    current = issuer;
                                }
                                bool rebuilt = BuildWithPolicy(chain, certificate);
                                System.IO.File.AppendAllText(diagnosticPath,
                                    "Chain rebuild after supplying issuers: " + rebuilt.ToString() + "; " +
                                    string.Join("; ", chain.ChainStatus.Select(status => status.Status.ToString())) + Environment.NewLine);
                                if (rebuilt || (chain.ChainStatus.Length > 0 &&
                                    chain.ChainStatus.All(status => (status.Status & errorStatusFlags) == 0)))
                                {
                                    return GetCertificateChain(chain.PrivateReference);
                                }
                            }
                            finally
                            {
                                foreach (X509Certificate2 issuer in downloadedIssuers)
                                {
                                    issuer.Dispose();
                                }
                            }
                        }
#endif
                    }

                    if (certificateType == CertificateType.Timestamp)
                    {
                        throw new TimestampException(logCode, Strings.CertificateChainValidationFailed);
                    }

                    throw new SignatureException(logCode, Strings.CertificateChainValidationFailed);
                }

                return GetCertificateChain(chain.PrivateReference);
            }
        }

        /// <summary>
        /// Create an ordered list of certificates. The leaf node is returned first.
        /// </summary>
        /// <param name="x509Chain">Certificate chain to be converted to list.</param>
        /// <remarks>This does not check validity or trust. It returns the chain as-is.</remarks>
        public static IX509CertificateChain GetCertificateChain(X509Chain x509Chain)
        {
            if (x509Chain == null)
            {
                throw new ArgumentNullException(nameof(x509Chain));
            }

            var certs = new X509CertificateChain();

            foreach (var item in x509Chain.ChainElements)
            {
                // Return a new certificate object.
                // This allows the chain and its chain element certificates to be disposed
                // in both success and error cases.
#if NET9_0_OR_GREATER
                certs.Add(X509CertificateLoader.LoadCertificate(item.Certificate.RawData));
#else
                certs.Add(new X509Certificate2(item.Certificate.RawData));
#endif
            }

            return certs;
        }

        private static void GetChainStatusFlags(
            X509Certificate2 certificate,
            CertificateType certificateType,
            bool allowUntrustedRoot,
            out X509ChainStatusFlags errorStatusFlags,
            out X509ChainStatusFlags warningStatusFlags)
        {
            if (certificate == null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            warningStatusFlags = X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;

            if (certificateType == CertificateType.Signature && (CertificateUtility.IsSelfIssued(certificate) || allowUntrustedRoot))
            {
                warningStatusFlags |= X509ChainStatusFlags.UntrustedRoot;
            }

            // Every status flag that isn't a warning is an error.
            errorStatusFlags = (~(X509ChainStatusFlags)0) & ~warningStatusFlags;
        }

        internal static void SetCertBuildChainPolicy(
            X509ChainPolicy policy,
            X509Certificate2Collection additionalCertificates,
            DateTime verificationTime,
            CertificateType certificateType)
        {
            if (certificateType == CertificateType.Timestamp)
            {
                policy.ApplicationPolicy.Add(new Oid(Oids.TimeStampingEku));
            }
            else
            {
                policy.ApplicationPolicy.Add(new Oid(Oids.CodeSigningEku));
            }

            policy.ExtraStore.AddRange(additionalCertificates);

            policy.RevocationFlag = X509RevocationFlag.ExcludeRoot;

            if (certificateType != CertificateType.Timestamp)
            {
                policy.VerificationTime = verificationTime;
            }
        }

        internal const X509ChainStatusFlags RevocationUnavailableFlags =
            X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.RevocationStatusUnknown;

        internal static X509ChainStatusFlags GetChainStatusFlags(X509ChainStatus[] statuses)
        {
            return statuses.Aggregate(X509ChainStatusFlags.NoError, (flags, status) => flags | status.Status);
        }

        internal static SignatureChainEvaluationStatus GetChainEvaluationStatus(
            bool buildSucceeded, X509ChainStatus[] statuses, IX509Chain chain, X509Certificate2 certificate)
        {
            X509ChainStatusFlags flags = GetChainStatusFlags(statuses);
            bool isExcludedRoot = chain.ChainPolicy.RevocationFlag == X509RevocationFlag.ExcludeRoot
                && chain.ChainElements.Count == 1
                && certificate.IssuerName.RawData.SequenceEqual(certificate.SubjectName.RawData);
            if (isExcludedRoot && flags == X509ChainStatusFlags.UntrustedRoot)
            {
                return SignatureChainEvaluationStatus.NotApplicable;
            }

            // Other chain failures do not establish whether revocation checking completed.
            if (!buildSucceeded && (flags & RevocationUnavailableFlags) == 0 && flags != X509ChainStatusFlags.Revoked)
            {
                return SignatureChainEvaluationStatus.Indeterminate;
            }

            return isExcludedRoot ? SignatureChainEvaluationStatus.NotApplicable : SignatureChainEvaluationStatus.Evaluated;
        }

        internal static bool BuildCertificateChain(IX509Chain chain, X509Certificate2 certificate, out X509ChainStatus[] status)
        {
            if (certificate == null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            bool buildSuccess = BuildWithPolicy(chain, certificate);
            status = new X509ChainStatus[chain.ChainStatus.Length];
            chain.ChainStatus.CopyTo(status, index: 0);

            // Check if time is not in the future
            return buildSuccess && !CertificateUtility.IsCertificateValidityPeriodInTheFuture(certificate);
        }

        internal static bool BuildWithPolicy(IX509Chain chain, X509Certificate2 certificate)
        {
            if (chain is null)
            {
                throw new ArgumentNullException(nameof(chain));
            }

            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            IX509ChainBuildPolicy policy = X509ChainBuildPolicyFactory.Create(EnvironmentVariableWrapper.Instance);

            return policy.Build(chain, certificate);
        }

        // Ignore some chain status flags to special case them
        internal const X509ChainStatusFlags DefaultObservedStatusFlags =
            // To set the not ignored flags we have to turn on all the flags and then manually turn off ignored flags
            (~(X509ChainStatusFlags)0) &                      // Start with all flags
                                                              // These flags are ignored because they are known special cases
            (~X509ChainStatusFlags.NotTimeValid) &
            (~X509ChainStatusFlags.NotTimeNested) &           // Deprecated and therefore ignored.
            (~X509ChainStatusFlags.Revoked) &
            (~X509ChainStatusFlags.RevocationStatusUnknown) &
            (~X509ChainStatusFlags.OfflineRevocation) &
            (~X509ChainStatusFlags.UntrustedRoot);

        internal static bool ChainStatusListIncludesStatus(X509ChainStatus[] chainStatuses, X509ChainStatusFlags status, out IEnumerable<X509ChainStatus> chainStatus)
        {
            chainStatus = chainStatuses
                .Where(x => (x.Status & status) != 0);

            return chainStatus.Any();
        }

        internal static bool TryGetStatusAndMessage(X509ChainStatus[] chainStatuses, X509ChainStatusFlags status, [NotNullWhen(returnValue: true)] out IEnumerable<string>? statusAndMessages)
        {
            statusAndMessages = null;

            if (ChainStatusListIncludesStatus(chainStatuses, status, out var chainStatus))
            {
                statusAndMessages = GetStatusAndMessagesFromChainStatuses(chainStatus);

                return true;
            }

            return false;
        }

        internal static IEnumerable<string> GetStatusAndMessagesFromChainStatuses(IEnumerable<X509ChainStatus> chainStatuses)
        {
            return GetStatusAndMessagesWithFlags(chainStatuses).Select(status => status.Message);
        }

        internal static IEnumerable<(X509ChainStatusFlags Flags, string Message)> GetStatusAndMessagesWithFlags(
            IEnumerable<X509ChainStatus> chainStatuses)
        {
            return chainStatuses
                .Where(x => !string.IsNullOrEmpty(x.StatusInformation?.Trim()))
                .Select(x => (Flags: x.Status, Message: $"{x.Status}: {x.StatusInformation?.Trim()}"))
                .Distinct()
                .OrderBy(x => x.Message, StringComparer.Ordinal);
        }

        private static void LogAdditionalContext(IX509Chain chain, ILogger logger)
        {
            ILogMessage? additionalContext = chain.AdditionalContext;

            if (additionalContext is not null)
            {
                logger.Log(additionalContext);
            }
        }
    }
}
