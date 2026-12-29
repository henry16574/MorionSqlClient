// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        private static readonly Task<int> s_minusOneIntTask = Task.FromResult(-1);
        private static readonly Task<int> s_zeroIntTask = Task.FromResult(0);
        private static readonly Task<int> s_oneIntTask = Task.FromResult(1);

        private static Task<int> GetCachedIntTask(int value) => value switch
        {
            -1 => s_minusOneIntTask,
            0 => s_zeroIntTask,
            1 => s_oneIntTask,
            _ => Task.FromResult(value),
        };

        private static void TryDecrementAsyncCount(SqlConnection activeConnection)
        {
            if (activeConnection?.InnerConnection is Connection.SqlConnectionInternal internalConn)
            {
                internalConn.DecrementAsyncCount();
            }
        }

        /// <summary>
        /// Non-<c>async</c> fast entry for <c>ExecuteNonQueryAsync</c> using
        /// <see cref="TdsAsyncReadCompletion"/> and cached <see cref="Task{TResult}"/> instances
        /// so sync-completing calls allocate zero async state machines.
        /// </summary>
        private Task<int> ExecuteNonQueryFastAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<int>(cancellationToken);
            }

            SqlConnection activeConnection = _activeConnection;
            if (activeConnection is null)
            {
                return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            // ValidateAsyncCommand must run outside try/catch so a concurrent call throwing
            // PendingBeginXXXExists does not overwrite _pendingCancel or put the active _stateObj back.
            try
            {
                ValidateAsyncCommand();
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                return Task.FromException<int>(e);
            }

            _pendingCancel = false;
            CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(s_cancelIgnoreFailure, state: this)
                : default;

            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            WriteBeginExecuteEvent();

            bool isSimpleBatch = !_batchRPCMode &&
                CommandType is CommandType.Text &&
                GetParameterCount(_parameters) == 0;

            _rowsAffected = -1;
            Task writeTask;
            try
            {
                if (isSimpleBatch)
                {
                    ValidateCommand(isAsync: true, nameof(BeginExecuteNonQuery));
                    if (statistics is not null)
                    {
                        if (!IsDirty && IsPrepared)
                        {
                            statistics.SafeIncrement(ref statistics._preparedExecs);
                        }
                        else
                        {
                            statistics.SafeIncrement(ref statistics._unpreparedExecs);
                        }
                    }

                    writeTask = RunExecuteNonQueryTds(
                        nameof(BeginExecuteNonQuery),
                        isAsync: true,
                        CommandTimeout,
                        asyncWrite: true);
                }
                else
                {
                    RunExecuteReaderCore(
                        CommandBehavior.Default,
                        RunBehavior.UntilDone,
                        returnStream: false,
                        isAsync: true,
                        CommandTimeout,
                        out writeTask,
                        out _,
                        asyncWrite: true,
                        isRetry: false,
                        nameof(BeginExecuteNonQuery));
                }
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                ReliablePutStateObject();
                return Task.FromException<int>(e);
            }

            SqlStatistics.StopTimer(statistics);

            if (writeTask is not null && !writeTask.IsCompletedSuccessfully)
            {
                _asyncReadStagePending = true;
                return CompleteNonQueryAfterWriteAsync(activeConnection, isSimpleBatch, writeTask, registration);
            }

            bool asyncCountDecremented = false;
            bool endEventWritten = false;
            try
            {
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteNonQuery), _activeConnection);
                _asyncReadStagePending = false;
                ValueTask<bool> readVt = _stateObj.ReadSniValueTaskAsync();
                if (readVt.IsCompletedSuccessfully)
                {
                    readVt.GetAwaiter().GetResult();
                    int rows = FinishNonQueryAfterReadCore(activeConnection, isSimpleBatch, ref asyncCountDecremented, ref endEventWritten);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                    return GetCachedIntTask(rows);
                }

                return CompleteNonQueryAfterReadAsync(activeConnection, isSimpleBatch, readVt, registration);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                _asyncReadStagePending = false;
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                if (!endEventWritten)
                {
                    WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                }
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                return Task.FromException<int>(e);
            }
        }

        private int FinishNonQueryAfterRead(SqlConnection activeConnection, bool isSimpleBatch, ref bool asyncCountDecremented)
        {
            bool endEventWritten = false;
            return FinishNonQueryAfterReadCore(activeConnection, isSimpleBatch, ref asyncCountDecremented, ref endEventWritten);
        }

        private int FinishNonQueryAfterReadCore(SqlConnection activeConnection, bool isSimpleBatch, ref bool asyncCountDecremented, ref bool endEventWritten)
        {
            ThrowIfReconnectionHasBeenCanceled();
            if (_activeConnection?.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(_activeConnection))
            {
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw ADP.ClosedConnectionError();
            }

            TdsParserStateObject stateObj = _stateObj;
            if (stateObj is null)
            {
                _cachedAsyncState?.ResetAsyncState();
                throw ADP.ClosedConnectionError();
            }

            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                lock (stateObj.SyncLock)
                {
                    stateObj._networkPacketTaskSource = null;
                    stateObj.ClearReadCompletion();
                    activeConnection.GetOpenTdsConnection().DecrementAsyncCount();
                    asyncCountDecremented = true;
                    CheckThrowSNIException();

                    bool processFinallyBlock = true;
                    try
                    {
                        if (isSimpleBatch)
                        {
                            try
                            {
                                Debug.Assert(stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                                TdsOperationStatus result = stateObj.Parser.TryRun(
                                    RunBehavior.UntilDone,
                                    cmdHandler: this,
                                    dataStream: null,
                                    bulkCopyHandler: null,
                                    stateObj,
                                    out _);

                                if (result is not TdsOperationStatus.Done)
                                {
                                    throw SQL.SynchronousCallMayNotPend();
                                }
                            }
                            finally
                            {
                                CachedAsyncState.ResetAsyncState();
                            }
                        }
                        else
                        {
                            SqlDataReader reader = CompleteAsyncExecuteReader(isInternal: false, forDescribeParameterEncryption: false);
                            reader?.Close();
                        }
                    }
                    catch (Exception e)
                    {
                        processFinallyBlock = ADP.IsCatchableExceptionType(e);
                        throw;
                    }
                    finally
                    {
                        if (processFinallyBlock)
                        {
                            PutStateObject();
                        }
                    }

                    success = true;
                    return _rowsAffected;
                }
            }
            catch (Exception e)
            {
                if (e is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                _cachedAsyncState?.ResetAsyncState();
                if (ADP.IsCatchableExceptionType(e))
                {
                    ReliablePutStateObject();
                }

                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                endEventWritten = true;
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
            }
        }

        private async Task<int> CompleteNonQueryAfterWriteAsync(
            SqlConnection activeConnection,
            bool isSimpleBatch,
            Task writeTask,
            CancellationTokenRegistration registration)
        {
            bool asyncCountNeedsDecrement = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await writeTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                if (writeTask.IsFaulted)
                {
                    ExceptionDispatchInfo.Throw(writeTask.Exception.InnerException);
                }

                if (writeTask.IsCanceled)
                {
                    _asyncReadStagePending = false;
                    ThrowIfReconnectionHasBeenCanceled();
                    if (_stateObj is null)
                    {
                        throw new TaskCanceledException(writeTask);
                    }

                    SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
                    try
                    {
                        lock (_stateObj.SyncLock)
                        {
                            _stateObj.ThrowExceptionAndWarning();
                        }
                    }
                    finally
                    {
                        SqlStatistics.StopTimer(statistics);
                    }
                    throw new TaskCanceledException(writeTask);
                }

                asyncCountNeedsDecrement = true;
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteNonQuery), _activeConnection);
                _asyncReadStagePending = false;
                ValueTask<bool> readVt = _stateObj.ReadSniValueTaskAsync();
                if (!readVt.IsCompletedSuccessfully)
                {
                    await readVt.ConfigureAwait(false);
                }
                else
                {
                    readVt.GetAwaiter().GetResult();
                }

                bool decremented = false;
                try
                {
                    return FinishNonQueryAfterReadCore(activeConnection, isSimpleBatch, ref decremented, ref endEventWritten);
                }
                finally
                {
                    if (decremented)
                    {
                        asyncCountNeedsDecrement = false;
                    }
                }
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                _asyncReadStagePending = false;
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw;
            }
            finally
            {
                if (asyncCountNeedsDecrement)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                if (!endEventWritten)
                {
                    WriteEndExecuteEvent(success: false, sqlExceptionNumber, isSynchronous: false);
                }
                _asyncReadStagePending = false;
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
            }
        }

        private async Task<int> CompleteNonQueryAfterReadAsync(
            SqlConnection activeConnection,
            bool isSimpleBatch,
            ValueTask<bool> readVt,
            CancellationTokenRegistration registration)
        {
            bool asyncCountDecremented = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await readVt.ConfigureAwait(false);
                return FinishNonQueryAfterReadCore(activeConnection, isSimpleBatch, ref asyncCountDecremented, ref endEventWritten);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw;
            }
            finally
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                if (!endEventWritten)
                {
                    WriteEndExecuteEvent(success: false, sqlExceptionNumber, isSynchronous: false);
                }
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
            }
        }
    }
}
