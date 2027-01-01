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

        internal Type GetTypeFromStorageType(bool isSqlType)
        {
            if (isSqlType)
            {
                switch (_type)
                {
                    case StorageType.Empty:
                        return null;
                    case StorageType.Boolean:
                        return typeof(SqlBoolean);
                    case StorageType.Byte:
                        return typeof(SqlByte);
                    case StorageType.DateTime:
                        return typeof(SqlDateTime);
                    case StorageType.Decimal:
                        return typeof(SqlDecimal);
                    case StorageType.Double:
                        return typeof(SqlDouble);
                    case StorageType.Int16:
                        return typeof(SqlInt16);
                    case StorageType.Int32:
                        return typeof(SqlInt32);
                    case StorageType.Int64:
                        return typeof(SqlInt64);
                    case StorageType.Guid:
                        return typeof(SqlGuid);
                    case StorageType.Money:
                        return typeof(SqlMoney);
                    case StorageType.Single:
                        return typeof(SqlSingle);
                    case StorageType.String:
                        return typeof(SqlString);
                    case StorageType.SqlCachedBuffer:
                        return typeof(SqlString);
                    case StorageType.SqlBinary:
                    case StorageType.Vector:
                        return typeof(object);
                    case StorageType.SqlGuid:
                        return typeof(SqlGuid);
                    case StorageType.SqlXml:
                        return typeof(SqlXml);
                    case StorageType.Json:
                        return typeof(SqlJson);
                        // Time Date DateTime2 and DateTimeOffset have no direct Sql type to contain them
                }
            }
            else
            { //Is CLR Type
                switch (_type)
                {
                    case StorageType.Empty:
                        return null;
                    case StorageType.Boolean:
                        return typeof(bool);
                    case StorageType.Byte:
                        return typeof(byte);
                    case StorageType.DateTime:
                        return typeof(DateTime);
                    case StorageType.Decimal:
                        return typeof(decimal);
                    case StorageType.Double:
                        return typeof(double);
                    case StorageType.Int16:
                        return typeof(short);
                    case StorageType.Int32:
                        return typeof(int);
                    case StorageType.Int64:
                        return typeof(long);
                    case StorageType.Guid:
                        return typeof(Guid);
                    case StorageType.Money:
                        return typeof(decimal);
                    case StorageType.Single:
                        return typeof(float);
                    case StorageType.String:
                        return typeof(string);
                    case StorageType.SqlBinary:
                        return typeof(byte[]);
                    case StorageType.SqlCachedBuffer:
                        return typeof(string);
                    case StorageType.SqlGuid:
                        return typeof(Guid);
                    case StorageType.SqlXml:
                        return typeof(string);
                    case StorageType.Date:
                        return typeof(DateTime);
                    case StorageType.DateTime2:
                        return typeof(DateTime);
                    case StorageType.DateTimeOffset:
                        return typeof(DateTimeOffset);
                    case StorageType.Json:
                        return typeof(string);
                    case StorageType.Vector:
                        return typeof(byte[]);
#if NET
                    case StorageType.Time:
                        return typeof(TimeOnly);
#endif
                }
            }

            return null; // need to return the value as an object of some CLS type
        }

        internal static SqlBuffer[] CreateBufferArray(int length)
        {
            SqlBuffer[] buffers = new SqlBuffer[length];
            for (int i = 0; i < buffers.Length; ++i)
            {
                buffers[i] = new SqlBuffer();
            }
            return buffers;
        }

        internal static SqlBuffer[] CloneBufferArray(SqlBuffer[] values)
        {
            SqlBuffer[] copy = new SqlBuffer[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                copy[i] = new SqlBuffer(values[i]);
            }
            return copy;
        }

        internal static void Clear(SqlBuffer[] values)
        {
            if (values != null)
            {
                for (int i = 0; i < values.Length; ++i)
                {
                    values[i].Clear();
                }
            }
        }

        internal void Clear()
        {
            _isNull = false;
            _isSmallMoney = false;
            _type = StorageType.Empty;
            _object = null;
            _sliceLength = -1;
        }

        #if NETFRAMEWORK
        internal void SetToDate(DateTime date)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");

            _type = StorageType.Date;
            _value._int32 = date.Subtract(DateTime.MinValue).Days;
            _isNull = false;
        }
