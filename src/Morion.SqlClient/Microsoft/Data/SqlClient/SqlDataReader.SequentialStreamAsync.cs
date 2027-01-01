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

        private Task<int> GetBytesAsyncReadDataStage(GetBytesAsyncCallContext context, bool isContinuation, out int bytesRead)
        {
            Debug.Assert(context._mode == GetBytesAsyncCallContext.OperationMode.Read, "context.Mode must be Read to read data");

            _lastColumnWithDataChunkRead = context._columnIndex;
            TaskCompletionSource<int> source = null;

            // Prepare for stateObj timeout
            SetTimeout(_defaultTimeoutMilliseconds);

            // Try to read without any continuations (all the data may already be in the stateObj's buffer)
            TdsOperationStatus filledBuffer = context.Reader.TryGetBytesInternalSequential(
                context._columnIndex,
                context._buffer,
                context._index + context._totalBytesRead,
                context._length - context._totalBytesRead,
                out bytesRead
            );
            context._totalBytesRead += bytesRead;
            Debug.Assert(context._totalBytesRead <= context._length, "Read more bytes than required");

            if (filledBuffer != TdsOperationStatus.Done)
            {
                // This will be the 'state' for the callback
                if (!isContinuation)
                {
                    // This is the first async operation which is happening - setup the _currentTask and timeout
                    Debug.Assert(context.Source == null, "context._source should not be non-null when trying to change to async");
                    source = new TaskCompletionSource<int>();
                    Task original = Interlocked.CompareExchange(ref _currentTask, source.Task, s_syncNextResultPending);
                    if (!ReferenceEquals(original, s_syncNextResultPending))
                    {
                        original = Interlocked.CompareExchange(ref _currentTask, source.Task, null);
                        if (original != null)
                        {
                            CleanupAfterAsyncInvocation();
                            source.SetException(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                            return source.Task;
                        }
                    }
                    context.Source = source;
                    // Check if cancellation due to close is requested (this needs to be done after setting _currentTask)
                    if (_cancelAsyncOnCloseRequested)
                    {
                        TaskCompletionSource<object> pendingNetworkTcs = _stateObj?._networkPacketTaskSource;
                        if (pendingNetworkTcs != null && !pendingNetworkTcs.Task.IsCompleted)
                        {
                            _ = pendingNetworkTcs.Task.ContinueWith(
                                static (_, state) =>
                                {
                                    var completionContext = (GetBytesAsyncCallContext)state;
                                    completionContext.Reader.CompleteCanceledGetBytesAsyncRead(completionContext.Source);
                                },
                                state: context,
                                CancellationToken.None,
                                TaskContinuationOptions.None,
                                TaskScheduler.Default);
                            return source.Task;
                        }

                        CompleteCanceledGetBytesAsyncRead(source);
                        return source.Task;
                    }

                    // Timeout
                    Debug.Assert(context._timeoutToken == CancellationToken.None, "TimeoutToken is set when GetBytesAsyncReadDataStage is not a continuation");
                    if (context._timeout > 0)
                    {
                        CancellationTokenSource timeoutCancellationSource = new CancellationTokenSource();
                        timeoutCancellationSource.CancelAfter(context._timeout);
                        Debug.Assert(context.Disposable is null, "setting context.disposable would lose the previous disposable");
                        context.Disposable = timeoutCancellationSource;
                        context._timeoutToken = timeoutCancellationSource.Token;
                    }
                }

                Task<int> retryTask = ExecuteAsyncCall(context);
                if (isContinuation)
                {
                    // Let the caller handle cleanup/completing
                    return retryTask;
                }
                else
                {
                    Debug.Assert(context.Source != null, "context._source should not be null when continuing");
                    // setup for cleanup/completing
                    retryTask.ContinueWith(
                        continuationAction: SqlDataReaderBaseAsyncCallContext<int>.s_completeCallback,
                        state: context,
                        TaskScheduler.Default
                    );
                    return source.Task;
                }
            }

            if (!isContinuation)
            {
                // If this is the first async op, we need to cleanup
                CleanupAfterAsyncInvocation();
            }
            // Completed synchronously, return null
            return null;
        }

        private void CompleteCanceledGetBytesAsyncRead(TaskCompletionSource<int> tcs)
        {
            try
            {
                CleanupAfterAsyncInvocation(ignoreCloseToken: true);
            }
            finally
            {
                Interlocked.CompareExchange(ref _currentTask, null, tcs.Task);
                tcs.TrySetCanceled();
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/ReadAsync/*' />
        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            using (SqlClientEventScope.Create("SqlDataReader.ReadAsync | API | Object Id {0}", ObjectID))
            using (var registrationHolder = new DisposableTemporaryOnStack<CancellationTokenRegistration>())
            {
                if (IsClosed)
                {
                    return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.DataReaderClosed()));
                }

                // Register first to catch any already expired tokens to be able to trigger cancellation event.
                if (cancellationToken.CanBeCanceled)
                {
                    registrationHolder.Set(cancellationToken.UnsafeRegister(SqlCommand.s_cancelIgnoreFailure, _command));
                }

                // If user's token is canceled, return a canceled task
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled<bool>(cancellationToken);
                }

                Task original = Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null);
                if (original != null)
                {
                    return Task.FromException<bool>(ADP.ExceptionWithStackTrace(SQL.PendingBeginXXXExists()));
                }

                bool handoffToAsync = false;
                try
                {
                    // Check if cancellation due to close is requested (this needs to be done after setting _currentTask)
                    if (_cancelAsyncOnCloseRequested)
                    {
                        return s_canceledBoolTask;
                    }

                    if (_parser == null || _stateObj == null)
                    {
                        return ADP.FalseTask;
                    }

                    // These variables will be captured in moreFunc so that we can skip searching for a row token once one has been read
                    bool rowTokenRead = false;
                    bool more = false;

                    if (_fastReadPendingRowBuffer)
                    {
                        _fastReadPendingRowBuffer = false;
                        rowTokenRead = true;
                        more = true;
                    }
                    else
                    {
                        // Shortcut, do we have enough data to immediately do the ReadAsync?
                        try
                        {
                            // First, check if we can finish reading the current row
                            // NOTE: If we are in SingleRow mode and we've read that single row (i.e. _haltRead == true), then skip the shortcut
                            if ((!_haltRead) && ((!_sharedState._dataReady) || (WillHaveEnoughData(_metaData.Length - 1))))
                            {
#if DEBUG
                                try
                                {
                                    _stateObj._shouldHaveEnoughData = true;
#endif
                                    if (_sharedState._dataReady)
                                    {
                                        // Clean off current row
                                        CleanPartialReadReliable();
                                    }

                                    // If there a ROW token ready (as well as any metadata for the row)
                                    if (_stateObj.IsRowTokenReady())
                                    {
                                        // Read the ROW token
                                        TdsOperationStatus result = TryReadInternal(true, out more);
                                        Debug.Assert(result == TdsOperationStatus.Done, "Should not have run out of data");

                                        rowTokenRead = true;
                                        if (more)
                                        {
                                            // Sequential mode, nothing left to do
                                            if (IsCommandBehavior(CommandBehavior.SequentialAccess))
                                            {
                                                return ADP.TrueTask;
                                            }
                                            // For non-sequential, check if we can read the row data now
                                            else if (WillHaveEnoughData(_metaData.Length - 1))
                                            {
                                                // Read row data
                                                result = TryReadColumn(_metaData.Length - 1, setTimeout: true);
                                                Debug.Assert(result == TdsOperationStatus.Done, "Should not have run out of data");
                                                return ADP.TrueTask;
                                            }
                                        }
                                        else
                                        {
                                            // No data left, return
                                            return ADP.FalseTask;
                                        }
                                    }
#if DEBUG
                                }
                                finally
                                {
                                    _stateObj._shouldHaveEnoughData = false;
                                }
#endif
                            }
                        }
                        catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                        {
                            return Task.FromException<bool>(ex);
                        }
                    }

                    ReadAsyncCallContext context = null;
                    if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                    {
                        context = sqlInternalConnection.CachedContexts.TakeDataReaderReadAsyncContext();
                    }
                    if (context is null)
                    {
                        context = new ReadAsyncCallContext();
                    }

                    Debug.Assert(context.Reader == null && context.Source == null && context.Disposable == default, "cached ReadAsyncCallContext was not properly disposed");

                    context.SetDirect(this, registrationHolder.Take());
                    context._hasMoreData = more;
                    context._hasReadRowToken = rowTokenRead;

                    handoffToAsync = true;
                    return InvokeDirectReadAsync(context);
                }
                finally
                {
                    if (!handoffToAsync)
                    {
                        Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                    }
                }
            }
        }

        private static Task<bool> ReadAsyncExecute(Task task, object state)
        {
            var context = (ReadAsyncCallContext)state;
            SqlDataReader reader = context.Reader;
            ref bool hasMoreData = ref context._hasMoreData;
            ref bool hasReadRowToken = ref context._hasReadRowToken;

            if (task != null)
            {
                reader.PrepareForAsyncContinuation();
            }

            if (hasReadRowToken || (reader.TryReadInternal(true, out hasMoreData) == TdsOperationStatus.Done))
            {
                // If there are no more rows, or this is Sequential Access, then we are done
                if (!hasMoreData || (reader._commandBehavior & CommandBehavior.SequentialAccess) == CommandBehavior.SequentialAccess)
                {
                    // completed
                    return hasMoreData ? ADP.TrueTask : ADP.FalseTask;
                }
                else
                {
                    // First time reading the row token - update the snapshot
                    if (!hasReadRowToken)
                    {
                        hasReadRowToken = true;
                        if (reader.Connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                        {
                            sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(reader._snapshot);
                        }

                        reader._snapshot = null;
                        reader.PrepareAsyncInvocation(useSnapshot: true);
                    }

                    // if non-sequentialaccess then read entire row before returning
                    TdsOperationStatus result = reader.TryReadColumn(reader._metaData.Length - 1, true);
                    if (result == TdsOperationStatus.Done)
                    {
                        // completed
                        return ADP.TrueTask;
                    }
                }
            }

            return reader.ExecuteAsyncCall(context);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/IsDBNullAsync/*' />
        public override Task<bool> IsDBNullAsync(int i, CancellationToken cancellationToken)
        {
            try
            {
                CheckHeaderIsReady(columnIndex: i);
            }
            catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
            {
                return Task.FromException<bool>(ex);
            }

            // Shortcut - if there are no issues and the data is already read, then just return the value
            if ((_sharedState._nextColumnHeaderToRead > i) && (!cancellationToken.IsCancellationRequested) && (_currentTask == null) && (!_cancelAsyncOnCloseRequested))
            {
                var data = _data;
                if (data != null)
                {
                    return data[i].IsNull ? ADP.TrueTask : ADP.FalseTask;
                }
                else
                {
                    // Reader was closed between the CheckHeaderIsReady and accessing _data - throw closed exception
                    return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.DataReaderClosed()));
                }
            }
            else
            {
                // Throw if there is any current task
                if (_currentTask != null)
                {
                    return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                }

                // If user's token is canceled, return a canceled task
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromCanceled<bool>(cancellationToken);
                }

                // Shortcut - if we have enough data, then run sync
                using (var registrationHolder = new DisposableTemporaryOnStack<CancellationTokenRegistration>())
                {
                    // Setup and check for pending task before touching _stateObj / _sharedState
                    Task original = Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null);
                    if (original != null)
                    {
                        return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                    }

                    bool handoffToAsync = false;
                    try
                    {
                        // Check if cancellation due to close is requested (this needs to be done after setting _currentTask)
                        if (_cancelAsyncOnCloseRequested)
                        {
                            return s_canceledBoolTask;
                        }

                        if (_parser == null || _stateObj == null)
                        {
                            return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                        }

                        try
                        {
                            if (WillHaveEnoughData(i, headerOnly: true))
                            {
#if DEBUG
                                try
                                {
                                    _stateObj._shouldHaveEnoughData = true;
#endif
                                    SetTimeout(_defaultTimeoutMilliseconds);
                                    if (TryReadColumnHeader(i) != TdsOperationStatus.Done)
                                    {
                                        throw SQL.SynchronousCallMayNotPend();
                                    }
                                    return _data[i].IsNull ? ADP.TrueTask : ADP.FalseTask;
#if DEBUG
                                }
                                finally
                                {
                                    _stateObj._shouldHaveEnoughData = false;
                                }
#endif
                            }
                        }
                        catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                        {
                            return Task.FromException<bool>(ex);
                        }

                        // Setup cancellations
                        if (cancellationToken.CanBeCanceled)
                        {
                            registrationHolder.Set(cancellationToken.UnsafeRegister(SqlCommand.s_cancelIgnoreFailure, _command));
                        }

                        IsDBNullAsyncCallContext context = null;
                        if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                        {
                            context = sqlInternalConnection.CachedContexts.TakeDataReaderIsDbNullContext();
                        }
                        if (context is null)
                        {
                            context = new IsDBNullAsyncCallContext();
                        }

                        Debug.Assert(context.Reader == null && context.Source == null && context.Disposable == default, "cached ISDBNullAsync context not properly disposed");

                        context.SetDirect(this, registrationHolder.Take());
                        context._columnIndex = i;

                        handoffToAsync = true;
                        return InvokeDirectIsDBNullAsync(context);
                    }
                    finally
                    {
                        if (!handoffToAsync)
                        {
                            Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                        }
                    }
                }
            }
        }

        private static Task<bool> IsDBNullAsyncExecute(Task task, object state)
        {
            IsDBNullAsyncCallContext context = (IsDBNullAsyncCallContext)state;
            SqlDataReader reader = context.Reader;

            if (task != null)
            {
                reader.PrepareForAsyncContinuation();
            }

            TdsOperationStatus result = reader.TryReadColumnHeader(context._columnIndex);
            if (result == TdsOperationStatus.Done)
            {
                return reader._data[context._columnIndex].IsNull ? ADP.TrueTask : ADP.FalseTask;
            }
            else
            {
                return reader.ExecuteAsyncCall(context);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetFieldValueAsync/*' />
        public override Task<T> GetFieldValueAsync<T>(int i, CancellationToken cancellationToken)
        {
            try
            {
                CheckDataIsReady(columnIndex: i);

                // Shortcut - if there are no issues and the data is already read, then just return the value
                if ((!IsCommandBehavior(CommandBehavior.SequentialAccess)) && (_sharedState._nextColumnDataToRead > i) && (!cancellationToken.IsCancellationRequested) && (_currentTask == null) && (!_cancelAsyncOnCloseRequested))
                {
                    var data = _data;
                    var metaData = _metaData;
                    if ((data != null) && (metaData != null))
                    {
                        return Task.FromResult<T>(GetFieldValueFromSqlBufferInternal<T>(data[i], metaData[i], isAsync: false));
                    }
                    else
                    {
                        // Reader was closed between the CheckDataIsReady and accessing _data/_metaData - throw closed exception
                        return Task.FromException<T>(ADP.ExceptionWithStackTrace(ADP.DataReaderClosed()));
                    }
                }
            }
            catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
            {
                return Task.FromException<T>(ex);
            }

            // Throw if there is any current task
            if (_currentTask != null)
            {
                return Task.FromException<T>(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
            }

            // If user's token is canceled, return a canceled task
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            // Setup and check for pending task before touching _stateObj / _sharedState
            Task claimOriginal = Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null);
            if (claimOriginal != null)
            {
                return Task.FromException<T>(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
            }

            bool handoffToAsync = false;
            try
            {
                // Check if cancellation due to close is requested (this needs to be done after setting _currentTask)
                if (_cancelAsyncOnCloseRequested)
                {
                    var canceled = new TaskCompletionSource<T>();
                    canceled.SetCanceled();
                    return canceled.Task;
                }

                if (_parser == null || _stateObj == null)
                {
                    return Task.FromException<T>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                }

                // Shortcut - if we have enough data, then run sync
                try
                {
                    if (WillHaveEnoughData(i))
                    {
#if DEBUG
                        try
                        {
                            _stateObj._shouldHaveEnoughData = true;
#endif
                            bool forStreaming = typeof(T) == typeof(XmlReader) || typeof(T) == typeof(TextReader) || typeof(T) == typeof(Stream);
                            TdsOperationStatus readRes = TryReadColumn(i, setTimeout: false, forStreaming: forStreaming);
                            if (readRes != TdsOperationStatus.Done)
                            {
                                throw SQL.SynchronousCallMayNotPend();
                            }
                            return Task.FromResult(GetFieldValueFromSqlBufferInternal<T>(_data[i], _metaData[i], isAsync: true));
#if DEBUG
                        }
                        finally
                        {
                            _stateObj._shouldHaveEnoughData = false;
                        }
#endif
                    }
                }
                catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                {
                    return Task.FromException<T>(ex);
                }

                using (var registrationHolder = new DisposableTemporaryOnStack<CancellationTokenRegistration>())
                {
                    // Setup cancellations while still holding s_syncNextResultPending sentinel so a throw
                    // from Register or PrepareAsyncInvocation never strands an uncompleted source.Task.
                    if (cancellationToken.CanBeCanceled)
                    {
                        registrationHolder.Set(cancellationToken.UnsafeRegister(SqlCommand.s_cancelIgnoreFailure, _command));
                    }

                    // Check if cancellation due to close is requested
                    if (_cancelAsyncOnCloseRequested)
                    {
                        var canceled = new TaskCompletionSource<T>();
                        canceled.SetCanceled();
                        return canceled.Task;
                    }

                    TaskCompletionSource<T> source = new TaskCompletionSource<T>();
                    PrepareAsyncInvocation(useSnapshot: true);

                    GetFieldValueAsyncCallContext<T> context = new GetFieldValueAsyncCallContext<T>(this, source, registrationHolder.Take());
                    context._columnIndex = i;

                    Interlocked.Exchange(ref _currentTask, source.Task);
                    handoffToAsync = true;

                    if (_cancelAsyncOnCloseRequested)
                    {
                        CleanupAfterAsyncInvocation(ignoreCloseToken: _stateObj != null && _stateObj._syncOverAsync);
                        Interlocked.CompareExchange(ref _currentTask, null, source.Task);
                        context.Dispose();
                        source.SetCanceled();
                        return source.Task;
                    }

                    return InvokeAsyncCall(context);
                }
            }
            finally
            {
                if (!handoffToAsync)
                {
                    Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                }
            }
        }

        private static Task<T> GetFieldValueAsyncExecute<T>(Task task, object state)
        {
            GetFieldValueAsyncCallContext<T> context = (GetFieldValueAsyncCallContext<T>)state;
            SqlDataReader reader = context.Reader;
            int columnIndex = context._columnIndex;
            if (task != null)
            {
                reader.PrepareForAsyncContinuation();
            }

            if (typeof(T) == typeof(Stream) || typeof(T) == typeof(TextReader) || typeof(T) == typeof(XmlReader))
            {
                if (reader.IsCommandBehavior(CommandBehavior.SequentialAccess) && reader._sharedState._dataReady)
                {
                    bool internalReadSuccess = reader.TryReadColumnInternal(context._columnIndex, readHeaderOnly: true) == TdsOperationStatus.Done;

                    if (internalReadSuccess)
                    {
                        return Task.FromResult<T>(reader.GetFieldValueFromSqlBufferInternal<T>(reader._data[columnIndex], reader._metaData[columnIndex], isAsync: true));
                    }
                    else
                    {
                        return reader.ExecuteAsyncCall(context);
                    }
                }
            }

            TdsOperationStatus result = reader.TryReadColumn(columnIndex, setTimeout: false);
            if (result == TdsOperationStatus.Done)
            {
                return Task.FromResult<T>(reader.GetFieldValueFromSqlBufferInternal<T>(reader._data[columnIndex], reader._metaData[columnIndex], isAsync: false));
            }
            else
            {
                return reader.ExecuteAsyncCall(context);
            }
        }

#if DEBUG

        internal void CompletePendingReadWithSuccess(bool resetForcePendingReadsToWait)
        {
            var stateObj = _stateObj;
            if (stateObj != null)
            {
                stateObj.CompletePendingReadWithSuccess(resetForcePendingReadsToWait);
            }
        }

        internal void CompletePendingReadWithFailure(int errorCode, bool resetForcePendingReadsToWait)
        {
            var stateObj = _stateObj;
            if (stateObj != null)
            {
                stateObj.CompletePendingReadWithFailure(errorCode, resetForcePendingReadsToWait);
            }
        }

#endif

        internal abstract class SqlDataReaderBaseAsyncCallContext<T> : AAsyncBaseCallContext<SqlDataReader, T>
        {
            internal static readonly Action<Task<T>, object> s_completeCallback = CompleteAsyncCallCallback;

            internal static readonly Func<Task, object, Task<T>> s_executeCallback = ExecuteAsyncCallCallback;

            protected SqlDataReaderBaseAsyncCallContext()
            {
            }

            protected SqlDataReaderBaseAsyncCallContext(SqlDataReader owner, TaskCompletionSource<T> source)
            {
                Set(owner, source);
            }

            internal abstract Func<Task, object, Task<T>> Execute { get; }

            internal SqlDataReader Reader { get => _owner; set => _owner = value; }

            public TaskCompletionSource<T> Source { get => _source; set => _source = value; }

            private static Task<T> ExecuteAsyncCallCallback(Task task, object state)
            {
                SqlDataReaderBaseAsyncCallContext<T> context = (SqlDataReaderBaseAsyncCallContext<T>)state;
                return context.Reader.ContinueAsyncCall(task, context);
            }

            private static void CompleteAsyncCallCallback(Task<T> task, object state)
            {
                SqlDataReaderBaseAsyncCallContext<T> context = (SqlDataReaderBaseAsyncCallContext<T>)state;
                context.Reader.CompleteAsyncCall(task, context);
            }
        }

        internal abstract class SqlDataReaderAsyncCallContext<T, TDisposable> : SqlDataReaderBaseAsyncCallContext<T>
            where TDisposable : IDisposable
        {
            private TDisposable _disposable;

            public TDisposable Disposable { get => _disposable; set => _disposable = value; }

            public void Set(SqlDataReader owner, TaskCompletionSource<T> source, TDisposable disposable)
            {
                base.Set(owner, source);
                _disposable = disposable;
            }

            public void SetDirect(SqlDataReader owner, TDisposable disposable)
            {
                base.SetWithoutSource(owner);
                _disposable = disposable;
            }

            protected override void DisposeCore()
            {
                TDisposable copy = _disposable;
                _disposable = default;
                copy?.Dispose();
            }
        }
    }
}
