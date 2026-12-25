// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Interop.Windows.Kernel32;
using Microsoft.Data.SqlClient.Parser;

#nullable enable

namespace Microsoft.Data.SqlClient.ManagedSni;

internal sealed unsafe partial class Win32OverlappedPipeTransport
{
    // Serialize overlapped byte-stream pipe writes to a single active slot so partial writes can never interleave.
    private const int WriteSlotCount = 1;

    private static readonly IOCompletionCallback s_slotWriteCallback =
        static (err, bytes, ov) => ((WriteSlot)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!).OnCompleted(err, bytes, ov);

    private WriteSlot[] _writeSlots = null!;
    private bool _syncWriteActive;
    private ManualResetEventSlim? _writeIdleEvent;
    private nint _syncReadEvent;
    private nint _syncWriteEvent;

    private void InitWriteSlots()
    {
        var slots = new WriteSlot[WriteSlotCount];
        for (int i = 0; i < WriteSlotCount; i++)
        {
            slots[i] = new WriteSlot(this);
        }
        _writeSlots = slots;
    }

    private void DisposeSyncAndSlotResources()
    {
        nint readEv = Interlocked.Exchange(ref _syncReadEvent, 0);
        if (readEv != 0)
        {
            Kernel32.CloseHandle(readEv);
        }

        nint writeEv = Interlocked.Exchange(ref _syncWriteEvent, 0);
        if (writeEv != 0)
        {
            Kernel32.CloseHandle(writeEv);
        }

        WriteSlot[] slots = _writeSlots;
        if (slots is not null)
        {
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i]?.Dispose();
            }
        }

        _writeIdleEvent?.Dispose();
        _writeIdleEvent = null;
    }

    private bool IsAnyWriteActiveLocked() =>
        _syncWriteActive || HasAnyActiveWriteSlotLocked() || (_packetWriteSlot?.InUse ?? false) || _streamAsyncWriteActive;

    private void AcquireSyncWriteTurn()
    {
        while (true)
        {
            ManualResetEventSlim idleEv;
            lock (_writeLock)
            {
                if (!IsAnyWriteActiveLocked())
                {
                    _syncWriteActive = true;
                    return;
                }
                idleEv = _writeIdleEvent ??= new ManualResetEventSlim(false);
                idleEv.Reset();
            }
            idleEv.Wait();
        }
    }

    private void ReleaseSyncWriteTurnLocked(out int refsToRelease, out List<CompletedWriteItem>? syncDone, out PipeAsyncOp? streamOpToStart)
    {
        refsToRelease = 0;
        syncDone = null;
        streamOpToStart = null;

        lock (_writeLock)
        {
            _syncWriteActive = false;
            DrainWriteQueueLocked(ref refsToRelease, ref syncDone, out streamOpToStart);
            if (!IsAnyWriteActiveLocked())
            {
                _writeIdleEvent?.Set();
            }
        }
    }

    private void ReleaseSyncWriteTurn()
    {
        ReleaseSyncWriteTurnLocked(out int refsToRelease, out List<CompletedWriteItem>? syncDone, out PipeAsyncOp? streamOpToStart);
        FinishDrainedWrites(refsToRelease, syncDone, streamOpToStart);
    }

    private void OnStreamAsyncWriteFinished()
    {
        int refsToRelease = 0;
        List<CompletedWriteItem>? syncDone = null;
        PipeAsyncOp? streamOpToStart = null;

        lock (_writeLock)
        {
            _streamAsyncWriteActive = false;
            DrainWriteQueueLocked(ref refsToRelease, ref syncDone, out streamOpToStart);
            if (!IsAnyWriteActiveLocked())
            {
                _writeIdleEvent?.Set();
            }
        }

        FinishDrainedWrites(refsToRelease, syncDone, streamOpToStart);
    }

    private void FinishDrainedWrites(int refsToRelease, List<CompletedWriteItem>? syncDone, PipeAsyncOp? streamOpToStart)
    {
        for (int i = 0; i < refsToRelease; i++)
        {
            ReleaseRef();
        }

        try
        {
            if (syncDone is not null)
            {
                for (int i = 0; i < syncDone.Count; i++)
                {
                    syncDone[i].Invoke();
                }
            }
        }
        finally
        {
            streamOpToStart?.ResumeQueuedWrite();
        }
    }

    private bool HasAnyActiveWriteSlotLocked()
    {
        WriteSlot[] slots = _writeSlots;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].InUse)
            {
                return true;
            }
        }
        return false;
    }

    private void DrainWriteQueueLocked(ref int refsToRelease, ref List<CompletedWriteItem>? syncDone, out PipeAsyncOp? streamOpToStart)
    {
        streamOpToStart = null;
        while (_writeQueue is { Count: > 0 } && !IsAnyWriteActiveLocked())
        {
            PendingWrite next = _writeQueue.Dequeue();
            if (next.Kind == PendingWriteKind.Direct)
            {
                WriteSlot? freeSlot = TryClaimWriteSlotLocked();
                if (freeSlot is null)
                {
                    break;
                }

                uint nextStatus;
                if (!TryAddRef())
                {
                    freeSlot.InUse = false;
                    SetDisposedLastError();
                    nextStatus = TdsEnums.SNI_ERROR;
                    (syncDone ??= new List<CompletedWriteItem>(2)).Add(CompletedWriteItem.ForDirect(next.DirectCallback!, next.Buffer!, nextStatus, SniLoadHandle.LastError));
                }
                else if (SubmitWriteLocked(freeSlot, next.Buffer!, 0, next.Length, next.DirectCallback!, out nextStatus))
                {
                    freeSlot.InUse = false;
                    freeSlot.Buffer = null;
                    freeSlot.Callback = null;
                    refsToRelease++;
                    (syncDone ??= new List<CompletedWriteItem>(2)).Add(CompletedWriteItem.ForDirect(next.DirectCallback!, next.Buffer!, nextStatus, nextStatus == TdsEnums.SNI_SUCCESS ? null : SniLoadHandle.LastError));
                }
            }
            else if (next.Kind == PendingWriteKind.Packet)
            {
                SniPacket pkt = next.Packet!;
                int nextStart = pkt.RawHeaderLength;
                int nextEnd = nextStart + pkt.Length;
                if (pkt.Length <= 0)
                {
                    uint emptyStatus = IsOpen ? TdsEnums.SNI_SUCCESS : TdsEnums.SNI_ERROR;
                    if (emptyStatus != TdsEnums.SNI_SUCCESS) SetDisposedLastError();
                    (syncDone ??= new List<CompletedWriteItem>(2)).Add(CompletedWriteItem.ForPacket(next.PacketCallback!, pkt, emptyStatus, emptyStatus == TdsEnums.SNI_SUCCESS ? null : SniLoadHandle.LastError));
                    continue;
                }
                if (!TryAddRef())
                {
                    SetDisposedLastError();
                    (syncDone ??= new List<CompletedWriteItem>(2)).Add(CompletedWriteItem.ForPacket(next.PacketCallback!, pkt, TdsEnums.SNI_ERROR, SniLoadHandle.LastError));
                    continue;
                }

                PacketWriteSlot slot = _packetWriteSlot ??= new PacketWriteSlot(this);
                slot.InUse = true;
                if (SubmitPacketWriteLocked(slot, pkt, nextStart, nextEnd, next.PacketCallback!, out uint nextStatus))
                {
                    slot.InUse = false;
                    slot.Packet = null;
                    slot.Callback = null;
                    refsToRelease++;
                    (syncDone ??= new List<CompletedWriteItem>(2)).Add(CompletedWriteItem.ForPacket(next.PacketCallback!, pkt, nextStatus, nextStatus == TdsEnums.SNI_SUCCESS ? null : SniLoadHandle.LastError));
                }
            }
            else
            {
                _streamAsyncWriteActive = true;
                streamOpToStart = next.StreamOp;
                return;
            }
        }
    }

    private nint AcquireSyncEvent(bool isRead, out bool isCached)
    {
        ref nint slot = ref isRead ? ref _syncReadEvent : ref _syncWriteEvent;
        nint ev = Interlocked.Exchange(ref slot, 0);
        if (ev != 0)
        {
            isCached = true;
            return ev;
        }

        ev = Kernel32.CreateEventW(0, bManualReset: true, bInitialState: false, 0);
        if (ev == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        isCached = true;
        return ev;
    }

    private void ReleaseSyncEvent(bool isRead, nint ev, bool tryCache)
    {
        if (ev == 0)
        {
            return;
        }

        if (tryCache)
        {
            ref nint slot = ref isRead ? ref _syncReadEvent : ref _syncWriteEvent;
            if (Interlocked.CompareExchange(ref slot, ev, 0) == 0)
            {
                return;
            }
        }

        Kernel32.CloseHandle(ev);
    }

    internal uint ReceiveDirect(Span<byte> destination, int maxRead, int timeoutInMilliseconds, out int bytesRead)
    {
        bytesRead = 0;
        if (!IsOpen)
        {
            return ReturnDisposedError();
        }

        if (timeoutInMilliseconds == 0 || timeoutInMilliseconds < Timeout.Infinite)
        {
            SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
            return TdsEnums.SNI_WAIT_TIMEOUT;
        }

        try
        {
            fixed (byte* ptr = destination)
            {
                bytesRead = SyncIo(isRead: true, ptr, maxRead, timeoutInMilliseconds, out bool timedOut);
                if (timedOut)
                {
                    SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                    return TdsEnums.SNI_WAIT_TIMEOUT;
                }
            }

            if (bytesRead == 0)
            {
                var e = new Win32Exception();
                SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, e.NativeErrorCode, 0, e.Message);
                return TdsEnums.SNI_ERROR;
            }

            return TdsEnums.SNI_SUCCESS;
        }
        catch (ObjectDisposedException ode)
        {
            SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
            return TdsEnums.SNI_ERROR;
        }
        catch (System.IO.IOException ioe)
        {
            SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
            return TdsEnums.SNI_ERROR;
        }
    }

    internal uint SendDirect(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return IsOpen ? TdsEnums.SNI_SUCCESS : ReturnDisposedError();
        }

        try
        {
            fixed (byte* ptr = data)
            {
                _ = SyncIo(isRead: false, ptr, data.Length, Timeout.Infinite, out _);
            }
            return TdsEnums.SNI_SUCCESS;
        }
        catch (ObjectDisposedException ode)
        {
            SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
            return TdsEnums.SNI_ERROR;
        }
        catch (System.IO.IOException ioe)
        {
            SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
            return TdsEnums.SNI_ERROR;
        }
    }

    private static uint ReturnDisposedError()
    {
        SetDisposedLastError();
        return TdsEnums.SNI_ERROR;
    }

    /// <summary>
    /// Performs direct synchronous overlapped I/O using a stack-allocated <see cref="NativeOverlapped"/>
    /// with <c>hEvent | 1</c> to suppress IOCP posting and wake the calling thread directly via
    /// <c>WaitForSingleObject</c>, avoiding IOCP + ThreadPool + <c>ManualResetEventSlim</c> hops.
    /// </summary>
    private int SyncIo(bool isRead, byte* ptr, int length, int timeoutMs, out bool timedOut)
    {
        timedOut = false;
        if (!TryAddRef())
        {
            throw new ObjectDisposedException(nameof(Win32PipeStream));
        }

        if (timeoutMs == 0 || timeoutMs < Timeout.Infinite)
        {
            ReleaseRef();
            timedOut = true;
            return 0;
        }

        bool handleRefAdded = false;
        bool writeTurnAcquired = false;
        nint ev = 0;
        bool tryCacheEv = false;
        try
        {
            if (!isRead)
            {
                AcquireSyncWriteTurn();
                writeTurnAcquired = true;
            }
            _handle.DangerousAddRef(ref handleRefAdded);
            nint rawHandle = _handle.DangerousGetHandle();
            ev = AcquireSyncEvent(isRead, out tryCacheEv);
            // Low bit set on EventHandle suppresses IOCP notification per Win32 documentation.
            nint suppressedEvent = (nint)((nuint)ev | 1u);
            long deadlineMs = timeoutMs == Timeout.Infinite ? InfiniteSyncReadDeadline : 0;

            for (int offset = 0; offset < length;)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(Win32PipeStream));
                }

                uint waitMs;
                if (timeoutMs == Timeout.Infinite)
                {
                    waitMs = Kernel32.INFINITE;
                }
                else if (offset == 0)
                {
                    waitMs = (uint)timeoutMs;
                    if (!isRead)
                    {
                        deadlineMs = Environment.TickCount64 + timeoutMs;
                    }
                }
                else
                {
                    long remaining = deadlineMs - Environment.TickCount64;
                    if (remaining <= 0)
                    {
                        timedOut = true;
                        return 0;
                    }
                    waitMs = remaining > int.MaxValue ? (uint)int.MaxValue : (uint)remaining;
                }

                NativeOverlapped ov = default;
                ov.EventHandle = suppressedEvent;

                IoResult res = IssueIoRaw(rawHandle, isRead, ptr + offset, length - offset, &ov, out int xfer, out int err);
                if (res == IoResult.Pending)
                {
                    // Re-check after submission: Dispose may have run CancelIoEx before this IRP was queued.
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        Kernel32.CancelIoEx(rawHandle, &ov);
                        _ = Kernel32.GetOverlappedResult(rawHandle, &ov, out _, bWait: true);
                        throw new ObjectDisposedException(nameof(Win32PipeStream));
                    }

                    uint waitResult = Kernel32.WaitForSingleObject(ev, waitMs);
                    if (waitResult == Kernel32.WAIT_OBJECT_0)
                    {
                        if (Kernel32.GetOverlappedResult(rawHandle, &ov, out xfer, bWait: false))
                        {
                            res = IoResult.Completed;
                        }
                        else
                        {
                            err = Marshal.GetLastPInvokeError();
                            res = (isRead && err == Kernel32.ERROR_MORE_DATA) ? IoResult.Completed : IoResult.Error;
                        }
                    }
                    else if (waitResult == Kernel32.WAIT_TIMEOUT)
                    {
                        // Must cancel and wait for kernel completion before stack NativeOverlapped / buffer unwinds.
                        Kernel32.CancelIoEx(rawHandle, &ov);
                        if (Kernel32.GetOverlappedResult(rawHandle, &ov, out xfer, bWait: true))
                        {
                            res = IoResult.Completed;
                        }
                        else
                        {
                            err = Marshal.GetLastPInvokeError();
                            if (isRead && err == Kernel32.ERROR_MORE_DATA)
                            {
                                res = IoResult.Completed;
                            }
                            else
                            {
                                timedOut = true;
                                return 0;
                            }
                        }
                    }
                    else
                    {
                        err = Marshal.GetLastPInvokeError();
                        Kernel32.CancelIoEx(rawHandle, &ov);
                        _ = Kernel32.GetOverlappedResult(rawHandle, &ov, out _, bWait: true);
                        res = IoResult.Error;
                    }
                }

                if (res == IoResult.Completed)
                {
                    if (isRead) return xfer;
                    if (xfer > 0) { offset += xfer; continue; }
                    err = Kernel32.ERROR_BROKEN_PIPE;
                }

                if (isRead && (err == Kernel32.ERROR_BROKEN_PIPE || err == Kernel32.ERROR_PIPE_NOT_CONNECTED))
                {
                    return 0;
                }
                if (err == Kernel32.ERROR_OPERATION_ABORTED && !IsOpen)
                {
                    throw new ObjectDisposedException(nameof(Win32PipeStream));
                }
                throw WrapWin32AsIOException(err);
            }

            return length;
        }
        finally
        {
            int refsToRelease = 0;
            List<CompletedWriteItem>? syncDone = null;
            PipeAsyncOp? streamOpToStart = null;
            try
            {
                ReleaseSyncEvent(isRead, ev, tryCacheEv);
                if (handleRefAdded)
                {
                    _handle.DangerousRelease();
                }
                if (writeTurnAcquired)
                {
                    SniError? savedError = SniLoadHandle.LastError;
                    ReleaseSyncWriteTurnLocked(out refsToRelease, out syncDone, out streamOpToStart);
                    SniLoadHandle.LastError = savedError;
                }
            }
            finally
            {
                for (int i = 0; i < refsToRelease; i++)
                {
                    ReleaseRef();
                }
                ReleaseRef();
            }

            if (syncDone is not null || streamOpToStart is not null)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state =>
                    {
                        var (done, streamOp) = state;
                        try
                        {
                            if (done is not null)
                            {
                                for (int i = 0; i < done.Count; i++)
                                {
                                    done[i].Invoke();
                                }
                            }
                        }
                        finally
                        {
                            streamOp?.ResumeQueuedWrite();
                        }
                    },
                    (syncDone, streamOpToStart),
                    preferLocal: false);
            }
        }
    }

    internal uint SendAsyncDirect(byte[] buffer, int length, ISniDirectCallback callback, Guid connectionId)
    {
        if (length <= 0)
        {
            return IsOpen ? TdsEnums.SNI_SUCCESS : ReturnDisposedError();
        }

        WriteSlot? slot = null;
        uint syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
        int refsToRelease = 0;
        List<CompletedWriteItem>? syncDone = null;
        PipeAsyncOp? streamOpToStart = null;

        lock (_writeLock)
        {
            if (!IsOpen)
            {
                SetDisposedLastError();
                return TdsEnums.SNI_ERROR;
            }

            if (IsAnyWriteActiveLocked() || _writeQueue is { Count: > 0 } || (slot = TryClaimWriteSlotLocked()) is null)
            {
                (_writeQueue ??= new Queue<PendingWrite>(4)).Enqueue(PendingWrite.ForDirect(buffer, length, callback));
                return TdsEnums.SNI_SUCCESS_IO_PENDING;
            }

            if (!TryAddRef())
            {
                slot.InUse = false;
                SetDisposedLastError();
                return TdsEnums.SNI_ERROR;
            }

            if (SubmitWriteLocked(slot, buffer, 0, length, callback, out syncStatus))
            {
                // Completed synchronously under _writeLock — single lock acquisition total!
                slot.InUse = false;
                slot.Buffer = null;
                slot.Callback = null;
                refsToRelease++;
                DrainWriteQueueLocked(ref refsToRelease, ref syncDone, out streamOpToStart);
                if (!IsAnyWriteActiveLocked())
                {
                    _writeIdleEvent?.Set();
                }
            }
        }

        FinishDrainedWrites(refsToRelease, syncDone, streamOpToStart);
        return syncStatus;
    }

    private WriteSlot? TryClaimWriteSlotLocked()
    {
        WriteSlot[] slots = _writeSlots;
        for (int i = 0; i < slots.Length; i++)
        {
            if (!slots[i].InUse)
            {
                slots[i].InUse = true;
                return slots[i];
            }
        }
        return null;
    }

    private bool SubmitWriteLocked(WriteSlot slot, byte[] buffer, int offset, int length, ISniDirectCallback callback, out uint status)
    {
        // Callers pass connection-scoped POH-pinned _outBuff arrays; avoid per-packet GCHandle.Pin().
        byte* basePtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(buffer));
        bool handleRefAdded = false;
        try
        {
            _handle.DangerousAddRef(ref handleRefAdded);
            nint rawHandle = _handle.DangerousGetHandle();
            while (offset < length)
            {
                slot.Buffer = buffer;
                slot.Offset = offset;
                slot.Length = length;
                slot.Callback = callback;
                NativeOverlapped* ov = AllocateZeroedOverlapped(slot.PreAlloc);
                IoResult res = IssueIoRaw(rawHandle, isRead: false, basePtr + offset, length - offset, ov, out int written, out int err);
                if (res == IoResult.Pending)
                {
                    status = TdsEnums.SNI_SUCCESS_IO_PENDING;
                    return false;
                }

                _boundHandle.FreeNativeOverlapped(ov);
                if (res == IoResult.Completed && written > 0)
                {
                    offset += written;
                    continue;
                }

                SetDirectError(null, res == IoResult.Completed ? Kernel32.ERROR_BROKEN_PIPE : err, isRead: false);
                status = TdsEnums.SNI_ERROR;
                return true;
            }

            status = TdsEnums.SNI_SUCCESS;
            return true;
        }
        catch (Exception ex)
        {
            SetDirectError(ex, 0, isRead: false);
            status = TdsEnums.SNI_ERROR;
            return true;
        }
        finally
        {
            if (handleRefAdded)
            {
                _handle.DangerousRelease();
            }
        }
    }

    private void OnSlotWriteCompleted(WriteSlot slot, uint errorCode, uint numBytes, NativeOverlapped* pOverlapped)
    {
        _boundHandle.FreeNativeOverlapped(pOverlapped);

        byte[] buffer = slot.Buffer!;
        int offset = slot.Offset;
        int length = slot.Length;
        ISniDirectCallback callback = slot.Callback!;
        uint status;
        int refsToRelease = 0;
        List<CompletedWriteItem>? syncDone = null;
        PipeAsyncOp? streamOpToStart = null;
        SniError? primaryError = null;

        lock (_writeLock)
        {
            if (errorCode == 0 && numBytes > 0)
            {
                int nextOffset = offset + (int)numBytes;
                if (nextOffset < length)
                {
                    if (!SubmitWriteLocked(slot, buffer, nextOffset, length, callback, out status))
                    {
                        return;
                    }
                }
                else
                {
                    status = TdsEnums.SNI_SUCCESS;
                }
            }
            else
            {
                SetDirectError(null, errorCode == 0 ? Kernel32.ERROR_BROKEN_PIPE : (int)errorCode, isRead: false);
                status = TdsEnums.SNI_ERROR;
            }

            if (status != TdsEnums.SNI_SUCCESS)
            {
                primaryError = SniLoadHandle.LastError;
            }

            slot.InUse = false;
            slot.Buffer = null;
            slot.Callback = null;
            refsToRelease++;

            DrainWriteQueueLocked(ref refsToRelease, ref syncDone, out streamOpToStart);
            if (!IsAnyWriteActiveLocked())
            {
                _writeIdleEvent?.Set();
            }
        }

        for (int i = 0; i < refsToRelease; i++)
        {
            ReleaseRef();
        }

        try
        {
            if (primaryError is not null)
            {
                SniLoadHandle.LastError = primaryError;
            }
            callback.OnDirectWriteComplete(buffer, status);
        }
        finally
        {
            FinishDrainedWrites(refsToRelease: 0, syncDone, streamOpToStart);
        }
    }

    private enum PendingWriteKind : byte { Direct, Packet, StreamAsync }

    private readonly struct PendingWrite
    {
        public readonly PendingWriteKind Kind;
        public readonly byte[]? Buffer;
        public readonly int Length;
        public readonly ISniDirectCallback? DirectCallback;
        public readonly SniPacket? Packet;
        public readonly SniAsyncCallback? PacketCallback;
        public readonly PipeAsyncOp? StreamOp;

        private PendingWrite(PendingWriteKind kind, byte[]? buffer, int length, ISniDirectCallback? directCallback, SniPacket? packet, SniAsyncCallback? packetCallback, PipeAsyncOp? streamOp)
        {
            Kind = kind;
            Buffer = buffer;
            Length = length;
            DirectCallback = directCallback;
            Packet = packet;
            PacketCallback = packetCallback;
            StreamOp = streamOp;
        }

        public static PendingWrite ForDirect(byte[] buffer, int length, ISniDirectCallback callback) =>
            new(PendingWriteKind.Direct, buffer, length, callback, null, null, null);

        public static PendingWrite ForPacket(SniPacket packet, SniAsyncCallback callback) =>
            new(PendingWriteKind.Packet, null, 0, null, packet, callback, null);

        public static PendingWrite ForStream(PipeAsyncOp streamOp) =>
            new(PendingWriteKind.StreamAsync, null, 0, null, null, null, streamOp);
    }

    private readonly struct CompletedWriteItem
    {
        private readonly ISniDirectCallback? _directCallback;
        private readonly byte[]? _buffer;
        private readonly SniAsyncCallback? _packetCallback;
        private readonly SniPacket? _packet;
        private readonly uint _status;
        private readonly SniError? _error;

        private CompletedWriteItem(ISniDirectCallback? directCallback, byte[]? buffer, SniAsyncCallback? packetCallback, SniPacket? packet, uint status, SniError? error)
        {
            _directCallback = directCallback;
            _buffer = buffer;
            _packetCallback = packetCallback;
            _packet = packet;
            _status = status;
            _error = error;
        }

        public static CompletedWriteItem ForDirect(ISniDirectCallback callback, byte[] buffer, uint status, SniError? error = null) =>
            new(callback, buffer, null, null, status, error);

        public static CompletedWriteItem ForPacket(SniAsyncCallback callback, SniPacket packet, uint status, SniError? error = null) =>
            new(null, null, callback, packet, status, error);

        public void Invoke()
        {
            if (_status != TdsEnums.SNI_SUCCESS && _error is not null)
            {
                SniLoadHandle.LastError = _error;
            }
            if (_directCallback is not null)
            {
                _directCallback.OnDirectWriteComplete(_buffer!, _status);
            }
            else
            {
                _packetCallback!(_packet!, _status);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class WriteSlot : IDisposable
    {
        private readonly Win32OverlappedPipeTransport _owner;
        public readonly PreAllocatedOverlapped PreAlloc;
        public bool InUse;
        public byte[]? Buffer;
        public int Offset;
        public int Length;
        public ISniDirectCallback? Callback;

        public WriteSlot(Win32OverlappedPipeTransport owner)
        {
            _owner = owner;
            PreAlloc = PreAllocatedOverlapped.UnsafeCreate(s_slotWriteCallback, this, null);
        }

        public void OnCompleted(uint errorCode, uint numBytes, NativeOverlapped* ov) =>
            _owner.OnSlotWriteCompleted(this, errorCode, numBytes, ov);

        public void Dispose() => PreAlloc.Dispose();
    }
}

#endif
