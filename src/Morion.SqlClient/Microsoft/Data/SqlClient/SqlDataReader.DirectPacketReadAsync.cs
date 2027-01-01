// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
#if NET
using System.Diagnostics.CodeAnalysis;
#endif
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {

        private Task<bool> InvokeDirectReadAsync(ReadAsyncCallContext context)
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
                        bool hasMoreData = context._hasMoreData;
                        bool hasReadRowToken = context._hasReadRowToken;
                        TdsOperationStatus opStatus;

                        if (hasReadRowToken)
                        {
                            opStatus = TdsOperationStatus.Done;
                        }
                        else
                        {
                            opStatus = TryReadInternal(true, out hasMoreData);
                            context._hasMoreData = hasMoreData;
                        }

                        if (opStatus == TdsOperationStatus.Done)
                        {
                            if (!hasMoreData || (_commandBehavior & CommandBehavior.SequentialAccess) == CommandBehavior.SequentialAccess)
                            {
                                CompleteDirectReadSync(context, stateObj);
                                return hasMoreData ? ADP.TrueTask : ADP.FalseTask;
                            }

                            if (!hasReadRowToken)
                            {
                                context._hasReadRowToken = true;
                                if (Connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                                {
                                    sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(_snapshot);
                                }
                                _snapshot = null;
                                PrepareAsyncInvocation(useSnapshot: true);
                            }

                            opStatus = TryReadColumn(_metaData.Length - 1, true);
                            if (opStatus == TdsOperationStatus.Done)
                            {
                                CompleteDirectReadSync(context, stateObj);
                                return ADP.TrueTask;
                            }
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
                            CompleteDirectReadSync(context, stateObj);
                            if (inlineErr != null)
                            {
                                return Task.FromException<bool>(inlineErr);
                            }
                            if (inlineCan)
                            {
                                return s_canceledBoolTask;
                            }
                            return inlineRes ? ADP.TrueTask : ADP.FalseTask;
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
                    CompleteDirectReadSync(context, stateObj);
                    return Task.FromException<bool>(ex);
                }
            }
        }

        private void CompleteDirectReadSync(ReadAsyncCallContext context, TdsParserStateObject stateObj)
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

        private void ContinueDirectReadAsync(ReadAsyncCallContext context, Exception faultedException)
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
                                bool hasMoreData = context._hasMoreData;
                                bool hasReadRowToken = context._hasReadRowToken;
                                TdsOperationStatus opStatus;

                                if (hasReadRowToken)
                                {
                                    opStatus = TdsOperationStatus.Done;
                                }
                                else
                                {
                                    opStatus = TryReadInternal(true, out hasMoreData);
                                    context._hasMoreData = hasMoreData;
                                }

                                if (opStatus == TdsOperationStatus.Done)
                                {
                                    if (!hasMoreData || (_commandBehavior & CommandBehavior.SequentialAccess) == CommandBehavior.SequentialAccess)
                                    {
                                        done = true;
                                        result = hasMoreData;
                                        break;
                                    }

                                    if (!hasReadRowToken)
                                    {
                                        context._hasReadRowToken = true;
                                        if (Connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                                        {
                                            sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(_snapshot);
                                        }
                                        _snapshot = null;
                                        PrepareAsyncInvocation(useSnapshot: true);
                                    }

                                    opStatus = TryReadColumn(_metaData.Length - 1, true);
                                    if (opStatus == TdsOperationStatus.Done)
                                    {
                                        done = true;
                                        result = true;
                                        break;
                                    }
                                }

                                if (stateObj._directReadCompletedSync)
                                {
                                    stateObj._directReadCompletedSync = false;
                                    PrepareForAsyncContinuation();
                                    continue;
                                }

                                // Still pending async IO; wait for next callback on this context.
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
        }

        internal sealed class ReadAsyncCallContext : SqlDataReaderAsyncCallContext<bool, CancellationTokenRegistration>, ISniReadCompletion
        {
            internal static readonly Func<Task, object, Task<bool>> s_execute = SqlDataReader.ReadAsyncExecute;

            internal bool _hasMoreData;
            internal bool _hasReadRowToken;
            internal bool _inlineDone;
            internal bool _inlineResult;
            internal Exception _inlineError;
            internal bool _inlineCanceled;
            internal TdsParserStateObject _stateObj;

            internal ReadAsyncCallContext()
            {
            }

            internal override Func<Task, object, Task<bool>> Execute => s_execute;

            public void OnReadCompleted() => Reader?.ContinueDirectReadAsync(this, null);

            public void OnReadFaulted(Exception exception) => Reader?.ContinueDirectReadAsync(this, exception);

            protected override void Clear()
            {
                _inlineDone = false;
                _inlineResult = false;
                _inlineError = null;
                _inlineCanceled = false;
                _stateObj = null;
                base.Clear();
            }

            protected override void AfterCleared(SqlDataReader owner)
            {
                DbConnectionInternal internalConnection = owner?._connection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetDataReaderReadAsyncContext(this);
                }
            }
        }

        internal sealed class IsDBNullAsyncCallContext : SqlDataReaderAsyncCallContext<bool, CancellationTokenRegistration>, ISniReadCompletion
        {
            internal static readonly Func<Task, object, Task<bool>> s_execute = SqlDataReader.IsDBNullAsyncExecute;

            internal int _columnIndex;
            internal bool _inlineDone;
            internal bool _inlineResult;
            internal Exception _inlineError;
            internal bool _inlineCanceled;
            internal TdsParserStateObject _stateObj;

            internal IsDBNullAsyncCallContext() { }

            internal override Func<Task, object, Task<bool>> Execute => s_execute;

            public void OnReadCompleted() => Reader?.ContinueDirectIsDBNullAsync(this, null);

            public void OnReadFaulted(Exception exception) => Reader?.ContinueDirectIsDBNullAsync(this, exception);

            protected override void Clear()
            {
                _inlineDone = false;
                _inlineResult = false;
                _inlineError = null;
                _inlineCanceled = false;
                _stateObj = null;
                base.Clear();
            }

            protected override void AfterCleared(SqlDataReader owner)
            {
                DbConnectionInternal internalConnection = owner?._connection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetDataReaderIsDbNullContext(this);
                }
            }
        }

        internal sealed class HasNextResultAsyncCallContext : SqlDataReaderAsyncCallContext<bool, CancellationTokenRegistration>, ISniReadCompletion
        {
            private static readonly Func<Task, object, Task<bool>> s_execute = SqlDataReader.NextResultAsyncExecute;

            internal bool _inlineDone;
            internal bool _inlineResult;
            internal Exception _inlineError;
            internal bool _inlineCanceled;
            internal TdsParserStateObject _stateObj;

            internal HasNextResultAsyncCallContext() { }

            internal override Func<Task, object, Task<bool>> Execute => s_execute;

            public void OnReadCompleted() => Reader?.ContinueDirectNextResultAsync(this, null);

            public void OnReadFaulted(Exception exception) => Reader?.ContinueDirectNextResultAsync(this, exception);

            protected override void Clear()
            {
                _inlineDone = false;
                _inlineResult = false;
                _inlineError = null;
                _inlineCanceled = false;
                _stateObj = null;
                base.Clear();
            }

            protected override void AfterCleared(SqlDataReader owner)
            {
                DbConnectionInternal internalConnection = owner?._connection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetDataReaderNextResultContext(this);
                }
            }
        }

        private sealed class GetBytesAsyncCallContext : SqlDataReaderAsyncCallContext<int, CancellationTokenSource>
        {
            internal enum OperationMode
            {
                Seek = 0,
                Read = 1
            }

            private static readonly Func<Task, object, Task<int>> s_executeSeek = SqlDataReader.GetBytesAsyncSeekExecute;
            private static readonly Func<Task, object, Task<int>> s_executeRead = SqlDataReader.GetBytesAsyncReadExecute;

            internal int _columnIndex;
            internal byte[] _buffer;
            internal int _index;
            internal int _length;
            internal int _timeout;
            internal CancellationToken _cancellationToken;
            internal CancellationToken _timeoutToken;
            internal int _totalBytesRead;

            internal OperationMode _mode;

            internal GetBytesAsyncCallContext(SqlDataReader reader)
            {
                Reader = reader ?? throw new ArgumentNullException(nameof(reader));
            }

            internal override Func<Task, object, Task<int>> Execute => _mode == OperationMode.Seek ? s_executeSeek : s_executeRead;

            protected override void Clear()
            {
                _buffer = null;
                _cancellationToken = default;
                _timeoutToken = default;
                base.Clear();
            }
        }

        private sealed class GetFieldValueAsyncCallContext<T> : SqlDataReaderAsyncCallContext<T, CancellationTokenRegistration>
        {
            private static readonly Func<Task, object, Task<T>> s_execute = SqlDataReader.GetFieldValueAsyncExecute<T>;

            internal int _columnIndex;

            internal GetFieldValueAsyncCallContext() { }

            internal GetFieldValueAsyncCallContext(SqlDataReader reader, TaskCompletionSource<T> source, CancellationTokenRegistration disposable)
            {
                Set(reader, source, disposable);
            }

            protected override void Clear()
            {
                _columnIndex = -1;
                base.Clear();
            }

            internal override Func<Task, object, Task<T>> Execute => s_execute;
        }

        /// <summary>
        /// Starts the process of executing an async call using an SqlDataReaderAsyncCallContext derived context object.
        /// After this call the context lifetime is handled by BeginAsyncCall ContinueAsyncCall and CompleteAsyncCall AsyncCall methods
        ///
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="context"></param>
        /// <returns></returns>
        private Task<T> InvokeAsyncCall<T>(SqlDataReaderBaseAsyncCallContext<T> context)
        {
            TaskCompletionSource<T> source = context.Source;
            try
            {
                Task<T> task;
                try
                {
                    task = context.Execute(null, context);
                }
                catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                {
                    task = Task.FromException<T>(ex);
                }

                if (task.IsCompleted)
                {
                    CompleteAsyncCall(task, context);
                }
                else
                {
                    task.ContinueWith(
                        continuationAction: SqlDataReaderBaseAsyncCallContext<T>.s_completeCallback,
                        state: context,
                        TaskScheduler.Default
                    );
                }
            }
            catch (AggregateException e)
            {
                source.TrySetException(e.InnerException);
            }
            catch (Exception e)
            {
                source.TrySetException(e);
            }

            // Fall through for exceptions/completing async
            return source.Task;
        }

        /// <summary>
        /// Begins an async call checking for cancellation and then setting up the callback for when data is available
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="context"></param>
        /// <returns></returns>
        private Task<T> ExecuteAsyncCall<T>(AAsyncBaseCallContext<SqlDataReader, T> context)
        {
            // _networkPacketTaskSource could be null if the connection was closed
            // while an async invocation was outstanding.
            TaskCompletionSource<object> completionSource = _stateObj._networkPacketTaskSource;
            if (_cancelAsyncOnCloseRequested || completionSource == null)
            {
                // Cancellation requested due to datareader being closed
                return Task.FromException<T>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }
            else
            {
                return completionSource.Task.ContinueWith(
                    continuationFunction: SqlDataReaderBaseAsyncCallContext<T>.s_executeCallback,
                    state: context,
                    TaskScheduler.Default
                ).Unwrap();
            }
        }

        /// <summary>
        /// When data has become available for an async call it is woken and this method is called.
        /// It will call the async execution func and if a Task is returned indicating more data
        /// is needed it will wait until it is called again when more is available
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="task"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        private Task<T> ContinueAsyncCall<T>(Task task, SqlDataReaderBaseAsyncCallContext<T> context)
        {
            // this function must be an instance function called from the static callback because otherwise a compiler error
            // is caused by accessing the _cancelAsyncOnCloseToken field of a MarshalByRefObject derived class
            if (task.IsFaulted)
            {
                // Somehow the network task faulted - return the exception
                return Task.FromException<T>(task.Exception.InnerException);
            }
            else if (!_cancelAsyncOnCloseRequested)
            {
                TdsParserStateObject stateObj = _stateObj;
                if (stateObj != null)
                {
                    // protect continuations against concurrent
                    // close and cancel
                    lock (stateObj.SyncLock)
                    {
                        if (_stateObj != null)
                        { // reader not closed while we waited for the lock
                            if (task.IsCanceled)
                            {
                                if (_parser != null)
                                {
                                    _parser.State = TdsParserState.Broken; // We failed to respond to attention, we have to quit!
                                    _parser.Connection.BreakConnection();
                                    _parser.ThrowExceptionAndWarning(_stateObj);
                                }
                            }
                            else
                            {
                                if (!IsClosed)
                                {
                                    try
                                    {
                                        return context.Execute(task, context);
                                    }
                                    catch (Exception)
                                    {
                                        CleanupAfterAsyncInvocation();
                                        throw;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            // if stateObj is null, or we closed the connection or the connection was already closed,
            // then mark this operation as cancelled.
            return Task.FromException<T>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
        }

        /// <summary>
        /// When data has been successfully processed for an async call the async func will call this
        /// function to set the result into the task and cleanup the async state ready for another call
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="task"></param>
        /// <param name="context"></param>
        private void CompleteAsyncCall<T>(Task<T> task, SqlDataReaderBaseAsyncCallContext<T> context)
        {
            TaskCompletionSource<T> source = context.Source;
            context.Dispose();

            // If something has forced us to switch to SyncOverAsync mode while in an async task then we need to guarantee that we do the cleanup
            // This avoids us replaying non-replayable data (such as DONE or ENV_CHANGE tokens)
            var stateObj = _stateObj;
            bool ignoreCloseToken = (stateObj != null) && (stateObj._syncOverAsync);
            CleanupAfterAsyncInvocation(ignoreCloseToken);

            Task current = Interlocked.CompareExchange(ref _currentTask, null, source.Task);
            Debug.Assert(current == source.Task, "Should not be able to change the _currentTask while an asynchronous operation is pending");

            if (task.IsFaulted)
            {
                Exception e = task.Exception.InnerException;
                source.TrySetException(e);
            }
            else if (task.IsCanceled)
            {
                source.TrySetCanceled();
            }
            else
            {
                source.TrySetResult(task.Result);
            }
        }

        internal sealed class Snapshot
        {
            public bool _dataReady;
            public bool _haltRead;
            public bool _metaDataConsumed;
            public bool _browseModeInfoConsumed;
            public bool _hasRows;
            public ALTROWSTATUS _altRowStatus;
            public int _nextColumnDataToRead;
            public int _nextColumnHeaderToRead;
            public long _columnDataBytesRead;
            public long _columnDataBytesRemaining;

            public TdsColumnMetadataToken _metadata;
            public TdsAltMetadataCollection _altMetaDataSetCollection;
            public TdsTableName[] _tableNames;

            public SqlSequentialStream _currentStream;
            public SqlSequentialTextReader _currentTextReader;
        }

        private void PrepareAsyncInvocation(bool useSnapshot)
        {
            // if there is already a snapshot, then the previous async command
            // completed with exception or cancellation.  We need to continue
            // with the old snapshot.
            if (useSnapshot)
            {
                Debug.Assert(!_stateObj._asyncReadWithoutSnapshot, "Can't prepare async invocation with snapshot if doing async without snapshots");

                if (_snapshot == null)
                {
                    if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                    {
                        _snapshot = sqlInternalConnection.CachedContexts.TakeDataReaderSnapshot() ?? new Snapshot();
                    }
                    else
                    {
                        _snapshot = new Snapshot();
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

                    // _metadata and _altaMetaDataSetCollection must be Cloned
                    // before they are updated
                    _snapshot._metadata = _metaData;
                    _snapshot._altMetaDataSetCollection = _altMetaDataSetCollection;
                    _snapshot._tableNames = _tableNames;

                    _snapshot._currentStream = _currentStream;
                    _snapshot._currentTextReader = _currentTextReader;

                    _stateObj.SetSnapshot();
                }
            }
            else
            {
                Debug.Assert(_snapshot == null, "Can prepare async invocation without snapshot if there is currently a snapshot");
                _stateObj._asyncReadWithoutSnapshot = true;
            }

            _stateObj._syncOverAsync = false;
            _stateObj._executionContext = ExecutionContext.Capture();
        }

        private void CleanupAfterAsyncInvocation(bool ignoreCloseToken = false)
        {
            var stateObj = _stateObj;
            if (stateObj != null)
            {
                // If close requested cancellation and we have a snapshot, then it will deal with cleaning up
                // NOTE: There are some cases where we wish to ignore the close token, such as when we've read some data that is not replayable (e.g. DONE or ENV_CHANGE token)
                if ((ignoreCloseToken) || (!_cancelAsyncOnCloseRequested) || (stateObj._asyncReadWithoutSnapshot))
                {
                    // Prevent race condition between the DataReader being closed (e.g. when another MARS thread has an error)
                    lock (stateObj.SyncLock)
                    {
                        if (_stateObj != null)
                        { // reader not closed while we waited for the lock
                            CleanupAfterAsyncInvocationInternal(_stateObj);
                            Debug.Assert(_snapshot == null && !_stateObj._asyncReadWithoutSnapshot, "Snapshot not null or async without snapshot still enabled after cleaning async state");
                        }
                    }
                }
            }
        }

        // This function is called directly if calling function already closed the reader, so _stateObj is null,
        // in other cases parameterless version should be called
        private void CleanupAfterAsyncInvocationInternal(TdsParserStateObject stateObj, bool resetNetworkPacketTaskSource = true)
        {
            if (resetNetworkPacketTaskSource)
            {
                stateObj._networkPacketTaskSource = null;
                stateObj._directReadCompletion = null;
                stateObj._directReadCompletedSync = false;
                stateObj.ClearReadCompletion();
            }
            stateObj.ResetSnapshot();
            stateObj._syncOverAsync = true;
            stateObj._executionContext = null;
            stateObj._asyncReadWithoutSnapshot = false;
#if DEBUG
            stateObj._permitReplayStackTraceToDiffer = false;
#endif

            Snapshot snapshot = Interlocked.Exchange(ref _snapshot, null);
            if (snapshot is not null && _connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
            {
                sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(snapshot);
            }
        }

        private void PrepareForAsyncContinuation()
        {
            Debug.Assert(((_snapshot != null) || (_stateObj._asyncReadWithoutSnapshot)), "Can not prepare for an async continuation if no async if setup");
            if (_snapshot != null)
            {
                _sharedState._dataReady = _snapshot._dataReady;
                _haltRead = _snapshot._haltRead;
                _metaDataConsumed = _snapshot._metaDataConsumed;
                _browseModeInfoConsumed = _snapshot._browseModeInfoConsumed;
                _hasRows = _snapshot._hasRows;
                _altRowStatus = _snapshot._altRowStatus;
                _sharedState._nextColumnDataToRead = _snapshot._nextColumnDataToRead;
                _sharedState._nextColumnHeaderToRead = _snapshot._nextColumnHeaderToRead;
                _columnDataBytesRead = _snapshot._columnDataBytesRead;
                _sharedState._columnDataBytesRemaining = _snapshot._columnDataBytesRemaining;

                _metaData = _snapshot._metadata;
                _altMetaDataSetCollection = _snapshot._altMetaDataSetCollection;
                _tableNames = _snapshot._tableNames;

                _currentStream = _snapshot._currentStream;
                _currentTextReader = _snapshot._currentTextReader;

                _stateObj.PrepareReplaySnapshot();
            }

            _stateObj._executionContext = ExecutionContext.Capture();
        }
    }
}
