// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using System.Transactions;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;

namespace Microsoft.Data.SqlClient.ConnectionPool
{
    internal sealed partial class WaitHandleDbConnectionPool
    {
        internal bool IsResourcesDisposed => Volatile.Read(ref _resourcesDisposed) != 0;

        internal bool IsWaitHandlesDisposed => _waitHandles.IsDisposed;

        internal bool IsErrorStateDisposed => _errorState.IsDisposed;

        internal void OnGuardClosedAndDrained()
        {
            if (Volatile.Read(ref _shutdownCompleted) != 0)
            {
                TryDisposeResources();
            }
        }

        private void ReleaseLifecycleOp()
        {
            if (Interlocked.Decrement(ref _activeLifecycleOps) == 0 &&
                Volatile.Read(ref _shutdownCompleted) != 0)
            {
                TryDisposeResources();
            }
        }

        private void TryDisposeResources()
        {
            if (Volatile.Read(ref _resourcesDisposed) != 0 ||
                Volatile.Read(ref _shutdownCompleted) == 0 ||
                !_pruningGuard.IsClosedAndDrained ||
                Volatile.Read(ref _pendingOpenWorkers) != 0 ||
                Volatile.Read(ref _activeLifecycleOps) != 0 ||
                Count != 0)
            {
                return;
            }

            // Pair with DestroyObject's increment-before-Volatile.Write(_totalObjects) and
            // EnsurePendingOpenWorker's increment-before-Dekker-check so teardown cannot observe
            // a torn snapshot of (_activeLifecycleOps == 0, Count == 0).
            Interlocked.MemoryBarrier();

            if (Volatile.Read(ref _pendingOpenWorkers) != 0 ||
                Volatile.Read(ref _activeLifecycleOps) != 0 ||
                Count != 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _resourcesDisposed, 1, 0) != 0)
            {
                return;
            }

            // Drain any dead tombstones left behind by in-place ReleaseLease()/TryAbandon() so
            // retired pools release caller DbConnection and TaskCompletionSource references.
            while (_pendingOpens.TryDequeue(out PendingGetConnection leftover))
            {
                leftover.TryAbandon();
            }

            // Dispose _errorState strictly before _waitHandles so _errorState._lock serializes
            // any in-flight ExitCallback before ErrorEvent is disposed.
            try
            {
                _errorState.Dispose();
            }
            finally
            {
                _waitHandles.Dispose();
            }
        }

        private void TryEnsurePendingOpenWorker()
        {
            if (!_pendingOpens.IsEmpty)
            {
                try
                {
                    EnsurePendingOpenWorker();
                }
                catch
                {
                    // Best-effort respawn; next request or PoolCreateRequest will retry.
                }
            }
        }

        private void OnCreationSemaphoreReleased()
        {
            if (!_pendingOpens.IsEmpty)
            {
                _waitHandles.PendingOpenWakeup.Set();
                TryEnsurePendingOpenWorker();
            }
        }

        private bool IsPendingOpenSaturated(bool callerCountedInBusy = false)
        {
            int creating = Volatile.Read(ref _creatingCount);
            int otherBusy = Volatile.Read(ref _busyPendingWorkers) - (callerCountedInBusy ? 1 : 0);
            int effectiveCreating = Math.Max(creating, otherBusy);
            return effectiveCreating >= s_maxConcurrentCreates ||
                   (MaxPoolSize != 0 && Count + effectiveCreating >= MaxPoolSize);
        }

