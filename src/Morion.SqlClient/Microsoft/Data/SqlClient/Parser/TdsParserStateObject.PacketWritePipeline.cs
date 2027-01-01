// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;


namespace Microsoft.Data.SqlClient.Parser
{
    internal abstract partial class TdsParserStateObject
    {

        private Task WriteSni(bool canAccumulate)
        {
            Debug.Assert(Parser.Connection._parserLock.ThreadMayHaveLock, "Thread is writing without taking the connection lock");
            bool mustClearBuffer = TrySetBufferSecureStrings();
            Task task;

            if (!mustClearBuffer && _parser.State == TdsParserState.OpenLoggedIn && !_parser.MARSOn && SupportsDirectIo)
            {
                task = SNIWriteDirect(canAccumulate, out _, callerHasConnectionLock: true);
            }
            else
            {
                // Prepare packet, and write to packet.
                PacketHandle packet = GetResetWritePacket(_outBytesUsed);
                if (mustClearBuffer || _parser.State == TdsParserState.OpenNotLoggedIn)
                {
                    SetPacketClearOnRelease(packet);
                }

                SetPacketData(packet, _outBuff, _outBytesUsed);
                if (mustClearBuffer)
                {
                    _outBuff.AsSpan(0, _outBytesUsed).Clear();
                }

                task = SNIWritePacket(packet, out _, canAccumulate, callerHasConnectionLock: true);
            }

            // Check to see if the timeout has occurred.  This time out code is special case code to allow BCP writes to timeout. Eventually we should make all writes timeout.
            if (_bulkCopyOpperationInProgress && 0 == GetTimeoutRemaining())
            {
                _parser.Connection.ThreadHasParserLockForClose = true;
                try
                {
                    Debug.Assert(_parser.Connection != null, "SqlConnectionInternalTds handler can not be null at this point.");
                    AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
                    _bulkCopyWriteTimeout = true;
                    SendAttention();
                    _parser.ProcessPendingAck(this);
                    ThrowExceptionAndWarning();
                }
                finally
                {
                    _parser.Connection.ThreadHasParserLockForClose = false;
                }
            }

            // Special case logic for encryption removal.
            if (_parser.State == TdsParserState.OpenNotLoggedIn &&
                (_parser.EncryptionOptions & EncryptionOptions.OPTIONS_MASK) == EncryptionOptions.LOGIN)
            {
                // If no error occurred, and we are Open but not logged in, and
                // our encryptionOption state is login, remove the SSL Provider.
                // We only need encrypt the very first packet of the login message to the server.

                // We wanted to encrypt entire login channel, but there is
                // currently no mechanism to communicate this.  Removing encryption post 1st packet
                // is a hard-coded agreement between client and server.  We need some mechanism or
                // common change to be able to make this change in a non-breaking fashion.
                _parser.RemoveEncryption();                        // Remove the SSL Provider.
                _parser.EncryptionOptions = EncryptionOptions.OFF | (_parser.EncryptionOptions & ~EncryptionOptions.OPTIONS_MASK); // Turn encryption off.

                // Since this packet was associated with encryption, dispose and re-create.
                ClearAllWritePackets();
            }

            SniWriteStatisticsAndTracing();

            ResetBuffer();

            AssertValidState();
            return task;
        }

        internal Task WaitForAccumulatedWrites()
        {
            // Checked for stored exceptions
            Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                throw delayedException;
            }
#pragma warning restore 420

            if (_asyncWriteCount == 0)
            {
                return null;
            }

            _writeCompletionSource = _parser.MARSOn
                ? new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)
                : new TaskCompletionSource<object>();
            Task task = _writeCompletionSource.Task;

            // Ensure that _writeCompletionSource is set before checking state
            Interlocked.MemoryBarrier();

            // Now that we have set _writeCompletionSource, check if parser is closed or broken
            if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
            {
                throw ADP.ClosedConnectionError();
            }

