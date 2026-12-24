// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace Microsoft.Data.SqlClient
{
    /// <summary>
    /// Represents server certificate validation errors observed during a TLS handshake.
    /// </summary>
    [Flags]
    public enum SqlServerCertificateValidationErrors
    {
        /// <summary>
        /// No certificate validation errors occurred.
        /// </summary>
        None = 0,

        /// <summary>
        /// The server did not present a certificate.
        /// </summary>
        ServerCertificateMissing = 1,

        /// <summary>
        /// The certificate subject or SAN did not match the target host name or <c>HostNameInCertificate</c>.
        /// </summary>
        HostNameMismatch = 2,

        /// <summary>
        /// The certificate chain validation reported one or more errors.
        /// </summary>
        ChainError = 4,

        /// <summary>
        /// The server certificate did not match the pinned <c>ServerCertificate</c> file.
        /// </summary>
        PinnedCertificateMismatch = 8,
    }
}
