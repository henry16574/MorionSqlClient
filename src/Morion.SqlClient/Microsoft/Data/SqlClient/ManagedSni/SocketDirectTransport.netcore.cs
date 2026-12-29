// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

#nullable enable

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// Direct <see cref="Socket"/> transport using two pre-allocated, reusable
    /// <see cref="SocketAsyncEventArgs"/> instances to eliminate per-I/O <c>NetworkStream</c>
    /// and <c>Task</c> allocations on non-TLS TCP connections.
    /// </summary>
    internal sealed class SocketDirectTransport : IDisposable
    {
        private readonly Socket _socket;
        private readonly SocketAsyncEventArgs _readArgs;
        private readonly SocketAsyncEventArgs _writeArgs;
        private readonly Lock _writeLock = new();

        private int _refCount = 1;
        private int _disposed;
        private int _lastReceiveTimeout = Timeout.Infinite;
        private byte[]? _readDest;
        private ISniDirectCallback? _readCallback;

        private bool _writeActive;
        private ManualResetEventSlim? _writeIdleEvent;
        private byte[]? _writeBuffer;
        private int _writeOffset;
        private int _writeEnd;
        private ISniDirectCallback? _writeCallback;
        private SniPacket? _writePacket;
        private SniAsyncCallback? _writePacketCallback;
        private Queue<QueuedWrite>? _writeQueue;

        internal SocketDirectTransport(Socket socket)
        {
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
            _readArgs = new SocketAsyncEventArgs();
            _readArgs.Completed += OnReadCompleted;
            _writeArgs = new SocketAsyncEventArgs();
            _writeArgs.Completed += OnWriteCompleted;
        }

        internal bool IsOpen => Volatile.Read(ref _disposed) == 0;

        internal void ResetReceiveTimeout()
        {
            if (_lastReceiveTimeout == Timeout.Infinite)
            {
                return;
            }

            SyncResetReceiveTimeout();
        }

        internal void SyncResetReceiveTimeout()
        {
            try
            {
                _socket.ReceiveTimeout = Timeout.Infinite;
                _lastReceiveTimeout = Timeout.Infinite;
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        internal uint ReceiveDirect(Span<byte> destination, int maxRead, int timeoutInMilliseconds, out int bytesRead)
        {
            bytesRead = 0;
            if (!TryAddRef())
            {
                SetDisposedError();
                return TdsEnums.SNI_ERROR;
            }

            try
            {
                int desiredTimeout;
                if (timeoutInMilliseconds > 0)
                {
                    desiredTimeout = timeoutInMilliseconds;
                }
                else if (timeoutInMilliseconds == -1)
                {
                    desiredTimeout = Timeout.Infinite;
                }
                else
                {
                    SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                    return TdsEnums.SNI_WAIT_TIMEOUT;
                }

                if (desiredTimeout != _lastReceiveTimeout)
                {
                    _socket.ReceiveTimeout = desiredTimeout;
                    _lastReceiveTimeout = desiredTimeout;
                }

                if (maxRead <= 0 || maxRead > destination.Length)
                {
                    SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.InvalidParameterError, Strings.SNI_ERROR_5);
                    return TdsEnums.SNI_ERROR;
                }

                bytesRead = _socket.Receive(destination.Slice(0, maxRead), SocketFlags.None);
                if (bytesRead == 0)
                {
                    SetConnTerminatedError();
                    return TdsEnums.SNI_ERROR;
                }

                return TdsEnums.SNI_SUCCESS;
            }
            catch (ObjectDisposedException ode)
            {
                SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, ode);
                return TdsEnums.SNI_ERROR;
            }
            catch (SocketException se)
            {
                ResetReceiveTimeout();
                SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, se);
                return se.SocketErrorCode == SocketError.TimedOut ? TdsEnums.SNI_WAIT_TIMEOUT : TdsEnums.SNI_ERROR;
            }
            finally
            {
                ReleaseRef();
            }
        }

        internal uint SendDirect(ReadOnlySpan<byte> data)
        {
            if (!TryAddRef())
            {
                SetDisposedError();
                return TdsEnums.SNI_ERROR;
            }

            // Serialize synchronous sends with any in-flight SendAsyncDirect so TCP byte streams never interleave.
            while (true)
            {
                ManualResetEventSlim idleEv;
                lock (_writeLock)
                {
                    if (!_writeActive)
                    {
                        _writeActive = true;
                        break;
                    }
                    idleEv = _writeIdleEvent ??= new ManualResetEventSlim(false);
                    idleEv.Reset();
                }
                idleEv.Wait();
            }

            uint result;
            try
            {
                while (!data.IsEmpty)
                {
                    int sent = _socket.Send(data, SocketFlags.None);
                    if (sent <= 0)
                    {
                        SetConnTerminatedError();
                        result = TdsEnums.SNI_ERROR;
                        goto Finish;
                    }
                    data = data.Slice(sent);
                }
                result = TdsEnums.SNI_SUCCESS;
            }
            catch (ObjectDisposedException ode)
            {
                SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, ode);
                result = TdsEnums.SNI_ERROR;
            }
            catch (SocketException se)
            {
                SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, se);
                result = TdsEnums.SNI_ERROR;
            }

        Finish:
            int refsToRelease = 1;
            List<CompletedWrite>? drainedSync = null;
            try
            {
                if (TryDequeueWrite(out QueuedWrite next))
                {
                    SniError saved = SniLoadHandle.LastError;
                    DrainQueuedWritesNoCallback(next, ref refsToRelease, ref drainedSync);
                    if (result != TdsEnums.SNI_SUCCESS)
                    {
                        SniLoadHandle.LastError = saved;
                    }
                }
            }
            finally
            {
                ReleaseRefs(refsToRelease);
            }
            // Dispatch any drained async callbacks on the ThreadPool so callers holding SniTcpHandle locks never re-enter or deadlock.
            if (drainedSync is { Count: > 0 })
            {
                ThreadPool.UnsafeQueueUserWorkItem(static list => InvokeCompletedWrites(list), drainedSync, preferLocal: false);
            }
            return result;
        }

        internal uint ReceiveAsyncDirect(byte[] destination, int maxRead, ISniDirectCallback callback, out int bytesRead)
        {
            bytesRead = 0;
            if (destination is null || maxRead <= 0 || destination.Length < maxRead)
            {
                SetConnTerminatedError();
                return TdsEnums.SNI_ERROR;
            }
            if (!TryAddRef())
            {
                SetDisposedError();
                return TdsEnums.SNI_ERROR;
            }

            _readDest = destination;
            _readCallback = callback;
            _readArgs.SetBuffer(destination, 0, maxRead);

            bool pending;
            try
            {
                pending = _socket.ReceiveAsync(_readArgs);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                _readDest = null;
                _readCallback = null;
                _readArgs.SetBuffer(null, 0, 0);
                ReleaseRef();
                SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, ex);
                return TdsEnums.SNI_ERROR;
            }

            if (pending)
            {
                return TdsEnums.SNI_SUCCESS_IO_PENDING;
            }

            SocketError error = _readArgs.SocketError;
            int transferred = _readArgs.BytesTransferred;
            _readDest = null;
            _readCallback = null;
            _readArgs.SetBuffer(null, 0, 0);
            ReleaseRef();

            if (error == SocketError.Success && transferred > 0)
            {
                bytesRead = transferred;
                return TdsEnums.SNI_SUCCESS;
            }

            if (error == SocketError.Success)
            {
                SetConnTerminatedError();
            }
            else
            {
                SetSocketError(error);
            }
            return TdsEnums.SNI_ERROR;
        }

        private void OnReadCompleted(object? sender, SocketAsyncEventArgs e)
        {
            byte[] dest = _readDest!;
            ISniDirectCallback callback = _readCallback!;
            SocketError error = e.SocketError;
            int transferred = e.BytesTransferred;

            _readDest = null;
            _readCallback = null;
            e.SetBuffer(null, 0, 0);
            ReleaseRef();

            if (error == SocketError.Success && transferred > 0)
            {
                callback.OnDirectReadComplete(dest, transferred, TdsEnums.SNI_SUCCESS);
                return;
            }

            if (error == SocketError.Success)
            {
                SetConnTerminatedError();
            }
            else
            {
                SetSocketError(error);
            }
            callback.OnDirectReadComplete(dest, 0, TdsEnums.SNI_ERROR);
        }

        internal uint SendAsyncDirect(byte[] buffer, int length, ISniDirectCallback callback)
        {
            if (length <= 0)
            {
                if (IsOpen) return TdsEnums.SNI_SUCCESS;
                SetDisposedError();
                return TdsEnums.SNI_ERROR;
            }

            lock (_writeLock)
            {
                if (!IsOpen)
                {
                    SetDisposedError();
                    return TdsEnums.SNI_ERROR;
                }
                if (_writeActive)
                {
                    (_writeQueue ??= new Queue<QueuedWrite>(2)).Enqueue(QueuedWrite.ForDirect(buffer, length, callback));
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }
                if (!TryAddRef())
                {
                    SetDisposedError();
                    return TdsEnums.SNI_ERROR;
                }
                _writeActive = true;
            }

            int refsToRelease = 1;
            uint status;
            List<CompletedWrite>? drainedSync = null;
            try
            {
                if (!StartOrContinueWrite(buffer, 0, length, callback, packet: null, packetCallback: null, out status))
                {
                    refsToRelease = 0;
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }

                if (TryDequeueWrite(out QueuedWrite next))
                {
                    SniError saved = SniLoadHandle.LastError;
                    DrainQueuedWritesNoCallback(next, ref refsToRelease, ref drainedSync);
                    if (status != TdsEnums.SNI_SUCCESS)
                    {
                        SniLoadHandle.LastError = saved;
                    }
                }
            }
            finally
            {
                ReleaseRefs(refsToRelease);
            }

            if (drainedSync is { Count: > 0 })
            {
                ThreadPool.UnsafeQueueUserWorkItem(static list => InvokeCompletedWrites(list), drainedSync, preferLocal: false);
            }
            return status;
        }

        internal uint SendPacketAsync(SniPacket packet, SniAsyncCallback callback)
        {
            int start = packet.RawHeaderLength;
            int length = packet.Length;
            if (length <= 0)
            {
                if (IsOpen) return TdsEnums.SNI_SUCCESS;
                SetDisposedError();
                return TdsEnums.SNI_ERROR;
            }

            lock (_writeLock)
            {
                if (!IsOpen)
                {
                    SetDisposedError();
                    return TdsEnums.SNI_ERROR;
                }
                if (_writeActive)
                {
                    (_writeQueue ??= new Queue<QueuedWrite>(2)).Enqueue(QueuedWrite.ForPacket(packet, callback));
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }
                if (!TryAddRef())
                {
                    SetDisposedError();
                    return TdsEnums.SNI_ERROR;
                }
                _writeActive = true;
            }

            int refsToRelease = 1;
            uint status;
            List<CompletedWrite>? drainedSync = null;
            try
            {
                if (!StartOrContinueWrite(packet.RawBuffer, start, start + length, callback: null, packet, callback, out status))
                {
                    refsToRelease = 0;
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }

                if (TryDequeueWrite(out QueuedWrite next))
                {
                    SniError saved = SniLoadHandle.LastError;
                    DrainQueuedWritesNoCallback(next, ref refsToRelease, ref drainedSync);
                    if (status != TdsEnums.SNI_SUCCESS)
                    {
                        SniLoadHandle.LastError = saved;
                    }
                }
            }
            finally
            {
                ReleaseRefs(refsToRelease);
            }

            if (drainedSync is { Count: > 0 })
            {
                ThreadPool.UnsafeQueueUserWorkItem(static list => InvokeCompletedWrites(list), drainedSync, preferLocal: false);
            }
            return status;
        }

        private bool StartOrContinueWrite(
            byte[] buffer,
            int offset,
            int end,
            ISniDirectCallback? callback,
            SniPacket? packet,
            SniAsyncCallback? packetCallback,
            out uint status)
        {
            while (offset < end)
            {
                _writeBuffer = buffer;
                _writeOffset = offset;
                _writeEnd = end;
                _writeCallback = callback;
                _writePacket = packet;
                _writePacketCallback = packetCallback;
                _writeArgs.SetBuffer(buffer, offset, end - offset);

                bool pending;
                try
                {
                    pending = _socket.SendAsync(_writeArgs);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                    _writeBuffer = null;
                    _writeCallback = null;
                    _writePacket = null;
                    _writePacketCallback = null;
                    _writeArgs.SetBuffer(null, 0, 0);
                    SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, ex);
                    status = TdsEnums.SNI_ERROR;
                    return true;
                }

                if (pending)
                {
                    status = TdsEnums.SNI_SUCCESS_IO_PENDING;
                    return false;
                }

                SocketError error = _writeArgs.SocketError;
                int transferred = _writeArgs.BytesTransferred;
                _writeArgs.SetBuffer(null, 0, 0);

                if (error == SocketError.Success && transferred > 0)
                {
                    offset += transferred;
                    continue;
                }

                _writeBuffer = null;
                _writeCallback = null;
                _writePacket = null;
                _writePacketCallback = null;
                if (error == SocketError.Success)
                {
                    SetConnTerminatedError();
                }
                else
                {
                    SetSocketError(error);
                }
                status = TdsEnums.SNI_ERROR;
                return true;
            }

            _writeBuffer = null;
            _writeCallback = null;
            _writePacket = null;
            _writePacketCallback = null;
            status = TdsEnums.SNI_SUCCESS;
            return true;
        }

        private void OnWriteCompleted(object? sender, SocketAsyncEventArgs e)
        {
            byte[] buffer = _writeBuffer!;
            int offset = _writeOffset;
            int end = _writeEnd;
            ISniDirectCallback? callback = _writeCallback;
            SniPacket? packet = _writePacket;
            SniAsyncCallback? packetCallback = _writePacketCallback;
            SocketError error = e.SocketError;
            int transferred = e.BytesTransferred;

            _writeBuffer = null;
            _writeCallback = null;
            _writePacket = null;
            _writePacketCallback = null;
            e.SetBuffer(null, 0, 0);

            int refsToRelease = 1;
            uint status;
            SniError? primaryError = null;
            List<CompletedWrite>? drainedSync = null;
            try
            {
                if (error == SocketError.Success && transferred > 0)
                {
                    int nextOffset = offset + transferred;
                    if (nextOffset < end)
                    {
                        if (!StartOrContinueWrite(buffer, nextOffset, end, callback, packet, packetCallback, out status))
                        {
                            refsToRelease = 0;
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
                    if (error == SocketError.Success)
                    {
                        SetConnTerminatedError();
                    }
                    else
                    {
                        SetSocketError(error);
                    }
                    status = TdsEnums.SNI_ERROR;
                }

                // Advance the write pump (either arming the next kernel async send or clearing _writeActive)
                // BEFORE releasing transport refs or invoking user continuations so _writeIdleEvent cannot
                // be disposed under TryDequeueWrite and sync continuations calling SendDirect cannot deadlock.
                if (status != TdsEnums.SNI_SUCCESS)
                {
                    primaryError = SniLoadHandle.LastError;
                }
                if (TryDequeueWrite(out QueuedWrite next))
                {
                    DrainQueuedWritesNoCallback(next, ref refsToRelease, ref drainedSync);
                }
            }
            finally
            {
                ReleaseRefs(refsToRelease);
            }

            try
            {
                if (primaryError is not null)
                {
                    SniLoadHandle.LastError = primaryError;
                }
                if (callback is not null)
                {
                    callback.OnDirectWriteComplete(buffer, status);
                }
                else
                {
                    packetCallback!(packet!, status);
                }
            }
            finally
            {
                InvokeCompletedWrites(drainedSync);
            }
        }

        private void DrainQueuedWritesNoCallback(QueuedWrite next, ref int refsToRelease, ref List<CompletedWrite>? drainedSync)
        {
            while (true)
            {
                uint status;
                if (!TryAddRef())
                {
                    SetDisposedError();
                    status = TdsEnums.SNI_ERROR;
                }
                else if (next.Packet is not null)
                {
                    int start = next.Packet.RawHeaderLength;
                    int length = next.Packet.Length;
                    if (length <= 0)
                    {
                        refsToRelease++;
                        if (IsOpen)
                        {
                            status = TdsEnums.SNI_SUCCESS;
                        }
                        else
                        {
                            SetDisposedError();
                            status = TdsEnums.SNI_ERROR;
                        }
                    }
                    else
                    {
                        refsToRelease++;
                        if (!StartOrContinueWrite(next.Packet.RawBuffer, start, start + length, callback: null, next.Packet, next.PacketCallback, out status))
                        {
                            refsToRelease--;
                            return;
                        }
                    }
                }
                else
                {
                    refsToRelease++;
                    if (!StartOrContinueWrite(next.Buffer!, 0, next.Length, next.Callback, packet: null, packetCallback: null, out status))
                    {
                        refsToRelease--;
                        return;
                    }
                }

                (drainedSync ??= new List<CompletedWrite>(2)).Add(new CompletedWrite(next.Callback, next.Buffer, next.PacketCallback, next.Packet, status, status == TdsEnums.SNI_SUCCESS ? null : SniLoadHandle.LastError));
                if (!TryDequeueWrite(out next))
                {
                    return;
                }
            }
        }

        private static void InvokeCompletedWrites(List<CompletedWrite>? completed)
        {
            if (completed is null)
            {
                return;
            }
            for (int i = 0; i < completed.Count; i++)
            {
                completed[i].Invoke();
            }
        }

        private bool TryDequeueWrite(out QueuedWrite next)
        {
            lock (_writeLock)
            {
                if (_writeQueue is { Count: > 0 })
                {
                    next = _writeQueue.Dequeue();
                    return true;
                }
                _writeActive = false;
                _writeIdleEvent?.Set();
                next = default;
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            ReleaseRef();
        }

        private bool TryAddRef()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }
            for (int cur = Volatile.Read(ref _refCount); cur > 0; cur = Volatile.Read(ref _refCount))
            {
                if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        ReleaseRef();
                        return false;
                    }
                    return true;
                }
            }
            return false;
        }

        private void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                DisposeManagedResources();
            }
        }

        private void ReleaseRefs(int count)
        {
            if (count <= 0)
            {
                return;
            }
            if (Interlocked.Add(ref _refCount, -count) == 0)
            {
                DisposeManagedResources();
            }
        }

        private void DisposeManagedResources()
        {
            _readArgs.Dispose();
            _writeArgs.Dispose();
            _writeIdleEvent?.Dispose();
            _writeIdleEvent = null;
        }

        private static void SetDisposedError() =>
            SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, new ObjectDisposedException(nameof(SocketDirectTransport)));

        private static void SetConnTerminatedError() =>
            SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);

        private static void SetSocketError(SocketError error) =>
            SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, new SocketException((int)error));

        private readonly struct QueuedWrite
        {
            public readonly byte[]? Buffer;
            public readonly int Length;
            public readonly ISniDirectCallback? Callback;
            public readonly SniPacket? Packet;
            public readonly SniAsyncCallback? PacketCallback;

            private QueuedWrite(byte[]? buffer, int length, ISniDirectCallback? callback, SniPacket? packet, SniAsyncCallback? packetCallback)
            {
                Buffer = buffer;
                Length = length;
                Callback = callback;
                Packet = packet;
                PacketCallback = packetCallback;
            }

            public static QueuedWrite ForDirect(byte[] buffer, int length, ISniDirectCallback callback) =>
                new(buffer, length, callback, null, null);

            public static QueuedWrite ForPacket(SniPacket packet, SniAsyncCallback callback) =>
                new(null, 0, null, packet, callback);
        }

        private readonly struct CompletedWrite(
            ISniDirectCallback? directCallback,
            byte[]? buffer,
            SniAsyncCallback? packetCallback,
            SniPacket? packet,
            uint status,
            SniError? error)
        {
            public void Invoke()
            {
                if (status != TdsEnums.SNI_SUCCESS && error is not null)
                {
                    SniLoadHandle.LastError = error;
                }
                if (directCallback is not null)
                {
                    directCallback.OnDirectWriteComplete(buffer!, status);
                }
                else
                {
                    packetCallback!(packet!, status);
                }
            }
        }
    }
}

#endif
