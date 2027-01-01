// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;

namespace Microsoft.Data.SqlClient
{
    internal sealed partial class SqlBuffer
    {
        internal enum StorageType
        {
            Empty = 0,
            Boolean,
            Byte,
            DateTime,
            Decimal,
            Double,
            Int16,
            Int32,
            Int64,
            Guid,
            Money,
            Single,
            String,
            SqlBinary,
            SqlCachedBuffer,
            SqlGuid,
            SqlXml,
            Date,
            DateTime2,
            DateTimeOffset,
            Time,
            Json,
            Vector,
        }

        internal struct DateTimeInfo
        {
            // This is used to store DateTime
            internal int _daypart;
            internal int _timepart;
        }

        internal struct NumericInfo
        {
            // This is used to store Decimal data
            internal int _data1;
            internal int _data2;
            internal int _data3;
            internal int _data4;
            internal byte _precision;
            internal byte _scale;
            internal bool _positive;
        }

        internal struct TimeInfo
        {
            internal long _ticks;
            internal byte _scale;
        }

        internal struct DateTime2Info
        {
            internal int _date;
            internal TimeInfo _timeInfo;
        }

        internal struct DateTimeOffsetInfo
        {
            internal DateTime2Info _dateTime2Info;
            internal short _offset;
        }

        internal struct VectorInfo
        {
            internal int _elementCount;
            internal byte _elementType;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct Storage
        {
            [FieldOffset(0)]
            internal bool _boolean;
            [FieldOffset(0)]
            internal byte _byte;
            [FieldOffset(0)]
            internal DateTimeInfo _dateTimeInfo;
            [FieldOffset(0)]
            internal double _double;
            [FieldOffset(0)]
            internal NumericInfo _numericInfo;
            [FieldOffset(0)]
            internal short _int16;
            [FieldOffset(0)]
            internal int _int32;
            [FieldOffset(0)]
            internal long _int64;     // also used to store Money, UtcDateTime, Date , and Time
            [FieldOffset(0)]
            internal Guid _guid;
            [FieldOffset(0)]
            internal float _single;
            [FieldOffset(0)]
            internal TimeInfo _timeInfo;
            [FieldOffset(0)]
            internal DateTime2Info _dateTime2Info;
            [FieldOffset(0)]
            internal DateTimeOffsetInfo _dateTimeOffsetInfo;
            [FieldOffset(0)]
            internal VectorInfo _vectorInfo;
        }

        private bool _isNull;
        private bool _isSmallMoney;
        private StorageType _type;
        private Storage _value;
        private object _object;    // String, SqlBinary, SqlCachedBuffer, SqlGuid, SqlString, SqlXml
        private int _sliceLength = -1; // >= 0 when _object references a reader-owned pooled scratch buffer

        internal SqlBuffer()
        {
        }

        private SqlBuffer(SqlBuffer value)
        { // Clone
            // value types
            _isNull = value._isNull;
            _isSmallMoney = value._isSmallMoney;
            _type = value._type;
            // ref types - should also be read only unless at some point we allow this data
            // to be mutable, then we will need to copy
            _value = value._value;
            if (value._sliceLength >= 0 && value._object is byte[] sliceBytes)
            {
                _object = sliceBytes.AsSpan(0, value._sliceLength).ToArray();
                _sliceLength = -1;
            }
            else
            {
                _object = value._object;
                _sliceLength = -1;
            }
        }

        internal bool IsEmpty => _type == StorageType.Empty;

        internal bool IsNull => _isNull;

        internal bool IsSmallMoney => _type == StorageType.Money && _isSmallMoney;

        internal StorageType VariantInternalStorageType => _type;

        internal Storage GetVectorInfo()
        {
            if (_type == StorageType.Vector)
            {
                return _value;
            }
            throw new InvalidOperationException();
        }

