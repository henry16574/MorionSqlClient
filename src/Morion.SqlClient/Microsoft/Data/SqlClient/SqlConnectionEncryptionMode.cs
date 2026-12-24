// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.Data.SqlClient
{
    /// <summary>
    /// Identifies the encryption mode negotiated for a SQL Server connection.
    /// </summary>
    public enum SqlConnectionEncryptionMode : byte
    {
        /// <summary>
        /// No TLS encryption was negotiated.
        /// </summary>
        None = 0,

        /// <summary>
        /// Only the login handshake was encrypted with TLS; post-login traffic is unencrypted.
        /// </summary>
        LoginOnly = 1,

        /// <summary>
        /// Full-session TLS encryption was negotiated after pre-login.
        /// </summary>
        Full = 2,

        /// <summary>
        /// TDS 8.0 strict TLS-first encryption was negotiated before pre-login.
        /// </summary>
        Strict = 3,
    }
}
