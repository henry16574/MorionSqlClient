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

        internal SqlCachedBuffer SqlCachedBuffer
        {
            get
            {
                if (StorageType.SqlCachedBuffer == _type)
                {
                    if (IsNull)
                    {
                        return SqlCachedBuffer.Null;
                    }
                    return (SqlCachedBuffer)_object;
                }
                return (SqlCachedBuffer)SqlValue; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _object = value;
                _type = StorageType.SqlCachedBuffer;
                _isNull = value.IsNull;
            }
        }

        internal SqlXml SqlXml
        {
            get
            {
                if (StorageType.SqlXml == _type)
                {
                    if (IsNull)
                    {
                        return SqlXml.Null;
                    }
                    return (SqlXml)_object;
                }
                return (SqlXml)SqlValue; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _object = value;
                _type = StorageType.SqlXml;
                _isNull = value.IsNull;
            }
        }

        internal SqlDateTime SqlDateTime
        {
            get
            {
                if (StorageType.DateTime == _type)
                {
                    if (IsNull)
                    {
                        return SqlDateTime.Null;
                    }
                    return new SqlDateTime(_value._dateTimeInfo._daypart, _value._dateTimeInfo._timepart);
                }
                return (SqlDateTime)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlDecimal SqlDecimal
        {
            get
            {
                if (StorageType.Decimal == _type)
                {
                    if (IsNull)
                    {
                        return SqlDecimal.Null;
                    }
                    return new SqlDecimal(_value._numericInfo._precision,
                                          _value._numericInfo._scale,
                                          _value._numericInfo._positive,
                                          _value._numericInfo._data1,
                                          _value._numericInfo._data2,
                                          _value._numericInfo._data3,
                                          _value._numericInfo._data4
                                          );
                }
                return (SqlDecimal)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlDouble SqlDouble
        {
            get
            {
                if (StorageType.Double == _type)
                {
                    if (IsNull)
                    {
                        return SqlDouble.Null;
                    }
                    return new SqlDouble(_value._double);
                }
                return (SqlDouble)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlGuid SqlGuid
        {
            get
            {
                if (StorageType.Guid == _type)
                {
                    return IsNull ? SqlGuid.Null : new SqlGuid(_value._guid);
                }
                else if (StorageType.SqlGuid == _type)
                {
                    return IsNull ? SqlGuid.Null : (SqlGuid)_object;
                }
                return (SqlGuid)SqlValue; // anything else we haven't thought of goes through boxing.
            }
            set
            {
                Debug.Assert(IsEmpty, "setting value a second time?");
                _object = value;
                _type = StorageType.SqlGuid;
                _isNull = value.IsNull;
            }
        }

        internal SqlInt16 SqlInt16
        {
            get
            {
                if (StorageType.Int16 == _type)
                {
                    if (IsNull)
                    {
                        return SqlInt16.Null;
                    }
                    return new SqlInt16(_value._int16);
                }
                return (SqlInt16)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlInt32 SqlInt32
        {
            get
            {
                if (StorageType.Int32 == _type)
                {
                    if (IsNull)
                    {
                        return SqlInt32.Null;
                    }
                    return new SqlInt32(_value._int32);
                }
                return (SqlInt32)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlInt64 SqlInt64
        {
            get
            {
                if (StorageType.Int64 == _type)
                {
                    if (IsNull)
                    {
                        return SqlInt64.Null;
                    }
                    return new SqlInt64(_value._int64);
                }
                return (SqlInt64)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlMoney SqlMoney
        {
            get
            {
                if (StorageType.Money == _type)
                {
                    if (IsNull)
                    {
                        return SqlMoney.Null;
                    }

                    #if NET
                    return SqlMoney.FromTdsValue(_value._int64);
                    #else
                    return SqlTypeWorkarounds.LongToSqlMoney(_value._int64);
                    #endif
                }
                return (SqlMoney)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlSingle SqlSingle
        {
            get
            {
                if (StorageType.Single == _type)
                {
                    if (IsNull)
                    {
                        return SqlSingle.Null;
                    }
                    return new SqlSingle(_value._single);
                }
                return (SqlSingle)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlString SqlString
        {
            get
            {
                if (_type is StorageType.String or StorageType.Json or StorageType.Vector)
                {
                    if (IsNull)
                    {
                        return SqlString.Null;
                    }
                    return new SqlString(String);
                }
                else if (StorageType.SqlCachedBuffer == _type)
                {
                    SqlCachedBuffer data = (SqlCachedBuffer)(_object);
                    if (data.IsNull)
                    {
                        return SqlString.Null;
                    }
                    return data.ToSqlString();
                }
                return (SqlString)SqlValue; // anything else we haven't thought of goes through boxing.
            }
        }

        internal SqlJson SqlJson => _type == StorageType.Json
            ? (IsNull ? SqlTypes.SqlJson.Null : new SqlJson(GetJsonString(), skipValidation: true))
            : (SqlJson)SqlValue;

        private string GetJsonString()
        {
            if (_object is byte[] utf8Json)
            {
                // Keep just one representation after a caller requests text.
                _object = _sliceLength >= 0
                    ? Encoding.UTF8.GetString(utf8Json, 0, _sliceLength)
                    : Encoding.UTF8.GetString(utf8Json);
                _sliceLength = -1;
            }
            return (string)_object;
        }

        internal byte[] GetJsonBytes()
        {
            Debug.Assert(_type == StorageType.Json);
            ThrowIfNull();
            // A caller can mutate its array without changing subsequent reads of the field.
            return _object is byte[] utf8Json
                ? (_sliceLength >= 0 ? utf8Json.AsSpan(0, _sliceLength).ToArray() : (byte[])utf8Json.Clone())
                : Encoding.UTF8.GetBytes((string)_object);
        }

        internal bool TryGetJsonUtf8Memory(out ReadOnlyMemory<byte> utf8Json)
        {
            if (_type == StorageType.Json && !_isNull && _sliceLength < 0 && _object is byte[] bytes)
            {
                utf8Json = new ReadOnlyMemory<byte>(bytes);
                return true;
            }
            utf8Json = default;
            return false;
        }

        internal bool TryGetJsonUtf8Span(out ReadOnlySpan<byte> utf8Json)
        {
            if (_type == StorageType.Json && !_isNull && _object is byte[] bytes)
            {
                utf8Json = _sliceLength >= 0 ? bytes.AsSpan(0, _sliceLength) : bytes.AsSpan();
                return true;
            }
            utf8Json = default;
            return false;
        }

        internal SqlVector<T> GetSqlVector<T>() where T : unmanaged
        {
            if (typeof(T) != typeof(float)
#if NET
                && typeof(T) != typeof(Half)
#endif
                )
            {
                throw SQL.VectorTypeNotSupported(typeof(T).FullName ?? typeof(T).Name);
            }

            if (_type is StorageType.Vector)
            {
                // The payload's base type may differ from T: a float16 column can be read as
                // a vector of single precision values, which is the only strongly typed form
                // available on .NET Framework. Validate the pairing before considering
                // nullness, so that the outcome depends on the column's base type rather than
                // on whether a particular row happens to be null.
                SqlVector<T>.ThrowIfNotConvertibleFrom(_value._vectorInfo._elementType);

                if (IsNull)
                {
                    return SqlVector<T>.CreateNullFromServer(_value._vectorInfo._elementCount);
                }

                if (_object is T[] typedArray)
                {
                    byte elemSize = (byte)(typeof(T) == typeof(float) ? sizeof(float) : 2);
                    return new SqlVector<T>(typedArray, _value._vectorInfo._elementType, elemSize);
                }
#if NET
                if (typeof(T) == typeof(float) && _object is Half[] halfArray)
                {
                    float[] widened = halfArray.Length == 0 ? Array.Empty<float>() : GC.AllocateUninitializedArray<float>(halfArray.Length);
                    for (int i = 0; i < halfArray.Length; i++)
                    {
                        widened[i] = (float)halfArray[i];
                    }
                    return (SqlVector<T>)(object)new SqlVector<float>(widened, (byte)MetaType.SqlVectorElementType.Float32, sizeof(float));
                }
#endif

                byte[] rawPayload = (byte[])_object;
                if (_sliceLength >= 0)
                {
                    ReadOnlySpan<byte> payload = rawPayload.AsSpan(0, _sliceLength);
                    if (payload.Length < TdsEnums.VECTOR_HEADER_SIZE || payload[0] != 0xA9 || payload[1] != 0x01)
                    {
                        throw ADP.InvalidVectorHeader();
                    }
                    int elemCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2));
                    byte sourceElemType = payload[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET];
                    SqlVector<T>.ThrowIfNotConvertibleFrom(sourceElemType);
                    int sourceElemSize = sourceElemType switch
                    {
                        (byte)MetaType.SqlVectorElementType.Float32 => sizeof(float),
                        (byte)MetaType.SqlVectorElementType.Float16 => 2,
                        _ => throw SQL.VectorTypeNotSupported(typeof(T).FullName),
                    };
                    if (payload.Length != TdsEnums.VECTOR_HEADER_SIZE + (long)elemCount * sourceElemSize)
                    {
                        throw ADP.InvalidVectorHeader();
                    }
                    byte targetElemType = typeof(T) == typeof(float)
                        ? (byte)MetaType.SqlVectorElementType.Float32
                        : (byte)MetaType.SqlVectorElementType.Float16;
                    byte targetElemSize = (byte)(typeof(T) == typeof(float) ? sizeof(float) : 2);
                    T[] owned = elemCount == 0 ? Array.Empty<T>() : GC.AllocateUninitializedArray<T>(elemCount);
                    if (!TryCopyVectorDirect(owned.AsSpan(), out _))
                    {
                        throw ADP.InvalidVectorHeader();
                    }
                    return new SqlVector<T>(owned, targetElemType, targetElemSize);
                }
                return SqlVector<T>.FromTdsPayload(rawPayload);
            }
            return (SqlVector<T>)SqlValue;
        }

        internal bool TryCopyVectorDirect<T>(Span<T> destination, out int elementsWritten) where T : unmanaged
        {
            if (typeof(T) != typeof(float)
#if NET
                && typeof(T) != typeof(Half)
#endif
                )
            {
                throw SQL.VectorTypeNotSupported(typeof(T).FullName ?? typeof(T).Name);
            }

            if (_type is not StorageType.Vector)
            {
                SqlVector<T> fallback = (SqlVector<T>)SqlValue;
                if (fallback.IsNull || destination.Length < fallback.Memory.Length)
                {
                    elementsWritten = 0;
                    return false;
                }
                fallback.Memory.Span.CopyTo(destination);
                elementsWritten = fallback.Memory.Length;
                return true;
            }

            SqlVector<T>.ThrowIfNotConvertibleFrom(_value._vectorInfo._elementType);
            if (IsNull)
            {
                elementsWritten = 0;
                return false;
            }

            if (_object is T[] typedArray)
            {
                if (destination.Length < typedArray.Length)
                {
                    elementsWritten = 0;
                    return false;
                }
                typedArray.AsSpan().CopyTo(destination);
                elementsWritten = typedArray.Length;
                return true;
            }

#if NET
            if (typeof(T) == typeof(float) && _object is Half[] halfArray)
            {
                if (destination.Length < halfArray.Length)
                {
                    elementsWritten = 0;
                    return false;
                }
                Span<float> destFloats = MemoryMarshal.Cast<T, float>(destination);
                for (int i = 0; i < halfArray.Length; i++)
                {
                    destFloats[i] = (float)halfArray[i];
                }
                elementsWritten = halfArray.Length;
                return true;
            }
#endif

            byte[] rawBytes = (byte[])_object;
            ReadOnlySpan<byte> payload = _sliceLength >= 0 ? rawBytes.AsSpan(0, _sliceLength) : rawBytes.AsSpan();
            if (payload.Length < TdsEnums.VECTOR_HEADER_SIZE || payload[0] != 0xA9 || payload[1] != 0x01)
            {
                throw ADP.InvalidVectorHeader();
            }

            int elemCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2));
            byte elemType = payload[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET];
            ReadOnlySpan<byte> body = payload.Slice(TdsEnums.VECTOR_HEADER_SIZE);

            if (elemType == (byte)MetaType.SqlVectorElementType.Float32 && typeof(T) == typeof(float))
            {
                if (body.Length != elemCount * sizeof(float))
                {
                    throw ADP.InvalidVectorHeader();
                }
                if (destination.Length < elemCount)
                {
                    elementsWritten = 0;
                    return false;
                }
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.Cast<byte, T>(body).CopyTo(destination);
                }
                else
                {
                    Span<float> destFloats = MemoryMarshal.Cast<T, float>(destination);
                    for (int i = 0, pos = 0; i < elemCount; i++, pos += sizeof(float))
                    {
                        destFloats[i] = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(pos));
                    }
                }
                elementsWritten = elemCount;
                return true;
            }

#if NET
            if (elemType == (byte)MetaType.SqlVectorElementType.Float16 && typeof(T) == typeof(Half))
            {
                if (body.Length != elemCount * 2)
                {
                    throw ADP.InvalidVectorHeader();
                }
                if (destination.Length < elemCount)
                {
                    elementsWritten = 0;
                    return false;
                }
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.Cast<byte, T>(body).CopyTo(destination);
                }
                else
                {
                    Span<Half> destHalfs = MemoryMarshal.Cast<T, Half>(destination);
                    for (int i = 0, pos = 0; i < elemCount; i++, pos += 2)
                    {
                        destHalfs[i] = BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos)));
                    }
                }
                elementsWritten = elemCount;
                return true;
            }
#endif

            if (elemType == (byte)MetaType.SqlVectorElementType.Float16 && typeof(T) == typeof(float))
            {
                if (body.Length != elemCount * 2)
                {
                    throw ADP.InvalidVectorHeader();
                }
                if (destination.Length < elemCount)
                {
                    elementsWritten = 0;
                    return false;
                }
                Span<float> destFloats = MemoryMarshal.Cast<T, float>(destination);
#if NET
                if (BitConverter.IsLittleEndian)
                {
                    ReadOnlySpan<Half> srcHalfs = MemoryMarshal.Cast<byte, Half>(body);
                    SqlVector<float>.WidenHalfSpanToSingle(srcHalfs, destFloats);
                }
                else
#endif
                {
                    for (int i = 0, pos = 0; i < elemCount; i++, pos += 2)
                    {
                        destFloats[i] = Float16Converter.ToSingle(BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos)));
                    }
                }
                elementsWritten = elemCount;
                return true;
            }

            throw SQL.VectorTypeNotSupported(typeof(T).FullName);
        }

        /// <summary>
        /// Renders a vector value as a JSON array.
        /// </summary>
        /// <remarks>
        /// float16 vectors are widened to single precision on .NET Framework, where
        /// <c>System.Half</c> is unavailable. Widening binary16 to binary32 is exact,
        /// so both frameworks produce identical output.
        /// </remarks>
        private string GetVectorString()
        {
            var elementType = (MetaType.SqlVectorElementType)_value._vectorInfo._elementType;
            switch (elementType)
            {
                case MetaType.SqlVectorElementType.Float32:
                    return GetSqlVector<float>().GetString();
                case MetaType.SqlVectorElementType.Float16:
                    #if NET
                    return GetSqlVector<Half>().GetString();
                    #else
                    return GetSqlVector<float>().GetString();
                    #endif
                default:
                    throw SQL.VectorTypeNotSupported(elementType.ToString());
            }
        }

        /// <summary>
        /// Returns a vector value as the type that best represents its base type on the
        /// current framework.
        /// </summary>
        /// <remarks>
        /// .NET Framework has no <c>System.Half</c>, so there is no faithful strongly
        /// typed representation of a float16 vector there. Rather than silently
        /// substituting a different base type, such values are surfaced as their JSON
        /// rendering, which is how they are already presented when the server does not
        /// negotiate float16 support. Callers that want a strongly typed value can
        /// explicitly request one via <see cref="SqlDataReader.GetSqlVector{T}(int)"/>.
        /// </remarks>
        internal object GetVectorValue()
        {
            var elementType = (MetaType.SqlVectorElementType)_value._vectorInfo._elementType;
            switch (elementType)
            {
                case MetaType.SqlVectorElementType.Float32:
                    return GetSqlVector<float>();
                case MetaType.SqlVectorElementType.Float16:
                    #if NET
                    return GetSqlVector<Half>();
                    #else
                    return GetVectorString();
                    #endif
                default:
                    throw SQL.VectorTypeNotSupported(elementType.ToString());
            }
        }

        /// <summary>
        /// The provider specific counterpart of <see cref="GetVectorValue"/>. It differs
        /// only where a float16 vector is surfaced as its JSON rendering, which is returned
        /// as a <see cref="SqlString"/> so that every provider specific value remains a
        /// type from <c>System.Data.SqlTypes</c>.
        /// </summary>
        internal object GetVectorSqlValue()
        {
            var elementType = (MetaType.SqlVectorElementType)_value._vectorInfo._elementType;
            switch (elementType)
            {
                case MetaType.SqlVectorElementType.Float32:
                    return GetSqlVector<float>();
                case MetaType.SqlVectorElementType.Float16:
                    #if NET
                    return GetSqlVector<Half>();
                    #else
                    return SqlString;
                    #endif
                default:
                    throw SQL.VectorTypeNotSupported(elementType.ToString());
            }
        }

        internal object SqlValue
        {
            get
            {
                switch (_type)
                {
                    case StorageType.Empty:
                        return DBNull.Value;
                    case StorageType.Boolean:
                        return SqlBoolean;
                    case StorageType.Byte:
                        return SqlByte;
                    case StorageType.DateTime:
                        return SqlDateTime;
                    case StorageType.Decimal:
                        return SqlDecimal;
                    case StorageType.Double:
                        return SqlDouble;
                    case StorageType.Int16:
                        return SqlInt16;
                    case StorageType.Int32:
                        return SqlInt32;
                    case StorageType.Int64:
                        return SqlInt64;
                    case StorageType.Guid:
                        return SqlGuid;
                    case StorageType.Money:
                        return SqlMoney;
                    case StorageType.Single:
                        return SqlSingle;
                    case StorageType.String:
                        return SqlString;
                    case StorageType.Json:
                        return SqlJson;
                    case StorageType.Vector:
                        return GetVectorSqlValue();
                    case StorageType.SqlCachedBuffer:
                        {
                            SqlCachedBuffer data = (SqlCachedBuffer)(_object);
                            if (data.IsNull)
                            {
                                return SqlXml.Null;
                            }
                            return data.ToSqlXml();
                        }

                    case StorageType.SqlBinary:
                        return SqlBinary;
                    case StorageType.SqlGuid:
                        return _object;

                    case StorageType.SqlXml:
                        if (_isNull)
                        {
                            return SqlXml.Null;
                        }
                        Debug.Assert(_object != null);
                        return (SqlXml)_object;

                    case StorageType.Date:
                    case StorageType.DateTime2:
                        if (_isNull)
                        {
                            return DBNull.Value;
                        }
                        return DateTime;

                    case StorageType.DateTimeOffset:
                        if (_isNull)
                        {
                            return DBNull.Value;
                        }
                        return DateTimeOffset;

                    case StorageType.Time:
                        if (_isNull)
                        {
                            return DBNull.Value;
                        }
                        return Time;
                }
                return null; // need to return the value as an object of some SQL type
            }
        }


        // these variables store pre-boxed bool values to be used when returning a boolean
        // in a object typed location, if these are not used a new value is boxed each time
        // one is needed which leads to a lot of garbage which needs to be collected
        private static readonly object s_cachedTrueObject = true;
        private static readonly object s_cachedFalseObject = false;
        private const int CachedIntMin = -1;
        private const int CachedIntMax = 256;
        private static readonly object[] s_cachedInts = CreateCachedInts();

        private static object[] CreateCachedInts()
        {
            object[] ints = new object[CachedIntMax - CachedIntMin + 1];
            for (int i = 0; i < ints.Length; i++)
            {
                ints[i] = CachedIntMin + i;
            }
            return ints;
        }

        internal object Value
        {
            get
            {
                if (IsNull)
                {
                    return DBNull.Value;
                }
                switch (_type)
                {
                    case StorageType.Empty:
                        return DBNull.Value;
                    case StorageType.Boolean:
                        return Boolean ? s_cachedTrueObject : s_cachedFalseObject; // return pre-boxed values for perf
                    case StorageType.Byte:
                        return Byte;
                    case StorageType.DateTime:
                        return DateTime;
                    case StorageType.Decimal:
                        return Decimal;
                    case StorageType.Double:
                        return Double;
                    case StorageType.Int16:
                        return Int16;
                    case StorageType.Int32:
                    {
                        int v = Int32;
                        return (uint)(v - CachedIntMin) < (uint)s_cachedInts.Length
                            ? s_cachedInts[v - CachedIntMin]
                            : v;
                    }
                    case StorageType.Int64:
                        return Int64;
                    case StorageType.Guid:
                        return Guid;
                    case StorageType.Money:
                        return Decimal;
                    case StorageType.Single:
                        return Single;
                    case StorageType.String:
                        return String;
                    case StorageType.SqlBinary:
                    case StorageType.Vector:
                        return ByteArray;
                    case StorageType.SqlCachedBuffer:
                        {
                            // If we have a CachedBuffer, it's because it's an XMLTYPE column
                            // and we have to return a string when they're asking for the CLS
                            // value of the column.
                            return ((SqlCachedBuffer)(_object)).ToString();
                        }
                    case StorageType.SqlGuid:
                        return Guid;
                    case StorageType.SqlXml:
                        {
                            // XMLTYPE columns must be returned as string when asking for the CLS value
                            SqlXml data = (SqlXml)_object;
                            string s = data.Value;
                            return s;
                        }
                    case StorageType.Date:
                        return DateTime;
                    case StorageType.DateTime2:
                        return DateTime;
                    case StorageType.DateTimeOffset:
                        return DateTimeOffset;
                    case StorageType.Time:
                        return Time;
                    case StorageType.Json:
                        return String;
                }
                return null; // need to return the value as an object of some CLS type
            }
        }
    }
}
