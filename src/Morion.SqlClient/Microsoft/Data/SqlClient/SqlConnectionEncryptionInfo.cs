// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
#if NET
using System.Net.Security;
#endif
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

#nullable enable

namespace Microsoft.Data.SqlClient
{
    /// <summary>
    /// Provides an immutable snapshot of the TLS encryption mode, protocol, cipher suite,
    /// and server certificate validation details observed for a SQL Server connection attempt.
    /// </summary>
    public sealed class SqlConnectionEncryptionInfo
    {
        /// <summary>
        /// Shared snapshot with every field unavailable (<see langword="null"/>). Safe to share
        /// because instances are immutable.
        /// </summary>
        internal static SqlConnectionEncryptionInfo Empty { get; } = new();

        private readonly ReadOnlyMemory<byte>? _presentedServerCertificate;

        private SqlConnectionEncryptionInfo()
        {
        }

        /// <summary>
        /// Creates a populated snapshot. Each argument is <see langword="null"/> when the
        /// corresponding value was not captured for the connection attempt.
        /// </summary>
        /// <param name="negotiatedEncryptionMode">The negotiated encryption mode.</param>
        /// <param name="negotiatedEncryptionProtocol">The negotiated TLS protocol version.</param>
        /// <param name="presentedServerCertificate">
        /// The DER encoding of the leaf certificate presented by the server. The memory is retained
        /// without copying, so the caller must own it and never mutate it; the accumulator passes
        /// its own copy. Empty memory is treated as <see langword="null"/>.
        /// </param>
        /// <param name="validationErrors">The certificate validation errors observed by the driver.</param>
        /// <param name="chainStatus">The aggregated X.509 chain status flags.</param>
        /// <param name="negotiatedCipherSuite">
        /// The TLS cipher suite selected by the server. On .NET Framework this is the IANA cipher
        /// suite identifier (for example, 0x1302), not a Windows ALG_ID, and must be in the range
        /// 0 to 0xFFFF when not <see langword="null"/>.
        /// </param>
        internal SqlConnectionEncryptionInfo(
            SqlConnectionEncryptionMode? negotiatedEncryptionMode,
            SslProtocols? negotiatedEncryptionProtocol,
            ReadOnlyMemory<byte>? presentedServerCertificate,
            SqlServerCertificateValidationErrors? validationErrors,
            X509ChainStatusFlags? chainStatus,
#if NET
            TlsCipherSuite? negotiatedCipherSuite = null)
#else
            int? negotiatedCipherSuite = null)
#endif
        {
#if NET
            NegotiatedCipherSuite = negotiatedCipherSuite;
            NegotiatedCipherSuiteId = (int?)negotiatedCipherSuite;
#else
            if (negotiatedCipherSuite is < 0 or > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(negotiatedCipherSuite),
                    negotiatedCipherSuite,
                    "A TLS cipher suite identifier must be in the range 0 to 0xFFFF.");
            }

            NegotiatedCipherSuiteId = negotiatedCipherSuite;
#endif
            NegotiatedEncryptionMode = negotiatedEncryptionMode;
            NegotiatedEncryptionProtocol = negotiatedEncryptionProtocol;
            if (presentedServerCertificate is { IsEmpty: false })
            {
                _presentedServerCertificate = presentedServerCertificate;
            }
            ValidationErrors = validationErrors;
            ChainStatus = chainStatus;
        }

        /// <summary>
        /// Gets the bitwise combination of X.509 chain status flags reported for the server
        /// certificate, or <see langword="null"/> when unavailable.
        /// </summary>
        public X509ChainStatusFlags? ChainStatus { get; }

#if NET
        /// <summary>
        /// Gets the negotiated TLS cipher suite, or <see langword="null"/> when unavailable.
        /// </summary>
        [CLSCompliant(false)]
        public TlsCipherSuite? NegotiatedCipherSuite { get; }
#endif

        /// <summary>
        /// Gets the numeric IANA identifier of the negotiated TLS cipher suite, or
        /// <see langword="null"/> when unavailable.
        /// </summary>
        public int? NegotiatedCipherSuiteId { get; }

        /// <summary>
        /// Gets the negotiated connection encryption mode, or <see langword="null"/> when unavailable.
        /// </summary>
        public SqlConnectionEncryptionMode? NegotiatedEncryptionMode { get; }

        /// <summary>
        /// Gets the negotiated TLS protocol version, or <see langword="null"/> when unavailable.
        /// </summary>
        public SslProtocols? NegotiatedEncryptionProtocol { get; }

        /// <summary>
        /// Gets the effective server certificate validation errors observed during the handshake,
        /// or <see langword="null"/> when validation was not performed or unavailable.
        /// </summary>
        public SqlServerCertificateValidationErrors? ValidationErrors { get; }

        /// <summary>
        /// Returns a newly parsed <see cref="X509Certificate2"/> instance for the leaf certificate
        /// presented by the server, or <see langword="null"/> if none was captured or parsing failed.
        /// </summary>
        public X509Certificate2? GetServerCertificate()
        {
            if (_presentedServerCertificate is not { } derBytes)
            {
                return null;
            }

            try
            {
                return X509CertificateLoader.LoadCertificate(derBytes.Span);
            }
            catch (CryptographicException)
            {
                // Diagnostics only: bytes that cannot be parsed are reported as unavailable.
                return null;
            }
        }

        /// <summary>
        /// Gets the captured DER encoding of the server-presented leaf certificate, or
        /// <see langword="null"/> if none was captured. Public callers only receive a newly parsed
        /// certificate from <see cref="GetServerCertificate"/>.
        /// </summary>
        internal ReadOnlyMemory<byte>? PresentedServerCertificateRawData => _presentedServerCertificate;

        /// <summary>
        /// Gets a value indicating whether every field is unavailable.
        /// </summary>
        internal bool IsEmpty =>
            NegotiatedEncryptionMode is null &&
            NegotiatedEncryptionProtocol is null &&
            NegotiatedCipherSuiteId is null &&
            _presentedServerCertificate is null &&
            ValidationErrors is null &&
            ChainStatus is null;
    }
}
