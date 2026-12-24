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
        private ManualResetValueTaskSourceCore<bool> _core;
        private int _state; // 0 = idle, 1 = armed, 2 = completed

        internal TdsAsyncReadCompletion()
        {
            _core.RunContinuationsAsynchronously = false;
        }

        internal bool IsArmed => Volatile.Read(ref _state) == 1;

        internal ValueTask<bool> Arm(bool runContinuationsAsynchronously)
        {
            _core.Reset();
            _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
            Volatile.Write(ref _state, 1);
            return new ValueTask<bool>(this, _core.Version);
        }

        public void OnReadCompleted()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 1) == 1)
            {
                _core.SetResult(true);
            }
        }

        public void OnReadFaulted(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 1) == 1)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => state.Self._core.SetException(state.Ex),
                    (Self: this, Ex: exception),
                    preferLocal: false);
            }
        }

        internal void DisarmIfNotCompleted()
        {
            Volatile.Write(ref _state, 0);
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
