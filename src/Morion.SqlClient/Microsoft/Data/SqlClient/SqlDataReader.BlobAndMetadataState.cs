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

        // clean remainder bytes for the column off the wire
        private TdsOperationStatus TryResetBlobState()
        {
            Debug.Assert(_stateObj != null, "null state object"); // _parser may be null at this point
            AssertReaderState(requireData: true, permitAsync: true);
            Debug.Assert(_sharedState._nextColumnHeaderToRead <= _metaData.Length, "_sharedState._nextColumnHeaderToRead too large");
            TdsOperationStatus result;
            // If we haven't already entirely read the column
            if (_sharedState._nextColumnDataToRead < _sharedState._nextColumnHeaderToRead)
            {
                if ((_sharedState._nextColumnHeaderToRead > 0) && (_metaData[_sharedState._nextColumnHeaderToRead - 1].MetaType.IsPlp))
                {
                    if (_stateObj._longlen != 0)
                    {
                        result = _stateObj.Parser.TrySkipPlpValue(ulong.MaxValue, _stateObj, out _);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                    if (_streamingXml != null)
                    {
                        SqlStreamingXml localSXml = _streamingXml;
                        _streamingXml = null;
                        localSXml.Close();
                    }
                }
                else if (0 < _sharedState._columnDataBytesRemaining)
                {
                    result = _stateObj.TrySkipLongBytes(_sharedState._columnDataBytesRemaining);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }
#if DEBUG
            else
            {
                Debug.Assert(
                    (_sharedState._columnDataBytesRemaining == 0 || _sharedState._columnDataBytesRemaining == -1),
                    "Haven't read header yet, but column is partially read?"
                );
            }
#endif

            _sharedState._columnDataBytesRemaining = 0;
            _columnDataBytesRead = 0;
            _columnDataCharsRead = 0;
            _columnDataChars = null;
            _columnDataCharsIndex = -1;
            _stateObj.ResetPlpDecoderState();

            return TdsOperationStatus.Done;
        }

        private void CloseActiveSequentialStreamAndTextReader()
        {
            if (_currentStream != null)
            {
                _currentStream.SetClosed();
                _currentStream = null;
            }
            if (_currentTextReader != null)
            {
                _currentTextReader.SetClosed();
                _currentTextReader = null;
            }
        }

        private void RestoreServerSettings(TdsParser parser, TdsParserStateObject stateObj)
        {
            // turn off any set options
            if (parser != null && _resetOptionsString != null)
            {
                // It is possible for this to be called during connection close on a
                // broken connection, so check state first.
                if (parser.State == TdsParserState.OpenLoggedIn)
                {
                    if (SqlClientEventSource.Log.IsCorrelationEnabled())
                    {
                        SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlDataReader.RestoreServerSettings | Info | Correlation | Object Id {0}, Activity Id '{1}'", ObjectID, ActivityCorrelator.Current);
                    }
                    Task executeTask = parser.TdsExecuteSQLBatch(_resetOptionsString, (_command != null) ? _command.CommandTimeout : 0, stateObj, sync: true);
                    Debug.Assert(executeTask == null, "Shouldn't get a task when doing sync writes");

                    // must execute this one synchronously as we can't retry
                    parser.Run(RunBehavior.UntilDone, _command, this, null, stateObj);
                }
                _resetOptionsString = null;
            }
        }

        internal TdsOperationStatus TrySetAltMetaDataSet(TdsColumnMetadataToken metaDataSet, bool metaDataConsumed)
        {
            if (_altMetaDataSetCollection == null)
            {
                _altMetaDataSetCollection = new TdsAltMetadataCollection();
            }
            else if (_snapshot != null && object.ReferenceEquals(_snapshot._altMetaDataSetCollection, _altMetaDataSetCollection))
            {
                _altMetaDataSetCollection = (TdsAltMetadataCollection)_altMetaDataSetCollection.Clone();
            }
            _altMetaDataSetCollection.SetAltMetadata(metaDataSet);
            _metaDataConsumed = metaDataConsumed;
            if (_metaDataConsumed && _parser != null)
            {
                byte b;
                TdsOperationStatus result = _stateObj.TryPeekByte(out b);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                result = TryConsumeOrderAndInfoTokens(_command, orderDataStream: this, ref b);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                _hasRows = IsRowToken(b);
            }
            if (metaDataSet != null)
            {
                if (_data == null || _data.Length < metaDataSet.Length)
                {
                    ReturnBufferArray(canPool: true);
                    _data = RentBufferArray(metaDataSet.Length);
                }
            }
            return TdsOperationStatus.Done;
        }

        private SqlBuffer[] RentBufferArray(int length)
        {
            if (length > 0 && length <= CachedContexts.MaxPooledBufferColumns &&
                _connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
            {
                SqlBuffer[] pooled = sqlInternalConnection.CachedContexts.TakeDataReaderBuffers(length);
                if (pooled != null)
                {
                    return pooled;
                }
            }
            return SqlBuffer.CreateBufferArray(length);
        }

        private void ReturnColumnScratch()
        {
            byte[][] scratch = _columnScratch;
            if (scratch == null)
            {
                return;
            }
            _columnScratch = null;
            for (int i = 0; i < scratch.Length; i++)
            {
                byte[] rented = scratch[i];
                if (rented != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                }
            }
        }

        internal ref byte[] GetColumnScratchSlot(int ordinal)
        {
            byte[][] scratch = _columnScratch;
            if (scratch == null || scratch.Length <= ordinal)
            {
                int newLen = _metaData != null ? Math.Max(_metaData.Length, ordinal + 1) : ordinal + 1;
                byte[][] grown = new byte[newLen][];
                if (scratch != null)
                {
                    Array.Copy(scratch, grown, scratch.Length);
                }
                _columnScratch = grown;
                scratch = grown;
            }
            return ref scratch[ordinal];
        }

        private void ReturnBufferArray(bool canPool)
        {
            ReturnColumnScratch();
            SqlBuffer[] data = _data;
            if (data == null)
            {
                return;
            }
            _data = null;

            if (canPool &&
                data.Length > 0 && data.Length <= CachedContexts.MaxPooledBufferColumns &&
                _connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
            {
                SqlBuffer.Clear(data);
                sqlInternalConnection.CachedContexts.TrySetDataReaderBuffers(data);
            }
        }

        internal static void WaitWithoutAllocatingHandle(Task task)
        {
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
            {
                // Preserve AsyncWaitHandle.WaitOne() wait-only semantics: caller observes exceptions via the task itself.
            }
        }

        private void ClearMetaData()
        {
            _metaData = null;
            _tableNames = null;
            _fieldNameLookup = null;
            _metaDataConsumed = false;
            _browseModeInfoConsumed = false;
        }

        internal TdsOperationStatus TrySetSensitivityClassification(SensitivityClassification sensitivityClassification)
        {
            SensitivityClassification = sensitivityClassification;
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TrySetMetaData(TdsColumnMetadataToken metaData, bool moreInfo)
        {
            _metaData = metaData;

            // get rid of cached metadata info as well
            _tableNames = null;
            if (_metaData != null)
            {
                int requiredLength = metaData.Length;
                if (_data != null && _data.Length == requiredLength)
                {
                    SqlBuffer.Clear(_data);
                }
                else
                {
                    ReturnBufferArray(canPool: true);
                    _data = RentBufferArray(requiredLength);
                }
            }
            else
            {
                ReturnBufferArray(canPool: _parser == null || _parser.State != TdsParserState.Broken);
            }

            _fieldNameLookup = null;

            if (metaData != null)
            {
                // we are done consuming metadata only if there is no moreInfo
                if (!moreInfo)
                {
                    _metaDataConsumed = true;

                    if (_parser != null)
                    {
                        // There is a valid case where parser is null
                        // Peek, and if row token present, set _hasRows true since there is a
                        // row in the result
                        byte b;
                        TdsOperationStatus result = _stateObj.TryPeekByte(out b);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        result = TryConsumeOrderAndInfoTokens(command: null, orderDataStream: null, ref b);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        _hasRows = IsRowToken(b);
                        if (TdsEnums.SQLALTMETADATA == b)
                        {
                            _metaDataConsumed = false;
                        }
                    }
                }
            }
            else
            {
                _metaDataConsumed = false;
            }

            _browseModeInfoConsumed = false;
            return TdsOperationStatus.Done;
        }

        private void SetTimeout(long timeoutMilliseconds)
        {
            // WebData 111653,112003 -- we now set timeouts per operation, not
            // per command (it's not supposed to be a cumulative per command).
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj != null)
            {
                stateObj.SetTimeoutMilliseconds(timeoutMilliseconds);
            }
        }

        private bool HasActiveStreamOrTextReaderOnColumn(int columnIndex)
        {
            bool active = false;

            active |= ((_currentStream != null) && (_currentStream.ColumnIndex == columnIndex));
            active |= ((_currentTextReader != null) && (_currentTextReader.ColumnIndex == columnIndex));

            return active;
        }

        private void CheckMetaDataIsReady()
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }
            if (MetaData == null)
            {
                throw SQL.InvalidRead();
            }
        }

        private void CheckMetaDataIsReady(int columnIndex, bool permitAsync = false)
        {
            if ((!permitAsync) && (_currentTask != null))
            {
                throw ADP.AsyncOperationPending();
            }
            if (MetaData == null)
            {
                throw SQL.InvalidRead();
            }
            if ((columnIndex < 0) || (columnIndex >= _metaData.Length))
            {
                throw ADP.IndexOutOfRange();
            }
        }

        private void CheckDataIsReady()
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }
            Debug.Assert(!_sharedState._dataReady || _metaData != null, "Data is ready, but there is no metadata?");
            if ((!_sharedState._dataReady) || (_metaData == null))
            {
                throw SQL.InvalidRead();
            }
        }

        private void CheckHeaderIsReady(int columnIndex, bool permitAsync = false, [CallerMemberName] string methodName = null)
        {
            if (_isClosed)
            {
                throw ADP.DataReaderClosed(methodName ?? nameof(CheckHeaderIsReady));
            }
            if ((!permitAsync) && (_currentTask != null))
            {
                throw ADP.AsyncOperationPending();
            }
            Debug.Assert(!_sharedState._dataReady || _metaData != null, "Data is ready, but there is no metadata?");
            if ((!_sharedState._dataReady) || (_metaData == null))
            {
                throw SQL.InvalidRead();
            }
            if ((columnIndex < 0) || (columnIndex >= _metaData.Length))
            {
                throw ADP.IndexOutOfRange();
            }
            if ((IsCommandBehavior(CommandBehavior.SequentialAccess)) &&                                          // Only for sequential access
                ((_sharedState._nextColumnHeaderToRead > columnIndex + 1) || (_lastColumnWithDataChunkRead > columnIndex)))
            {  // Read past column
                throw ADP.NonSequentialColumnAccess(columnIndex, Math.Max(_sharedState._nextColumnHeaderToRead - 1, _lastColumnWithDataChunkRead));
            }
        }

        private void CheckDataIsReady(int columnIndex, bool allowPartiallyReadColumn = false, bool permitAsync = false, [CallerMemberName] string methodName = null)
        {
            if (_isClosed)
            {
                throw ADP.DataReaderClosed(methodName ?? nameof(CheckDataIsReady));
            }
            if ((!permitAsync) && (_currentTask != null))
            {
                throw ADP.AsyncOperationPending();
            }
            Debug.Assert(!_sharedState._dataReady || _metaData != null, "Data is ready, but there is no metadata?");
            if ((!_sharedState._dataReady) || (_metaData == null))
            {
                throw SQL.InvalidRead();
            }
            if ((columnIndex < 0) || (columnIndex >= _metaData.Length))
            {
                throw ADP.IndexOutOfRange();
            }
            if ((IsCommandBehavior(CommandBehavior.SequentialAccess)) &&                                    // Only for sequential access
                ((_sharedState._nextColumnDataToRead > columnIndex) || (_lastColumnWithDataChunkRead > columnIndex) ||   // Read past column
                ((!allowPartiallyReadColumn) && (_lastColumnWithDataChunkRead == columnIndex)) ||           // Partially read column
                ((allowPartiallyReadColumn) && (HasActiveStreamOrTextReaderOnColumn(columnIndex)))))
            {      // Has a Stream or TextReader on a partially-read column
                throw ADP.NonSequentialColumnAccess(columnIndex, Math.Max(_sharedState._nextColumnDataToRead, _lastColumnWithDataChunkRead + 1));
            }
        }

        [Conditional("DEBUG")]
        private void AssertReaderState(bool requireData, bool permitAsync, int? columnIndex = null, bool enforceSequentialAccess = false)
        {
            Debug.Assert(!_sharedState._dataReady || _metaData != null, "Data is ready, but there is no metadata?");
            Debug.Assert(permitAsync || _currentTask == null, "Call while async operation is pending");
            Debug.Assert(_metaData != null, "_metaData is null, check MetaData before calling this method");
            Debug.Assert(!requireData || _sharedState._dataReady, "No data is ready to be read");
            if (columnIndex.HasValue)
            {
                Debug.Assert(columnIndex.Value >= 0 && columnIndex.Value < _metaData.Length, "Invalid column index");
                Debug.Assert((!enforceSequentialAccess) || (!IsCommandBehavior(CommandBehavior.SequentialAccess)) || ((_sharedState._nextColumnDataToRead <= columnIndex) && (_lastColumnWithDataChunkRead <= columnIndex)), "Already read past column");
            }
        }

        private static readonly Task<bool> s_syncNextResultPending = Task.FromResult(false);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/NextResultAsync/*' />
        public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
        {
            using (SqlClientEventScope.Create("SqlDataReader.NextResultAsync | API | Object Id {0}", ObjectID))
            using (var registrationHolder = new DisposableTemporaryOnStack<CancellationTokenRegistration>())
            {
                if (IsClosed)
                {
                    return Task.FromException<bool>(ADP.ExceptionWithStackTrace(ADP.DataReaderClosed()));
                }

                if (cancellationToken.CanBeCanceled)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return Task.FromCanceled<bool>(cancellationToken);
                    }
                    registrationHolder.Set(cancellationToken.UnsafeRegister(SqlCommand.s_cancelIgnoreFailure, _command));
                }

                TdsParserStateObject stateObj = _stateObj;
                if (_parser == null || stateObj == null)
                {
                    Task syncOriginal = Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null);
                    if (syncOriginal != null)
                    {
                        return Task.FromException<bool>(ADP.ExceptionWithStackTrace(SQL.PendingBeginXXXExists()));
                    }

                    try
                    {
                        // Check if cancellation due to close is requested (this needs to be done after setting _currentTask)
                        if (_cancelAsyncOnCloseRequested)
                        {
                            return s_canceledBoolTask;
                        }

                        if (TryNextResult(out bool more) == TdsOperationStatus.Done)
                        {
                            return more ? ADP.TrueTask : ADP.FalseTask;
                        }
                    }
                    catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                    {
                        CleanupAfterAsyncInvocation(ignoreCloseToken: _stateObj != null && _stateObj._syncOverAsync);
                        return Task.FromException<bool>(ex);
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                    }
                }

                Task original = Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null);
                if (original != null)
                {
                    return Task.FromException<bool>(ADP.ExceptionWithStackTrace(SQL.PendingBeginXXXExists()));
                }

                // Check if cancellation due to close is requested (this needs to be done after setting _currentTask)
                if (_cancelAsyncOnCloseRequested)
                {
                    Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                    return s_canceledBoolTask;
                }

                HasNextResultAsyncCallContext context = null;
                if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    context = sqlInternalConnection.CachedContexts.TakeDataReaderNextResultContext();
                }
                if (context is null)
                {
                    context = new HasNextResultAsyncCallContext();
                }

                context.SetDirect(this, registrationHolder.Take());
                return InvokeDirectNextResultAsync(context);
            }
        }

        private static Task<bool> NextResultAsyncExecute(Task task, object state)
        {
            HasNextResultAsyncCallContext context = (HasNextResultAsyncCallContext)state;
            if (task != null)
            {
                SqlClientEventSource.Log.TryTraceEvent("SqlDataReader.NextResultAsyncExecute | attempt retry {0}", context.Reader.ObjectID);
                context.Reader.PrepareForAsyncContinuation();
            }

            if (context.Reader.TryNextResult(out bool more) == TdsOperationStatus.Done)
            {
                // completed
                return more ? ADP.TrueTask : ADP.FalseTask;
            }

            return context.Reader.ExecuteAsyncCall(context);
        }

        // NOTE: This will return null if it completed sequentially
        // If this returns null, then you can use bytesRead to see how many bytes were read - otherwise bytesRead should be ignored
        internal Task<int> GetBytesAsync(int columnIndex, byte[] buffer, int index, int length, int timeout, CancellationToken cancellationToken, out int bytesRead)
        {
            AssertReaderState(requireData: true, permitAsync: true, columnIndex: columnIndex, enforceSequentialAccess: true);
            Debug.Assert(IsCommandBehavior(CommandBehavior.SequentialAccess));

            bytesRead = 0;
            if (IsClosed)
            {
                return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.DataReaderClosed()));
            }

            if (_currentTask != null)
            {
                return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
            }

            if (cancellationToken.CanBeCanceled)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
            }

            var context = new GetBytesAsyncCallContext(this)
            {
                _columnIndex = columnIndex,
                _buffer = buffer,
                _index = index,
                _length = length,
                _timeout = timeout,
                _cancellationToken = cancellationToken,
            };

            // Check if we need to skip columns
            Debug.Assert(_sharedState._nextColumnDataToRead <= _lastColumnWithDataChunkRead, "Non sequential access");
            if ((_sharedState._nextColumnHeaderToRead <= _lastColumnWithDataChunkRead) || (_sharedState._nextColumnDataToRead < _lastColumnWithDataChunkRead))
            {
                TaskCompletionSource<int> source = new TaskCompletionSource<int>();
                Task original = Interlocked.CompareExchange(ref _currentTask, source.Task, null);
                if (original != null)
                {
                    source.SetException(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                    return source.Task;
                }

                // Timeout
                CancellationToken timeoutToken = CancellationToken.None;
                CancellationTokenSource timeoutCancellationSource = null;
                if (timeout > 0)
                {
                    timeoutCancellationSource = new CancellationTokenSource();
                    timeoutCancellationSource.CancelAfter(timeout);
                    timeoutToken = timeoutCancellationSource.Token;
                }


                PrepareAsyncInvocation(useSnapshot: true);

                context.Set(this, source, timeoutCancellationSource);
                context._timeoutToken = timeoutToken;

                return InvokeAsyncCall(context);
            }
            else
            {
                // We're already at the correct column, just read the data
                if (Interlocked.CompareExchange(ref _currentTask, s_syncNextResultPending, null) != null)
                {
                    return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                }

                bool handedOffToAsync = false;
                try
                {
                    if (IsClosed)
                    {
                        return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.DataReaderClosed()));
                    }
                    if (_cancelAsyncOnCloseRequested)
                    {
                        return Task.FromCanceled<int>(cancellationToken.IsCancellationRequested ? cancellationToken : new CancellationToken(canceled: true));
                    }

                    context._mode = GetBytesAsyncCallContext.OperationMode.Read;
                    PrepareAsyncInvocation(useSnapshot: false);

                    try
                    {
                        Task<int> readTask = GetBytesAsyncReadDataStage(context, false, out bytesRead);
                        if (readTask != null)
                        {
                            handedOffToAsync = true;
                        }
                        return readTask;
                    }
                    catch
                    {
                        CleanupAfterAsyncInvocation();
                        throw;
                    }
                }
                finally
                {
                    if (!handedOffToAsync)
                    {
                        Interlocked.CompareExchange(ref _currentTask, null, s_syncNextResultPending);
                    }
                }
            }
        }

        private static Task<int> GetBytesAsyncSeekExecute(Task task, object state)
        {
            GetBytesAsyncCallContext context = (GetBytesAsyncCallContext)state;
            SqlDataReader reader = context.Reader;

            Debug.Assert(context._mode == GetBytesAsyncCallContext.OperationMode.Seek, "context.mode must be Seek to check if seeking can resume");

            if (task != null)
            {
                reader.PrepareForAsyncContinuation();
            }

            // Prepare for stateObj timeout
            reader.SetTimeout(reader._defaultTimeoutMilliseconds);

            if (reader.TryReadColumnHeader(context._columnIndex) == TdsOperationStatus.Done)
            {
                // Only once we have read up to where we need to be can we check the cancellation tokens (otherwise we will be in an unknown state)

                if (context._cancellationToken.IsCancellationRequested)
                {
                    // User requested cancellation
                    return Task.FromCanceled<int>(context._cancellationToken);
                }
                else if (context._timeoutToken.IsCancellationRequested)
                {
                    // Timeout
                    return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.IO(SQLMessage.Timeout())));
                }
                else
                {
                    // Up to the correct column - continue to read
                    context._mode = GetBytesAsyncCallContext.OperationMode.Read;
                    reader.SwitchToAsyncWithoutSnapshot();
                    int totalBytesRead;
                    var readTask = reader.GetBytesAsyncReadDataStage(context, true, out totalBytesRead);
                    if (readTask == null)
                    {
                        // Completed synchronously
                        return Task.FromResult<int>(totalBytesRead);
                    }
                    else
                    {
                        return readTask;
                    }
                }
            }
            else
            {
                return reader.ExecuteAsyncCall(context);
            }
        }

        private static Task<int> GetBytesAsyncReadExecute(Task task, object state)
        {
            var context = (GetBytesAsyncCallContext)state;
            SqlDataReader reader = context.Reader;

            Debug.Assert(context._mode == GetBytesAsyncCallContext.OperationMode.Read, "context.mode must be Read to check if read can resume");

            reader.PrepareForAsyncContinuation();

            if (context._cancellationToken.IsCancellationRequested)
            {
                // User requested cancellation
                return Task.FromCanceled<int>(context._cancellationToken);
            }
            else if (context._timeoutToken.IsCancellationRequested)
            {
                // Timeout
                return Task.FromException<int>(ADP.ExceptionWithStackTrace(ADP.IO(SQLMessage.Timeout())));
            }
            else
            {
                // Prepare for stateObj timeout
                reader.SetTimeout(reader._defaultTimeoutMilliseconds);

                int bytesReadThisIteration;
                TdsOperationStatus result = reader.TryGetBytesInternalSequential(
                    context._columnIndex,
                    context._buffer,
                    context._index + context._totalBytesRead,
                    context._length - context._totalBytesRead,
                    out bytesReadThisIteration
                );
                context._totalBytesRead += bytesReadThisIteration;
                Debug.Assert(context._totalBytesRead <= context._length, "Read more bytes than required");

                if (result == TdsOperationStatus.Done)
                {
                    return Task.FromResult<int>(context._totalBytesRead);
                }
                else
                {
                    return reader.ExecuteAsyncCall(context);
                }
            }
        }
    }
}
