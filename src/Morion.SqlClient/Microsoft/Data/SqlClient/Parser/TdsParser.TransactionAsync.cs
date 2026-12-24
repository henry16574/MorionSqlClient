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
                    stateObj.WriteByte((byte)(transactionName.Length * 2));
                    WriteString(transactionName, stateObj);
                    stateObj.WriteByte(0);
                    Debug.Assert(isoLevel == TdsEnums.TransactionManagerIsolationLevel.Unspecified, "Should not have isolation level other than unspecified on Rollback!");
                    break;
                case TdsEnums.TransactionManagerRequestType.Save:
                    stateObj.WriteByte((byte)(transactionName.Length * 2));
                    WriteString(transactionName, stateObj);
                    break;
                default:
                    Debug.Fail("Unexpected TransactionManagerRequest");
                    break;
            }

            return returnReader;
        }

        /// <summary>
        /// Executes a TDS Transaction Manager request asynchronously without blocking a ThreadPool thread
        /// during packet write or server response wait. Uses <see cref="PoolingAsyncValueTaskMethodBuilder"/>
        /// and avoids holding <c>ThreadHasParserLockForClose</c> across any <c>await</c>.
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

            bool hadAsyncWrites = _asyncWrite;
            bool hadSyncOverAsync = stateObj._syncOverAsync;
            CancellationTokenRegistration cancelRegistration = default;
            try
            {
                _asyncWrite = true;
                stateObj._syncOverAsync = false;

                if (!isDelegateControlRequest)
                {
                    _connHandler.CheckEnlistedTransactionBinding();
                }

                if (cancellationToken.CanBeCanceled)
                {
                    cancelRegistration = cancellationToken.UnsafeRegister(
                        static s =>
                        {
                            var so = (TdsParserStateObject)s;
                            try
                            {
                                lock (so.SyncLock)
                                {
                                    if (so.Parser?.State == TdsParserState.OpenLoggedIn)
                                    {
                                        so.SendAttention(mustTakeWriteLock: true, asyncClose: false);
                                    }
                                }
                            }
                            catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                            {
                            }
                        },
                        stateObj);
                }

                stateObj._outputMessageType = TdsEnums.MT_TRANS;
                stateObj.SetTimeoutSeconds(timeout);
                stateObj.SniContext = SniContext.Snix_Execute;

                WriteTransactionManagerPayload(null, request, transactionName, isoLevel, transaction, stateObj);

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

                while (true)
                {
                    ValueTask<bool> readVt = stateObj.ReadSniValueTaskAsync();
                    if (!readVt.IsCompletedSuccessfully)
                    {
                        await readVt.ConfigureAwait(false);
                    }
                    else
                    {
                        readVt.GetAwaiter().GetResult();
                    }

                    stateObj.ClearReadCompletion();
                    stateObj.CheckThrowSNIException();

                    // Claim thread-local parser lock flag strictly around synchronous token parsing (never across an await).
                    _connHandler.ThreadHasParserLockForClose = true;
                    TdsOperationStatus runStatus;
                    try
                    {
                        runStatus = TryRun(RunBehavior.UntilDone, null, null, null, stateObj, out _);
                    }
                    finally
                    {
                        _connHandler.ThreadHasParserLockForClose = false;
                    }

                    if (runStatus == TdsOperationStatus.Done)
                    {
                        break;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                if ((request == TdsEnums.TransactionManagerRequestType.Begin || request == TdsEnums.TransactionManagerRequestType.Propagate) &&
                    (transaction == null || transaction.TransactionId != _retainedTransactionId))
                {
                    _retainedTransactionId = SqlInternalTransaction.NullTransactionId;
                }
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                _connHandler.ThreadHasParserLockForClose = true;
                stateObj._syncOverAsync = true;
                FailureCleanup(stateObj, e);
                throw;
            }
            finally
            {
                cancelRegistration.Dispose();
                _pendingTransaction = null;
                _asyncWrite = hadAsyncWrites;
                stateObj._syncOverAsync = hadSyncOverAsync;
                if (_connHandler.ThreadHasParserLockForClose)
                {
                    _connHandler.ThreadHasParserLockForClose = false;
                }
                _connHandler._parserLock.Release();
            }
        }
    }
}

#endif
