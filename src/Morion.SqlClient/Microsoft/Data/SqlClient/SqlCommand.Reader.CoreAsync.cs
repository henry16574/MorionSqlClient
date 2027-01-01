// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Utilities;


namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        #region Private Methods

        private Task<SqlDataReader> InternalExecuteReaderCoreAsync(
            CommandBehavior commandBehavior,
            CancellationToken cancellationToken)
        {
            SqlConnection activeConnection = _activeConnection;
            if (activeConnection is null)
            {
                return Task.FromException<SqlDataReader>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            // ValidateAsyncCommand must run outside try/catch so a concurrent call throwing
            // PendingBeginXXXExists does not overwrite _pendingCancel or put the active _stateObj back.
            try
            {
                ValidateAsyncCommand();
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                return Task.FromException<SqlDataReader>(e);
            }

            _pendingCancel = false;
            CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(s_cancelIgnoreFailure, state: this)
                : default;

            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            WriteBeginExecuteEvent();

            Task writeTask;
            try
            {
                RunExecuteReaderCore(
                    commandBehavior,
                    RunBehavior.ReturnImmediately,
                    returnStream: true,
                    isAsync: true,
                    CommandTimeout,
                    out writeTask,
                    out _,
                    asyncWrite: true,
                    isRetry: false,
                    nameof(BeginExecuteReader));
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                ReliablePutStateObject();
                return Task.FromException<SqlDataReader>(e);
            }

            SqlStatistics.StopTimer(statistics);

            if (writeTask is not null && !writeTask.IsCompletedSuccessfully)
            {
                _asyncReadStagePending = true;
                return CompleteExecuteReaderAfterWriteAsync(activeConnection, writeTask, registration);
            }

            bool asyncCountDecremented = false;
            try
            {
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteReader), _activeConnection);
                _asyncReadStagePending = false;
                ValueTask<bool> readVt = _stateObj.ReadSniValueTaskAsync();
                if (readVt.IsCompletedSuccessfully)
                {
                    readVt.GetAwaiter().GetResult();
                    SqlDataReader result = FinishExecuteReaderAfterRead(activeConnection, ref asyncCountDecremented);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                    return Task.FromResult(result);
                }

                return cancellationToken.CanBeCanceled
                    ? CompleteExecuteReaderAfterReadAsync(activeConnection, readVt, registration)
                    : CompleteExecuteReaderAfterReadNoCancelAsync(activeConnection, readVt);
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
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                return Task.FromException<SqlDataReader>(e);
            }
        }

        private SqlDataReader FinishExecuteReaderAfterRead(SqlConnection activeConnection, ref bool asyncCountDecremented)
        {
            ThrowIfReconnectionHasBeenCanceled();
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj is null ||
                _activeConnection?.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(_activeConnection))
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountDecremented = true;
                }
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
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
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountDecremented = true;
                    CheckThrowSNIException();

                    SqlDataReader result = CompleteAsyncExecuteReader(isInternal: false, forDescribeParameterEncryption: false);
                    ReturnCachedAsyncState(activeConnection);
                    Debug.Assert(_stateObj is null, "non-null state object in InternalExecuteReaderCoreAsync");
                    success = true;
                    return result;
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
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
            }
        }

        private async Task<SqlDataReader> CompleteExecuteReaderAfterWriteAsync(
            SqlConnection activeConnection,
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
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteReader), _activeConnection);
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

                endEventWritten = true;
                bool decremented = false;
                try
                {
                    return FinishExecuteReaderAfterRead(activeConnection, ref decremented);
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

        private async Task<SqlDataReader> CompleteExecuteReaderAfterReadAsync(
            SqlConnection activeConnection,
            ValueTask<bool> readVt,
            CancellationTokenRegistration registration)
        {
            bool asyncCountDecremented = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await readVt.ConfigureAwait(false);
                endEventWritten = true;
                return FinishExecuteReaderAfterRead(activeConnection, ref asyncCountDecremented);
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

        private async Task<SqlDataReader> CompleteExecuteReaderAfterReadNoCancelAsync(
            SqlConnection activeConnection,
            ValueTask<bool> readVt)
        {
            bool asyncCountDecremented = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await readVt.ConfigureAwait(false);
                endEventWritten = true;
                return FinishExecuteReaderAfterRead(activeConnection, ref asyncCountDecremented);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                ReturnCachedAsyncState(activeConnection);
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
                activeConnection.RemoveWeakReference(this);
            }
        }

        private Task<SqlDataReader> InternalExecuteReaderWithRetryAsync(
            CommandBehavior commandBehavior,
            CancellationToken cancellationToken)
        {
            return RetryLogicProvider.ExecuteAsync(
                sender: this,
                () => InternalExecuteReaderAsync(commandBehavior, cancellationToken),
                cancellationToken);
        }

        private SqlDataReader InternalEndExecuteReader(IAsyncResult asyncResult, bool isInternal, string endMethod)
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.InternalEndExecuteReader | INFO | " +
                "Object Id {0}, " +
                "Client Connection Id {1}, " +
                "MARS={2}, " +
                "AsyncCommandInProgress={3}",
                ObjectID,
                _activeConnection?.ClientConnectionId,
                _activeConnection?.Parser?.MARSOn,
                _activeConnection?.AsyncCommandInProgress);

            VerifyEndExecuteState((Task)asyncResult, endMethod);
            WaitForAsyncResults(asyncResult, isInternal);

            CheckThrowSNIException();

            SqlDataReader reader = CompleteAsyncExecuteReader(isInternal, forDescribeParameterEncryption: false);
            Debug.Assert(_stateObj is null, "non-null state object in InternalEndExecuteReader");
            return reader;
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        // @TODO: We're passing way too many arguments around here... can we simplify this some?
        // task is created in case of pending asynchronous write, returned SqlDataReader should not be utilized until that task is complete
        private SqlDataReader RunExecuteReader(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            TaskCompletionSource<object> completion,
            int timeout,
            out Task executeTask,
            out bool usedCache, // @TODO: This can be eliminated if we do not retry via recursion
            bool asyncWrite = false,
            bool isRetry = false,
            [CallerMemberName] string method = "",
            CancellationToken cancellationToken = default) =>
            RunExecuteReaderCore(
                cmdBehavior,
                runBehavior,
                returnStream,
                completion is not null,
                timeout,
                out executeTask,
                out usedCache,
                asyncWrite,
                isRetry,
                method);

        private SqlDataReader RunExecuteReaderCore(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            bool isAsync,
            int timeout,
            out Task executeTask,
            out bool usedCache,
            bool asyncWrite,
            bool isRetry,
            string method,
            SqlDataReader reusedReader = null)
        {
            usedCache = false;
            executeTask = null;

            _rowsAffected = -1;

            if ((cmdBehavior & CommandBehavior.SingleRow) != 0)
            {
                // CommandBehavior.SingleRow implies CommandBehavior.SingleResult
                cmdBehavior |= CommandBehavior.SingleResult;
            }

            // This function may throw for an invalid connection
            if (!isRetry)
            {
                ValidateCommand(isAsync, method);
            }

            SqlStatistics statistics = Statistics;
            if (statistics is not null)
            {
                if ((!IsDirty && IsPrepared && !_hiddenPrepare) ||
                    (IsPrepared && _execType == EXECTYPE.PREPAREPENDING))
                {
                    statistics.SafeIncrement(ref statistics._preparedExecs);
                }
                else
                {
                    statistics.SafeIncrement(ref statistics._unpreparedExecs);
                }
            }

            return RunExecuteReaderTds(
                cmdBehavior,
                runBehavior,
                returnStream,
                isAsync,
                timeout,
                out executeTask,
                asyncWrite: asyncWrite && isAsync,
                isRetry,
                ds: reusedReader);
        }

        // @TODO: This method *needs* to be broken up into separate ones for each type of execution
        private SqlDataReader RunExecuteReaderTds(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            bool isAsync,
            int timeout,
            out Task task,
            bool asyncWrite,
            bool isRetry, // @TODO: This isn't used in netfx?
            SqlDataReader ds = null,
            bool describeParameterEncryptionRequest = false) // @TODO: This is hidden by an overload
        {
            Debug.Assert(!asyncWrite || isAsync, "AsyncWrite should be always accompanied by Async");

            if (ds == null && returnStream)
            {
                ds = new SqlDataReader(this, cmdBehavior);
            }

            Task reconnectTask = _activeConnection.ValidateAndReconnect(beforeDisconnect: null, timeout);
            if (reconnectTask is not null)
            {
                long reconnectionStart = ADP.TimerCurrent();
                if (isAsync)
                {
                    TaskCompletionSource<object> completion = new TaskCompletionSource<object>();
                    ReconnectGate gate = new ReconnectGate(completion);
                    _activeConnection.RegisterWaitingForReconnect(completion.Task);
                    _reconnectionCompletionSource = completion;
                    Volatile.Write(ref _reconnectionGate, gate);

                    // Sets up a recursive call
                    RunExecuteReaderTdsSetupReconnectContinuation(
                        cmdBehavior,
                        runBehavior,
                        returnStream,
                        isAsync,
                        timeout,
                        asyncWrite,
                        isRetry,
                        ds,
                        reconnectTask,
                        reconnectionStart,
                        completion,
                        gate,
                        describeParameterEncryptionRequest);

                    task = completion.Task;
                    return ds;
                }
                else
                {
                    AsyncHelper.WaitForCompletion(
                        reconnectTask,
                        timeout,
                        onTimeout: static () => throw SQL.CR_ReconnectTimeout());
                    timeout = TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart);
                }
            }

            // Make sure we have good parameter information
            Debug.Assert(_activeConnection.Parser is not null, "TdsParser class should not be null in Command.Execute!");

            bool inSchema = (cmdBehavior & CommandBehavior.SchemaOnly) != 0;

            // Create a new RPC
            _SqlRPC rpc = null;

            task = null;
            string optionSettings = null;
            bool processFinallyBlock = true;
            bool decrementAsyncCountOnFailure = false;

            if (isAsync)
            {
                SqlConnectionInternal innerConnection = _activeConnection.GetOpenTdsConnection();
                innerConnection.IncrementAsyncCount();
                decrementAsyncCountOnFailure = true;
            }

            try
            {
                if (asyncWrite)
                {
                    _activeConnection.AddWeakReference(this, SqlReferenceCollection.CommandTag);
                }

                GetStateObject();
                Task writeTask;

                if (_batchRPCMode)
                {
                    // @TODO: Execute as batch RPC
                    Debug.Assert(inSchema == false, "Batch RPC does not support schema only command behavior");
                    Debug.Assert(!IsPrepared, "Batch RPC should not be prepared!");
                    Debug.Assert(!IsDirty, "Batch RPC should not be marked as dirty!");
                    Debug.Assert(_RPCList != null, "RunExecuteReader rpc array not provided");
                    writeTask = _stateObj.Parser.TdsExecuteRPC(
                        this,
                        _RPCList,
                        timeout,
                        inSchema,
                        _stateObj,
                        CommandType is CommandType.StoredProcedure,
                        sync: !asyncWrite);
                }
                else if (CommandType is CommandType.Text && GetParameterCount(_parameters) == 0)
                {
                    // @TODO: Execute as batch (or text without parameters)
                    // Send over SQL Batch command if we are not a stored proc and have no parameters
                    Debug.Assert(!IsUserPrepared, "CommandType.Text with no params should not be prepared!");

                    if (returnStream && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.RunExecuteReaderTds | Info | " +
                            "Object Id {0}, " +
                            "Activity Id {1}, " +
                            "Client Connection Id {2}, " +
                            "Command executed as SQLBATCH, " +
                            "Command Text '{3}'",
                            ObjectID,
                            ActivityCorrelator.Current,
                            _activeConnection?.ClientConnectionId,
                            CommandText);
                    }

                    string text = GetCommandText(cmdBehavior) + GetOptionsResetString(cmdBehavior);
                    writeTask = _stateObj.Parser.TdsExecuteSQLBatch(
                        text,
                        timeout,
                        _stateObj,
                        sync: !asyncWrite);
                }
                else if (CommandType is CommandType.Text)
                {
                    // @TODO: Execute as RPC (or text with parameters)
                    if (IsDirty)
                    {
                        // Can have cached metadata if dirty because of parameters
                        Debug.Assert(_cachedMetaData == null || !_dirty, "dirty query should not have cached metadata!");

                        // Someone changed the command text or the parameter schema so we must
                        // unprepare the command
                        // remember that IsDirty includes test for IsPrepared! @TODO: Very confusing!
                        if (_execType is EXECTYPE.PREPARED)
                        {
                            _hiddenPrepare = true;
                        }

                        Unprepare();
                        IsDirty = false;
                    }

                    if (_execType is EXECTYPE.PREPARED)
                    {
                        Debug.Assert(IsPrepared && _prepareHandle != s_cachedInvalidPrepareHandle, "invalid attempt to call sp_execute without a handle!");
                        rpc = BuildExecute(inSchema);
                    }
                    else if (_execType is EXECTYPE.PREPAREPENDING)
                    {
                        rpc = BuildPrepExec(cmdBehavior);

                        // Next time through, only do an exec
                        _execType = EXECTYPE.PREPARED;
                        _preparedConnectionCloseCount = _activeConnection.CloseCount;
                        _preparedConnectionReconnectCount = _activeConnection.ReconnectCount;

                        // Mark ourselves as preparing the command
                        _inPrepare = true;
                    }
                    else
                    {
                        Debug.Assert(_execType is EXECTYPE.UNPREPARED, "Invalid execType!");
                        BuildExecuteSql(cmdBehavior, _parameters, ref rpc);
                    }

                    rpc.options = TdsEnums.RPC_NOMETADATA;
                    if (returnStream && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.RunExecuteReaderTds | Info | " +
                            "Object Id {0}, " +
                            "Activity Id {1}, " +
                            "Client Connection Id {2}, " +
                            "Command executed as RPC, " +
                            "RPC Name '{3}'",
                            ObjectID,
                            ActivityCorrelator.Current,
                            _activeConnection?.ClientConnectionId,
                            rpc.rpcName);
                    }

                    Debug.Assert(_rpcArrayOf1[0] == rpc);
                    writeTask = _stateObj.Parser.TdsExecuteRPC(
                        this,
                        _rpcArrayOf1,
                        timeout,
                        inSchema,
                        _stateObj,
                        CommandType is CommandType.StoredProcedure, // @TODO: uhhhhh this shouldn't ever be true?
                        sync: !asyncWrite);
                }
                else
                {
                    // @TODO: Execute as sproc
                    Debug.Assert(CommandType is CommandType.StoredProcedure, "unknown command type!");

                    BuildRPC(inSchema, _parameters, ref rpc);

                    // If we need to augment the command because a user has changed the command
                    // behavior (e.g. FillSchema) then batch sql them over. This is inefficient (3
                    // round trips) but the only way we can get metadata only from a stored proc.
                    optionSettings = GetOptionsSetString(cmdBehavior);

                    if (returnStream && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.RunExecuteReaderTds | Info | " +
                            "Object Id {0}, " +
                            "Activity Id {1}, " +
                            "Client Connection Id {2}, " +
                            "Command executed as RPC, " +
                            "RPC Name '{3}'",
                            ObjectID,
                            ActivityCorrelator.Current,
                            _activeConnection?.ClientConnectionId,
                            CommandText);
                    }

                    // Turn set options ON
                    if (optionSettings is not null)
                    {
                        Task executeTask = _stateObj.Parser.TdsExecuteSQLBatch(
                            optionSettings,
                            timeout,
                            _stateObj,
                            sync: true);

                        Debug.Assert(executeTask is null, "Shouldn't get a task when doing sync writes");
                        Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");

                        TdsOperationStatus result = _stateObj.Parser.TryRun(
                            RunBehavior.UntilDone,
                            cmdHandler: this,
                            dataStream: null,
                            bulkCopyHandler: null,
                            _stateObj,
                            out bool _);
                        if (result is not TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }

                        // And turn OFF when the ds exhausts the stream on Close()
                        optionSettings = GetOptionsResetString(cmdBehavior);
                    }

                    // Execute sproc
                    Debug.Assert(_rpcArrayOf1[0] == rpc);
                    writeTask = _stateObj.Parser.TdsExecuteRPC(
                        this,
                        _rpcArrayOf1,
                        timeout,
                        inSchema,
                        _stateObj,
                        isCommandProc: CommandType is CommandType.StoredProcedure, // @TODO: This should always be true...
                        sync: !asyncWrite);
                }

                Debug.Assert(writeTask is null || isAsync, "Returned task in sync mode");

                if (isAsync)
                {
                    decrementAsyncCountOnFailure = false;
                    if (writeTask is not null)
                    {
                        task = RunExecuteReaderTdsSetupContinuation(
                            runBehavior, ds, optionSettings, writeTask);
                    }
                    else
                    {
                        CachedAsyncState.SetAsyncReaderState(ds, runBehavior, optionSettings);
                    }
                }
                else
                {
                    // Always execute - even if no reader!
                    FinishExecuteReader(
                        ds,
                        runBehavior,
                        optionSettings,
                        isInternal: false);
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);

                if (decrementAsyncCountOnFailure)
                {
                    if (_activeConnection.InnerConnection is SqlConnectionInternal innerConnectionTds)
                    {
                        // It may be closed
                        innerConnectionTds.DecrementAsyncCount();
                    }
                }

                throw;
            }
            finally
            {
                if (processFinallyBlock && !isAsync)
                {
                    // When executing async, we need to keep the _stateObj alive...
                    PutStateObject();
                }
            }

            Debug.Assert(isAsync || _stateObj == null, "non-null state object in RunExecuteReader");
            return ds;
        }

        private Task RunExecuteReaderTdsSetupContinuation(
            RunBehavior runBehavior,
            SqlDataReader ds,
            string optionSettings,
            Task writeTask)
        {
            // @TODO: Why use the state version if we can't make this a static helper?
            return AsyncHelper.CreateContinuationTaskWithState(
                taskToContinue: writeTask,
                state: _activeConnection,
                onSuccess: sqlConnection =>
                {
                    try
                    {
                        // This will throw if the connection is closed.
                        // @TODO: So... can we have something that specifically does that?
                        sqlConnection.GetOpenTdsConnection();
                        CachedAsyncState.SetAsyncReaderState(ds, runBehavior, optionSettings);
                    }
                    catch
                    {
                        TryDecrementAsyncCount(sqlConnection);
                        throw;
                    }
                },
                onFailure: static (sqlConnection, _) =>
                {
                    TryDecrementAsyncCount(sqlConnection);
                },
                onCancellation: static sqlConnection =>
                {
                    TryDecrementAsyncCount(sqlConnection);
                });
        }
        #endregion
    }
}
