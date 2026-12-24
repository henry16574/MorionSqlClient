using System;
using System.ComponentModel;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>Zero-virtual-dispatch schema projection over a <see cref="SqlDataReader"/> for source-generated materializers.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct SqlOrmSchemaView
    {
        private readonly SqlDataReader _reader;

        /// <summary>Initializes a new <see cref="SqlOrmSchemaView"/> wrapping <paramref name="reader"/>.</summary>
        public SqlOrmSchemaView(SqlDataReader reader) => _reader = reader ?? throw new ArgumentNullException(nameof(reader));

        /// <summary>Gets the number of columns in the current result set.</summary>
        public int FieldCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reader.OrmFastFieldCount; }

        /// <summary>Gets an immutable schema cache token when the metadata is cached and free of hidden columns.</summary>
        public object? ImmutableSchemaToken { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reader.GetOrmImmutableSchemaToken(); }

        /// <summary>Gets the column name at <paramref name="ordinal"/> without virtual dispatch when buffered metadata is present.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string GetName(int ordinal) => _reader.OrmFastGetName(ordinal);
    }

    /// <summary>Zero-virtual-dispatch row accessor wrapping a <see cref="SqlDataReader"/> for fused buffered reads.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct SqlOrmRowAccessor
    {
        private readonly SqlDataReader _reader;

        /// <summary>Initializes a new <see cref="SqlOrmRowAccessor"/> wrapping <paramref name="reader"/>.</summary>
        public SqlOrmRowAccessor(SqlDataReader reader) => _reader = reader ?? throw new ArgumentNullException(nameof(reader));

        /// <summary>Gets the underlying <see cref="SqlDataReader"/>.</summary>
        public SqlDataReader Reader { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reader; }

        /// <summary>Gets an immutable schema cache token when the metadata is cached and free of hidden columns.</summary>
        public object? ImmutableSchemaToken { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reader.GetOrmImmutableSchemaToken(); }

        /// <summary>Gets the number of columns in the current result set.</summary>
        public int FieldCount { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _reader.OrmFastFieldCount; }

        /// <summary>Gets a <see cref="SqlOrmSchemaView"/> over the underlying reader.</summary>
        public SqlOrmSchemaView SchemaView { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => new(_reader); }

        /// <summary>Gets the column name at <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string GetName(int ordinal) => _reader.OrmFastGetName(ordinal);

        /// <summary>Determines whether the column at <paramref name="ordinal"/> is SQL <c>NULL</c>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsDBNull(int ordinal) => _reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf) ? buf.IsNull : _reader.IsDBNull(_reader.ResolveOrmColumnOrdinal(ordinal));

        /// <summary>Gets the boxed column value at <paramref name="ordinal"/> using the standard reader path.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public object GetValue(int ordinal) => _reader.GetValue(_reader.ResolveOrmColumnOrdinal(ordinal));

        /// <summary>Attempts to read a non-null <see cref="bool"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetBoolean(int ordinal, out bool value) => _reader.TryGetOrmBoolean(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="byte"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetByte(int ordinal, out byte value) => _reader.TryGetOrmByte(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="sbyte"/> from <paramref name="ordinal"/>.</summary>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetSByte(int ordinal, out sbyte value)
        {
            if (_reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.VariantInternalStorageType == SqlBuffer.StorageType.Byte ? checked((sbyte)buf.Byte) : ReadSByteSlow(buf);
                return true;
            }
            return TryGetSByteFallback(ordinal, out value);
        }

        /// <summary>Attempts to read a non-null <see cref="short"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetInt16(int ordinal, out short value) => _reader.TryGetOrmInt16(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="ushort"/> from <paramref name="ordinal"/>.</summary>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetUInt16(int ordinal, out ushort value)
        {
            if (_reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.VariantInternalStorageType == SqlBuffer.StorageType.Int16 ? checked((ushort)buf.Int16) : ReadUInt16Slow(buf);
                return true;
            }
            return TryGetUInt16Fallback(ordinal, out value);
        }

        /// <summary>Attempts to read a non-null <see cref="int"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetInt32(int ordinal, out int value) => _reader.TryGetOrmInt32(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="uint"/> from <paramref name="ordinal"/>.</summary>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetUInt32(int ordinal, out uint value)
        {
            if (_reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.VariantInternalStorageType == SqlBuffer.StorageType.Int32 ? checked((uint)buf.Int32) : ReadUInt32Slow(buf);
                return true;
            }
            return TryGetUInt32Fallback(ordinal, out value);
        }

        /// <summary>Attempts to read a non-null <see cref="long"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetInt64(int ordinal, out long value) => _reader.TryGetOrmInt64(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="ulong"/> from <paramref name="ordinal"/>.</summary>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetUInt64(int ordinal, out ulong value)
        {
            if (_reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = 0; return false; }
                value = buf.VariantInternalStorageType == SqlBuffer.StorageType.Int64 ? checked((ulong)buf.Int64) : ReadUInt64Slow(buf);
                return true;
            }
            return TryGetUInt64Fallback(ordinal, out value);
        }

        /// <summary>Attempts to read a non-null <see cref="float"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetFloat(int ordinal, out float value) => _reader.TryGetOrmFloat(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="double"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetDouble(int ordinal, out double value) => _reader.TryGetOrmDouble(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="decimal"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetDecimal(int ordinal, out decimal value) => _reader.TryGetOrmDecimal(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="string"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetString(int ordinal, [NotNullWhen(true)] out string? value) => _reader.TryGetOrmString(ordinal, out value);

        /// <summary>Attempts to read a non-null single <see cref="char"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetChar(int ordinal, out char value)
        {
            if (_reader.TryGetOrmString(ordinal, out string? s)) { value = s.Length > 0 ? s[0] : '\0'; return true; }
            value = '\0';
            return false;
        }

        /// <summary>Attempts to read a non-null <see cref="Guid"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetGuid(int ordinal, out Guid value) => _reader.TryGetOrmGuid(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="DateTime"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetDateTime(int ordinal, out DateTime value) => _reader.TryGetOrmDateTime(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="DateTimeOffset"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetDateTimeOffset(int ordinal, out DateTimeOffset value) => _reader.TryGetOrmDateTimeOffset(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="TimeSpan"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetTimeSpan(int ordinal, out TimeSpan value) => _reader.TryGetOrmTimeSpan(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="DateOnly"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetDateOnly(int ordinal, out DateOnly value)
        {
            if (_reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = default; return false; }
                value = buf.VariantInternalStorageType == SqlBuffer.StorageType.Date ? buf.DateOnly : ReadDateOnlySlow(buf);
                return true;
            }
            return TryGetDateOnlyFallback(ordinal, out value);
        }

        /// <summary>Attempts to read a non-null <see cref="TimeOnly"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetTimeOnly(int ordinal, out TimeOnly value)
        {
            if (_reader.TryPrepareOrmColumn(ordinal, out SqlBuffer? buf))
            {
                if (buf.IsNull) { value = default; return false; }
                value = buf.VariantInternalStorageType == SqlBuffer.StorageType.Time ? buf.TimeOnly : ReadTimeOnlySlow(buf);
                return true;
            }
            return TryGetTimeOnlyFallback(ordinal, out value);
        }

        /// <summary>Attempts to read a non-null <see cref="byte"/>[] from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetBytes(int ordinal, [NotNullWhen(true)] out byte[]? value) => _reader.TryGetOrmBytes(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="SqlJson"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetSqlJson(int ordinal, [NotNullWhen(true)] out SqlJson? value) => _reader.TryGetOrmSqlJson(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="SqlXml"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetSqlXml(int ordinal, [NotNullWhen(true)] out SqlXml? value) => _reader.TryGetOrmSqlXml(ordinal, out value);

        /// <summary>Attempts to read a non-null <see cref="SqlVector{T}"/> from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetVector<T>(int ordinal, out SqlVector<T> value) where T : unmanaged => _reader.TryGetOrmVector(ordinal, out value);

        /// <summary>Attempts to read a non-null enum backing integer or string from <paramref name="ordinal"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetEnumValue(int ordinal, out string? strVal, out long intVal, out bool isString) => _reader.TryGetOrmEnumValue(ordinal, out strVal, out intVal, out isString);

        /// <summary>Attempts to read a non-null unsigned 64-bit enum backing value or string from <paramref name="ordinal"/>.</summary>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetEnumValueUInt64(int ordinal, out string? strVal, out ulong uintVal, out bool isString) => _reader.TryGetOrmEnumValueUInt64(ordinal, out strVal, out uintVal, out isString);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static sbyte ReadSByteSlow(SqlBuffer buf) => buf.VariantInternalStorageType switch
        { SqlBuffer.StorageType.Int16 => checked((sbyte)buf.Int16), SqlBuffer.StorageType.Int32 => checked((sbyte)buf.Int32), _ => Convert.ToSByte(buf.Value, CultureInfo.InvariantCulture) };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ushort ReadUInt16Slow(SqlBuffer buf) => buf.VariantInternalStorageType switch
        { SqlBuffer.StorageType.Byte => buf.Byte, SqlBuffer.StorageType.Int32 => checked((ushort)buf.Int32), _ => Convert.ToUInt16(buf.Value, CultureInfo.InvariantCulture) };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint ReadUInt32Slow(SqlBuffer buf) => buf.VariantInternalStorageType switch
        { SqlBuffer.StorageType.Int64 => checked((uint)buf.Int64), SqlBuffer.StorageType.Int16 => checked((uint)buf.Int16), SqlBuffer.StorageType.Byte => buf.Byte, _ => Convert.ToUInt32(buf.Value, CultureInfo.InvariantCulture) };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong ReadUInt64Slow(SqlBuffer buf) => buf.VariantInternalStorageType switch
        { SqlBuffer.StorageType.Int32 => checked((ulong)buf.Int32), SqlBuffer.StorageType.Int16 => checked((ulong)buf.Int16), SqlBuffer.StorageType.Byte => buf.Byte, _ => Convert.ToUInt64(buf.Value, CultureInfo.InvariantCulture) };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DateOnly ReadDateOnlySlow(SqlBuffer buf) => buf.VariantInternalStorageType switch
        {
            SqlBuffer.StorageType.DateTime or SqlBuffer.StorageType.DateTime2 => DateOnly.FromDateTime(buf.DateTime),
            SqlBuffer.StorageType.DateTimeOffset => DateOnly.FromDateTime(buf.DateTimeOffset.DateTime),
            SqlBuffer.StorageType.String or SqlBuffer.StorageType.Json or SqlBuffer.StorageType.SqlCachedBuffer => DateOnly.Parse(buf.String, CultureInfo.InvariantCulture),
            _ => SqlOrmRuntime.ConvertScalar<DateOnly>(buf.Value),
        };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static TimeOnly ReadTimeOnlySlow(SqlBuffer buf) => buf.VariantInternalStorageType switch
        {
            SqlBuffer.StorageType.DateTime or SqlBuffer.StorageType.DateTime2 => TimeOnly.FromDateTime(buf.DateTime),
            SqlBuffer.StorageType.DateTimeOffset => TimeOnly.FromDateTime(buf.DateTimeOffset.DateTime),
            SqlBuffer.StorageType.String or SqlBuffer.StorageType.Json or SqlBuffer.StorageType.SqlCachedBuffer => TimeOnly.Parse(buf.String, CultureInfo.InvariantCulture),
            _ => SqlOrmRuntime.ConvertScalar<TimeOnly>(buf.Value),
        };

        [MethodImpl(MethodImplOptions.NoInlining)] private bool TryGetSByteFallback(int ordinal, out sbyte value) { int col = _reader.ResolveOrmColumnOrdinal(ordinal); if (_reader.IsDBNull(col)) { value = 0; return false; } value = Convert.ToSByte(_reader.GetValue(col), CultureInfo.InvariantCulture); return true; }
        [MethodImpl(MethodImplOptions.NoInlining)] private bool TryGetUInt16Fallback(int ordinal, out ushort value) { int col = _reader.ResolveOrmColumnOrdinal(ordinal); if (_reader.IsDBNull(col)) { value = 0; return false; } value = Convert.ToUInt16(_reader.GetValue(col), CultureInfo.InvariantCulture); return true; }
        [MethodImpl(MethodImplOptions.NoInlining)] private bool TryGetUInt32Fallback(int ordinal, out uint value) { int col = _reader.ResolveOrmColumnOrdinal(ordinal); if (_reader.IsDBNull(col)) { value = 0; return false; } value = Convert.ToUInt32(_reader.GetValue(col), CultureInfo.InvariantCulture); return true; }
        [MethodImpl(MethodImplOptions.NoInlining)] private bool TryGetUInt64Fallback(int ordinal, out ulong value) { int col = _reader.ResolveOrmColumnOrdinal(ordinal); if (_reader.IsDBNull(col)) { value = 0; return false; } value = Convert.ToUInt64(_reader.GetValue(col), CultureInfo.InvariantCulture); return true; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryGetDateOnlyFallback(int ordinal, out DateOnly value)
        {
            int col = _reader.ResolveOrmColumnOrdinal(ordinal);
            if (_reader.IsDBNull(col)) { value = default; return false; }
            Type? ft = _reader.GetFieldType(col);
            value = ft == typeof(string) ? DateOnly.Parse(_reader.GetString(col), CultureInfo.InvariantCulture)
                : ft == typeof(DateTimeOffset) ? DateOnly.FromDateTime(_reader.GetDateTimeOffset(col).DateTime)
                : ft is null || ft == typeof(DateTime) ? DateOnly.FromDateTime(_reader.GetDateTime(col))
                : SqlOrmRuntime.ConvertScalar<DateOnly>(_reader.GetValue(col));
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryGetTimeOnlyFallback(int ordinal, out TimeOnly value)
        {
            int col = _reader.ResolveOrmColumnOrdinal(ordinal);
            if (_reader.IsDBNull(col)) { value = default; return false; }
            Type? ft = _reader.GetFieldType(col);
            value = ft == typeof(string) ? TimeOnly.Parse(_reader.GetString(col), CultureInfo.InvariantCulture)
                : ft == typeof(DateTime) ? TimeOnly.FromDateTime(_reader.GetDateTime(col))
                : ft == typeof(DateTimeOffset) ? TimeOnly.FromDateTime(_reader.GetDateTimeOffset(col).DateTime)
                : ft is null || ft == typeof(TimeSpan) ? TimeOnly.FromTimeSpan(_reader.GetTimeSpan(col))
                : SqlOrmRuntime.ConvertScalar<TimeOnly>(_reader.GetValue(col));
            return true;
        }
    }
}
