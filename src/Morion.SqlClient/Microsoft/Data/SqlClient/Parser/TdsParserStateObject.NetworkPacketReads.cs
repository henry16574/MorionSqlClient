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

        internal void ReadSni(TaskCompletionSource<object> completion)
        {
            Debug.Assert(_networkPacketTaskSource == null || ((_asyncReadWithoutSnapshot) && (_networkPacketTaskSource.Task.IsCompleted)), "Pending async call or failed to replay snapshot when calling ReadSni");
            _networkPacketTaskSource = completion;

            // Ensure that setting the completion source is completed before checking the state
            Interlocked.MemoryBarrier();

            // We must check after assigning _networkPacketTaskSource to avoid races with
            // SqlCommand.OnConnectionClosed
            if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
            {
                throw ADP.ClosedConnectionError();
            }

#if DEBUG
            if (s_forcePendingReadsToWaitForUser)
            {
                _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
            }
#endif

            PacketHandle readPacket = default;

            uint error = 0;
            bool readFromNetwork = true;
            bool useDirectRead = false;
            int directBytesRead = 0;

            try
            {
                Debug.Assert(completion != null, "Async on but null asyncResult passed");

                // -1 == Infinite
                //  0 == Already timed out (NOTE: To simulate the same behavior as sync we will only timeout on 0 if we receive an IO Pending from SNI)
                // >0 == Actual timeout remaining
                // Materialize _timeoutTime before flipping _timeoutState to Running so OnTimeoutAsync
                // always observes the concrete deadline and never races with _timeoutMilliseconds.
                int msecsRemaining = GetTimeoutRemaining();

                // if the state is currently stopped then change it to running and allocate a new identity value from
                // the identity source. The identity value is used to correlate timer callback events to the currently
                // running timeout and prevents a late timer callback affecting a result it does not relate to
                int previousTimeoutState = Interlocked.CompareExchange(ref _timeoutState, TimeoutState.Running, TimeoutState.Stopped);

                int myTimeoutIdentity;
                if (previousTimeoutState == TimeoutState.Stopped)
                {
                    Debug.Assert(_timeoutIdentityValue == 0, "timer was previously stopped without resetting the _identityValue");
                    myTimeoutIdentity = Interlocked.Increment(ref _timeoutIdentitySource);
                    _timeoutIdentityValue = myTimeoutIdentity;
                }
                else
                {
                    myTimeoutIdentity = _timeoutIdentityValue;
                }

                SessionHandle handle = default;

                Interlocked.Increment(ref _readingCount);
                try
                {
                    handle = SessionHandle;

                    readFromNetwork = !PartialPacketContainsCompletePacket();
                    if (readFromNetwork)
                    {
                        if (!handle.IsNull)
                        {
                            IncrementPendingCallbacks();

                            useDirectRead = LocalAppContextSwitches.UseCompatibilityProcessSni && !_parser.MARSOn && SupportsDirectIo;
                            if (useDirectRead)
                            {
                                NormalizeInBufferToPacketSize();
                                error = ReadAsyncDirect(handle, _inBuff, out directBytesRead);
                            }
                            else
                            {
                                readPacket = ReadAsync(handle, out error);
                            }

                            if (!(TdsEnums.SNI_SUCCESS == error || TdsEnums.SNI_SUCCESS_IO_PENDING == error))
                            {
                                DecrementPendingCallbacks(false); // Failure - we won't receive callback!
                            }
                        }
                    }
                    else
                    {
                        // this call to IncrementPendingCallbacks is required for balance
                        // the _pendingCallbacks counter will be unconditionally decremented in ReadAsyncCallback
                        //  so we must make sure that even though we are not making a network call that we do
                        //  not cause an incorrect decrement which will cause disconnection from the native
                        //  component
                        IncrementPendingCallbacks();
                        readPacket = default;
                        error = TdsEnums.SNI_SUCCESS;
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _readingCount);
                }

                if (handle.IsNull)
                {
                    throw ADP.ClosedConnectionError();
                }

                if (TdsEnums.SNI_SUCCESS == error)
                { // Success - process results!
                    Debug.Assert(!readFromNetwork || useDirectRead || IsValidPacket(readPacket), "ReadNetworkPacket should not have been null on this async operation!");
                    if (useDirectRead)
                    {
                        ReadAsyncCallbackInternal(EmptyReadPacket, 0, isSyncCompletion: true, isDirectRead: true, directBuffer: _inBuff, directBytesRead: directBytesRead);
                    }
                    else
                    {
                        ReadAsyncCallbackInternal(readPacket, 0, isSyncCompletion: true);

                        // Only release packet for Managed SNI as for Native SNI packet is released in finally block.
                        if (LocalAppContextSwitches.UseManagedNetworking && readFromNetwork && !IsPacketEmpty(readPacket))
                        {
                            ReleasePacket(readPacket);
                        }
                    }
                }
                else if (TdsEnums.SNI_SUCCESS_IO_PENDING != error)
                { // FAILURE!
                    Debug.Assert(IsPacketEmpty(readPacket), "unexpected readPacket without corresponding SNIPacketRelease");

                    ReadSniError(this, error);
#if DEBUG
                    if ((s_forcePendingReadsToWaitForUser) && (_realNetworkPacketTaskSource != null))
                    {
                        _realNetworkPacketTaskSource.TrySetResult(null);
                    }
                    else
#endif
                    {
                        _networkPacketTaskSource.TrySetResult(null);
                    }
                    // Disable timeout timer on error
                    SetTimeoutStateStopped();
                    DisarmNetworkPacketTimeout(resetIdentity: true);
                }
                else if (msecsRemaining == 0)
                {
                    // Got IO Pending, but we have no time left to wait
                    // disable the timer and set the error state by calling OnTimeoutSync
                    DisarmNetworkPacketTimeout(resetIdentity: false);
                    OnTimeoutSync();
                }
                else if (msecsRemaining > 0)
                {
                    ArmNetworkPacketTimeoutIfPending(myTimeoutIdentity, msecsRemaining);
                }
                // DO NOT HANDLE PENDING READ HERE - which is TdsEnums.SNI_SUCCESS_IO_PENDING state.
                // That is handled by user who initiated async read, or by ReadNetworkPacket which is sync over async.
            }
            finally
            {
                if (!LocalAppContextSwitches.UseManagedNetworking)
                {
                    if (readFromNetwork && !IsPacketEmpty(readPacket))
                    {
                        // Be sure to release packet, otherwise it will be leaked by native.
                        ReleasePacket(readPacket);
                    }
                }
                AssertValidState();
            }
        }

        // This method should only be called by ReadSni!  If not - it may have problems with timeouts!
        private void ReadSniError(TdsParserStateObject stateObj, uint error)
        {
            if (TdsEnums.SNI_WAIT_TIMEOUT == error)
            {
                Debug.Assert(_syncOverAsync, "Should never reach here with async on!");
                bool fail = false;

                if (IsTimeoutStateExpired)
                { // This is now our second timeout - time to give up.
                    fail = true;
                }
                else
                {
                    stateObj.SetTimeoutStateStopped();
                    Debug.Assert(_parser.Connection != null, "SqlConnectionInternalTds handler can not be null at this point.");
                    AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));

                    if (!stateObj._attentionSent)
                    {
                        if (stateObj.Parser.State == TdsParserState.OpenLoggedIn)
                        {
                            stateObj.SendAttention(mustTakeWriteLock: true);

                            PacketHandle syncReadPacket = default;
                            bool readFromNetwork = true;
                            bool shouldDecrement = false;
                            try
                            {
                                Interlocked.Increment(ref _readingCount);
                                shouldDecrement = true;
                                readFromNetwork = !PartialPacketContainsCompletePacket();
                                if (readFromNetwork)
                                {
                                    syncReadPacket = ReadSyncOverAsync(stateObj.GetTimeoutRemaining(), out error);
                                }
                                else
                                {
                                    error = TdsEnums.SNI_SUCCESS;
                                }

                                Interlocked.Decrement(ref _readingCount);
                                shouldDecrement = false;

                                if (TdsEnums.SNI_SUCCESS == error)
                                {
                                    // We will end up letting the run method deal with the expected done:done_attn token stream.
                                    stateObj.ProcessSniPacket(syncReadPacket, TdsEnums.SNI_SUCCESS);
                                    return;
                                }
                                else
                                {
                                    Debug.Assert(!readFromNetwork || !IsValidPacket(syncReadPacket), "unexpected syncReadPacket without corresponding SNIPacketRelease");
                                    fail = true; // Subsequent read failed, time to give up.
                                }
                            }
                            finally
                            {
                                if (shouldDecrement)
                                {
                                    Interlocked.Decrement(ref _readingCount);
                                }

                                if (readFromNetwork && !IsPacketEmpty(syncReadPacket))
                                {
                                    // Be sure to release packet, otherwise it will be leaked by native.
                                    ReleasePacket(syncReadPacket);
                                }
                            }
                        }
                        else
                        {
                            if (_parser._loginWithFailover)
                            {
                                // For DbMirroring Failover during login, never break the connection, just close the TdsParser
                                _parser.Disconnect();
                            }
                            else if ((_parser.State == TdsParserState.OpenNotLoggedIn)
                                && (_parser.Connection.MultiSubnetFailover))
                            {
                                // For MultiSubnet Failover during login, never break the connection, just close the TdsParser
                                _parser.Disconnect();
                            }
                            else
                            {
                                fail = true; // We aren't yet logged in - just fail.
                            }
                        }
                    }
                }

                if (fail)
                {
                    _parser.State = TdsParserState.Broken; // We failed subsequent read, we have to quit!
                    _parser.Connection.BreakConnection();
                }
            }
            else
            {
                // Caution: ProcessSNIError  always  returns a fatal error!
                AddError(_parser.ProcessSNIError(stateObj));
            }
            ThrowExceptionAndWarning();

            AssertValidState();
        }

        /// <summary>
        /// Checks to see if the underlying connection is still alive (used by connection pool resiliency)
        /// NOTE: This is not safe to do on a connection that is currently in use
        /// NOTE: This will mark the connection as broken if it is found to be dead
        /// </summary>
        /// <param name="throwOnException">If true then an exception will be thrown if the connection is found to be dead, otherwise no exception will be thrown</param>
        /// <returns>True if the connection is still alive, otherwise false</returns>
        internal bool IsConnectionAlive(bool throwOnException)
        {
            Debug.Assert(_parser.Connection == null || _parser.Connection.Pool != null, "Shouldn't be calling IsConnectionAlive on non-pooled connections");
            bool isAlive = true;

            if (DateTime.UtcNow.Ticks - _lastSuccessfulIOTimer._value > CheckConnectionWindow)
            {
                if ((_parser == null) || ((_parser.State == TdsParserState.Broken) || (_parser.State == TdsParserState.Closed)))
                {
                    isAlive = false;
                    if (throwOnException)
                    {
                        throw SQL.ConnectionDoomed();
                    }
                }
                else if ((_pendingCallbacks > 1) || ((_parser.Connection != null) && (!_parser.Connection.IsInPool)))
                {
                    SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.IsConnectionAlive | Info | State Object Id {0}, This connection is currently in use, assume that the connection is 'alive'", _objectID);
                    // NOTE: SNICheckConnection is not currently supported for connections that are in use
                    Debug.Assert(true, "Call to IsConnectionAlive while connection is in use");
                }
                else
                {
                    SniContext = SniContext.Snix_Connect;

                    uint error = CheckConnection();
                    if ((error != TdsEnums.SNI_SUCCESS) && (error != TdsEnums.SNI_WAIT_TIMEOUT))
                    {
                        // Connection is dead
                        SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.IsConnectionAlive | Info | State Object Id {0}, received error {1} on idle connection", _objectID, (int)error);
                        isAlive = false;
                        if (throwOnException)
                        {
                            // Get the error from SNI so that we can throw the correct exception
                            AddError(_parser.ProcessSNIError(this));
                            ThrowExceptionAndWarning();
                        }
                    }
                    else
                    {
                        _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                    }
                }
            }

            return isAlive;
        }

        internal Task WriteByteSpan(ReadOnlySpan<byte> span, bool canAccumulate = true, TaskCompletionSource<object> completion = null)
        {
            return WriteBytes(span, span.Length, 0, canAccumulate, completion);
        }

        internal Task WriteByteArray(byte[] b, int len, int offsetBuffer, bool canAccumulate = true, TaskCompletionSource<object> completion = null)
        {
            return WriteBytes(ReadOnlySpan<byte>.Empty, len, offsetBuffer, canAccumulate, completion, b);
        }

        //
        // Takes a span or a byte array and writes it to the buffer
        // If you pass in a span and a null array then the span wil be used.
        // If you pass in a non-null array then the array will be used and the span is ignored.
        // if the span cannot be written into the current packet then the remaining contents of the span are copied to a
        // pooled array that will be used to callback into the method to continue the write operation and returned on completion.
        private Task WriteBytes(ReadOnlySpan<byte> b, int len, int offsetBuffer, bool canAccumulate = true, TaskCompletionSource<object> completion = null, byte[] array = null, bool isPooledArray = false)
        {
            if (array != null)
            {
                b = new ReadOnlySpan<byte>(array, offsetBuffer, len);
            }
            try
            {
                bool async = _parser._asyncWrite;  // NOTE: We are capturing this now for the assert after the Task is returned, since WritePacket will turn off async if there is an exception
                Debug.Assert(async || _asyncWriteCount == 0);
                // Do we have to send out in packet size chunks, or can we rely on netlib layer to break it up?
                // would prefer to do something like:
                //
                // if (len > what we have room for || len > out buf)
                //   flush buffer
                //   UnsafeNativeMethods.Write(b)
                //

                int offset = offsetBuffer;

                Debug.Assert(b.Length >= len, "Invalid length sent to WriteBytes()!");

                // loop through and write the entire array
                do
                {
                    if ((_outBytesUsed + len) > _outBuff.Length)
                    {
                        // If the remainder of the data won't fit into the buffer, then we have to put
                        // whatever we can into the buffer, and flush that so we can then put more into
                        // the buffer on the next loop of the while.

                        int remainder = _outBuff.Length - _outBytesUsed;

                        // write the remainder
                        Span<byte> copyTo = _outBuff.AsSpan(_outBytesUsed, remainder);
                        ReadOnlySpan<byte> copyFrom = b.Slice(0, remainder);

                        Debug.Assert(copyTo.Length == copyFrom.Length, $"copyTo.Length:{copyTo.Length} and copyFrom.Length{copyFrom.Length:D} should be the same");

                        copyFrom.CopyTo(copyTo);

                        offset += remainder;
                        _outBytesUsed += remainder;
                        len -= remainder;
                        b = b.Slice(remainder, len);

                        Task packetTask = WritePacket(TdsEnums.SOFTFLUSH, canAccumulate);

                        if (packetTask != null)
                        {
                            Task task = null;
                            Debug.Assert(async, "Returned task in sync mode");
                            if (completion == null)
                            {
                                completion = new TaskCompletionSource<object>();
                                task = completion.Task; // we only care about return from topmost call, so do not access Task property in other cases
                            }

                            if (array == null)
                            {
                                byte[] tempArray = ArrayPool<byte>.Shared.Rent(len);
                                Span<byte> copyTempTo = tempArray.AsSpan(0, len);

                                Debug.Assert(copyTempTo.Length == b.Length, $"copyTempTo.Length:{copyTempTo.Length} and copyTempFrom.Length:{b.Length:D} should be the same");

                                b.CopyTo(copyTempTo);
                                array = tempArray;
                                offset = 0;
                                isPooledArray = true;
                            }

                            WriteBytesSetupContinuation(array, len, completion, offset, packetTask, isPooledArray);
                            return task;
                        }
                    }
                    else
                    {
                        //((stateObj._outBytesUsed + len) <= stateObj._outBuff.Length )
                        // Else the remainder of the string will fit into the buffer, so copy it into the
                        // buffer and then break out of the loop.

                        Span<byte> copyTo = _outBuff.AsSpan(_outBytesUsed, len);
                        ReadOnlySpan<byte> copyFrom = b.Slice(0, len);

                        Debug.Assert(copyTo.Length == copyFrom.Length, $"copyTo.Length:{copyTo.Length} and copyFrom.Length:{copyFrom.Length:D} should be the same");

                        copyFrom.CopyTo(copyTo);

                        // handle out buffer bytes used counter
                        _outBytesUsed += len;
                        break;
                    }
                } while (len > 0);

                if (isPooledArray && array != null)
                {
                    ArrayPool<byte>.Shared.Return(array, clearArray: true);
                }

                if (completion != null)
                {
                    completion.SetResult(null);
                }
                return null;
            }
            catch (Exception e)
            {
                if (isPooledArray && array != null)
                {
                    ArrayPool<byte>.Shared.Return(array, clearArray: true);
                }

                if (completion != null)
                {
                    completion.SetException(e);
                    return null;
                }
                else
                {
                    throw;
                }
            }
        }

        // This is in its own method to avoid always allocating the lambda in WriteBytes
        private void WriteBytesSetupContinuation(byte[] array, int len, TaskCompletionSource<object> completion, int offset, Task packetTask, bool isPooledArray)
        {
            AsyncHelper.ContinueTask(
                packetTask,
                completion,
                onSuccess: () => WriteBytes(ReadOnlySpan<byte>.Empty, len: len, offsetBuffer: offset, canAccumulate: false, completion: completion, array: array, isPooledArray: isPooledArray),
                onFailure: isPooledArray ? _ => ArrayPool<byte>.Shared.Return(array, clearArray: true) : null,
                onCancellation: isPooledArray ? () => ArrayPool<byte>.Shared.Return(array, clearArray: true) : null);
        }

        /// <summary>
        /// Creates a human-readable message containing the <c>_inBytesRead</c>, <c>_inBytesUsed</c> counters
        /// and the used and unused portions of the <c>_inBuff</c> array to help diagnosing problems with
        /// packet parsing.
        /// </summary>
        /// <returns></returns>
        internal string DumpBuffer()
        {
            StringBuilder buffer = new StringBuilder(128);
            buffer.AppendLine("dumping buffer");
            buffer.AppendFormat("_inBytesRead = {0}", _inBytesRead).AppendLine();
            buffer.AppendFormat("_inBytesUsed = {0}", _inBytesUsed).AppendLine();
            int cc = 0; // character counter
            int i;
            buffer.AppendLine("used buffer:");
            for (i=0; i< _inBytesUsed; i++)
            {
                if (cc==16) {
                    buffer.AppendLine();
                    cc = 0;
                }
                buffer.AppendFormat("{0,-2:X2} ", _inBuff[i]);
                cc++;
            }
            if (cc>0)
            {
                buffer.AppendLine();
            }

            cc = 0;
            buffer.AppendLine("unused buffer:");
            for (i=_inBytesUsed; i<_inBytesRead; i++)
            {
                if (cc==16)
                {
                    buffer.AppendLine();
                    cc = 0;
                }
                buffer.AppendFormat("{0,-2:X2} ", _inBuff[i]);
                cc++;
            }
            if (cc>0)
            {
                buffer.AppendLine();
            }
            return buffer.ToString();
        }

        internal void SetSnapshot()
        {
            StateSnapshot snapshot = _snapshot;
            if (snapshot is null)
            {
                snapshot = Interlocked.Exchange(ref _cachedSnapshot, null) ?? new StateSnapshot();
            }
            else
            {
                snapshot.Clear();
            }
            _snapshot = snapshot;
            Debug.Assert(_snapshot._storage == null);
            _snapshot.CaptureAsStart(this);
            _snapshotStatus = SnapshotStatus.NotActive;
        }

        internal void ResetSnapshot()
        {
            if (_snapshot != null)
            {
                StateSnapshot snapshot = _snapshot;
                _snapshot = null;
                snapshot.Clear();
                Interlocked.CompareExchange(ref _cachedSnapshot, snapshot, null);
            }
            if (_scratchContinuationBox != null)
            {
                _scratchContinuationBox.Buffer = null;
                _scratchContinuationBox.Length = 0;
            }
            _snapshotStatus = SnapshotStatus.NotActive;
        }

        /// <summary>
        /// Returns true if the state object is in the state of continuing from a previously stored snapshot packet
        /// meaning that consumers should resume from the point where they last needed more data instead of beginning
        /// to process packets in the snapshot from the beginning again
        /// </summary>
        /// <returns></returns>
        internal bool IsSnapshotContinuing()
        {
            return _snapshot != null &&
                _snapshot.ContinueEnabled &&
                _snapshotStatus == TdsParserStateObject.SnapshotStatus.ContinueRunning;
        }

        internal (bool CanContinue, bool IsStarting, bool IsContinuing) GetSnapshotStatuses()
        {
            bool canContinue = _snapshot != null && _snapshot.ContinueEnabled && _snapshotStatus != SnapshotStatus.NotActive;
            bool isStarting = false;
            bool isContinuing = false;
            if (canContinue)
            {
                isStarting = _snapshotStatus == SnapshotStatus.ReplayStarting;
                isContinuing = _snapshotStatus == SnapshotStatus.ContinueRunning;
            }
            return (canContinue, isStarting, isContinuing);
        }

        internal int GetSnapshotStorageLength<T>()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "should not access snapshot accessor functions without first checking that the snapshot is available");
            if (_snapshot?._storage is ScratchContinuationBox box)
            {
                return box.Length;
            }
            return (_snapshot?._storage as IList<T>)?.Count ?? 0;
        }

        private sealed class ScratchContinuationBox
        {
            internal byte[] Buffer;
            internal int Length;
        }

        private ScratchContinuationBox _scratchContinuationBox;

        internal object PeekSnapshotStorage() => _snapshot?._storage;

        internal void SaveScratchSnapshotStorage(byte[] buffer, int length = 0)
        {
            ScratchContinuationBox box = _scratchContinuationBox ??= new ScratchContinuationBox();
            box.Buffer = buffer;
            box.Length = length;
            SetSnapshotStorage(box);
        }

        internal bool TryTakeOwnedScratchSnapshotStorage(byte[] scratch, out byte[] stored)
        {
            if (_snapshot?._storage is ScratchContinuationBox box &&
                scratch is not null &&
                ReferenceEquals(box.Buffer, scratch))
            {
                _snapshot._storage = null;
                stored = box.Buffer;
                box.Buffer = null;
                box.Length = 0;
                return true;
            }

            stored = null;
            return false;
        }

        internal object TryTakeSnapshotStorage()
        {
            Debug.Assert(_snapshot != null, "should not access snapshot accessor functions without first checking that the snapshot is present");
            object buffer = null;
            if (_snapshot != null)
            {
                buffer = _snapshot._storage;
                _snapshot._storage = null;
            }
            return buffer;
        }

        internal void SetSnapshotStorage(object buffer)
        {
            Debug.Assert(_snapshot != null, "should not access snapshot accessor functions without first checking that the snapshot is available");
            if (_snapshot != null)
            {
                _snapshot._storage = buffer;
            }
        }

        /// <summary>
        /// stores the countOfBytesCopiedFromCurrentPacket of bytes copied from the current packet in the snapshot allowing the total
        /// countOfBytesCopiedFromCurrentPacket to be calculated
        /// </summary>
        /// <param name="countOfBytesCopiedFromCurrentPacket"></param>
        internal void AddSnapshotDataSize(int countOfBytesCopiedFromCurrentPacket)
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to store packet data size");
            _snapshot.SetPacketDataSize(countOfBytesCopiedFromCurrentPacket);
        }

        internal void SetSnapshotRunningDataSize(int cumulativeBytesRead)
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to store packet data size");
            _snapshot.SetPacketRunningDataSize(cumulativeBytesRead);
        }

        /// <summary>
        /// clears the stored count of bytes to be copied from the all packets in the snapshot
        /// </summary>
        internal void ClearSnapshotDataSize()
        {
            Debug.Assert(_snapshot != null, "_snapshot must exist to store packet data size");
            _snapshot?.ClearPacketDataSize();
        }

        internal int GetSnapshotTotalSize()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to read total size");
            Debug.Assert(_snapshotStatus != SnapshotStatus.NotActive, "_snapshot must be active read total size");
            return _snapshot.GetPacketDataOffset();
        }

        internal int GetSnapshotDataSize()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to read packet data size");
            Debug.Assert(_snapshotStatus != SnapshotStatus.NotActive, "_snapshot must be active read packet data size");
            return _snapshot.GetPacketDataSize();
        }

        internal int GetSnapshotPacketID()
        {
            Debug.Assert(_snapshot != null && _snapshot.ContinueEnabled, "_snapshot must exist to read packet data size");
            return _snapshot.GetPacketID();
        }

        /// <summary>
        /// sets a value on the snapshot to allow the ContinueEnabled property to return true. <br />
        /// this function should be called only by functions that explicitly support the snapshot status
        /// <see cref="SnapshotStatus.ContinueRunning"/> status
        /// </summary>
        internal void RequestContinue(bool value)
        {
            if (_snapshot != null)
            {
                _snapshot.RequestContinue(value);
            }
        }

        /// <summary>
        /// Debug Only: Ensures that the TdsParserStateObject has no lingering state and can safely be re-used
        /// </summary>
        [Conditional("DEBUG")]
        internal void AssertStateIsClean()
        {
            // If our TdsParser is closed or broken, then we don't really care about our state
            TdsParser parser = _parser;
            if ((parser != null) && (parser.State != TdsParserState.Closed) && (parser.State != TdsParserState.Broken))
            {
                // Async reads
                Debug.Assert(_snapshot == null && _snapshotStatus == SnapshotStatus.NotActive, "StateObj has leftover snapshot state");
                Debug.Assert(!_asyncReadWithoutSnapshot, "StateObj has AsyncReadWithoutSnapshot still enabled");
                Debug.Assert(_executionContext == null, "StateObj has a stored execution context from an async read");
                // Async writes
                Debug.Assert(_asyncWriteCount == 0, "StateObj still has outstanding async writes");
                Debug.Assert(_delayedWriteAsyncCallbackException == null, "StateObj has an unobserved exceptions from an async write");
                // Attention\Cancellation\Timeouts
                Debug.Assert(!HasReceivedAttention && !_attentionSent && !_attentionSending, $"StateObj is still dealing with attention: Sent: {_attentionSent}, Received: {HasReceivedAttention}, Sending: {_attentionSending}");
                Debug.Assert(!_cancelled, "StateObj still has cancellation set");
                Debug.Assert(_timeoutState == TimeoutState.Stopped, "StateObj still has internal timeout set");
                // Errors and Warnings
                Debug.Assert(!_hasErrorOrWarning, "StateObj still has stored errors or warnings");
            }
        }
    }
}
