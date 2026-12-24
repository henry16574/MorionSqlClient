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
    /// Reusable <see cref="IValueTaskSource{TResult}"/> for async TDS packet writes,
    /// eliminating per-packet <see cref="TaskCompletionSource{TResult}"/> allocations on
    /// <c>SqlBulkCopy</c>, <c>VARBINARY(MAX)</c> streaming, and high-throughput writes.
    /// </summary>
    internal sealed class TdsAsyncWriteCompletion : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core;
        private int _armed;

        internal TdsAsyncWriteCompletion()
        {
            _core.RunContinuationsAsynchronously = false;
        }

        internal bool IsArmed => Volatile.Read(ref _armed) != 0;

        /// <summary>
        /// Prepares this completion source for a new pending write and returns its <see cref="ValueTask{TResult}"/>.
        /// </summary>
        internal ValueTask<bool> Arm(bool runContinuationsAsynchronously)
        {
            _core.Reset();
            _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
            Volatile.Write(ref _armed, 1);
            return new ValueTask<bool>(this, _core.Version);
        }

        internal void CompleteSuccess()
        {
            if (Interlocked.Exchange(ref _armed, 0) != 0)
            {
                _core.SetResult(true);
            }
        }

        internal void CompleteException(Exception exception)
        {
            if (Interlocked.Exchange(ref _armed, 0) != 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => state.Self._core.SetException(state.Ex),
                    (Self: this, Ex: exception),
                    preferLocal: false);
            }
        }

        internal void DisarmIfNotCompleted()
        {
            Volatile.Write(ref _armed, 0);
        }

        public bool GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
