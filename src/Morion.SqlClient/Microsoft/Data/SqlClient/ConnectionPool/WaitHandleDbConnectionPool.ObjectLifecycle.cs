// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.ConnectionPool
{
    internal sealed partial class WaitHandleDbConnectionPool
    {

        private void DeactivateObject(DbConnectionInternal obj)
        {
            Interlocked.Increment(ref _activeLifecycleOps);
            try
            {
                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.DeactivateObject|RES|CPOOL> {0}, Connection {1}, Deactivating.", Id, obj.ObjectID);
                obj.DeactivateConnection();

                bool returnToGeneralPool = false;
                bool destroyObject = false;
                bool rootTxn = false;

                if (obj.IsConnectionDoomed)
                {
                    // the object is not fit for reuse -- just dispose of it.
                    destroyObject = true;
                }
                else
                {
                    lock (obj.SyncLock)
                    {
                        // A connection with a delegated transaction cannot currently
                        // be returned to a different customer until the transaction
                        // actually completes, so we send it into Stasis -- the SysTx
                        // transaction object will ensure that it is owned (not lost),
                        // and it will be certain to put it back into the pool.

                        if (!IsRunning)
                        {
                            if (obj.IsTransactionRoot)
                            {
                                // SQLHotfix# 50003503 - connections that are affiliated with a
                                //   root transaction and that also happen to be in a connection
                                //   pool that is being shutdown need to be put in stasis so that
                                //   the root transaction isn't effectively orphaned with no
                                //   means to promote itself to a full delegated transaction or
                                //   Commit or Rollback
                                obj.SetInStasis();
                                rootTxn = true;
                            }
                            else
                            {
                                // connection is being closed and the pool has been marked as shutting
                                //   down, so destroy this object.
                                destroyObject = true;
                            }
                        }
                        else
                        {
                            // TODO: how did we get here if the pool is null?
                            if (obj.IsTransactionRoot && obj.Pool == null)
                            {
                                obj.SetInStasis();
                                rootTxn = true;
                            }
                            else if (obj.CanBePooled)
                            {
                                returnToGeneralPool = true;
                            }
                            else
                            {
                                if (obj.IsTransactionRoot && !obj.IsConnectionDoomed)
                                {
                                    // SQLHotfix# 50003503 - if the object cannot be pooled but is a transaction
                                    //   root, then we must have hit one of two race conditions:
                                    //       1) PruneConnectionPoolGroups shutdown the pool and marked this connection
                                    //          as non-poolable while we were processing within this lock
                                    //       2) The LoadBalancingTimeout expired on this connection and marked this
                                    //          connection as DoNotPool.
                                    //
                                    //   This connection needs to be put in stasis so that the root transaction isn't
                                    //   effectively orphaned with no means to promote itself to a full delegated
                                    //   transaction or Commit or Rollback
                                    obj.SetInStasis();
                                    rootTxn = true;
                                }
                                else
                                {
                                    // object is not fit for reuse -- just dispose of it
                                    destroyObject = true;
                                }
                            }
                        }
                    }
                }

                if (returnToGeneralPool)
                {
                    // Only push the connection into the general pool if we didn't
                    //   already push it onto the transacted pool, put it into stasis,
                    //   or want to destroy it.
                    Debug.Assert(destroyObject == false);
                    PutNewObject(obj);
                }
                else if (destroyObject)
                {
                    // Connections that have been marked as no longer
                    // poolable (e.g. exceeded their connection lifetime) are not, in fact,
                    // returned to the general pool
                    DestroyObject(obj);
                    QueuePoolCreateRequest();
                }

                //-------------------------------------------------------------------------------------
                // postcondition

                // ensure that the connection was processed
                Debug.Assert(rootTxn == true || returnToGeneralPool == true || destroyObject == true);
            }
            finally
            {
                ReleaseLifecycleOp();
            }
        }

        private void DestroyObject(DbConnectionInternal obj)
        {
            // A connection with a delegated transaction cannot be disposed of
            // until the delegated transaction has actually completed.  Instead,
            // we simply leave it alone; when the transaction completes, it will
            // come back through PutObjectFromTransactedPool, which will call us
            // again.
            if (obj.IsTxRootWaitingForTxEnd)
            {
                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.DestroyObject|RES|CPOOL> {0}, Connection {1}, Has Delegated Transaction, waiting to Dispose.", Id, obj.ObjectID);
            }
            else
            {
                // Increment strictly before removing obj from _objectList and publishing
                // _totalObjects so TryDisposeResources cannot observe a torn (0, 0) snapshot.
                Interlocked.Increment(ref _activeLifecycleOps);
                try
                {
                    SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.DestroyObject|RES|CPOOL> {0}, Connection {1}, Removing from pool.", Id, obj.ObjectID);
                    bool removed = false;
                    lock (_objectListLock)
                    {
                        removed = _objectList.Remove(obj);
                        Debug.Assert(removed, "attempt to DestroyObject not in list");
                        Volatile.Write(ref _totalObjects, _objectList.Count);
                    }

                    if (removed)
                    {
                        SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.DestroyObject|RES|CPOOL> {0}, Connection {1}, Removed from pool.", Id, obj.ObjectID);
                    }
                    try
                    {
                        obj.Dispose();
                    }
                    finally
                    {
                        Interlocked.MemoryBarrier();
                        if (!_pendingOpens.IsEmpty)
                        {
                            _waitHandles.PendingOpenWakeup.Set();
                            TryEnsurePendingOpenWorker();
                        }
                        if (Volatile.Read(ref _kernelPoolWaiters) > 0)
                        {
                            ReleasePoolSemaphoreSafe();
                        }
                    }
                    SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.DestroyObject|RES|CPOOL> {0}, Connection {1}, Disposed.", Id, obj.ObjectID);
                }
                finally
                {
                    ReleaseLifecycleOp();
                }
            }
        }

        /// <summary>
        /// Resolves the <c>WaitHandle.WaitAny</c> timeout (milliseconds) for a synchronous
        /// pool acquire.
        /// </summary>
        /// <remarks>
        /// When <see cref="LocalAppContextSwitches.UseOverallConnectTimeoutForPoolWait"/>
        /// is enabled the caller's remaining <see cref="TimeoutTimer"/> budget is used so
        /// the pool wait participates in the overall ConnectTimeout. Otherwise the legacy
        /// behavior is preserved: the static pool <c>CreationTimeout</c> is used, with
        /// <c>0</c> mapped to <see cref="Timeout.Infinite"/>. Extracted so this branch can
        /// be unit-tested without timing-based assertions.
        /// </remarks>
        internal static uint ResolvePoolWaitTimeoutMs(TimeoutTimer timeout, int creationTimeoutMs)
        {
            if (LocalAppContextSwitches.UseOverallConnectTimeoutForPoolWait)
            {
                return timeout.IsInfinite
                    ? unchecked((uint)Timeout.Infinite)
                    : (uint)timeout.MillisecondsRemainingInt;
            }

            uint legacy = (uint)creationTimeoutMs;
            return legacy == 0 ? unchecked((uint)Timeout.Infinite) : legacy;
        }

        internal bool TryGetConnectionImmediate(DbConnection owningObject, TimeoutTimer timeout, out DbConnectionInternal connection)
        {
            using PoolPruningGuard.Lease lease = _pruningGuard.TryEnter();
            if (!lease.IsActive || !IsRunning)
            {
                connection = null;
                return false;
            }

            if (!TryPopHealthyFromGeneralPool(out DbConnectionInternal obj))
            {
                connection = null;
                return false;
            }

            PrepareConnection(owningObject, obj, transaction: null, timeout);
            connection = obj;
            return true;
        }

        private bool TryPopHealthyFromGeneralPool(out DbConnectionInternal obj, bool callerCountedInWaitCount = false)
        {
            bool destroyedAny = false;
            while (true)
            {
                obj = GetFromGeneralPool();
                if (obj == null)
                {
                    if (destroyedAny && Volatile.Read(ref _waitCount) > (callerCountedInWaitCount ? 1 : 0))
                    {
                        QueuePoolCreateRequest();
                    }
                    return false;
                }

                bool isIdleExpired = IsIdleExpired(obj);
                bool isAlive = !isIdleExpired && obj.IsConnectionAlive();
                if (isIdleExpired || !isAlive || obj.IsAccessTokenExpired)
                {
                    string reason = isIdleExpired ? "idle-expired" : (!isAlive ? "found dead" : "access token expired");
                    SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.TryPopHealthyFromGeneralPool|RES|CPOOL> {0}, Connection {1}, {2} and removed.", Id, obj.ObjectID, reason);
                    DestroyObject(obj);
                    destroyedAny = true;
                    continue;
                }

                return true;
            }
        }

        private void ReleasePoolSemaphoreSafe()
        {
            if (Volatile.Read(ref _resourcesDisposed) != 0)
            {
                return;
            }

            while (true)
            {
                int current = Volatile.Read(ref _semaphorePermits);
                if (current >= MAX_Q_SIZE)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref _semaphorePermits, current + 1, current) == current)
                {
                    try
                    {
                        _waitHandles.PoolSemaphore.Release(1);
                    }
                    catch (SemaphoreFullException)
                    {
                        DecrementSemaphorePermits();
                    }
                    catch (ObjectDisposedException)
                    {
                        DecrementSemaphorePermits();
                    }
                    return;
                }
            }
        }

        private void DecrementSemaphorePermits()
        {
            while (true)
            {
                int current = Volatile.Read(ref _semaphorePermits);
                if (current <= 0)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref _semaphorePermits, current - 1, current) == current)
                {
                    return;
                }
            }
        }

        private bool TryHandoffToPendingOpen(DbConnectionInternal obj)
        {
            bool isIdleExpired = IsIdleExpired(obj);
            bool isAlive = !isIdleExpired && obj.IsConnectionAlive();
            if (isIdleExpired || !isAlive || obj.IsAccessTokenExpired)
            {
                DestroyObject(obj);
                if (IsRunning)
                {
                    QueuePoolCreateRequest();
                }
                return true;
            }

            while (_pendingOpens.TryDequeue(out PendingGetConnection next))
            {
                if (!next.TryClaim())
                {
                    continue;
                }

                if (next.Completion.Task.IsCompleted)
                {
                    next.ReleaseLease();
                    continue;
                }

                if (next.DueTime != Timeout.Infinite && ADP.TimerHasExpired(next.DueTime))
                {
                    next.Completion.TrySetException(ADP.ExceptionWithStackTrace(ADP.PooledOpenTimeout()));
                    next.ReleaseLease();
                    continue;
                }

                try
                {
                    lock (obj.SyncLock)
                    {
                        obj.PostPop(next.Owner);
                    }
                    Transaction previousTx = ADP.GetCurrentTransaction();
                    try
                    {
                        ADP.SetCurrentTransaction(next.Completion.Task.AsyncState as Transaction);
                        obj.ActivateConnection(null, next.Timeout);
                    }
                    finally
                    {
                        ADP.SetCurrentTransaction(previousTx);
                    }
                }
                catch (Exception ex)
                {
                    next.Completion.TrySetException(ex);
                    next.ReleaseLease();
                    lock (obj.SyncLock)
                    {
                        obj.PrePush(next.Owner);
                    }
                    obj.DeactivateConnection();
                    if (obj.IsConnectionDoomed || !obj.CanBePooled || !IsRunning)
                    {
                        DestroyObject(obj);
                        if (IsRunning)
                        {
                            QueuePoolCreateRequest();
                        }
                    }
                    else
                    {
                        if (!LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior &&
                            PoolGroupOptions.IdleTimeout != TimeSpan.Zero)
                        {
                            obj.SetReturnedTime();
                        }
                        PushOrRetireToNewStack(obj);
                    }
                    return true;
                }

                bool handed = next.Completion.TrySetResult(obj);
                next.ReleaseLease();
                if (handed)
                {
                    return true;
                }

                lock (obj.SyncLock)
                {
                    obj.PrePush(next.Owner);
                }
                obj.DeactivateConnection();
                if (obj.IsConnectionDoomed || !obj.CanBePooled || !IsRunning)
                {
                    DestroyObject(obj);
                    if (IsRunning)
                    {
                        QueuePoolCreateRequest();
                    }
                    return true;
                }

                if (!LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior &&
                    PoolGroupOptions.IdleTimeout != TimeSpan.Zero)
                {
                    obj.SetReturnedTime();
                }
            }

            return false;
        }

        public bool TryGetConnection(DbConnection owningObject, TaskCompletionSource<DbConnectionInternal> taskCompletionSource, TimeoutTimer timeout, out DbConnectionInternal connection)
        {
            using PoolPruningGuard.Lease lease = _pruningGuard.TryEnter();
            if (!lease.IsActive)
            {
                connection = null;
                return true;
            }
            return TryGetConnectionCore(owningObject, taskCompletionSource, timeout, out connection);
        }

        private bool TryGetConnectionCore(DbConnection owningObject, TaskCompletionSource<DbConnectionInternal> taskCompletionSource, TimeoutTimer timeout, out DbConnectionInternal connection)
        {
            uint waitForMultipleObjectsTimeout = 0;
            bool allowCreate = false;

            if (taskCompletionSource == null)
            {
                waitForMultipleObjectsTimeout = ResolvePoolWaitTimeoutMs(timeout, CreationTimeout);
                allowCreate = true;
            }            
            
            if (!IsRunning)
            {
                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Pool is not running.", Id);
                connection = null;
                return true;
            }

            bool onlyOneCheckConnection = true;
            if (TryGetConnection(owningObject, waitForMultipleObjectsTimeout, allowCreate, onlyOneCheckConnection, timeout, out connection))
            {
                return true;
            }
            else if (taskCompletionSource == null)
            {
                // timed out on a sync call
                return true;
            }

            // Before queueing, the factory can still redirect this request to a new pool.
            // Once queued, the request must finish on this pool, even if it is retired.
            if (!IsRunning)
            {
                SqlClientEventSource.Log.TryPoolerTraceEvent(
                    "<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Pool is not running after inner TryGetConnection; short-circuit async path.", Id);
                connection = null;
                return true;
            }

            long dueTime;
            if (LocalAppContextSwitches.UseOverallConnectTimeoutForPoolWait)
            {
                // Anchor the pending request's due time on the caller's remaining budget so
                // the async waiter loop respects the overall ConnectTimeout. ExpirationTicks
                // is in DateTime.ToFileTimeUtc() units, matching ADP.TimerCurrent() so it
                // can flow through the existing TimerRemainingMilliseconds path unchanged.
                dueTime = timeout.IsInfinite ? Timeout.Infinite : timeout.ExpirationTicks;
            }
            else
            {
                dueTime = CreationTimeout == 0
                    ? Timeout.Infinite
                    : ADP.TimerCurrent() + ADP.TimerFromSeconds(CreationTimeout / 1000);
            }

            // Acquire a dedicated lease for the queued pending request while the outer lease in
            // TryGetConnection stays alive through PendingOpenWakeup.Set() and EnsurePendingOpenWorker().
            PoolPruningGuard.Lease pendingLease = _pruningGuard.TryEnter();
            if (!pendingLease.IsActive)
            {
                SqlClientEventSource.Log.TryPoolerTraceEvent(
                    "<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Pool is not running before pending enqueue; short-circuit async path.", Id);
                connection = null;
                return true;
            }

            var pendingGetConnection =
                new PendingGetConnection(
                    dueTime,
                    owningObject,
                    taskCompletionSource,
                    timeout,
                    pendingLease);
            _pendingOpens.Enqueue(pendingGetConnection);

            long watchedDueTime = Volatile.Read(ref _watchedDueTime);
            if (dueTime != Timeout.Infinite &&
                (watchedDueTime == Timeout.Infinite || dueTime < watchedDueTime))
            {
                _waitHandles.PendingOpenWakeup.Set();
            }

            try
            {
                EnsurePendingOpenWorker();
            }
            catch (Exception e)
            {
                // Fail the request. Release its lease only if no worker has claimed it; a worker
                // that already dequeued it keeps the lease until its create finishes, and its
                // TrySetResult then fails so it returns the connection to the pool.
                pendingGetConnection.TryAbandon();
                taskCompletionSource.TrySetException(e);
                throw;
            }

            connection = null;
            return false;
        }

        private bool TryGetConnection(DbConnection owningObject, uint waitForMultipleObjectsTimeout, bool allowCreate, bool onlyOneCheckConnection, TimeoutTimer timeout, out DbConnectionInternal connection)
        {
            DbConnectionInternal obj = null;
            Transaction transaction = null;

            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Getting connection.", Id);

            // User-mode fast path: pop a healthy pooled connection with zero kernel syscalls.
            if (TryPopHealthyFromGeneralPool(out obj))
            {
                PrepareConnection(owningObject, obj, transaction, timeout);
                connection = obj;
                return true;
            }

            // Non-blocking async probe with no free connection: skip kernel WaitAny completely.
            if (waitForMultipleObjectsTimeout == 0 && !allowCreate)
            {
                _errorState.ThrowIfActive();
                connection = null;
                return false;
            }

            bool isInfinite = waitForMultipleObjectsTimeout == unchecked((uint)Timeout.Infinite);
            long deadlineMs = isInfinite ? 0 : Environment.TickCount64 + waitForMultipleObjectsTimeout;

            Interlocked.Increment(ref _waitCount);
            try
            {
                do
                {
                    int waitResult = BOGUS_HANDLE;
                    bool kernelWaitRegistered = false;
                    try
                    {
                        Interlocked.Increment(ref _kernelPoolWaiters);
                        kernelWaitRegistered = true;

                        // Dekker re-check after advertising waiter visibility to PutNewObject.
                        if (TryPopHealthyFromGeneralPool(out obj, callerCountedInWaitCount: true))
                        {
                            Interlocked.Decrement(ref _kernelPoolWaiters);
                            kernelWaitRegistered = false;
                            break;
                        }
                        if (!allowCreate && MaxPoolSize != 0 && (Count + Volatile.Read(ref _creatingCount)) < MaxPoolSize)
                        {
                            allowCreate = true;
                        }

                        int remainingMs;
                        if (isInfinite)
                        {
                            remainingMs = Timeout.Infinite;
                        }
                        else
                        {
                            remainingMs = (int)Math.Max(0, deadlineMs - Environment.TickCount64);
                            if (remainingMs == 0 && waitForMultipleObjectsTimeout != 0)
                            {
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Wait timed out.", Id);
                                connection = null;
                                return false;
                            }
                        }

                        try
                        {
                            waitResult = WaitHandle.WaitAny(_waitHandles.GetHandles(allowCreate), remainingMs);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _kernelPoolWaiters);
                            kernelWaitRegistered = false;
                        }

                        switch (waitResult)
                        {
                            case WaitHandle.WaitTimeout:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Wait timed out.", Id);
                                connection = null;
                                return false;

                            case ERROR_HANDLE:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Errors are set.", Id);
                                _errorState.ThrowIfActive();
                                break;

                            case CREATION_HANDLE:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Creating new connection.", Id);
                                obj = UserCreateRequest(owningObject, timeout);
                                if (obj == null)
                                {
                                    if (Count + Volatile.Read(ref _creatingCount) >= MaxPoolSize && MaxPoolSize != 0)
                                    {
                                        if (!ReclaimEmancipatedObjects())
                                        {
                                            Debug.Assert(2 == CREATION_HANDLE, "creation handle changed value");
                                            allowCreate = false;
                                        }
                                    }
                                }
                                break;

                            case SEMAPHORE_HANDLE:
                                DecrementSemaphorePermits();
                                obj = GetFromGeneralPool();

                                bool isIdleExpired = obj != null && IsIdleExpired(obj);
                                if ((obj != null) && (isIdleExpired || !obj.IsConnectionAlive()))
                                {
                                    string reason = isIdleExpired ? "idle-expired" : "found dead";
                                    SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Connection {1}, {2} and removed.", Id, obj.ObjectID, reason);
                                    DestroyObject(obj);
                                    obj = null;

                                    if (onlyOneCheckConnection)
                                    {
                                        int createWaitMs = isInfinite ? Timeout.Infinite : (int)Math.Max(0, deadlineMs - Environment.TickCount64);
                                        using SemaphoreHolder semaphoreHolder = new(_waitHandles.CreationSemaphore, createWaitMs, this);
                                        if (semaphoreHolder.Obtained)
                                        {
                                            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Creating new connection.", Id);
                                            obj = UserCreateRequest(owningObject, timeout);
                                        }
                                        else
                                        {
                                            if (Volatile.Read(ref _waitCount) > 1)
                                            {
                                                QueuePoolCreateRequest();
                                            }
                                            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Wait timed out.", Id);
                                            connection = null;
                                            return false;
                                        }
                                    }
                                    else
                                    {
                                        allowCreate = true;
                                        if (Volatile.Read(ref _waitCount) > 1)
                                        {
                                            QueuePoolCreateRequest();
                                        }
                                    }
                                }
                                else if (obj == null && !allowCreate && MaxPoolSize != 0 && (Count + Volatile.Read(ref _creatingCount)) < MaxPoolSize)
                                {
                                    allowCreate = true;
                                }
                                break;

                            case WAIT_ABANDONED + SEMAPHORE_HANDLE:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Semaphore handle abandonded.", Id);
                                throw new AbandonedMutexException(SEMAPHORE_HANDLE, _waitHandles.PoolSemaphore);

                            case WAIT_ABANDONED + ERROR_HANDLE:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Error handle abandonded.", Id);
                                throw new AbandonedMutexException(ERROR_HANDLE, _waitHandles.ErrorEvent);

                            case WAIT_ABANDONED + CREATION_HANDLE:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, Creation handle abandoned.", Id);
                                throw new AbandonedMutexException(CREATION_HANDLE, _waitHandles.CreationSemaphore);

                            default:
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetConnection|RES|CPOOL> {0}, WaitForMultipleObjects={1}", Id, waitResult);
                                throw ADP.InternalError(ADP.InternalErrorCode.UnexpectedWaitAnyResult);
                        }
                    }
                    finally
                    {
                        if (kernelWaitRegistered)
                        {
                            Interlocked.Decrement(ref _kernelPoolWaiters);
                        }
                        if (CREATION_HANDLE == waitResult)
                        {
                            try
                            {
                                _waitHandles.CreationSemaphore.Release(1);
                            }
                            finally
                            {
                                OnCreationSemaphoreReleased();
                            }
                        }
                    }

                    // Do not use this pooled connection if access token is about to expire soon before we can connect.
                    if (obj != null && obj.IsAccessTokenExpired)
                    {
                        DestroyObject(obj);
                        obj = null;
                        allowCreate = true;
                        if (Volatile.Read(ref _waitCount) > 1)
                        {
                            QueuePoolCreateRequest();
                        }
                    }
                } while (obj == null);
            }
            finally
            {
                Interlocked.Decrement(ref _waitCount);
            }

            if (obj != null)
            {
                PrepareConnection(owningObject, obj, transaction, timeout);
            }

            connection = obj;

            return true;
        }

        private void PrepareConnection(DbConnection owningObject, DbConnectionInternal obj, Transaction transaction, TimeoutTimer timeout)
        {
            lock (obj.SyncLock)
            {   // Protect against Clear and ReclaimEmancipatedObjects, which call IsEmancipated, which is affected by PrePush and PostPop
                obj.PostPop(owningObject);
            }
            try
            {
                obj.ActivateConnection(transaction, timeout);
            }
            catch
            {
                // if Activate throws an exception
                // put it back in the pool or have it properly disposed of
                this.ReturnInternalConnection(obj, owningObject);
                throw;
            }
        }

        /// <summary>
        /// Creates a new connection to replace an existing connection
        /// </summary>
        /// <param name="owningObject">Outer connection that currently owns <paramref name="oldConnection"/></param>
        /// <param name="oldConnection">Inner connection that will be replaced</param>
        /// <param name="timeout">Overall timeout budget for this connection request.</param>
        /// <returns>A new inner connection that is attached to the <paramref name="owningObject"/>, or null if the pool was retired before admission.</returns>
        public DbConnectionInternal ReplaceConnection(DbConnection owningObject, DbConnectionInternal oldConnection, TimeoutTimer timeout)
        {
            using PoolPruningGuard.Lease lease = _pruningGuard.TryEnter();
            if (!lease.IsActive)
            {
                return null;
            }
            return ReplaceConnectionCore(owningObject, oldConnection, timeout);
        }

        private DbConnectionInternal ReplaceConnectionCore(DbConnection owningObject, DbConnectionInternal oldConnection, TimeoutTimer timeout)
        {
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.ReplaceConnection|RES|CPOOL> {0}, replacing connection.", Id);
            DbConnectionInternal newConnection = UserCreateRequest(owningObject, timeout, oldConnection);

            if (newConnection != null)
            {
                PrepareConnection(owningObject, newConnection, oldConnection.EnlistedTransaction, timeout);

                if (oldConnection.Pool is { } ownerPool && !ReferenceEquals(ownerPool, this))
                {
                    // The factory redirected this replacement because the old connection's pool
                    // was retired. CreateObject only removes connections this pool owns, so doom
                    // the old connection and return it to its owner, which removes it from that
                    // pool's inventory exactly once.
                    oldConnection.DoomThisConnection();
                    ownerPool.ReturnInternalConnection(oldConnection, owningObject);
                    SqlClientEventSource.Log.TryPoolerTraceEvent(
                        "<prov.DbConnectionPool.ReplaceConnection|RES|CPOOL> {0}, "
                            + "Replaced old {1} from pool {2} with new {3}.",
                        Id,
                        oldConnection.ObjectID,
                        ownerPool.Id,
                        newConnection.ObjectID);
                    return newConnection;
                }

                oldConnection.DeactivateConnection();
                oldConnection.Dispose();
            }

            return newConnection;
        }
    }
}