#endif

        internal void SetVectorInfo(int elementCount, byte elementType, bool isNull)
        {
            _value._vectorInfo._elementCount = elementCount;
            _value._vectorInfo._elementType = elementType;
            _type = StorageType.Vector;
            _isNull = isNull;
        }

        internal void SetToVector(byte[] value, int elementCount, byte elementType)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = value;
            _sliceLength = -1;
            _value._vectorInfo._elementCount = elementCount;
            _value._vectorInfo._elementType = elementType;
            _type = StorageType.Vector;
            _isNull = false;
        }

        internal void SetToVectorSlice(byte[] scratchBuffer, int sliceLength, int elementCount, byte elementType)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = scratchBuffer;
            _sliceLength = sliceLength;
            _value._vectorInfo._elementCount = elementCount;
            _value._vectorInfo._elementType = elementType;
            _type = StorageType.Vector;
            _isNull = false;
        }

        internal void SetToVectorTyped(object typedElements, int elementCount, byte elementType)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = typedElements;
            _value._vectorInfo._elementCount = elementCount;
            _value._vectorInfo._elementType = elementType;
            _type = StorageType.Vector;
            _isNull = false;
        }

        internal void SetToDateTime(int daypart, int timepart)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _value._dateTimeInfo._daypart = daypart;
            _value._dateTimeInfo._timepart = timepart;
            _type = StorageType.DateTime;
            _isNull = false;
        }

#if NETFRAMEWORK
        internal void SetToDateTime2(DateTime dateTime, byte scale)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");

            _type = StorageType.DateTime2;
            _value._dateTime2Info._timeInfo._ticks = dateTime.TimeOfDay.Ticks;
            _value._dateTime2Info._timeInfo._scale = scale;
            _value._dateTime2Info._date = dateTime.Subtract(DateTime.MinValue).Days;
            _isNull = false;
        }
