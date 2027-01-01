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

        internal void ReadSniSyncOverAsync()
        {
            if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
            {
                throw ADP.ClosedConnectionError();
            }

            PacketHandle readPacket = default;
            bool readFromNetwork = !PartialPacketContainsCompletePacket();
            bool useDirectRead = readFromNetwork && LocalAppContextSwitches.UseCompatibilityProcessSni && !_parser.MARSOn && SupportsDirectIo;
            int directBytesRead = 0;
            uint error;

            bool shouldDecrement = false;
            try
            {
                Interlocked.Increment(ref _readingCount);
                shouldDecrement = true;

                if (readFromNetwork)
                {
                    if (useDirectRead)
                    {
                        NormalizeInBufferToPacketSize();
                    }
                    error = TdsEnums.SNI_UNINITIALIZED;
                    readPacket = useDirectRead
                        ? ReadSyncOverAsyncDirectWithError(_inBuff.AsSpan(), GetTimeoutRemaining(), out directBytesRead, out error)
                        : ReadSyncOverAsync(GetTimeoutRemaining(), out error);
                }
                else
                {
                    error = TdsEnums.SNI_SUCCESS;
                }

                Interlocked.Decrement(ref _readingCount);
                shouldDecrement = false;

                if (_parser.MARSOn)
                { // Only take reset lock on MARS and Async.
                    CheckSetResetConnectionState(error, CallbackType.Read);
                }

                if (TdsEnums.SNI_SUCCESS == error)
                {
                    // Success - process results!

                    if (readFromNetwork && !useDirectRead)
                    {
                        Debug.Assert(!IsPacketEmpty(readPacket), "ReadNetworkPacket cannot be null in synchronous operation!");
                    }

                    if (useDirectRead)
                    {
                        ProcessDirectSniPacket(_inBuff, directBytesRead, TdsEnums.SNI_SUCCESS);
                    }
                    else
                    {
                        ProcessSniPacket(readPacket, TdsEnums.SNI_SUCCESS);
                    }
#if DEBUG
                    if (s_forcePendingReadsToWaitForUser)
                    {
                        _networkPacketTaskSource = new TaskCompletionSource<object>();
                        Interlocked.MemoryBarrier();
                        _networkPacketTaskSource.Task.Wait();
                        _networkPacketTaskSource = null;
                    }
#endif
                }
                else
                {
                    // Failure!
                    if (readFromNetwork && !useDirectRead)
                    {
                        Debug.Assert(!IsValidPacket(readPacket), "unexpected readPacket without corresponding SNIPacketRelease");
                    }

                    ReadSniError(this, error);
                }
            }
            finally
            {
                if (shouldDecrement)
                {
                    Interlocked.Decrement(ref _readingCount);
                }

                if (readFromNetwork && !useDirectRead)
                {
                    if (!IsPacketEmpty(readPacket))
                    {
                        ReleasePacket(readPacket);
                    }
                }

                AssertValidState();
            }
        }

        private PacketHandle ReadSyncOverAsyncDirectWithError(Span<byte> destination, int timeoutRemaining, out int bytesRead, out uint error)
        {
            error = ReadSyncOverAsyncDirect(destination, timeoutRemaining, out bytesRead);
            return EmptyReadPacket;
        }

        public void ReadAsyncCallback(PacketHandle packet, uint error) =>
            ReadAsyncCallbackInternal(packet, error, isSyncCompletion: false);

        public void ReadAsyncCallback(IntPtr key, PacketHandle packet, uint error) =>
            ReadAsyncCallbackInternal(packet, error, isSyncCompletion: false);

        internal void ReadDirectAsyncCallback(byte[] buffer, int bytesRead, uint error) =>
            ReadAsyncCallbackInternal(EmptyReadPacket, error, isSyncCompletion: false, isDirectRead: true, directBuffer: buffer, directBytesRead: bytesRead);

        internal void ReadAsyncSliceCallback(byte[] sliceBuffer, int sliceOffset, int sliceLength) =>
            ReadAsyncCallbackInternal(EmptyReadPacket, 0, isSyncCompletion: false, isDirectRead: false, directBuffer: sliceBuffer, directBytesRead: sliceLength, invokeReadCompletion: true, directOffset: sliceOffset, isDirectSlice: true);

        private void ReadAsyncCallbackInternal(PacketHandle packet, uint error, bool isSyncCompletion, bool isDirectRead = false, byte[] directBuffer = null, int directBytesRead = 0, bool invokeReadCompletion = true, int directOffset = 0, bool isDirectSlice = false)
        {
            // Key never used.
            // Note - it's possible that when native calls managed that an asynchronous exception
            // could occur in the native->managed transition, which would
            // have two impacts:
            // 1) user event not called
            // 2) DecrementPendingCallbacks not called, which would mean this object would be leaked due
            //    to the outstanding GCRoot until AppDomain.Unload.
            // We live with the above for the time being due to the constraints of the current
            // reliability infrastructure provided by the CLR.
            SqlClientEventSource.Log.TryTraceEvent("TdsParserStateObject.ReadAsyncCallback | Info | State Object Id {0}, Entered ReadAsyncCallback.", _objectID);

            TaskCompletionSource<object> source = _networkPacketTaskSource;
            ISniReadCompletion completion = invokeReadCompletion ? Interlocked.Exchange(ref _readCompletion, null) : null;
#if DEBUG
            if ((s_forcePendingReadsToWaitForUser) && (_realNetworkPacketTaskSource != null))
            {
                source = _realNetworkPacketTaskSource;
            }
#endif

            // The mars physical connection can get a callback
            // with a packet but no result after the connection is closed.
            if (source == null && completion == null && _parser._pMarsPhysicalConObj == this)
            {
                return;
            }

            bool processFinallyBlock = true;
            try
            {
#if NET
                // Closing a MARS connection can complete and clear a session's task before
                // its pending error callback arrives. It must still retire the callback count.
                bool hasWaiter = source != null || completion != null || !invokeReadCompletion;
                Debug.Assert(
                    ((isDirectRead || isDirectSlice) && hasWaiter) ||
                    (packet.Type == 0 && PartialPacketContainsCompletePacket()) ||
                    (!invokeReadCompletion) ||
                    (completion != null) ||
                    (CheckPacket(packet, source) && source != null) ||
                    (source == null && completion == null && error != 0 && _parser.MARSOn &&
                        (_parser.State == TdsParserState.Closed || _parser.State == TdsParserState.Broken)),
                    "AsyncResult null on callback");
#else
                Debug.Assert(CheckPacket(packet, source), "AsyncResult null on callback");
#endif

                if (_parser.MARSOn)
                {
                    // Only take reset lock on MARS and Async.
                    CheckSetResetConnectionState(error, CallbackType.Read);
                }

                // The timer thread may be unreliable under high contention scenarios. It cannot be
                // assumed that the timeout has happened on the timer thread callback. Check the timeout
                // synchronously and then call OnTimeoutSync to force an atomic change of state.
                if (TimeoutHasExpired)
                {
                    OnTimeoutSync(asyncClose: true);
                }

                // try to change to the stopped state but only do so if currently in the running state
                // and use cmpexch so that all changes out of the running state are atomic
                int previousState = Interlocked.CompareExchange(ref _timeoutState, TimeoutState.Stopped, TimeoutState.Running);

                // Leave the sticky timer armed on normal completion to avoid 2 global TimerQueue locks per query.
                if (Volatile.Read(ref _timeoutState) != TimeoutState.Running)
                {
                    _timeoutIdentityValue = 0;
                }

                if (isDirectSlice)
                {
                    ProcessSniSlice(directBuffer, directOffset, directBytesRead);
                }
                else if (isDirectRead)
                {
                    ProcessDirectSniPacket(directBuffer, directBytesRead, error);
                }
                else
                {
                    ProcessSniPacket(packet, error);
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);
                throw;
            }
            finally
            {
                // pendingCallbacks may be 2 after decrementing, this indicates that a fatal timeout is occurring, and therefore we shouldn't complete the task
                int pendingCallbacks = DecrementPendingCallbacks(false); // may dispose of GC handle.
                if (processFinallyBlock && pendingCallbacks < 2)
                {
                    if (source != null)
                    {
                        if (error == 0)
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, s_readAsyncCallbackComplete, source);
                            }
                            else
                            {
                                source.TrySetResult(null);
                            }
                        }
                        else
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, state => ReadAsyncCallbackCaptureException((TaskCompletionSource<object>)state), source);
                            }
                            else
                            {
                                ReadAsyncCallbackCaptureException(source);
                            }
                        }
                    }
                    else if (completion != null)
                    {
                        if (error == 0)
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, ReadAsyncCallbackCompleteForCompletion, completion);
                            }
                            else
                            {
                                completion.OnReadCompleted();
                            }
                        }
                        else
                        {
                            if (_executionContext != null)
                            {
                                ExecutionContext.Run(_executionContext, state => ReadAsyncCallbackCaptureExceptionForCompletion((ISniReadCompletion)state), completion);
                            }
                            else
                            {
                                ReadAsyncCallbackCaptureExceptionForCompletion(completion);
                            }
                        }
                    }
                }

                AssertValidState();
            }
        }

        internal void OnConnectionClosed()
        {
            // the stateObj is not null, so the async invocation that registered this callback
            // via the SqlReferenceCollection has not yet completed.  We will look for a
            // _networkPacketTaskSource and mark it faulted.  If we don't find it, then
            // TdsParserStateObject.ReadSni will abort when it does look to see if the parser
            // is open.  If we do, then when the call that created it completes and a continuation
            // is registered, we will ensure the completion is called.

            // Note, this effort is necessary because when the app domain is being unloaded,
            // we don't get callback from SNI.

            // first mark parser broken.  This is to ensure that ReadSni will abort if it has
            // not yet executed.
            Parser.State = TdsParserState.Broken;
            Parser.Connection.BreakConnection();

            // Ensure that changing state occurs before checking _networkPacketTaskSource
            Interlocked.MemoryBarrier();

            // then check for networkPacketTaskSource
            TaskCompletionSource<object> taskSource = _networkPacketTaskSource;
            if (taskSource != null)
            {
                taskSource.TrySetException(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            ISniReadCompletion readCompletion = Interlocked.Exchange(ref _readCompletion, null);
            if (readCompletion != null)
            {
                readCompletion.OnReadFaulted(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            taskSource = _writeCompletionSource;
            if (taskSource != null)
            {
                taskSource.TrySetException(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }
            if (_writeCompletion.IsArmed)
            {
                _writeCompletion.TryCompleteException(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }
        }

        internal void TryFailPendingWriteCompletions(Exception exception)
        {
            TaskCompletionSource<object> writeCompletionSource = _writeCompletionSource;
            if (writeCompletionSource != null)
            {
                writeCompletionSource.TrySetException(ADP.ExceptionWithStackTrace(exception));
            }
            if (_writeCompletion.IsArmed)
            {
                _writeCompletion.TryCompleteException(ADP.ExceptionWithStackTrace(exception));
            }
        }

        public void SetTimeoutStateStopped()
        {
            Interlocked.Exchange(ref _timeoutState, TimeoutState.Stopped);
            _timeoutIdentityValue = 0;
        }

        public bool IsTimeoutStateExpired
        {
            get
            {
                int state = _timeoutState;
                return state == TimeoutState.ExpiredAsync || state == TimeoutState.ExpiredSync;
            }
        }

        private void OnTimeoutAsync(object state)
        {
            if (_enforceTimeoutDelay)
            {
                Thread.Sleep(_enforcedTimeoutDelayInMilliSeconds);
            }

            lock (_timeoutSync)
            {
                if (_timeoutDisposed)
                {
                    return;
                }

                if (Volatile.Read(ref _timeoutState) != TimeoutState.Running)
                {
                    // Sticky timer fired after the previous query already completed; mark disarmed and exit.
                    _timerArmed = false;
                    _armedDueTicks = 0;
                    return;
                }

                if (!_enforceTimeoutDelay)
                {
                    long timeoutTime = Volatile.Read(ref _timeoutTime);
                    if (!TdsParserStaticMethods.TimeoutHasExpired(timeoutTime))
                    {
                        if (timeoutTime == 0)
                        {
                            // Deadline not materialized yet (e.g., SendAttention reset timeout); do not mutate _timeoutMilliseconds.
                            long pendingMs = Volatile.Read(ref _timeoutMilliseconds);
                            if (pendingMs > 0)
                            {
                                int rearmMs = (int)Math.Min((long)int.MaxValue, pendingMs);
                                _timerArmed = true;
                                _armedDueTicks = 0;
                                ChangeNetworkPacketTimeout(rearmMs, Timeout.Infinite);
                            }
                            else
                            {
                                _timerArmed = false;
                                _armedDueTicks = 0;
                            }
                            return;
                        }

                        int remaining = TdsParserStaticMethods.GetTimeoutMilliseconds(timeoutTime);
                        if (remaining < 0)
                        {
                            // Current running operation has an infinite timeout (CommandTimeout=0): disarm and never time it out.
                            _timerArmed = false;
                            _armedDueTicks = 0;
                            return;
                        }
                        if (remaining > 0)
                        {
                            _timerArmed = true;
                            _armedDueTicks = timeoutTime;
                            ChangeNetworkPacketTimeout(remaining, Timeout.Infinite);
                            return;
                        }
                    }
                }

                // Deadline reached: one-shot timer has fired, mark disarmed before handling timeout outside lock.
                _timerArmed = false;
                _armedDueTicks = 0;
            }

            OnTimeoutCore(TimeoutState.Running, TimeoutState.ExpiredAsync);
        }

        private bool OnTimeoutSync(bool asyncClose = false)
        {
            return OnTimeoutCore(TimeoutState.Running, TimeoutState.ExpiredSync, asyncClose);
        }

        /// <summary>
        /// attempts to change the timeout state from the expected state to the target state and if it succeeds
        /// will setup the the stateobject into the timeout expired state
        /// </summary>
        /// <param name="expectedState">the state that is the expected current state, state will change only if this is correct</param>
        /// <param name="targetState">the state that will be changed to if the expected state is correct</param>
        /// <param name="asyncClose">any close action to be taken by an async task to avoid deadlock.</param>
        /// <returns>boolean value indicating whether the call changed the timeout state</returns>
        private bool OnTimeoutCore(int expectedState, int targetState, bool asyncClose = false)
        {
            Debug.Assert(targetState == TimeoutState.ExpiredAsync || targetState == TimeoutState.ExpiredSync, "OnTimeoutCore must have an expiry state as the targetState");

            bool retval = false;
            if (Interlocked.CompareExchange(ref _timeoutState, targetState, expectedState) == expectedState)
            {
                retval = true;
                // lock protects against Close and Cancel
                lock (SyncLock)
                {
                    if (!_attentionSent)
                    {
                        AddError(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0x00, TdsEnums.MIN_ERROR_CLASS, _parser.Server, _parser.Connection.TimeoutErrorInternal.GetErrorMessage(), "", 0, TdsEnums.SNI_WAIT_TIMEOUT));

                        // Grab a reference to the _networkPacketTaskSource in case it becomes null while we are trying to use it
                        TaskCompletionSource<object> source = _networkPacketTaskSource;
                        long readGeneration;
                        ISniReadCompletion readCompletion;
                        while (true)
                        {
                            readGeneration = Volatile.Read(ref _readCompletionGeneration);
                            readCompletion = Volatile.Read(ref _readCompletion);
                            if (readCompletion == null || Volatile.Read(ref _readCompletionGeneration) == readGeneration)
                            {
                                break;
                            }
                        }

                        if (_parser.Connection.IsInPool)
                        {
                            // We should never timeout if the connection is currently in the pool: the safest thing to do here is to doom the connection to avoid corruption
                            Debug.Assert(_parser.Connection.IsConnectionDoomed, "Timeout occurred while the connection is in the pool");
                            _parser.State = TdsParserState.Broken;
                            _parser.Connection.BreakConnection();
                            if (source != null)
                            {
                                source.TrySetCanceled();
                            }
                            else
                            {
                                ISniReadCompletion rc = Interlocked.Exchange(ref _readCompletion, null);
                                rc?.OnReadFaulted(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
                            }
                        }
                        else if (_parser.State == TdsParserState.OpenLoggedIn)
                        {
                            try
                            {
                                SendAttention(mustTakeWriteLock: true, asyncClose);
                            }
                            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                            {
                                // if unable to send attention, cancel the _networkPacketTaskSource to
                                // request the parser be broken.  SNIWritePacket errors will already
                                // be in the _errors collection.
                                if (source != null)
                                {
                                    source.TrySetCanceled();
                                }
                                else
                                {
                                    ISniReadCompletion rc = Interlocked.Exchange(ref _readCompletion, null);
                                    rc?.OnReadFaulted(e);
                                }
                            }
                        }

                        // If we still haven't received a packet then we don't want to actually close the connection
                        // from another thread, so complete the pending operation as cancelled, informing them to break it
                        if (source != null || readCompletion != null)
                        {
                            Task.Delay(AttentionTimeoutSeconds * 1000).ContinueWith(_ =>
                            {
                                // Only break the connection if the read didn't finish (generation guards against pooled ISniReadCompletion ABA)
                                bool stillPending = source != null
                                    ? !source.Task.IsCompleted
                                    : (Volatile.Read(ref _readCompletion) == readCompletion && Volatile.Read(ref _readCompletionGeneration) == readGeneration);
                                if (stillPending)
                                {
                                    int pendingCallback = IncrementPendingCallbacks();
                                    try
                                    {
                                        bool stillPendingNow = source != null
                                            ? !source.Task.IsCompleted
                                            : (Volatile.Read(ref _readCompletion) == readCompletion && Volatile.Read(ref _readCompletionGeneration) == readGeneration);
                                        // If pendingCallback is at 3, then ReadAsyncCallback hasn't been called yet
                                        // So it is safe for us to break the connection and cancel the Task (since we are not sure that ReadAsyncCallback will ever be called)
                                        if ((pendingCallback == 3) && stillPendingNow)
                                        {
                                            Debug.Assert(source == null || source == _networkPacketTaskSource, "_networkPacketTaskSource which is being timed is not the current task source");

                                            if (source == null)
                                            {
                                                if (Interlocked.CompareExchange(ref _readCompletionGeneration, readGeneration + 1, readGeneration) != readGeneration
                                                    || Interlocked.CompareExchange(ref _readCompletion, null, readCompletion) != readCompletion)
                                                {
                                                    return;
                                                }
                                            }

                                            // Try to throw the timeout exception and store it in the task
                                            bool exceptionStored = false;
                                            Exception timeoutEx = null;
                                            try
                                            {
                                                CheckThrowSNIException();
                                            }
                                            catch (Exception ex)
                                            {
                                                timeoutEx = ex;
                                                if (source != null && source.TrySetException(ex))
                                                {
                                                    exceptionStored = true;
                                                }
                                            }

                                            // Ensure that the connection is no longer usable
                                            // This is needed since the timeout error added above is non-fatal (and so throwing it won't break the connection)
                                            _parser.State = TdsParserState.Broken;
                                            _parser.Connection.BreakConnection();

                                            if (source != null)
                                            {
                                                // If we didn't get an exception (something else observed it?) then ensure that the task is cancelled
                                                if (!exceptionStored)
                                                {
                                                    source.TrySetCanceled();
                                                }
                                            }
                                            else
                                            {
                                                readCompletion.OnReadFaulted(timeoutEx ?? new OperationCanceledException());
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        DecrementPendingCallbacks(release: false);
                                    }
                                }
                            });
                        }
                    }
                }
            }
            return retval;
        }

        private uint GetSniPacket(PacketHandle packet, ref uint dataSize)
        {
            return SniPacketGetData(packet, _inBuff, ref dataSize);
        }

        /// <summary>
        /// Initiates an async packet read using a zero-allocation <see cref="ISniReadCompletion"/>.
        /// Returns <see langword="true"/> if the read completed synchronously (data is ready or error was recorded);
        /// returns <see langword="false"/> if I/O is pending and <paramref name="completion"/> will be notified.
        /// </summary>
        internal bool TryReadSni(ISniReadCompletion completion)
        {
            Debug.Assert(completion != null, "completion must not be null");
            _networkPacketTaskSource = null;
            Interlocked.Increment(ref _readCompletionGeneration);
            Volatile.Write(ref _readCompletion, completion);
            Interlocked.MemoryBarrier();

            if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
            {
                Volatile.Write(ref _readCompletion, null);
                throw ADP.ClosedConnectionError();
            }

            PacketHandle readPacket = default;
            uint error = 0;
            bool readFromNetwork = true;
            bool useDirectRead = false;
            int directBytesRead = 0;

            try
            {
                // Materialize _timeoutTime before flipping _timeoutState to Running so OnTimeoutAsync
                // always observes the concrete deadline and never races with _timeoutMilliseconds.
                int msecsRemaining = GetTimeoutRemaining();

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
                                DecrementPendingCallbacks(false);
                            }
                        }
                    }
                    else
                    {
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
                    Volatile.Write(ref _readCompletion, null);
                    throw ADP.ClosedConnectionError();
                }

                if (TdsEnums.SNI_SUCCESS == error)
                {
                    Volatile.Write(ref _readCompletion, null);
                    if (useDirectRead)
                    {
                        ReadAsyncCallbackInternal(EmptyReadPacket, 0, isSyncCompletion: true, isDirectRead: true, directBuffer: _inBuff, directBytesRead: directBytesRead, invokeReadCompletion: false);
                    }
                    else
                    {
                        ReadAsyncCallbackInternal(readPacket, 0, isSyncCompletion: true, invokeReadCompletion: false);
                        if (LocalAppContextSwitches.UseManagedNetworking && readFromNetwork && !IsPacketEmpty(readPacket))
                        {
                            ReleasePacket(readPacket);
                        }
                    }
                    return true;
                }
                else if (TdsEnums.SNI_SUCCESS_IO_PENDING != error)
                {
                    Volatile.Write(ref _readCompletion, null);
                    ReadSniError(this, error);
                    SetTimeoutStateStopped();
                    DisarmNetworkPacketTimeout(resetIdentity: true);
                    return true;
                }
                else if (msecsRemaining == 0)
                {
                    DisarmNetworkPacketTimeout(resetIdentity: false);
                    OnTimeoutSync();
                    return false;
                }
                else if (msecsRemaining > 0)
                {
                    ArmNetworkPacketTimeoutIfPending(myTimeoutIdentity, msecsRemaining);
                }

                return false;
            }
            catch
            {
                Volatile.Write(ref _readCompletion, null);
                throw;
            }
            finally
            {
                if (!LocalAppContextSwitches.UseManagedNetworking)
                {
                    if (readFromNetwork && !IsPacketEmpty(readPacket))
                    {
                        ReleasePacket(readPacket);
                    }
                }
                AssertValidState();
            }
        }

        /// <summary>
        /// Awaits the next TDS packet read using a reusable <see cref="TdsAsyncReadCompletion"/>.
        /// Completes synchronously without allocation when data is already available or read synchronously.
        /// </summary>
        internal ValueTask<bool> ReadSniValueTaskAsync()
        {
            ValueTask<bool> vt = _readAwaiter.Arm(runContinuationsAsynchronously: _parser.MARSOn);
            try
            {
                bool syncDone = TryReadSni(_readAwaiter);
                if (syncDone)
                {
                    if (_readAwaiter.TryDisarmOrGetFault(out Exception fault))
                    {
                        return new ValueTask<bool>(true);
                    }
                    return ValueTask.FromException<bool>(fault);
                }
                return vt;
            }
            catch
            {
                _readAwaiter.DisarmIfNotCompleted();
                throw;
            }
        }
    }
}
