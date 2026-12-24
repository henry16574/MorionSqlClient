// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Microsoft.Data.SqlClient.Parser
{
    /// <summary>
    /// Reusable <see cref="IValueTaskSource{TResult}"/> implementing <see cref="ISniReadCompletion"/>
    /// for async TDS packet reads, eliminating per-command <see cref="TaskCompletionSource{TResult}"/>
    /// allocations on <c>ExecuteReaderAsync</c>, <c>ExecuteNonQueryAsync</c>, <c>ExecuteScalarAsync</c>,
    /// and fused ORM async execution.
    /// </summary>
    internal sealed class TdsAsyncReadCompletion : IValueTaskSource<bool>, ISniReadCompletion
    {
        private readonly Lock _faultLock = new();
        private ManualResetValueTaskSourceCore<bool> _core;
        private int _state; // 0 = idle, 1 = armed, 2 = completing-fault, 3 = completed/faulted
        private short _activeVersion;

        internal TdsAsyncReadCompletion()
        {
            _core.RunContinuationsAsynchronously = false;
        }

        internal bool IsArmed => Volatile.Read(ref _state) == 1;

        internal ValueTask<bool> Arm(bool runContinuationsAsynchronously)
        {
            short version;
            lock (_faultLock)
            {
                _core.Reset();
                _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
                version = _core.Version;
                Volatile.Write(ref _activeVersion, version);
                Volatile.Write(ref _state, 1);
            }
            return new ValueTask<bool>(this, version);
        }

        public void OnReadCompleted()
        {
            if (Interlocked.CompareExchange(ref _state, 3, 1) == 1)
            {
                _core.SetResult(true);
            }
        }

        public void OnReadFaulted(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 1) == 1)
            {
                short version = Volatile.Read(ref _activeVersion);
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state =>
                    {
                        lock (state.Self._faultLock)
                        {
                            if (state.Self._core.Version == state.Version &&
                                Interlocked.CompareExchange(ref state.Self._state, 3, 2) == 2)
                            {
                                state.Self._core.SetException(state.Ex);
                            }
                        }
                    },
                    (Self: this, Ex: exception, Version: version),
                    preferLocal: false);
            }
        }

        internal void DisarmIfNotCompleted()
        {
            lock (_faultLock)
            {
                Volatile.Write(ref _state, 0);
            }
        }

        public bool GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                Volatile.Write(ref _state, 0);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