        private void EnsurePendingOpenWorker()
        {
            if (_pruningGuard.IsClosedAndDrained || Volatile.Read(ref _resourcesDisposed) != 0)
            {
                return;
            }

            int pending = _pendingOpens.Count;
            if (pending <= 0)
            {
                return;
            }

            int busy = Volatile.Read(ref _busyPendingWorkers);
            int effectiveCreating = Math.Max(Volatile.Read(ref _creatingCount), busy);
            int totalAndCreating = Count + effectiveCreating;
            bool saturated = (MaxPoolSize != 0 && totalAndCreating >= MaxPoolSize) || effectiveCreating >= s_maxConcurrentCreates;
            int limit;
            if (saturated)
            {
                limit = Math.Min(s_maxConcurrentCreates + 1, busy + 1);
            }
            else
            {
                int capacity = MaxPoolSize == 0
                    ? s_maxConcurrentCreates
                    : Math.Max(1, (MaxPoolSize - totalAndCreating) + IdleCount);
                limit = Math.Min(s_maxConcurrentCreates, busy + Math.Min(pending, capacity));
            }

            if (Volatile.Read(ref _parkedPendingWorkers) > 0)
            {
                _waitHandles.PendingOpenWakeup.Set();
                if (Volatile.Read(ref _pendingOpenWorkers) - busy >= 1 && pending <= 1)
                {
                    return;
                }
            }

            while (true)
            {
                int current = Volatile.Read(ref _pendingOpenWorkers);
                if (current >= limit)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _pendingOpenWorkers, current + 1, current) != current)
                {
                    continue;
                }

                Interlocked.Increment(ref _activeLifecycleOps);
                // Dekker re-check after advertising worker lifetime via _activeLifecycleOps.
                if (_pruningGuard.IsClosedAndDrained || Volatile.Read(ref _resourcesDisposed) != 0)
                {
                    Interlocked.Decrement(ref _pendingOpenWorkers);
                    ReleaseLifecycleOp();
                    return;
                }