            // Check for stored exceptions
            delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                throw delayedException;
            }

            // If there are no outstanding writes, see if we can shortcut and return null
            if ((_asyncWriteCount == 0) && ((!task.IsCompleted) || (task.Exception == null)))
            {
                task = null;
            }

            return task;
        }

        internal int AsyncWriteCount => _asyncWriteCount;

        internal ValueTask<bool> WaitForWriteWindowValueTask(int maxInFlight, int resumeAt)
        {
            if (_delayedWriteAsyncCallbackException != null)
            {
                Exception delayed = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                if (delayed != null)
                {
                    return ValueTask.FromException<bool>(delayed);
                }
            }

            if (_asyncWriteCount < maxInFlight)
            {
                return new ValueTask<bool>(true);
            }

            _writeWakeThreshold = resumeAt;
            ValueTask<bool> vt = _writeCompletion.Arm(runContinuationsAsynchronously: _parser.MARSOn);
            Interlocked.MemoryBarrier();

            Exception delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                _writeWakeThreshold = 0;
                _writeCompletion.TryDisarmOrGetFault(out _);
                return ValueTask.FromException<bool>(delayedException);
            }

            int remainingWrites = _asyncWriteCount;
            if (remainingWrites == 0)
            {
                _writeWakeThreshold = 0;
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    _writeCompletion.TryDisarmOrGetFault(out Exception fault);
                    Exception writeException = fault
                        ?? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                        ?? ADP.ClosedConnectionError();
                    return ValueTask.FromException<bool>(writeException);
                }

                _writeCompletion.CompleteSuccess();
            }
            else if (remainingWrites <= resumeAt && _parser.State != TdsParserState.Closed && _parser.State != TdsParserState.Broken)
            {
                _writeWakeThreshold = 0;
                _writeCompletion.CompleteSuccess();
            }

            return vt;
        }

        internal ValueTask<bool> WaitForAccumulatedWritesValueTask()
        {
            Exception delayedException = _delayedWriteAsyncCallbackException != null
                ? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                : null;
            if (delayedException != null)
            {
                return ValueTask.FromException<bool>(delayedException);
            }

            if (_asyncWriteCount == 0)
            {
                return new ValueTask<bool>(true);
            }

            _writeWakeThreshold = 0;
            ValueTask<bool> vt = _writeCompletion.Arm(runContinuationsAsynchronously: _parser.MARSOn);
            Interlocked.MemoryBarrier();

            delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
            if (delayedException != null)
            {
                _writeCompletion.TryDisarmOrGetFault(out _);
                return ValueTask.FromException<bool>(delayedException);
            }

            if (_asyncWriteCount == 0)
            {
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    _writeCompletion.TryDisarmOrGetFault(out Exception fault);
                    Exception writeException = fault
                        ?? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                        ?? ADP.ClosedConnectionError();
                    return ValueTask.FromException<bool>(writeException);
                }

                _writeCompletion.CompleteSuccess();
            }

            return vt;
        }

        internal ValueTask<bool> WritePacketValueTaskAsync(byte flushMode, bool canAccumulate = false)
        {
            if (_parser._asyncWrite && _parser.State == TdsParserState.OpenLoggedIn && !_parser.MARSOn && SupportsDirectIo && !_cancelled)
            {
                if (_outBytesUsed == (_outputHeaderLen + BinaryPrimitives.ReadInt32LittleEndian(_outBuff.AsSpan(_outputHeaderLen)))
                    && _outputPacketCount == 0
                    && !_bulkCopyOpperationInProgress
                    || _outBytesUsed == _outputHeaderLen && _outputPacketCount == 0)
                {
                    return new ValueTask<bool>(true);
                }

                if (!TrySetBufferSecureStrings())
                {
                    byte status;
                    byte packetNumber = _outputPacketNumber;
                    if (TdsEnums.HARDFLUSH == flushMode)
                    {
                        status = TdsEnums.ST_EOM;
                        ResetPacketCounters();
                    }
                    else
                    {
                        status = TdsEnums.ST_BATCH;
                        _outputPacketNumber++;
                        _outputPacketCount++;
                    }

                    _outBuff[0] = _outputMessageType;
                    _outBuff[1] = status;
                    _outBuff[2] = (byte)(_outBytesUsed >> 8);
                    _outBuff[3] = (byte)(_outBytesUsed & 0xff);
                    _outBuff[4] = 0;
                    _outBuff[5] = 0;
                    _outBuff[6] = packetNumber;
                    _outBuff[7] = 0;

                    _parser.CheckResetConnection(this);
                    return WriteSniDirectValueTaskAsync(canAccumulate);
                }
            }

            Task t = WritePacket(flushMode, canAccumulate);
            return t == null ? new ValueTask<bool>(true) : AwaitWriteTaskAsValueTask(t);
        }

        private void CheckBulkCopyWriteTimeout()
        {
            if (_bulkCopyOpperationInProgress && 0 == GetTimeoutRemaining())
            {
                _parser.Connection.ThreadHasParserLockForClose = true;
                try
                {
                    Debug.Assert(_parser.Connection != null, "SqlConnectionInternalTds handler can not be null at this point.");
                    AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
                    _bulkCopyWriteTimeout = true;
                    SendAttention();
                    _parser.ProcessPendingAck(this);
                    ThrowExceptionAndWarning();
                }
                finally
                {
                    _parser.Connection.ThreadHasParserLockForClose = false;
                }
            }
        }

        private ValueTask<bool> WriteSniDirectValueTaskAsync(bool canAccumulate)
        {
            Exception delayedException = _delayedWriteAsyncCallbackException != null
                ? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                : null;
            if (delayedException != null)
            {
                throw delayedException;
            }

            CheckBulkCopyWriteTimeout();

            _writeCompletionSource = null;

            // Increment before initiating async direct write to avoid race if callback fires immediately.
            byte[] buffToSend = _outBuff;
            int bytesToSend = _outBytesUsed;
            Interlocked.Increment(ref _asyncWriteCount);
            uint sniError = WritePacketAsyncDirect(buffToSend, bytesToSend);
            if (sniError == TdsEnums.SNI_SUCCESS_IO_PENDING)
            {
                _outBuff = RentSpareOutBuffer(buffToSend.Length);
                SniWriteStatisticsAndTracing();
                ResetBuffer();
                AssertValidState();
                CheckBulkCopyWriteTimeout();
                if (canAccumulate)
                {
                    return new ValueTask<bool>(true);
                }

                _writeWakeThreshold = 0;
                ValueTask<bool> vt = _writeCompletion.Arm(runContinuationsAsynchronously: _parser.MARSOn);
                Interlocked.MemoryBarrier();

                delayedException = Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null);
                if (delayedException != null)
                {
                    _writeCompletion.TryDisarmOrGetFault(out _);
                    throw delayedException;
                }

                if (_asyncWriteCount == 0)
                {
                    if (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)
                    {
                        _writeCompletion.TryDisarmOrGetFault(out Exception fault);
                        throw fault
                            ?? Interlocked.Exchange(ref _delayedWriteAsyncCallbackException, null)
                            ?? ADP.ClosedConnectionError();
                    }

                    _writeCompletion.CompleteSuccess();
                }

                return vt;
            }

            int remaining = Interlocked.Decrement(ref _asyncWriteCount);
            if (sniError == TdsEnums.SNI_SUCCESS)
            {
                _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                SniWriteStatisticsAndTracing();
                ResetBuffer();
                AssertValidState();
                CheckBulkCopyWriteTimeout();
                if (!canAccumulate && remaining > 0)
                {
                    return WaitForAccumulatedWritesValueTask();
                }
                return new ValueTask<bool>(true);
            }

            AddError(_parser.ProcessSNIError(this));
            ThrowExceptionAndWarning(callerHasConnectionLock: true, asyncClose: false);
            return new ValueTask<bool>(true);
        }

        internal ValueTask<bool> WriteByteArrayValueTaskAsync(byte[] b, int len, int offsetBuffer, bool canAccumulate = true)
        {
            if (!_parser._asyncWrite)
            {
                WriteByteArray(b, len, offsetBuffer, canAccumulate);
                return new ValueTask<bool>(true);
            }

            int remaining = len;
            int offset = offsetBuffer;
            int room = _outBuff.Length - _outBytesUsed;
            if (remaining <= room)
            {
                Buffer.BlockCopy(b, offset, _outBuff, _outBytesUsed, remaining);
                _outBytesUsed += remaining;
                return new ValueTask<bool>(true);
            }

            return WriteByteArrayValueTaskSlowAsync(b, remaining, offset, canAccumulate);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> WriteByteArrayValueTaskSlowAsync(byte[] b, int len, int offset, bool canAccumulate)
        {
            while (len > 0)
            {
                int room = _outBuff.Length - _outBytesUsed;
                if (len <= room)
                {
                    Buffer.BlockCopy(b, offset, _outBuff, _outBytesUsed, len);
                    _outBytesUsed += len;
                    break;
                }

                Buffer.BlockCopy(b, offset, _outBuff, _outBytesUsed, room);
                offset += room;
                _outBytesUsed += room;
                len -= room;

                // Sliding-window pipeline: keep up to 4 packets in flight, resume at 2.
                if (canAccumulate)
                {
                    await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: true).ConfigureAwait(false);
                    if (_asyncWriteCount >= 4)
                    {
                        await WaitForWriteWindowValueTask(4, 2).ConfigureAwait(false);
                    }
                }
                else
                {
                    await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: false).ConfigureAwait(false);
                }
            }

            return true;
        }

        internal ValueTask<bool> WriteStringUtf16ValueTaskAsync(string value, bool canAccumulate = true)
        {
            if (value.Length == 0)
            {
                return new ValueTask<bool>(true);
            }

            if (!_parser._asyncWrite)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(value.AsSpan());
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int room = _outBuff.Length - _outBytesUsed;
                    int toCopy = Math.Min(bytes.Length - offset, room);
                    bytes.Slice(offset, toCopy).CopyTo(_outBuff.AsSpan(_outBytesUsed, toCopy));
                    _outBytesUsed += toCopy;
                    offset += toCopy;
                    if (offset < bytes.Length)
                    {
                        WritePacket(TdsEnums.SOFTFLUSH, canAccumulate);
                    }
                }
                return new ValueTask<bool>(true);
            }

            int byteLen = value.Length * 2;
            int avail = _outBuff.Length - _outBytesUsed;
            if (byteLen <= avail)
            {
                MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(_outBuff.AsSpan(_outBytesUsed, byteLen));
                _outBytesUsed += byteLen;
                return new ValueTask<bool>(true);
            }

            return WriteStringUtf16ValueTaskSlowAsync(value, canAccumulate);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> WriteStringUtf16ValueTaskSlowAsync(string value, bool canAccumulate)
        {
            int byteOffset = 0;
            int totalBytes = value.Length * 2;
            while (byteOffset < totalBytes)
            {
                int room = _outBuff.Length - _outBytesUsed;
                int toCopy = Math.Min(totalBytes - byteOffset, room);
                MemoryMarshal.AsBytes(value.AsSpan()).Slice(byteOffset, toCopy).CopyTo(_outBuff.AsSpan(_outBytesUsed, toCopy));
                _outBytesUsed += toCopy;
                byteOffset += toCopy;
                if (byteOffset < totalBytes)
                {
                    if (canAccumulate)
                    {
                        await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: true).ConfigureAwait(false);
                        if (_asyncWriteCount >= 4)
                        {
                            await WaitForWriteWindowValueTask(4, 2).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await WritePacketValueTaskAsync(TdsEnums.SOFTFLUSH, canAccumulate: false).ConfigureAwait(false);
                    }
                }
            }

            return true;
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<bool> AwaitWriteTaskAsValueTask(Task t)
        {
            await t.ConfigureAwait(false);
            return true;
        }

        // Takes in a single byte and writes it to the buffer.  If the buffer is full, it is flushed
        // and then the buffer is re-initialized in flush() and then the byte is put in the buffer.
        internal void WriteByte(byte b)
        {
            Debug.Assert(_outBytesUsed <= _outBuff.Length, "ERROR - TDSParser: _outBytesUsed > _outBuff.Length");

            // check to make sure we haven't used the full amount of space available in the buffer, if so, flush it
            if (_outBytesUsed == _outBuff.Length)
            {
                WritePacket(TdsEnums.SOFTFLUSH, canAccumulate: true);
            }
            // set byte in buffer and increment the counter for number of bytes used in the out buffer
            _outBuff[_outBytesUsed++] = b;
        }

        private void CancelWritePacket()
        {
            Debug.Assert(_cancelled, "Should not call CancelWritePacket if _cancelled is not set");

            _parser.Connection.ThreadHasParserLockForClose = true;      // In case of error, let the connection know that we are holding the lock
            try
            {
                // Send the attention and wait for the ATTN_ACK
                SendAttention();
                ResetCancelAndProcessAttention();

                // Let the caller know that we've given up
                throw SQL.OperationCancelled();
            }
            finally
            {
                _parser.Connection.ThreadHasParserLockForClose = false;
            }
        }

        // Sends an attention signal - executing thread will consume attn.
        internal void SendAttention(bool mustTakeWriteLock = false, bool asyncClose = false)
        {
            if (!_attentionSent)
            {
                // Dumps contents of buffer to OOB write (currently only used for
                // attentions.  There is no body for this message
                // Doesn't touch this._outBytesUsed
                if (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)
                {
                    return;
                }

                PacketHandle attnPacket = CreateAndSetAttentionPacket();

                try
                {
                    // Dev11 #344723: SqlClient stress test suspends System_Data!Tcp::ReadSync via a call to SqlDataReader::Close
                    // Set _attentionSending to true before sending attention and reset after setting _attentionSent
                    // This prevents a race condition between receiving the attention ACK and setting _attentionSent
                    _attentionSending = true;
#if DEBUG
                    if (!s_skipSendAttention)
                    {
#endif
                    // Take lock and send attention
                    bool releaseLock = false;
                    if ((mustTakeWriteLock) && (!_parser.Connection.ThreadHasParserLockForClose))
                    {
                        releaseLock = true;
                        _parser.Connection._parserLock.Wait(canReleaseFromAnyThread: false);
                        _parser.Connection.ThreadHasParserLockForClose = true;
                    }
                    try
                    {
                        // Check again (just in case the connection was closed while we were waiting)
                        if (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)
                        {
                            return;
                        }

                        _parser._asyncWrite = false; // stop async write
                        SNIWritePacket(attnPacket, out _, canAccumulate: false, callerHasConnectionLock: false, asyncClose);
                        SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SendAttention | Info | State Object Id {0}, Sent Attention.", _objectID);
                    }
                    finally
                    {
                        if (releaseLock)
                        {
                            _parser.Connection.ThreadHasParserLockForClose = false;
                            _parser.Connection._parserLock.Release();
                        }
                    }
#if DEBUG
                    }
#endif

                    SetTimeoutSeconds(AttentionTimeoutSeconds); // Initialize new attention timeout of 5 seconds.
                    _attentionSent = true;
                }
                finally
                {
                    _attentionSending = false;
                }

                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParserStateObject.SendAttention | INFO | ADV | State Object Id {0}, Packet sent. Out Buffer: {1}, Out Bytes Used: {2}", _objectID, _outBuff, _outBytesUsed);
                SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.SendAttention | Info | State Object Id {0}, Attention sent to the server.", _objectID);

                AssertValidState();
            }
        }

        /////////////////////////////////////////
        // Network/Packet Reading & Processing //
        /////////////////////////////////////////

#if DEBUG
        private string _lastStack;
#endif

        internal TdsOperationStatus TryReadNetworkPacket()
        {
#if DEBUG
            // Teardown can invalidate the reader's buffered-data estimate before this call.
            Debug.Assert(!_shouldHaveEnoughData || _attentionSent ||
                _parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken,
                "Caller said there should be enough data, but we are currently reading a packet");
#endif
            TdsOperationStatus result = TdsOperationStatus.InvalidData;
            if (_snapshot != null)
            {
                if (_snapshotStatus != SnapshotStatus.NotActive)
                {
#if DEBUG
                    string stackTrace = null;
                    if (s_checkNetworkPacketRetryStacks)
                    {
                        // in debug builds stack traces contain line numbers so if we want to be
                        // able to compare the stack traces they must all be created in the same
                        // location in the code
                        stackTrace = Environment.StackTrace;
                    }
#endif
                    bool capturedAsContinue = false;
                    if (_snapshotStatus == SnapshotStatus.ReplayRunning || _snapshotStatus == SnapshotStatus.ReplayStarting)
                    {
                        if (_bTmpRead == 0 && _partialHeaderBytesRead == 0 && _longlenleft == 0 && _snapshot.ContinueEnabled)
                        {
                            // no temp between packets
                            // mark this point as continue-able
                            _snapshot.CaptureAsContinue(this);
                            capturedAsContinue = true;
                        }
                    }

                    if (_snapshot.MoveNext())
                    {
#if DEBUG
                        if (s_checkNetworkPacketRetryStacks)
                        {
                            _snapshot.CheckStack(stackTrace);
                        }
#endif
                        return TdsOperationStatus.Done;
                    }
                    else
                    {
#if DEBUG
                        if (s_checkNetworkPacketRetryStacks)
                        {
                            _lastStack = stackTrace;
                        }
#endif
                        if (_bTmpRead == 0 && _partialHeaderBytesRead == 0 && _longlenleft == 0 && _snapshot.ContinueEnabled && !capturedAsContinue)
                        {
                            // no temp between packets
                            // mark this point as continue-able
                            _snapshot.CaptureAsContinue(this);
                            capturedAsContinue = true;
                        }
                    }
                }

                // previous buffer is in snapshot
                NewBuffer(_packetSize);
                result = TdsOperationStatus.NeedMoreData;
            }

            if (result == TdsOperationStatus.InvalidData && PartialPacket != null && !PartialPacket.ContainsCompletePacket)
            {
                result = TdsOperationStatus.NeedMoreData;
            }

            if (_syncOverAsync)
            {
                ReadSniSyncOverAsync();
                while (_inBytesRead == 0)
                {
                    // a partial packet must have taken the packet data so we
                    // need to read more data to complete the packet, but we
                    // can't return NeedMoreData in sync mode so we have to
                    // spin fetching more data here until we have something
                    // that the caller can read
                    ReadSniSyncOverAsync();
                }
                return TdsOperationStatus.Done;
            }

            ISniReadCompletion directCompletion = _directReadCompletion;
            if (directCompletion != null)
            {
                bool syncDone = TryReadSni(directCompletion);
                if (syncDone)
                {
                    while (_inBytesRead == 0 && !_hasErrorOrWarning && _parser.State != TdsParserState.Broken && _parser.State != TdsParserState.Closed)
                    {
                        syncDone = TryReadSni(directCompletion);
                        if (!syncDone)
                        {
                            break;
                        }
                    }
                    if (syncDone)
                    {
                        _directReadCompletedSync = true;
                    }
                }
#if DEBUG
                if (s_failAsyncPends)
                {
                    throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_FailAsyncPendsEnabled));
                }
                if (s_forceSyncOverAsyncAfterFirstPend)
                {
                    _syncOverAsync = true;
                }
#endif
                Debug.Assert((_snapshot != null) ^ _asyncReadWithoutSnapshot, "Must have either _snapshot set up or _asyncReadWithoutSnapshot enabled (but not both) to pend a read");
                return result;
            }

            ReadSni(new TaskCompletionSource<object>());

