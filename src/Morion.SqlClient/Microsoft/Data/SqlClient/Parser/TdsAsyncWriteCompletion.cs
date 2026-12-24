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
        private readonly Lock _faultLock = new();
        private ManualResetValueTaskSourceCore<bool> _core;
        private int _armed; // 0 = idle, 1 = armed, 2 = completing-fault, 3 = faulted
        private short _activeVersion;

        internal TdsAsyncWriteCompletion()
        {
            _core.RunContinuationsAsynchronously = false;
        }

        internal bool IsArmed => Volatile.Read(ref _armed) == 1;

        /// <summary>
        /// Prepares this completion source for a new pending write and returns its <see cref="ValueTask{TResult}"/>.
        /// </summary>
        internal ValueTask<bool> Arm(bool runContinuationsAsynchronously)
        {
            short version;
            lock (_faultLock)
            {
                _core.Reset();
                _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
                version = _core.Version;
                Volatile.Write(ref _activeVersion, version);
                Volatile.Write(ref _armed, 1);
            }
            return new ValueTask<bool>(this, version);
        }

        internal void CompleteSuccess()
        {
            if (Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                _core.SetResult(true);
            }
        }

        internal void CompleteException(Exception exception)
        {
            if (Interlocked.CompareExchange(ref _armed, 2, 1) == 1)
            {
                short version = Volatile.Read(ref _activeVersion);
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state =>
                    {
                        lock (state.Self._faultLock)
                        {
                            if (state.Self._core.Version == state.Version &&
                                Interlocked.CompareExchange(ref state.Self._armed, 3, 2) == 2)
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
                Volatile.Write(ref _armed, 0);
            }
        }

        public bool GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
