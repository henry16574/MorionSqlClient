// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;

namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {
        private bool WriteTransactionManagerPayload(
            byte[] buffer,
            TdsEnums.TransactionManagerRequestType request,
            string transactionName,
            TdsEnums.TransactionManagerIsolationLevel isoLevel,
            SqlInternalTransaction transaction,
            TdsParserStateObject stateObj)
        {
            const int marsHeaderSize = 18; // 4 + 2 + 8 + 4
            const int totalHeaderLength = 22; // 4 + 4 + 2 + 8 + 4
            Debug.Assert(stateObj._outBytesUsed == stateObj._outputHeaderLen, "Output bytes written before total header length");

            WriteInt(totalHeaderLength, stateObj);
            WriteInt(marsHeaderSize, stateObj);
            WriteMarsHeaderData(stateObj, _currentTransaction);
            WriteShort((short)request, stateObj);

            bool returnReader = false;
            switch (request)
            {
                case TdsEnums.TransactionManagerRequestType.GetDTCAddress:
                    WriteShort(0, stateObj);
                    returnReader = true;
                    break;
                case TdsEnums.TransactionManagerRequestType.Propagate:
                    if (buffer != null)
                    {
                        WriteShort(buffer.Length, stateObj);
                        stateObj.WriteByteArray(buffer, buffer.Length, 0);
                    }
                    else
                    {
                        WriteShort(0, stateObj);
                    }
                    break;
                case TdsEnums.TransactionManagerRequestType.Begin:
                    Debug.Assert(transaction != null, "Should have specified an internalTransaction when doing a BeginTransaction request!");
                    ValidateTransactionNameLength(transactionName);
                    if (_currentTransaction != transaction)
                    {
                        Debug.Assert(_currentTransaction == null || _fResetConnection, "We should not have a current Tx at this point");
                        PendingTransaction = transaction;
                    }

                    stateObj.WriteByte((byte)isoLevel);
                    stateObj.WriteByte((byte)(transactionName.Length * 2));
                    WriteString(transactionName, stateObj);
                    break;
                case TdsEnums.TransactionManagerRequestType.Promote:
                    break;
                case TdsEnums.TransactionManagerRequestType.Commit:
                    Debug.Assert(transactionName.Length == 0, "Should not have a transaction name on Commit");
                    stateObj.WriteByte(0);
                    stateObj.WriteByte(0);
                    Debug.Assert(isoLevel == TdsEnums.TransactionManagerIsolationLevel.Unspecified, "Should not have isolation level other than unspecified on Commit!");
                    break;
                case TdsEnums.TransactionManagerRequestType.Rollback:
                    ValidateTransactionNameLength(transactionName);
                    stateObj.WriteByte((byte)(transactionName.Length * 2));
                    WriteString(transactionName, stateObj);
                    stateObj.WriteByte(0);
                    Debug.Assert(isoLevel == TdsEnums.TransactionManagerIsolationLevel.Unspecified, "Should not have isolation level other than unspecified on Rollback!");
                    break;
                case TdsEnums.TransactionManagerRequestType.Save:
                    ValidateTransactionNameLength(transactionName);
                    stateObj.WriteByte((byte)(transactionName.Length * 2));
                    WriteString(transactionName, stateObj);
                    break;
                default:
                    Debug.Fail("Unexpected TransactionManagerRequest");
                    break;
            }

            return returnReader;
        }

        private static void ValidateTransactionNameLength(string transactionName)
        {
            // TDS MT_TRANS transaction/savepoint names are B_VARCHAR with a 1-byte byte-length prefix (max 255 bytes = 127 UTF-16 chars).
            if (transactionName != null && transactionName.Length > (byte.MaxValue / 2))
            {
                throw ADP.ArgumentOutOfRange(nameof(transactionName));
            }
        }

        private sealed class TransactionCancelState
        {
            internal readonly TdsParserStateObject StateObj;
            internal readonly Connection.SqlConnectionInternal ConnHandler;
            internal int Completed;
            internal int AttentionSent;

            internal TransactionCancelState(TdsParserStateObject stateObj, Connection.SqlConnectionInternal connHandler)
            {
                StateObj = stateObj;
                ConnHandler = connHandler;
            }
        }

        private bool HasServerTransactionRequestCompleted(
            TdsEnums.TransactionManagerRequestType request,
            string transactionName,
            SqlInternalTransaction activeTxBefore) =>
            ((request is TdsEnums.TransactionManagerRequestType.Begin or TdsEnums.TransactionManagerRequestType.Propagate) &&
                _currentTransaction is not null) ||
            (request == TdsEnums.TransactionManagerRequestType.Commit &&
                activeTxBefore is { IsCommitted: true }) ||
            (request == TdsEnums.TransactionManagerRequestType.Rollback &&
                string.IsNullOrEmpty(transactionName) &&
                activeTxBefore is { IsAborted: true });

        private static bool IsAttentionCancellationOnly(SqlException ex)
        {
            SqlErrorCollection errors = ex.Errors;
            if (errors == null || errors.Count == 0)
            {
                return false;
            }

            string cancelMessage = SQLMessage.OperationCancelled();
            bool hasCancelError = false;
            for (int i = 0; i < errors.Count; i++)
            {
                SqlError err = errors[i];
                if (err.Number == 0 &&
                    err.State == 0 &&
                    err.Class == TdsEnums.MIN_ERROR_CLASS &&
                    err.Win32ErrorCode == 0 &&
                    err.Exception == null &&
                    string.Equals(err.Message, cancelMessage, StringComparison.Ordinal))
                {
                    hasCancelError = true;
                }
                else
                {
                    return false;
                }
            }

            return hasCancelError;
        }

        /// <summary>
        /// Executes a TDS Transaction Manager request asynchronously without blocking a ThreadPool thread
        /// during packet write or server response wait. Uses <see cref="PoolingAsyncValueTaskMethodBuilder"/>
        /// and releases <c>_parserLock</c> before awaiting the server response so cancellation and timeout
        /// Attention packets never deadlock.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask TdsExecuteTransactionManagerRequestAsync(
            TdsEnums.TransactionManagerRequestType request,
            string transactionName,
            TdsEnums.TransactionManagerIsolationLevel isoLevel,
            int timeout,
            SqlInternalTransaction transaction,
            TdsParserStateObject stateObj,
            bool isDelegateControlRequest,
            CancellationToken cancellationToken)
        {
            Debug.Assert(this == stateObj.Parser, "different parsers");
            cancellationToken.ThrowIfCancellationRequested();

            if (State is TdsParserState.Broken or TdsParserState.Closed)
            {
                return;
            }

            Debug.Assert(!_connHandler.ThreadHasParserLockForClose, "Cannot await transaction request while ThreadHasParserLockForClose is set");
            _connHandler._parserLock.Wait(canReleaseFromAnyThread: true);
            bool parserLockHeld = true;

            bool hadAsyncWrites = _asyncWrite;
            bool asyncWriteDirty = false;
            bool hadSyncOverAsync = stateObj._syncOverAsync;
            bool syncOverAsyncDirty = false;
            bool pendingTransactionOwned = transaction is not null &&
                (request is TdsEnums.TransactionManagerRequestType.Begin or TdsEnums.TransactionManagerRequestType.Propagate);
            bool snapshotSet = false;
            bool serverTxCompleted = false;
            SqlInternalTransaction activeTxBefore = null;
            TransactionCancelState cancelState = null;
            CancellationTokenRegistration cancelRegistration = default;
            try
            {
                // Keep _asyncWrite = false while assembling the tiny (<300 byte) MT_TRANS payload so
                // WriteString never leaves an unawaited async write pending before HARDFLUSH.
                asyncWriteDirty = true;
                _asyncWrite = false;
                syncOverAsyncDirty = true;
                stateObj._syncOverAsync = false;

                if (!isDelegateControlRequest)
                {
                    _connHandler.CheckEnlistedTransactionBinding();
                }

                activeTxBefore = _currentTransaction;
                stateObj._outputMessageType = TdsEnums.MT_TRANS;
                stateObj.SetTimeoutSeconds(timeout);
                stateObj.SniContext = SniContext.Snix_Execute;

                WriteTransactionManagerPayload(null, request, transactionName, isoLevel, transaction, stateObj);

                _asyncWrite = true;
                ValueTask<bool> writeVt = stateObj.WritePacketValueTaskAsync(TdsEnums.HARDFLUSH, canAccumulate: false);
                if (!writeVt.IsCompletedSuccessfully)
                {
                    await writeVt.ConfigureAwait(false);
                }
                else
                {
                    writeVt.GetAwaiter().GetResult();
                }

                stateObj.HasPendingData = true;
                stateObj._messageStatus = 0;
                stateObj.SniContext = SniContext.Snix_Read;

                // Use replay snapshot and await the single _networkPacketTaskSource posted by TryReadNetworkPacket.
                stateObj.SetSnapshot();
                snapshotSet = true;
                stateObj._syncOverAsync = false;

                // Release _parserLock before registering cancellation so the callback acquires
                // _parserLock directly (matching TryRun / FailureCleanup lock order, never SyncLock -> _parserLock).
                _asyncWrite = hadAsyncWrites;
                asyncWriteDirty = false;
                parserLockHeld = false;
                _connHandler._parserLock.Release();

                if (cancellationToken.CanBeCanceled)
                {
                    cancelState = new TransactionCancelState(stateObj, _connHandler);
                    cancelRegistration = cancellationToken.UnsafeRegister(
                        static s =>
                        {
                            var cs = (TransactionCancelState)s;
                            if (Volatile.Read(ref cs.Completed) != 0)
                            {
                                return;
                            }

                            TdsParserStateObject so = cs.StateObj;
                            Connection.SqlConnectionInternal connHandler = cs.ConnHandler;
                            try
                            {
                                connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                                connHandler.ThreadHasParserLockForClose = true;
                                try
                                {
                                    if (Volatile.Read(ref cs.Completed) == 0 &&
                                        so.HasPendingData &&
                                        so.Parser?.State == TdsParserState.OpenLoggedIn)
                                    {
                                        so.SendAttention(mustTakeWriteLock: false, asyncClose: false);
                                        Volatile.Write(ref cs.AttentionSent, 1);
                                    }
                                }
                                finally
                                {
                                    connHandler.ThreadHasParserLockForClose = false;
                                    connHandler._parserLock.Release();
                                }
                            }
                            catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                            {
                            }
                        },
                        cancelState);
                }

                bool replaying = false;
                while (true)
                {
                    TdsOperationStatus runStatus;
                    Task pendingRead;
                    _connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                    parserLockHeld = true;
                    _connHandler.ThreadHasParserLockForClose = true;
                    try
                    {
                        if (replaying)
                        {
                            stateObj.ClearReadCompletion();
                            stateObj.CheckThrowSNIException();
                            if (State is TdsParserState.Broken or TdsParserState.Closed)
                            {
                                throw ADP.ClosedConnectionError();
                            }
                            stateObj.PrepareReplaySnapshot();
                        }

                        runStatus = TryRun(RunBehavior.UntilDone, null, null, null, stateObj, out _);
                        if (runStatus == TdsOperationStatus.Done)
                        {
                            // Mark completed and restore parser/stateObj state while holding _parserLock
                            // so cancellation callback or concurrent MARS commands cannot race.
                            if (cancelState is not null)
                            {
                                Volatile.Write(ref cancelState.Completed, 1);
                            }
                            stateObj.ClearReadCompletion();
                            stateObj._networkPacketTaskSource = null;
                            if (snapshotSet)
                            {
                                stateObj.ResetSnapshot();
                                snapshotSet = false;
                            }
                            if (pendingTransactionOwned && ReferenceEquals(_pendingTransaction, transaction))
                            {
                                _pendingTransaction = null;
                            }
                            pendingTransactionOwned = false;
                            stateObj._syncOverAsync = hadSyncOverAsync;
                            syncOverAsyncDirty = false;
                            serverTxCompleted = HasServerTransactionRequestCompleted(request, transactionName, activeTxBefore);
                            if ((request == TdsEnums.TransactionManagerRequestType.Begin || request == TdsEnums.TransactionManagerRequestType.Propagate) &&
                                (transaction == null || transaction.TransactionId != _retainedTransactionId))
                            {
                                _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                            }
                            pendingRead = null;
                        }
                        else
                        {
                            pendingRead = stateObj._networkPacketTaskSource?.Task;
                        }
                    }
                    finally
                    {
                        _connHandler.ThreadHasParserLockForClose = false;
                        parserLockHeld = false;
                        _connHandler._parserLock.Release();
                    }

                    if (runStatus == TdsOperationStatus.Done)
                    {
                        break;
                    }

                    if (pendingRead is null)
                    {
                        throw new InvalidOperationException("Async transaction request pended without a network read completion task.");
                    }

                    await pendingRead.ConfigureAwait(false);
                    replaying = true;
                }

                // Only surface OperationCanceledException when an attention packet actually aborted the request;
                // if SQL Server already acknowledged Begin/Commit/Rollback/Save, throwing here would orphan or misreport the transaction.
                if (cancelState is not null && Volatile.Read(ref cancelState.AttentionSent) != 0 && !serverTxCompleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (SqlException ex) when (
                cancelState is not null &&
                Volatile.Read(ref cancelState.AttentionSent) != 0 &&
                cancellationToken.IsCancellationRequested &&
                IsAttentionCancellationOnly(ex))
            {
                if (!parserLockHeld)
                {
                    _connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                    parserLockHeld = true;
                }
                _connHandler.ThreadHasParserLockForClose = true;

                Volatile.Write(ref cancelState.Completed, 1);

                stateObj.ClearReadCompletion();
                stateObj._networkPacketTaskSource = null;
                if (snapshotSet)
                {
                    stateObj.ResetSnapshot();
                    snapshotSet = false;
                }
                if (asyncWriteDirty)
                {
                    _asyncWrite = hadAsyncWrites;
                    asyncWriteDirty = false;
                }
                if (pendingTransactionOwned && ReferenceEquals(_pendingTransaction, transaction))
                {
                    _pendingTransaction = null;
                }
                pendingTransactionOwned = false;

                serverTxCompleted = HasServerTransactionRequestCompleted(request, transactionName, activeTxBefore);

                if (serverTxCompleted && State == TdsParserState.OpenLoggedIn)
                {
                    if ((request is TdsEnums.TransactionManagerRequestType.Begin or TdsEnums.TransactionManagerRequestType.Propagate) &&
                        (transaction == null || transaction.TransactionId != _retainedTransactionId))
                    {
                        _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                    }

                    // SQL Server already acknowledged Begin/Propagate/Commit/Rollback before processing DONE_ATTN.
                    // Return cleanly so the caller observes the completed server transaction state instead of a false cancellation.
                    stateObj._syncOverAsync = hadSyncOverAsync;
                    syncOverAsyncDirty = false;
                    return;
                }

                syncOverAsyncDirty = false;
                stateObj._syncOverAsync = true;
                FailureCleanup(stateObj, ex);
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                if (!parserLockHeld)
                {
                    _connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                    parserLockHeld = true;
                }
                _connHandler.ThreadHasParserLockForClose = true;

                if (cancelState is not null)
                {
                    Volatile.Write(ref cancelState.Completed, 1);
                }

                stateObj.ClearReadCompletion();
                stateObj._networkPacketTaskSource = null;
                if (snapshotSet)
                {
                    stateObj.ResetSnapshot();
                    snapshotSet = false;
                }

                if (asyncWriteDirty)
                {
                    _asyncWrite = hadAsyncWrites;
                    asyncWriteDirty = false;
                }
                if (pendingTransactionOwned && ReferenceEquals(_pendingTransaction, transaction))
                {
                    _pendingTransaction = null;
                }
                pendingTransactionOwned = false;
                syncOverAsyncDirty = false;
                stateObj._syncOverAsync = true;
                FailureCleanup(stateObj, e);
                throw;
            }
            finally
            {
                if (cancelState is not null)
                {
                    Volatile.Write(ref cancelState.Completed, 1);
                }

                if (snapshotSet || asyncWriteDirty || pendingTransactionOwned || syncOverAsyncDirty)
                {
                    bool acquiredInFinally = false;
                    if (!parserLockHeld)
                    {
                        _connHandler._parserLock.Wait(canReleaseFromAnyThread: false);
                        parserLockHeld = true;
                        acquiredInFinally = true;
                    }
                    try
                    {
                        stateObj._networkPacketTaskSource = null;
                        if (snapshotSet)
                        {
                            stateObj.ResetSnapshot();
                            snapshotSet = false;
                        }
                        if (asyncWriteDirty)
                        {
                            _asyncWrite = hadAsyncWrites;
                            asyncWriteDirty = false;
                        }
                        if (pendingTransactionOwned && ReferenceEquals(_pendingTransaction, transaction))
                        {
                            _pendingTransaction = null;
                        }
                        pendingTransactionOwned = false;
                        if (syncOverAsyncDirty)
                        {
                            stateObj._syncOverAsync = hadSyncOverAsync;
                            syncOverAsyncDirty = false;
                        }
                    }
                    finally
                    {
                        if (acquiredInFinally)
                        {
                            parserLockHeld = false;
                            _connHandler._parserLock.Release();
                        }
                    }
                }
                if (parserLockHeld && _connHandler.ThreadHasParserLockForClose)
                {
                    _connHandler.ThreadHasParserLockForClose = false;
                }

                // Always release _parserLock BEFORE disposing cancelRegistration so Dispose()
                // can never deadlock waiting on a cancellation callback blocked on _parserLock.
                if (parserLockHeld)
                {
                    parserLockHeld = false;
                    _connHandler._parserLock.Release();
                }

                cancelRegistration.Dispose();
            }
        }
    }
}

#endif
