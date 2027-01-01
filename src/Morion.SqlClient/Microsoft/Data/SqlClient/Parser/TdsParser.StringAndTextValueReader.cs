// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Interop.Common.Sni;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;


namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {

        private TdsOperationStatus TryReadSqlStringValue(SqlBuffer value, byte type, int length, Encoding encoding, bool isPlp, TdsParserStateObject stateObj)
        {
            TdsOperationStatus result;
            switch (type)
            {
                case TdsEnums.SQLCHAR:
                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLVARCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    // If bigvarchar(max), we only read the first chunk here,
                    // expecting the caller to read the rest
                    if (encoding == null)
                    {
                        // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
                        // 7.0 has no support for multiple code pages in data - single code page support only
                        encoding = _defaultEncoding;
                    }
                    string stringValue;
                    result = stateObj.TryReadStringWithEncoding(length, encoding, isPlp, out stringValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToString(stringValue);
                    break;

                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                    {
                        string s = null;

                        if (isPlp)
                        {
                            result = TryReadPlpUnicodeCharsWithContinue(
                                stateObj,
                                length,
                                out string resultString
                            );

                            if (result == TdsOperationStatus.Done)
                            {
                                s = resultString;
                            }
                            else
                            {
                                return result;
                            }
                        }
                        else
                        {
                            result = stateObj.TryReadString(length >> 1, out s);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        value.SetToString(s);
                        break;
                    }

                default:
                    Debug.Fail("Unknown tds type for SqlString!" + type.ToString(CultureInfo.InvariantCulture));
                    break;
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadSqlValue(SqlBuffer value,
            TdsTypeInfo md,
            int length,
            TdsParserStateObject stateObj,
            string columnName,
            SqlCommand command = null,
            SqlDataReader reader = null,
            int columnOrdinal = -1)
        {
            bool isPlp = md.MetaType.IsPlp;
            byte tdsType = md.TdsType;
            TdsOperationStatus result;

            Debug.Assert(isPlp || !IsNull(md.MetaType, (ulong)length), "null value should not get here!");
            if (isPlp)
            {
                // We must read the column value completely, no matter what length is passed in
                length = int.MaxValue;
            }

            switch (tdsType)
            {
                case TdsEnums.SQLDECIMALN:
                case TdsEnums.SQLNUMERICN:
                    result = TryReadSqlDecimal(value, length, md.precision, md.scale, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLUDT:
                case TdsEnums.SQLBINARY:
                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLVARBINARY:
                case TdsEnums.SQLIMAGE:
                    byte[] b = null;

                    result = stateObj.TryReadByteArrayWithContinue(length, isPlp, out b);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    value.SetToByteArrayDirect(b);
                    break;

                case TdsEnums.SQLVECTOR:
                    // Vector data is read as non-plp binary value.
                    // Reuse reader-owned pooled scratch buffer so TryCopyVector<T> achieves true zero-allocation reads.
                    if (reader != null && columnOrdinal >= 0)
                    {
                        ref byte[] vecScratch = ref reader.GetColumnScratchSlot(columnOrdinal);
                        result = stateObj.TryReadBytesIntoScratchWithContinue(length, ref vecScratch);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        if (length >= TdsEnums.VECTOR_HEADER_SIZE)
                        {
                            int vecElemCount = BinaryPrimitives.ReadUInt16LittleEndian(vecScratch.AsSpan(2));
                            byte vecElemType = vecScratch[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET];
                            value.SetToVectorSlice(vecScratch, length, vecElemCount, vecElemType);
                        }
                        else
                        {
                            value.SetToVector(length == 0 ? Array.Empty<byte>() : vecScratch.AsSpan(0, length).ToArray(), 0, 0);
                        }
                        break;
                    }

                    // Fast path: read directly from contiguous buffer into typed float[]/Half[] with no intermediate byte[].
                    if (BitConverter.IsLittleEndian
                        && length >= TdsEnums.VECTOR_HEADER_SIZE
                        && !stateObj.IsSnapshotContinuing()
                        && stateObj._partialHeaderBytesRead == 0
                        && stateObj._bTmpRead == 0
                        && (stateObj._inBytesRead - stateObj._inBytesUsed) >= length
                        && stateObj._inBytesPacket >= length)
                    {
                        ReadOnlySpan<byte> vecSpan = stateObj.CurrentInBuffer.AsSpan(stateObj._inBytesUsed, length);
                        if (vecSpan[0] == 0xA9 && vecSpan[1] == 0x01)
                        {
                            int elemCount = BinaryPrimitives.ReadUInt16LittleEndian(vecSpan.Slice(2));
                            byte elemType = vecSpan[4];
                            int payloadLen = length - TdsEnums.VECTOR_HEADER_SIZE;
                            if (elemType == (byte)MetaType.SqlVectorElementType.Float32 && payloadLen == elemCount * sizeof(float))
                            {
                                float[] floats = elemCount == 0 ? Array.Empty<float>() : GC.AllocateUninitializedArray<float>(elemCount);
                                if (payloadLen > 0)
                                {
                                    vecSpan.Slice(TdsEnums.VECTOR_HEADER_SIZE, payloadLen).CopyTo(MemoryMarshal.AsBytes(floats.AsSpan()));
                                }
                                stateObj._inBytesUsed += length;
                                stateObj._inBytesPacket -= length;
                                value.SetToVectorTyped(floats, elemCount, elemType);
                                break;
                            }
#if NET
                            if (elemType == (byte)MetaType.SqlVectorElementType.Float16 && payloadLen == elemCount * 2)
                            {
                                Half[] halfs = elemCount == 0 ? Array.Empty<Half>() : GC.AllocateUninitializedArray<Half>(elemCount);
                                if (payloadLen > 0)
                                {
                                    vecSpan.Slice(TdsEnums.VECTOR_HEADER_SIZE, payloadLen).CopyTo(MemoryMarshal.AsBytes(halfs.AsSpan()));
                                }
                                stateObj._inBytesUsed += length;
                                stateObj._inBytesPacket -= length;
                                value.SetToVectorTyped(halfs, elemCount, elemType);
                                break;
                            }
#endif
                        }
                    }

                    result = stateObj.TryReadByteArrayWithContinue(length, isPlp: false, out b);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    // Store raw byte[] directly in SqlBuffer to avoid SqlBinary boxing and secondary copy on read.
                    if (b.Length >= TdsEnums.VECTOR_HEADER_SIZE)
                    {
                        int elementCount = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(2));
                        byte elementType = b[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET];
                        value.SetToVector(b, elementCount, elementType);
                    }
                    else
                    {
                        value.SetToVector(b, 0, 0);
                    }
                    break;

                case TdsEnums.SQLCHAR:
                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLVARCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                    result = TryReadSqlStringValue(value, tdsType, length, md.Encoding, isPlp, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLJSON:
                    if (reader != null && columnOrdinal >= 0 && !stateObj._preferJsonString && isPlp)
                    {
                        ref byte[] jsonScratch = ref reader.GetColumnScratchSlot(columnOrdinal);
                        result = stateObj.TryReadPlpIntoScratchWithContinue(ref jsonScratch, out int jsonLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        if (jsonLen == 0)
                        {
                            value.SetToJson(Array.Empty<byte>());
                        }
                        else
                        {
                            value.SetToJsonSlice(jsonScratch, jsonLen);
                        }
                        break;
                    }
                    if (stateObj._preferJsonString && isPlp &&
                        stateObj.TryReadPlpJsonStringFast(out string jsonText))
                    {
                        value.SetToJson(jsonText);
                        break;
                    }
                    if (!isPlp || !stateObj.TryReadPlpBytesSingleChunkFast(out byte[] utf8Json))
                    {
                        result = stateObj.TryReadByteArrayWithContinue(length, isPlp, out utf8Json);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                    value.SetToJson(utf8Json);
                    break;

                case TdsEnums.SQLXMLTYPE:
                    // We store SqlCachedBuffer here, so that we can return either SqlBinary, SqlString or SqlXmlReader.
                    SqlCachedBuffer sqlBuf;
                    result = SqlCachedBuffer.TryCreate(md, this, stateObj, out sqlBuf);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    value.SqlCachedBuffer = sqlBuf;
                    break;

                case TdsEnums.SQLDATE:
                case TdsEnums.SQLTIME:
                case TdsEnums.SQLDATETIME2:
                case TdsEnums.SQLDATETIMEOFFSET:
                    result = TryReadSqlDateTime(value, tdsType, length, md.scale, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                default:
                    Debug.Assert(!isPlp, "ReadSqlValue calling ReadSqlValueInternal with plp data");
                    result = TryReadSqlValueInternal(value, tdsType, length, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;
            }

            Debug.Assert((stateObj._longlen == 0) && (stateObj._longlenleft == 0), "ReadSqlValue did not read plp field completely, longlen =" + stateObj._longlen.ToString((IFormatProvider)null) + ",longlenleft=" + stateObj._longlenleft.ToString((IFormatProvider)null));
            return TdsOperationStatus.Done;
        }

        // length originates as a single byte on the wire (nullable datetime length prefix),
        // but is kept as int to match the TDS parsing API surface where all lengths are int.
        // Using byte here would require casts at all call sites and silently truncate values
        // from the sql_variant path where lenData is computed arithmetically.
        private TdsOperationStatus TryReadSqlDateTime(SqlBuffer value, byte tdsType, int length, byte scale, TdsParserStateObject stateObj)
        {
            // DateTimeOffset is the largest datetime type at 10 bytes (5 time + 3 date + 2 offset).
            // Reject anything larger to prevent heap allocation from spoofed metadata.
            if (length < 0 || length > TdsEnums.MaxDateTimeLength)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }

            Span<byte> datetimeBuffer = stackalloc byte[TdsEnums.MaxDateTimeLength];

            TdsOperationStatus result = stateObj.TryReadByteArray(datetimeBuffer, length);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            ReadOnlySpan<byte> dateTimeData = datetimeBuffer.Slice(0, length);
            switch (tdsType)
            {
                case TdsEnums.SQLDATE:
                    Debug.Assert(length == 3, "invalid length for date type!");
                    value.SetToDate(dateTimeData);
                    break;

                case TdsEnums.SQLTIME:
                    Debug.Assert(3 <= length && length <= 5, "invalid length for time type!");
                    value.SetToTime(dateTimeData, scale, scale);
                    break;

                case TdsEnums.SQLDATETIME2:
                    Debug.Assert(6 <= length && length <= 8, "invalid length for datetime2 type!");
                    value.SetToDateTime2(dateTimeData, scale, scale);
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    Debug.Assert(8 <= length && length <= 10, "invalid length for datetimeoffset type!");
                    value.SetToDateTimeOffset(dateTimeData, scale, scale);
                    break;

                default:
                    Debug.Fail("ReadSqlDateTime is called with the wrong tdsType");
                    break;
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadSqlValueInternal(SqlBuffer value, byte tdsType, int length, TdsParserStateObject stateObj)
        {
            TdsOperationStatus result;
            switch (tdsType)
            {
                case TdsEnums.SQLBIT:
                case TdsEnums.SQLBITN:
                    Debug.Assert(length == 1, "invalid length for SqlBoolean type!");
                    byte byteValue;
                    result = stateObj.TryReadByte(out byteValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Boolean = (byteValue != 0);
                    break;

                case TdsEnums.SQLINTN:
                    if (length == 1)
                    {
                        goto case TdsEnums.SQLINT1;
                    }
                    else if (length == 2)
                    {
                        goto case TdsEnums.SQLINT2;
                    }
                    else if (length == 4)
                    {
                        goto case TdsEnums.SQLINT4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLINT8;
                    }

                case TdsEnums.SQLINT1:
                    Debug.Assert(length == 1, "invalid length for SqlByte type!");
                    result = stateObj.TryReadByte(out byteValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Byte = byteValue;
                    break;

                case TdsEnums.SQLINT2:
                    Debug.Assert(length == 2, "invalid length for SqlInt16 type!");
                    short shortValue;
                    result = stateObj.TryReadInt16(out shortValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Int16 = shortValue;
                    break;

                case TdsEnums.SQLINT4:
                    Debug.Assert(length == 4, "invalid length for SqlInt32 type!");
                    int intValue;
                    result = stateObj.TryReadInt32(out intValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Int32 = intValue;
                    break;

                case TdsEnums.SQLINT8:
                    Debug.Assert(length == 8, "invalid length for SqlInt64 type!");
                    long longValue;
                    result = stateObj.TryReadInt64(out longValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Int64 = longValue;
                    break;

                case TdsEnums.SQLFLTN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLFLT4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLFLT8;
                    }

                case TdsEnums.SQLFLT4:
                    Debug.Assert(length == 4, "invalid length for SqlSingle type!");
                    float singleValue;
                    result = stateObj.TryReadSingle(out singleValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Single = singleValue;
                    break;

                case TdsEnums.SQLFLT8:
                    Debug.Assert(length == 8, "invalid length for SqlDouble type!");
                    double doubleValue;
                    result = stateObj.TryReadDouble(out doubleValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.Double = doubleValue;
                    break;

                case TdsEnums.SQLMONEYN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLMONEY4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLMONEY;
                    }

                case TdsEnums.SQLMONEY:
                    {
                        int mid;
                        uint lo;

                        result = stateObj.TryReadInt32(out mid);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        result = stateObj.TryReadUInt32(out lo);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        long l = (((long)mid) << 0x20) + ((long)lo);

                        value.SetToMoney(l);
                        break;
                    }

                case TdsEnums.SQLMONEY4:
                    result = stateObj.TryReadInt32(out intValue);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToMoney(intValue, isSmallMoney: true);
                    break;

                case TdsEnums.SQLDATETIMN:
                    if (length == 4)
                    {
                        goto case TdsEnums.SQLDATETIM4;
                    }
                    else
                    {
                        goto case TdsEnums.SQLDATETIME;
                    }

                case TdsEnums.SQLDATETIM4:
                    ushort daypartShort, timepartShort;
                    result = stateObj.TryReadUInt16(out daypartShort);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TryReadUInt16(out timepartShort);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToDateTime(daypartShort, timepartShort * SqlDateTime.SQLTicksPerMinute);
                    break;

                case TdsEnums.SQLDATETIME:
                    int daypart;
                    uint timepart;
                    result = stateObj.TryReadInt32(out daypart);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TryReadUInt32(out timepart);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    value.SetToDateTime(daypart, (int)timepart);
                    break;

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(length == GUID_SIZE, "invalid length for SqlGuid type!");

#if NET
                        Span<byte> b = stackalloc byte[GUID_SIZE];
#else
                        byte[] b = (_tempGuidBytes ??= new byte[GUID_SIZE]);
#endif
                        result = stateObj.TryReadByteArray(b, length);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        value.Guid = new Guid(b);
                        break;
                    }

                case TdsEnums.SQLBINARY:
                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLVARBINARY:
                case TdsEnums.SQLIMAGE:
                case TdsEnums.SQLVECTOR:
                    {
                        // Note: Better not come here with plp data!!
                        if (length < 0 || length > TdsEnums.MAXSIZE)
                        {
                            throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
                        }
                        result = stateObj.TryReadByteArrayWithContinue(length, isPlp: false, out byte[] b);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        value.SetToByteArrayDirect(b);
                        break;
                    }

                case TdsEnums.SQLVARIANT:
                    result = TryReadSqlVariant(value, length, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                default:
                    Debug.Fail("Unknown SqlType!" + tdsType.ToString(CultureInfo.InvariantCulture));
                    break;
            } // switch

            return TdsOperationStatus.Done;
        }

        //
        // Read in a SQLVariant
        //
        // SQLVariant looks like:
        // struct
        // {
        //      BYTE TypeTag
        //      BYTE cbPropBytes
        //      BYTE[] Properties
        //      BYTE[] DataVal
        // }
        internal TdsOperationStatus TryReadSqlVariant(SqlBuffer value, int lenTotal, TdsParserStateObject stateObj)
        {
            // get the SQLVariant type
            byte type;
            TdsOperationStatus result = stateObj.TryReadByte(out type);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            ushort lenMax = 0; // maximum lenData of value inside variant

            // read cbPropBytes
            byte cbPropsActual;
            result = stateObj.TryReadByte(out cbPropsActual);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            MetaType mt = MetaType.GetSqlDataType(type, 0 /*no user datatype*/, 0 /* no lenData, non-nullable type */);
            byte cbPropsExpected = mt.PropBytes;

            int lenConsumed = TdsEnums.SQLVARIANT_SIZE + cbPropsActual; // type, count of propBytes, and actual propBytes
            int lenData = lenTotal - lenConsumed; // length of actual data

            // read known properties and skip unknown properties
            Debug.Assert(cbPropsActual >= cbPropsExpected, "cbPropsActual is less that cbPropsExpected!");

            //
            // now read the value
            //
            switch (type)
            {
                case TdsEnums.SQLBIT:
                case TdsEnums.SQLINT1:
                case TdsEnums.SQLINT2:
                case TdsEnums.SQLINT4:
                case TdsEnums.SQLINT8:
                case TdsEnums.SQLFLT4:
                case TdsEnums.SQLFLT8:
                case TdsEnums.SQLMONEY:
                case TdsEnums.SQLMONEY4:
                case TdsEnums.SQLDATETIME:
                case TdsEnums.SQLDATETIM4:
                case TdsEnums.SQLUNIQUEID:
                    result = TryReadSqlValueInternal(value, type, lenData, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLDECIMALN:
                case TdsEnums.SQLNUMERICN:
                    {
                        Debug.Assert(cbPropsExpected == 2, "SqlVariant: invalid PropBytes for decimal/numeric type!");

                        byte precision;
                        result = stateObj.TryReadByte(out precision);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        byte scale;
                        result = stateObj.TryReadByte(out scale);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        // skip over unknown properties
                        if (cbPropsActual > cbPropsExpected)
                        {
                            result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        result = TryReadSqlDecimal(value, TdsEnums.MAX_NUMERIC_LEN, precision, scale, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                    //Debug.Assert(TdsEnums.VARNULL == lenData, "SqlVariant: data length for Binary indicates null?");
                    Debug.Assert(cbPropsExpected == 2, "SqlVariant: invalid PropBytes for binary type!");

                    result = stateObj.TryReadUInt16(out lenMax);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    Debug.Assert(lenMax != TdsEnums.SQL_USHORTVARMAXLEN, "bigvarbinary(max) in a sqlvariant");

                    // skip over unknown properties
                    if (cbPropsActual > cbPropsExpected)
                    {
                        result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }

                    goto case TdsEnums.SQLBIT;

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                    {
                        Debug.Assert(cbPropsExpected == 7, "SqlVariant: invalid PropBytes for character type!");

                        SqlCollation collation;
                        result = TryProcessCollation(stateObj, out collation);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        result = stateObj.TryReadUInt16(out lenMax);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        Debug.Assert(lenMax != TdsEnums.SQL_USHORTVARMAXLEN, "bigvarchar(max) or nvarchar(max) in a sqlvariant");

                        // skip over unknown properties
                        if (cbPropsActual > cbPropsExpected)
                        {
                            result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        Encoding encoding;
                        if (type is TdsEnums.SQLNCHAR or TdsEnums.SQLNVARCHAR)
                        {
                            encoding = Encoding.Unicode;
                        }
                        else if (collation.IsUTF8)
                        {
                            encoding = s_utf8EncodingWithoutBom;
                        }
                        else
                        {
                            int codePage = GetCodePage(collation, stateObj);
                            encoding = (codePage == _defaultCodePage && _defaultEncoding != null)
                                ? _defaultEncoding
                                : Encoding.GetEncoding(codePage);
                        }

                        result = TryReadSqlStringValue(value, type, lenData, encoding, false, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }
                case TdsEnums.SQLDATE:
                    result = TryReadSqlDateTime(value, type, lenData, 0, stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    break;

                case TdsEnums.SQLTIME:
                case TdsEnums.SQLDATETIME2:
                case TdsEnums.SQLDATETIMEOFFSET:
                    {
                        Debug.Assert(cbPropsExpected == 1, "SqlVariant: invalid PropBytes for time/datetime2/datetimeoffset type!");

                        byte scale;
                        result = stateObj.TryReadByte(out scale);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        // skip over unknown properties
                        if (cbPropsActual > cbPropsExpected)
                        {
                            result = stateObj.TrySkipBytes(cbPropsActual - cbPropsExpected);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        result = TryReadSqlDateTime(value, type, lenData, scale, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }

                default:
                    Debug.Fail("Unknown tds type in SqlVariant!" + type.ToString(CultureInfo.InvariantCulture));
                    break;
            } // switch

            return TdsOperationStatus.Done;
        }
    }
}
