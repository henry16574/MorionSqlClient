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

        internal int ReadPlpAnsiChars(ref char[] buff, int offst, int len, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            Debug.Assert(((ulong)stateObj._longlen != TdsEnums.SQL_PLP_NULL),
                    "Out of sync plp read request");
            Debug.Assert((buff == null && offst == 0) || (buff.Length >= offst + len), "Invalid length sent to ReadPlpAnsiChars()!");

            if (len <= 0)
            {
                return 0;
            }

            if (stateObj._longlen == 0 && !stateObj.HasPlpPendingCharsOrBytes)
            {
                Debug.Assert(stateObj._longlenleft == 0);
                return 0;       // No data
            }

            int charsLeft = len;
            int totalcharsRead = 0;

            if (stateObj._plpPendingChar >= 0)
            {
                buff[offst++] = (char)stateObj._plpPendingChar;
                stateObj._plpPendingChar = -1;
                charsLeft--;
                totalcharsRead++;
                if (charsLeft == 0)
                {
                    if (stateObj._longlen == 0 && !stateObj.HasPlpPendingCharsOrBytes)
                    {
                        stateObj.ResetPlpDecoderState();
                    }
                    return totalcharsRead;
                }
            }

            if (stateObj._longlen > 0 && stateObj._longlenleft == 0 && stateObj._plpLeftOverCount == 0)
            {
                stateObj.ReadPlpLength(false);
                if (stateObj._longlenleft == 0)
                { // Data read complete
                    stateObj.ResetPlpDecoderState();
                    return totalcharsRead;
                }
            }

            if (stateObj._plpdecoder == null)
            {
                Encoding enc = metadata.Encoding;

                if (enc == null)
                {
                    if (_defaultEncoding == null)
                    {
                        ThrowUnsupportedCollationEncountered(stateObj);
                    }

                    enc = _defaultEncoding;
                }
                stateObj._plpdecoder = enc.GetDecoder();
            }

            while (charsLeft > 0)
            {
                byte[] srcBuf;
                int srcOffset;
                int srcCount;
                bool fromLeftOver;

                if (stateObj._plpLeftOverCount > 0)
                {
                    srcBuf = stateObj._plpLeftOverBytes;
                    srcOffset = stateObj._plpLeftOverOffset;
                    srcCount = stateObj._plpLeftOverCount;
                    fromLeftOver = true;
                }
                else
                {
                    if (stateObj._longlen == 0)
                    {
                        stateObj.ResetPlpDecoderState();
                        break;
                    }

                    if (stateObj._longlenleft == 0)
                    {
                        stateObj.ReadPlpLength(false);
                        if (stateObj._longlenleft == 0)
                        {
                            DecodePlpBytesStep(Array.Empty<byte>(), 0, 0, flush: true, buff, ref offst, ref charsLeft, ref totalcharsRead, stateObj);
                            if (!stateObj.HasPlpPendingCharsOrBytes)
                            {
                                stateObj.ResetPlpDecoderState();
                            }
                            break;
                        }
                    }

                    int bytesToRead = (int)Math.Min(stateObj._longlenleft, (ulong)charsLeft);
                    if ((stateObj._bTmp == null) || (stateObj._bTmp.Length < bytesToRead))
                    {
                        // Grow the array
                        stateObj._bTmp = new byte[bytesToRead];
                    }

                    srcCount = stateObj.ReadPlpBytesChunk(stateObj._bTmp, 0, bytesToRead);
                    srcBuf = stateObj._bTmp;
                    srcOffset = 0;
                    fromLeftOver = false;

                    if (stateObj._longlenleft == 0)
                    { // Read the next chunk or cleanup state if hit the end
                        stateObj.ReadPlpLength(false);
                    }
                }

                bool atPlpEof = !fromLeftOver && stateObj._longlenleft == 0;
                int bytesUsed = DecodePlpBytesStep(srcBuf, srcOffset, srcCount, flush: false, buff, ref offst, ref charsLeft, ref totalcharsRead, stateObj);

                int remainingBytes = srcCount - bytesUsed;
                if (fromLeftOver)
                {
                    if (remainingBytes > 0)
                    {
                        stateObj._plpLeftOverOffset = srcOffset + bytesUsed;
                        stateObj._plpLeftOverCount = remainingBytes;
                    }
                    else
                    {
                        stateObj._plpLeftOverOffset = 0;
                        stateObj._plpLeftOverCount = 0;
                    }
                }
                else if (remainingBytes > 0)
                {
                    if (stateObj._plpLeftOverBytes == null || stateObj._plpLeftOverBytes.Length < remainingBytes)
                    {
                        stateObj._plpLeftOverBytes = new byte[Math.Max(8, remainingBytes)];
                    }
                    Buffer.BlockCopy(srcBuf, srcOffset + bytesUsed, stateObj._plpLeftOverBytes, 0, remainingBytes);
                    stateObj._plpLeftOverOffset = 0;
                    stateObj._plpLeftOverCount = remainingBytes;
                }

                if (atPlpEof && stateObj._plpLeftOverCount == 0 && charsLeft > 0)
                {
                    DecodePlpBytesStep(Array.Empty<byte>(), 0, 0, flush: true, buff, ref offst, ref charsLeft, ref totalcharsRead, stateObj);
                }

                if (stateObj._longlenleft == 0 && !stateObj.HasPlpPendingCharsOrBytes)
                { // Data read complete
                    stateObj.ResetPlpDecoderState();
                    break;
                }
            }
            return totalcharsRead;
        }

        private static int DecodePlpBytesStep(
            byte[] srcBuf,
            int srcOffset,
            int srcCount,
            bool flush,
            char[] buff,
            ref int offst,
            ref int charsLeft,
            ref int totalcharsRead,
            TdsParserStateObject stateObj)
        {
            int bytesUsed;
            int charsRead;
            if (charsLeft == 1)
            {
                char[] scratch = (stateObj._plpCharScratch ??= new char[2]);
                stateObj._plpdecoder.Convert(srcBuf, srcOffset, srcCount, scratch, 0, 2, flush, out bytesUsed, out charsRead, out _);
                if (charsRead > 0)
                {
                    buff[offst++] = scratch[0];
                    charsLeft--;
                    totalcharsRead++;
                    if (charsRead == 2)
                    {
                        stateObj._plpPendingChar = scratch[1];
                    }
                }
            }
            else
            {
                stateObj._plpdecoder.Convert(srcBuf, srcOffset, srcCount, buff, offst, charsLeft, flush, out bytesUsed, out charsRead, out _);
                offst += charsRead;
                charsLeft -= charsRead;
                totalcharsRead += charsRead;
            }
            return bytesUsed;
        }

        // ensure value is not null and does not have an NBC bit set for it before using this method
        internal ulong SkipPlpValue(ulong cb, TdsParserStateObject stateObj)
        {
            ulong skipped;
            Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TrySkipPlpValue(cb, stateObj, out skipped);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return skipped;
        }

        internal TdsOperationStatus TrySkipPlpValue(ulong cb, TdsParserStateObject stateObj, out ulong totalBytesSkipped)
        {
            // Read and skip cb bytes or until  ReadPlpLength returns 0.
            int bytesSkipped;
            TdsOperationStatus result;
            totalBytesSkipped = 0;

            if (stateObj._longlenleft == 0)
            {
                result = stateObj.TryReadPlpLength(false, out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            while ((totalBytesSkipped < cb) &&
                    (stateObj._longlenleft > 0))
            {
                if (stateObj._longlenleft > int.MaxValue)
                {
                    bytesSkipped = int.MaxValue;
                }
                else
                {
                    bytesSkipped = (int)stateObj._longlenleft;
                }

                bytesSkipped = ((cb - totalBytesSkipped) < (ulong)bytesSkipped) ? (int)(cb - totalBytesSkipped) : bytesSkipped;

                result = stateObj.TrySkipBytes(bytesSkipped);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                stateObj._longlenleft -= (ulong)bytesSkipped;
                totalBytesSkipped += (ulong)bytesSkipped;

                if (stateObj._longlenleft == 0)
                {
                    result = stateObj.TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }

            return TdsOperationStatus.Done;
        }

        internal ulong PlpBytesLeft(TdsParserStateObject stateObj)
        {
            if ((stateObj._longlen != 0) && (stateObj._longlenleft == 0))
            {
                stateObj.ReadPlpLength(false);
            }

            return stateObj._longlenleft;
        }

        internal TdsOperationStatus TryPlpBytesLeft(TdsParserStateObject stateObj, out ulong left)
        {
            if ((stateObj._longlen != 0) && (stateObj._longlenleft == 0))
            {
                TdsOperationStatus result = stateObj.TryReadPlpLength(false, out left);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            left = stateObj._longlenleft;
            return TdsOperationStatus.Done;
        }

        private const ulong _indeterminateSize = 0xffffffffffffffff;        // Represents unknown size

        internal ulong PlpBytesTotalLength(TdsParserStateObject stateObj)
        {
            if (stateObj._longlen == TdsEnums.SQL_PLP_UNKNOWNLEN)
            {
                return _indeterminateSize;
            }
            else if (stateObj._longlen == TdsEnums.SQL_PLP_NULL)
            {
                return 0;
            }

            return stateObj._longlen;
        }

        const string StateTraceFormatString = "\n\t"
                                        + "         _physicalStateObj = {0}\n\t"
                                        + "         _pMarsPhysicalConObj = {1}\n\t"
                                        + "         _state = {2}\n\t"
                                        + "         _server = {3}\n\t"
                                        + "         _fResetConnection = {4}\n\t"
                                        + "         _defaultCollation = {5}\n\t"
                                        + "         _defaultCodePage = {6}\n\t"
                                        + "         _defaultLCID = {7}\n\t"
                                        + "         _defaultEncoding = {8}\n\t"
                                        + "         _encryptionOption = {9}\n\t"
                                        + "         _currentTransaction = {10}\n\t"
                                        + "         _pendingTransaction = {11}\n\t"
                                        + "         _retainedTransactionId = {12}\n\t"
                                        + "         _nonTransactedOpenResultCount = {13}\n\t"
                                        + "         _connHandler = {14}\n\t"
                                        + "         _fMARS = {15}\n\t"
                                        + "         _sessionPool = {16}\n\t"
                                        + "         _errors = {17}\n\t"
                                        + "         _warnings = {18}\n\t"
                                        + "         _attentionErrors = {19}\n\t"
                                        + "         _attentionWarnings = {20}\n\t"
                                        + "         _statistics = {21}\n\t"
                                        + "         _statisticsIsInTransaction = {22}\n\t"
                                        + "         _fPreserveTransaction = {23}\n\t"
                                        + "         _multiSubnetFailover = {24}\n\t"
                                        + "         _transparentNetworkIPResolution = {25}"
                                        ;
        internal string TraceString()
        {
            return string.Format(/*IFormatProvider*/ null,
                            StateTraceFormatString,
                            _physicalStateObj == null ? "(null)" : _physicalStateObj.ObjectID.ToString((IFormatProvider)null),
                            _pMarsPhysicalConObj == null ? "(null)" : _pMarsPhysicalConObj.ObjectID.ToString((IFormatProvider)null),
                            _state,
                            _server,
                            _fResetConnection ? bool.TrueString : bool.FalseString,
                            _defaultCollation == null ? "(null)" : _defaultCollation.TraceString(),
                            _defaultCodePage,
                            _defaultLCID,
                            TraceObjectClass(_defaultEncoding),
                            _encryptionOption,
                            _currentTransaction == null ? "(null)" : _currentTransaction.TraceString(),
                            _pendingTransaction == null ? "(null)" : _pendingTransaction.TraceString(),
                            _retainedTransactionId,
                            _nonTransactedOpenResultCount,
                            _connHandler == null ? "(null)" : _connHandler.ObjectID.ToString((IFormatProvider)null),
                            _fMARS ? bool.TrueString : bool.FalseString,
                            _sessionPool == null ? "(null)" : _sessionPool.TraceString(),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.ErrorCount.ToString((IFormatProvider)null),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.WarningCount.ToString((IFormatProvider)null),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.PreAttentionErrorCount.ToString((IFormatProvider)null),
                            _physicalStateObj != null ? "(null)" : _physicalStateObj.PreAttentionWarningCount.ToString((IFormatProvider)null),
                            _statistics == null ? bool.TrueString : bool.FalseString,
                            _statisticsIsInTransaction ? bool.TrueString : bool.FalseString,
                            _fPreserveTransaction ? bool.TrueString : bool.FalseString,
                            _connHandler == null ? "(null)" : _connHandler.MultiSubnetFailover.ToString((IFormatProvider)null),
                            _connHandler == null ? "(null)" : bool.FalseString);
        }

        private string TraceObjectClass(object instance)
        {
            if (instance == null)
            {
                return "(null)";
            }
            else
            {
                return instance.GetType().ToString();
            }
        }
    }    // tdsparser
}//namespace
