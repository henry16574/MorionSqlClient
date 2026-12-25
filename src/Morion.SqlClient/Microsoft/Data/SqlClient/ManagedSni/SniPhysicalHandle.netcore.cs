// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Utilities;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    internal abstract class SniPhysicalHandle : SniHandle
    {
        protected const int DefaultPoolSize = 4;

        private static int s_packetId;

        private ObjectPool<SniPacket> _pool;
        protected bool _isMarsLowerHandle;
        protected bool _usePinnedPool;
        private bool _disposed;
        private DirectReadAwaiterState _directReadState;
        private readonly ObjectPool<DirectWriteAwaiterState> _directWritePool = new(4);

        protected virtual bool PreferPinnedMarsPackets => false;

        protected SniPhysicalHandle(int poolSize = DefaultPoolSize)
        {
            _pool = new ObjectPool<SniPacket>(poolSize);
        }

        internal override void EnableMarsMode()
        {
            _isMarsLowerHandle = true;
            _usePinnedPool = PreferPinnedMarsPackets;
            var marsPool = new ObjectPool<SniPacket>(32);
            while (_pool.TryGet(out SniPacket existing))
            {
                if (!marsPool.TryReturn(existing))
                {
                    existing.Release();
                }
            }
            _pool = marsPool;
        }

        protected uint TryReceiveAsyncDirectCore(Stream stream, byte[] destination, int maxRead, ISniDirectCallback callback, SniProviders provider, out int bytesRead)
        {
            ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter;
            try
            {
                ValueTask<int> vt = stream.ReadAsync(destination.AsMemory(0, maxRead), CancellationToken.None);
                if (vt.IsCompletedSuccessfully)
                {
                    bytesRead = vt.Result;
                    if (bytesRead == 0)
                    {
                        SniLoadHandle.LastError = new SniError(provider, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: ConnectionId);
                        return TdsEnums.SNI_ERROR;
                    }
                    return TdsEnums.SNI_SUCCESS;
                }

                if (vt.IsCompleted)
                {
                    bytesRead = vt.GetAwaiter().GetResult();
                    if (bytesRead == 0)
                    {
                        SniLoadHandle.LastError = new SniError(provider, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: ConnectionId);
                        return TdsEnums.SNI_ERROR;
                    }
                    return TdsEnums.SNI_SUCCESS;
                }

                awaiter = vt.ConfigureAwait(false).GetAwaiter();
            }
            catch (Exception e)
            {
                bytesRead = 0;
                SniLoadHandle.LastError = new SniError(provider, SniCommon.InternalExceptionError, e);
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, Internal Exception occurred while reading data: {1}", args0: ConnectionId, args1: e?.Message);
                return TdsEnums.SNI_ERROR;
            }

            // Schedule outside try/catch so an inline continuation exception never returns SNI_ERROR
            // and causes callers to double-decrement _pendingCallbacks.
            bytesRead = 0;
            AcquireReadAwaiterState().Schedule(awaiter, destination, callback, provider);
            return TdsEnums.SNI_SUCCESS_IO_PENDING;
        }

        protected uint TrySendAsyncDirectCore(Stream stream, byte[] buffer, int length, ISniDirectCallback callback, SniProviders provider)
        {
            ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter;
            try
            {
                ValueTask vt = stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);
                if (vt.IsCompletedSuccessfully || vt.IsCompleted)
                {
                    vt.GetAwaiter().GetResult();
                    return TdsEnums.SNI_SUCCESS;
                }

                awaiter = vt.ConfigureAwait(false).GetAwaiter();
            }
            catch (Exception e)
            {
                SniLoadHandle.LastError = new SniError(provider, SniCommon.InternalExceptionError, e);
#if DEBUG
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, Internal Exception occurred while writing data: {1}", args0: ConnectionId, args1: e?.Message);
#endif
                return TdsEnums.SNI_ERROR;
            }

            // Schedule outside try/catch so an inline continuation exception never returns SNI_ERROR
            // and causes callers to double-decrement _asyncWriteCount.
            AcquireWriteAwaiterState().Schedule(awaiter, buffer, callback, provider);
            return TdsEnums.SNI_SUCCESS_IO_PENDING;
        }

        private DirectReadAwaiterState AcquireReadAwaiterState()
        {
            DirectReadAwaiterState state = Volatile.Read(ref _directReadState);
            if (state is null)
            {
                DirectReadAwaiterState created = new DirectReadAwaiterState(this, isReusable: true);
                state = Interlocked.CompareExchange(ref _directReadState, created, null) ?? created;
            }

            return Interlocked.CompareExchange(ref state._inUse, 1, 0) == 0
                ? state
                : new DirectReadAwaiterState(this, isReusable: false);
        }

        private DirectWriteAwaiterState AcquireWriteAwaiterState() =>
            _directWritePool.TryGet(out DirectWriteAwaiterState state)
                ? state
                : new DirectWriteAwaiterState(this, isReusable: true);

        private void ReturnWriteAwaiterState(DirectWriteAwaiterState state)
        {
            if (state.IsReusable)
            {
                _directWritePool.TryReturn(state);
            }
        }

        private sealed class DirectReadAwaiterState
        {
            private readonly SniPhysicalHandle _owner;
            private readonly Action _onCompleted;
            private readonly bool _isReusable;
            internal int _inUse;
            private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _awaiter;
            private byte[] _buffer;
            private ISniDirectCallback _callback;
            private SniProviders _provider;

            public DirectReadAwaiterState(SniPhysicalHandle owner, bool isReusable)
            {
                _owner = owner;
                _isReusable = isReusable;
                _onCompleted = OnCompleted;
            }

            public void Schedule(
                ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter,
                byte[] destination,
                ISniDirectCallback callback,
                SniProviders provider)
            {
                _awaiter = awaiter;
                _buffer = destination;
                _callback = callback;
                _provider = provider;
                awaiter.UnsafeOnCompleted(_onCompleted);
            }

            private void OnCompleted()
            {
                ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter = _awaiter;
                byte[] destination = _buffer;
                ISniDirectCallback callback = _callback;
                SniProviders provider = _provider;

                _awaiter = default;
                _buffer = null;
                _callback = null;
                if (_isReusable)
                {
                    Volatile.Write(ref _inUse, 0);
                }

                int bytesRead = 0;
                uint status = TdsEnums.SNI_SUCCESS;
                try
                {
                    bytesRead = awaiter.GetResult();
                    if (bytesRead == 0)
                    {
                        SniLoadHandle.LastError = new SniError(provider, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: _owner.ConnectionId);
                        status = TdsEnums.SNI_ERROR;
                    }
                }
                catch (Exception e)
                {
                    SniLoadHandle.LastError = new SniError(provider, SniCommon.InternalExceptionError, e);
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, Internal Exception occurred while reading data: {1}", args0: _owner.ConnectionId, args1: e?.Message);
                    status = TdsEnums.SNI_ERROR;
                }

                callback.OnDirectReadComplete(destination, bytesRead, status);
            }
        }

        private sealed class DirectWriteAwaiterState
        {
            private readonly SniPhysicalHandle _owner;
            private readonly Action _onCompleted;
            private readonly bool _isReusable;
            internal bool IsReusable => _isReusable;
            private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _awaiter;
            private byte[] _buffer;
            private ISniDirectCallback _callback;
            private SniProviders _provider;

            public DirectWriteAwaiterState(SniPhysicalHandle owner, bool isReusable)
            {
                _owner = owner;
                _isReusable = isReusable;
                _onCompleted = OnCompleted;
            }

            public void Schedule(
                ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter,
                byte[] buffer,
                ISniDirectCallback callback,
                SniProviders provider)
            {
                _awaiter = awaiter;
                _buffer = buffer;
                _callback = callback;
                _provider = provider;
                awaiter.UnsafeOnCompleted(_onCompleted);
            }

            private void OnCompleted()
            {
                ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter = _awaiter;
                byte[] buffer = _buffer;
                ISniDirectCallback callback = _callback;
                SniProviders provider = _provider;

                _awaiter = default;
                _buffer = null;
                _callback = null;
                _owner.ReturnWriteAwaiterState(this);

                uint status = TdsEnums.SNI_SUCCESS;
                try
                {
                    awaiter.GetResult();
                }
                catch (Exception e)
                {
                    SniLoadHandle.LastError = new SniError(provider, SniCommon.InternalExceptionError, e);
#if DEBUG
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniPhysicalHandle), EventType.ERR, "Connection Id {0}, Internal Exception occurred while writing data: {1}", args0: _owner.ConnectionId, args1: e?.Message);
#endif
                    status = TdsEnums.SNI_ERROR;
                }

                callback.OnDirectWriteComplete(buffer, status);
            }
        }

        protected void DisposePool()
        {
            Volatile.Write(ref _disposed, true);
            ObjectPool<SniPacket> pool = _pool;
            if (pool is null)
            {
                return;
            }
            while (pool.TryGet(out SniPacket pooled))
            {
                pooled.Release();
            }
        }

        public override SniPacket RentPacket(int headerSize, int dataSize)
        {
            SniPacket packet;
            if (!_pool.TryGet(out packet))
            {
                int id = Interlocked.Increment(ref s_packetId);
                packet = new SniPacket(this, id);
            }
#if DEBUG
            else
            {
                Debug.Assert(packet != null, "dequeue returned null SNIPacket");
                Debug.Assert(!packet.IsActive, "SNIPacket _refcount must be 1 or a lifetime issue has occurred, trace with the #TRACE_HISTORY define");
                Debug.Assert(packet.IsInvalid, "dequeue returned valid packet");
                GC.ReRegisterForFinalize(packet);
            }
#if TRACE_HISTORY
            if (packet._history != null)
            {
                packet._history.Add(new SNIPacket.History { Action = SNIPacket.History.Direction.Rent, Stack = GetStackParts(), RefCount = packet._refCount });
            }
#endif
            Interlocked.Add(ref packet._refCount, 1);
            Debug.Assert(packet.IsActive, "SNIPacket _refcount must be 1 or a lifetime issue has occurred, trace with the #TRACE_HISTORY define");
#endif
            packet.Allocate(headerSize, dataSize, _usePinnedPool);
            return packet;
        }

        public override void ReturnPacket(SniPacket packet)
        {
#if DEBUG
            Debug.Assert(packet != null, "releasing null SNIPacket");
            Debug.Assert(packet.IsActive, "SNIPacket _refcount must be 1 or a lifetime issue has occurred, trace with the #TRACE_HISTORY define");
            Debug.Assert(ReferenceEquals(packet._owner, this), "releasing SNIPacket that belongs to another physical handle");
            Debug.Assert(!packet.IsInvalid, "releasing already released SNIPacket");
#endif

            packet.ResetForPool();
#if DEBUG
            Interlocked.Add(ref packet._refCount, -1);
            packet._traceTag = null;
#if TRACE_HISTORY
            if (packet._history != null)
            {
                packet._history.Add(new SNIPacket.History { Action = SNIPacket.History.Direction.Return, Stack = GetStackParts(), RefCount = packet._refCount });
            }
#endif
            GC.SuppressFinalize(packet);
#endif
            if (Volatile.Read(ref _disposed) || !_pool.TryReturn(packet))
            {
                packet.Release();
            }
            else if (Volatile.Read(ref _disposed))
            {
                while (_pool.TryGet(out SniPacket leaked))
                {
                    leaked.Release();
                }
            }
        }

#if DEBUG
        private string GetStackParts()
        {
            // trims off the common parts at the top of the stack so you can see what the actual caller was
            // trims off most of the bottom of the stack because when running under xunit there's a lot of spam
            string[] parts = Environment.StackTrace.Split(new string[] { Environment.NewLine }, StringSplitOptions.None);
            List<string> take = new List<string>(7);
            for (int index = 3; take.Count < 7 && index < parts.Length; index++)
            {
                take.Add(parts[index]);
            }

            return string.Join(Environment.NewLine, take.ToArray());
        }
#endif
    }
}

#endif
