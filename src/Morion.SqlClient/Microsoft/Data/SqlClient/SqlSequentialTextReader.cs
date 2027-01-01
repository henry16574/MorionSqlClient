// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;

namespace Microsoft.Data.SqlClient
{
    internal sealed class SqlSequentialTextReader : System.IO.TextReader
    {
        private SqlDataReader _reader;  // The SqlDataReader that we are reading data from
        private readonly int _columnIndex;       // The index of out column in the table
        private readonly Encoding _encoding;     // Encoding for this character stream
        private readonly Decoder _decoder;       // Decoder based on the encoding (NOTE: Decoders are stateful as they are designed to process streams of data)
        private byte[] _leftOverBytes;  // Bytes leftover from the last Read() operation - this can be null if there were no bytes leftover
        private int _leftOverByteBufferUsed; //Number of bytes used from _leftOverBytes buffer - will be zero in case of null buffer
        private int _peekedChar;        // The last character that we peeked at (or -1 if we haven't peeked at anything)
        private int _pendingChar;       // Carry slot when decoding a 4-byte UTF-8 supplementary scalar into 1-char output space (or -1 if none)
        private readonly char[] _singleCharBuffer = new char[1];
        private char[] _decodeScratch;
        private Task _currentTask;      // The current async task
        private readonly CancellationTokenSource _disposalTokenSource;    // Used to indicate that a cancellation is requested due to disposal

        internal SqlSequentialTextReader(SqlDataReader reader, int columnIndex, Encoding encoding)
        {
            Debug.Assert(reader != null, "Null reader when creating sequential textreader");
            Debug.Assert(columnIndex >= 0, "Invalid column index when creating sequential textreader");
            Debug.Assert(encoding != null, "Null encoding when creating sequential textreader");

            _reader = reader;
            _columnIndex = columnIndex;
            _encoding = encoding;
            _decoder = encoding.GetDecoder();
            _leftOverBytes = null;
            _peekedChar = -1;
            _pendingChar = -1;
            _currentTask = null;
            _disposalTokenSource = new CancellationTokenSource();
        }

        internal int ColumnIndex => _columnIndex;

        public override int Peek()
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }
            if (IsClosed)
            {
                throw ADP.ObjectDisposed(this);
            }

            if (!HasPeekedChar)
            {
                _peekedChar = Read();
            }

