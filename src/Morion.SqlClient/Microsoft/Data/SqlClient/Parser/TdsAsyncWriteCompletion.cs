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
        private int _armed; // 0 = idle, 1 = armed, 2 = completing-fault, 3 = completed/faulted
        private short _activeVersion;
        private bool _hasContinuation;
        private Exception? _faultException;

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
                _activeVersion = version;
                _hasContinuation = false;
                _faultException = null;
                Volatile.Write(ref _armed, 1);
            }
            return new ValueTask<bool>(this, version);
        }

        internal void CompleteSuccess()
        {
            bool invokeOutsideLock = false;
            lock (_faultLock)
            {
                if (_armed != 1)
                {
                    return;
                }

                Volatile.Write(ref _armed, 3);
                if (!_hasContinuation)
                {
                    _core.SetResult(true);
                    return;
                }

                invokeOutsideLock = true;
            }

            if (invokeOutsideLock)
            {
                _core.SetResult(true);
            }
        }

        internal bool TryCompleteException(Exception exception)
        {
            short version;
            lock (_faultLock)
            {
                if (_armed != 1)
                {
                    return ReferenceEquals(_faultException, exception);
                }

                version = _activeVersion;
                _faultException = exception;
                Volatile.Write(ref _armed, 2);
            }

            ThreadPool.UnsafeQueueUserWorkItem(
                static state =>
                {
                    bool invokeOutsideLock = false;
                    lock (state.Self._faultLock)
                    {
                        if (state.Self._activeVersion != state.Version || state.Self._armed != 2)
                        {
                            return;
                        }

                        Volatile.Write(ref state.Self._armed, 3);
                        if (!state.Self._hasContinuation)
                        {
                            state.Self._core.SetException(state.Ex);
                            return;
                        }

                        invokeOutsideLock = true;
                    }

                    if (invokeOutsideLock)
                    {
                        state.Self._core.SetException(state.Ex);
                    }
                },
                (Self: this, Ex: exception, Version: version),
                preferLocal: false);

            return true;
        }

        internal void DisarmIfNotCompleted()
        {
            lock (_faultLock)
            {
                Volatile.Write(ref _armed, 0);
                _hasContinuation = false;
                _faultException = null;
            }
        }

        internal bool TryDisarmOrGetFault(out Exception? fault)
        {
            lock (_faultLock)
            {
                fault = _faultException;
                Volatile.Write(ref _armed, 0);
                _hasContinuation = false;
                _faultException = null;
                return fault is null;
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
                lock (_faultLock)
                {
                    if (_activeVersion == token)
                    {
                        Volatile.Write(ref _armed, 0);
                        _hasContinuation = false;
                        _faultException = null;
                    }
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            bool invokeOutsideLock = false;
            lock (_faultLock)
            {
                if (_activeVersion == token && (_armed == 1 || _armed == 2))
                {
                    _hasContinuation = true;
                    _core.OnCompleted(continuation, state, token, flags);
                    return;
                }

                invokeOutsideLock = true;
            }

            if (invokeOutsideLock)
            {
                _core.OnCompleted(continuation, state, token, flags);
            }
        }
    }
}
