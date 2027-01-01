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

        // Main parse loop for the top-level tds tokens, calls back into the I*Handler interfaces
        internal TdsOperationStatus TryRun(RunBehavior runBehavior, SqlCommand cmdHandler, SqlDataReader dataStream, BulkCopySimpleResultSet bulkCopyHandler, TdsParserStateObject stateObj, out bool dataReady)
        {
            Debug.Assert((SniContext.Undefined != stateObj.SniContext) &&       // SniContext must not be Undefined
                ((stateObj._attentionSent) || ((SniContext.Snix_Execute != stateObj.SniContext) && (SniContext.Snix_SendRows != stateObj.SniContext))),  // SniContext should not be Execute or SendRows unless attention was sent (and, therefore, we are looking for an ACK)
                        $"Unexpected SniContext on call to TryRun; SniContext={stateObj.SniContext}");

            if (TdsParserState.Broken == State || TdsParserState.Closed == State)
            {
                dataReady = true;
                return TdsOperationStatus.Done; // Just in case this is called in a loop, expecting data to be returned.
            }

            TdsOperationStatus result;
            dataReady = false;

            do
            {
                // If there is data ready, but we didn't exit the loop, then something is wrong
                Debug.Assert(!dataReady, "dataReady not expected - did we forget to skip the row?");

                if (stateObj.IsTimeoutStateExpired)
                {
                    runBehavior = RunBehavior.Attention;
                }

                if (TdsParserState.Broken == State || TdsParserState.Closed == State)
                {
                    break; // jump out of the loop if the state is already broken or closed.
                }

                if (!stateObj._accumulateInfoEvents && (stateObj._pendingInfoEvents != null))
                {
                    if (RunBehavior.Clean != (RunBehavior.Clean & runBehavior))
                    {
                        SqlConnection connection = null;
                        if (_connHandler != null)
                        {
                            connection = _connHandler.Connection; // SqlInternalConnection holds the user connection object as a weak ref
                        }

                        // We are omitting checks for error.Class in the code below (see processing of INFO) since we know (and assert) that error class
                        // error.Class < TdsEnums.MIN_ERROR_CLASS for info message.
                        // Also we know that TdsEnums.MIN_ERROR_CLASS<TdsEnums.MAX_USER_CORRECTABLE_ERROR_CLASS
                        if ((connection != null) && connection.FireInfoMessageEventOnUserErrors)
                        {
                            foreach (SqlError error in stateObj._pendingInfoEvents)
                            {
                                FireInfoMessageEvent(connection, cmdHandler, stateObj, error);
                            }
                        }
                        else
                        {
                            foreach (SqlError error in stateObj._pendingInfoEvents)
                            {
                                stateObj.AddWarning(error);
                            }
                        }

                    }
                    stateObj._pendingInfoEvents = null;
                }

                byte token;
                result = stateObj.TryReadByte(out token);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (!IsValidTdsToken(token))
                {
#if DEBUG
                    string message = stateObj.DumpBuffer();
                    Debug.Fail(message);
#endif
                    _state = TdsParserState.Broken;
                    _connHandler.BreakConnection();
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.Run|ERR> Potential multi-threaded misuse of connection, unexpected TDS token found {0}", ObjectID);
#if DEBUG
                    throw new InvalidOperationException(message);
#else
                    throw SQL.ParsingErrorToken(ParsingErrorState.InvalidTdsTokenReceived, token); // MDAC 82443
#endif
                }

                int tokenLength;
                result = TryGetTokenLength(token, stateObj, out tokenLength);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                switch (token)
                {
                    case TdsEnums.SQLERROR:
                    case TdsEnums.SQLINFO:
                        {
                            if (token == TdsEnums.SQLERROR)
                            {
                                stateObj.HasReceivedError = true; // Keep track of the fact error token was received - for Done processing.
                            }

                            SqlError error;
                            result = TryProcessError(token, stateObj, cmdHandler, out error);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            if (token == TdsEnums.SQLINFO && stateObj._accumulateInfoEvents)
                            {
                                Debug.Assert(error.Class < TdsEnums.MIN_ERROR_CLASS, "INFO with class > TdsEnums.MIN_ERROR_CLASS");

                                if (stateObj._pendingInfoEvents == null)
                                {
                                    stateObj._pendingInfoEvents = new List<SqlError>();
                                }

                                stateObj._pendingInfoEvents.Add(error);
                                stateObj._syncOverAsync = true;
                                break;
                            }

                            if (RunBehavior.Clean != (RunBehavior.Clean & runBehavior))
                            {
                                // If FireInfoMessageEventOnUserErrors is true, we have to fire event without waiting.
                                // Otherwise we can go ahead and add it to errors/warnings collection.
                                SqlConnection connection = null;
                                if (_connHandler != null)
                                {
                                    connection = _connHandler.Connection; // SqlInternalConnection holds the user connection object as a weak ref
                                }

                                if ((connection != null) &&
                                    (connection.FireInfoMessageEventOnUserErrors == true) &&
                                    (error.Class <= TdsEnums.MAX_USER_CORRECTABLE_ERROR_CLASS))
                                {
                                    // Fire SqlInfoMessage here
                                    FireInfoMessageEvent(connection, cmdHandler, stateObj, error);
                                }
                                else
                                {
                                    // insert error/info into the appropriate exception - warning if info, exception if error
                                    if (error.Class < TdsEnums.MIN_ERROR_CLASS)
                                    {
                                        stateObj.AddWarning(error);
                                    }
                                    else if (error.Class < TdsEnums.FATAL_ERROR_CLASS)
                                    {
                                        // VSTFDEVDIV 479643: continue results processing for all non-fatal errors (<20)

                                        stateObj.AddError(error);

                                        // Add it to collection - but do NOT change run behavior UNLESS
                                        // we are in an ExecuteReader call - at which time we will be throwing
                                        // anyways so we need to consume all errors.  This is not the case
                                        // if we have already given out a reader.  If we have already given out
                                        // a reader we need to throw the error but not halt further processing.  We used to
                                        // halt processing.

                                        if (dataStream != null)
                                        { // Webdata 104560
                                            if (!dataStream.IsInitialized)
                                            {
                                                runBehavior = RunBehavior.UntilDone;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        stateObj.AddError(error);

                                        // Else we have a fatal error and we need to change the behavior
                                        // since we want the complete error information in the exception.
                                        // Besides - no further results will be received.
                                        runBehavior = RunBehavior.UntilDone;
                                    }
                                }
                            }
                            else if (error.Class >= TdsEnums.FATAL_ERROR_CLASS)
                            {
                                bool wasAsyncClean = !stateObj._syncOverAsync && !stateObj.IsTimeoutStateExpired;
                                stateObj.AddError(error);
                                if (wasAsyncClean)
                                {
                                    stateObj._syncOverAsync = false;
                                }
                                else
                                {
                                    runBehavior &= ~RunBehavior.ReturnImmediately;
                                }
                            }
                            break;
                        }

                    case TdsEnums.SQLCOLINFO:
                        {
                            if (dataStream != null)
                            {
                                TdsColumnMetadataToken metaDataSet;
                                result = TryProcessColInfo(dataStream.MetaData, dataStream, stateObj, out metaDataSet);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                stateObj._cleanupMetaData = metaDataSet;
                                result = dataStream.TrySetMetaData(metaDataSet, false);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                dataStream.BrowseModeInfoConsumed = true;
                            }
                            else
                            {
                                // no dataStream
                                result = stateObj.TrySkipBytes(tokenLength);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            break;
                        }

                    case TdsEnums.SQLDONE:
                    case TdsEnums.SQLDONEPROC:
                    case TdsEnums.SQLDONEINPROC:
                        {
                            // RunBehavior can be modified - see SQL BU DT 269516 & 290090
                            result = TryProcessDone(cmdHandler, dataStream, ref runBehavior, stateObj);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            if ((token == TdsEnums.SQLDONEPROC) && (cmdHandler != null))
                            {
                                cmdHandler.OnDoneProc(stateObj);
                            }

                            break;
                        }

                    case TdsEnums.SQLORDER:
                        {
                            // don't do anything with the order token so read off the pipe
                            result = stateObj.TrySkipBytes(tokenLength);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }

                    case TdsEnums.SQLENVCHANGE:
                        {
                            // ENVCHANGE must be processed synchronously (since it can modify the state of many objects)
                            stateObj._syncOverAsync = true;

                            SqlEnvChange env;
                            result = TryProcessEnvChange(tokenLength, stateObj, out env);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            while (env != null)
                            {
                                if (!Connection.IgnoreEnvChange)
                                {
                                    switch (env._type)
                                    {
                                        case TdsEnums.ENV_BEGINTRAN:
                                        case TdsEnums.ENV_ENLISTDTC:
                                            // When we get notification from the server of a new
                                            // transaction, we move any pending transaction over to
                                            // the current transaction, then we store the token in it.
                                            // if there isn't a pending transaction, then it's either
                                            // a TSQL transaction or a distributed transaction.
                                            Debug.Assert(_currentTransaction == null, "non-null current transaction with an ENV Change");
                                            _currentTransaction = _pendingTransaction;
                                            _pendingTransaction = null;

                                            if (_currentTransaction != null)
                                            {
                                                _currentTransaction.TransactionId = env._newLongValue;   // this is defined as a ULongLong in the server and in the TDS Spec.
                                            }
                                            else
                                            {
                                                TransactionType transactionType = (TdsEnums.ENV_BEGINTRAN == env._type) ? TransactionType.LocalFromTSQL : TransactionType.Distributed;
                                                _currentTransaction = new SqlInternalTransaction(_connHandler, transactionType, null, env._newLongValue);
                                            }
                                            if (_statistics != null && !_statisticsIsInTransaction)
                                            {
                                                _statistics.SafeIncrement(ref _statistics._transactions);
                                            }
                                            _statisticsIsInTransaction = true;
                                            _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                                            break;
                                        case TdsEnums.ENV_DEFECTDTC:
                                        case TdsEnums.ENV_TRANSACTIONENDED:
                                        case TdsEnums.ENV_COMMITTRAN:
                                            // SQLHOT 483
                                            //  Must clear the retain id if the server-side transaction ends by anything other
                                            //  than rollback.
                                            _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                                            goto case TdsEnums.ENV_ROLLBACKTRAN;
                                        case TdsEnums.ENV_ROLLBACKTRAN:
                                            // When we get notification of a completed transaction
                                            // we null out the current transaction.
                                            if (_currentTransaction != null)
                                            {
#if DEBUG
                                                // Check null for case where Begin and Rollback obtained in the same message.
                                                if (SqlInternalTransaction.NullTransactionId != _currentTransaction.TransactionId)
                                                {
                                                    Debug.Assert(_currentTransaction.TransactionId != env._newLongValue, "transaction id's are not equal!");
                                                }
#endif

                                                if (TdsEnums.ENV_COMMITTRAN == env._type)
                                                {
                                                    _currentTransaction.Completed(TransactionState.Committed);
                                                }
                                                else if (TdsEnums.ENV_ROLLBACKTRAN == env._type)
                                                {
                                                    //  Hold onto transaction id if distributed tran is rolled back.  This must
                                                    //  be sent to the server on subsequent executions even though the transaction
                                                    //  is considered to be rolled back.
                                                    if (_currentTransaction.IsDistributed && _currentTransaction.IsActive)
                                                    {
                                                        _retainedTransactionId = env._oldLongValue;
                                                    }
                                                    _currentTransaction.Completed(TransactionState.Aborted);
                                                }
                                                else
                                                {
                                                    // TODO: While not techically necessary at this point, we are not certain whether TransactionEnded indicates Committed, Aborted or Unknown - this is fine for now, but we should investigate.
                                                    _currentTransaction.Completed(TransactionState.Unknown);
                                                }
                                                _currentTransaction = null;
                                            }
                                            _statisticsIsInTransaction = false;
                                            break;

                                        default:
                                            _connHandler.OnEnvChange(env);
                                            break;
                                    }
                                }
                                SqlEnvChange head = env;
                                env = env._next;
                                head.ReturnToPool();
                            }
                            break;
                        }
                    case TdsEnums.SQLLOGINACK:
                        {
                            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryRun|SEC> Received login acknowledgement token");
                            result = TryProcessLoginAck(stateObj);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            _connHandler.OnLoginAck();
                            break;
                        }
                    case TdsEnums.SQLFEATUREEXTACK:
                        {
                            result = TryProcessFeatureExtAck(stateObj);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }
                    case TdsEnums.SQLFEDAUTHINFO:
                        {
                            _connHandler._federatedAuthenticationInfoReceived = true;
                            SqlFedAuthInfo info;

                            result = TryProcessFedAuthInfo(stateObj, tokenLength, out info);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            _connHandler.OnFedAuthInfo(info);
                            break;
                        }
                    case TdsEnums.SQLSESSIONSTATE:
                        {
                            result = TryProcessSessionState(stateObj, tokenLength, _connHandler._currentSessionData);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }
                    case TdsEnums.SQLCOLMETADATA:
                        {
                            if (tokenLength != TdsEnums.VARNULL)
                            {
                                bool allowMetadataCache = dataStream != null &&
                                                          !dataStream.IsCommandBehavior(CommandBehavior.KeyInfo) &&
                                                          !dataStream.IsCommandBehavior(CommandBehavior.SchemaOnly);
                                TdsColumnMetadataToken metadata;
                                result = TryProcessMetaData(tokenLength, stateObj, allowMetadataCache, out metadata);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                stateObj._cleanupMetaData = metadata;
                            }
                            else
                            {
                                if (cmdHandler != null)
                                {
                                    stateObj._cleanupMetaData = cmdHandler.MetaData;
                                }
                            }

                            byte peekedToken;
                            result = stateObj.TryPeekByte(out peekedToken);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            if (TdsEnums.SQLDATACLASSIFICATION == peekedToken)
                            {
                                byte dataClassificationToken;
                                result = stateObj.TryReadByte(out dataClassificationToken);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                Debug.Assert(TdsEnums.SQLDATACLASSIFICATION == dataClassificationToken);

                                SensitivityClassification sensitivityClassification;
                                result = TryProcessDataClassification(stateObj, out sensitivityClassification);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                if (dataStream != null)
                                {
                                    result = dataStream.TrySetSensitivityClassification(sensitivityClassification);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        return result;
                                    }
                                }

                                // update peekedToken
                                result = stateObj.TryPeekByte(out peekedToken);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            if (dataStream != null)
                            {
                                result = dataStream.TrySetMetaData(stateObj._cleanupMetaData, (TdsEnums.SQLTABNAME == peekedToken || TdsEnums.SQLCOLINFO == peekedToken));
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else if (bulkCopyHandler != null)
                            {
                                bulkCopyHandler.SetMetaData(stateObj._cleanupMetaData);
                            }
                            break;
                        }
                    case TdsEnums.SQLROW:
                    case TdsEnums.SQLNBCROW:
                        {
                            if (stateObj._cleanupMetaData == null)
                            {
                                ThrowCorruptedTdsStream();
                            }

                            if (token == TdsEnums.SQLNBCROW)
                            {
                                result = stateObj.TryStartNewRow(isNullCompressed: true, nullBitmapColumnsCount: stateObj._cleanupMetaData.Length);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else
                            {
                                result = stateObj.TryStartNewRow(isNullCompressed: false);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            if (bulkCopyHandler != null)
                            {
                                // TODO: Consider improving Bulk Copy performance by avoiding boxing.
                                result = TryProcessRow(stateObj._cleanupMetaData, bulkCopyHandler.CreateRowBuffer(), bulkCopyHandler.CreateIndexMap(), stateObj);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else if (RunBehavior.ReturnImmediately != (RunBehavior.ReturnImmediately & runBehavior))
                            {
                                result = TrySkipRow(stateObj._cleanupMetaData, stateObj);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            else
                            {
                                dataReady = true;
                            }

                            if (_statistics != null)
                            {
                                _statistics.WaitForDoneAfterRow = true;
                            }
                            break;
                        }
                    case TdsEnums.SQLRETURNSTATUS:
                        int status;
                        result = stateObj.TryReadInt32(out status);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (cmdHandler != null)
                        {
                            cmdHandler.OnReturnStatus(status);
                        }
                        break;
                    case TdsEnums.SQLRETURNVALUE:
                        {
                            result = TryProcessReturnValue(
                                tokenLength,
                                stateObj,
                                out TdsReturnValueToken returnValueToken);

                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            if (cmdHandler != null)
                            {
                                cmdHandler.OnReturnValue(returnValueToken, stateObj);
                            }
                            break;
                        }
                    case TdsEnums.SQLSSPI:
                        {
                            // token length is length of SSPI data - call ProcessSSPI with it

                            Debug.Assert(stateObj._syncOverAsync, "ProcessSSPI does not support retry, do not attempt asynchronously");
                            stateObj._syncOverAsync = true;

                            ProcessSSPI(tokenLength);
                            break;
                        }
                    case TdsEnums.SQLTABNAME:
                        {
                            if (dataStream != null)
                            {
                                TdsTableName[] tableNames;
                                result = TryProcessTableName(tokenLength, stateObj, out tableNames);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                dataStream.TableNames = tableNames;
                            }
                            else
                            {
                                result = stateObj.TrySkipBytes(tokenLength);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }
                            break;
                        }
                    case TdsEnums.SQLRESCOLSRCS:
                        {
                            result = TryProcessResColSrcs(stateObj, tokenLength);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                            break;
                        }

                    // deprecated
                    case TdsEnums.SQLALTMETADATA:
                        {
                            stateObj.CloneCleanupAltMetaDataSetArray();

                            if (stateObj._cleanupAltMetaDataSetArray == null)
                            {
                                // create object on demand (lazy creation)
                                stateObj._cleanupAltMetaDataSetArray = new TdsAltMetadataCollection();
                            }

                            TdsColumnMetadataToken cleanupAltMetaDataSet;
                            result = TryProcessAltMetaData(tokenLength, stateObj, out cleanupAltMetaDataSet);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            stateObj._cleanupAltMetaDataSetArray.SetAltMetadata(cleanupAltMetaDataSet);
                            if (dataStream != null)
                            {
                                byte metadataConsumedByte;
                                result = stateObj.TryPeekByte(out metadataConsumedByte);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                result = dataStream.TrySetAltMetaDataSet(cleanupAltMetaDataSet, (TdsEnums.SQLALTMETADATA != metadataConsumedByte));
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                            }

                            break;
                        }
                    case TdsEnums.SQLALTROW:
                        {
                            if (stateObj._cleanupAltMetaDataSetArray == null)
                            {
                                ThrowCorruptedTdsStream();
                            }

                            result = stateObj.TryStartNewRow(isNullCompressed: false);
                            if (result != TdsOperationStatus.Done)
                            {
                                // altrows are not currently null compressed
                                return result;
                            }

                            // read will call run until dataReady. Must not read any data if return immediately set
                            if (RunBehavior.ReturnImmediately != (RunBehavior.ReturnImmediately & runBehavior))
                            {
                                ushort altRowId;
                                result = stateObj.TryReadUInt16(out altRowId);
                                if (result != TdsOperationStatus.Done)
                                {
                                    // get altRowId
                                    return result;
                                }

                                TdsColumnMetadataToken metadata =
                                    stateObj._cleanupAltMetaDataSetArray.GetAltMetadata(altRowId);
                                if (metadata == null)
                                {
                                    ThrowCorruptedTdsStream();
                                }

                                result = TrySkipRow(metadata, stateObj);
                                if (result != TdsOperationStatus.Done)
                                {
                                    // skip altRow
                                    return result;
                                }
                            }
                            else
                            {
                                dataReady = true;
                            }

                            break;
                        }

                    default:
                        Debug.Fail("Unhandled token:  " + token.ToString(CultureInfo.InvariantCulture));
                        break;
                }

                Debug.Assert(stateObj.HasPendingData || !dataReady, "dataReady is set, but there is no pending data");
            }

            // Loop while data pending & runbehavior not return immediately, OR
            // if in attention case, loop while no more pending data & attention has not yet been
            // received.
            while ((stateObj.HasPendingData &&
                    (RunBehavior.ReturnImmediately != (RunBehavior.ReturnImmediately & runBehavior))) ||
                (!stateObj.HasPendingData && stateObj._attentionSent && !stateObj.HasReceivedAttention &&
                    ((RunBehavior.Clean | RunBehavior.ReturnImmediately) != ((RunBehavior.Clean | RunBehavior.ReturnImmediately) & runBehavior))));

#if DEBUG
            if ((stateObj.HasPendingData) && (!dataReady) &&
                (((RunBehavior.Clean | RunBehavior.ReturnImmediately) != ((RunBehavior.Clean | RunBehavior.ReturnImmediately) & runBehavior)) ||
                 (stateObj._inBytesPacket > 0 && stateObj._inBytesUsed < stateObj._inBytesRead)))
            {
                byte token;
                result = stateObj.TryPeekByte(out token);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                Debug.Assert(IsValidTdsToken(token), $"DataReady is false, but next token is not valid: {token,-2:X2}");
            }
#endif

            if (!stateObj.HasPendingData)
            {
                if (CurrentTransaction != null)
                {
                    CurrentTransaction.Activate();
                }
            }

            // if we received an attention (but this thread didn't send it) then
            // we throw an Operation Cancelled error
            if (stateObj.HasReceivedAttention)
            {
                // Dev11 #344723: SqlClient stress test suspends System_Data!Tcp::ReadSync via a call to SqlDataReader::Close
                // Spin until SendAttention has cleared _attentionSending, this prevents a race condition between receiving the attention ACK and setting _attentionSent
                TryRunSetupSpinWaitContinuation(stateObj);

                Debug.Assert(stateObj._attentionSent, "Attention ACK has been received without attention sent");
                if (stateObj._attentionSent)
                {
                    // Reset attention state.
                    stateObj._attentionSent = false;
                    stateObj.HasReceivedAttention = false;

                    if (RunBehavior.Clean != (RunBehavior.Clean & runBehavior) && !stateObj.IsTimeoutStateExpired)
                    {
                        // Add attention error to collection - if not RunBehavior.Clean!
                        stateObj.AddError(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, _server, SQLMessage.OperationCancelled(), "", 0, exception: null, batchIndex: cmdHandler?.GetCurrentBatchIndex() ?? -1));
                    }
                }
            }

            if (stateObj.HasErrorOrWarning)
            {
                ThrowExceptionAndWarning(stateObj, cmdHandler);
            }
            return TdsOperationStatus.Done;
        }

        // This is in its own method to avoid always allocating the lambda in TryRun
        private static void TryRunSetupSpinWaitContinuation(TdsParserStateObject stateObj) => SpinWait.SpinUntil(() => !stateObj._attentionSending);

        internal static void ReturnEnvChangeList(SqlEnvChange head, SqlEnvChange unlinked = null)
        {
            while (head != null)
            {
                SqlEnvChange current = head;
                head = head._next;
                current.ReturnToPool();
            }
            unlinked?.ReturnToPool();
        }
    }
}