#endif

        internal void SetToDecimal(byte precision, byte scale, bool positive, ReadOnlySpan<int> bits)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _value._numericInfo._precision = precision;
            _value._numericInfo._scale = scale;
            _value._numericInfo._positive = positive;
            _value._numericInfo._data1 = bits[0];
            _value._numericInfo._data2 = bits[1];
            _value._numericInfo._data3 = bits[2];
            _value._numericInfo._data4 = bits[3];
            _type = StorageType.Decimal;
            _isNull = false;
        }

        internal void SetToMoney(long value, bool isSmallMoney = false)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _value._int64 = value;
            _type = StorageType.Money;
            _isNull = false;
            _isSmallMoney = isSmallMoney;
        }

        internal void SetToNullOfType(StorageType storageType)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _type = storageType;
            _isNull = true;
            _object = null;
        }

        internal void SetToString(string value)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = value;
            _type = StorageType.String;
            _isNull = false;
        }

        internal void SetToJson(byte[] value)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = value;
            _sliceLength = -1;
            _type = StorageType.Json;
            _isNull = false;
        }

        internal void SetToJsonSlice(byte[] scratchBuffer, int sliceLength)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = scratchBuffer;
            _sliceLength = sliceLength;
            _type = StorageType.Json;
            _isNull = false;
        }

        internal void SetToJson(string value)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            _object = value;
            _type = StorageType.Json;
            _isNull = false;
        }

        internal void SetToDate(ReadOnlySpan<byte> bytes)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");

            _type = StorageType.Date;
            _value._int32 = GetDateFromByteArray(bytes);
            _isNull = false;
        }

        internal void SetToTime(ReadOnlySpan<byte> bytes, byte scale, byte denormalizedScale)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");

            _type = StorageType.Time;
            FillInTimeInfo(ref _value._timeInfo, bytes, scale, denormalizedScale);
            _isNull = false;
        }

        internal void SetToTime(TimeSpan timeSpan, byte scale)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");

            _type = StorageType.Time;
            _value._timeInfo._ticks = timeSpan.Ticks;
            _value._timeInfo._scale = scale;
            _isNull = false;
        }

        internal void SetToDateTime2(ReadOnlySpan<byte> bytes, byte scale, byte denormalizedScale)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            int length = bytes.Length;
            _type = StorageType.DateTime2;
            FillInTimeInfo(ref _value._dateTime2Info._timeInfo, bytes.Slice(0, length - 3), scale, denormalizedScale); // remaining 3 bytes is for date
            _value._dateTime2Info._date = GetDateFromByteArray(bytes.Slice(length - 3)); // 3 bytes for date
            _isNull = false;
        }

        internal void SetToDateTimeOffset(ReadOnlySpan<byte> bytes, byte scale, byte denormalizedScale)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");
            int length = bytes.Length;
            _type = StorageType.DateTimeOffset;
            FillInTimeInfo(ref _value._dateTimeOffsetInfo._dateTime2Info._timeInfo, bytes.Slice(0, length - 5), scale, denormalizedScale); // remaining 5 bytes are for date and offset
            _value._dateTimeOffsetInfo._dateTime2Info._date = GetDateFromByteArray(bytes.Slice(length - 5)); // 3 bytes for date
            _value._dateTimeOffsetInfo._offset = (short)(bytes[length - 2] + (bytes[length - 1] << 8)); // 2 bytes for offset (Int16)
            _isNull = false;
        }

        internal void SetToDateTimeOffset(DateTimeOffset dateTimeOffset, byte scale)
        {
            Debug.Assert(IsEmpty, "setting value a second time?");

            _type = StorageType.DateTimeOffset;
            DateTime utcDateTime = dateTimeOffset.UtcDateTime; // timeInfo stores the utc datetime of a datatimeoffset
            _value._dateTimeOffsetInfo._dateTime2Info._timeInfo._ticks = utcDateTime.TimeOfDay.Ticks;
            _value._dateTimeOffsetInfo._dateTime2Info._timeInfo._scale = scale;
            _value._dateTimeOffsetInfo._dateTime2Info._date = utcDateTime.Subtract(DateTime.MinValue).Days;
            _value._dateTimeOffsetInfo._offset = (short)dateTimeOffset.Offset.TotalMinutes;
            _isNull = false;
        }

        private static void FillInTimeInfo(ref TimeInfo timeInfo, ReadOnlySpan<byte> timeBytes, byte scale, byte denormalizedScale)
        {
            int length = timeBytes.Length;
            Debug.Assert(3 <= length && length <= 5, "invalid data length for timeInfo: " + length);
            Debug.Assert(0 <= scale && scale <= 7, "invalid scale: " + scale);
            Debug.Assert(0 <= denormalizedScale && denormalizedScale <= 7, "invalid denormalized scale: " + denormalizedScale);

            long tickUnits = timeBytes[0] + ((long)timeBytes[1] << 8) + ((long)timeBytes[2] << 16);
            if (length > 3)
            {
                tickUnits += ((long)timeBytes[3] << 24);
            }
            if (length > 4)
            {
                tickUnits += ((long)timeBytes[4] << 32);
            }
            timeInfo._ticks = tickUnits * TdsEnums.TICKS_FROM_SCALE[scale];

            // Once the deserialization has been completed using the value scale, we need to set the actual denormalized scale,
            // coming from the data type, on the original result, so that it has the proper scale setting.
            // This only applies for values that got serialized/deserialized for encryption. Otherwise, both scales should be equal.
            timeInfo._scale = denormalizedScale;
        }

        private static int GetDateFromByteArray(ReadOnlySpan<byte> buf)
        {
            byte thirdByte = buf[2]; // reordered to optimize JIT generated bounds checks to a single instance, review generated asm before changing
            return buf[0] + (buf[1] << 8) + (thirdByte << 16);
        }

        private void ThrowIfNull()
        {
            if (IsNull)
            {
                throw new SqlNullValueException();
            }
        }
        // [Field]As<T> method explanation:
        // these methods are used to bridge generic to non-generic access to value type fields on the storage struct
        // where typeof(T) == typeof(field)
        //   1) RyuJIT will recognize the pattern of (T)(object)T as being redundant and eliminate
        //   the T and object casts leaving T, so while this looks like it will put every value type instance in a box the
        //   generated assembly will be short and direct
        //   2) another jit may not recognize the pattern and should emit the code as seen. this will box and then unbox the
        //   value type which is no worse than the mechanism that this code replaces
        // where typeof(T) != typeof(field)
        //   the jit will emit all the cast operations as written. this will put the value into a box and then attempt to
        //   cast it, because it is an object no conversions are used and this will generate the desired InvalidCastException
        //   for example users cannot widen a short to an int preserving external expectations

        internal T ByteAs<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._byte;
        }

        internal T BooleanAs<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._boolean;
        }

        internal T Int32As<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._int32;
        }

        internal T Int16As<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._int16;
        }

        internal T Int64As<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._int64;
        }

        internal T DoubleAs<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._double;
        }

        internal T SingleAs<T>()
        {
            ThrowIfNull();
            return (T)(object)_value._single;
        }
    }
}
