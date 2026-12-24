// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// Strict non-barging FIFO async semaphore for ordered packet execution on <see cref="SniSslStream"/>
    /// and <see cref="SniNetworkStream"/>. Direct handoff on <see cref="Release"/> prevents newer callers
    /// from overtaking queued waiters and scrambling TDS packet sequence numbers.
    /// </summary>
    internal sealed partial class ConcurrentQueueSemaphore
    {
        private readonly Lock _lock = new();
        private readonly Queue<Waiter> _waiters = new();
        private int _available;

        public ConcurrentQueueSemaphore(int initialCount)
        {
            _available = initialCount;
        }

        public bool TryWaitSync()
        {
            lock (_lock)
            {
                if (_available > 0 && _waiters.Count == 0)
                {
                    _available--;
                    return true;
                }
                return false;
            }
        }

        public void Wait()
        {
            if (TryWaitSync())
            {
                return;
            }

            WaitAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            Waiter waiter;
            lock (_lock)
            {
                if (_available > 0 && _waiters.Count == 0)
                {
                    _available--;
                    return Task.CompletedTask;
                }

                waiter = new Waiter(cancellationToken);
                _waiters.Enqueue(waiter);
            }

            if (cancellationToken.CanBeCanceled)
            {
                waiter.RegisterCancellation();
            }

            return waiter.Task;
        }

        public void Release()
        {
            Waiter? toWake = null;
            lock (_lock)
            {
                while (_waiters.Count > 0)
                {
                    Waiter candidate = _waiters.Dequeue();
                    if (candidate.TryClaimForGrant())
                    {
                        toWake = candidate;
                        break;
                    }
                }

                if (toWake is null)
                {
                    _available++;
                }
            }

            toWake?.CompleteGranted();
        }

        private sealed class Waiter : TaskCompletionSource<bool>
        {
            private readonly CancellationToken _ct;
            private readonly Lock _regLock = new();
            private CancellationTokenRegistration _reg;
            private int _state; // 0 = waiting, 1 = granted, 2 = canceled

            public Waiter(CancellationToken ct)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                _ct = ct;
            }

            public void RegisterCancellation()
            {
                CancellationTokenRegistration reg = _ct.UnsafeRegister(static s => ((Waiter)s!).TryCancel(), this);
                bool disposeImmediately = false;
                lock (_regLock)
                {
                    if (Volatile.Read(ref _state) != 0)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        _reg = reg;
                    }
                }

                if (disposeImmediately)
                {
                    reg.Dispose();
                }
            }

            public bool TryClaimForGrant() =>
                Interlocked.CompareExchange(ref _state, 1, 0) == 0;

            public void CompleteGranted()
            {
                DisposeRegistration();
                TrySetResult(true);
            }

            private void TryCancel()
            {
                if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
                {
                    DisposeRegistration();
                    TrySetCanceled(_ct);
                }
            }

            private void DisposeRegistration()
            {
                CancellationTokenRegistration reg;
                lock (_regLock)
                {
                    reg = _reg;
                    _reg = default;
                }
                reg.Dispose();
            }
        }
    }
}

#endif
