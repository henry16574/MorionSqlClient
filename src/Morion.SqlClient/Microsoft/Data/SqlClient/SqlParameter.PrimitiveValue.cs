// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlParameter
    {
        internal enum ParameterPrimitiveKind : byte
        {
            None = 0,
            Bool = 1,
            Byte = 2,
            Int16 = 3,
            Int32 = 4,
            Int64 = 5,
            Float = 6,
            Double = 7,
            Decimal = 8,
            Guid = 9,
            DateTime = 10,
            DateTimeOffset = 11,
            TimeSpan = 12,
            DateOnly = 13,
            TimeOnly = 14,
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct PrimitiveStorage
        {
            [FieldOffset(0)] internal bool Bool;
            [FieldOffset(0)] internal byte Byte;
            [FieldOffset(0)] internal short Int16;
            [FieldOffset(0)] internal int Int32;
            [FieldOffset(0)] internal long Int64;
            [FieldOffset(0)] internal float Float;
            [FieldOffset(0)] internal double Double;
            [FieldOffset(0)] internal decimal Decimal;
            [FieldOffset(0)] internal Guid Guid;
            [FieldOffset(0)] internal DateTime DateTime;
            [FieldOffset(0)] internal TimeSpan TimeSpan;
            [FieldOffset(0)] internal DateOnly DateOnly;
            [FieldOffset(0)] internal TimeOnly TimeOnly;
            [FieldOffset(0)] internal long DateTimeOffsetTicks;
            [FieldOffset(8)] internal short DateTimeOffsetMinutes;
        }

        private static readonly string[] s_asciiChars = CreateAsciiCharStrings();

        private PrimitiveStorage _primitive;
        private ParameterPrimitiveKind _primitiveKind;

        internal bool HasUnboxedPrimitive => _primitiveKind != ParameterPrimitiveKind.None;

        internal ParameterPrimitiveKind PrimitiveKind => _primitiveKind;

        private static string[] CreateAsciiCharStrings()
        {
            var arr = new string[128];
            for (int i = 0; i < arr.Length; i++)
            {
                arr[i] = ((char)i).ToString();
            }
            return arr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static string GetCachedAsciiCharString(char c) =>
            (uint)c < (uint)s_asciiChars.Length ? s_asciiChars[c] : c.ToString();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrepareUnboxedWrite(ParameterPrimitiveKind kind)
        {
            if (_metaType is null && _primitiveKind != kind)
            {
                _internalMetaType = null;
                _metadataVersion++;
            }
            _value = null;
            _sqlBufferReturnValue = null;
            _coercedValue = null;
            _valueAsINullable = null;
            _udtLoadError = null;
            _actualSize = -1;
            _primitiveKind = kind;
            _flags &= ~(SqlParameterFlags.IsSqlParameterSqlType | SqlParameterFlags.IsNull | SqlParameterFlags.CoercedValueIsSqlType | SqlParameterFlags.CoercedValueIsDataFeed);
        }

        internal void SetPrimitiveBool(bool value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Bool); _primitive.Bool = value; }
        internal void SetPrimitiveByte(byte value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Byte); _primitive.Byte = value; }
        internal void SetPrimitiveInt16(short value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Int16); _primitive.Int16 = value; }
        internal void SetPrimitiveInt32(int value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Int32); _primitive.Int32 = value; }
        internal void SetPrimitiveInt64(long value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Int64); _primitive.Int64 = value; }
        internal void SetPrimitiveFloat(float value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Float); _primitive.Float = value; }
        internal void SetPrimitiveDouble(double value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Double); _primitive.Double = value; }
        internal void SetPrimitiveDecimal(decimal value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Decimal); _primitive.Decimal = value; }
        internal void SetPrimitiveGuid(Guid value) { PrepareUnboxedWrite(ParameterPrimitiveKind.Guid); _primitive.Guid = value; }
        internal void SetPrimitiveDateTime(DateTime value) { PrepareUnboxedWrite(ParameterPrimitiveKind.DateTime); _primitive.DateTime = value; }
        internal void SetPrimitiveDateTimeOffset(DateTimeOffset value)
        {
            PrepareUnboxedWrite(ParameterPrimitiveKind.DateTimeOffset);
            _primitive.DateTimeOffsetTicks = value.Ticks;
            _primitive.DateTimeOffsetMinutes = (short)value.Offset.TotalMinutes;
        }
        internal void SetPrimitiveTimeSpan(TimeSpan value) { PrepareUnboxedWrite(ParameterPrimitiveKind.TimeSpan); _primitive.TimeSpan = value; }
        internal void SetPrimitiveDateOnly(DateOnly value) { PrepareUnboxedWrite(ParameterPrimitiveKind.DateOnly); _primitive.DateOnly = value; }
        internal void SetPrimitiveTimeOnly(TimeOnly value) { PrepareUnboxedWrite(ParameterPrimitiveKind.TimeOnly); _primitive.TimeOnly = value; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ClearPrimitive() => _primitiveKind = ParameterPrimitiveKind.None;

        internal MetaType GetMetaTypeFromPrimitiveKind() => _primitiveKind switch
        {
            ParameterPrimitiveKind.Bool => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Bit, isMultiValued: false),
            ParameterPrimitiveKind.Byte => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.TinyInt, isMultiValued: false),
            ParameterPrimitiveKind.Int16 => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.SmallInt, isMultiValued: false),
            ParameterPrimitiveKind.Int32 => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Int, isMultiValued: false),
            ParameterPrimitiveKind.Int64 => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.BigInt, isMultiValued: false),
            ParameterPrimitiveKind.Float => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Real, isMultiValued: false),
            ParameterPrimitiveKind.Double => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Float, isMultiValued: false),
            ParameterPrimitiveKind.Decimal => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Decimal, isMultiValued: false),
            ParameterPrimitiveKind.Guid => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.UniqueIdentifier, isMultiValued: false),
            ParameterPrimitiveKind.DateTime => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.DateTime2, isMultiValued: false),
            ParameterPrimitiveKind.DateTimeOffset => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.DateTimeOffset, isMultiValued: false),
            ParameterPrimitiveKind.TimeSpan => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Time, isMultiValued: false),
            ParameterPrimitiveKind.DateOnly => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Date, isMultiValued: false),
            ParameterPrimitiveKind.TimeOnly => MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Time, isMultiValued: false),
            _ => MetaType.GetDefaultMetaType(),
        };

        internal object? GetPrimitiveSqlValue() => _primitiveKind switch
        {
            ParameterPrimitiveKind.Bool => new SqlBoolean(_primitive.Bool),
            ParameterPrimitiveKind.Byte => new SqlByte(_primitive.Byte),
            ParameterPrimitiveKind.Int16 => new SqlInt16(_primitive.Int16),
            ParameterPrimitiveKind.Int32 => new SqlInt32(_primitive.Int32),
            ParameterPrimitiveKind.Int64 => new SqlInt64(_primitive.Int64),
            ParameterPrimitiveKind.Float => new SqlSingle(_primitive.Float),
            ParameterPrimitiveKind.Double => new SqlDouble(_primitive.Double),
            ParameterPrimitiveKind.Decimal => new SqlDecimal(_primitive.Decimal),
            ParameterPrimitiveKind.Guid => new SqlGuid(_primitive.Guid),
            ParameterPrimitiveKind.DateTime => GetMetaTypeOnly().SqlDbType is SqlDbType.Date or SqlDbType.DateTime2
                ? _primitive.DateTime
                : new SqlDateTime(_primitive.DateTime),
            ParameterPrimitiveKind.DateTimeOffset => new DateTimeOffset(_primitive.DateTimeOffsetTicks, TimeSpan.FromMinutes(_primitive.DateTimeOffsetMinutes)),
            ParameterPrimitiveKind.TimeSpan => _primitive.TimeSpan,
            ParameterPrimitiveKind.DateOnly => _primitive.DateOnly,
            ParameterPrimitiveKind.TimeOnly => _primitive.TimeOnly,
            _ => null,
        };

        /// <summary>Sets the parameter value to an unboxed <see cref="bool"/> without heap allocation.</summary>
        public void SetValue(bool value) => SetPrimitiveBool(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="byte"/> without heap allocation.</summary>
        public void SetValue(byte value) => SetPrimitiveByte(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="short"/> without heap allocation.</summary>
        public void SetValue(short value) => SetPrimitiveInt16(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="int"/> without heap allocation.</summary>
        public void SetValue(int value) => SetPrimitiveInt32(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="long"/> without heap allocation.</summary>
        public void SetValue(long value) => SetPrimitiveInt64(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="float"/> without heap allocation.</summary>
        public void SetValue(float value) => SetPrimitiveFloat(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="double"/> without heap allocation.</summary>
        public void SetValue(double value) => SetPrimitiveDouble(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="decimal"/> without heap allocation.</summary>
        public void SetValue(decimal value) => SetPrimitiveDecimal(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="Guid"/> without heap allocation.</summary>
        public void SetValue(Guid value) => SetPrimitiveGuid(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="DateTime"/> without heap allocation.</summary>
        public void SetValue(DateTime value) => SetPrimitiveDateTime(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="DateTimeOffset"/> without heap allocation.</summary>
        public void SetValue(DateTimeOffset value) => SetPrimitiveDateTimeOffset(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="TimeSpan"/> without heap allocation.</summary>
        public void SetValue(TimeSpan value) => SetPrimitiveTimeSpan(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="DateOnly"/> without heap allocation.</summary>
        public void SetValue(DateOnly value) => SetPrimitiveDateOnly(value);

        /// <summary>Sets the parameter value to an unboxed <see cref="TimeOnly"/> without heap allocation.</summary>
        public void SetValue(TimeOnly value) => SetPrimitiveTimeOnly(value);

        internal object? BoxPrimitiveValue() => _primitiveKind switch
        {
            ParameterPrimitiveKind.Bool => _primitive.Bool ? s_boxedTrue : s_boxedFalse,
            ParameterPrimitiveKind.Byte => _primitive.Byte,
            ParameterPrimitiveKind.Int16 => _primitive.Int16,
            ParameterPrimitiveKind.Int32 => _primitive.Int32,
            ParameterPrimitiveKind.Int64 => _primitive.Int64,
            ParameterPrimitiveKind.Float => _primitive.Float,
            ParameterPrimitiveKind.Double => _primitive.Double,
            ParameterPrimitiveKind.Decimal => _primitive.Decimal,
            ParameterPrimitiveKind.Guid => _primitive.Guid,
            ParameterPrimitiveKind.DateTime => _primitive.DateTime,
            ParameterPrimitiveKind.DateTimeOffset => new DateTimeOffset(_primitive.DateTimeOffsetTicks, TimeSpan.FromMinutes(_primitive.DateTimeOffsetMinutes)),
            ParameterPrimitiveKind.TimeSpan => _primitive.TimeSpan,
            ParameterPrimitiveKind.DateOnly => _primitive.DateOnly,
            ParameterPrimitiveKind.TimeOnly => _primitive.TimeOnly,
            _ => null,
        };

        private static readonly object s_boxedTrue = true;
        private static readonly object s_boxedFalse = false;

        internal bool TryGetUnboxedDecimal(out decimal value)
        {
            if (_primitiveKind == ParameterPrimitiveKind.Decimal)
            {
                value = _primitive.Decimal;
                return true;
            }
            value = default;
            return false;
        }

        internal bool CanWriteUnboxed(MetaType mt) => TryGetUnboxedActualSize(mt, out _);

        internal bool TryGetUnboxedActualSize(MetaType mt, out int actualSize)
        {
            switch (_primitiveKind)
            {
                case ParameterPrimitiveKind.Bool when mt.SqlDbType == SqlDbType.Bit:
                case ParameterPrimitiveKind.Byte when mt.SqlDbType == SqlDbType.TinyInt:
                case ParameterPrimitiveKind.Int16 when mt.SqlDbType == SqlDbType.SmallInt:
                case ParameterPrimitiveKind.Int32 when mt.SqlDbType == SqlDbType.Int:
                case ParameterPrimitiveKind.Int64 when mt.SqlDbType == SqlDbType.BigInt:
                case ParameterPrimitiveKind.Float when mt.SqlDbType == SqlDbType.Real:
                case ParameterPrimitiveKind.Double when mt.SqlDbType == SqlDbType.Float:
                case ParameterPrimitiveKind.Guid when mt.SqlDbType == SqlDbType.UniqueIdentifier:
                    actualSize = mt.FixedLength;
                    return true;
                case ParameterPrimitiveKind.Decimal:
                    if (mt.SqlDbType == SqlDbType.Decimal)
                    {
                        actualSize = 17;
                        return true;
                    }
                    break;
                case ParameterPrimitiveKind.DateOnly:
                    if (mt.SqlDbType == SqlDbType.Date)
                    {
                        actualSize = 3;
                        return true;
                    }
                    break;
                case ParameterPrimitiveKind.DateTime:
                    if (mt.SqlDbType == SqlDbType.DateTime2)
                    {
                        actualSize = MetaType.GetTimeSizeFromScale(GetActualScale());
                        actualSize += 3;
                        return true;
                    }
                    break;
                case ParameterPrimitiveKind.DateTimeOffset:
                    if (mt.SqlDbType == SqlDbType.DateTimeOffset)
                    {
                        actualSize = MetaType.GetTimeSizeFromScale(GetActualScale());
                        actualSize += 5;
                        return true;
                    }
                    break;
                case ParameterPrimitiveKind.TimeSpan:
                case ParameterPrimitiveKind.TimeOnly:
                    if (mt.SqlDbType == SqlDbType.Time)
                    {
                        actualSize = MetaType.GetTimeSizeFromScale(GetActualScale());
                        return true;
                    }
                    break;
            }

            actualSize = 0;
            return false;
        }

        internal bool TryWriteUnboxedValue(TdsParser parser, MetaType mt, int actualSize, TdsParserStateObject stateObj)
        {
            switch (_primitiveKind)
            {
                case ParameterPrimitiveKind.Bool when mt.SqlDbType == SqlDbType.Bit:
                    stateObj.WriteByte(_primitive.Bool ? (byte)1 : (byte)0);
                    return true;
                case ParameterPrimitiveKind.Byte when mt.SqlDbType == SqlDbType.TinyInt:
                    stateObj.WriteByte(_primitive.Byte);
                    return true;
                case ParameterPrimitiveKind.Int16 when mt.SqlDbType == SqlDbType.SmallInt:
                    parser.WriteShort(_primitive.Int16, stateObj);
                    return true;
                case ParameterPrimitiveKind.Int32 when mt.SqlDbType == SqlDbType.Int:
                    parser.WriteInt(_primitive.Int32, stateObj);
                    return true;
                case ParameterPrimitiveKind.Int64 when mt.SqlDbType == SqlDbType.BigInt:
                    parser.WriteLong(_primitive.Int64, stateObj);
                    return true;
                case ParameterPrimitiveKind.Float when mt.SqlDbType == SqlDbType.Real:
                    parser.WriteFloat(_primitive.Float, stateObj);
                    return true;
                case ParameterPrimitiveKind.Double when mt.SqlDbType == SqlDbType.Float:
                    parser.WriteDouble(_primitive.Double, stateObj);
                    return true;
                case ParameterPrimitiveKind.Guid when mt.SqlDbType == SqlDbType.UniqueIdentifier:
                    TdsParser.WriteGuid(in _primitive.Guid, stateObj);
                    return true;
                case ParameterPrimitiveKind.DateOnly when mt.SqlDbType == SqlDbType.Date:
                    parser.WriteDate(_primitive.DateOnly.ToDateTime(TimeOnly.MinValue), stateObj);
                    return true;
                case ParameterPrimitiveKind.DateTime when mt.SqlDbType == SqlDbType.DateTime2:
                {
                    byte scale = GetActualScale();
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    parser.WriteDateTime2(_primitive.DateTime, scale, actualSize, stateObj);
                    return true;
                }
                case ParameterPrimitiveKind.DateTimeOffset when mt.SqlDbType == SqlDbType.DateTimeOffset:
                {
                    byte scale = GetActualScale();
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    parser.WriteDateTimeOffset(
                        new DateTimeOffset(_primitive.DateTimeOffsetTicks, TimeSpan.FromMinutes(_primitive.DateTimeOffsetMinutes)),
                        scale,
                        actualSize,
                        stateObj);
                    return true;
                }
                case ParameterPrimitiveKind.TimeSpan when mt.SqlDbType == SqlDbType.Time:
                {
                    byte scale = GetActualScale();
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    parser.WriteTime(_primitive.TimeSpan, scale, actualSize, stateObj);
                    return true;
                }
                case ParameterPrimitiveKind.TimeOnly when mt.SqlDbType == SqlDbType.Time:
                {
                    byte scale = GetActualScale();
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    parser.WriteTime(_primitive.TimeOnly.ToTimeSpan(), scale, actualSize, stateObj);
                    return true;
                }
                default:
                    return false;
            }
        }
    }
}
