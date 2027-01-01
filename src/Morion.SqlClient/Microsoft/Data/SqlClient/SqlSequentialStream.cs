// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;

namespace Microsoft.Data.SqlClient
{
    internal sealed class SqlSequentialStream : Stream
    {
        private SqlDataReader _reader;  // The SqlDataReader that we are reading data from
        private readonly int _columnIndex;       // The index of out column in the table
        private Task _currentTask;      // Holds the current task being processed
        private int _readTimeout;       // Read timeout for this stream in ms (for Stream.ReadTimeout)
        private readonly CancellationTokenSource _disposalTokenSource;    // Used to indicate that a cancellation is requested due to disposal

        internal SqlSequentialStream(SqlDataReader reader, int columnIndex)
        {
            Debug.Assert(reader != null, "Null reader when creating sequential stream");
            Debug.Assert(columnIndex >= 0, "Invalid column index when creating sequential stream");

            _reader = reader;
            _columnIndex = columnIndex;
            _currentTask = null;
            _disposalTokenSource = new CancellationTokenSource();

            // Safely convert the CommandTimeout from seconds to milliseconds
            if ((reader.Command != null) && (reader.Command.CommandTimeout != 0))
            {
                _readTimeout = (int)Math.Min((long)reader.Command.CommandTimeout * 1000L, (long)int.MaxValue);
            }
            else
            {
                _readTimeout = Timeout.Infinite;
            }
        }

        public override bool CanRead => (_reader != null) && (!_reader.IsClosed);

        public override bool CanSeek => false;

        public override bool CanTimeout => true;

        public override bool CanWrite => false;

        public override void Flush()
        { }

        public override long Length => throw ADP.NotSupported();

        public override long Position
        {
            get => throw ADP.NotSupported();
            set => throw ADP.NotSupported();
        }

        public override int ReadTimeout
        {
            get => _readTimeout;
            set
            {
                if ((value > 0) || (value == Timeout.Infinite))
                {
                    _readTimeout = value;
                }
                else
                {
                    throw ADP.ArgumentOutOfRange(nameof(value));
                }
            }
        }

        internal int ColumnIndex => _columnIndex;

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateReadParameters(buffer, offset, count);
            if (!CanRead)
            {
                throw ADP.ObjectDisposed(this);
            }
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            try
            {
                return _reader.GetBytesInternalSequential(_columnIndex, buffer, offset, count, _readTimeout);
            }
            catch (SqlException ex)
            {
                // Stream.Read() can't throw a SqlException - so wrap it in an IOException
                throw ADP.ErrorReadingFromStream(ex);
            }
        }


        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateReadParameters(buffer, offset, count);

            TaskCompletionSource<int> completion = new();
            if (!CanRead)
            {
                completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
            }
            else
            {
                CancellationTokenSource combinedTokenSource = null;
                bool combinedTokenOwnedByContinuation = false;
                try
                {
                    Task original = Interlocked.CompareExchange<Task>(ref _currentTask, completion.Task, null);
                    if (original != null)
                    {
                        completion.SetException(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                    }
                    else
                    {
                        // Set up a combined cancellation token for both the user's and our disposal tokens
                        CancellationToken disposalToken;
                        CancellationToken effectiveToken;
                        try
                        {
                            disposalToken = _disposalTokenSource.Token;
                            if (!cancellationToken.CanBeCanceled)
                            {
                                // Users token is not cancellable - just use ours
                                combinedTokenSource = _disposalTokenSource;
                                effectiveToken = disposalToken;
                            }
                            else
                            {
                                // Setup registrations from user and disposal token to cancel the combined token
                                combinedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposalToken);
                                effectiveToken = combinedTokenSource.Token;
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            Interlocked.CompareExchange(ref _currentTask, null, completion.Task);
                            completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
                            return completion.Task;
                        }

                        int bytesRead = 0;
                        Task<int> getBytesTask = null;
                        SqlDataReader reader = _reader;
                        if ((reader != null) && (!cancellationToken.IsCancellationRequested) && (!disposalToken.IsCancellationRequested))
                        {
                            getBytesTask = reader.GetBytesAsync(_columnIndex, buffer, offset, count, _readTimeout, effectiveToken, out bytesRead);
                        }

                        if (getBytesTask == null)
                        {
                            Interlocked.CompareExchange(ref _currentTask, null, completion.Task);
                            if (cancellationToken.IsCancellationRequested)
                            {
                                completion.SetCanceled(cancellationToken);
                            }
                            else if (!CanRead)
                            {
                                completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
                            }
                            else
                            {
                                completion.SetResult(bytesRead);
                            }
                        }
                        else
                        {
                            CancellationTokenSource ctsForContinuation = combinedTokenSource;
                            getBytesTask.ContinueWith((t) =>
                            {
                                Interlocked.CompareExchange(ref _currentTask, null, completion.Task);
                                // If we completed, but _reader is null (i.e. the stream is closed), then report cancellation
                                if ((t.Status == TaskStatus.RanToCompletion) && (CanRead))
                                {
                                    completion.SetResult((int)t.Result);
                                }
                                else if (t.Status == TaskStatus.Faulted)
                                {
                                    if (t.Exception.InnerException is SqlException)
                                    {
                                        // Stream.ReadAsync() can't throw a SqlException - so wrap it in an IOException
                                        completion.SetException(ADP.ExceptionWithStackTrace(ADP.ErrorReadingFromStream(t.Exception.InnerException)));
                                    }
                                    else
                                    {
                                        completion.SetException(t.Exception.InnerException);
                                    }
                                }
                                else if (!CanRead)
                                {
                                    completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
                                }
                                else if (cancellationToken.IsCancellationRequested)
                                {
                                    completion.SetCanceled(cancellationToken);
                                }
                                else
                                {
                                    completion.SetCanceled();
                                }

                                if (ctsForContinuation != _disposalTokenSource)
                                {
                                    ctsForContinuation.Dispose();
                                }
                            }, TaskScheduler.Default);
                            combinedTokenOwnedByContinuation = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    // In case of any errors, return the faulted task rather than rethrowing so completion.Task is never unobserved.
                    Exception reported = (ex is ObjectDisposedException && !CanRead)
                        ? ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this))
                        : ex;
                    completion.TrySetException(reported);
                    Interlocked.CompareExchange(ref _currentTask, null, completion.Task);
                }
                finally
                {
                    if (!combinedTokenOwnedByContinuation && combinedTokenSource != null && combinedTokenSource != _disposalTokenSource)
                    {
                        combinedTokenSource.Dispose();
                    }
                }
            }

            return completion.Task;
        }

