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

#nullable enable
        internal void ProcessSSPI(int receivedLength)
        {
            if (_authenticationProvider is null)
            {
                ThrowCorruptedTdsStream();
            }

            SniContext outerContext = _physicalStateObj.SniContext;
            _physicalStateObj.SniContext = SniContext.Snix_ProcessSspi;

            // allocate received buffer based on length from SSPI message
            byte[] receivedBuff = ArrayPool<byte>.Shared.Rent(receivedLength);

            try
            {
                // read SSPI data received from server
                Debug.Assert(_physicalStateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                TdsOperationStatus result = _physicalStateObj.TryReadByteArray(receivedBuff, receivedLength);
                if (result != TdsOperationStatus.Done)
                {
                    throw SQL.SynchronousCallMayNotPend();
                }

                // allocate send buffer and initialize length
                var writer = ObjectPools.BufferWriter.Rent();

                try
                {
                    // make call for SSPI data
                    _authenticationProvider!.WriteSSPIContext(receivedBuff.AsSpan(0, receivedLength), writer);

                    // DO NOT SEND LENGTH - TDS DOC INCORRECT!  JUST SEND SSPI DATA!
                    _physicalStateObj.WriteByteSpan(writer.WrittenSpan);

                }
                finally
                {
                    ObjectPools.BufferWriter.Return(writer);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(receivedBuff, clearArray: true);
            }

            // set message type so server knows its a SSPI response
            _physicalStateObj._outputMessageType = TdsEnums.MT_SSPI;

            // send to server
            _physicalStateObj.WritePacket(TdsEnums.HARDFLUSH);
            _physicalStateObj.SniContext = outerContext;
        }
#nullable disable

        internal void Deactivate(bool connectionIsDoomed)
        {
            // Called when the connection that owns us is deactivated.
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.Deactivate|ADV> {0} deactivating", ObjectID);
            if (SqlClientEventSource.Log.IsStateDumpEnabled())
            {
                SqlClientEventSource.Log.StateDumpEvent("<sc.TdsParser.Deactivate|STATE> {0} {1}", ObjectID, TraceString());
            }

            if (MARSOn)
            {
                _sessionPool.Deactivate();
            }

            Debug.Assert(connectionIsDoomed || _pendingTransaction == null, "pending transaction at disconnect?");

            if (!connectionIsDoomed && _physicalStateObj != null)
            {
                if (_physicalStateObj.HasPendingData)
                {
                    DrainData(_physicalStateObj);
                }

                if (_physicalStateObj.HasOpenResult)
                { // SQL BU DT 383773 - need to decrement openResultCount for all pending operations.
                    _physicalStateObj.DecrementOpenResultCount();
                }
            }

            // Any active, non-distributed transaction must be rolled back.  We
            // need to wait for distributed transactions to be completed by the
            // transaction manager -- we don't want to automatically roll them
            // back.
            //
            // Note that when there is a transaction delegated to this connection,
            // we will defer the deactivation of this connection until the
            // transaction manager completes the transaction.
            SqlInternalTransaction currentTransaction = CurrentTransaction;

            if (currentTransaction != null && currentTransaction.HasParentTransaction)
            {
                currentTransaction.CloseFromConnection();
                Debug.Assert(CurrentTransaction == null, "rollback didn't clear current transaction?");
            }

            Statistics = null; // must come after CleanWire or we won't count the stuff that happens there...
        }

        // Used to close the connection and then free the memory allocated for the netlib connection.
        internal void Disconnect()
        {
            if (_sessionPool != null)
            {
                // MARSOn may be true, but _sessionPool not yet created
                _sessionPool.Dispose();
            }

            // Can close the connection if its open or broken
            if (_state != TdsParserState.Closed)
            {
                //benign assert - the user could close the connection before consuming all the data
                //Debug.Assert(_physicalStateObj._inBytesUsed == _physicalStateObj._inBytesRead && _physicalStateObj._outBytesUsed == _physicalStateObj._inputHeaderLen, "TDSParser closed with data not fully sent or consumed.");

                _state = TdsParserState.Closed;

                try
                {
                    // If the _physicalStateObj has an owner, we will delay the disposal until the owner is finished with it
                    if (!_physicalStateObj.HasOwner)
                    {
                        _physicalStateObj.SniContext = SniContext.Snix_Close;
#if DEBUG
                        _physicalStateObj.InvalidateDebugOnlyCopyOfSniContext();
#endif
                        _physicalStateObj.Dispose();
                    }
                    else
                    {
                        // Remove the "initial" callback (this will allow the stateObj to be GC collected if need be)
                        _physicalStateObj.DecrementPendingCallbacks(false);
                    }

                    // Not allocated until MARS is actually enabled in SNI.
                    if (_pMarsPhysicalConObj != null)
                    {
                        _pMarsPhysicalConObj.Dispose();
                    }
                }
                finally
                {
                    _pMarsPhysicalConObj = null;
                }
            }

            _resetConnectionEvent?.Dispose();
            _resetConnectionEvent = null;

            _defaultEncoding = null;
            _defaultCollation = null;
            _columnMetadataCache.Clear();
            DisposeAuthenticationProvider();
        }

        internal void DisposeAuthenticationProvider()
        {
            SspiContextProvider provider = _authenticationProvider;
            _authenticationProvider = null;
            if (provider is IDisposable disposable && !ReferenceEquals(provider, Connection?._sspiContextProvider))
            {
                disposable.Dispose();
            }
        }

        // Fires a single InfoMessageEvent
        private void FireInfoMessageEvent(SqlConnection connection, SqlCommand command, TdsParserStateObject stateObj, SqlError error)
        {
            string serverVersion = null;

            Debug.Assert(connection != null && _connHandler.Connection == connection);

            if (_state == TdsParserState.OpenLoggedIn)
            {
                serverVersion = _connHandler.ServerVersion;
            }

            SqlErrorCollection sqlErs = new SqlErrorCollection();

            sqlErs.Add(error);

            SqlException exc = SqlException.CreateException(sqlErs, serverVersion, _connHandler, innerException: null, batchCommand: command?.GetCurrentBatchCommand());

            bool notified;
            connection.OnInfoMessage(new SqlInfoMessageEventArgs(exc), out notified);
            if (notified)
            {
                // observable side-effects, no retry
                stateObj._syncOverAsync = true;
            }
            return;
        }

        internal void DisconnectTransaction(SqlInternalTransaction internalTransaction)
        {
            Debug.Assert(_currentTransaction != null && _currentTransaction == internalTransaction, "disconnecting different transaction");

            if (_currentTransaction != null && _currentTransaction == internalTransaction)
            {
                _currentTransaction = null;
            }
        }

        internal void RollbackOrphanedAPITransactions()
        {
            // Any active, non-distributed transaction must be rolled back.
            SqlInternalTransaction currentTransaction = CurrentTransaction;

            if (currentTransaction != null && currentTransaction.HasParentTransaction && currentTransaction.IsOrphaned)
            {
                currentTransaction.CloseFromConnection();
                Debug.Assert(CurrentTransaction == null, "rollback didn't clear current transaction?");
            }
        }

        internal void ThrowExceptionAndWarning(TdsParserStateObject stateObj, SqlCommand command = null, bool callerHasConnectionLock = false, bool asyncClose = false)
        {
            Debug.Assert(!callerHasConnectionLock || _connHandler._parserLock.ThreadMayHaveLock, "Caller claims to have lock, but connection lock is not taken");

            SqlException exception = null;
            bool breakConnection;

            // This function should only be called when there was an error or warning.  If there aren't any
            // errors, the handler will be called for the warning(s).  If there was an error, the warning(s) will
            // be copied to the end of the error collection so that the user may see all the errors and also the
            // warnings that occurred.
            // can be deleted)
            //_errorAndWarningsLock lock is implemented inside GetFullErrorAndWarningCollection
            SqlErrorCollection temp = stateObj.GetFullErrorAndWarningCollection(out breakConnection);

            Debug.Assert(temp != null, "TdsParser::ThrowExceptionAndWarning: null errors collection!");
            Debug.Assert(temp.Count > 0, "TdsParser::ThrowExceptionAndWarning called with no exceptions or warnings!");
            if (temp.Count == 0)
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.ThrowExceptionAndWarning|ERR> Potential multi-threaded misuse of connection, unexpectedly empty warnings/errors under lock {0}", ObjectID);
            }
            Debug.Assert(_connHandler != null, "TdsParser::ThrowExceptionAndWarning called with null connectionHandler!");

            // Don't break the connection if it is already closed
            breakConnection &= (TdsParserState.Closed != _state);
            if (breakConnection)
            {
                if ((_state == TdsParserState.OpenNotLoggedIn) && (_connHandler.MultiSubnetFailover || _loginWithFailover) && (temp.Count == 1) && ((temp[0].Number == TdsEnums.TIMEOUT_EXPIRED) || (temp[0].Number == TdsEnums.SNI_WAIT_TIMEOUT)))
                {
                    // DevDiv2 Bug 459546: With "MultiSubnetFailover=yes" in the Connection String, SQLClient incorrectly throws a Timeout using shorter time slice (3-4 seconds), not honoring the actual 'Connect Timeout'
                    // http://vstfdevdiv:8080/DevDiv2/DevDiv/_workitems/edit/459546
                    // For Multisubnet Failover we slice the timeout to make reconnecting faster (with the assumption that the server will not failover instantaneously)
                    // However, when timeout occurs we need to not doom the internal connection and also to mark the TdsParser as closed such that the login will be will retried
                    breakConnection = false;
                    Disconnect();
                }
                else
                {
                    _state = TdsParserState.Broken;
                }
            }

            if (temp != null && temp.Count > 0)
            {
                // Construct the exception now that we've collected all the errors
                string serverVersion = null;
                if (_state == TdsParserState.OpenLoggedIn)
                {
                    serverVersion = _connHandler.ServerVersion;
                }

                if (temp.Count == 1 && temp[0].Exception != null)
                {
                    exception = SqlException.CreateException(temp, serverVersion, _connHandler, temp[0].Exception, command?.GetBatchCommand(temp[0].BatchIndex));
                }
                else
                {
                    SqlBatchCommand batchCommand = null;
                    if (temp[0]?.BatchIndex is var index and >= 0 && command is not null)
                    {
                        batchCommand = command.GetBatchCommand(index.Value);
                    }
                    exception = SqlException.CreateException(temp, serverVersion, _connHandler, innerException: null, batchCommand: batchCommand);
                }
            }

            if (exception != null)
            {
                if (breakConnection)
                {
                    // report exception to pending async operation
                    // before OnConnectionClosed overrides the exception
                    // due to connection close notification through references
                    TaskCompletionSource<object> taskSource = stateObj._networkPacketTaskSource;
                    if (taskSource != null)
                    {
                        taskSource.TrySetException(ADP.ExceptionWithStackTrace(exception));
                    }

                    stateObj.TryFailPendingWriteCompletions(exception);
                }

                if (asyncClose)
                {
                    // Wait until we have the parser lock, then try to close
                    SqlConnectionInternal connHandler = _connHandler;
                    Action<Action> wrapCloseAction = closeAction =>
                    {
                        Task.Factory.StartNew(() =>
                        {
                            connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                            connHandler.ThreadHasParserLockForClose = true;
                            try
                            {
                                closeAction();
                            }
                            finally
                            {
                                connHandler.ThreadHasParserLockForClose = false;
                                connHandler._parserLock.Release();
                            }
                        });
                    };

                    _connHandler.OnError(exception, breakConnection, wrapCloseAction);
                }
                else
                {
                    // Let close know that we already have the _parserLock
                    bool threadAlreadyHadParserLockForClose = _connHandler.ThreadHasParserLockForClose;
                    if (callerHasConnectionLock)
                    {
                        _connHandler.ThreadHasParserLockForClose = true;
                    }
                    try
                    {
                        // the following handler will throw an exception or generate a warning event
                        _connHandler.OnError(exception, breakConnection);
                    }
                    finally
                    {
                        if (callerHasConnectionLock)
                        {
                            _connHandler.ThreadHasParserLockForClose = threadAlreadyHadParserLockForClose;
                        }
                    }
                }
            }
        }

        internal SqlError ProcessSNIError(TdsParserStateObject stateObj)
        {
            using SqlClientEventScope _ = SqlClientEventScope.Create(nameof(TdsParser));
#if DEBUG
            // There is an exception here for MARS as its possible that another thread has closed the connection just as we see an error
            Debug.Assert(SniContext.Undefined != stateObj.DebugOnlyCopyOfSniContext || ((_fMARS) && ((_state == TdsParserState.Closed) || (_state == TdsParserState.Broken))), "SniContext must not be None");
#endif
            TdsParserStateObject.SniErrorDetails details = stateObj.GetErrorDetails();

            if (details.SniErrorNumber != 0)
            {
                // handle special SNI error codes that are converted into exception which is not a SqlException.
                switch (details.SniErrorNumber)
                {
                    case SniErrors.MultiSubnetFailoverWithMoreThan64IPs:
                        // Connecting with the MultiSubnetFailover connection option to a SQL Server instance configured with more than 64 IP addresses is not supported.
                        SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError|ERR|ADV> Connecting with the MultiSubnetFailover connection option to a SQL Server instance configured with more than 64 IP addresses is not supported.");
                        throw SQL.MultiSubnetFailoverWithMoreThan64IPs();

                    case SniErrors.MultiSubnetFailoverWithInstanceSpecified:
                        // Connecting to a named SQL Server instance using the MultiSubnetFailover connection option is not supported.
                        SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError|ERR|ADV> Connecting to a named SQL Server instance using the MultiSubnetFailover connection option is not supported.");
                        throw SQL.MultiSubnetFailoverWithInstanceSpecified();

                    case SniErrors.MultiSubnetFailoverWithNonTcpProtocol:
                        // Connecting to a SQL Server instance using the MultiSubnetFailover connection option is only supported when using the TCP protocol.
                        SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError|ERR|ADV> Connecting to a SQL Server instance using the MultiSubnetFailover connection option is only supported when using the TCP protocol.");
                        throw SQL.MultiSubnetFailoverWithNonTcpProtocol();
                }
            }
            // continue building SqlError instance

            // details.ErrorMessage is null terminated with garbage beyond that, since fixed length
            // PInvoke code automatically sets the length of the string for us, so no need to look for \0
            string errorMessage = details.ErrorMessage ?? string.Empty;

            /*  Format SNI errors and add Context Information
             *
             *  General syntax is:
             *  <sqlclient message>
             *  (provider:<SNIx provider>, error: <SNIx error code> - <SNIx error message>)
             *
             * errorMessage | sniError |
             * -------------------------------------------
             * ==null       | x        | must never happen
             * !=null       | != 0     | retrieve corresponding errorMessage from resources
             * !=null       | == 0     | replace text left of errorMessage
            */

#if NET
            if (LocalAppContextSwitches.UseManagedNetworking)
            {
                Debug.Assert(!string.IsNullOrEmpty(details.ErrorMessage) || details.SniErrorNumber != 0, "Empty error message received from SNI");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Error message received from SNI. Error Message = {0}, SNI Error Number ={1}", details.ErrorMessage, details.SniErrorNumber);
            }
            else
#endif
            {
                Debug.Assert(!string.IsNullOrEmpty(details.ErrorMessage), "Empty error message received from SNI");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Error message received from SNI. Error Message = {0}", details.ErrorMessage);
            }

            string sqlContextInfo = StringsHelper.GetResourceString(stateObj.SniContext.ToString());
            string providerRid = $"SNI_PN{details.Provider}";
            string providerName = StringsHelper.GetResourceString(providerRid);
            Debug.Assert(!string.IsNullOrEmpty(providerName), $"invalid providerResourceId '{providerRid}'");
            int win32ErrorCode = details.NativeError;

            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > SNI Native Error Code = {0}", win32ErrorCode);
            if (details.SniErrorNumber == 0)
            {
                // Provider error. The message from provider is preceded with non-localizable info from SNI
                // strip provider info from SNI
                //
                int iColon = errorMessage.IndexOf(':');
                // TODO(GH-3604): Fix this failing assertion.
                // Debug.Assert(0 <= iColon, "':' character missing in sni errorMessage");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > ':' character missing in sni errorMessage. Error Message index of ':' = {0}", iColon);
                // TODO(GH-3604): Fix this failing assertion.
                // Debug.Assert(errorMessage.Length > iColon + 1 && errorMessage[iColon + 1] == ' ', "Expecting a space after the ':' character");
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Expecting a space after the ':' character. Error Message Length = {0}", errorMessage.Length);

                // extract the message excluding the colon and trailing cr/lf chars
                if (0 <= iColon)
                {
                    int len = errorMessage.Length;
                    len -= Environment.NewLine.Length; // exclude newline sequence
                    iColon += 2;  // skip over ": " sequence
                    len -= iColon;
                    /*
                        The error message should come back in the following format: "TCP Provider: MESSAGE TEXT"
                        Fix Bug 370686, if the message is received on a Win9x OS, the error message will not contain MESSAGE TEXT
                        per Bug: 269574.  If we get a errormessage with no message text, just return the entire message otherwise
                        return just the message text.
                    */
                    if (len > 0)
                    {
                        errorMessage = errorMessage.Substring(iColon, len);
                    }
                }
            }
            else
            {
#if NET
                if (LocalAppContextSwitches.UseManagedNetworking)
                {
                    // SNI error. Append additional error message info if available and hasn't been included.
                    string sniLookupMessage = SQL.GetSNIErrorMessage(details.SniErrorNumber);
                    errorMessage = (string.IsNullOrEmpty(errorMessage) || errorMessage.Contains(sniLookupMessage))
                                    ? sniLookupMessage
                                    : (sniLookupMessage + ": " + errorMessage);
                }
                else
#endif
                {
                    // SNI error. Replace the entire message.
                    errorMessage = SQL.GetSNIErrorMessage(details.SniErrorNumber);

                    // If its a LocalDB error, then nativeError actually contains a LocalDB-specific error code, not a win32 error code
                    if (details.SniErrorNumber == SniErrors.LocalDBErrorCode)
                    {
                        errorMessage += ManagedSni.LocalDB.GetLocalDbMessage(details.NativeError);
                        win32ErrorCode = 0;
                    }
                    SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > Extracting the latest exception from native SNI. errorMessage: {0}", errorMessage);
                }
            }
            errorMessage = string.Format("{0} (provider: {1}, error: {2} - {3})",
                sqlContextInfo, providerName, (int)details.SniErrorNumber, errorMessage);

            SqlClientEventSource.Log.TryAdvancedTraceErrorEvent("<sc.TdsParser.ProcessSNIError |ERR|ADV > SNI Error Message. Native Error = {0}, Line Number ={1}, Function ={2}, Exception ={3}, Server = {4}",
                    details.NativeError, (int)details.LineNumber, details.Function, details.Exception, _server);

            return new SqlError(infoNumber: details.NativeError, errorState: 0x00, TdsEnums.FATAL_ERROR_CLASS, _server,
#if NET
                                errorMessage, details.Function, (int)details.LineNumber, win32ErrorCode: details.NativeError, details.Exception);
#else
                                errorMessage, details.Function, (int)details.LineNumber, win32ErrorCode: win32ErrorCode);
#endif
        }

        internal void CheckResetConnection(TdsParserStateObject stateObj)
        {
            if (_fResetConnection && !stateObj._fResetConnectionSent)
            {
                Debug.Assert(stateObj._outputPacketNumber == 1 || stateObj._outputPacketNumber == 2, "In ResetConnection logic unexpectedly!");
                try
                {
                    if (_fMARS && !stateObj._fResetEventOwned)
                    {
                        // If using Async & MARS and we do not own ResetEvent - grab it.  We need to not grab lock here
                        // for case where multiple packets are sent to server from one execute.
                        stateObj._fResetEventOwned = _resetConnectionEvent.WaitOne(stateObj.GetTimeoutRemaining(), exitContext: false);

                        if (stateObj._fResetEventOwned)
                        {
                            if (stateObj.TimeoutHasExpired)
                            {
                                // We didn't timeout on the WaitOne, but we timed out by the time we decremented stateObj._timeRemaining.
                                stateObj._fResetEventOwned = !_resetConnectionEvent.Set();
                                stateObj.TimeoutTime = 0;
                            }
                        }

                        if (!stateObj._fResetEventOwned)
                        {
                            // We timed out waiting for ResetEvent.  Throw timeout exception and reset
                            // the buffer.  Nothing else to do since we did not actually send anything
                            // to the server.
                            stateObj.ResetBuffer();
                            Debug.Assert(_connHandler != null, "SqlConnectionInternalTds handler can not be null at this point.");
                            stateObj.AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, (byte)0x00, TdsEnums.MIN_ERROR_CLASS, _server, _connHandler.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
                            Debug.Assert(_connHandler._parserLock.ThreadMayHaveLock, "Thread is writing without taking the connection lock");
                            ThrowExceptionAndWarning(stateObj, callerHasConnectionLock: true);
                        }
                    }

                    if (_fResetConnection)
                    {
                        // Check again to see if we need to send reset.

                        Debug.Assert(!stateObj._fResetConnectionSent, "Unexpected state for sending reset connection");

                        if (_fPreserveTransaction)
                        {
                            // if we are reseting, set bit in header by or'ing with other value
                            stateObj._outBuff[1] = (byte)(stateObj._outBuff[1] | TdsEnums.ST_RESET_CONNECTION_PRESERVE_TRANSACTION);
                        }
                        else
                        {
                            // if we are reseting, set bit in header by or'ing with other value
                            stateObj._outBuff[1] = (byte)(stateObj._outBuff[1] | TdsEnums.ST_RESET_CONNECTION);
                        }

                        if (!_fMARS)
                        {
                            _fResetConnection = false; // If not MARS, can turn off flag now.
                            _fPreserveTransaction = false;
                        }
                        else
                        {
                            stateObj._fResetConnectionSent = true; // Otherwise set flag so we don't resend on multiple packet execute.
                        }
                    }
                    else if (_fMARS && stateObj._fResetEventOwned)
                    {
                        Debug.Assert(!stateObj._fResetConnectionSent, "Unexpected state on WritePacket ResetConnection");

                        // Another execution already sent the reset; release the event acquired
                        // by this execution.
                        stateObj._fResetEventOwned = !_resetConnectionEvent.Set();
                        Debug.Assert(!stateObj._fResetEventOwned, "Invalid AutoResetEvent state!");
                    }
                }
                catch (Exception)
                {
                    if (_fMARS && stateObj._fResetEventOwned)
                    {
                        // Release the MARS reset event if this execution owns it.
                        stateObj._fResetConnectionSent = false;
                        stateObj._fResetEventOwned = !_resetConnectionEvent.Set();
                        Debug.Assert(!stateObj._fResetEventOwned, "Invalid AutoResetEvent state!");
                    }

                    throw;
                }
            }
#if DEBUG
            else
            {
                Debug.Assert(!_fResetConnection ||
                             (_fResetConnection && stateObj._fResetConnectionSent && stateObj._fResetEventOwned),
                             "Unexpected state on else ResetConnection block in WritePacket");
            }
#endif
        }

        /// <summary>
        /// Serializes a 16 bit short to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized 16 bit short.</returns>
        internal byte[] SerializeShort(int v, TdsParserStateObject stateObj)
        {
            if (stateObj._bShortBytes == null)
            {
                stateObj._bShortBytes = new byte[2];
            }
            else
            {
                Debug.Assert(2 == stateObj._bShortBytes.Length);
            }

            byte[] bytes = stateObj._bShortBytes;
            BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)v);
            return bytes;
        }

        /// <summary>
        /// Writes a 16 bit short to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteShort(int v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + 2) > stateObj._outBuff.Length)
            {
                // if all of the short doesn't fit into the buffer
                stateObj.WriteByte((byte)(v & 0xff));
                stateObj.WriteByte((byte)((v >> 8) & 0xff));
            }
            else
            {
                // all of the short fits into the buffer
                BinaryPrimitives.WriteInt16LittleEndian(stateObj._outBuff.AsSpan(stateObj._outBytesUsed, sizeof(short)), (short)v);
                stateObj._outBytesUsed += 2;
            }
        }

        /// <summary>
        /// Writes a 16 bit unsigned short to the wire.
        /// </summary>
        /// <param name="us">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteUnsignedShort(ushort us, TdsParserStateObject stateObj)
        {
            WriteShort((short)us, stateObj);
        }

        /// <summary>
        /// Serializes a Guid to the specified buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="buffer">The buffer to serialize to. The size of this buffer must be 16 bytes or larger.</param>
        private static void SerializeGuid(in Guid v, Span<byte> buffer)
        {
            Debug.Assert(buffer.Length >= GUID_SIZE);
#if NET
            v.TryWriteBytes(buffer, bigEndian: false, out _);
#else
            byte[] guidBytes = v.ToByteArray();
            guidBytes.AsSpan().CopyTo(buffer);
#endif
        }

        /// <summary>
        /// Writes a SqlGuid to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        private static void WriteGuid(in SqlGuid v, TdsParserStateObject stateObj)
        {
            Guid innerValue = v.IsNull ? Guid.Empty : v.Value;

            WriteGuid(in innerValue, stateObj);
        }

        /// <summary>
        /// Writes a Guid to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal static void WriteGuid(in Guid v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + GUID_SIZE) > stateObj._outBuff.Length)
            {
                Span<byte> buffer = stackalloc byte[GUID_SIZE];

                SerializeGuid(in v, buffer);
                // if all of the guid doesn't fit into the buffer
                for (int index = 0; index < buffer.Length; index++)
                {
                    stateObj.WriteByte(buffer[index]);
                }
            }
            else
            {
                // all of the guid fits into the buffer
                SerializeGuid(in v, stateObj._outBuff.AsSpan(stateObj._outBytesUsed, GUID_SIZE));
                stateObj._outBytesUsed += GUID_SIZE;
            }
        }

        /// <summary>
        /// Serializes an unsigned 32 bit integer to the returned buffer.
        /// </summary>
        /// <param name="i">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized unsigned 32 bit integer.</returns>
        internal byte[] SerializeUnsignedInt(uint i, TdsParserStateObject stateObj)
        {
            return SerializeInt((int)i, stateObj);
        }

        /// <summary>
        /// Writes an unsigned 32 bit integer to the wire.
        /// </summary>
        /// <param name="i">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteUnsignedInt(uint i, TdsParserStateObject stateObj)
        {
            WriteInt((int)i, stateObj);
        }

        /// <summary>
        /// Serializes a signed 32 bit integer to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized signed 32 bit integer.</returns>
        internal byte[] SerializeInt(int v, TdsParserStateObject stateObj)
        {
            if (stateObj._bIntBytes == null)
            {
                stateObj._bIntBytes = new byte[sizeof(int)];
            }
            else
            {
                Debug.Assert(sizeof(int) == stateObj._bIntBytes.Length);
            }

            BinaryPrimitives.WriteInt32LittleEndian(stateObj._bIntBytes, v);
            return stateObj._bIntBytes;
        }

        /// <summary>
        /// Writes a signed 32 bit integer to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteInt(int v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + 4) > stateObj._outBuff.Length)
            {
                Span<byte> buffer = stackalloc byte[sizeof(int)];

                BinaryPrimitives.WriteInt32LittleEndian(buffer, v);
                // if all of the int doesn't fit into the buffer
                for (int index = 0; index < sizeof(int); index++)
                {
                    stateObj.WriteByte(buffer[index]);
                }
            }
            else
            {
                // all of the int fits into the buffer
                BinaryPrimitives.WriteInt32LittleEndian(stateObj._outBuff.AsSpan(stateObj._outBytesUsed, sizeof(int)), v);
                stateObj._outBytesUsed += 4;
            }
        }

        /// <summary>
        /// Serializes a float to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <returns>The serialized float.</returns>
        internal byte[] SerializeFloat(float v)
        {
            if (Single.IsInfinity(v) || Single.IsNaN(v))
            {
                throw ADP.ParameterValueOutOfRange(v.ToString());
            }

            var bytes = new byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(bytes, v);
            return bytes;
        }

        /// <summary>
        /// Writes a float to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteFloat(float v, TdsParserStateObject stateObj)
        {
            Span<byte> bytes = stackalloc byte[sizeof(float)];
            BinaryPrimitives.WriteSingleLittleEndian(bytes, v);
            stateObj.WriteByteSpan(bytes);
        }

        /// <summary>
        /// Serializes a signed 64 bit long to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the cached buffer bytes.</param>
        /// <returns>The serialized signed 64 bit long.</returns>
        internal byte[] SerializeLong(long v, TdsParserStateObject stateObj)
        {
            if (stateObj._bLongBytes == null)
            {
                stateObj._bLongBytes = new byte[8];
            }

            byte[] bytes = stateObj._bLongBytes;
            Debug.Assert(8 == bytes.Length, "Cached buffer has wrong size");

            BinaryPrimitives.WriteInt64LittleEndian(bytes, v);
            return bytes;
        }
    }
}
