// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlTypes;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {
        /// <summary>
        /// Returns an immutable schema cache token when the current result set metadata is open,
        /// cached as immutable, and contains no hidden columns.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object? GetOrmImmutableSchemaToken()
        {
            TdsColumnMetadataToken? meta = _metaData;
            return !_isClosed && _currentTask == null && meta != null && meta.IsCachedImmutable && meta.VisibleColumnCount == meta.Length
                ? meta
                : null;
        }

        internal int OrmFastFieldCount
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                TdsColumnMetadataToken? meta = _metaData;
                if (!_isClosed && _currentTask == null && meta != null)
                {
                    return meta.VisibleColumnCount;
                }
                int total = FieldCount;
                return total == 0 ? 0 : VisibleFieldCount;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ResolveOrmColumnOrdinal(int visibleOrdinal)
        {
            TdsColumnMetadataToken? meta = _metaData;
            if (!_isClosed && _currentTask == null && meta != null && meta.VisibleColumnCount != meta.Length)
            {
                return (uint)visibleOrdinal < (uint)meta.VisibleColumnCount
                    ? meta.GetVisibleColumnIndex(visibleOrdinal)
                    : meta.Length;
            }
            return visibleOrdinal;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal string OrmFastGetName(int i)
        {
            TdsColumnMetadataToken? meta = _metaData;
            if (!_isClosed && _currentTask == null && meta != null && meta.VisibleColumnCount == meta.Length && (uint)i < (uint)meta.Length)
            {
                return meta[i].column;
            }
            return GetName(ResolveOrmColumnOrdinal(i));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryPreparePhysicalColumn(int ordinal, [NotNullWhen(true)] out SqlBuffer? buf)
        {
            TdsColumnMetadataToken? metaData = _metaData;
            SqlBuffer[]? data = _data;
            if (!_isClosed
                && _currentTask == null
                && _sharedState != null
                && _sharedState._dataReady
                && metaData != null
                && data != null
                && !IsCommandBehavior(CommandBehavior.SequentialAccess)
                && (uint)ordinal < (uint)metaData.Length
                && (uint)ordinal < (uint)data.Length
                && _lastColumnWithDataChunkRead != ordinal
                && !HasActiveStreamOrTextReaderOnColumn(ordinal))
            {
                if (ordinal < _sharedState._nextColumnDataToRead)
                {
                    buf = data[ordinal];
                    return buf != null;
                }
                return TryPrepareOrmColumnSlowRead(ordinal, data, out buf);
            }
            buf = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryPrepareOrmColumn(int i, [NotNullWhen(true)] out SqlBuffer? buf)
        {
            TdsColumnMetadataToken? metaData = _metaData;
            if (metaData != null && metaData.VisibleColumnCount == metaData.Length)
            {
                return TryPreparePhysicalColumn(i, out buf);
            }
            buf = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryPrepareOrmColumnSlowRead(int i, SqlBuffer[] data, [NotNullWhen(true)] out SqlBuffer? buf)
        {
            if (_stateObj != null && !_stateObj._syncOverAsync)
            {
                buf = null;
                return false;
            }
            SetTimeout(_defaultTimeoutMilliseconds);
            if (TryReadColumnInternal(i, readHeaderOnly: false, forStreaming: false) != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            buf = data[i];
            return buf != null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmBoolean(int i, out bool value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = false; return false; }
                value = buf.Boolean; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = false; return false; }
            value = GetBoolean(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmByte(int i, out byte value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Byte; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetByte(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmInt16(int i, out short value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Int16; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetInt16(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmInt32(int i, out int value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Int32; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetInt32(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmInt64(int i, out long value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Int64; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetInt64(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmFloat(int i, out float value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Single; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetFloat(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmDouble(int i, out double value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Double; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetDouble(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmDecimal(int i, out decimal value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.Decimal; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = 0; return false; }
            value = GetDecimal(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmString(int i, [NotNullWhen(true)] out string? value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = null; return false; }
                value = buf.String; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = null; return false; }
            value = GetString(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmGuid(int i, out Guid value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = Guid.Empty; return false; }
                value = buf.Guid; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = Guid.Empty; return false; }
            value = GetGuid(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmDateTime(int i, out DateTime value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = default; return false; }
                value = buf.DateTime; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = default; return false; }
            value = GetDateTime(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmDateTimeOffset(int i, out DateTimeOffset value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = default; return false; }
                value = buf.DateTimeOffset; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = default; return false; }
            value = GetDateTimeOffset(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmTimeSpan(int i, out TimeSpan value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = default; return false; }
                value = buf.Time; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = default; return false; }
            value = GetTimeSpan(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmBytes(int i, [NotNullWhen(true)] out byte[]? value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = null; return false; }
                byte[] bytes = buf.ByteArrayInternal;
                value = bytes.Length == 0 ? Array.Empty<byte>() : bytes;
                return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = null; return false; }
            byte[] fallbackBytes = GetSqlBinary(col).Value;
            value = fallbackBytes.Length == 0 ? Array.Empty<byte>() : fallbackBytes;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmSqlJson(int i, [NotNullWhen(true)] out SqlJson? value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = null; return false; }
                value = buf.SqlJson; return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = null; return false; }
            value = GetSqlJson(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmSqlXml(int i, [NotNullWhen(true)] out SqlXml? value)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = null; return false; }
                value = buf.SqlCachedBuffer.ToSqlXml(); return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { value = null; return false; }
            value = GetSqlXml(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmVector<T>(int i, out SqlVector<T> value) where T : unmanaged
        {
            if (typeof(T) != typeof(float)
#if NET
                && typeof(T) != typeof(Half)
#endif
                )
            {
                throw SQL.VectorTypeNotSupported(typeof(T).FullName ?? typeof(T).Name);
            }

            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.VariantInternalStorageType == SqlBuffer.StorageType.Vector)
                {
                    SqlVector<T>.ThrowIfNotConvertibleFrom(buf.GetVectorInfo()._vectorInfo._elementType);
                }
                if (buf.IsNull) { value = default; return false; }
                value = buf.GetSqlVector<T>(); return true;
            }
            int col = ResolveOrmColumnOrdinal(i);
            TdsColumnMetadataToken? meta = _metaData;
            if (!_isClosed && _currentTask == null && meta != null && (uint)col < (uint)meta.Length && meta[col].DbType == SqlDbTypeExtensions.Vector)
            {
                SqlVector<T> vector = GetSqlVector<T>(col);
                if (vector.IsNull) { value = default; return false; }
                value = vector; return true;
            }
            if (IsDBNull(col)) { value = default; return false; }
            value = GetSqlVector<T>(col); return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal SqlVector<T> GetOrmVector<T>(int i) where T : unmanaged
        {
            if (typeof(T) != typeof(float)
#if NET
                && typeof(T) != typeof(Half)
#endif
                )
            {
                throw SQL.VectorTypeNotSupported(typeof(T).FullName ?? typeof(T).Name);
            }

            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                return buf.GetSqlVector<T>();
            }
            return GetSqlVector<T>(ResolveOrmColumnOrdinal(i));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmEnumValue(int i, out string? strVal, out long intVal, out bool isString)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { strVal = null; intVal = 0; isString = false; return false; }
                switch (buf.VariantInternalStorageType)
                {
                    case SqlBuffer.StorageType.Int32:
                        intVal = buf.Int32; strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Int64:
                        intVal = buf.Int64; strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Int16:
                        intVal = buf.Int16; strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Byte:
                        intVal = buf.Byte; strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.String:
                        strVal = buf.String; intVal = 0; isString = true; return true;
                    default:
                        return TryGetOrmEnumValueOtherStorage(buf, out strVal, out intVal, out isString);
                }
            }
            return TryGetOrmEnumValueFallback(i, out strVal, out intVal, out isString);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryGetOrmEnumValueOtherStorage(SqlBuffer buf, out string? strVal, out long intVal, out bool isString)
        {
            switch (buf.VariantInternalStorageType)
            {
                case SqlBuffer.StorageType.Decimal:
                case SqlBuffer.StorageType.Money:
                    intVal = (long)buf.Decimal; strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Boolean:
                    intVal = buf.Boolean ? 1L : 0L; strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Double:
                    intVal = Convert.ToInt64(buf.Double); strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Single:
                    intVal = Convert.ToInt64(buf.Single); strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Json:
                case SqlBuffer.StorageType.SqlCachedBuffer:
                    strVal = buf.String; intVal = 0; isString = true; return true;
                default:
                    intVal = Convert.ToInt64(buf.Value, CultureInfo.InvariantCulture); strVal = null; isString = false; return true;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryGetOrmEnumValueFallback(int i, out string? strVal, out long intVal, out bool isString)
        {
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { strVal = null; intVal = 0; isString = false; return false; }

            Type fieldType = GetFieldType(col);
            if (fieldType == typeof(string)) { strVal = GetString(col); intVal = 0; isString = true; return true; }
            if (fieldType == typeof(int)) { intVal = GetInt32(col); strVal = null; isString = false; return true; }
            if (fieldType == typeof(long)) { intVal = GetInt64(col); strVal = null; isString = false; return true; }
            if (fieldType == typeof(short)) { intVal = GetInt16(col); strVal = null; isString = false; return true; }
            if (fieldType == typeof(byte)) { intVal = GetByte(col); strVal = null; isString = false; return true; }
            if (fieldType == typeof(decimal)) { intVal = (long)GetDecimal(col); strVal = null; isString = false; return true; }

            object raw = GetValue(col);
            if (raw is string rawStr) { strVal = rawStr; intVal = 0; isString = true; return true; }
            intVal = Convert.ToInt64(raw, CultureInfo.InvariantCulture); strVal = null; isString = false; return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOrmEnumValueUInt64(int i, out string? strVal, out ulong uintVal, out bool isString)
        {
            if (TryPrepareOrmColumn(i, out SqlBuffer? buf))
            {
                if (buf.IsNull) { strVal = null; uintVal = 0; isString = false; return false; }
                switch (buf.VariantInternalStorageType)
                {
                    case SqlBuffer.StorageType.Int64:
                        uintVal = unchecked((ulong)buf.Int64); strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Int32:
                        uintVal = unchecked((ulong)buf.Int32); strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Int16:
                        uintVal = unchecked((ulong)buf.Int16); strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Byte:
                        uintVal = buf.Byte; strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.Decimal:
                    case SqlBuffer.StorageType.Money:
                        uintVal = (ulong)buf.Decimal; strVal = null; isString = false; return true;
                    case SqlBuffer.StorageType.String:
                        strVal = buf.String; uintVal = 0; isString = true; return true;
                    default:
                        return TryGetOrmEnumValueUInt64OtherStorage(buf, out strVal, out uintVal, out isString);
                }
            }
            return TryGetOrmEnumValueUInt64Fallback(i, out strVal, out uintVal, out isString);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryGetOrmEnumValueUInt64OtherStorage(SqlBuffer buf, out string? strVal, out ulong uintVal, out bool isString)
        {
            switch (buf.VariantInternalStorageType)
            {
                case SqlBuffer.StorageType.Boolean:
                    uintVal = buf.Boolean ? 1UL : 0UL; strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Double:
                    uintVal = Convert.ToUInt64(buf.Double); strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Single:
                    uintVal = Convert.ToUInt64(buf.Single); strVal = null; isString = false; return true;
                case SqlBuffer.StorageType.Json:
                case SqlBuffer.StorageType.SqlCachedBuffer:
                    strVal = buf.String; uintVal = 0; isString = true; return true;
                default:
                    uintVal = Convert.ToUInt64(buf.Value, CultureInfo.InvariantCulture); strVal = null; isString = false; return true;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryGetOrmEnumValueUInt64Fallback(int i, out string? strVal, out ulong uintVal, out bool isString)
        {
            int col = ResolveOrmColumnOrdinal(i);
            if (IsDBNull(col)) { strVal = null; uintVal = 0; isString = false; return false; }

            Type fieldType = GetFieldType(col);
            if (fieldType == typeof(string)) { strVal = GetString(col); uintVal = 0; isString = true; return true; }
            if (fieldType == typeof(decimal)) { uintVal = (ulong)GetDecimal(col); strVal = null; isString = false; return true; }
            if (fieldType == typeof(long)) { uintVal = unchecked((ulong)GetInt64(col)); strVal = null; isString = false; return true; }
            if (fieldType == typeof(int)) { uintVal = unchecked((ulong)GetInt32(col)); strVal = null; isString = false; return true; }
            if (fieldType == typeof(short)) { uintVal = unchecked((ulong)GetInt16(col)); strVal = null; isString = false; return true; }
            if (fieldType == typeof(byte)) { uintVal = GetByte(col); strVal = null; isString = false; return true; }

            object raw = GetValue(col);
            if (raw is string rawStr) { strVal = rawStr; uintVal = 0; isString = true; return true; }
            uintVal = Convert.ToUInt64(raw, CultureInfo.InvariantCulture); strVal = null; isString = false; return true;
        }

        internal bool TryGetOrmColumnSqlDbType(int ordinal, out SqlDbType sqlDbType, out Type? fieldType)
        {
            TdsColumnMetadataToken? metaData = _metaData;
            if (metaData is null)
            {
                sqlDbType = default;
                fieldType = null;
                return false;
            }
            int ro = ResolveOrmColumnOrdinal(ordinal);
            if ((uint)ro >= (uint)metaData.Length)
            {
                sqlDbType = default;
                fieldType = null;
                return false;
            }
            MetaType mt = metaData[ro].MetaType;
            sqlDbType = mt.SqlDbType;
            fieldType = mt.ClassType;
            return true;
        }

        /// <summary>
        /// Synchronously advances to the next row when all required TDS row tokens sit in the current buffer.
        /// Returns <see langword="false"/> without consuming row tokens if an async packet read or DONE processing is required.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadRowSyncFast(out bool hasRow)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null) != null)
            {
                hasRow = false;
                return false;
            }

            try
            {
                TdsParserStateObject? stateObj = _stateObj;
                TdsColumnMetadataToken? metaData = _metaData;
                if (!_isClosed && _parser != null && !_cancelAsyncOnCloseRequested
                    && !_fastReadPendingRowBuffer && !_haltRead && stateObj != null && stateObj._syncOverAsync && stateObj._partialHeaderBytesRead == 0
                    && _altRowStatus == ALTROWSTATUS.Null && metaData != null && metaData.Length > 0 && _data != null
                    && Statistics == null && !IsCommandBehavior(CommandBehavior.SequentialAccess)
                    && _lastColumnWithDataChunkRead == -1
                    && (_sharedState == null || !_sharedState._dataReady || WillHaveEnoughData(metaData.Length - 1)))
                {
#if DEBUG
                    try
                    {
                        stateObj._shouldHaveEnoughData = true;
#endif
                        if (_sharedState != null && _sharedState._dataReady)
                        {
                            CleanPartialReadReliable();
                        }

                        if (stateObj.IsRowTokenReady())
                        {
                            if (TryReadInternal(setTimeout: true, out hasRow) == TdsOperationStatus.Done)
                            {
                                if (!hasRow)
                                {
                                    return true;
                                }

                                if (WillHaveEnoughData(metaData.Length - 1))
                                {
                                    if (TryReadColumn(metaData.Length - 1, setTimeout: false) != TdsOperationStatus.Done)
                                    {
                                        throw SQL.SynchronousCallMayNotPend();
                                    }
                                    return true;
                                }

                                // Row token was consumed, but the row spans beyond the current packet;
                                // hand off to ReadAsync so column buffering runs asynchronously without blocking.
                                _fastReadPendingRowBuffer = true;
                                hasRow = false;
                                return false;
                            }
                        }
#if DEBUG
                    }
                    finally
                    {
                        stateObj._shouldHaveEnoughData = false;
                    }
#endif
                }

                hasRow = false;
                return false;
            }
            finally
            {
                System.Threading.Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
            }
        }
    }
}
