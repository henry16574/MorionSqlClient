// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data.SqlTypes;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {
        /// <summary>
        /// Attempts to obtain a zero-copy UTF-8 <see cref="ReadOnlySpan{T}"/> view over a SQL Server
        /// <c>json</c> column without decoding it into a UTF-16 <see cref="string"/>.
        /// </summary>
        /// <param name="ordinal">The zero-based column ordinal.</param>
        /// <param name="utf8Json">Receives the raw UTF-8 JSON bytes when the column is non-null.</param>
        /// <returns><see langword="true"/> if the column is non-null; <see langword="false"/> if the value is SQL <c>NULL</c>.</returns>
        /// <exception cref="InvalidCastException">Thrown when the specified column is not a SQL Server <c>json</c> column.</exception>
        public bool TryGetJsonUtf8Span(int ordinal, out ReadOnlySpan<byte> utf8Json)
        {
            CheckDataIsReady(ordinal);
            EnsureJsonColumn(ordinal);
            ReadColumn(ordinal);

            SqlBuffer buffer = _data[ordinal];
            if (buffer.IsNull)
            {
                utf8Json = default;
                return false;
            }

            if (buffer.TryGetJsonUtf8Span(out utf8Json))
            {
                return true;
            }

            utf8Json = buffer.GetJsonBytes();
            return true;
        }

        /// <summary>
        /// Obtains a zero-copy UTF-8 <see cref="ReadOnlyMemory{T}"/> view over a SQL Server
        /// <c>json</c> column without decoding it into a UTF-16 <see cref="string"/>.
        /// </summary>
        /// <param name="ordinal">The zero-based column ordinal.</param>
        /// <returns>A read-only memory view over the raw UTF-8 JSON payload.</returns>
        /// <exception cref="InvalidCastException">Thrown when the specified column is not a SQL Server <c>json</c> column.</exception>
        /// <exception cref="SqlNullValueException">Thrown when the column value is SQL <c>NULL</c>.</exception>
        public ReadOnlyMemory<byte> GetJsonUtf8Memory(int ordinal)
        {
            CheckDataIsReady(ordinal);
            EnsureJsonColumn(ordinal);
            ReadColumn(ordinal);

            SqlBuffer buffer = _data[ordinal];
            if (buffer.IsNull)
            {
                throw new SqlNullValueException();
            }

            if (buffer.TryGetJsonUtf8Memory(out ReadOnlyMemory<byte> memory))
            {
                return memory;
            }

            return buffer.GetJsonBytes();
        }

        private void EnsureJsonColumn(int ordinal)
        {
            if (_metaData![ordinal].MetaType.SqlDbType != SqlDbTypeExtensions.Json)
            {
                throw ADP.InvalidCast();
            }
        }
    }
}
