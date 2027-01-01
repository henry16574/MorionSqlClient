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

        // For MAX types, this method can only write everything in one big chunk. If multiple
        // chunk writes needed, please use WritePlpBytes/WritePlpChars
        private Task WriteUnterminatedValue(object value, MetaType type, byte scale, int actualLength, int encodingByteSize, int offset, TdsParserStateObject stateObj, int paramSize, bool isDataFeed)
        {
            Debug.Assert(value != null && (DBNull.Value != value), "unexpected missing or empty object");

            // parameters are always sent over as BIG or N types
            switch (type.NullableType)
            {
                case TdsEnums.SQLFLTN:
                    if (type.FixedLength == 4)
                    {
                        WriteFloat((float)value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "Invalid length for SqlDouble type!");
                        WriteDouble((double)value, stateObj);
                    }

                    break;

                case TdsEnums.SQLBIGBINARY:
                case TdsEnums.SQLBIGVARBINARY:
                case TdsEnums.SQLIMAGE:
                case TdsEnums.SQLUDT:
                case TdsEnums.SQLVECTOR:
                    {
                        // An array should be in the object
                        Debug.Assert(isDataFeed || value is byte[], "Value should be an array of bytes");
                        Debug.Assert(!isDataFeed || value is StreamDataFeed, "Value should be a stream");

                        if (isDataFeed)
                        {
                            Debug.Assert(type.IsPlp, "Stream assigned to non-PLP was not converted!");
                            return NullIfCompletedWriteTask(WriteStreamFeed((StreamDataFeed)value, stateObj, paramSize));
                        }
                        else
                        {
                            if (type.IsPlp)
                            {
                                WriteInt(actualLength, stateObj);               // chunk length
                            }
                            return stateObj.WriteByteArray((byte[])value, actualLength, offset, canAccumulate: false);
                        }
                    }

                case TdsEnums.SQLUNIQUEID:
                    {
                        Debug.Assert(actualLength == 16, "Invalid length for guid type in com+ object");
                        WriteGuid((Guid)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLBITN:
                    {
                        Debug.Assert(type.FixedLength == 1, "Invalid length for SqlBoolean type");
                        if ((bool)value == true)
                        {
                            stateObj.WriteByte(1);
                        }
                        else
                        {
                            stateObj.WriteByte(0);
                        }

                        break;
                    }

                case TdsEnums.SQLINTN:
                    if (type.FixedLength == 1)
                    {
                        stateObj.WriteByte((byte)value);
                    }
                    else if (type.FixedLength == 2)
                    {
                        WriteShort((short)value, stateObj);
                    }
                    else if (type.FixedLength == 4)
                    {
                        WriteInt((int)value, stateObj);
                    }
                    else
                    {
                        Debug.Assert(type.FixedLength == 8, "invalid length for SqlIntN type:  " + type.FixedLength.ToString(CultureInfo.InvariantCulture));
                        WriteLong((long)value, stateObj);
                    }

                    break;

                case TdsEnums.SQLBIGCHAR:
                case TdsEnums.SQLBIGVARCHAR:
                case TdsEnums.SQLTEXT:
                    {
                        Debug.Assert(!isDataFeed || (value is TextDataFeed || value is XmlDataFeed), "Value must be a TextReader or XmlReader");
                        Debug.Assert(isDataFeed || (value is string || value is byte[]), "Value is a byte array or string");

                        if (isDataFeed)
                        {
                            Debug.Assert(type.IsPlp, "Stream assigned to non-PLP was not converted!");
                            TextDataFeed tdf = value as TextDataFeed;
                            if (tdf == null)
                            {
                                return NullIfCompletedWriteTask(WriteXmlFeed((XmlDataFeed)value, stateObj, needBom: true, encoding: _defaultEncoding, size: paramSize));
                            }
                            else
                            {
                                return NullIfCompletedWriteTask(WriteTextFeed(tdf, _defaultEncoding, false, stateObj, paramSize, true));
                            }
                        }
                        else
                        {
                            if (type.IsPlp)
                            {
                                WriteInt(encodingByteSize, stateObj);               // chunk length
                            }
                            if (value is byte[])
                            { // If LazyMat non-filled blob, send cookie rather than value
                                return stateObj.WriteByteArray((byte[])value, actualLength, 0, canAccumulate: false);
                            }
                            else
                            {
                                return WriteEncodingChar((string)value, actualLength, offset, _defaultEncoding, stateObj, canAccumulate: false);
                            }
                        }
                    }
                case TdsEnums.SQLNCHAR:
                case TdsEnums.SQLNVARCHAR:
                case TdsEnums.SQLNTEXT:
                case TdsEnums.SQLXMLTYPE:
                case TdsEnums.SQLJSON:
                    {
                        Debug.Assert(!isDataFeed || (value is TextDataFeed || value is XmlDataFeed), "Value must be a TextReader or XmlReader");
                        Debug.Assert(isDataFeed || (value is string || value is byte[]), "Value is a byte array or string");

                        if (isDataFeed)
                        {
                            Debug.Assert(type.IsPlp, "Stream assigned to non-PLP was not converted!");
                            TextDataFeed tdf = value as TextDataFeed;
                            if (tdf == null)
                            {
                                return NullIfCompletedWriteTask(WriteXmlFeed((XmlDataFeed)value, stateObj, IsBOMNeeded(type, value), Encoding.Unicode, paramSize));
                            }
                            else
                            {
                                Encoding encoding = type.NullableType == TdsEnums.SQLJSON ? s_utf8NoBom : null;
                                bool useReadBlock = type.NullableType == TdsEnums.SQLJSON ? false : true;
                                return NullIfCompletedWriteTask(WriteTextFeed(tdf, encoding, IsBOMNeeded(type, value), stateObj, paramSize, useReadBlock));
                            }
                        }
                        else
                        {
                            if (type.IsPlp)
                            {
                                if (type.NullableType == TdsEnums.SQLJSON)
                                {
                                    if (value is byte[] jsonBytes)
                                    {
                                        if (offset < 0)
                                        {
                                            throw ADP.InvalidOffsetValue(offset);
                                        }
                                        int byteAvail = offset >= jsonBytes.Length ? 0 : Math.Min(actualLength, jsonBytes.Length - offset);
                                        if (byteAvail == 0)
                                        {
                                            if (actualLength <= 0)
                                            {
                                                WriteInt(0, stateObj);
                                            }
                                            return null;
                                        }
                                        WriteInt(byteAvail, stateObj);
                                        return stateObj.WriteByteArray(jsonBytes, byteAvail, offset, canAccumulate: false);
                                    }

                                    int jsonCharCount = actualLength >> 1;
                                    return WriteUtf8PlpChars(
                                        ExtractJsonCharSpan(value, offset, jsonCharCount),
                                        stateObj,
                                        canAccumulate: false,
                                        willWriteTerminator: actualLength > 0);
                                }
                                else if (IsBOMNeeded(type, value))
                                {
                                    WriteInt(actualLength + 2, stateObj);               // chunk length
                                    WriteShort(TdsEnums.XMLUNICODEBOM, stateObj);
                                }
                                else
                                {
                                    WriteInt(actualLength, stateObj);               // chunk length
                                }
                            }
                            if (value is byte[])
                            { // If LazyMat non-filled blob, send cookie rather than value
                                return stateObj.WriteByteArray((byte[])value, actualLength, 0, canAccumulate: false);
                            }
                            else
                            {
                                // convert to cchars instead of cbytes
                                actualLength >>= 1;
                                return WriteString((string)value, actualLength, offset, stateObj, canAccumulate: false);
                            }
                        }
                    }
                case TdsEnums.SQLNUMERICN:
                    Debug.Assert(type.FixedLength <= 17, "Decimal length cannot be greater than 17 bytes");
                    WriteDecimal((decimal)value, stateObj);
                    break;

                case TdsEnums.SQLDATETIMN:
                    Debug.Assert(type.FixedLength <= 0xff, "Invalid Fixed Length");

                    TdsDateTime dt = MetaType.FromDateTime((DateTime)value, (byte)type.FixedLength);

                    if (type.FixedLength == 4)
                    {
                        if (0 > dt.days || dt.days > ushort.MaxValue)
                        {
                            throw SQL.SmallDateTimeOverflow(MetaType.ToDateTime(dt.days, dt.time, 4).ToString(CultureInfo.InvariantCulture));
                        }

                        WriteShort(dt.days, stateObj);
                        WriteShort(dt.time, stateObj);
                    }
                    else
                    {
                        WriteInt(dt.days, stateObj);
                        WriteInt(dt.time, stateObj);
                    }

                    break;

                case TdsEnums.SQLMONEYN:
                    {
                        WriteCurrency((decimal)value, type.FixedLength, stateObj);
                        break;
                    }

                case TdsEnums.SQLDATE:
                    {
                        WriteDate((DateTime)value, stateObj);
                        break;
                    }

                case TdsEnums.SQLTIME:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    WriteTime((TimeSpan)value, scale, actualLength, stateObj);
                    break;

                case TdsEnums.SQLDATETIME2:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    WriteDateTime2((DateTime)value, scale, actualLength, stateObj);
                    break;

                case TdsEnums.SQLDATETIMEOFFSET:
                    if (scale > TdsEnums.DEFAULT_VARTIME_SCALE)
                    {
                        throw SQL.TimeScaleValueOutOfRange(scale);
                    }
                    WriteDateTimeOffset((DateTimeOffset)value, scale, actualLength, stateObj);
                    break;

                default:
                    Debug.Fail("Unknown TdsType!" + type.NullableType.ToString("x2", (IFormatProvider)null));
                    break;
            } // switch
            // return point for accumulated writes, note: non-accumulated writes returned from their case statements
            return null;
            // Debug.WriteLine("value:  " + value.ToString(CultureInfo.InvariantCulture));
        }

        //
        // we always send over nullable types for parameters so we always write the varlen fields
        //

        internal void WriteParameterVarLen(MetaType type, int size, bool isNull, TdsParserStateObject stateObj, bool unknownLength = false)
        {
            if (type.IsLong)
            { // text/image/SQLVariant have a 4 byte length, plp datatypes have 8 byte lengths
                if (isNull)
                {
                    if (type.IsPlp)
                    {
                        WriteLong(unchecked((long)TdsEnums.SQL_PLP_NULL), stateObj);
                    }
                    else
                    {
                        WriteInt(unchecked((int)TdsEnums.VARLONGNULL), stateObj);
                    }
                }
                else if (type.NullableType is TdsEnums.SQLXMLTYPE or TdsEnums.SQLJSON || unknownLength)
                {
                    WriteUnsignedLong(TdsEnums.SQL_PLP_UNKNOWNLEN, stateObj);
                }
                else if (type.IsPlp)
                {
                    // Non-xml plp types
                    WriteLong((long)size, stateObj);
                }
                else
                {
                    WriteInt(size, stateObj);
                }
            }
            else if (type.IsVarTime)
            {
                if (isNull)
                {
                    stateObj.WriteByte(TdsEnums.FIXEDNULL);
                }
                else
                {
                    stateObj.WriteByte((byte)size);
                }
            }
            else if (false == type.IsFixed)
            { // non-long but variable length column, must be a BIG* type: 2 byte length
                if (isNull)
                {
                    WriteShort(TdsEnums.VARNULL, stateObj);
                }
                else
                {
                    WriteShort(size, stateObj);
                }
            }
            else
            {
                if (isNull)
                {
                    stateObj.WriteByte(TdsEnums.FIXEDNULL);
                }
                else
                {
                    Debug.Assert(type.FixedLength <= 0xff, "WriteParameterVarLen: invalid one byte length!");
                    stateObj.WriteByte((byte)(type.FixedLength & 0xff)); // 1 byte for everything else
                }
            }
        }

        // Reads the next chunk in a nvarchar(max) data stream.
        // This call must be preceeded by a call to ReadPlpLength or ReadDataLength.
        // Will not start reading into the next chunk if bytes requested is larger than
        // the current chunk length. Do another ReadPlpLength, ReadPlpUnicodeChars in that case.
        // Returns the actual chars read
        private TdsOperationStatus TryReadPlpUnicodeCharsChunk(char[] buff, int offst, int len, TdsParserStateObject stateObj, out int charsRead)
        {
            Debug.Assert((buff == null && len == 0) || (buff.Length >= offst + len), "Invalid length sent to ReadPlpUnicodeChars()!");
            Debug.Assert((stateObj._longlen != 0) && (stateObj._longlen != TdsEnums.SQL_PLP_NULL),
                        "Out of sync plp read request");
            if (stateObj._longlenleft == 0)
            {
                Debug.Fail("Out of sync read request");
                charsRead = 0;
                return TdsOperationStatus.Done;
            }

            int charsToRead = len;

            // stateObj._longlenleft is in bytes
            if ((stateObj._longlenleft / 2) < (ulong)len)
            {
                charsToRead = (int)(stateObj._longlenleft >> 1);
            }

            TdsOperationStatus result = stateObj.TryReadChars(buff, offst, charsToRead, out charsRead);
            if (result != TdsOperationStatus.Done)
            {
                charsRead = 0;
                return result;
            }
            stateObj._longlenleft -= ((ulong)charsRead << 1);
            return TdsOperationStatus.Done;
        }

        internal int ReadPlpUnicodeChars(ref char[] buff, int offst, int len, TdsParserStateObject stateObj)
        {
            int charsRead;
            bool rentedBuff = false;
            Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadPlpUnicodeChars(ref buff, offst, len, stateObj, out charsRead, supportRentedBuff: false, ref rentedBuff);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return charsRead;
        }

        internal TdsOperationStatus TryReadPlpUnicodeCharsWithContinue(TdsParserStateObject stateObj, int length, out string resultString)
        {
            resultString = null;
            char[] temp = null;
            bool buffIsRented = false;
            int startOffset = 0;

            stateObj.RequestContinue(true);
            (bool canContinue, bool isStarting, bool isContinuing) = stateObj.GetSnapshotStatuses();

            if (!isContinuing && length > 0 && stateObj._longlenleft > 0 && (stateObj._longlenleft & 1) == 0 && (stateObj._longlenleft >> 1) <= (ulong)(length >> 1)
                && stateObj.TryReadContiguousSingleChunkPlpString(Encoding.Unicode, canContinue, out resultString))
            {
                return TdsOperationStatus.Done;
            }

            if (canContinue)
            {
                temp = stateObj.TryTakeSnapshotStorage() as char[];
                Debug.Assert(temp != null || !isContinuing, "if continuing stored buffer must be present to contain previous data to continue from");
                Debug.Assert(temp == null || length == int.MaxValue || temp.Length == length, "stored buffer length must be null or must have been created with the correct length");

                if (temp != null)
                {
                    startOffset = stateObj.GetSnapshotTotalSize();
                }
            }

            TdsOperationStatus result = TryReadPlpUnicodeChars(
                ref temp,
                0,
                length >> 1,
                stateObj,
                out length,
                supportRentedBuff: !canContinue, // do not use the arraypool if we are going to keep the buffer in the snapshot
                rentedBuff: ref buffIsRented,
                startOffset,
                canContinue
            );

            if (result == TdsOperationStatus.Done)
            {
                if (length > 0)
                {
                    resultString = new string(temp, 0, length);
                }
                else
                {
                    resultString = string.Empty;
                }

                if (buffIsRented)
                {
                    // do not use clearArray:true on the rented array because it can be massively larger
                    // than the space we've used and we would incur performance clearing memory that
                    // we haven't used and can't leak out information.
                    // clear only the length that we know we have used.
                    temp.AsSpan(0, length).Clear();
                    ArrayPool<char>.Shared.Return(temp, clearArray: false);
                    temp = null;
                }
            }
            else if (result == TdsOperationStatus.NeedMoreData)
            {
                if (canContinue)
                {
                    stateObj.SetSnapshotStorage(temp);
                }
            }

            return result;
        }

        internal TdsOperationStatus TryReadPlpUnicodeChars(
            ref char[] buff,
            int offst,
            int len,
            TdsParserStateObject stateObj,
            out int totalCharsRead,
            bool supportRentedBuff,
            ref bool rentedBuff
        )
        {
            return TryReadPlpUnicodeChars(ref buff, offst, len, stateObj, out totalCharsRead, supportRentedBuff, ref rentedBuff, 0, false);
        }

        internal const int MaxPooledPlpCharBufferLength = 1 << 20; // 1M chars (2 MiB), matching ArrayPool<char>.Shared practical max bucket.

        // Reads the requested number of chars from a plp data stream, or the entire data if
        // requested length is -1 or larger than the actual length of data. First call to this method
        //  should be preceeded by a call to ReadPlpLength or ReadDataLength.
        // Returns the actual chars read.
        internal TdsOperationStatus TryReadPlpUnicodeChars(
            ref char[] buff,
            int offst,
            int len,
            TdsParserStateObject stateObj,
            out int totalCharsRead,
            bool supportRentedBuff,
            ref bool rentedBuff,
            int startOffsetByteCount,
            bool writeDataSizeToSnapshot
        )
        {
            int charsRead = 0;
            int charsLeft = 0;

            if (stateObj._longlen == 0)
            {
                Debug.Assert(stateObj._longlenleft == 0);
                totalCharsRead = startOffsetByteCount / 2;
                return TdsOperationStatus.Done;       // No data
            }

            Debug.Assert((ulong)stateObj._longlen != TdsEnums.SQL_PLP_NULL, "Out of sync plp read request");
            Debug.Assert(
                (buff == null && offst == 0)
                ||
                (buff.Length >= offst + len)
                ||
                (buff.Length >= (startOffsetByteCount >> 1) + 1),
                "Invalid length sent to ReadPlpUnicodeChars()!"
            );
            charsLeft = len;

            // If total data length is known up front from the plp header by being not SQL_PLP_UNKNOWNLEN
            //  and the number of chars required is less than int.max/2 allocate the entire buffer now to avoid
            //  later needing to repeatedly allocate new target buffers and copy data as we discover new data
            if (buff == null && stateObj._longlen != TdsEnums.SQL_PLP_UNKNOWNLEN && stateObj._longlen < (int.MaxValue >> 1))
            {
                int stateLen = (int)stateObj._longlen >> 1;
                int targetLen = Math.Min(stateLen, len);
                if (supportRentedBuff && targetLen <= MaxPooledPlpCharBufferLength)
                {
                    buff = ArrayPool<char>.Shared.Rent(targetLen);
                    rentedBuff = true;
                }
                else
                {
                    buff = new char[targetLen];
                    rentedBuff = false;
                }
            }

            TdsOperationStatus result;

            bool partialReadInProgress = (startOffsetByteCount & 0x1) == 1;
            bool restartingDataSizeCount = startOffsetByteCount == 0;
            // -1 is never a packet ID, so the first packet the value is read from always counts as new.
            int currentPacketId = -1;

            if (stateObj._longlenleft == 0)
            {
                result = stateObj.TryReadPlpLength(false, out _);
                if (result != TdsOperationStatus.Done)
                {
                    totalCharsRead = 0;
                    return result;
                }
                if (stateObj._longlenleft == 0)
                { // Data read complete
                    totalCharsRead = 0;
                    return TdsOperationStatus.Done;
                }
            }

            totalCharsRead = (startOffsetByteCount >> 1);
            charsLeft -= totalCharsRead;
            offst += totalCharsRead;

            while (charsLeft > 0)
            {
                if (!partialReadInProgress)
                {
                    charsRead = (int)Math.Min((stateObj._longlenleft + 1) >> 1, (ulong)charsLeft);
                    int requiredLen = checked(offst + charsRead);
                    if ((buff == null) || (buff.Length < requiredLen))
                    {
                        char[] newbuf;
                        bool returnRentedBufferAfterCopy = rentedBuff;
                        if (supportRentedBuff && requiredLen <= MaxPooledPlpCharBufferLength)
                        {
                            newbuf = ArrayPool<char>.Shared.Rent(requiredLen);
                            rentedBuff = true;
                        }
                        else
                        {
                            // grow by an arbitrary number of packets to avoid needing to reallocate
                            //  the newbuf on each loop iteration of long packet sequences which causes
                            //  a performance problem as we spend large amounts of time copying and in gc
                            newbuf = new char[checked(requiredLen + (stateObj.GetPacketSize() * 8))];
                            rentedBuff = false;
                        }

                        if (buff != null)
                        {
                            Buffer.BlockCopy(buff, 0, newbuf, 0, offst * 2);
                            if (returnRentedBufferAfterCopy)
                            {
                                buff.AsSpan(0, offst).Clear();
                                ArrayPool<char>.Shared.Return(buff, clearArray: false);
                            }
                        }
                        buff = newbuf;
                        newbuf = null;
                    }
                    if (charsRead > 0)
                    {
                        result = TryReadPlpUnicodeCharsChunk(buff, offst, charsRead, stateObj, out charsRead);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        charsLeft -= charsRead;
                        offst += charsRead;
                        totalCharsRead += charsRead;

                        if (writeDataSizeToSnapshot)
                        {
                            currentPacketId = IncrementSnapshotDataSize(stateObj, restartingDataSizeCount, currentPacketId, charsRead * 2);
                        }
                    }
                }

                // Special case single byte
                if (
                    (stateObj._longlenleft == 1 || partialReadInProgress)
                    && (charsLeft > 0)
                )
                {
                    byte b1 = 0;
                    byte b2 = 0;
                    if (partialReadInProgress)
                    {
                        partialReadInProgress = false;
                        // we're resuming with a partial char in the buffer so we need to load the byte
                        // from the char buffer and put it into b1 so we can combine it with the second
                        // half later
                        b1 = (byte)(buff[offst] & 0x00ff);
                    }
                    else
                    {
                        result = stateObj.TryReadByte(out b1);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        stateObj._longlenleft--;
                        if (writeDataSizeToSnapshot)
                        {
                            // we need to write the single b1 byte to the array because we may run out of data
                            // and need to wait for another packet
                            buff[offst] = (char)((b1 & 0xff));
                            currentPacketId = IncrementSnapshotDataSize(stateObj, restartingDataSizeCount, currentPacketId, 1);
                        }

                        result = stateObj.TryReadPlpLength(false, out _);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        Debug.Assert((stateObj._longlenleft != 0), "ReadPlpUnicodeChars: Odd byte left at the end!");
                    }

                    result = stateObj.TryReadByte(out b2);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    stateObj._longlenleft--;
                    // Put it at the end of the array. At this point we know we have an extra byte.
                    buff[offst] = (char)(((b2 & 0xff) << 8) + (b1 & 0xff));
                    offst = checked((int)offst + 1);
                    charsRead++;
                    charsLeft--;
                    totalCharsRead++;

                    if (writeDataSizeToSnapshot)
                    {
                        currentPacketId = IncrementSnapshotDataSize(stateObj, restartingDataSizeCount, currentPacketId, 1);
                    }
                }
                if (stateObj._longlenleft == 0)
                {
                    // Read the next chunk or cleanup state if hit the end
                    result = stateObj.TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                if (stateObj._longlenleft == 0)   // Data read complete
                {
                    break;
                }
            }

            if (writeDataSizeToSnapshot)
            {
                stateObj.SetSnapshotStorage(null);
                stateObj.ClearSnapshotDataSize();
            }

            return TdsOperationStatus.Done;

            static int IncrementSnapshotDataSize(TdsParserStateObject stateObj, bool resetting, int previousPacketId, int value)
            {
                int current = 0;
                if (resetting)
                {
                    int currentPacketId = stateObj.GetSnapshotPacketID();
                    if (previousPacketId == currentPacketId)
                    {
                        // we have already reset it the first time we saw it so just add normally
                        current = stateObj.GetSnapshotDataSize();
                    }
                    else
                    {
                        // a packet we haven't seen before, reset the size
                        current = 0;
                    }

                    stateObj.AddSnapshotDataSize(current + value);

                    // return new packetid so next time we see this packet we know it isn't new
                    return currentPacketId;
                }
                else
                {
                    current = stateObj.GetSnapshotDataSize();
                    stateObj.AddSnapshotDataSize(current + value);
                    return previousPacketId;
                }
            }
        }
    }
}
