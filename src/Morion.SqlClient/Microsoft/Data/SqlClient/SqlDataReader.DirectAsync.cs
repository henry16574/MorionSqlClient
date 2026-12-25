// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {
        private Task<bool> InvokeDirectNextResultAsync(HasNextResultAsyncCallContext context)
        {
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj == null)
            {
                context.Dispose();
                Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            lock (stateObj.SyncLock)
            {
                if (_stateObj == null || _cancelAsyncOnCloseRequested)
                {
                    context.Dispose();
                    Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                    return _cancelAsyncOnCloseRequested
                        ? s_canceledBoolTask
                        : Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                }

                PrepareAsyncInvocation(useSnapshot: true);
                context._inlineDone = false;
                context._inlineResult = false;
                context._inlineError = null;
                context._inlineCanceled = false;
                context._stateObj = stateObj;
                stateObj._directReadCompletion = context;
                stateObj._directReadCompletedSync = false;

                try
                {
                    while (true)
                    {
                        if (TryNextResult(out bool more) == TdsOperationStatus.Done)
                        {
                            CompleteDirectBoolReadSync(context, stateObj);
                            return more ? ADP.TrueTask : ADP.FalseTask;
                        }

                        if (stateObj._directReadCompletedSync)
                        {
                            stateObj._directReadCompletedSync = false;
                            PrepareForAsyncContinuation();
                            continue;
                        }

                        if (context._inlineDone)
                        {
                            bool inlineRes = context._inlineResult;
                            Exception inlineErr = context._inlineError;
                            bool inlineCan = context._inlineCanceled;
                            CompleteDirectBoolReadSync(context, stateObj);
                            return ResolveInlineBoolTask(inlineRes, inlineErr, inlineCan);
                        }

                        var source = _parser.MARSOn
                            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                            : new TaskCompletionSource<bool>();
                        context.Source = source;
                        Interlocked.Exchange(ref _currentTask, source.Task);
                        return source.Task;
                    }
                }
                catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                {
                    CompleteDirectBoolReadSync(context, stateObj);
                    return Task.FromException<bool>(ex);
                }
            }
        }

        private void ContinueDirectNextResultAsync(HasNextResultAsyncCallContext context, Exception faultedException)
        {
            TaskCompletionSource<bool> source = null;
            bool done = false;
            bool result = false;
            Exception error = null;
            bool canceled = false;

            TdsParserStateObject lockObj = context._stateObj ?? _stateObj;
            if (lockObj != null)
            {
                lock (lockObj.SyncLock)
                {
                    if (!ReferenceEquals(lockObj._directReadCompletion, context))
                    {
                        return;
                    }
                    source = context.Source;

                    if (faultedException != null)
                    {
                        done = true;
                        error = faultedException;
                    }
                    else if (_cancelAsyncOnCloseRequested)
                    {
                        done = true;
                        canceled = true;
                    }
                    else if (_stateObj != null && !IsClosed)
                    {
                        try
                        {
                            TdsParserStateObject stateObj = _stateObj;
                            stateObj._directReadCompletedSync = false;
                            PrepareForAsyncContinuation();

                            while (true)
                            {
                                if (TryNextResult(out bool more) == TdsOperationStatus.Done)
                                {
                                    done = true;
                                    result = more;
                                    break;
                                }

                                if (stateObj._directReadCompletedSync)
                                {
                                    stateObj._directReadCompletedSync = false;
                                    PrepareForAsyncContinuation();
                                    continue;
                                }

                                return;
                            }
                        }
                        catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                        {
                            done = true;
                            error = ex;
                        }
                    }
                    else
                    {
                        done = true;
                        error = ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError());
                    }

                    if (done && source == null)
                    {
                        context._inlineDone = true;
                        context._inlineResult = result;
                        context._inlineError = error;
                        context._inlineCanceled = canceled;
                        return;
                    }

                    if (done && ReferenceEquals(lockObj._directReadCompletion, context))
                    {
                        lockObj._directReadCompletion = null;
                        lockObj._directReadCompletedSync = false;
                        lockObj.ClearReadCompletion();
                    }
                }
            }
            else
            {
                source = context.Source;
                if (source == null)
                {
                    return;
                }
                done = true;
                error = faultedException ?? ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError());
            }

            if (done)
            {
                CompleteDirectBoolReadAsync(context, source, result, error, canceled);
            }
        }

        private Task<bool> InvokeDirectIsDBNullAsync(IsDBNullAsyncCallContext context)
        {
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj == null)
            {
                context.Dispose();
                Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            lock (stateObj.SyncLock)
            {
                if (_stateObj == null || _cancelAsyncOnCloseRequested)
                {
                    context.Dispose();
                    Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                    return _cancelAsyncOnCloseRequested
                        ? s_canceledBoolTask
                        : Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                }

                PrepareAsyncInvocation(useSnapshot: true);
                context._inlineDone = false;
                context._inlineResult = false;
                context._inlineError = null;
                context._inlineCanceled = false;
                context._stateObj = stateObj;
                stateObj._directReadCompletion = context;
                stateObj._directReadCompletedSync = false;

                try
                {
                    while (true)
                    {
                        if (TryReadColumnHeader(context._columnIndex) == TdsOperationStatus.Done)
                        {
                            bool isNull = _data[context._columnIndex].IsNull;
                            CompleteDirectBoolReadSync(context, stateObj);
                            return isNull ? ADP.TrueTask : ADP.FalseTask;
                        }

                        if (stateObj._directReadCompletedSync)
                        {
                            stateObj._directReadCompletedSync = false;
                            PrepareForAsyncContinuation();
                            continue;
                        }

                        if (context._inlineDone)
                        {
                            bool inlineRes = context._inlineResult;
                            Exception inlineErr = context._inlineError;
                            bool inlineCan = context._inlineCanceled;
                            CompleteDirectBoolReadSync(context, stateObj);
                            return ResolveInlineBoolTask(inlineRes, inlineErr, inlineCan);
                        }

                        var source = _parser.MARSOn
                            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                            : new TaskCompletionSource<bool>();
                        context.Source = source;
                        Interlocked.Exchange(ref _currentTask, source.Task);
                        return source.Task;
                    }
                }
                catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                {
                    CompleteDirectBoolReadSync(context, stateObj);
                    return Task.FromException<bool>(ex);
                }
            }
        }

        private void ContinueDirectIsDBNullAsync(IsDBNullAsyncCallContext context, Exception faultedException)
        {
            TaskCompletionSource<bool> source = null;
            bool done = false;
            bool result = false;
            Exception error = null;
            bool canceled = false;

            TdsParserStateObject lockObj = context._stateObj ?? _stateObj;
            if (lockObj != null)
            {
                lock (lockObj.SyncLock)
                {
                    if (!ReferenceEquals(lockObj._directReadCompletion, context))
                    {
                        return;
                    }
                    source = context.Source;

                    if (faultedException != null)
                    {
                        done = true;
                        error = faultedException;
                    }
                    else if (_cancelAsyncOnCloseRequested)
                    {
                        done = true;
                        canceled = true;
                    }
                    else if (_stateObj != null && !IsClosed)
                    {
                        try
                        {
                            TdsParserStateObject stateObj = _stateObj;
                            stateObj._directReadCompletedSync = false;
                            PrepareForAsyncContinuation();

                            while (true)
                            {
                                if (TryReadColumnHeader(context._columnIndex) == TdsOperationStatus.Done)
                                {
                                    done = true;
                                    result = _data[context._columnIndex].IsNull;
                                    break;
                                }

                                if (stateObj._directReadCompletedSync)
                                {
                                    stateObj._directReadCompletedSync = false;
                                    PrepareForAsyncContinuation();
                                    continue;
                                }

                                return;
                            }
                        }
                        catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                        {
                            done = true;
                            error = ex;
                        }
                    }
                    else
                    {
                        done = true;
                        error = ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError());
                    }

                    if (done && source == null)
                    {
                        context._inlineDone = true;
                        context._inlineResult = result;
                        context._inlineError = error;
                        context._inlineCanceled = canceled;
                        return;
                    }

                    if (done && ReferenceEquals(lockObj._directReadCompletion, context))
                    {
                        lockObj._directReadCompletion = null;
                        lockObj._directReadCompletedSync = false;
                        lockObj.ClearReadCompletion();
                    }
                }
            }
            else
            {
                source = context.Source;
                if (source == null)
                {
                    return;
                }
                done = true;
                error = faultedException ?? ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError());
            }

            if (done)
            {
                CompleteDirectBoolReadAsync(context, source, result, error, canceled);
            }
        }

        private void CompleteDirectBoolReadSync(
            SqlDataReaderAsyncCallContext<bool, CancellationTokenRegistration> context,
            TdsParserStateObject stateObj)
        {
            stateObj._directReadCompletion = null;
            stateObj._directReadCompletedSync = false;
            stateObj.ClearReadCompletion();
            bool ignoreCloseToken = stateObj._syncOverAsync;
            if (ignoreCloseToken || !_cancelAsyncOnCloseRequested || stateObj._asyncReadWithoutSnapshot)
            {
                if (_stateObj != null)
                {
                    CleanupAfterAsyncInvocationInternal(_stateObj);
                }
            }
            Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
            context.Dispose();
        }

        private void CompleteDirectBoolReadAsync(
            SqlDataReaderAsyncCallContext<bool, CancellationTokenRegistration> context,
            TaskCompletionSource<bool> source,
            bool result,
            Exception error,
            bool canceled)
        {
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj != null)
            {
                bool ignoreCloseToken = stateObj._syncOverAsync;
                CleanupAfterAsyncInvocation(ignoreCloseToken);
            }

            if (source != null)
            {
                Interlocked.CompareExchange(ref _currentTask, null, source.Task);
            }
            context.Dispose();

            if (source != null)
            {
                if (error != null)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(
                        static state => state.Source.TrySetException(state.Error),
                        (Source: source, Error: error),
                        preferLocal: false);
                }
                else if (canceled)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(
                        static state => ((TaskCompletionSource<bool>)state).TrySetCanceled(),
                        source,
                        preferLocal: false);
                }
                else
                {
                    source.TrySetResult(result);
                }
            }
        }

        private static Task<bool> ResolveInlineBoolTask(bool result, Exception error, bool canceled)
        {
            if (error != null)
            {
                return Task.FromException<bool>(error);
            }
            if (canceled)
            {
                return s_canceledBoolTask;
            }
            return result ? ADP.TrueTask : ADP.FalseTask;
        }
    }
}