                try
                {
                    Thread waitOpenThread = new Thread(WaitForPendingOpen)
                    {
                        IsBackground = true
                    };
                    waitOpenThread.Start();
                    return;
                }
                catch
                {
                    Interlocked.Decrement(ref _pendingOpenWorkers);
                    ReleaseLifecycleOp();
                    throw;
                }
            }
        }

        private bool TryExitExcessPendingWorker()
        {
            while (true)
            {
                int current = Volatile.Read(ref _pendingOpenWorkers);
                if (current - Volatile.Read(ref _busyPendingWorkers) <= 1)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _pendingOpenWorkers, current - 1, current) == current)
                {
                    return true;
                }
            }
        }

        private void WaitForPendingOpen()
        {
            Debug.Assert(!Thread.CurrentThread.IsThreadPoolThread, "This thread may block for a long time.  Threadpool threads should not be used.");

            bool workerCountDecremented = false;
            try
            {
                try
                {
                    while (true)
                    {
                        if (!_pendingOpens.TryPeek(out PendingGetConnection head))
                        {
                            if (!IsRunning)
                            {
                                break;
                            }
                            if (TryExitExcessPendingWorker())
                            {
                                workerCountDecremented = true;
                                break;
                            }

                            Interlocked.Increment(ref _parkedPendingWorkers);
                            try
                            {
                                // Dekker re-check after advertising parked state to EnsurePendingOpenWorker.
                                if (!_pendingOpens.IsEmpty || !IsRunning)
                                {
                                    continue;
                                }

                                _waitHandles.PendingOpenWakeup.WaitOne(PendingWorkerIdleLingerMs);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref _parkedPendingWorkers);
                            }

                            if (!_pendingOpens.IsEmpty)
                            {
                                continue;
                            }
                            break;
                        }

                        if (IsPendingOpenSaturated())
                        {
                            if (TryExitExcessPendingWorker())
                            {
                                workerCountDecremented = true;
                                break;
                            }

                            HandleSaturatedPendingHead(head);
                            continue;
                        }

                        Interlocked.Increment(ref _busyPendingWorkers);
                        try
                        {
                            if (!_pendingOpens.TryDequeue(out PendingGetConnection next))
                            {
                                continue;
                            }

                            if (!_pendingOpens.IsEmpty)
                            {
                                TryEnsurePendingOpenWorker();
                            }

                            ProcessDequeuedPendingOpen(next);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _busyPendingWorkers);
                            if (!_pendingOpens.IsEmpty)
                            {
                                _waitHandles.PendingOpenWakeup.Set();
                            }
                        }
                    }
                }
                finally
                {
                    if (!workerCountDecremented)
                    {
                        Interlocked.Decrement(ref _pendingOpenWorkers);
                    }
                    if (!_pendingOpens.IsEmpty &&
                        !_pruningGuard.IsClosedAndDrained &&
                        Volatile.Read(ref _resourcesDisposed) == 0)
                    {
                        try
                        {
                            EnsurePendingOpenWorker();
                        }
                        catch
                        {
                            // Best-effort respawn; next request or PoolCreateRequest will retry.
                        }
                    }
                }
            }
            finally
            {
                ReleaseLifecycleOp();
            }
        }

        private void HandleSaturatedPendingHead(PendingGetConnection head)
        {
            if (head.Completion.Task.IsCompleted)
            {
                Interlocked.Increment(ref _busyPendingWorkers);
                try
                {
                    if (_pendingOpens.TryDequeue(out PendingGetConnection dequeued))
                    {
                        if (dequeued.Completion.Task.IsCompleted)
                        {
                            if (dequeued.TryClaim())
                            {
                                dequeued.ReleaseLease();
                            }
                        }
                        else if (IsPendingOpenSaturated(callerCountedInBusy: true))
                        {
                            // Avoid head-of-line blocking the sole saturated worker on an unrelated live waiter.
                            _pendingOpens.Enqueue(dequeued);
                        }
                        else
                        {
                            if (!_pendingOpens.IsEmpty)
                            {
                                TryEnsurePendingOpenWorker();
                            }

                            ProcessDequeuedPendingOpen(dequeued);
                        }
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _busyPendingWorkers);
                    if (!_pendingOpens.IsEmpty)
                    {
                        _waitHandles.PendingOpenWakeup.Set();
                    }
                }
                return;
            }

            if (_errorState.TryGetActiveError(out Exception activeError))
            {
                Interlocked.Increment(ref _busyPendingWorkers);
                try
                {
                    if (_pendingOpens.TryDequeue(out PendingGetConnection dequeued) && dequeued.TryClaim())
                    {
                        dequeued.Completion.TrySetException(activeError);
                        dequeued.ReleaseLease();
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _busyPendingWorkers);
                }
                return;
            }

            if (head.DueTime != Timeout.Infinite && ADP.TimerRemainingMilliseconds(head.DueTime) <= 0)
            {
                Interlocked.Increment(ref _busyPendingWorkers);
                try
                {
                    if (_pendingOpens.TryDequeue(out PendingGetConnection dequeued))
                    {
                        if (dequeued.DueTime != Timeout.Infinite && ADP.TimerRemainingMilliseconds(dequeued.DueTime) <= 0)
                        {
                            if (dequeued.TryClaim())
                            {
                                dequeued.Completion.TrySetException(ADP.ExceptionWithStackTrace(ADP.PooledOpenTimeout()));
                                dequeued.ReleaseLease();
                            }
                        }
                        else if (IsPendingOpenSaturated(callerCountedInBusy: true))
                        {
                            _pendingOpens.Enqueue(dequeued);
                        }
                        else
                        {
                            if (!_pendingOpens.IsEmpty)
                            {
                                TryEnsurePendingOpenWorker();
                            }

                            ProcessDequeuedPendingOpen(dequeued);
                        }
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _busyPendingWorkers);
                    if (!_pendingOpens.IsEmpty)
                    {
                        _waitHandles.PendingOpenWakeup.Set();
                    }
                }
                return;
            }

            long earliestDueTime = head.DueTime;
            if (_pendingOpens.Count > 1)
            {
                foreach (PendingGetConnection item in _pendingOpens)
                {
                    if (item.Completion.Task.IsCompleted)
                    {
                        continue;
                    }
                    long due = item.DueTime;
                    if (due != Timeout.Infinite)
                    {
                        if (ADP.TimerRemainingMilliseconds(due) <= 0)
                        {
                            if (item.TryClaim())
                            {
                                item.Completion.TrySetException(ADP.ExceptionWithStackTrace(ADP.PooledOpenTimeout()));
                                item.ReleaseLease();
                            }
                            continue;
                        }
                        if (earliestDueTime == Timeout.Infinite || due < earliestDueTime)
                        {
                            earliestDueTime = due;
                        }
                    }
                }
            }

            if (ReclaimEmancipatedObjects())
            {
                return;
            }

            int waitResult = WaitHandle.WaitTimeout;
            bool kernelWaitRegistered = false;
            try
            {
                Volatile.Write(ref _watchedDueTime, earliestDueTime);
                Interlocked.Increment(ref _kernelPoolWaiters);
                kernelWaitRegistered = true;

                // Dekker re-check after advertising waiter visibility to PutNewObject.
                if (TryPopHealthyFromGeneralPool(out DbConnectionInternal popped))
                {
                    Volatile.Write(ref _watchedDueTime, Timeout.Infinite);
                    Interlocked.Decrement(ref _kernelPoolWaiters);
                    kernelWaitRegistered = false;
                    HandOffOrReturnPoppedConnection(popped);
                    return;
                }

                if (!IsPendingOpenSaturated() ||
                    head.Completion.Task.IsCompleted ||
                    ErrorOccurred)
                {
                    return;
                }

                int remainingMs = earliestDueTime == Timeout.Infinite
                    ? Timeout.Infinite
                    : (int)Math.Clamp(ADP.TimerRemainingMilliseconds(earliestDueTime), 0L, int.MaxValue);
                if (remainingMs == 0)
                {
                    return;
                }

                int waitSliceMs = remainingMs == Timeout.Infinite
                    ? SaturatedPeekSliceMs
                    : Math.Min(remainingMs, SaturatedPeekSliceMs);

                waitResult = WaitHandle.WaitAny(_waitHandles.HandlesSaturatedPeek, waitSliceMs);
            }
            finally
            {
                if (kernelWaitRegistered)
                {
                    Volatile.Write(ref _watchedDueTime, Timeout.Infinite);
                    Interlocked.Decrement(ref _kernelPoolWaiters);
                }
            }

            if (waitResult == SEMAPHORE_HANDLE)
            {
                DecrementSemaphorePermits();
                if (TryPopHealthyFromGeneralPool(out DbConnectionInternal popped))
                {
                    HandOffOrReturnPoppedConnection(popped);
                }
            }
        }

        private void HandOffOrReturnPoppedConnection(DbConnectionInternal popped)
        {
            if (!_pendingOpens.IsEmpty && TryHandoffToPendingOpen(popped))
            {
                return;
            }

            if (!IsRunning)
            {
                RetireUnpushedObject(popped);
                return;
            }

            _stackNew.Push(popped);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _kernelPoolWaiters) > 0)
            {
                ReleasePoolSemaphoreSafe();
            }
        }

        private void ProcessDequeuedPendingOpen(PendingGetConnection next)
        {
            if (!next.TryClaim())
            {
                // Abandoned after a scheduling failure; its lease is already released.
                return;
            }

            ProcessClaimedPendingOpen(next);
        }

        private void ProcessClaimedPendingOpen(PendingGetConnection next)
        {
            if (next.Completion.Task.IsCompleted)
            {
                next.ReleaseLease();
                return;
            }

            uint delay;
            if (next.DueTime == Timeout.Infinite)
            {
                delay = unchecked((uint)Timeout.Infinite);
            }
            else
            {
                delay = (uint)Math.Clamp(ADP.TimerRemainingMilliseconds(next.DueTime), 0L, int.MaxValue);
            }

            DbConnectionInternal connection = null;
            bool timeout = false;
            Exception caughtException = null;

            try
            {
                ADP.SetCurrentTransaction(next.Completion.Task.AsyncState as Transaction);
                timeout = !TryGetConnection(
                    next.Owner,
                    delay,
                    allowCreate: true,
                    onlyOneCheckConnection: false,
                    next.Timeout,
                    out connection);
            }
            catch (Exception e)
            {
                caughtException = e;
            }

            try
            {
                if (caughtException != null)
                {
                    next.Completion.TrySetException(caughtException);
                }
                else if (timeout)
                {
                    next.Completion.TrySetException(ADP.ExceptionWithStackTrace(ADP.PooledOpenTimeout()));
                }
                else
                {
                    Debug.Assert(connection != null, "connection should never be null in success case");
                    if (!next.Completion.TrySetResult(connection))
                    {
                        // if the completion was cancelled, lets try and get this connection back for the next try
                        ReturnInternalConnection(connection, next.Owner);
                    }
                }
            }
            finally
            {
                next.ReleaseLease();
            }
        }
    }
}
