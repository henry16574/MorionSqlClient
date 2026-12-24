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

    private void AcquireSyncWriteTurn()
    {
        while (true)
        {
            ManualResetEventSlim idleEv;
            lock (_writeLock)
            {
                if (!_syncWriteActive && !HasAnyActiveWriteSlotLocked())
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

    private void ReleaseSyncWriteTurn()
    {
        int refsToRelease = 0;
        List<(ISniDirectCallback Callback, byte[] Buffer, uint Status)>? syncDone = null;

        lock (_writeLock)
        {
            _syncWriteActive = false;
            DrainWriteQueueLocked(ref refsToRelease, ref syncDone);
            if (!_syncWriteActive && !HasAnyActiveWriteSlotLocked())
            {
                _writeIdleEvent?.Set();
            }
        }

        for (int i = 0; i < refsToRelease; i++)
        {
            ReleaseRef();
        }

        if (syncDone is not null)
        {
            for (int i = 0; i < syncDone.Count; i++)
            {
                var item = syncDone[i];
                item.Callback.OnDirectWriteComplete(item.Buffer, item.Status);
            }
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

    private void DrainWriteQueueLocked(ref int refsToRelease, ref List<(ISniDirectCallback Callback, byte[] Buffer, uint Status)>? syncDone)
    {
        while (_writeQueue is { Count: > 0 } && !_syncWriteActive)
        {
            WriteSlot? freeSlot = TryClaimWriteSlotLocked();
            if (freeSlot is null)
            {
                break;
            }

            QueuedWrite next = _writeQueue.Dequeue();
            uint nextStatus;
            if (!TryAddRef())
            {
                freeSlot.InUse = false;
                SetDisposedLastError();
                nextStatus = TdsEnums.SNI_ERROR;
                (syncDone ??= new List<(ISniDirectCallback, byte[], uint)>(2)).Add((next.Callback, next.Buffer, nextStatus));
            }
            else if (SubmitWriteLocked(freeSlot, next.Buffer, 0, next.Length, next.Callback, out nextStatus))
            {
                freeSlot.InUse = false;
                freeSlot.Buffer = null;
                freeSlot.Callback = null;
                refsToRelease++;
                (syncDone ??= new List<(ISniDirectCallback, byte[], uint)>(2)).Add((next.Callback, next.Buffer, nextStatus));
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
        if (timeoutInMilliseconds == 0)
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
            uint waitMs = timeoutMs < 0 ? Kernel32.INFINITE : (uint)timeoutMs;

            for (int offset = 0; offset < length;)
            {
                NativeOverlapped ov = default;
                ov.EventHandle = suppressedEvent;

                IoResult res = IssueIoRaw(rawHandle, isRead, ptr + offset, length - offset, &ov, out int xfer, out int err);
                if (res == IoResult.Pending)
                {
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
            ReleaseSyncEvent(isRead, ev, tryCacheEv);
            if (handleRefAdded)
            {
                _handle.DangerousRelease();
            }
            if (writeTurnAcquired)
            {
                ReleaseSyncWriteTurn();
            }
            ReleaseRef();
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
        bool needRefRelease = false;

        lock (_writeLock)
        {
            if (!IsOpen)
            {
                SetDisposedLastError();
                return TdsEnums.SNI_ERROR;
            }

            if (_syncWriteActive || _writeQueue is { Count: > 0 } || (slot = TryClaimWriteSlotLocked()) is null)
            {
                (_writeQueue ??= new Queue<QueuedWrite>(4)).Enqueue(new QueuedWrite(buffer, length, callback));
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
                needRefRelease = true;
            }
        }

        if (needRefRelease)
        {
            ReleaseRef();
        }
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
        List<(ISniDirectCallback Callback, byte[] Buffer, uint Status)>? syncDone = null;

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

            slot.InUse = false;
            slot.Buffer = null;
            slot.Callback = null;
            refsToRelease++;

            DrainWriteQueueLocked(ref refsToRelease, ref syncDone);
            if (!_syncWriteActive && !HasAnyActiveWriteSlotLocked())
            {
                _writeIdleEvent?.Set();
            }
        }

        for (int i = 0; i < refsToRelease; i++)
        {
            ReleaseRef();
        }

        callback.OnDirectWriteComplete(buffer, status);
        if (syncDone is not null)
        {
            for (int i = 0; i < syncDone.Count; i++)
            {
                var item = syncDone[i];
                item.Callback.OnDirectWriteComplete(item.Buffer, item.Status);
            }
        }
    }

    private readonly struct QueuedWrite(byte[] buffer, int length, ISniDirectCallback callback)
    {
        public readonly byte[] Buffer = buffer;
        public readonly int Length = length;
        public readonly ISniDirectCallback Callback = callback;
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
