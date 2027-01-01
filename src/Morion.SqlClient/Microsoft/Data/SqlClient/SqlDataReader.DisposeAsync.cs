// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {
        private Task _drainClosingOwnedTask;
        private int _drainClosingThreadId;

        private bool IsTaskInFlight(Task currentTask) =>
            currentTask != null && (!currentTask.IsCompleted || ReferenceEquals(currentTask, s_syncNextResultPending));

        /// <summary>Asynchronously drains any unread TDS data and closes the reader.</summary>
        public override ValueTask DisposeAsync()
        {
            TdsParserStateObject stateObj = _stateObj;
            TdsParser parser = _parser;
            Task currentTask = Volatile.Read(ref _currentTask);
            if (_isClosed
                || stateObj == null
                || parser == null
                || parser.State != TdsParserState.OpenLoggedIn
                || (!stateObj.HasPendingData && !(stateObj._attentionSent && !stateObj.HasReceivedAttention) && !IsTaskInFlight(currentTask)))
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            if (currentTask == null)
            {
                if (TryDrainBufferedBeforeClose(dispose: true, swallowSqlExceptions: true, out Task pendingRead, out TaskCompletionSource drainTcs))
                {
                    return ValueTask.CompletedTask;
                }

                if (drainTcs != null)
                {
                    return DisposeAsyncContinueSlowAsync(drainTcs, pendingRead);
                }
            }

            return DisposeAsyncSlowAsync();
        }

        private ValueTask DisposeAsyncSlowAsync() =>
            DrainAndCloseAsync(dispose: true, swallowSqlExceptions: true);

        private async ValueTask DisposeAsyncContinueSlowAsync(TaskCompletionSource drainTcs, Task pendingRead)
        {
            try
            {
                await pendingRead.ConfigureAwait(false);
                await DrainBeforeCloseCoreAsync(drainTcs, timeoutInitialized: true, swallowSqlExceptions: true).ConfigureAwait(false);
            }
            catch (SqlException ex)
            {
                SqlClientEventSource.Log.TryTraceEvent("SqlDataReader.DisposeAsync | ERR | Error Message: {0}, Stack Trace: {1}", ex.Message, ex.StackTrace);
            }
            finally
            {
                FinishDrainAndClose(drainTcs.Task, drainTcs, dispose: true);
            }
        }

        /// <summary>Asynchronously drains any unread TDS data and closes the reader.</summary>
        public override Task CloseAsync()
        {
            TdsParserStateObject stateObj = _stateObj;
            TdsParser parser = _parser;
            Task currentTask = Volatile.Read(ref _currentTask);
            if (_isClosed
                || stateObj == null
                || parser == null
                || parser.State != TdsParserState.OpenLoggedIn
                || (!stateObj.HasPendingData && !(stateObj._attentionSent && !stateObj.HasReceivedAttention) && !IsTaskInFlight(currentTask)))
            {
                try
                {
                    Close();
                    return Task.CompletedTask;
                }
                catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                {
                    return Task.FromException(ex);
                }
            }

            if (currentTask == null)
            {
                try
                {
                    if (TryDrainBufferedBeforeClose(dispose: false, swallowSqlExceptions: false, out Task pendingRead, out TaskCompletionSource drainTcs))
                    {
                        return Task.CompletedTask;
                    }

                    if (drainTcs != null)
                    {
                        return CloseAsyncContinueSlowAsync(drainTcs, pendingRead);
                    }
                }
                catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                {
                    return Task.FromException(ex);
                }
            }

            return CloseAsyncSlowAsync();
        }

        private Task CloseAsyncSlowAsync() =>
            DrainAndCloseAsync(dispose: false, swallowSqlExceptions: false).AsTask();

        private async Task CloseAsyncContinueSlowAsync(TaskCompletionSource drainTcs, Task pendingRead)
        {
            try
            {
                await pendingRead.ConfigureAwait(false);
                await DrainBeforeCloseCoreAsync(drainTcs, timeoutInitialized: true, swallowSqlExceptions: false).ConfigureAwait(false);
            }
            finally
            {
                FinishDrainAndClose(drainTcs.Task, drainTcs, dispose: false);
            }
        }

        private bool TryDrainBufferedBeforeClose(bool dispose, bool swallowSqlExceptions, out Task pendingRead, out TaskCompletionSource drainTcs)
        {
            pendingRead = null;
            drainTcs = null;

            if (Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null) != null)
            {
                return false;
            }

            _cancelAsyncOnCloseRequested = true;
            Interlocked.MemoryBarrier();

            bool handedOff = false;
            bool shouldFinishAndClose = false;
            bool released = false;
            try
            {
                CloseActiveSequentialStreamAndTextReader();

                TdsParserStateObject stateObj = _stateObj;
                TdsParser parser = _parser;
                if (_isClosed
                    || stateObj == null
                    || parser == null
                    || parser.State != TdsParserState.OpenLoggedIn
                    || (!stateObj.HasPendingData && !(stateObj._attentionSent && !stateObj.HasReceivedAttention)))
                {
                    shouldFinishAndClose = true;
                    return true;
                }

                bool timeoutInitialized = false;
                lock (stateObj.SyncLock)
                {
                    if (_isClosed
                        || _stateObj == null
                        || _parser == null
                        || _parser.State != TdsParserState.OpenLoggedIn
                        || (!stateObj.HasPendingData && !(stateObj._attentionSent && !stateObj.HasReceivedAttention)))
                    {
                        if (_snapshot != null)
                        {
                            CleanupAfterAsyncInvocationInternal(stateObj);
                        }
                        shouldFinishAndClose = true;
                        return true;
                    }

                    if (TryDrainStepLocked(stateObj, ref timeoutInitialized, out pendingRead))
                    {
                        shouldFinishAndClose = true;
                        return true;
                    }

                    drainTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Interlocked.CompareExchange(ref _currentTask, drainTcs.Task, s_syncNextResultPending);
                    handedOff = true;
                    return false;
                }
            }
            catch (SqlException ex) when (swallowSqlExceptions)
            {
                SqlClientEventSource.Log.TryTraceEvent("SqlDataReader.DisposeAsync | ERR | Error Message: {0}, Stack Trace: {1}", ex.Message, ex.StackTrace);
                shouldFinishAndClose = true;
                return true;
            }
            catch
            {
                try
                {
                    FinishDrainAndClose(s_syncNextResultPending, drainTcs: null, dispose: dispose);
                }
                catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                {
                }
                released = true;
                throw;
            }
            finally
            {
                if (shouldFinishAndClose)
                {
                    FinishDrainAndClose(s_syncNextResultPending, drainTcs: null, dispose: dispose);
                }
                else if (!handedOff && !released)
                {
                    Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                }
            }
        }

        private async ValueTask DrainAndCloseAsync(bool dispose, bool swallowSqlExceptions)
        {
            _cancelAsyncOnCloseRequested = true;
            Interlocked.MemoryBarrier();

            TaskCompletionSource drainTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            while (true)
            {
                Task currentTask = Interlocked.CompareExchange(ref _currentTask, drainTcs.Task, null);
                if (currentTask == null)
                {
                    break;
                }

                if (ReferenceEquals(currentTask, s_syncNextResultPending))
                {
                    await Task.Yield();
                    continue;
                }

                if (!currentTask.IsCompleted)
                {
                    try
                    {
                        await currentTask.ConfigureAwait(false);
                    }
                    catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                    {
                    }
                    TdsParserStateObject pendingStateObj = _stateObj;
                    TaskCompletionSource<object> networkPacketTaskSource = pendingStateObj?._networkPacketTaskSource;
                    if (networkPacketTaskSource != null && !networkPacketTaskSource.Task.IsCompleted)
                    {
                        try
                        {
                            await networkPacketTaskSource.Task.ConfigureAwait(false);
                        }
                        catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                        {
                        }
                    }
                    continue;
                }

                await Task.Yield();
            }

            try
            {
                await DrainBeforeCloseCoreAsync(drainTcs, timeoutInitialized: false, swallowSqlExceptions).ConfigureAwait(false);
            }
            catch (SqlException ex) when (swallowSqlExceptions)
            {
                SqlClientEventSource.Log.TryTraceEvent("SqlDataReader.DisposeAsync | ERR | Error Message: {0}, Stack Trace: {1}", ex.Message, ex.StackTrace);
            }
            finally
            {
                FinishDrainAndClose(drainTcs.Task, drainTcs, dispose);
            }
        }

        private async ValueTask DrainBeforeCloseCoreAsync(TaskCompletionSource drainTcs, bool timeoutInitialized, bool swallowSqlExceptions)
        {
            // Drain unread TDS tokens asynchronously using RunBehavior.Clean so unread SQLERROR and
            // SQLINFO/InfoMessage tokens are silently discarded, matching synchronous Close() semantics.
            _ = drainTcs;
            _ = swallowSqlExceptions;

            CloseActiveSequentialStreamAndTextReader();

            TdsParserStateObject stateObj = _stateObj;
            TdsParser parser = _parser;
            if (_isClosed
                || stateObj == null
                || parser == null
                || parser.State != TdsParserState.OpenLoggedIn
                || (!stateObj.HasPendingData && !(stateObj._attentionSent && !stateObj.HasReceivedAttention)))
            {
                return;
            }

            while (true)
            {
                Task pendingRead = null;
                bool completed;
                lock (stateObj.SyncLock)
                {
                    completed = TryDrainStepLocked(stateObj, ref timeoutInitialized, out pendingRead);
                }

                if (completed)
                {
                    return;
                }

                await pendingRead.ConfigureAwait(false);
            }
        }

        private bool TryDrainStepLocked(TdsParserStateObject stateObj, ref bool timeoutInitialized, out Task pendingRead)
        {
            pendingRead = null;
            if (_isClosed
                || _stateObj == null
                || _parser == null
                || _parser.State != TdsParserState.OpenLoggedIn
                || (!stateObj.HasPendingData && !(stateObj._attentionSent && !stateObj.HasReceivedAttention)))
            {
                if (_snapshot != null)
                {
                    CleanupAfterAsyncInvocationInternal(stateObj);
                }
                return true;
            }

            stateObj._directReadCompletion = null;
            stateObj._directReadCompletedSync = false;
            stateObj.ClearReadCompletion();
            stateObj._networkPacketTaskSource = null;

            if (!timeoutInitialized)
            {
                SetTimeout(_defaultTimeoutMilliseconds);
                stateObj.SetTimeoutStateStopped();
                timeoutInitialized = true;
            }

            if (_snapshot == null)
            {
                if (_altRowStatus == ALTROWSTATUS.AltRow)
                {
                    _sharedState._dataReady = true;
                    _altRowStatus = ALTROWSTATUS.Done;
                }
                PrepareAsyncInvocation(useSnapshot: true);
            }
            else
            {
#if DEBUG
                stateObj._permitReplayStackTraceToDiffer = true;
#endif
                PrepareForAsyncContinuation();
                if (!stateObj.IsTimeoutStateExpired)
                {
                    stateObj._syncOverAsync = false;
                }
                if (_altRowStatus == ALTROWSTATUS.AltRow)
                {
                    _sharedState._dataReady = true;
                    _altRowStatus = ALTROWSTATUS.Done;
                }
            }

            TdsOperationStatus result = TdsOperationStatus.Done;
            while (!_isClosed
                && _stateObj != null
                && _parser != null
                && _parser.State == TdsParserState.OpenLoggedIn
                && (stateObj.HasPendingData || (stateObj._attentionSent && !stateObj.HasReceivedAttention)))
            {
                if (_sharedState._dataReady)
                {
                    result = TryDrainRowIncremental(stateObj);
                    if (result != TdsOperationStatus.Done)
                    {
                        break;
                    }
                    continue;
                }

                if (stateObj.HasPendingData)
                {
                    result = stateObj.TryPeekByte(out byte nextToken);
                    if (result != TdsOperationStatus.Done)
                    {
                        break;
                    }

                    if (nextToken == TdsEnums.SQLALTROW)
                    {
                        if (stateObj._cleanupAltMetaDataSetArray == null)
                        {
                            _parser.ThrowCorruptedTdsStream();
                        }

                        result = _parser.TryGetAltRowId(stateObj, out int altRowId);
                        if (result != TdsOperationStatus.Done)
                        {
                            break;
                        }

                        TdsColumnMetadataToken altMeta = stateObj._cleanupAltMetaDataSetArray.GetAltMetadata(altRowId);
                        if (altMeta == null)
                        {
                            _parser.ThrowCorruptedTdsStream();
                        }

                        _metaData = altMeta;
                        _sharedState._dataReady = true;
                        _sharedState._nextColumnHeaderToRead = 0;
                        _sharedState._nextColumnDataToRead = 0;
                        _sharedState._columnDataBytesRemaining = -1;
                        if (_parser.Statistics != null)
                        {
                            _parser.Statistics.WaitForDoneAfterRow = true;
                        }
                        AdvanceDrainSnapshot(stateObj);
                        continue;
                    }
                }

                result = _parser.TryRun(RunBehavior.Clean | RunBehavior.ReturnImmediately, _command, this, null, stateObj, out bool rowDataReady);
                if (result != TdsOperationStatus.Done)
                {
                    break;
                }

                if (rowDataReady)
                {
                    _metaData ??= stateObj._cleanupMetaData;
                    _sharedState._dataReady = true;
                    _sharedState._nextColumnHeaderToRead = 0;
                    _sharedState._nextColumnDataToRead = 0;
                    _sharedState._columnDataBytesRemaining = -1;
                }

                AdvanceDrainSnapshot(stateObj);
            }

            if (result == TdsOperationStatus.Done)
            {
                CleanupAfterAsyncInvocationInternal(stateObj);
                return true;
            }

            pendingRead = stateObj._networkPacketTaskSource?.Task;
            if (pendingRead == null)
            {
                CleanupAfterAsyncInvocationInternal(stateObj);
                return true;
            }

            return false;
        }

        private void CleanupDrainSnapshotIfNeeded()
        {
            TdsParserStateObject activeStateObj = _stateObj;
            if (_snapshot != null && activeStateObj != null)
            {
                lock (activeStateObj.SyncLock)
                {
                    if (_snapshot != null && _stateObj != null)
                    {
                        CleanupAfterAsyncInvocationInternal(_stateObj);
                    }
                }
            }
        }

        private void FinishDrainAndClose(Task ownedTask, TaskCompletionSource drainTcs, bool dispose)
        {
            try
            {
                CleanupDrainSnapshotIfNeeded();
                Volatile.Write(ref _drainClosingOwnedTask, ownedTask);
                Volatile.Write(ref _drainClosingThreadId, Environment.CurrentManagedThreadId);
                try
                {
                    if (dispose)
                    {
                        Dispose();
                    }
                    else
                    {
                        Close();
                    }
                }
                finally
                {
                    Volatile.Write(ref _drainClosingThreadId, 0);
                    Volatile.Write(ref _drainClosingOwnedTask, null);
                }
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _currentTask, null, ownedTask);
                drainTcs?.TrySetResult();
            }
        }

        private void AdvanceDrainSnapshot(TdsParserStateObject stateObj)
        {
            if (_snapshot == null
                || stateObj == null
                || stateObj.IsTimeoutStateExpired
                || !stateObj.CanAdvanceSnapshot(allowSamePacket: true))
            {
                return;
            }

            _snapshot._dataReady = _sharedState._dataReady;
            _snapshot._haltRead = _haltRead;
            _snapshot._metaDataConsumed = _metaDataConsumed;
            _snapshot._browseModeInfoConsumed = _browseModeInfoConsumed;
            _snapshot._hasRows = _hasRows;
            _snapshot._altRowStatus = _altRowStatus;
            _snapshot._nextColumnDataToRead = _sharedState._nextColumnDataToRead;
            _snapshot._nextColumnHeaderToRead = _sharedState._nextColumnHeaderToRead;
            _snapshot._columnDataBytesRead = _columnDataBytesRead;
            _snapshot._columnDataBytesRemaining = _sharedState._columnDataBytesRemaining;
            _snapshot._metadata = _metaData;
            _snapshot._altMetaDataSetCollection = _altMetaDataSetCollection;
            _snapshot._tableNames = _tableNames;
            _snapshot._currentStream = _currentStream;
            _snapshot._currentTextReader = _currentTextReader;

            stateObj.SetSnapshot();
            stateObj._syncOverAsync = false;
        }

        private TdsOperationStatus TryDrainRowIncremental(TdsParserStateObject stateObj)
        {
            TdsOperationStatus result;
            if (stateObj._partialHeaderBytesRead > 0)
            {
                result = stateObj.TryProcessHeader();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (_lastColumnWithDataChunkRead != -1)
            {
                CloseActiveSequentialStreamAndTextReader();
                _lastColumnWithDataChunkRead = -1;
            }

            if (_metaData == null)
            {
                _sharedState._dataReady = false;
                AdvanceDrainSnapshot(stateObj);
                return TdsOperationStatus.Done;
            }

            while (true)
            {
                if (_sharedState._nextColumnDataToRead < _sharedState._nextColumnHeaderToRead)
                {
                    int openCol = _sharedState._nextColumnHeaderToRead - 1;
                    if (openCol >= 0 && _metaData[openCol].MetaType.IsPlp)
                    {
                        while (stateObj._longlen != 0)
                        {
                            if (stateObj._longlenleft == 0)
                            {
                                result = stateObj.TryReadPlpLength(false, out _);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                AdvanceDrainSnapshot(stateObj);
                                if (stateObj._longlen == 0)
                                {
                                    break;
                                }
                            }

                            while (stateObj._longlenleft > 0)
                            {
                                int avail = Math.Min(stateObj._inBytesPacket, stateObj._inBytesRead - stateObj._inBytesUsed);
                                if (avail > 0)
                                {
                                    int toSkip = (int)Math.Min(stateObj._longlenleft, (ulong)avail);
                                    result = stateObj.TrySkipBytes(toSkip);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        return result;
                                    }
                                    stateObj._longlenleft -= (ulong)toSkip;
                                    AdvanceDrainSnapshot(stateObj);
                                }
                                else
                                {
                                    result = stateObj.TryReadByte(out _);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        return result;
                                    }
                                    stateObj._longlenleft--;
                                    AdvanceDrainSnapshot(stateObj);
                                }
                            }
                        }

                        if (_streamingXml != null)
                        {
                            SqlStreamingXml localSXml = _streamingXml;
                            _streamingXml = null;
                            localSXml.Close();
                        }
                    }
                    else if (_sharedState._columnDataBytesRemaining > 0)
                    {
                        while (_sharedState._columnDataBytesRemaining > 0)
                        {
                            int avail = Math.Min(stateObj._inBytesPacket, stateObj._inBytesRead - stateObj._inBytesUsed);
                            if (avail > 0)
                            {
                                int toSkip = (int)Math.Min(_sharedState._columnDataBytesRemaining, avail);
                                result = stateObj.TrySkipBytes(toSkip);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                _sharedState._columnDataBytesRemaining -= toSkip;
                                AdvanceDrainSnapshot(stateObj);
                            }
                            else
                            {
                                result = stateObj.TryReadByte(out _);
                                if (result != TdsOperationStatus.Done)
                                {
                                    return result;
                                }
                                _sharedState._columnDataBytesRemaining--;
                                AdvanceDrainSnapshot(stateObj);
                            }
                        }
                    }

                    _sharedState._columnDataBytesRemaining = 0;
                    _columnDataBytesRead = 0;
                    _columnDataCharsRead = 0;
                    _columnDataChars = null;
                    _columnDataCharsIndex = -1;
                    stateObj.ResetPlpDecoderState();
                    _sharedState._nextColumnDataToRead = _sharedState._nextColumnHeaderToRead;
                    AdvanceDrainSnapshot(stateObj);
                }

                if (_sharedState._nextColumnHeaderToRead >= _metaData.Length)
                {
                    break;
                }

                int col = _sharedState._nextColumnHeaderToRead;
                TdsColumnMetadata colMd = _metaData[col];
                result = _parser.TryProcessColumnHeader(colMd, stateObj, col, out bool isNull, out ulong dataLength);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (isNull)
                {
                    _sharedState._nextColumnHeaderToRead = col + 1;
                    _sharedState._nextColumnDataToRead = col + 1;
                    _sharedState._columnDataBytesRemaining = 0;
                }
                else if (colMd.MetaType.IsPlp)
                {
                    if (stateObj._longlen == 0)
                    {
                        _sharedState._nextColumnHeaderToRead = col + 1;
                        _sharedState._nextColumnDataToRead = col + 1;
                        _sharedState._columnDataBytesRemaining = 0;
                    }
                    else
                    {
                        _sharedState._nextColumnHeaderToRead = col + 1;
                        _sharedState._nextColumnDataToRead = col;
                        _sharedState._columnDataBytesRemaining = -1;
                        AdvanceDrainSnapshot(stateObj);
                    }
                }
                else
                {
                    int avail = Math.Min(stateObj._inBytesPacket, stateObj._inBytesRead - stateObj._inBytesUsed);
                    if (dataLength <= (ulong)avail)
                    {
                        if (dataLength > 0)
                        {
                            result = stateObj.TrySkipBytes((int)dataLength);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }
                        _sharedState._nextColumnHeaderToRead = col + 1;
                        _sharedState._nextColumnDataToRead = col + 1;
                        _sharedState._columnDataBytesRemaining = 0;
                    }
                    else
                    {
                        _sharedState._nextColumnHeaderToRead = col + 1;
                        _sharedState._nextColumnDataToRead = col;
                        _sharedState._columnDataBytesRemaining = (long)dataLength;
                        AdvanceDrainSnapshot(stateObj);
                    }
                }
            }

            _sharedState._dataReady = false;
            _sharedState._nextColumnHeaderToRead = 0;
            _sharedState._nextColumnDataToRead = 0;
            _sharedState._columnDataBytesRemaining = 0;
            AdvanceDrainSnapshot(stateObj);
            return TdsOperationStatus.Done;
        }
    }
}