        internal bool Boolean
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Boolean == _type)
                {
                    return _value._boolean;
                }
                return (bool)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._boolean = value;
                _type = StorageType.Boolean;
                _isNull = false;
            }
        }

        internal byte Byte
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Byte == _type)
                {
                    return _value._byte;
                }
                return (byte)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._byte = value;
                _type = StorageType.Byte;
                _isNull = false;
            }
        }

        internal byte[] ByteArray
        {
            get
            {
                if (_type != StorageType.Vector)
                {
                    ThrowIfNull();
                }
                return SqlBinary.Value;
            }
        }

        internal byte[] ByteArrayInternal
        {
            get
            {
                if (_type == StorageType.SqlBinary)
                {
                    ThrowIfNull();
                    return (byte[])_object;
                }
                if (_type == StorageType.Vector)
                {
                    if (IsNull)
                    {
                        return Array.Empty<byte>();
                    }
                    if (_object is byte[] raw)
                    {
                        if (_sliceLength >= 0)
                        {
                            return _sliceLength == 0 ? Array.Empty<byte>() : raw.AsSpan(0, _sliceLength).ToArray();
                        }
                        return raw;
                    }
                    if (_object is float[] floats)
                    {
                        return SqlVector<float>.BuildTdsPayloadFromElements(floats, _value._vectorInfo._elementType, sizeof(float));
                    }
#if NET
                    if (_object is Half[] halfs)
                    {
                        return SqlVector<Half>.BuildTdsPayloadFromElements(halfs, _value._vectorInfo._elementType, 2);
                    }
#endif
                    return (byte[])_object;
                }
                return SqlBinary.Value;
            }
        }

        internal DateTime DateTime
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Date == _type)
                {
                    return DateTime.MinValue.AddDays(_value._int32);
                }
                if (StorageType.DateTime2 == _type)
                {
                    return new DateTime(GetTicksFromDateTime2Info(_value._dateTime2Info));
                }
                if (StorageType.DateTime == _type)
                {
                    return SqlTypeWorkarounds.SqlDateTimeToDateTime(_value._dateTimeInfo._daypart, _value._dateTimeInfo._timepart);
                }
                return (DateTime)Value; // anything else we haven't thought of goes through boxing.
            }
        }

        #region Decimal
        internal decimal Decimal
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Decimal == _type)
                {
                    if (_value._numericInfo._data4 != 0 || _value._numericInfo._scale > 28)
                    {
                        // Only removing trailing zeros from a decimal part won't hit its value!
                        if (_value._numericInfo._scale > 0)
                        {
                            int zeroCnt = FindTrailingZerosAndPrec((uint)_value._numericInfo._data1, (uint)_value._numericInfo._data2,
                                                                   (uint)_value._numericInfo._data3, (uint)_value._numericInfo._data4,
                                                                   _value._numericInfo._scale, out int precision);

                            int minScale = _value._numericInfo._scale - zeroCnt; // minimum possible sacle after removing the trailing zeros.

                            if (zeroCnt > 0 && minScale <= 28 && precision <= 29)
                            {
                                SqlDecimal sqlValue = new(_value._numericInfo._precision, _value._numericInfo._scale, _value._numericInfo._positive,
                                                          _value._numericInfo._data1, _value._numericInfo._data2,
                                                          _value._numericInfo._data3, _value._numericInfo._data4);

                                int integral = precision - minScale;
                                int newPrec = 29;

                                if (integral != 1 && precision != 29)
                                {
                                    newPrec = 28;
                                }

                                try
                                {
                                    // Precision could be 28 or 29
                                    // ex: (precision == 29 && scale == 28)
                                    // valid:   (+/-)7.1234567890123456789012345678
                                    // invalid: (+/-)8.1234567890123456789012345678
                                    return SqlDecimal.ConvertToPrecScale(sqlValue, newPrec, newPrec - integral).Value;
                                }
                                catch (OverflowException)
                                {
                                    throw SQL.ConversionOverflow();
                                }
                            }
                        }
                        throw SQL.ConversionOverflow();
                    }
                    return new decimal(_value._numericInfo._data1, _value._numericInfo._data2, _value._numericInfo._data3, !_value._numericInfo._positive, _value._numericInfo._scale);
                }
                if (StorageType.Money == _type)
                {
                    long l = _value._int64;
                    bool isNegative = false;
                    if (l < 0)
                    {
                        isNegative = true;
                        l = -l;
                    }
                    return new decimal((int)(l & 0xffffffff), (int)(l >> 32), 0, isNegative, 4);
                }
                return (decimal)Value; // anything else we haven't thought of goes through boxing.
            }
        }

        /// <summary>
        /// Returns number of trailing zeros using the supplied parameters.
        /// </summary>
        /// <param name="data1">An 32-bit unsigned integer which will be combined with data2, data3, and data4</param>
        /// <param name="data2">An 32-bit unsigned integer which will be combined with data1, data3, and data4</param>
        /// <param name="data3">An 32-bit unsigned integer which will be combined with data1, data2, and data4</param>
        /// <param name="data4">An 32-bit unsigned integer which will be combined with data1, data2, and data3</param>
        /// <param name="scale">The number of decimal places</param>
        /// <param name="valuablePrecision">OUT |The number of digits without trailing zeros</param>
        /// <returns>Number of trailing zeros</returns>
        private static int FindTrailingZerosAndPrec(uint data1, uint data2, uint data3, uint data4, byte scale, out int valuablePrecision)
        {
            // Make local copy of data to avoid modifying input.
            Span<uint> rgulNumeric = stackalloc uint[4] { data1, data2, data3, data4 };
            int zeroCnt = 0;    //Number of trailing zero digits
            int precCnt = 0;    //Valuable precision
            uint uiRem = 0;     //Remainder of a division by 10
            int len = 4;        // Max possible items

            //Retrieve each digit from the lowest significant digit
            while (len > 1 || rgulNumeric[0] != 0)
            {
                SqlDecimalDivBy(rgulNumeric, ref len, 10, out uiRem);
                if (uiRem == 0 && precCnt == 0)
                {
                    zeroCnt++;
                }
                else
                {
                    precCnt++;
                }
            }

            if (uiRem == 0)
            {
                zeroCnt = scale;
            }

            // if scale of the number has not been reached, pad remaining number with zeros.
            if (zeroCnt + precCnt <= scale)
            {
                precCnt = scale - zeroCnt + 1;
            }
            valuablePrecision = precCnt;
            return zeroCnt;
        }

        /// <summary>
        /// Multi-precision one super-digit divide in place.
        /// U = U / D,
        /// R = U % D
        /// (Length of U can decrease)
        /// </summary>
        /// <param name="data">InOut | U</param>
        /// <param name="len">InOut | Number of items with non-zero value in U between 1 to 4</param>
        /// <param name="divisor">In     | D</param>
        /// <param name="remainder">Out    | R</param>
        private static void SqlDecimalDivBy(Span<uint> data, ref int len, uint divisor, out uint remainder)
        {
            uint uiCarry = 0;
            ulong ulAccum;
            ulong ulDivisor = (ulong)divisor;
            int iLen = len;

            while (iLen > 0)
            {
                iLen--;
                ulAccum = (((ulong)uiCarry) << 32) + (ulong)(data[iLen]);
                data[iLen] = (uint)(ulAccum / ulDivisor);
                uiCarry = (uint)(ulAccum - (ulong)data[iLen] * ulDivisor);  // (ULONG) (ulAccum % divisor)
            }
            remainder = uiCarry;

            // Normalize multi-precision number - remove leading zeroes
            while (len > 1 && data[len - 1] == 0)
            { len--; }
        }
        #endregion

        internal double Double
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Double == _type)
                {
                    return _value._double;
                }
                return (double)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._double = value;
                _type = StorageType.Double;
                _isNull = false;
            }
        }

        internal Guid Guid
        {
            get
            {
                ThrowIfNull();
                if (StorageType.Guid == _type)
                {
                    return _value._guid;
                }
                else if (StorageType.SqlGuid == _type)
                {
                    return ((SqlGuid)_object).Value;
                }
                return (Guid)Value;
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _type = StorageType.Guid;
                _value._guid = value;
                _isNull = false;
            }
        }

        internal short Int16
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Int16 == _type)
                {
                    return _value._int16;
                }
                return (short)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._int16 = value;
                _type = StorageType.Int16;
                _isNull = false;
            }
        }

        internal int Int32
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Int32 == _type)
                {
                    return _value._int32;
                }
                return (int)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._int32 = value;
                _type = StorageType.Int32;
                _isNull = false;
            }
        }

        internal long Int64
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Int64 == _type)
                {
                    return _value._int64;
                }
                return (long)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._int64 = value;
                _type = StorageType.Int64;
                _isNull = false;
            }
        }

        internal float Single
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Single == _type)
                {
                    return _value._single;
                }
                return (float)Value; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _value._single = value;
                _type = StorageType.Single;
                _isNull = false;
            }
        }

        internal string String
        {
            get
            {
                ThrowIfNull();
                if (_type == StorageType.Vector)
                {
                    return GetVectorString();
                }
                if (StorageType.String == _type)
                {
                    return (string)_object;
                }
                else if (_type == StorageType.Json)
                {
                    return GetJsonString();
                }
                else if (StorageType.SqlCachedBuffer == _type)
                {
                    return ((SqlCachedBuffer)(_object)).ToString();
                }
                return (string)Value; // anything else we haven't thought of goes through boxing.
            }
        }

        // use static list of format strings indexed by scale for perf
        private static readonly string[] s_sqlDateTimeOffsetFormatByScale = new string[] {
                "yyyy-MM-dd HH:mm:ss zzz",
                "yyyy-MM-dd HH:mm:ss.f zzz",
                "yyyy-MM-dd HH:mm:ss.ff zzz",
                "yyyy-MM-dd HH:mm:ss.fff zzz",
                "yyyy-MM-dd HH:mm:ss.ffff zzz",
                "yyyy-MM-dd HH:mm:ss.fffff zzz",
                "yyyy-MM-dd HH:mm:ss.ffffff zzz",
                "yyyy-MM-dd HH:mm:ss.fffffff zzz",
        };

        private static readonly string[] s_sqlDateTime2FormatByScale = new string[] {
                "yyyy-MM-dd HH:mm:ss",
                "yyyy-MM-dd HH:mm:ss.f",
                "yyyy-MM-dd HH:mm:ss.ff",
                "yyyy-MM-dd HH:mm:ss.fff",
                "yyyy-MM-dd HH:mm:ss.ffff",
                "yyyy-MM-dd HH:mm:ss.fffff",
                "yyyy-MM-dd HH:mm:ss.ffffff",
                "yyyy-MM-dd HH:mm:ss.fffffff",
        };

        private static readonly string[] s_sqlTimeFormatByScale = new string[] {
                "HH:mm:ss",
                "HH:mm:ss.f",
                "HH:mm:ss.ff",
                "HH:mm:ss.fff",
                "HH:mm:ss.ffff",
                "HH:mm:ss.fffff",
                "HH:mm:ss.ffffff",
                "HH:mm:ss.fffffff",
        };

        internal string SqlDateTimeString
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Date == _type)
                {
                    return DateTime.ToString("yyyy-MM-dd", DateTimeFormatInfo.InvariantInfo);
                }
                if (StorageType.Time == _type)
                {
                    byte scale = _value._timeInfo._scale;
                    return new DateTime(_value._timeInfo._ticks).ToString(s_sqlTimeFormatByScale[scale], DateTimeFormatInfo.InvariantInfo);
                }
                if (StorageType.DateTime2 == _type)
                {
                    byte scale = _value._dateTime2Info._timeInfo._scale;
                    return DateTime.ToString(s_sqlDateTime2FormatByScale[scale], DateTimeFormatInfo.InvariantInfo);
                }
                if (StorageType.DateTimeOffset == _type)
                {
                    DateTimeOffset dto = DateTimeOffset;
                    byte scale = _value._dateTimeOffsetInfo._dateTime2Info._timeInfo._scale;
                    return dto.ToString(s_sqlDateTimeOffsetFormatByScale[scale], DateTimeFormatInfo.InvariantInfo);
                }
                return (string)Value; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlString SqlDateTimeSqlString
        {
            get
            {
                if (StorageType.Date == _type ||
                    StorageType.Time == _type ||
                    StorageType.DateTime2 == _type ||
                    StorageType.DateTimeOffset == _type)
                {
                    if (IsNull)
                    {
                        return SqlString.Null;
                    }
                    return new SqlString(SqlDateTimeString);
                }
                return (SqlString)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal TimeSpan Time
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Time == _type)
                {
                    return new TimeSpan(_value._timeInfo._ticks);
                }

                return (TimeSpan)Value; // anything else we haven't thought of goes through boxing.
            }
        }

