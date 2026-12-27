// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Interop.Windows.Kernel32;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Win32.SafeHandles;

#nullable enable

namespace Microsoft.Data.SqlClient.ManagedSni;

[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Win32OverlappedPipeTransport : IDisposable
{
    private enum IoResult : byte { Completed, Pending, Error }

    private static readonly IOCompletionCallback s_directReadCallback = static (e, b, ov) => ((Win32OverlappedPipeTransport)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!).OnDirectReadCompleted(e, b, ov);
    private static readonly IOCompletionCallback s_asyncPipeCallback = static (e, b, ov) => ((PipeAsyncOp)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!).OnCompleted(e, b, ov);

    private readonly SafeFileHandle _handle;
    private readonly ThreadPoolBoundHandle _boundHandle;
    private readonly PreAllocatedOverlapped _readPreAlloc;
    private readonly Win32PipeStream _stream;
    private readonly Lock _writeLock = new();
    private int _refCount = 1, _disposed;
    private byte[]? _readDest;
    private ISniDirectCallback? _readCallback;
    private Queue<PendingWrite>? _writeQueue;
    private bool _streamAsyncWriteActive;
    private PipeAsyncOp? _asyncReadOp;
    private PipeAsyncOp?[]? _asyncWriteOps;
    private const int AsyncWriteOpPoolSize = 4;
    private const long InfiniteSyncReadDeadline = long.MaxValue;
    private long _syncReadDeadlineMs = InfiniteSyncReadDeadline;

    private Win32OverlappedPipeTransport(SafeFileHandle handle, ThreadPoolBoundHandle boundHandle)
    {
        _handle = handle;
        _boundHandle = boundHandle;
        _readPreAlloc = PreAllocatedOverlapped.UnsafeCreate(s_directReadCallback, this, null);
        _stream = new Win32PipeStream(this);
        InitWriteSlots();
    }

    internal Stream Stream => _stream;
    internal bool IsOpen => Volatile.Read(ref _disposed) == 0 && !_handle.IsClosed && !_handle.IsInvalid;

    internal void SetSyncReadTimeout(int timeoutInMilliseconds)
    {
        if (timeoutInMilliseconds == Timeout.Infinite)
        {
            Volatile.Write(ref _syncReadDeadlineMs, InfiniteSyncReadDeadline);
        }
        else if (timeoutInMilliseconds <= 0)
        {
            Volatile.Write(ref _syncReadDeadlineMs, long.MinValue);
        }
        else
        {
            long now = Environment.TickCount64;
            long deadline = now > InfiniteSyncReadDeadline - timeoutInMilliseconds
                ? InfiniteSyncReadDeadline - 1
                : now + timeoutInMilliseconds;
            Volatile.Write(ref _syncReadDeadlineMs, deadline);
        }
    }

    internal void ResetSyncReadTimeout() =>
        Volatile.Write(ref _syncReadDeadlineMs, InfiniteSyncReadDeadline);

    private int GetRemainingSyncReadTimeoutMs()
    {
        long deadline = Volatile.Read(ref _syncReadDeadlineMs);
        if (deadline == InfiniteSyncReadDeadline)
        {
            return Timeout.Infinite;
        }
        if (deadline == long.MinValue)
        {
            return 0;
        }
        long remaining = deadline - Environment.TickCount64;
        if (remaining <= 0)
        {
            return 0;
        }
        return remaining > int.MaxValue ? int.MaxValue : (int)remaining;
    }

    internal static bool TryConnect(string serverName, string pipeName, TimeoutTimer timeout, Guid connectionId, out Win32OverlappedPipeTransport? transport, out Exception? connectException)
    {
        transport = null; connectException = null;
        if (!OperatingSystem.IsWindows()) { return false; }

        string pipePath = $@"\\{(string.IsNullOrEmpty(serverName) ? "." : serverName)}\pipe\{pipeName.TrimStart('\\')}";
        const uint access = Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE;
        const uint flags = Kernel32.FILE_FLAG_OVERLAPPED | Kernel32.FILE_FLAG_WRITE_THROUGH;
        SafeFileHandle? handle = null;
        int retries = 0;

        while (true)
        {
            if (!timeout.IsInfinite && timeout.IsExpired) { connectException = new TimeoutException(); return false; }
            SafeFileHandle candidate = Kernel32.CreateFileW(pipePath, access, Kernel32.FILE_SHARE_NONE, 0, Kernel32.OPEN_EXISTING, flags, 0);
            if (!candidate.IsInvalid) { handle = candidate; break; }

            int error = Marshal.GetLastPInvokeError();
            candidate.Dispose();
            if (error == Kernel32.ERROR_PIPE_BUSY)
            {
                int waitMs = timeout.IsInfinite ? Kernel32.NMPWAIT_WAIT_FOREVER : timeout.MillisecondsRemainingInt;
                if (!timeout.IsInfinite && waitMs <= 0) { connectException = new TimeoutException(); return false; }
                if (Kernel32.WaitNamedPipeW(pipePath, waitMs)) { continue; }
                error = Marshal.GetLastPInvokeError();
                if (error == Kernel32.ERROR_SEM_TIMEOUT || (!timeout.IsInfinite && timeout.IsExpired)) { connectException = new TimeoutException(); return false; }
            }
            if (error == Kernel32.ERROR_FILE_NOT_FOUND && retries++ < 5)
            {
                int ms = timeout.IsInfinite ? 10 : Math.Min(10, timeout.MillisecondsRemainingInt);
                if (ms > 0) { Thread.Sleep(ms); continue; }
            }
            connectException = (!timeout.IsInfinite && timeout.IsExpired) ? new TimeoutException() : WrapWin32AsIOException(error);
            return false;
        }

        if (!Kernel32.SetFileCompletionNotificationModes(handle, Kernel32.FILE_SKIP_COMPLETION_PORT_ON_SUCCESS | Kernel32.FILE_SKIP_SET_EVENT_ON_HANDLE))
        {
            int err = Marshal.GetLastPInvokeError();
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(Win32OverlappedPipeTransport), EventType.ERR, "Connection Id {0}, SetFileCompletionNotificationModes failed for pipe {1}, Win32 error {2}", args0: connectionId, args1: pipePath, args2: err);
            handle.Dispose();
            return false;
        }
        try
        {
            transport = new Win32OverlappedPipeTransport(handle, ThreadPoolBoundHandle.BindHandle(handle));
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(Win32OverlappedPipeTransport), EventType.INFO, "Connection Id {0}, Connected via Win32 overlapped pipe {1}", args0: connectionId, args1: pipePath);
            return true;
        }
        catch (Exception ex)
        {
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(Win32OverlappedPipeTransport), EventType.ERR, "Connection Id {0}, BindHandle failed for pipe {1}: {2}", args0: connectionId, args1: pipePath, args2: ex.Message);
            handle.Dispose();
            return false;
        }
    }

    internal uint ReceiveAsyncDirect(byte[] destination, int maxRead, ISniDirectCallback callback, Guid connectionId, out int bytesRead)
    {
        bytesRead = 0;
        if (destination is null || maxRead <= 0 || destination.Length < maxRead) { SetConnTerminatedError(0); return TdsEnums.SNI_ERROR; }
        if (!TryAddRef()) { SetDisposedLastError(); return TdsEnums.SNI_ERROR; }

        // Callers pass connection-scoped POH-pinned _inBuff arrays; avoid per-packet GCHandle.Pin().
        byte* ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(destination));
        _readDest = destination;
        _readCallback = callback;
        NativeOverlapped* ov = AllocateZeroedOverlapped(_readPreAlloc);
        IoResult res = IssueIo(true, ptr, maxRead, ov, out int read, out int err, out Exception? ex);
        if (res == IoResult.Pending) { return TdsEnums.SNI_SUCCESS_IO_PENDING; }

        _readDest = null;
        _readCallback = null;
        _boundHandle.FreeNativeOverlapped(ov);
        ReleaseRef();
        if (res == IoResult.Completed) { if (read == 0) { SetConnTerminatedError(0); return TdsEnums.SNI_ERROR; } bytesRead = read; return TdsEnums.SNI_SUCCESS; }
        SetDirectError(ex, err, isRead: true);
        return TdsEnums.SNI_ERROR;
    }

    private void OnDirectReadCompleted(uint errorCode, uint numBytes, NativeOverlapped* pOverlapped)
    {
        byte[] dest = _readDest!;
        ISniDirectCallback callback = _readCallback!;
        _readDest = null;
        _readCallback = null;
        _boundHandle.FreeNativeOverlapped(pOverlapped);
        ReleaseRef();
        if ((errorCode == 0 || errorCode == Kernel32.ERROR_MORE_DATA) && numBytes > 0) { callback.OnDirectReadComplete(dest, (int)numBytes, TdsEnums.SNI_SUCCESS); return; }
        SetDirectError(null, (int)errorCode, isRead: true);
        callback.OnDirectReadComplete(dest, 0, TdsEnums.SNI_ERROR);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        if (!_handle.IsInvalid && !_handle.IsClosed) { Kernel32.CancelIoEx(_handle, null); }
        _handle.Dispose();
        ReleaseRef();
    }

    private bool TryAddRef()
    {
        if (Volatile.Read(ref _disposed) != 0) { return false; }
        for (int cur = Volatile.Read(ref _refCount); cur > 0; cur = Volatile.Read(ref _refCount))
        {
            if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
            {
                if (Volatile.Read(ref _disposed) != 0) { ReleaseRef(); return false; }
                return true;
            }
        }
        return false;
    }

    private void ReleaseRef()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _readPreAlloc.Dispose();
            _asyncReadOp?.Dispose();
            PipeAsyncOp?[]? writeOps = _asyncWriteOps;
            if (writeOps is not null)
            {
                for (int i = 0; i < writeOps.Length; i++)
                {
                    writeOps[i]?.Dispose();
                }
            }
            DisposeSyncAndSlotResources();
            DisposePacketIoResources();
            _boundHandle.Dispose();
        }
    }

    private IoResult IssueIo(bool isRead, byte* ptr, int length, NativeOverlapped* ov, out int xfer, out int error, out Exception? managedEx)
    {
        xfer = 0; error = 0; managedEx = null;
        try
        {
            if (isRead ? Kernel32.ReadFile(_handle, ptr, length, out xfer, ov) : Kernel32.WriteFile(_handle, ptr, length, out xfer, ov)) { return IoResult.Completed; }
            error = Marshal.GetLastPInvokeError();
            if (isRead && error == Kernel32.ERROR_MORE_DATA) { return IoResult.Completed; }
            return error == Kernel32.ERROR_IO_PENDING ? IoResult.Pending : IoResult.Error;
        }
        catch (Exception ex) { managedEx = ex; return IoResult.Error; }
    }

    private static IoResult IssueIoRaw(nint rawHandle, bool isRead, byte* ptr, int length, NativeOverlapped* ov, out int xfer, out int error)
    {
        xfer = 0; error = 0;
        if (isRead ? Kernel32.ReadFile(rawHandle, ptr, length, out xfer, ov) : Kernel32.WriteFile(rawHandle, ptr, length, out xfer, ov)) { return IoResult.Completed; }
        error = Marshal.GetLastPInvokeError();
        if (isRead && error == Kernel32.ERROR_MORE_DATA) { return IoResult.Completed; }
        return error == Kernel32.ERROR_IO_PENDING ? IoResult.Pending : IoResult.Error;
    }

    private NativeOverlapped* AllocateZeroedOverlapped(PreAllocatedOverlapped preAlloc) { NativeOverlapped* ov = _boundHandle.AllocateNativeOverlapped(preAlloc); ov->OffsetLow = 0; ov->OffsetHigh = 0; ov->EventHandle = IntPtr.Zero; return ov; }
    private static void SetDisposedLastError() => SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, new ObjectDisposedException(nameof(Win32OverlappedPipeTransport)));
    private static void SetConnTerminatedError(int nativeError) => SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, nativeError, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
    private static IOException WrapWin32AsIOException(int error) { Win32Exception inner = new(error); return new IOException(inner.Message, inner); }

    private static void SetDirectError(Exception? ex, int error, bool isRead)
    {
        if (ex is not null) { SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ex); return; }
        if (isRead && (error == 0 || error == Kernel32.ERROR_BROKEN_PIPE || error == Kernel32.ERROR_PIPE_NOT_CONNECTED)) { SetConnTerminatedError(error); return; }
        SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, new Win32Exception(error));
    }

    private PipeAsyncOp AcquireAsyncOp(bool isRead)
    {
        if (isRead)
        {
            PipeAsyncOp? op = Volatile.Read(ref _asyncReadOp);
            if (op is null) { PipeAsyncOp c = new(this, true, true); op = Interlocked.CompareExchange(ref _asyncReadOp, c, null); if (op is null) { op = c; } else { c.Dispose(); } }
            return op.TryAcquire() ? op : new PipeAsyncOp(this, true, false);
        }

        PipeAsyncOp?[]? pool = Volatile.Read(ref _asyncWriteOps);
        if (pool is null)
        {
            var created = new PipeAsyncOp?[AsyncWriteOpPoolSize];
            pool = Interlocked.CompareExchange(ref _asyncWriteOps, created, null) ?? created;
        }
        for (int i = 0; i < pool.Length; i++)
        {
            PipeAsyncOp? slot = Volatile.Read(ref pool[i]);
            if (slot is null)
            {
                PipeAsyncOp c = new(this, false, true);
                slot = Interlocked.CompareExchange(ref pool[i], c, null);
                if (slot is null)
                {
                    slot = c;
                }
                else
                {
                    c.Dispose();
                }
            }
            if (slot.TryAcquire())
            {
                return slot;
            }
        }
        return new PipeAsyncOp(this, false, false);
    }

    [SupportedOSPlatform("windows")]
    private sealed class PipeAsyncOp : IValueTaskSource<int>, IValueTaskSource, IDisposable
    {
        private readonly Win32OverlappedPipeTransport _transport;
        private readonly PreAllocatedOverlapped _preAlloc;
        private readonly Lock _cancelLock = new();
        private readonly bool _isRead, _isReusable;
        private ManualResetValueTaskSourceCore<int> _core;
        private int _inUse, _offset, _length;
        private MemoryHandle _pin;
        private NativeOverlapped* _overlapped;
        private bool _canceled;
        private CancellationToken _ct;
        private CancellationTokenRegistration _ctReg;
        public PipeAsyncOp(Win32OverlappedPipeTransport transport, bool isRead, bool isReusable)
        {
            _transport = transport;
            _isRead = isRead;
            _isReusable = isReusable;
            _core.RunContinuationsAsynchronously = true;
            _preAlloc = PreAllocatedOverlapped.UnsafeCreate(s_asyncPipeCallback, this, null);
        }
        public bool TryAcquire() => Interlocked.CompareExchange(ref _inUse, 1, 0) == 0;

        public ValueTask<int> StartRead(Memory<byte> buffer, CancellationToken ct)
        {
            NativeOverlapped* ov = null;
            try
            {
                _ct = ct;
                _canceled = false;
                _core.Reset();
                short token = _core.Version;
                if (ct.IsCancellationRequested)
                {
                    CleanupSync(null);
                    return ValueTask.FromCanceled<int>(ct);
                }

                _pin = buffer.Pin();
                _length = buffer.Length;
                ov = _transport.AllocateZeroedOverlapped(_preAlloc);
                bool canCancel = ct.CanBeCanceled;
                if (canCancel)
                {
                    _ctReg = ct.UnsafeRegister(static s => ((PipeAsyncOp)s!).Cancel(), this);
                }
                bool canceled = false;
                lock (_cancelLock)
                {
                    if (_canceled || ct.IsCancellationRequested)
                    {
                        canceled = true;
                    }
                    else
                    {
                        _overlapped = ov;
                    }
                }
                if (canceled)
                {
                    NativeOverlapped* toFree = ov;
                    ov = null;
                    CleanupSync(toFree);
                    return ValueTask.FromCanceled<int>(ct);
                }

                IoResult res = _transport.IssueIo(true, (byte*)_pin.Pointer, _length, ov, out int read, out int err, out Exception? ex);
                if (res == IoResult.Pending)
                {
                    if (canCancel)
                    {
                        lock (_cancelLock)
                        {
                            if ((_canceled || ct.IsCancellationRequested) && _overlapped == ov && _transport.IsOpen)
                            {
                                try { Kernel32.CancelIoEx(_transport._handle, ov); } catch (ObjectDisposedException) { }
                            }
                        }
                    }
                    return new ValueTask<int>(this, token);
                }
                NativeOverlapped* syncOv = ov;
                ov = null;
                CleanupSync(syncOv);
                if (res == IoResult.Completed) { return ValueTask.FromResult(read); }
                return (err == Kernel32.ERROR_BROKEN_PIPE || err == Kernel32.ERROR_PIPE_NOT_CONNECTED) ? ValueTask.FromResult(0) : ValueTask.FromException<int>(ex ?? MapAsyncError(err, ct));
            }
            catch
            {
                CleanupSync(ov);
                throw;
            }
        }

        public ValueTask StartWrite(ReadOnlyMemory<byte> buffer, CancellationToken ct)
        {
            bool writeGateAcquired = false;
            try
            {
                _ct = ct;
                _canceled = false;
                _core.Reset();
                short token = _core.Version;
                if (ct.IsCancellationRequested)
                {
                    CleanupSync(null);
                    return ValueTask.FromCanceled(ct);
                }

                _pin = buffer.Pin();
                _offset = 0;
                _length = buffer.Length;
                if (ct.CanBeCanceled) { _ctReg = ct.UnsafeRegister(static s => ((PipeAsyncOp)s!).Cancel(), this); }

                lock (_transport._writeLock)
                {
                    if (!_transport.IsOpen)
                    {
                        CleanupSync(null);
                        return ValueTask.FromException(new ObjectDisposedException(nameof(Win32PipeStream)));
                    }

                    if (_transport.IsAnyWriteActiveLocked() || _transport._writeQueue is { Count: > 0 })
                    {
                        (_transport._writeQueue ??= new Queue<PendingWrite>(4)).Enqueue(PendingWrite.ForStream(this));
                        return new ValueTask(this, token);
                    }

                    _transport._streamAsyncWriteActive = true;
                    writeGateAcquired = true;
                }

                if (PumpWrite(out Exception? err)) { return new ValueTask(this, token); }
                writeGateAcquired = false;
                _transport.OnStreamAsyncWriteFinished();
                CleanupSync(null);
                return err is null ? ValueTask.CompletedTask : err is OperationCanceledException ? ValueTask.FromCanceled(ct) : ValueTask.FromException(err);
            }
            catch
            {
                if (writeGateAcquired)
                {
                    _transport.OnStreamAsyncWriteFinished();
                }
                CleanupSync(null);
                throw;
            }
        }

        internal void ResumeQueuedWrite()
        {
            Exception? writeErr;
            try
            {
                if (PumpWrite(out writeErr))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                writeErr = ex;
            }

            try
            {
                _transport.OnStreamAsyncWriteFinished();
            }
            catch
            {
                // Do not let an unrelated drained callback exception clobber this write's completion result.
            }
            finally
            {
                FinishAsyncCleanup();
            }

            if (writeErr is null)
            {
                _core.SetResult(0);
            }
            else
            {
                _core.SetException(writeErr);
            }
        }

        private bool PumpWrite(out Exception? failure)
        {
            failure = null;
            bool canCancel = _ct.CanBeCanceled;
            while (_offset < _length)
            {
                if (canCancel && _ct.IsCancellationRequested) { failure = new OperationCanceledException(_ct); return false; }
                NativeOverlapped* ov = _transport.AllocateZeroedOverlapped(_preAlloc);
                lock (_cancelLock)
                {
                    if (_canceled || (canCancel && _ct.IsCancellationRequested))
                    {
                        _transport._boundHandle.FreeNativeOverlapped(ov);
                        failure = new OperationCanceledException(_ct);
                        return false;
                    }
                    _overlapped = ov;
                }
                IoResult res = _transport.IssueIo(false, (byte*)_pin.Pointer + _offset, _length - _offset, ov, out int written, out int err, out Exception? ex);
                if (res == IoResult.Pending)
                {
                    if (canCancel)
                    {
                        lock (_cancelLock)
                        {
                            if ((_canceled || _ct.IsCancellationRequested) && _overlapped == ov && _transport.IsOpen)
                            {
                                try { Kernel32.CancelIoEx(_transport._handle, ov); } catch (ObjectDisposedException) { }
                            }
                        }
                    }
                    return true;
                }
                lock (_cancelLock) { _overlapped = null; }
                _transport._boundHandle.FreeNativeOverlapped(ov);
                if (res == IoResult.Completed && written > 0) { _offset += written; continue; }
                failure = ex ?? MapAsyncError(res == IoResult.Completed ? Kernel32.ERROR_BROKEN_PIPE : err, _ct);
                return false;
            }
            return false;
        }

        public void OnCompleted(uint errorCode, uint numBytes, NativeOverlapped* pOverlapped)
        {
            lock (_cancelLock) { _overlapped = null; }
            _transport._boundHandle.FreeNativeOverlapped(pOverlapped);
            if (_isRead)
            {
                FinishAsyncCleanup();
                if (errorCode == 0 || errorCode == Kernel32.ERROR_MORE_DATA) { _core.SetResult((int)numBytes); }
                else if (errorCode == Kernel32.ERROR_BROKEN_PIPE || errorCode == Kernel32.ERROR_PIPE_NOT_CONNECTED) { _core.SetResult(0); }
                else { _core.SetException(MapAsyncError((int)errorCode, _ct)); }
                return;
            }
            Exception? writeErr;
            if (errorCode == 0 && numBytes > 0)
            {
                try
                {
                    _offset += (int)numBytes;
                    if (PumpWrite(out writeErr))
                    {
                        return;
                    }
                }
                catch (Exception ex)
                {
                    writeErr = ex;
                }
            }
            else
            {
                writeErr = MapAsyncError(errorCode == 0 ? Kernel32.ERROR_BROKEN_PIPE : (int)errorCode, _ct);
            }

            try
            {
                _transport.OnStreamAsyncWriteFinished();
            }
            catch
            {
                // Do not let an unrelated drained callback exception clobber this write's completion result.
            }
            finally
            {
                FinishAsyncCleanup();
            }

            if (writeErr is null)
            {
                _core.SetResult(0);
            }
            else
            {
                _core.SetException(writeErr);
            }
        }

        private void Cancel()
        {
            lock (_cancelLock)
            {
                _canceled = true;
                if (_overlapped != null && _transport.IsOpen)
                {
                    try { Kernel32.CancelIoEx(_transport._handle, _overlapped); } catch (ObjectDisposedException) { }
                }
            }
        }
        private void FinishAsyncCleanup() { if (_ct.CanBeCanceled) { _ctReg.Dispose(); _ctReg = default; } _pin.Dispose(); _pin = default; _transport.ReleaseRef(); }
        private void CleanupSync(NativeOverlapped* ov) { if (ov != null) { lock (_cancelLock) { _overlapped = null; } _transport._boundHandle.FreeNativeOverlapped(ov); } FinishAsyncCleanup(); _ct = default; ReleaseReusable(); }
        private Exception MapAsyncError(int err, CancellationToken ct) =>
            err == Kernel32.ERROR_OPERATION_ABORTED && ct.IsCancellationRequested ? new OperationCanceledException(ct) :
            err == Kernel32.ERROR_OPERATION_ABORTED && !_transport.IsOpen ? new ObjectDisposedException(nameof(Win32PipeStream)) : WrapWin32AsIOException(err);
        private void ReleaseReusable() { if (_isReusable) Volatile.Write(ref _inUse, 0); else _preAlloc.Dispose(); }
        private int GetResultCore(short token) { try { return _core.GetResult(token); } finally { _ct = default; ReleaseReusable(); } }
        int IValueTaskSource<int>.GetResult(short token) => GetResultCore(token);
        void IValueTaskSource.GetResult(short token) => GetResultCore(token);
        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource<int>.OnCompleted(Action<object?> c, object? s, short t, ValueTaskSourceOnCompletedFlags f) => _core.OnCompleted(c, s, t, f);
        void IValueTaskSource.OnCompleted(Action<object?> c, object? s, short t, ValueTaskSourceOnCompletedFlags f) => _core.OnCompleted(c, s, t, f);
        public void Dispose() => _preAlloc.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private sealed class Win32PipeStream(Win32OverlappedPipeTransport transport) : Stream
    {
        private readonly Win32OverlappedPipeTransport _transport = transport;
        public override bool CanRead => _transport.IsOpen;
        public override bool CanWrite => _transport.IsOpen;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) { ValidateBufferArguments(buffer, offset, count); return Read(buffer.AsSpan(offset, count)); }
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }
            int timeoutMs = _transport.GetRemainingSyncReadTimeoutMs();
            int bytesRead;
            fixed (byte* p = buffer)
            {
                bytesRead = _transport.SyncIo(true, p, buffer.Length, timeoutMs, out bool timedOut);
                if (timedOut)
                {
                    throw new TimeoutException(Strings.SNI_ERROR_11);
                }
            }
            return bytesRead;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return ValueTask.FromCanceled<int>(ct);
            if (!_transport.TryAddRef()) return ValueTask.FromException<int>(new ObjectDisposedException(nameof(Win32PipeStream)));
            if (buffer.IsEmpty) { _transport.ReleaseRef(); return ValueTask.FromResult(0); }
            return _transport.AcquireAsyncOp(true).StartRead(buffer, ct);
        }
        public override void Write(byte[] buffer, int offset, int count) { ValidateBufferArguments(buffer, offset, count); Write(buffer.AsSpan(offset, count)); }
        public override void Write(ReadOnlySpan<byte> buffer) { if (buffer.IsEmpty) return; fixed (byte* p = buffer) _transport.SyncIo(false, p, buffer.Length, Timeout.Infinite, out _); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);
            if (!_transport.TryAddRef()) return ValueTask.FromException(new ObjectDisposedException(nameof(Win32PipeStream)));
            if (buffer.IsEmpty) { _transport.ReleaseRef(); return ValueTask.CompletedTask; }
            return _transport.AcquireAsyncOp(false).StartWrite(buffer, ct);
        }
        protected override void Dispose(bool disposing) { if (disposing) _transport.Dispose(); base.Dispose(disposing); }
    }
}

#endif
