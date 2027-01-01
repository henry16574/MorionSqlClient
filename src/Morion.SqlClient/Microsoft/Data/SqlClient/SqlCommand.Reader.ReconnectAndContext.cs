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

        // @TODO: This is way too many parameters being shoveled back and forth. We can do better.
        private void RunExecuteReaderTdsSetupReconnectContinuation(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            bool isAsync,
            int timeout,
            bool asyncWrite,
            bool isRetry,
            SqlDataReader ds,
            Task reconnectTask,
            long reconnectionStart,
            TaskCompletionSource<object> completion, // @TODO: I think this can be an untyped TCS.
            ReconnectGate gate,
            bool describeParameterEncryptionRequest)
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

            // @TODO: With an object to pass around we can use the state-based version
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

                    RunExecuteReaderTds(
                        cmdBehavior,
                        runBehavior,
                        returnStream,
                        isAsync,
                        TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart),
                        out Task subTask,
                        asyncWrite,
                        isRetry,
                        ds);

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

        private static void CancelAndDisposeTimeout(CancellationTokenSource timeoutCts, ref int timeoutCtsState)
        {
            if (timeoutCts is not null && Interlocked.CompareExchange(ref timeoutCtsState, 2, 0) == 0)
            {
                timeoutCts.Cancel();
                timeoutCts.Dispose();
            }
        }

        private SqlDataReader RunExecuteReaderWithRetry(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            [CallerMemberName] string method = "") =>
            RetryLogicProvider.Execute(
                this,
                () => RunExecuteReader(cmdBehavior, runBehavior, returnStream, method));

        #endregion

        internal sealed class ExecuteReaderAsyncCallContext
            : AAsyncCallContext<SqlCommand, SqlDataReader, CancellationTokenRegistration>
        {
            public SqlCommand Command => _owner;

            public CommandBehavior CommandBehavior { get; set; }

            public Guid OperationId { get; set; }

            public CancellationToken CancellationToken { get; set; }

            public TaskCompletionSource<SqlDataReader> TaskCompletionSource => _source;

            public void Set(
                SqlCommand command,
                TaskCompletionSource<SqlDataReader> source,
                CancellationTokenRegistration disposable,
                CommandBehavior behavior,
                Guid operationId)
            {
                base.Set(command, source, disposable);
                CommandBehavior = behavior;
                OperationId = operationId;
            }

            protected override void AfterCleared(SqlCommand owner)
            {
                DbConnectionInternal internalConnection = owner?._activeConnection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetCommandExecuteReaderAsyncContext(this);
                }
            }

            protected override void Clear()
            {
                OperationId = Guid.Empty;
                CommandBehavior = CommandBehavior.Default;
                CancellationToken = default;
            }
        }
    }
}
