// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlTypes;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {
        /// <summary>
        /// Asynchronously advances the reader to the next record, returning a <see cref="ValueTask{TResult}"/>
        /// that completes synchronously without allocation when the next row is already buffered.
        /// </summary>
        public ValueTask<bool> ReadValueTaskAsync(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ValueTask<bool>(Task.FromCanceled<bool>(cancellationToken));
            }

            if (TryReadRowSyncFast(out bool hasRow))
            {
                return new ValueTask<bool>(hasRow);
            }

            return new ValueTask<bool>(ReadAsync(cancellationToken));
        }

        /// <summary>
        /// Attempts to retrieve the specified column as a <see cref="ReadOnlySpan{T}"/> of characters
        /// directly from the current row buffer without allocating a copy.
        /// Returns <see langword="false"/> if the value is SQL <c>NULL</c> or not currently buffered as a string.
        /// </summary>
        [CLSCompliant(false)]
        public bool TryGetStringSpan(int ordinal, out ReadOnlySpan<char> value)
        {
            if (TryPreparePhysicalColumn(ordinal, out SqlBuffer? buf) &&
                !buf.IsNull &&
                buf.VariantInternalStorageType == SqlBuffer.StorageType.String)
            {
                value = buf.String.AsSpan();
                return true;
            }

            value = default;
            return false;
        }

        private static readonly char[] s_zeroLengthCharProbe = new char[1];

        /// <summary>
        /// Copies characters from the specified column into <paramref name="buffer"/> without allocating
        /// an intermediate <see cref="char"/> array when the value is buffered as a string.
        /// </summary>
        [CLSCompliant(false)]
        public int GetChars(int ordinal, long dataOffset, Span<char> buffer)
        {
            if (dataOffset < 0)
            {
                throw ADP.NegativeParameter(nameof(dataOffset));
            }

            if (TryPreparePhysicalColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.VariantInternalStorageType == SqlBuffer.StorageType.String)
                {
                    if (buf.IsNull)
                    {
                        throw new System.Data.SqlTypes.SqlNullValueException();
                    }

                    string s = buf.String;
                    if (dataOffset > int.MaxValue)
                    {
                        throw ADP.InvalidSourceBufferIndex(s.Length, dataOffset, nameof(dataOffset));
                    }

                    if (dataOffset >= s.Length || buffer.IsEmpty)
                    {
                        return 0;
                    }

                    int start = (int)dataOffset;
                    int count = Math.Min(s.Length - start, buffer.Length);
                    s.AsSpan(start, count).CopyTo(buffer);
                    return count;
                }

                if (buf.IsNull && _metaData != null && (uint)ordinal < (uint)_metaData.Length && _metaData[ordinal].MetaType.IsCharType)
                {
                    throw new System.Data.SqlTypes.SqlNullValueException();
                }
            }

            if (buffer.IsEmpty)
            {
                // Preserve standard ADO.NET closed/no-row/DBNull/type/PLP validations without allocating.
                return (int)GetChars(ordinal, dataOffset, s_zeroLengthCharProbe, 0, 0);
            }

            char[] temp = System.Buffers.ArrayPool<char>.Shared.Rent(buffer.Length);
            try
            {
                int read = (int)GetChars(ordinal, dataOffset, temp, 0, buffer.Length);
                temp.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
            finally
            {
                System.Buffers.ArrayPool<char>.Shared.Return(temp);
            }
        }

        /// <summary>
        /// Attempts to copy a SQL Server <c>VECTOR</c> column's elements directly into <paramref name="destination"/>.
        /// Returns <see langword="false"/> if the value is SQL <c>NULL</c> or if <paramref name="destination"/> is too small.
        /// </summary>
        [CLSCompliant(false)]
        public bool TryCopyVector<T>(int ordinal, Span<T> destination, out int elementsWritten) where T : unmanaged
        {
            if (typeof(T) != typeof(float)
#if NET
                && typeof(T) != typeof(Half)
#endif
                )
            {
                throw SQL.VectorTypeNotSupported(typeof(T).FullName ?? typeof(T).Name);
            }

            if (TryPreparePhysicalColumn(ordinal, out SqlBuffer? ormBuf))
            {
                return ormBuf.TryCopyVectorDirect(destination, out elementsWritten);
            }

            SqlVector<T> fallback = GetSqlVector<T>(ordinal);
            if (fallback.IsNull)
            {
                elementsWritten = 0;
                return false;
            }

            ReadOnlySpan<T> fbSpan = fallback.Memory.Span;
            if (destination.Length < fbSpan.Length)
            {
                elementsWritten = 0;
                return false;
            }

            fbSpan.CopyTo(destination);
            elementsWritten = fbSpan.Length;
            return true;
        }
    }
}
