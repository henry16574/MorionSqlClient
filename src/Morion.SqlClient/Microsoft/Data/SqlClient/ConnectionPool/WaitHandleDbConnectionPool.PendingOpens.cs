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
        private void EnsurePendingOpenWorker()
        {
            int limit = (MaxPoolSize == 0 || Count + Volatile.Read(ref _creatingCount) < MaxPoolSize)
                ? s_maxConcurrentCreates
                : 1;

            if (Volatile.Read(ref _parkedPendingWorkers) > 0)
            {
                _waitHandles.PendingOpenWakeup.Set();
                if (Volatile.Read(ref _pendingOpenWorkers) >= 1 && _pendingOpens.Count <= 1)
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
                    throw;
                }
            }
        }

        private bool TryExitExcessPendingWorker()
        {
            while (true)
            {
                int current = Volatile.Read(ref _pendingOpenWorkers);
                if (current <= 1)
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

                    if (MaxPoolSize != 0 && Count + Volatile.Read(ref _creatingCount) >= MaxPoolSize)
                    {
                        if (TryExitExcessPendingWorker())
                        {
                            workerCountDecremented = true;
                            break;
                        }

                        HandleSaturatedPendingHead(head);
                        continue;
                    }

                    if (!_pendingOpens.TryDequeue(out PendingGetConnection next))
                    {
                        continue;
                    }

                    ProcessDequeuedPendingOpen(next);
                }
            }
            finally
            {
                if (!workerCountDecremented)
                {
                    Interlocked.Decrement(ref _pendingOpenWorkers);
                }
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
        }

        private void HandleSaturatedPendingHead(PendingGetConnection head)
        {
            if (head.Completion.Task.IsCompleted)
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
                    else if (MaxPoolSize != 0 && Count + Volatile.Read(ref _creatingCount) >= MaxPoolSize)
                    {
                        // Avoid head-of-line blocking the sole saturated worker on an unrelated live waiter.
                        _pendingOpens.Enqueue(dequeued);
                    }
                    else
                    {
                        ProcessDequeuedPendingOpen(dequeued);
                    }
                }
                return;
            }

            if (ErrorOccurred)
            {
                Exception activeError = null;
                try
                {
                    _errorState.ThrowIfActive();
                }
                catch (Exception ex)
                {
                    activeError = ex;
                }

                if (activeError is not null && _pendingOpens.TryDequeue(out PendingGetConnection dequeued))
                {
                    if (dequeued.TryClaim())
                    {
                        dequeued.Completion.TrySetException(activeError);
                        dequeued.ReleaseLease();
                    }
                }
                return;
            }

            if (head.DueTime != Timeout.Infinite && ADP.TimerRemainingMilliseconds(head.DueTime) <= 0)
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
                    else if (MaxPoolSize != 0 && Count + Volatile.Read(ref _creatingCount) >= MaxPoolSize)
                    {
                        _pendingOpens.Enqueue(dequeued);
                    }
                    else
                    {
                        ProcessDequeuedPendingOpen(dequeued);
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

                if ((MaxPoolSize != 0 && Count + Volatile.Read(ref _creatingCount) < MaxPoolSize) ||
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

            if (!LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior &&
                PoolGroupOptions.IdleTimeout != TimeSpan.Zero)
            {
                popped.SetReturnedTime();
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
