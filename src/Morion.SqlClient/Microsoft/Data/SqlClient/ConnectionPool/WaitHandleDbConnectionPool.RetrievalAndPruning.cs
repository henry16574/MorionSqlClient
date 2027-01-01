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

        private DbConnectionInternal GetFromGeneralPool()
        {
            DbConnectionInternal obj = null;

            if (!_stackNew.TryPop(out obj))
            {
                if (!_stackOld.TryPop(out obj))
                {
                    obj = null;
                }
                else
                {
                    Debug.Assert(obj != null, "null connection is not expected");
                }
            }
            else
            {
                Debug.Assert(obj != null, "null connection is not expected");
            }

            // When another thread is clearing this pool,
            // it will remove all connections in this pool which causes the
            // following assert to fire, which really mucks up stress against
            // checked bits.

            if (obj != null)
            {
                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.GetFromGeneralPool|RES|CPOOL> {0}, Connection {1}, Popped from general pool.", Id, obj.ObjectID);
            }
            return obj;
        }

        private static readonly Action<(WaitHandleDbConnectionPool Pool, PoolPruningGuard.Lease Lease)> s_poolCreateRequestCallback =
            static state => state.Pool.PoolCreateRequestCore(state.Lease);

        private void PoolCreateRequestCore(PoolPruningGuard.Lease lease)
        {
            // called by pooler to ensure pool requests are currently being satisfied -
            // creation mutex has not been obtained
            long scopeID = SqlClientEventSource.Log.TryPoolerScopeEnterEvent("<prov.DbConnectionPool.PoolCreateRequest|RES|INFO|CPOOL> {0}", Id);
            try
            {
                if (IsRunning)
                {
                    // in case WaitForPendingOpen ever failed with no subsequent OpenAsync calls,
                    // start it back up again
                    if (!_pendingOpens.IsEmpty)
                    {
                        try
                        {
                            EnsurePendingOpenWorker();
                        }
                        catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                        {
                            // Best-effort respawn.
                        }
                    }

                    // Before creating any new objects, reclaim any released objects that were
                    // not closed.
                    ReclaimEmancipatedObjects();

                    if (!ErrorOccurred)
                    {
                        if (NeedToReplenish)
                        {
                            // Check to see if pool was created using integrated security and if so, make
                            // sure the identity of current user matches that of user that created pool.
                            // If it doesn't match, do not create any objects on the ThreadPool thread,
                            // since either Open will fail or we will open a object for this pool that does
                            // not belong in this pool.  The side effect of this is that if using integrated
                            // security min pool size cannot be guaranteed.
                            if (UsingIntegrateSecurity && !_identity.Equals(DbConnectionPoolIdentity.GetCurrent()))
                            {
                                return;
                            }

                            try
                            {
                                // Obtain creation mutex so we're the only one creating objects
                                using SemaphoreHolder semaphoreHolder = new(_waitHandles.CreationSemaphore, CreationTimeout, this);

                                if (semaphoreHolder.Obtained)
                                {
                                    DbConnectionInternal newObj;

                                    // Check ErrorOccurred again after obtaining mutex
                                    if (!ErrorOccurred)
                                    {
                                        while (NeedToReplenish)
                                        {
                                            bool slotReserved = false;
                                            lock (_objectListLock)
                                            {
                                                if (MaxPoolSize != 0 && _totalObjects + _creatingCount >= MaxPoolSize)
                                                {
                                                    break;
                                                }
                                                _creatingCount++;
                                                slotReserved = true;
                                            }
                                            try
                                            {
                                                TimeoutTimer replenishTimeout = TimeoutTimer.StartNew(
                                                    TimeSpan.FromMilliseconds(CreationTimeout));
                                                // Transfer ownership of the reserved _creatingCount slot to CreateObject before invocation
                                                // so a throw inside CreateObject does not double-decrement _creatingCount in our finally.
                                                slotReserved = false;
                                                newObj = CreateObject(owningObject: null, oldConnection: null, timeout: replenishTimeout, slotReserved: true);
                                            }
                                            catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                                            {
                                                break;
                                            }
                                            finally
                                            {
                                                if (slotReserved)
                                                {
                                                    lock (_objectListLock)
                                                    {
                                                        _creatingCount--;
                                                    }
                                                    Interlocked.MemoryBarrier();
                                                    if (!_pendingOpens.IsEmpty)
                                                    {
                                                        _waitHandles.PendingOpenWakeup.Set();
                                                        TryEnsurePendingOpenWorker();
                                                    }
                                                }
                                            }
                                            // We do not need to check error flag here, since we know if
                                            // CreateObject returned null, we are in error case.
                                            if (newObj != null)
                                            {
                                                PutNewObject(newObj);
                                            }
                                            else
                                            {
                                                break;
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    // do not wait forever and potential block this worker thread
                                    // instead wait for a period of time and just requeue to try again
                                    QueuePoolCreateRequest();
                                }
                            }
                            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                            {
                                // Now that CreateObject can throw, we need to catch the exception and discard it.
                                // There is no further action we can take beyond tracing.  The error will be
                                // thrown to the user the next time they request a connection.
                                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.PoolCreateRequest|RES|CPOOL> {0}, PoolCreateRequest called CreateConnection which threw an exception: {1}", Id, e);
                            }
                        }
                    }
                }
            }
            finally
            {
                // Release the lease handed over by QueuePoolCreateRequest.
                lease.Dispose();
                SqlClientEventSource.Log.TryPoolerScopeLeaveEvent(scopeID);
            }
        }

        private void PutNewObject(DbConnectionInternal obj)
        {
            Debug.Assert(obj != null, "why are we adding a null object to the pool?");

            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.PutNewObject|RES|CPOOL> {0}, Connection {1}, Pushing to general pool.", Id, obj.ObjectID);

            // Stamp the return time so IsIdleExpired can later decide whether the connection has sat
            // unused too long. Skip the stamp when idle expiry is disabled or the legacy idle-timeout
            // behavior is in effect to avoid the per-return DateTime.UtcNow on the hot return path;
            // IsIdleExpired short-circuits on the same conditions so the value would be unread in
            // those cases.
            if (!LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior &&
                PoolGroupOptions.IdleTimeout != TimeSpan.Zero)
            {
                obj.SetReturnedTime();
            }

            if (!_pendingOpens.IsEmpty && TryHandoffToPendingOpen(obj))
            {
                return;
            }

            PushOrRetireToNewStack(obj);
        }

        private void PushOrRetireToNewStack(DbConnectionInternal obj)
        {
            if (!IsRunning || !obj.CanBePooled || obj.IsConnectionDoomed)
            {
                RetireUnpushedObject(obj);
                return;
            }

            _stackNew.Push(obj);
            // Single full fence before both IsRunning and _kernelPoolWaiters reads (ARM64 Store-Load ordering).
            Interlocked.MemoryBarrier();

            // Dekker re-check after publishing onto _stackNew so a concurrent Shutdown()
            // (+ optional Clear()) cannot leave obj stranded on a retired pool.
            if (!IsRunning)
            {
                while (_stackNew.TryPop(out DbConnectionInternal stranded))
                {
                    RetireUnpushedObject(stranded);
                }
                return;
            }

            if (Volatile.Read(ref _kernelPoolWaiters) > 0)
            {
                ReleasePoolSemaphoreSafe();
            }
        }

        private void RetireUnpushedObject(DbConnectionInternal obj)
        {
            bool shouldDestroy = true;
            lock (obj.SyncLock)
            {
                if (obj.IsTransactionRoot)
                {
                    obj.SetInStasis();
                    shouldDestroy = false;
                }
            }
            if (shouldDestroy)
            {
                DestroyObject(obj);
            }
        }

        /// <summary>
        /// Returns true when the supplied connection has been sitting idle in the pool longer than the
        /// configured <see cref="DbConnectionPoolGroupOptions.IdleTimeout"/>. Returns false when idle
        /// eviction is off - that is, when the <see cref="LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior"/>
        /// switch is enabled or <see cref="DbConnectionPoolGroupOptions.IdleTimeout"/> is zero.
        /// </summary>
        private bool IsIdleExpired(DbConnectionInternal obj)
        {
            // Use subtraction rather than addition so the comparison cannot throw if ReturnedTime is
            // ever close to DateTime.MaxValue. A clock skew that leaves ReturnedTime in the future
            // produces a negative TimeSpan, which falls through as not-expired (fail safe).
            TimeSpan idleTimeout = PoolGroupOptions.IdleTimeout;
            return !LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior &&
                   idleTimeout != TimeSpan.Zero &&
                   DateTime.UtcNow - obj.ReturnedTime > idleTimeout;
        }

        public void ReturnInternalConnection(DbConnectionInternal obj, DbConnection owningObject)
        {
            Debug.Assert(obj != null, "null obj?");

            // Once a connection is closing (which is the state that we're in at
            // this point in time) you cannot delegate a transaction to or enlist
            // a transaction in it, so we can correctly presume that if there was
            // not a delegated or enlisted transaction to start with, that there
            // will not be a delegated or enlisted transaction once we leave the
            // lock.

            lock (obj.SyncLock)
            {
                // Calling PrePush prevents the object from being reclaimed
                // once we leave the lock, because it sets _pooledCount such
                // that it won't appear to be out of the pool.  What that
                // means, is that we're now responsible for this connection:
                // it won't get reclaimed if it gets lost.
                obj.PrePush(owningObject);
            }

            DeactivateObject(obj);
        }

        private void QueuePoolCreateRequest()
        {
            // The lease is handed to PoolCreateRequest so a queued replenishment keeps
            // the pool from being pruned before the worker runs.
            if (!IsRunning)
            {
                return;
            }

            PoolPruningGuard.Lease lease = _pruningGuard.TryEnter();
            if (!lease.IsActive)
            {
                return;
            }

            bool queued = false;
            try
            {
                queued = ThreadPool.QueueUserWorkItem(s_poolCreateRequestCallback, (this, lease), preferLocal: false);
            }
            finally
            {
                if (!queued)
                {
                    lease.Dispose();
                }
            }
        }

        private bool ReclaimEmancipatedObjects()
        {
            bool emancipatedObjectFound = false;
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.ReclaimEmancipatedObjects|RES|CPOOL> {0}", Id);
            List<DbConnectionInternal> reclaimedObjects = null;
            int count;

            lock (_objectListLock)
            {
                count = _objectList.Count;

                for (int i = 0; i < count; ++i)
                {
                    DbConnectionInternal obj = _objectList[i];

                    if (obj != null)
                    {
                        bool locked = false;

                        try
                        {
                            locked = obj.SyncLock.TryEnter();

                            if (locked)
                            { // avoid race condition with PrePush/PostPop and IsEmancipated
                                if (obj.IsEmancipated)
                                {
                                    // Inside the lock, we want to do as little
                                    // as possible, so we simply mark the object
                                    // as being in the pool, but hand it off to
                                    // an out of pool list to be deactivated,
                                    // etc.
                                    obj.PrePush(null);
                                    reclaimedObjects ??= new List<DbConnectionInternal>();
                                    reclaimedObjects.Add(obj);
                                }
                            }
                        }
                        finally
                        {
                            if (locked)
                            {
                                obj.SyncLock.Exit();
                            }
                        }
                    }
                }
            }

            // NOTE: we don't want to call DeactivateObject while we're locked,
            // because it can make roundtrips to the server and this will block
            // object creation in the pooler.  Instead, we queue things we need
            // to do up, and process them outside the lock.
            if (reclaimedObjects == null)
            {
                return false;
            }

            count = reclaimedObjects.Count;

            for (int i = 0; i < count; ++i)
            {
                DbConnectionInternal obj = reclaimedObjects[i];
                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.ReclaimEmancipatedObjects|RES|CPOOL> {0}, Connection {1}, Reclaiming.", Id, obj.ObjectID);

                emancipatedObjectFound = true;

                obj.DetachCurrentTransactionIfEnded();
                DeactivateObject(obj);
            }
            return emancipatedObjectFound;
        }

        public void Startup()
        {
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.Startup|RES|INFO|CPOOL> {0}, CleanupWait={1}", Id, _cleanupWait);

            // Hold a lease across Startup so a concurrent Shutdown cannot dispose resources
            // while creating _cleanupTimer or queuing the initial replenishment request.
            using PoolPruningGuard.Lease lease = _pruningGuard.TryEnter();
            if (!lease.IsActive)
            {
                return;
            }

            _cleanupTimer = CreateCleanupTimer();
            if (!IsRunning || Volatile.Read(ref _shutdownInitiated) != 0)
            {
                Interlocked.Exchange(ref _cleanupTimer, null)?.Dispose();
                return;
            }

            if (NeedToReplenish)
            {
                QueuePoolCreateRequest();
            }
        }

        public bool TryPrune() => _pruningGuard.TryPrune(this);

        public void Shutdown()
        {
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.Shutdown|RES|INFO|CPOOL> {0}", Id);

            // Stop admission. A prune may already have closed the guard; the cleanup below
            // must still run exactly once.
            _pruningGuard.TryClose();
            if (Interlocked.Exchange(ref _shutdownInitiated, 1) != 0)
            {
                return;
            }

            // Stop maintenance, but let admitted requests finish. Their connections are
            // destroyed by DeactivateObject when returned to this retired pool.
            Timer cleanup = Interlocked.Exchange(ref _cleanupTimer, null);
            cleanup?.Dispose();
            _waitHandles.PendingOpenWakeup.Set();

            // Publish shutdown completion strictly after Shutdown finishes touching _waitHandles,
            // then tear down immediately if all leases, workers, lifecycle ops, and connections drained.
            Interlocked.Exchange(ref _shutdownCompleted, 1);
            TryDisposeResources();

            // Keep the cached error and its expiry timer available to admitted waiters until
            // TryDisposeResources completes.

            // Leave Clear() to the factory's explicit-clear or deferred-pruning path.
            // Shutdown can run under the pool-group lock, where reclamation and connection
            // disposal must not be added before the pool is queued for release.
        }

        private DbConnectionInternal UserCreateRequest(DbConnection owningObject, TimeoutTimer timeout, DbConnectionInternal oldConnection = null)
        {
            DbConnectionInternal obj = null;
            _errorState.ThrowIfActive();

            if (oldConnection != null)
            {
                return CreateObject(owningObject, oldConnection, timeout, slotReserved: false);
            }

            lock (_objectListLock)
            {
                if (MaxPoolSize != 0 && _totalObjects + _creatingCount >= MaxPoolSize)
                {
                    return null;
                }
                _creatingCount++;
            }

            bool slotOwned = true;
            try
            {
                if ((_totalObjects & 0x1) == 0x1 || !ReclaimEmancipatedObjects())
                {
                    slotOwned = false;
                    obj = CreateObject(owningObject, null, timeout, slotReserved: true);
                }
            }
            finally
            {
                if (slotOwned)
                {
                    lock (_objectListLock)
                    {
                        _creatingCount--;
                    }
                    Interlocked.MemoryBarrier();
                    if (!_pendingOpens.IsEmpty)
                    {
                        _waitHandles.PendingOpenWakeup.Set();
                        TryEnsurePendingOpenWorker();
                    }
                    if (!ErrorOccurred && Volatile.Read(ref _kernelPoolWaiters) > 0)
                    {
                        ReleasePoolSemaphoreSafe();
                    }
                }
            }
            return obj;
        }
    }
}