#if DEBUG
            if (s_failAsyncPends)
            {
                throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_FailAsyncPendsEnabled));
            }
            if (s_forceSyncOverAsyncAfterFirstPend)
            {
                _syncOverAsync = true;
            }
#endif
            Debug.Assert((_snapshot != null) ^ _asyncReadWithoutSnapshot, "Must have either _snapshot set up or _asyncReadWithoutSnapshot enabled (but not both) to pend a read");

            return result;
        }

        internal void PrepareReplaySnapshot()
        {
            _networkPacketTaskSource = null;
            if (!_snapshot.MoveToContinue())
            {
                _snapshot.MoveToStart();
            }
        }

        private void ProcessDirectSniPacket(byte[] directBuffer, int bytesRead, uint error)
        {
            if (error != 0)
            {
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    return;
                }

                AddError(_parser.ProcessSNIError(this));
                AssertValidState();
            }
            else
            {
                if (_inBuff.Length < bytesRead)
                {
                    Debug.Assert(true, "Unexpected dataSize on Read");
                    throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                }

                if (directBuffer != null && !ReferenceEquals(directBuffer, _inBuff) && bytesRead > 0)
                {
                    directBuffer.AsSpan(0, bytesRead).CopyTo(_inBuff);
                }

                _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                _inBytesRead = bytesRead;
                _inBytesUsed = 0;

                if (_snapshot != null)
                {
                    _snapshot.AppendPacketData(_inBuff, _inBytesRead);
                    if (_snapshotStatus != SnapshotStatus.NotActive)
                    {
                        _snapshot.MoveNext();
#if DEBUG
                        _snapshot.AssertCurrent();
#endif
                    }
                }

                SniReadStatisticsAndTracing();
                SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParser.ReadNetworkPacketAsyncCallback | INFO | ADV | State Object Id {0}, Packet read. In Buffer: {1}, In Bytes Read: {2}", ObjectID, _inBuff, _inBytesRead);

                AssertValidState();
            }
        }
    }
}
