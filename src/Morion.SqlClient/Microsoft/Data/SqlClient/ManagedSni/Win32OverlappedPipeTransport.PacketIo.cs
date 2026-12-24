// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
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
    private static readonly IOCompletionCallback s_packetReadCallback =
        static (err, bytes, ov) => ((Win32OverlappedPipeTransport)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!).OnPacketReadCompleted(err, bytes, ov);

    private static readonly IOCompletionCallback s_packetWriteCallback =
        static (err, bytes, ov) => ((PacketWriteSlot)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!).OnCompleted(err, bytes, ov);

    private PreAllocatedOverlapped? _packetReadPreAlloc;
    private SniPacket? _packetReadPending;
    private SniAsyncCallback? _packetReadCallback;
    private PacketWriteSlot? _packetWriteSlot;
    private Queue<QueuedPacketWrite>? _packetWriteQueue;

    internal uint ReceivePacketAsync(SniPacket packet, int maxRead, SniAsyncCallback callback)
    {
        byte[]? buffer = packet.RawBuffer;
        if (maxRead <= 0 || buffer is null || buffer.Length < maxRead || packet.RawHeaderLength != 0)
        {
            SetConnTerminatedError(0);
            return TdsEnums.SNI_ERROR;
        }
        if (!TryAddRef())
        {
            SetDisposedLastError();
            return TdsEnums.SNI_ERROR;
        }

        PreAllocatedOverlapped? preAlloc = Volatile.Read(ref _packetReadPreAlloc);
        if (preAlloc is null)
        {
            PreAllocatedOverlapped created = PreAllocatedOverlapped.UnsafeCreate(s_packetReadCallback, this, null);
            preAlloc = Interlocked.CompareExchange(ref _packetReadPreAlloc, created, null);
            if (preAlloc is null)
            {
                preAlloc = created;
            }
            else
            {
                created.Dispose();
            }
        }

        // Caller guarantees packet.IsPinnedBuffer (POH allocation), so no GCHandle.Pin() is needed.
        byte* ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(buffer));
        _packetReadPending = packet;
        _packetReadCallback = callback;
        NativeOverlapped* ov = AllocateZeroedOverlapped(preAlloc);
        IoResult res = IssueIo(isRead: true, ptr, maxRead, ov, out int read, out int err, out Exception? ex);
        if (res == IoResult.Pending)
        {
            return TdsEnums.SNI_SUCCESS_IO_PENDING;
        }

        _packetReadPending = null;
        _packetReadCallback = null;
        _boundHandle.FreeNativeOverlapped(ov);
        ReleaseRef();
        if (res == IoResult.Completed)
        {
            if (read == 0)
            {
                SetConnTerminatedError(0);
                return TdsEnums.SNI_ERROR;
            }
            packet.SetLengthFromDirectRead(read);
            return TdsEnums.SNI_SUCCESS;
        }

        SetDirectError(ex, err, isRead: true);
        return TdsEnums.SNI_ERROR;
    }

    private void OnPacketReadCompleted(uint errorCode, uint numBytes, NativeOverlapped* pOverlapped)
    {
        SniPacket packet = _packetReadPending!;
        SniAsyncCallback callback = _packetReadCallback!;
        _packetReadPending = null;
        _packetReadCallback = null;
        _boundHandle.FreeNativeOverlapped(pOverlapped);
        ReleaseRef();
        if ((errorCode == 0 || errorCode == Kernel32.ERROR_MORE_DATA) && numBytes > 0)
        {
            packet.SetLengthFromDirectRead((int)numBytes);
            callback(packet, TdsEnums.SNI_SUCCESS);
            return;
        }

        SetDirectError(null, (int)errorCode, isRead: true);
        callback(packet, TdsEnums.SNI_ERROR);
    }

    internal uint SendPacketAsync(SniPacket packet, SniAsyncCallback callback)
    {
        int start = packet.RawHeaderLength;
        int length = packet.Length;
        if (length <= 0)
        {
            return IsOpen ? TdsEnums.SNI_SUCCESS : ReturnDisposedError();
        }

        uint syncStatus = TdsEnums.SNI_SUCCESS_IO_PENDING;
        bool needRefRelease = false;

        lock (_writeLock)
        {
            if (!IsOpen)
            {
                SetDisposedLastError();
                return TdsEnums.SNI_ERROR;
            }

            PacketWriteSlot slot = _packetWriteSlot ??= new PacketWriteSlot(this);
            // Single FIFO slot keeps SMUX frames strictly ordered on the byte-stream pipe.
            if (slot.InUse || _packetWriteQueue is { Count: > 0 })
            {
                (_packetWriteQueue ??= new Queue<QueuedPacketWrite>(4)).Enqueue(new QueuedPacketWrite(packet, callback));
                return TdsEnums.SNI_SUCCESS_IO_PENDING;
            }

            slot.InUse = true;
            if (!TryAddRef())
            {
                slot.InUse = false;
                SetDisposedLastError();
                return TdsEnums.SNI_ERROR;
            }

            if (SubmitPacketWriteLocked(slot, packet, start, start + length, callback, out syncStatus))
            {
                slot.InUse = false;
                slot.Packet = null;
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

    private bool SubmitPacketWriteLocked(PacketWriteSlot slot, SniPacket packet, int offset, int end, SniAsyncCallback callback, out uint status)
    {
        // Caller guarantees packet.IsPinnedBuffer (POH allocation), so no GCHandle.Pin() is needed.
        byte* basePtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(packet.RawBuffer));
        bool handleRefAdded = false;
        try
        {
            _handle.DangerousAddRef(ref handleRefAdded);
            nint rawHandle = _handle.DangerousGetHandle();
            while (offset < end)
            {
                slot.Packet = packet;
                slot.Offset = offset;
                slot.End = end;
                slot.Callback = callback;
                NativeOverlapped* ov = AllocateZeroedOverlapped(slot.PreAlloc);
                IoResult res = IssueIoRaw(rawHandle, isRead: false, basePtr + offset, end - offset, ov, out int written, out int err);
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

    private void OnPacketWriteCompleted(PacketWriteSlot slot, uint errorCode, uint numBytes, NativeOverlapped* pOverlapped)
    {
        _boundHandle.FreeNativeOverlapped(pOverlapped);

        SniPacket packet = slot.Packet!;
        int offset = slot.Offset;
        int end = slot.End;
        SniAsyncCallback callback = slot.Callback!;
        uint status;
        int refsToRelease = 0;
        List<(SniAsyncCallback Callback, SniPacket Packet, uint Status)>? syncDone = null;

        lock (_writeLock)
        {
            if (errorCode == 0 && numBytes > 0)
            {
                int nextOffset = offset + (int)numBytes;
                if (nextOffset < end)
                {
                    if (!SubmitPacketWriteLocked(slot, packet, nextOffset, end, callback, out status))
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
            slot.Packet = null;
            slot.Callback = null;
            refsToRelease++;

            while (_packetWriteQueue is { Count: > 0 } && !slot.InUse)
            {
                QueuedPacketWrite next = _packetWriteQueue.Dequeue();
                int nextStart = next.Packet.RawHeaderLength;
                int nextEnd = nextStart + next.Packet.Length;
                if (next.Packet.Length <= 0)
                {
                    (syncDone ??= new List<(SniAsyncCallback, SniPacket, uint)>(2)).Add((next.Callback, next.Packet, IsOpen ? TdsEnums.SNI_SUCCESS : TdsEnums.SNI_ERROR));
                    continue;
                }
                if (!TryAddRef())
                {
                    SetDisposedLastError();
                    (syncDone ??= new List<(SniAsyncCallback, SniPacket, uint)>(2)).Add((next.Callback, next.Packet, TdsEnums.SNI_ERROR));
                    continue;
                }
                slot.InUse = true;
                if (SubmitPacketWriteLocked(slot, next.Packet, nextStart, nextEnd, next.Callback, out uint nextStatus))
                {
                    slot.InUse = false;
                    slot.Packet = null;
                    slot.Callback = null;
                    refsToRelease++;
                    (syncDone ??= new List<(SniAsyncCallback, SniPacket, uint)>(2)).Add((next.Callback, next.Packet, nextStatus));
                }
            }
        }

        for (int i = 0; i < refsToRelease; i++)
        {
            ReleaseRef();
        }

        callback(packet, status);
        if (syncDone is not null)
        {
            for (int i = 0; i < syncDone.Count; i++)
            {
                var item = syncDone[i];
                item.Callback(item.Packet, item.Status);
            }
        }
    }

    private void DisposePacketIoResources()
    {
        Interlocked.Exchange(ref _packetReadPreAlloc, null)?.Dispose();
        _packetWriteSlot?.Dispose();
        _packetWriteSlot = null;
    }

    private readonly struct QueuedPacketWrite(SniPacket packet, SniAsyncCallback callback)
    {
        public readonly SniPacket Packet = packet;
        public readonly SniAsyncCallback Callback = callback;
    }

    [SupportedOSPlatform("windows")]
    private sealed class PacketWriteSlot : IDisposable
    {
        private readonly Win32OverlappedPipeTransport _owner;
        public readonly PreAllocatedOverlapped PreAlloc;
        public bool InUse;
        public SniPacket? Packet;
        public int Offset;
        public int End;
        public SniAsyncCallback? Callback;

        public PacketWriteSlot(Win32OverlappedPipeTransport owner)
        {
            _owner = owner;
            PreAlloc = PreAllocatedOverlapped.UnsafeCreate(s_packetWriteCallback, this, null);
        }

        public void OnCompleted(uint errorCode, uint numBytes, NativeOverlapped* ov) =>
            _owner.OnPacketWriteCompleted(this, errorCode, numBytes, ov);

        public void Dispose() => PreAlloc.Dispose();
    }
}

#endif