#if NET
        internal TimeOnly TimeOnly
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Time == _type)
                {
                    return new TimeOnly(_value._timeInfo._ticks);
                }

                return (TimeOnly)Value; // anything else we haven't thought of goes through boxing.
            }
        }

        internal DateOnly DateOnly
        {
            get
            {
                ThrowIfNull();

                if (StorageType.Date == _type)
                {
                    return DateOnly.MinValue.AddDays(_value._int32);
                }
                return (DateOnly)Value; // anything else we haven't thought of goes through boxing.
            }
        }
#endif

        internal DateTimeOffset DateTimeOffset
        {
            get
            {
                ThrowIfNull();

                if (StorageType.DateTimeOffset == _type)
                {
                    TimeSpan offset = new TimeSpan(0, _value._dateTimeOffsetInfo._offset, 0);
                    // datetime part presents time in UTC
                    return new DateTimeOffset(GetTicksFromDateTime2Info(_value._dateTimeOffsetInfo._dateTime2Info) + offset.Ticks, offset);
                }

                return (DateTimeOffset)Value; // anything else we haven't thought of goes through boxing.
            }
        }

        private static long GetTicksFromDateTime2Info(DateTime2Info dateTime2Info)
        {
            return (dateTime2Info._date * TimeSpan.TicksPerDay + dateTime2Info._timeInfo._ticks);
        }

        internal SqlBinary SqlBinary
        {
            get
            {
                if (_type == StorageType.SqlBinary)
                {
                    if (IsNull)
                    {
                        return SqlBinary.Null;
                    }
#if NET
                    return SqlBinary.WrapBytes((byte[])_object);
#else
                    return SqlTypeWorkarounds.ByteArrayToSqlBinary((byte[])_object);
#endif
                }
                if (_type == StorageType.Vector)
                {
                    if (IsNull)
                    {
                        return SqlBinary.Null;
                    }
                    byte[] bytes = ByteArrayInternal;
#if NET
                    return SqlBinary.WrapBytes(bytes);
#else
                    return SqlTypeWorkarounds.ByteArrayToSqlBinary(bytes);
#endif
                }
                return (SqlBinary)SqlValue; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _isNull = value.IsNull;
                _object = _isNull ? null : value.Value;
                _type = StorageType.SqlBinary;
            }
        }

        internal void SetToByteArrayDirect(byte[] value)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = value;
            _type = StorageType.SqlBinary;
            _isNull = value == null;
        }

        internal SqlBoolean SqlBoolean
        {
            get
            {
                if (StorageType.Boolean == _type)
                {
                    if (IsNull)
                    {
                        return SqlBoolean.Null;
                    }
                    return new SqlBoolean(_value._boolean);
                }
                return (SqlBoolean)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlByte SqlByte
        {
            get
            {
                if (StorageType.Byte == _type)
                {
                    if (IsNull)
                    {
                        return SqlByte.Null;
                    }
                    return new SqlByte(_value._byte);
                }
                return (SqlByte)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }
    }
}
