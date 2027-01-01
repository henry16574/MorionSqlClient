// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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

        // @TODO: Sort args, drop TDS from name
        // @TODO: Restructure to make this the common method for sync and async methods (not InternalExecuteNonQuery)
        private Task RunExecuteNonQueryTds(string methodName, bool isAsync, int timeout, bool asyncWrite)
        {
            Debug.Assert(!asyncWrite || isAsync, "AsyncWrite should be always accompanied by Async");

            bool processFinallyBlock = true;
            try
            {
                // @TODO: I suspect the reconnect and re-run process is used extensively through the code. We can likely factor this out.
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

                        // Basically, this RunExecuteNonQueryTds onto the end of the reconnection
                        RunExecuteNonQueryTdsSetupReconnnectContinuation(
                            methodName,
                            isAsync,
                            timeout,
                            asyncWrite,
                            reconnectTask,
                            reconnectionStart,
                            completion,
                            gate);
                        return completion.Task;
                    }
                    else
                    {
                        AsyncHelper.WaitForCompletion(
                            reconnectTask,
                            timeout,
                            static () => throw SQL.CR_ReconnectTimeout());
                        timeout = TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart);
                    }
                }

                if (asyncWrite)
                {
                    _activeConnection.AddWeakReference(this, SqlReferenceCollection.CommandTag);
                }

                GetStateObject();

                // We just send over the raw text with no annotation - no parameters are sent over,
                // no data reader is returned.
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.RunExecuteNonQueryTds | Info | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command executed as SQLBATCH, Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);

                Task executeTask = _stateObj.Parser.TdsExecuteSQLBatch(
                    CommandText,
                    timeout,
                    _stateObj,
                    sync: true);
                Debug.Assert(executeTask is null, "Shouldn't get a task when doing sync writes");

                if (isAsync)
                {
                    _activeConnection.GetOpenTdsConnection(methodName).IncrementAsyncCount();
                }
                else
                {
                    Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                    TdsOperationStatus result = _stateObj.Parser.TryRun(
                        RunBehavior.UntilDone,
                        cmdHandler: this,
                        dataStream: null,
                        bulkCopyHandler: null,
                        _stateObj,
                        out _);

                    if (result is not TdsOperationStatus.Done)
                    {
                        throw SQL.SynchronousCallMayNotPend();
                    }
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);
                throw;
            }
            finally
            {
                if (processFinallyBlock && !isAsync)
                {
                    // When executing Async, we need to keep the _stateObj alive...
                    PutStateObject();
                }
            }

            return null;
        }

        /// <remarks>
        /// Since we use CompareExchange, we cannot make the reconnect success continuation static.
        /// Thus, we cannot use the "WithState" continuation helper. If this was part of
        /// RunExecuteNonQueryTds, we would be allocating the lambda each time. So, we make this a
        /// separate method.
        /// </remarks>
        // @TODO: Sort args, fix name
        private void RunExecuteNonQueryTdsSetupReconnnectContinuation(
            string methodName,
            bool isAsync,
            int timeout,
            bool asyncWrite,
            Task reconnectTask,
            long reconnectionStart,
            TaskCompletionSource<object> completion,
            ReconnectGate gate)
        {
            CancellationTokenSource timeoutCts = null;
            int timeoutCtsState = 0; // 0 = active, 1 = delay completed & disposed, 2 = caller claimed cancel/dispose
            if (timeout > 0)
            {
                timeoutCts = new CancellationTokenSource();
                Task.Delay(TimeSpan.FromSeconds(timeout), timeoutCts.Token)
                    .ContinueWith(
                        task =>
                        {
                            try
                            {
                                if (!task.IsCanceled && gate.TrySetTimeout(SQL.CR_ReconnectTimeout()))
                                {
                                    Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                                }
                            }
                            finally
                            {
                                if (Interlocked.CompareExchange(ref timeoutCtsState, 1, 0) == 0)
                                {
                                    timeoutCts.Dispose();
                                }
                            }
                        },
                        cancellationToken: CancellationToken.None,
                        continuationOptions: TaskContinuationOptions.ExecuteSynchronously,
                        scheduler: TaskScheduler.Default);
            }

            AsyncHelper.ContinueTask(
                reconnectTask,
                completion,
                onSuccess: () =>
                {
                    if (!gate.TryClaimExecution())
                    {
                        if (!completion.Task.IsCanceled)
                        {
                            Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                        }
                        Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                        CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);
                        return;
                    }

                    Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                    CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);

                    Task subTask = RunExecuteNonQueryTds(
                        methodName,
                        isAsync,
                        TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart),
                        asyncWrite);

                    if (subTask is null)
                    {
                        completion.TrySetResult(null);
                    }
                    else
                    {
                        AsyncHelper.ContinueTaskWithState(
                            subTask,
                            completion,
                            state: completion,
                            onSuccess: static state => ((TaskCompletionSource<object>)state).TrySetResult(null));
                    }
                },
                onFailure: _ =>
                {
                    gate.MarkTerminated();
                    if (!completion.Task.IsCanceled)
                    {
                        Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    }
                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                    CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);
                },
                onCancellation: () =>
                {
                    gate.MarkTerminated();
                    if (!completion.Task.IsCanceled)
                    {
                        Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    }
                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                    CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);
                });
        }

        #endregion

        internal sealed class ExecuteNonQueryAsyncCallContext
            : AAsyncCallContext<SqlCommand, int, CancellationTokenRegistration>
        {
            public CancellationToken CancellationToken { get; set; }

            public SqlCommand Command => _owner;

            public Guid OperationId { get; set; }

            public TaskCompletionSource<int> TaskCompletionSource => _source;

            public void Set(
                SqlCommand command,
                TaskCompletionSource<int> source,
                CancellationTokenRegistration disposable,
                Guid operationId)
            {
                base.Set(command, source, disposable);
                OperationId = operationId;
            }

            protected override void AfterCleared(SqlCommand owner)
            {
                DbConnectionInternal internalConnection = owner?._activeConnection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetCommandExecuteNonQueryAsyncContext(this);
                }
            }

            protected override void Clear()
            {
                OperationId = Guid.Empty;
                CancellationToken = default;
            }
        }
    }
}
