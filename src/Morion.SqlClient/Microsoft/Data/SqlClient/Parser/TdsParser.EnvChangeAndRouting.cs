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

        private TdsOperationStatus TryProcessEnvChange(int tokenLength, TdsParserStateObject stateObj, out SqlEnvChange sqlEnvChange)
        {
            // There could be multiple environment change messages following this token.
            byte byteLength;
            int processedLength = 0;
            SqlEnvChange head = null;
            SqlEnvChange tail = null;
            SqlEnvChange unlinked = null;
            bool completed = false;

            sqlEnvChange = null;

            try
            {
                while (tokenLength > processedLength)
                {
                    SqlEnvChange env = SqlEnvChange.Rent();
                    unlinked = env;
                    TdsOperationStatus result = stateObj.TryReadByte(out env._type);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    if (head is null)
                    {
                        head = env;
                        tail = env;
                    }
                    else
                    {
                        tail._next = env;
                        tail = env;
                    }
                    unlinked = null;

                switch (env._type)
                {
                    case TdsEnums.ENV_DATABASE:
                    case TdsEnums.ENV_LANG:
                        result = TryReadTwoStringFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    // TdsEnums.ENV_CHARSET (3) is only supported in TDS <= 7 which is no longer supported

                    case TdsEnums.ENV_PACKETSIZE:
                        // take care of packet size right here
                        Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                        if (TryReadTwoStringFields(env, stateObj) != TdsOperationStatus.Done)
                        {
                            // Changing packet size does not support retry, should not pend"
                            throw SQL.SynchronousCallMayNotPend();
                        }

                        // Only set on physical state object - this should only occur on LoginAck prior
                        // to MARS initialization!
                        int packetSize = int.Parse(env._newValue, NumberStyles.Integer, CultureInfo.InvariantCulture);

                        SqlClientEventSource.Log.TryTraceEvent("{0}.{1} | Info | Server sent env packet size change of {2}, ClientConnectionID {3}",
                            nameof(TdsParser), nameof(TryProcessEnvChange), packetSize, _connHandler._clientConnectionId);

                        if (_physicalStateObj.SetPacketSize(packetSize))
                        {
                            // If packet size changed, we need to release our SNIPackets since
                            // those are tied to packet size of connection.
                            _physicalStateObj.ClearAllWritePackets();

                            // Update SNI ConsumerInfo value to be resulting packet size
                            uint unsignedPacketSize = (uint)packetSize;
                            uint bufferSizeResult = _physicalStateObj.SetConnectionBufferSize(ref unsignedPacketSize);

                            Debug.Assert(bufferSizeResult == TdsEnums.SNI_SUCCESS, "Unexpected failure state upon calling SNISetInfo");
                        }

                        break;

                    // TdsEnums.ENV_LOCALE (5) is only supported in TDS <= 7 which is no longer supported

                    // TdsEnums.ENV_COMPFLAGS (6) is only supported in TDS <= 7 which is no longer supported

                    case TdsEnums.ENV_COLLATION:
                        Debug.Assert(env._newLength == 5 || env._newLength == 0, "Improper length in new collation!");
                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newLength = byteLength;
                        if (env._newLength == 5)
                        {
                            uint colInfo;
                            byte colSortId;
                            if ((stateObj._inBytesRead - stateObj._inBytesUsed) >= 5 && stateObj._inBytesPacket >= 5)
                            {
                                ReadOnlySpan<byte> colSpan = stateObj.CurrentInBuffer.AsSpan(stateObj._inBytesUsed, 5);
                                colInfo = BinaryPrimitives.ReadUInt32LittleEndian(colSpan);
                                colSortId = colSpan[4];
                                stateObj._inBytesUsed += 5;
                                stateObj._inBytesPacket -= 5;
                                if (_defaultCollation != null && _defaultCollation._info == colInfo && _defaultCollation._sortId == colSortId)
                                {
                                    env._newCollation = _defaultCollation;
                                }
                                else
                                {
                                    env._newCollation = new SqlCollation(colInfo, colSortId);
                                }
                            }
                            else
                            {
                                result = TryProcessCollation(stateObj, out env._newCollation);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            // Give the parser the new collation values in case parameters don't specify one
                            if (!ReferenceEquals(_defaultCollation, env._newCollation))
                            {
                                _defaultCollation = env._newCollation;

                                // UTF8 collation
                                if (env._newCollation.IsUTF8)
                                {
                                    _defaultEncoding = s_utf8EncodingWithoutBom;
                                }
                                else
                                {
                                    int newCodePage = GetCodePage(env._newCollation, stateObj);
                                    if (newCodePage != _defaultCodePage)
                                    {
                                        _defaultCodePage = newCodePage;
                                        _defaultEncoding = System.Text.Encoding.GetEncoding(_defaultCodePage);
                                    }
                                }
                                _defaultLCID = env._newCollation.LCID;
                            }
                        }

                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._oldLength = byteLength;
                        Debug.Assert(env._oldLength == 5 || env._oldLength == 0, "Improper length in old collation!");
                        if (env._oldLength == 5)
                        {
                            // The old collation is not used; skip past it directly.
                            result = stateObj.TrySkipBytes(5);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        env._length = 3 + env._newLength + env._oldLength;
                        break;

                    case TdsEnums.ENV_BEGINTRAN:
                    case TdsEnums.ENV_COMMITTRAN:
                    case TdsEnums.ENV_ROLLBACKTRAN:
                    case TdsEnums.ENV_ENLISTDTC:
                    case TdsEnums.ENV_DEFECTDTC:
                    case TdsEnums.ENV_TRANSACTIONENDED:
                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newLength = byteLength;
                        Debug.Assert(env._newLength == 0 || env._newLength == 8, "Improper length for new transaction id!");

                        if (env._newLength > 0)
                        {
                            result = stateObj.TryReadInt64(out env._newLongValue);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            Debug.Assert(env._newLongValue != SqlInternalTransaction.NullTransactionId, "New transaction id is null?"); // the server guarantees that zero is an invalid transaction id.
                        }
                        else
                        {
                            env._newLongValue = SqlInternalTransaction.NullTransactionId; // the server guarantees that zero is an invalid transaction id.
                        }

                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._oldLength = byteLength;
                        Debug.Assert(env._oldLength == 0 || env._oldLength == 8, "Improper length for old transaction id!");

                        if (env._oldLength > 0)
                        {
                            result = stateObj.TryReadInt64(out env._oldLongValue);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            Debug.Assert(env._oldLongValue != SqlInternalTransaction.NullTransactionId, "Old transaction id is null?"); // the server guarantees that zero is an invalid transaction id.
                        }
                        else
                        {
                            env._oldLongValue = SqlInternalTransaction.NullTransactionId; // the server guarantees that zero is an invalid transaction id.
                        }

                        // env.length includes 1 byte type token
                        env._length = 3 + env._newLength + env._oldLength;
                        break;

                    case TdsEnums.ENV_LOGSHIPNODE:
                        // env.newBinValue is secondary node, env.oldBinValue is witness node
                        // comes before LoginAck so we can't assert this
                        result = TryReadTwoStringFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    case TdsEnums.ENV_PROMOTETRANSACTION:
                        result = stateObj.TryReadInt32(out env._newLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            // new value has 4 byte length
                            return result;
                        }
                        if (env._newLength < 0 || env._newLength > TdsEnums.MaxPromoteTransactionLength)
                        {
                            throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, env._newLength);
                        }
                        // read new value with 4 byte length
                        env._newBinValue = new byte[env._newLength];
                        result = stateObj.TryReadByteArray(env._newBinValue, env._newLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        result = stateObj.TryReadByte(out byteLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._oldLength = byteLength;
                        Debug.Assert(0 == env._oldLength, "old length should be zero");

                        // env.length includes 1 byte for type token
                        env._length = 5 + env._newLength;
                        break;

                    case TdsEnums.ENV_TRANSACTIONMANAGERADDRESS:
                    case TdsEnums.ENV_SPRESETCONNECTIONACK:
                        result = TryReadTwoBinaryFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    case TdsEnums.ENV_USERINSTANCE:
                        result = TryReadTwoStringFields(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;

                    case TdsEnums.ENV_ROUTING:
                    {
                        ushort newLength;
                        result = stateObj.TryReadUInt16(out newLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newLength = newLength;
                        byte protocol;
                        result = stateObj.TryReadByte(out protocol);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        ushort port;
                        result = stateObj.TryReadUInt16(out port);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        ushort serverLen;
                        result = stateObj.TryReadUInt16(out serverLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        string serverName;
                        result = stateObj.TryReadString(serverLen, out serverName);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        env._newRoutingInfo = new TdsEnvChangeRoutingInfo(protocol, port, serverName);
                        ushort oldLength;
                        result = stateObj.TryReadUInt16(out oldLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        result = stateObj.TrySkipBytes(oldLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        // Set the total length of the token
                        // total = headers + size of new value + size of old value
                        // headers = token id+newLengthHeader+oldLengthHeader = sizeof(byte) + 2*sizeof(UInt16) = 5
                        env._length = env._newLength + oldLength + 5;
                        break;
                    }

                    case TdsEnums.ENV_ENHANCEDROUTING:
                    {
                        result = TryProcessEnhancedRoutingToken(env, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        break;
                    }

                    default:
                        Debug.Fail("Unknown environment change token: " + env._type);
                        break;
                }
                processedLength += env._length;
            }

                sqlEnvChange = head;
                completed = true;
                return TdsOperationStatus.Done;
            }
            finally
            {
                if (!completed)
                {
                    ReturnEnvChangeList(head, unlinked);
                }
            }
        }

        /// <summary>
        /// Processes an enhanced routing ENVCHANGE token from the TDS stream.
        /// This token contains the routing information for the connection, including the protocol,
        /// port, server name, and database name. The enhanced routing token has the following structure:
        /// <list type="bullet">
        ///     <item>NewValueLength (USHORT) - length of the new value</item>
        ///     <item>Protocol (BYTE) - routing protocol (must be 0 = TCP)</item>
        ///     <item>Port (USHORT) - routing port number</item>
        ///     <item>AlternateServerNameLength (USHORT) - length of the alternate server name in characters</item>
        ///     <item>AlternateServerName (UNICODE_STRING) - the server name to route to</item>
        ///     <item>AlternateDatabaseNameLength (USHORT) - length of the alternate database name in characters</item>
        ///     <item>AlternateDatabaseName (UNICODE_STRING) - the database name to route to</item>
        ///     <item>OldValueLength (USHORT) - length of the old value</item>
        ///     <item>OldValue (BYTE[]) - old value (skipped)</item>
        /// </list>
        /// </summary>
        private TdsOperationStatus TryProcessEnhancedRoutingToken(SqlEnvChange env, TdsParserStateObject stateObj)
        {
            ushort newLength;
            TdsOperationStatus result = stateObj.TryReadUInt16(out newLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            env._newLength = newLength;

            byte protocol;
            result = stateObj.TryReadByte(out protocol);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort port;
            result = stateObj.TryReadUInt16(out port);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort serverLen;
            result = stateObj.TryReadUInt16(out serverLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string serverName;
            result = stateObj.TryReadString(serverLen, out serverName);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort databaseLen;
            result = stateObj.TryReadUInt16(out databaseLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string databaseName;
            result = stateObj.TryReadString(databaseLen, out databaseName);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            env._newRoutingInfo = new TdsEnvChangeRoutingInfo(protocol, port, serverName, databaseName);

            ushort oldLength;
            result = stateObj.TryReadUInt16(out oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TrySkipBytes(oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // 5 = 2*sizeof(UInt16)+sizeof(byte) [token+newLength+oldLength]
            env._length = env._newLength + oldLength + 5;

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadTwoBinaryFields(SqlEnvChange env, TdsParserStateObject stateObj)
        {
            // Used by ProcessEnvChangeToken
            byte byteLength;
            TdsOperationStatus result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            env._newLength = byteLength;
            env._newBinValue = ArrayPool<byte>.Shared.Rent(env._newLength);
            env._newBinRented = true;
            result = stateObj.TryReadByteArray(env._newBinValue, env._newLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            env._oldLength = byteLength;
            env._oldBinValue = ArrayPool<byte>.Shared.Rent(env._oldLength);
            env._oldBinRented = true;
            result = stateObj.TryReadByteArray(env._oldBinValue, env._oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // env.length includes 1 byte type token
            env._length = 3 + env._newLength + env._oldLength;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadTwoStringFields(SqlEnvChange env, TdsParserStateObject stateObj)
        {
            // Used by ProcessEnvChangeToken
            byte newLength, oldLength;
            string newValue;
            TdsOperationStatus result = stateObj.TryReadByte(out newLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string expectedMatch = env._type == TdsEnums.ENV_DATABASE
                ? _connHandler?.CurrentDatabase
                : (env._type == TdsEnums.ENV_LANG ? _connHandler?._currentLanguage : null);

            int newByteLen = newLength * 2;
            if (BitConverter.IsLittleEndian
                && expectedMatch != null
                && expectedMatch.Length == newLength
                && (stateObj._inBytesRead - stateObj._inBytesUsed) >= newByteLen
                && stateObj._inBytesPacket >= newByteLen
                && MemoryMarshal.AsBytes(expectedMatch.AsSpan()).SequenceEqual(stateObj.CurrentInBuffer.AsSpan(stateObj._inBytesUsed, newByteLen)))
            {
                stateObj._inBytesUsed += newByteLen;
                stateObj._inBytesPacket -= newByteLen;
                newValue = expectedMatch;
            }
            else
            {
                result = stateObj.TryReadString(newLength, out newValue);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            result = stateObj.TryReadByte(out oldLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            // The old value is not used; skip past it directly.
            if (oldLength > 0)
            {
                result = stateObj.TrySkipBytes(oldLength * 2);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            env._newLength = newLength;
            env._newValue = newValue;
            env._oldLength = oldLength;

            // env.length includes 1 byte type token
            env._length = 3 + env._newLength * 2 + env._oldLength * 2;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessDone(SqlCommand cmd, SqlDataReader reader, ref RunBehavior run, TdsParserStateObject stateObj)
        {
            ushort curCmd;
            ushort status;
            int count;

            if (LocalAppContextSwitches.MakeReadAsyncBlocking)
            {
                // Don't retry TryProcessDone
                stateObj._syncOverAsync = true;
            }

            // status
            // command
            // rowcount (valid only if DONE_COUNT bit is set)

            TdsOperationStatus result = stateObj.TryReadUInt16(out status);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadUInt16(out curCmd);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            long longCount;
            result = stateObj.TryReadInt64(out longCount);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            count = (int)longCount;

            // We get a done token with the attention bit set
            if (TdsEnums.DONE_ATTN == (status & TdsEnums.DONE_ATTN))
            {
                Debug.Assert(TdsEnums.DONE_MORE != (status & TdsEnums.DONE_MORE), "Not expecting DONE_MORE when receiving DONE_ATTN");
                Debug.Assert(stateObj._attentionSent, "Received attention done without sending one!");
                stateObj.HasReceivedAttention = true;
                Debug.Assert(stateObj._inBytesUsed == stateObj._inBytesRead && stateObj._inBytesPacket == 0, "DONE_ATTN received with more data left on wire");
            }
            if (cmd != null && (TdsEnums.DONE_COUNT == (status & TdsEnums.DONE_COUNT)))
            {
                if (curCmd != TdsEnums.SELECT)
                {
                    cmd.InternalRecordsAffected = count;
                }
                // Skip the bogus DONE counts sent by the server
                if (stateObj.HasReceivedColumnMetadata || (curCmd != TdsEnums.SELECT))
                {
                    cmd.OnStatementCompleted(count);
                }
            }

            stateObj.HasReceivedColumnMetadata = false;

            // Surface exception for DONE_ERROR in the case we did not receive an error token
            // in the stream, but an error occurred.  In these cases, we throw a general server error.  The
            // situations where this can occur are: an invalid buffer received from client, login error
            // and the server refused our connection, and the case where we are trying to log in but
            // the server has reached its max connection limit.  Bottom line, we need to throw general
            // error in the cases where we did not receive an error token along with the DONE_ERROR.
            if ((TdsEnums.DONE_ERROR == (TdsEnums.DONE_ERROR & status)) && stateObj.ErrorCount == 0 &&
                  stateObj.HasReceivedError == false && (RunBehavior.Clean != (RunBehavior.Clean & run)))
            {
                stateObj.AddError(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, _server, SQLMessage.SevereError(), "", 0, exception: null, batchIndex: cmd?.GetCurrentBatchIndex() ?? -1));

                if (reader != null)
                { // SQL BU DT 269516
                    if (!reader.IsInitialized)
                    {
                        run = RunBehavior.UntilDone;
                    }
                }
            }

            // Similar to above, only with a more severe error.  In this case, if we received
            // the done_srverror, this exception will be added to the collection regardless.
            // MDAC #93896.  Also, per Ashwin, the server will always break the connection in this case.
            if ((TdsEnums.DONE_SRVERROR == (TdsEnums.DONE_SRVERROR & status)) && (RunBehavior.Clean != (RunBehavior.Clean & run)))
            {
                stateObj.AddError(new SqlError(0, 0, TdsEnums.FATAL_ERROR_CLASS, _server, SQLMessage.SevereError(), "", 0, exception: null, batchIndex: cmd?.GetCurrentBatchIndex() ?? -1));

                if (reader != null)
                { // SQL BU DT 269516
                    if (!reader.IsInitialized)
                    {
                        run = RunBehavior.UntilDone;
                    }
                }
            }

            ProcessSqlStatistics(curCmd, status, count);

            // stop if the DONE_MORE bit isn't set (see above for attention handling)
            if (TdsEnums.DONE_MORE != (status & TdsEnums.DONE_MORE))
            {
                stateObj.HasReceivedError = false;
                if (stateObj._inBytesUsed >= stateObj._inBytesRead)
                {
                    stateObj.HasPendingData = false;
                }
            }

            // _pendingData set by e.g. 'TdsExecuteSQLBatch'
            // _hasOpenResult always set to true by 'WriteMarsHeader'
            //
            if (!stateObj.HasPendingData && stateObj.HasOpenResult)
            {
                /*
                                Debug.Assert(!((sqlTransaction != null               && _distributedTransaction != null) ||
                                               (_userStartedLocalTransaction != null && _distributedTransaction != null))
                                              , "ProcessDone - have both distributed and local transactions not null!");
                */
                // WebData 112722

                stateObj.DecrementOpenResultCount();
            }

            return TdsOperationStatus.Done;
        }

        private void ProcessSqlStatistics(ushort curCmd, ushort status, int count)
        {
            // SqlStatistics bookkeeping stuff
            //
            if (_statistics != null)
            {
                // any done after row(s) counts as a resultset
                if (_statistics.WaitForDoneAfterRow)
                {
                    _statistics.SafeIncrement(ref _statistics._sumResultSets);
                    _statistics.WaitForDoneAfterRow = false;
                }

                // clear row count DONE_COUNT flag is not set
                if (!(TdsEnums.DONE_COUNT == (status & TdsEnums.DONE_COUNT)))
                {
                    count = 0;
                }

                switch (curCmd)
                {
                    case TdsEnums.INSERT:
                    case TdsEnums.DELETE:
                    case TdsEnums.UPDATE:
                    case TdsEnums.MERGE:
                        _statistics.SafeIncrement(ref _statistics._iduCount);
                        _statistics.SafeAdd(ref _statistics._iduRows, count);
                        if (!_statisticsIsInTransaction)
                        {
                            _statistics.SafeIncrement(ref _statistics._transactions);
                        }

                        break;

                    case TdsEnums.SELECT:
                        _statistics.SafeIncrement(ref _statistics._selectCount);
                        _statistics.SafeAdd(ref _statistics._selectRows, count);
                        break;

                    case TdsEnums.BEGINXACT:
                        if (!_statisticsIsInTransaction)
                        {
                            _statistics.SafeIncrement(ref _statistics._transactions);
                        }
                        _statisticsIsInTransaction = true;
                        break;

                    case TdsEnums.OPENCURSOR:
                        _statistics.SafeIncrement(ref _statistics._cursorOpens);
                        break;

                    case TdsEnums.ABORT:
                        _statisticsIsInTransaction = false;
                        break;

                    case TdsEnums.ENDXACT:
                        _statisticsIsInTransaction = false;
                        break;
                } // switch
            }
            else
            {
                switch (curCmd)
                {
                    case TdsEnums.BEGINXACT:
                        _statisticsIsInTransaction = true;
                        break;

                    case TdsEnums.ABORT:
                    case TdsEnums.ENDXACT:
                        _statisticsIsInTransaction = false;
                        break;
                }
            }
        }

        private TdsOperationStatus TryProcessFeatureExtAck(TdsParserStateObject stateObj)
        {
            // read feature ID
            byte featureId;
            do
            {
                TdsOperationStatus result = stateObj.TryReadByte(out featureId);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                if (featureId != TdsEnums.FEATUREEXT_TERMINATOR)
                {
                    uint dataLen;
                    result = stateObj.TryReadUInt32(out dataLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    if (dataLen > (uint)TdsEnums.MaxTokenDataLength)
                    {
                        throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, dataLen);
                    }
                    int dataLength = (int)dataLen;
                    byte[] data = new byte[dataLength];
                    if (dataLength > 0)
                    {
                        result = stateObj.TryReadByteArray(data, dataLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                    _connHandler.OnFeatureExtAck(featureId, data);
                }
            } while (featureId != TdsEnums.FEATUREEXT_TERMINATOR);

            // Write to DNS Cache or clean up DNS Cache for TCP protocol
            bool ret = false;
            if (_connHandler._cleanSQLDNSCaching)
            {
                ret = SQLFallbackDNSCache.Instance.DeleteDNSInfo(FQDNforDNSCache);
            }

            if (Capabilities.DnsCaching && _connHandler.pendingSQLDNSObject != null
                    && !SQLFallbackDNSCache.Instance.IsDuplicate(_connHandler.pendingSQLDNSObject))
            {
                ret = SQLFallbackDNSCache.Instance.AddDNSInfo(_connHandler.pendingSQLDNSObject);
                _connHandler.pendingSQLDNSObject = null;
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadByteString(TdsParserStateObject stateObj, out string value)
        {
            value = string.Empty;

            byte byteLen;
            TdsOperationStatus result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TryReadString(byteLen, out value);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            return TdsOperationStatus.Done;
        }
    }
}
