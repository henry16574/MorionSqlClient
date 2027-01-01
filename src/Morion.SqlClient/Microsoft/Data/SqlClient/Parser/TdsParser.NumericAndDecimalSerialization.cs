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

        internal void WriteSqlDecimal(SqlDecimal d, TdsParserStateObject stateObj)
        {
            // sign
            if (d.IsPositive)
            {
                stateObj.WriteByte(1);
            }
            else
            {
                stateObj.WriteByte(0);
            }

            Span<uint> data = stackalloc uint[4];
#if NET
            d.WriteTdsValue(data);
#else
            SqlTypeWorkarounds.SqlDecimalWriteTdsValue(d, data);
#endif

            WriteUnsignedInt(data[0], stateObj);
            WriteUnsignedInt(data[1], stateObj);
            WriteUnsignedInt(data[2], stateObj);
            WriteUnsignedInt(data[3], stateObj);
        }

        private byte[] SerializeDecimal(decimal value, TdsParserStateObject stateObj)
        {
#if NET
            Span<int> decimalBits = stackalloc int[4];
            decimal.GetBits(value, decimalBits);
#else
            int[] decimalBits = decimal.GetBits(value);
#endif
            if (stateObj._bDecimalBytes == null)
            {
                stateObj._bDecimalBytes = new byte[17];
            }

            byte[] bytes = stateObj._bDecimalBytes;
            int current = 0;

            /*
             Returns a binary representation of a Decimal. The return value is an integer
             array with four elements. Elements 0, 1, and 2 contain the low, middle, and
             high 32 bits of the 96-bit integer part of the Decimal. Element 3 contains
             the scale factor and sign of the Decimal: bits 0-15 (the lower word) are
             unused; bits 16-23 contain a value between 0 and 28, indicating the power of
             10 to divide the 96-bit integer part by to produce the Decimal value; bits 24-
             30 are unused; and finally bit 31 indicates the sign of the Decimal value, 0
             meaning positive and 1 meaning negative.

             SQLDECIMAL/SQLNUMERIC has a byte stream of:
             struct {
                 BYTE sign; // 1 if positive, 0 if negative
                 BYTE data[];
             }

             For TDS 7.0 and above, there are always 17 bytes of data
            */

            // write the sign (note that COM and SQL are opposite)
            if (0x80000000 == (decimalBits[3] & 0x80000000))
            {
                bytes[current++] = 0;
            }
            else
            {
                bytes[current++] = 1;
            }

            byte[] bytesPart = SerializeInt(decimalBits[0], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeInt(decimalBits[1], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeInt(decimalBits[2], stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);
            current += 4;
            bytesPart = SerializeInt(0, stateObj);
            Buffer.BlockCopy(bytesPart, 0, bytes, current, 4);

            return bytes;
        }

        private void WriteDecimal(decimal value, TdsParserStateObject stateObj)
        {
#if NET
            Span<int> decimalBits = stackalloc int[4];
            decimal.GetBits(value, decimalBits);
#else
            int[] decimalBits = decimal.GetBits(value);
#endif

            /*
             Returns a binary representation of a Decimal. The return value is an integer
             array with four elements. Elements 0, 1, and 2 contain the low, middle, and
             high 32 bits of the 96-bit integer part of the Decimal. Element 3 contains
             the scale factor and sign of the Decimal: bits 0-15 (the lower word) are
             unused; bits 16-23 contain a value between 0 and 28, indicating the power of
             10 to divide the 96-bit integer part by to produce the Decimal value; bits 24-
             30 are unused; and finally bit 31 indicates the sign of the Decimal value, 0
             meaning positive and 1 meaning negative.

             SQLDECIMAL/SQLNUMERIC has a byte stream of:
             struct {
                 BYTE sign; // 1 if positive, 0 if negative
                 BYTE data[];
             }

             For TDS 7.0 and above, there are always 17 bytes of data
            */

            // write the sign (note that COM and SQL are opposite)
            if ((decimalBits[3] & 0x80000000) == 0x80000000)
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte(1);
            }

            WriteInt(decimalBits[0], stateObj);
            WriteInt(decimalBits[1], stateObj);
            WriteInt(decimalBits[2], stateObj);
            WriteInt(0, stateObj);
        }

        private void WriteIdentifier(string s, TdsParserStateObject stateObj)
        {
            if (s != null)
            {
                stateObj.WriteByte(checked((byte)s.Length));
                WriteString(s, stateObj);
            }
            else
            {
                stateObj.WriteByte((byte)0);
            }
        }

        private void WriteIdentifierWithShortLength(string s, TdsParserStateObject stateObj)
        {
            if (s != null)
            {
                WriteShort(checked((short)s.Length), stateObj);
                WriteString(s, stateObj);
            }
            else
            {
                WriteShort(0, stateObj);
            }
        }

        private Task WriteString(string s, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            return WriteString(s, s.Length, 0, stateObj, canAccumulate);
        }

        internal byte[] SerializeCharArray(char[] carr, int length, int offset)
        {
            int cBytes = ADP.CharSize * length;
            byte[] bytes = new byte[cBytes];

            CopyCharsToBytes(carr, offset, bytes, 0, length);
            return bytes;
        }

        internal Task WriteCharArray(char[] carr, int length, int offset, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            int cBytes = ADP.CharSize * length;

            if (BitConverter.IsLittleEndian)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(carr.AsSpan(offset, length));
                if (cBytes < (stateObj._outBuff.Length - stateObj._outBytesUsed))
                {
                    bytes.CopyTo(stateObj._outBuff.AsSpan(stateObj._outBytesUsed));
                    stateObj._outBytesUsed += cBytes;
                    return null;
                }

                return stateObj.WriteByteSpan(bytes, canAccumulate);
            }
            else
            {
                if (cBytes < (stateObj._outBuff.Length - stateObj._outBytesUsed))
                {
                    CopyCharsToBytes(carr, offset, stateObj._outBuff, stateObj._outBytesUsed, length);
                    stateObj._outBytesUsed += cBytes;
                    return null;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(cBytes);
                try
                {
                    CopyCharsToBytes(carr, offset, rented, 0, length);
                    return stateObj.WriteByteSpan(rented.AsSpan(0, cBytes), canAccumulate);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        internal byte[] SerializeString(string s, int length, int offset)
        {
            int cBytes = ADP.CharSize * length;
            byte[] bytes = new byte[cBytes];

            CopyStringToBytes(s, offset, bytes, 0, length);
            return bytes;
        }

        internal Task WriteString(string s, int length, int offset, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            int cBytes = ADP.CharSize * length;

            // Perf shortcut: If it fits, write directly to the outBuff
            if (cBytes < (stateObj._outBuff.Length - stateObj._outBytesUsed))
            {
                Encoding.Unicode.GetBytes(s.AsSpan(offset, length), stateObj._outBuff.AsSpan(stateObj._outBytesUsed, cBytes));
                stateObj._outBytesUsed += cBytes;
                return null;
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(cBytes);
                try
                {
                    Encoding.Unicode.GetBytes(s.AsSpan(offset, length), rented.AsSpan(0, cBytes));
                    return stateObj.WriteByteSpan(rented.AsSpan(0, cBytes), canAccumulate);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }


        private static void CopyCharsToBytes(char[] source, int sourceOffset, byte[] dest, int destOffset, int charLength)
        {
            if (!BitConverter.IsLittleEndian)
            {
                int desti = 0;
                Span<byte> span = dest.AsSpan();
                for (int srci = 0; srci < charLength; srci++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(desti + destOffset), (ushort)source[srci + sourceOffset]);
                    desti += 2;
                }
            }
            else
            {
                Buffer.BlockCopy(source, sourceOffset, dest, destOffset, charLength * ADP.CharSize);
            }
        }

        private static void CopyStringToBytes(string source, int sourceOffset, byte[] dest, int destOffset, int charLength)
        {
            Encoding.Unicode.GetBytes(source, sourceOffset, charLength, dest, destOffset);
        }

        internal static ReadOnlySpan<char> ExtractJsonCharSpan(object value, int offset, int maxCharCount)
        {
            if (offset < 0)
            {
                throw ADP.InvalidOffsetValue(offset);
            }
            if (maxCharCount <= 0)
            {
                return ReadOnlySpan<char>.Empty;
            }

            ReadOnlySpan<char> fullSpan = value switch
            {
                string s => s.AsSpan(),
                SqlString sqlStr => sqlStr.Value.AsSpan(),
                SqlChars sqlChars => sqlChars.IsNull
                    ? ReadOnlySpan<char>.Empty
                    : (sqlChars.Buffer ?? sqlChars.Value).AsSpan(0, checked((int)sqlChars.Length)),
                char[] charArr => charArr.AsSpan(),
                Microsoft.Data.SqlTypes.SqlJson sqlJson => sqlJson.Value.AsSpan(),
                _ => value.ToString().AsSpan()
            };

            if (offset >= fullSpan.Length)
            {
                return ReadOnlySpan<char>.Empty;
            }

            int charCount = Math.Min(maxCharCount, fullSpan.Length - offset);
            return fullSpan.Slice(offset, charCount);
        }

        private Task WriteUtf8PlpChars(ReadOnlySpan<char> chars, TdsParserStateObject stateObj, bool canAccumulate, bool willWriteTerminator)
        {
            if (chars.IsEmpty)
            {
                if (!willWriteTerminator)
                {
                    WriteInt(0, stateObj);
                }
                return null;
            }

            int byteCount = Encoding.UTF8.GetByteCount(chars);
            WriteInt(byteCount, stateObj);

            if (byteCount <= (stateObj._outBuff.Length - stateObj._outBytesUsed))
            {
                int written = Encoding.UTF8.GetBytes(chars, stateObj._outBuff.AsSpan(stateObj._outBytesUsed, byteCount));
                stateObj._outBytesUsed += written;
                return null;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                int written = Encoding.UTF8.GetBytes(chars, rented.AsSpan(0, byteCount));
                return stateObj.WriteByteSpan(rented.AsSpan(0, written), canAccumulate);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private Task WriteEncodingChar(string s, Encoding encoding, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            return WriteEncodingChar(s, s.Length, 0, encoding, stateObj, canAccumulate);
        }

        private byte[] SerializeEncodingChar(string s, int numChars, int offset, Encoding encoding)
        {
            // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
            // 7.0 has no support for multiple code pages in data - single code page support only
            encoding ??= _defaultEncoding;

            return encoding.GetBytes(s, offset, numChars);
        }

        private Task WriteEncodingChar(string s, int numChars, int offset, Encoding encoding, TdsParserStateObject stateObj, bool canAccumulate = true)
        {
            // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
            // 7.0 has no support for multiple code pages in data - single code page support only
            encoding ??= _defaultEncoding;

            ReadOnlySpan<char> chars = s.AsSpan(offset, numChars);
            // Optimization: if the entire string fits in the current buffer, then encode it directly
            int bytesLeft = stateObj._outBuff.Length - stateObj._outBytesUsed;
            if ((numChars <= bytesLeft) && ((encoding.GetMaxByteCount(numChars) <= bytesLeft) || (encoding.GetByteCount(chars) <= bytesLeft)))
            {
                int bytesWritten = encoding.GetBytes(chars, stateObj._outBuff.AsSpan(stateObj._outBytesUsed));
                stateObj._outBytesUsed += bytesWritten;
                return null;
            }
            else
            {
                int byteCount = encoding.GetByteCount(chars);
                byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    int bytesWritten = encoding.GetBytes(chars, rented.AsSpan(0, byteCount));
                    return stateObj.WriteByteSpan(rented.AsSpan(0, bytesWritten), canAccumulate);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        internal int GetEncodingCharLength(string value, int numChars, int charOffset, Encoding encoding)
        {
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            // if hitting 7.0 server, encoding will be null in metadata for columns or return values since
            // 7.0 has no support for multiple code pages in data - single code page support only
            if (encoding == null)
            {
                if (_defaultEncoding == null)
                {
                    ThrowUnsupportedCollationEncountered(null);
                }

                encoding = _defaultEncoding;
            }

            return encoding.GetByteCount(value, charOffset, numChars);
        }

        //
        // Returns the data stream length of the data identified by tds type or SqlMetaData returns
        // Returns either the total size or the size of the first chunk for partially length prefixed types.
        //
        internal TdsOperationStatus TryGetDataLength(TdsTypeInfo colmeta, TdsParserStateObject stateObj, out ulong length)
        {
            // Read the total length for partially length-prefixed values.
            if (colmeta.MetaType.IsPlp)
            {
                Debug.Assert(colmeta.TdsType == TdsEnums.SQLXMLTYPE ||
                             colmeta.TdsType == TdsEnums.SQLBIGVARCHAR ||
                             colmeta.TdsType == TdsEnums.SQLBIGVARBINARY ||
                             colmeta.TdsType == TdsEnums.SQLNVARCHAR ||
                             colmeta.TdsType == TdsEnums.SQLJSON ||
                             // Large UDTs is WinFS-only
                             colmeta.TdsType == TdsEnums.SQLUDT,
                             "GetDataLength:Invalid streaming datatype");
                return stateObj.TryReadPlpLength(true, out length);
            }
            else
            {
                int intLength;
                TdsOperationStatus result = TryGetTokenLength(colmeta.TdsType, stateObj, out intLength);
                if (result != TdsOperationStatus.Done)
                {
                    length = 0;
                    return result;
                }
                if (intLength < 0)
                {
                    // Length is encoded as an unsigned 32-bit value but consumed through signed
                    // allocation APIs. Reject the upper half here so the maximum accepted value
                    // remains int.MaxValue rather than wrapping into a small or negative length.
                    throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, intLength);
                }
                length = (ulong)intLength;
                return TdsOperationStatus.Done;
            }
        }

        //
        // returns the token length of the token or tds type
        // Returns -1 for partially length prefixed (plp) types for metadata info.
        // DOES NOT handle plp data streams correctly!!!
        // Plp data streams length information should be obtained from GetDataLength
        //
        internal TdsOperationStatus TryGetTokenLength(byte token, TdsParserStateObject stateObj, out int tokenLength)
        {
            Debug.Assert(token != 0, "0 length token!");
            TdsOperationStatus result;

            switch (token)
            { // rules about SQLLenMask no longer apply to new tokens (as of 7.4)
                case TdsEnums.SQLFEATUREEXTACK:
                    tokenLength = -1;
                    return TdsOperationStatus.Done;
                case TdsEnums.SQLSESSIONSTATE:
                case TdsEnums.SQLFEDAUTHINFO:
                    return stateObj.TryReadInt32(out tokenLength);
            }

            if (token == TdsEnums.SQLUDT)
            { // special case for UDTs
                tokenLength = -1; // Should we return -1 or not call GetTokenLength for UDTs?
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLRETURNVALUE)
            {
                tokenLength = -1; // RETURNVALUE has no token length field.
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLXMLTYPE)
            {
                ushort value;
                result = stateObj.TryReadUInt16(out value);
                if (result != TdsOperationStatus.Done)
                {
                    tokenLength = 0;
                    return result;
                }
                tokenLength = (int)value;
                Debug.Assert(tokenLength == TdsEnums.SQL_USHORTVARMAXLEN, "Invalid token stream for xml datatype");
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLJSON)
            {
                tokenLength = -1;
                return TdsOperationStatus.Done;
            }
            else if (token == TdsEnums.SQLVECTOR)
            {
                if (stateObj.IsSnapshotContinuing())
                {
                    tokenLength = stateObj.GetSnapshotStorageLength<byte>();
                    return TdsOperationStatus.Done;
                }
                ushort value;
                result = stateObj.TryReadUInt16(out value);
                if (result != TdsOperationStatus.Done)
                {
                    tokenLength = 0;
                    return result;
                }
                tokenLength = value;
                return TdsOperationStatus.Done;
            }

            switch (token & TdsEnums.SQLLenMask)
            {
                case TdsEnums.SQLFixedLen:
                    tokenLength = ((0x01 << ((token & 0x0c) >> 2))) & 0xff;
                    return TdsOperationStatus.Done;
                case TdsEnums.SQLZeroLen:
                    tokenLength = 0;
                    return TdsOperationStatus.Done;
                case TdsEnums.SQLVarLen:
                case TdsEnums.SQLVarCnt:
                    if (0 != (token & 0x80))
                    {
                        if (stateObj.IsSnapshotContinuing())
                        {
                            tokenLength = stateObj.GetSnapshotStorageLength<byte>();
                            Debug.Assert(tokenLength != 0, "stored buffer length on continue must contain the length of the data required for the token");
                        }
                        else
                        {
                            ushort value;
                            result = stateObj.TryReadUInt16(out value);
                            if (result != TdsOperationStatus.Done)
                            {
                                tokenLength = 0;
                                return result;
                            }
                            tokenLength = value;
                        }
                        return TdsOperationStatus.Done;
                    }
                    else if (0 == (token & 0x0c))
                    {
                        // UNDONE: This should be uint
                        return stateObj.TryReadInt32(out tokenLength);
                    }
                    else
                    {
                        byte value;
                        result = stateObj.TryReadByte(out value);
                        if (result != TdsOperationStatus.Done)
                        {
                            tokenLength = 0;
                            return result;
                        }
                        tokenLength = value;
                        return TdsOperationStatus.Done;
                    }
                default:
                    Debug.Fail("Unknown token length!");
                    tokenLength = 0;
                    return TdsOperationStatus.Done;
            }
        }

        private void ProcessAttention(TdsParserStateObject stateObj)
        {
            if (_state == TdsParserState.Closed || _state == TdsParserState.Broken)
            {
                return;
            }
            Debug.Assert(stateObj._attentionSent, "invalid attempt to ProcessAttention, attentionSent == false!");

            // Attention processing scenarios:
            // 1) EOM packet with header ST_AACK bit plus DONE with status DONE_ATTN
            // 2) Packet without ST_AACK header bit but has DONE with status DONE_ATTN
            // 3) Secondary timeout occurs while reading, break connection

            // Since errors can occur and we need to cancel prior to throwing those errors, we
            // cache away error state and then process TDS for the attention.  We restore those
            // errors after processing.
            stateObj.StoreErrorAndWarningForAttention();

            try
            {
                // Call run loop to process looking for attention ack.
                Run(RunBehavior.Attention, null, null, null, stateObj);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                // If an exception occurs - break the connection.
                // Attention error will not be thrown in this case by Run(), but other failures may.
                ADP.TraceExceptionWithoutRethrow(e);
                _state = TdsParserState.Broken;
                _connHandler.BreakConnection();

                throw;
            }

            stateObj.RestoreErrorAndWarningAfterAttention();

            Debug.Assert(!stateObj._attentionSent, "Invalid attentionSent state at end of ProcessAttention");
        }

        private static int StateValueLength(int dataLen)
        {
            return dataLen < 0xFF ? (dataLen + 1) : (dataLen + 5);
        }

        internal int WriteSessionRecoveryFeatureRequest(SessionData reconnectData, bool write /* if false just calculates the length */)
        {
            int len = 1;
            if (write)
            {
                _physicalStateObj.WriteByte(TdsEnums.FEATUREEXT_SRECOVERY);
            }
            if (reconnectData == null)
            {
                if (write)
                {
                    WriteInt(0, _physicalStateObj);
                }
                len += 4;
            }
            else
            {
                Debug.Assert(reconnectData._unrecoverableStatesCount == 0, "Unrecoverable state count should be 0");
                int initialLength = 0; // sizeof(DWORD) - length itself
                initialLength += 1 + 2 * TdsParserStaticMethods.NullAwareStringLength(reconnectData._initialDatabase);
                initialLength += 1 + 2 * TdsParserStaticMethods.NullAwareStringLength(reconnectData._initialLanguage);
                initialLength += (reconnectData._initialCollation == null) ? 1 : 6;
                for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                {
                    if (reconnectData._initialState[i] != null)
                    {
                        initialLength += 1 /* StateId*/ + StateValueLength(reconnectData._initialState[i].Length);
                    }
                }
                int currentLength = 0; // sizeof(DWORD) - length itself
                currentLength += 1 + 2 * (reconnectData._initialDatabase == reconnectData._database ? 0 : TdsParserStaticMethods.NullAwareStringLength(reconnectData._database));
                currentLength += 1 + 2 * (reconnectData._initialLanguage == reconnectData._language ? 0 : TdsParserStaticMethods.NullAwareStringLength(reconnectData._language));
                currentLength += (reconnectData._collation != null && !SqlCollation.Equals(reconnectData._collation, reconnectData._initialCollation)) ? 6 : 1;
                bool[] writeState = new bool[SessionData._maxNumberOfSessionStates];
                for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                {
                    if (reconnectData._delta[i] != null)
                    {
                        Debug.Assert(reconnectData._delta[i]._recoverable, "State should be recoverable");
                        writeState[i] = true;
                        if (reconnectData._initialState[i] != null && reconnectData._initialState[i].Length == reconnectData._delta[i]._dataLength)
                        {
                            writeState[i] = false;
                            for (int j = 0; j < reconnectData._delta[i]._dataLength; j++)
                            {
                                if (reconnectData._initialState[i][j] != reconnectData._delta[i]._data[j])
                                {
                                    writeState[i] = true;
                                    break;
                                }
                            }
                        }
                        if (writeState[i])
                        {
                            currentLength += 1 /* StateId*/ + StateValueLength(reconnectData._delta[i]._dataLength);
                        }
                    }
                }
                if (write)
                {
                    WriteInt(8 + initialLength + currentLength, _physicalStateObj); // length of data w/o total length (initial + current + 2 * sizeof(DWORD))
                    WriteInt(initialLength, _physicalStateObj);
                    WriteIdentifier(reconnectData._initialDatabase, _physicalStateObj);
                    WriteCollation(reconnectData._initialCollation, _physicalStateObj);
                    WriteIdentifier(reconnectData._initialLanguage, _physicalStateObj);
                    for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                    {
                        if (reconnectData._initialState[i] != null)
                        {
                            _physicalStateObj.WriteByte((byte)i);
                            if (reconnectData._initialState[i].Length < 0xFF)
                            {
                                _physicalStateObj.WriteByte((byte)reconnectData._initialState[i].Length);
                            }
                            else
                            {
                                _physicalStateObj.WriteByte(0xFF);
                                WriteInt(reconnectData._initialState[i].Length, _physicalStateObj);
                            }
                            _physicalStateObj.WriteByteArray(reconnectData._initialState[i], reconnectData._initialState[i].Length, 0);
                        }
                    }
                    WriteInt(currentLength, _physicalStateObj);
                    WriteIdentifier(reconnectData._database != reconnectData._initialDatabase ? reconnectData._database : null, _physicalStateObj);
                    WriteCollation(SqlCollation.Equals(reconnectData._initialCollation, reconnectData._collation) ? null : reconnectData._collation, _physicalStateObj);
                    WriteIdentifier(reconnectData._language != reconnectData._initialLanguage ? reconnectData._language : null, _physicalStateObj);
                    for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
                    {
                        if (writeState[i])
                        {
                            _physicalStateObj.WriteByte((byte)i);
                            if (reconnectData._delta[i]._dataLength < 0xFF)
                            {
                                _physicalStateObj.WriteByte((byte)reconnectData._delta[i]._dataLength);
                            }
                            else
                            {
                                _physicalStateObj.WriteByte(0xFF);
                                WriteInt(reconnectData._delta[i]._dataLength, _physicalStateObj);
                            }
                            _physicalStateObj.WriteByteArray(reconnectData._delta[i]._data, reconnectData._delta[i]._dataLength, 0);
                        }
                    }
                }
                len += initialLength + currentLength + 12 /* length fields (initial, current, total) */;
            }
            return len;
        }
    }
}