        public override long Seek(long offset, System.IO.SeekOrigin origin)
        {
            throw ADP.NotSupported();
        }

        public override void SetLength(long value)
        {
            throw ADP.NotSupported();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw ADP.NotSupported();
        }

        /// <summary>
        /// Forces the stream to act as if it was closed (i.e. CanRead=false and Read() throws)
        /// This does not actually close the stream, read off the rest of the data or dispose this
        /// </summary>
        internal void SetClosed()
        {
            // Idempotent: once closed, _reader is null and _disposalTokenSource may already
            // have been disposed by Dispose(). Calling Cancel() again would throw
            // ObjectDisposedException, so bail out. SqlDataReader can invoke SetClosed()
            // after the consumer has already disposed the stream.
            if (_reader == null)
            {
                return;
            }

            _disposalTokenSource.Cancel();
            _reader = null;

            // Wait for pending task without allocating a kernel WaitHandle.
            Task currentTask = _currentTask;
            if (currentTask != null)
            {
                try
                {
                    currentTask.GetAwaiter().GetResult();
                }
                catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                {
                    // Preserve wait-only semantics: caller observes errors via the pending ReadAsync task.
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_reader != null)
                {
                    // Set the stream as closed
                    SetClosed();
                }
                // Safe to call unconditionally: the _reader != null guard above ensures SetClosed()
                // (and thus Cancel()) runs at most once, and CancellationTokenSource.Dispose()
                // is idempotent, so repeated Dispose() calls do not throw.
                _disposalTokenSource.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Checks the parameters passed into a Read() method are valid
        /// </summary>
        /// <param name="buffer"></param>
        /// <param name="offset"></param>
        /// <param name="count"></param>
        internal static void ValidateReadParameters(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
            {
                throw ADP.ArgumentNull(nameof(buffer));
            }
            if (offset < 0)
            {
                throw ADP.ArgumentOutOfRange(nameof(offset));
            }
            if (count < 0)
            {
                throw ADP.ArgumentOutOfRange(nameof(count));
            }
            try
            {
                if (checked(offset + count) > buffer.Length)
                {
                    throw ExceptionBuilder.InvalidOffsetLength();
                }
            }
            catch (OverflowException)
            {
                // If we've overflowed when adding offset and count, then they never would have fit into buffer anyway
                throw ExceptionBuilder.InvalidOffsetLength();
            }
        }

#if NETFRAMEWORK
        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback callback, object state)
        {
            if (!CanRead)
            {
                // This is checked in ReadAsync - but its a better for the user if it throw here instead of having to wait for EndRead
                throw ADP.ObjectDisposed(this);
            }

            Task readTask = ReadAsync(buffer, offset, count, CancellationToken.None);
            if (callback != null)
            {
                readTask.ContinueWith(t => callback(t), TaskScheduler.Default);
            }
            return readTask;
        }

        public override int EndRead(IAsyncResult asyncResult)
        {
            if (asyncResult == null)
            {
                throw ADP.ArgumentNull("asyncResult");
            }

            // Wait for the task to complete - this will also cause any exceptions to be thrown
            Task<int> readTask = (Task<int>)asyncResult;
            try
            {
                readTask.Wait();
            }
            catch (AggregateException ex)
            {
                throw ex.InnerException;
            }

            return readTask.Result;
        }
#else
        public override IAsyncResult BeginRead(
            byte[] array,
            int offset,
            int count,
            AsyncCallback asyncCallback,
            object asyncState)
        {
            Task<int> readTask = ReadAsync(array, offset, count, CancellationToken.None);
            return TaskToAsyncResult.Begin(readTask, asyncCallback, asyncState);
        }

        public override int EndRead(IAsyncResult asyncResult) =>
            TaskToAsyncResult.End<int>(asyncResult);
#endif
    }
}