            Debug.Assert(_peekedChar == -1 || ((_peekedChar >= char.MinValue) && (_peekedChar <= char.MaxValue)), $"Bad peeked character: {_peekedChar}");
            return _peekedChar;
        }

        public override int Read()
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }
            if (IsClosed)
            {
                throw ADP.ObjectDisposed(this);
            }

            int readChar = -1;

            // If there is already a peeked char, then return it
            if (HasPeekedChar)
            {
                readChar = _peekedChar;
                _peekedChar = -1;
            }
            else if (HasPendingChar)
            {
                readChar = _pendingChar;
                _pendingChar = -1;
            }
            // If there is data available try to read a char
            else
            {
                int charsRead = InternalRead(_singleCharBuffer, 0, 1);
                if (charsRead == 1)
                {
                    readChar = _singleCharBuffer[0];
                }
            }

            Debug.Assert(readChar == -1 || ((readChar >= char.MinValue) && (readChar <= char.MaxValue)), $"Bad read character: {readChar}");
            return readChar;
        }

        public override int Read(char[] buffer, int index, int count)
        {
            ValidateReadParameters(buffer, index, count);

            if (IsClosed)
            {
                throw ADP.ObjectDisposed(this);
            }
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            int charsRead = 0;
            int charsNeeded = count;
            // Load in peeked char
            if ((charsNeeded > 0) && (HasPeekedChar))
            {
                Debug.Assert((_peekedChar >= char.MinValue) && (_peekedChar <= char.MaxValue), $"Bad peeked character: {_peekedChar}");
                buffer[index + charsRead] = (char)_peekedChar;
                charsRead++;
                charsNeeded--;
                _peekedChar = -1;
            }

            if ((charsNeeded > 0) && (HasPendingChar))
            {
                Debug.Assert((_pendingChar >= char.MinValue) && (_pendingChar <= char.MaxValue), $"Bad pending character: {_pendingChar}");
                buffer[index + charsRead] = (char)_pendingChar;
                charsRead++;
                charsNeeded--;
                _pendingChar = -1;
            }

            // If we need more data (or count == 0 to advance reader to this column), read
            if (charsNeeded > 0 || charsRead == 0)
            {
                charsRead += InternalRead(buffer, index + charsRead, charsNeeded);
            }

            return charsRead;
        }

        public override Task<int> ReadAsync(char[] buffer, int index, int count)
        {
            ValidateReadParameters(buffer, index, count);
            TaskCompletionSource<int> completion = new();

            if (IsClosed)
            {
                completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
            }
            else
            {
                try
                {
                    Task original = Interlocked.CompareExchange<Task>(ref _currentTask, completion.Task, null);
                    if (original != null)
                    {
                        completion.SetException(ADP.ExceptionWithStackTrace(ADP.AsyncOperationPending()));
                    }
                    else
                    {
                        bool completedSynchronously = true;
                        int charsRead = 0;
                        int adjustedIndex = index;
                        int charsNeeded = count;

                        // Load in peeked char
                        if ((HasPeekedChar) && (charsNeeded > 0))
                        {
                            // Take a copy of _peekedChar in case it is cleared during close
                            int peekedChar = _peekedChar;
                            if (peekedChar >= char.MinValue)
                            {
                                Debug.Assert((_peekedChar >= char.MinValue) && (_peekedChar <= char.MaxValue), $"Bad peeked character: {_peekedChar}");
                                buffer[adjustedIndex] = (char)peekedChar;
                                adjustedIndex++;
                                charsRead++;
                                charsNeeded--;
                                _peekedChar = -1;
                            }
                        }

                        if ((HasPendingChar) && (charsNeeded > 0))
                        {
                            int pendingChar = _pendingChar;
                            if (pendingChar >= char.MinValue)
                            {
                                Debug.Assert((pendingChar >= char.MinValue) && (pendingChar <= char.MaxValue), $"Bad pending character: {pendingChar}");
                                buffer[adjustedIndex] = (char)pendingChar;
                                adjustedIndex++;
                                charsRead++;
                                charsNeeded--;
                                _pendingChar = -1;
                            }
                        }

                        if (charsNeeded == 0 && charsRead > 0)
                        {
                            _currentTask = null;
                            if (IsClosed)
                            {
                                completion.SetCanceled();
                            }
                            else
                            {
                                completion.SetResult(charsRead);
                            }
                            return completion.Task;
                        }

                        byte[] byteBuffer = null;
                        bool bufferOwnedByAsyncCallback = false;
                        try
                        {
                            byteBuffer = PrepareByteBuffer(charsNeeded, out int byteBufferUsed, out int targetByteCount);
                            int bytesToRead = Math.Max(0, targetByteCount - byteBufferUsed);
                            bool closedBeforeRead = false;

                            // Permit a 0 byte read in order to advance the reader to the correct column
                            if (bytesToRead > 0 || byteBufferUsed == 0)
                            {
                                SqlDataReader reader = _reader;
                                if (reader != null)
                                {
                                    CancellationToken disposalToken;
                                    try
                                    {
                                        disposalToken = _disposalTokenSource.Token;
                                    }
                                    catch (ObjectDisposedException)
                                    {
                                        closedBeforeRead = true;
                                        disposalToken = CancellationToken.None;
                                    }

                                    int bytesRead = 0;
                                    Task<int> getBytesTask = closedBeforeRead
                                        ? null
                                        : reader.GetBytesAsync(_columnIndex, byteBuffer, byteBufferUsed, bytesToRead, Timeout.Infinite, disposalToken, out bytesRead);
                                    if (closedBeforeRead)
                                    {
                                        // Disposed concurrently before issuing GetBytesAsync.
                                    }
                                    else if (getBytesTask == null)
                                    {
                                        byteBufferUsed += bytesRead;
                                    }
                                    else
                                    {
                                        // We need more data - setup the callback, and mark this as not completed sync
                                        completedSynchronously = false;
                                        bufferOwnedByAsyncCallback = true;
                                        byte[] callbackBuffer = byteBuffer;
                                        getBytesTask.ContinueWith((t) =>
                                        {
                                            try
                                            {
                                                // If we completed but the textreader is closed, then report cancellation
                                                if ((t.Status == TaskStatus.RanToCompletion) && (!IsClosed))
                                                {
                                                    try
                                                    {
                                                        int bytesReadFromStream = t.Result;
                                                        byteBufferUsed += bytesReadFromStream;
                                                        if (byteBufferUsed > 0)
                                                        {
                                                            charsRead += DecodeBytesToChars(callbackBuffer, byteBufferUsed, buffer, adjustedIndex, charsNeeded);
                                                        }
                                                        _currentTask = null;
                                                        completion.SetResult(charsRead);
                                                    }
                                                    catch (Exception ex)
                                                    {
                                                        _currentTask = null;
                                                        completion.SetException(ex);
                                                    }
                                                }
                                                else if (IsClosed)
                                                {
                                                    _currentTask = null;
                                                    completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
                                                }
                                                else if (t.Status == TaskStatus.Faulted)
                                                {
                                                    _currentTask = null;
                                                    if (t.Exception.InnerException is SqlException)
                                                    {
                                                        // ReadAsync can't throw a SqlException, so wrap it in an IOException
                                                        completion.SetException(ADP.ExceptionWithStackTrace(ADP.ErrorReadingFromStream(t.Exception.InnerException)));
                                                    }
                                                    else
                                                    {
                                                        completion.SetException(t.Exception.InnerException);
                                                    }
                                                }
                                                else
                                                {
                                                    _currentTask = null;
                                                    completion.SetCanceled();
                                                }
                                            }
                                            finally
                                            {
                                                ReturnPooledBuffer(callbackBuffer);
                                            }
                                        }, TaskScheduler.Default);
                                    }
                                }
                                else
                                {
                                    // Reader is null, close must have happened in the middle of this read
                                    closedBeforeRead = true;
                                }
                            }
                            else if (IsClosed)
                            {
                                closedBeforeRead = true;
                            }

                            if (completedSynchronously)
                            {
                                if (closedBeforeRead)
                                {
                                    _currentTask = null;
                                    completion.SetException(ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this)));
                                }
                                else
                                {
                                    if (byteBufferUsed > 0)
                                    {
                                        // No more data needed, decode what we have
                                        charsRead += DecodeBytesToChars(byteBuffer, byteBufferUsed, buffer, adjustedIndex, charsNeeded);
                                    }

                                    _currentTask = null;
                                    if (IsClosed)
                                    {
                                        completion.SetCanceled();
                                    }
                                    else
                                    {
                                        completion.SetResult(charsRead);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (!bufferOwnedByAsyncCallback)
                            {
                                ReturnPooledBuffer(byteBuffer);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // In case of any errors, return the faulted task rather than rethrowing so completion.Task is never unobserved.
                    Exception reported = (ex is ObjectDisposedException && IsClosed)
                        ? ADP.ExceptionWithStackTrace(ADP.ObjectDisposed(this))
                        : ex;
                    completion.TrySetException(reported);
                    Interlocked.CompareExchange(ref _currentTask, null, completion.Task);
                }
            }

            return completion.Task;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (!IsClosed)
                {
                    // Set the textreader as closed
                    SetClosed();
                }
                // Safe to call unconditionally: the IsClosed guard above ensures SetClosed()
                // (and thus Cancel()) runs at most once, and CancellationTokenSource.Dispose()
                // is idempotent, so repeated Dispose() calls do not throw.
                _disposalTokenSource.Dispose();

                byte[] leftOver = Interlocked.Exchange(ref _leftOverBytes, null);
                _leftOverByteBufferUsed = 0;
                _pendingChar = -1;
                ReturnPooledBuffer(leftOver);
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Forces the TextReader to act as if it was closed
        /// This does not actually close the stream, read off the rest of the data or dispose this
        /// </summary>
        internal void SetClosed()
        {
            // Idempotent: once closed, _reader is null and _disposalTokenSource may already
            // have been disposed by Dispose(). Calling Cancel() again would throw
            // ObjectDisposedException, so bail out. SqlDataReader can invoke SetClosed()
            // after the consumer has already disposed the text reader.
            if (IsClosed)
            {
                return;
            }

            _disposalTokenSource.Cancel();
            _reader = null;
            _peekedChar = -1;
            _pendingChar = -1;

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

        /// <summary>
        /// Performs the actual reading and converting
        /// NOTE: This assumes that buffer, index and count are all valid, we're not closed (!IsClosed) and that there is data left (IsDataLeft())
        /// </summary>
        /// <param name="buffer"></param>
        /// <param name="index"></param>
        /// <param name="count"></param>
        /// <returns></returns>
        private int InternalRead(char[] buffer, int index, int count)
        {
            Debug.Assert(buffer != null, "Null output buffer");
            Debug.Assert((index >= 0) && (count >= 0) && (index + count <= buffer.Length), $"Bad count: {count} or index: {index}");
            Debug.Assert(!IsClosed, "Can't read while textreader is closed");

            byte[] byteBuffer = null;
            try
            {
                byteBuffer = PrepareByteBuffer(count, out int byteBufferUsed, out int targetByteCount);
                int bytesToRead = Math.Max(0, targetByteCount - byteBufferUsed);
                if (bytesToRead > 0 || byteBufferUsed == 0)
                {
                    byteBufferUsed += _reader.GetBytesInternalSequential(_columnIndex, byteBuffer, byteBufferUsed, bytesToRead);
                }

                if (byteBufferUsed > 0)
                {
                    return DecodeBytesToChars(byteBuffer, byteBufferUsed, buffer, index, count);
                }
                else
                {
                    // Nothing to read, or nothing read
                    return 0;
                }
            }
            catch (SqlException ex)
            {
                // Read can't throw a SqlException - so wrap it in an IOException
                throw ADP.ErrorReadingFromStream(ex);
            }
            finally
            {
                ReturnPooledBuffer(byteBuffer);
            }
        }

        private static void ReturnPooledBuffer(byte[] buffer)
        {
            if (buffer != null && buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Creates a byte array large enough to store all bytes for the characters in the current encoding, then fills it with any leftover bytes
        /// </summary>
        /// <param name="numberOfChars">Number of characters that are to be read</param>
        /// <param name="byteBufferUsed">Number of bytes pre-filled by the leftover bytes</param>
        /// <param name="targetByteCount">Logical byte budget requested for <paramref name="numberOfChars"/></param>
        /// <returns>A byte array of at least <c>Math.Max(targetByteCount, _leftOverByteBufferUsed)</c> bytes, pre-filled with leftover bytes</returns>
        private byte[] PrepareByteBuffer(int numberOfChars, out int byteBufferUsed, out int targetByteCount)
        {
            Debug.Assert(numberOfChars >= 0, "Can't prepare a byte buffer for negative characters");

            byte[] byteBuffer;

            if (numberOfChars == 0)
            {
                byteBuffer = Array.Empty<byte>();
                byteBufferUsed = 0;
                targetByteCount = 0;
            }
            else
            {
                targetByteCount = _encoding.GetMaxByteCount(numberOfChars);
                int rentSize = Math.Max(targetByteCount, _leftOverByteBufferUsed);

                if (_leftOverBytes != null)
                {
                    // Copy over the leftover buffer
                    byteBuffer = ArrayPool<byte>.Shared.Rent(rentSize);
                    Buffer.BlockCopy(_leftOverBytes, 0, byteBuffer, 0, _leftOverByteBufferUsed);
                    byteBufferUsed = _leftOverByteBufferUsed;
                    // Return _leftOverBytes and clean _leftOverBytes reference
                    ArrayPool<byte>.Shared.Return(_leftOverBytes);
                    _leftOverBytes = null;
                    _leftOverByteBufferUsed = 0;
                }
                else
                {
                    byteBuffer = ArrayPool<byte>.Shared.Rent(rentSize);
                    byteBufferUsed = 0;
                }
            }

            return byteBuffer;
        }

        /// <summary>
        /// Decodes the given bytes into characters, and stores the leftover bytes for later use
        /// </summary>
        /// <param name="inBuffer">Buffer of bytes to decode</param>
        /// <param name="inBufferCount">Number of bytes to decode from the inBuffer</param>
        /// <param name="outBuffer">Buffer to write the characters to</param>
        /// <param name="outBufferOffset">Offset to start writing to outBuffer at</param>
        /// <param name="outBufferCount">Maximum number of characters to decode</param>
        /// <returns>The actual number of characters decoded</returns>
        private int DecodeBytesToChars(byte[] inBuffer, int inBufferCount, char[] outBuffer, int outBufferOffset, int outBufferCount)
        {
            Debug.Assert(inBuffer != null, "Null input buffer");
            Debug.Assert((inBufferCount > 0) && (inBufferCount <= inBuffer.Length), $"Bad inBufferCount: {inBufferCount}");
            Debug.Assert(outBuffer != null, "Null output buffer");
            Debug.Assert((outBufferOffset >= 0) && (outBufferCount > 0) && (outBufferOffset + outBufferCount <= outBuffer.Length), $"Bad outBufferCount: {outBufferCount} or outBufferOffset: {outBufferOffset}");

            int bytesUsed;
            int charsRead;
            bool completed;

            if (outBufferCount == 1)
            {
                Debug.Assert(!HasPendingChar, "Should have drained _pendingChar before decoding new bytes");
                char[] scratch = (_decodeScratch ??= new char[2]);
                _decoder.Convert(inBuffer, 0, inBufferCount, scratch, 0, 2, false, out bytesUsed, out int scratchChars, out completed);
                if (scratchChars == 0 && bytesUsed == inBufferCount && _reader != null && _reader.ColumnDataBytesRemaining() == 0)
                {
                    _decoder.Convert(Array.Empty<byte>(), 0, 0, scratch, 0, 2, true, out _, out scratchChars, out completed);
                }
                if (scratchChars > 0)
                {
                    outBuffer[outBufferOffset] = scratch[0];
                    charsRead = 1;
                    if (scratchChars == 2)
                    {
                        _pendingChar = scratch[1];
                    }
                }
                else
                {
                    charsRead = 0;
                }
            }
            else
            {
                _decoder.Convert(inBuffer, 0, inBufferCount, outBuffer, outBufferOffset, outBufferCount, false, out bytesUsed, out charsRead, out completed);
                if (charsRead == 0 && bytesUsed == inBufferCount && _reader != null && _reader.ColumnDataBytesRemaining() == 0)
                {
                    _decoder.Convert(Array.Empty<byte>(), 0, 0, outBuffer, outBufferOffset, outBufferCount, true, out _, out charsRead, out completed);
                }
            }

            // Preserve any unconsumed input bytes for the next Read/ReadAsync call.
            if (bytesUsed < inBufferCount)
            {
                _leftOverByteBufferUsed = inBufferCount - bytesUsed;
                _leftOverBytes = ArrayPool<byte>.Shared.Rent(_leftOverByteBufferUsed);

                Buffer.BlockCopy(inBuffer, bytesUsed, _leftOverBytes, 0, _leftOverByteBufferUsed);
            }
            else
            {
                Debug.Assert(bytesUsed >= inBufferCount, "Converted completed, but not all bytes were used");
                if (_leftOverBytes != null)
                {
                    ArrayPool<byte>.Shared.Return(_leftOverBytes);
                    _leftOverBytes = null;
                    _leftOverByteBufferUsed = 0;
                }
            }

            Debug.Assert(((_reader == null) || (_reader.ColumnDataBytesRemaining() > 0) || (!completed) || (_leftOverBytes == null)), "Stream has run out of data and the decoder finished, but there are leftover bytes");
            Debug.Assert(charsRead > 0, "Converted no chars. Bad encoding?");

            return charsRead;
        }

        /// <summary>
        /// True if this TextReader is supposed to be closed
        /// </summary>
        private bool IsClosed
        {
            get { return (_reader == null); }
        }

        /// <summary>
        /// True if there is a peeked character available
        /// </summary>
        private bool HasPeekedChar
        {
            get { return (_peekedChar >= char.MinValue); }
        }

        /// <summary>
        /// True if there is a decoded carry character waiting to be emitted
        /// </summary>
        private bool HasPendingChar
        {
            get { return (_pendingChar >= char.MinValue); }
        }

        /// <summary>
        /// Checks the parameters passed into a Read() method are valid
        /// </summary>
        /// <param name="buffer"></param>
        /// <param name="index"></param>
        /// <param name="count"></param>
        internal static void ValidateReadParameters(char[] buffer, int index, int count)
        {
            if (buffer == null)
            {
                throw ADP.ArgumentNull(nameof(buffer));
            }
            if (index < 0)
            {
                throw ADP.ArgumentOutOfRange(nameof(index));
            }
            if (count < 0)
            {
                throw ADP.ArgumentOutOfRange(nameof(count));
            }
            try
            {
                if (checked(index + count) > buffer.Length)
                {
                    throw ExceptionBuilder.InvalidOffsetLength();
                }
            }
            catch (OverflowException)
            {
                // If we've overflowed when adding index and count, then they never would have fit into buffer anyway
                throw ExceptionBuilder.InvalidOffsetLength();
            }
        }
    }

    internal sealed class SqlUnicodeEncoding : UnicodeEncoding
    {
        private static readonly SqlUnicodeEncoding s_singletonEncoding = new();

        private SqlUnicodeEncoding() : base(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false)
        { }

        public override Decoder GetDecoder()
        {
            return new SqlUnicodeDecoder();
        }

        public override int GetMaxByteCount(int charCount)
        {
            if (charCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(charCount));
            }
            if (charCount > int.MaxValue / 2)
            {
                throw new ArgumentOutOfRangeException(nameof(charCount));
            }
            // SQL Server never sends a BOM, so we can assume that its 2 bytes per char
            return charCount * 2;
        }

        public static Encoding SqlUnicodeEncodingInstance
        {
            get { return s_singletonEncoding; }
        }

        private sealed class SqlUnicodeDecoder : Decoder
        {
            public override int GetCharCount(byte[] bytes, int index, int count)
            {
                // SQL Server never sends a BOM, so we can assume that its 2 bytes per char
                return count / 2;
            }

            public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
            {
                // This method is required - simply call Convert()
                Convert(bytes, byteIndex, byteCount, chars, charIndex, chars.Length - charIndex, true, out int bytesUsed, out int charsUsed, out bool completed);
                return charsUsed;
            }

            public override void Convert(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, int charCount, bool flush, out int bytesUsed, out int charsUsed, out bool completed)
            {
                // Assume 2 bytes per char and no BOM
                charsUsed = Math.Min(charCount, byteCount / 2);
                bytesUsed = charsUsed * 2;
                completed = (bytesUsed == byteCount);

                ReadOnlySpan<byte> source = bytes.AsSpan(byteIndex, bytesUsed);
                Span<char> destination = chars.AsSpan(charIndex, charsUsed);
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.Cast<byte, char>(source).CopyTo(destination);
                }
                else
                {
                    for (int i = 0; i < destination.Length; i++)
                    {
                        destination[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(i * 2, 2));
                    }
                }
            }
        }
    }
}
