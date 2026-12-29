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
    /// <summary>
    /// A concrete implementation of <see cref="IDbConnectionPool"/> used by <c>Microsoft.Data.SqlClient</c>
    /// to efficiently manage a pool of reusable <see cref="DbConnectionInternal"/> objects backing ADO.NET <c>SqlConnection</c> instances.
    ///
    /// <para><b>Primary Responsibilities:</b></para>
    /// <list type="bullet">
    ///   <item><description><b>Connection Reuse and Pooling:</b> Uses two stacks (<c>_stackNew</c> and <c>_stackOld</c>) to manage idle connections. Ensures efficient reuse and limits new connection creation.</description></item>
    ///   <item><description><b>Transaction-Aware Pooling:</b> Tracks connections enlisted in <see cref="System.Transactions.Transaction"/> using <c>TransactedConnectionPool</c> and <c>TransactedConnectionList</c>, ensuring proper context reuse.</description></item>
    ///   <item><description><b>Concurrency and Synchronization:</b> Uses wait handles and semaphores via <c>PoolWaitHandles</c> to coordinate safe multi-threaded access.</description></item>
    ///   <item><description><b>Connection Lifecycle Management:</b> Manages creation (<c>CreateObject</c>), deactivation (<c>DeactivateObject</c>), destruction (<c>DestroyObject</c>), and reclamation (<c>ReclaimEmancipatedObjects</c>) of internal connections.</description></item>
    ///   <item><description><b>Error Handling and Resilience:</b> Implements retry and exponential backoff in <c>TryGetConnection</c> and delegates blocking-period bookkeeping (cached exception, exit timer) to <see cref="BlockingPeriodErrorState"/>.</description></item>
    ///   <item><description><b>Minimum Pool Size Enforcement:</b> Maintains the <c>MinPoolSize</c> by spawning background tasks to create new connections when needed.</description></item>
    ///   <item><description><b>Load Balancing Support:</b> Honors <c>LoadBalanceTimeout</c> to clean up idle connections and distribute load evenly.</description></item>
    ///   <item><description><b>Telemetry and Tracing:</b> Uses <c>SqlClientEventSource</c> for extensive diagnostic tracing of connection lifecycle events.</description></item>
    ///   <item><description><b>Pending Request Queue:</b> Queues unresolved connection requests in <c>_pendingOpens</c> and processes them using background threads.</description></item>
    ///   <item><description><b>Identity and Authentication Context:</b> Manages identity-based reuse via a dictionary of <c>DbConnectionPoolAuthenticationContext</c> keyed by user identity.</description></item>
    /// </list>
    ///
    /// <para><b>Key Concepts in Design:</b></para>
    /// <list type="bullet">
    ///   <item><description>Stacks and queues for free and pending connections</description></item>
    ///   <item><description>Synchronization via <c>WaitHandle</c>, <c>Semaphore</c>, and <c>ManualResetEvent</c></description></item>
    ///   <item><description>Support for transaction enlistment and affinity</description></item>
    ///   <item><description>Timer-based cleanup to prune idle or expired connections</description></item>
    ///   <item><description>Background thread spawning for servicing deferred requests and replenishing the pool</description></item>
    /// </list>
    /// </summary>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed deterministically by TryDisposeResources once Shutdown completes and all leases, workers, lifecycle ops, and pooled connections drain to zero.")]
    internal sealed partial class WaitHandleDbConnectionPool : IDbConnectionPool
    {
        private static readonly int s_maxConcurrentCreates = Math.Clamp(Environment.ProcessorCount, 2, 8);
        private const int PendingWorkerIdleLingerMs = 100;
        private const int SaturatedPeekSliceMs = 250;

        private static int _objectTypeCount;
        private readonly PoolPruningGuard _pruningGuard;

        public int Id { get; } = Interlocked.Increment(ref _objectTypeCount);

        // Non-zero once Shutdown's one-time cleanup has started.
        private int _shutdownInitiated;

        // Non-zero once Shutdown() has finished touching _waitHandles (after PendingOpenWakeup.Set()).
        private int _shutdownCompleted;

        // Non-zero once TryDisposeResources() has claimed and started disposing _errorState/_waitHandles.
        private int _resourcesDisposed;

        // Tracks unleased lifecycle operations (DeactivateObject, DestroyObject, WaitForPendingOpen)
        // that may touch _waitHandles or observe Count after Shutdown closes _pruningGuard.
        private int _activeLifecycleOps;

        // This class is a way to stash our cloned Tx key for later disposal when it's no longer needed.
        // We can't get at the key in the dictionary without enumerating entries, so we stash an extra
        // copy as part of the value.

        internal sealed class PendingGetConnection
        {
            public PendingGetConnection(long dueTime, DbConnection owner, TaskCompletionSource<DbConnectionInternal> completion, TimeoutTimer timeout, PoolPruningGuard.Lease lease)
            {
                DueTime = dueTime;
                Owner = owner;
                Completion = completion;
                Timeout = timeout;
                _lease = lease;
            }
            public long DueTime { get; private set; }
            // Pruning lease owned by this request. A field (not a property) so releasing it mutates
            // this storage and repeated releases are no-ops.
            private PoolPruningGuard.Lease _lease;
            /// <summary>Releases the pruning lease once the request is processed; idempotent.</summary>
            public void ReleaseLease() => _lease.Dispose();

            // 0 = unclaimed, 1 = claimed by a worker or abandoned by a failed scheduler.
            private int _claimed;

            /// <summary>
            /// Claims the request for a worker. Only the claimant may process it and release its
            /// lease, so a worker never loses admission while it is creating a connection.
            /// </summary>
            public bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

            /// <summary>
            /// Releases the lease of a request no worker has claimed. Returns
            /// <see langword="false"/> when a worker already owns it; that worker keeps the
            /// lease until it finishes and releases it itself.
            /// </summary>
            public bool TryAbandon()
            {
                if (!TryClaim())
                {
                    return false;
                }
                ReleaseLease();
                return true;
            }
            public DbConnection Owner { get; private set; }
            public TaskCompletionSource<DbConnectionInternal> Completion { get; private set; }
            public TimeoutTimer Timeout { get; private set; }
        }

        private sealed class PoolWaitHandles : IDisposable
        {
            private readonly Semaphore _poolSemaphore;
            private readonly ManualResetEvent _errorEvent;

            // Using a Mutex requires ThreadAffinity because SQL CLR can swap
            // the underlying Win32 thread associated with a managed thread in preemptive mode.
            // Using an AutoResetEvent does not have that complication.
            private readonly Semaphore _creationSemaphore;
            private readonly AutoResetEvent _pendingOpenWakeup = new AutoResetEvent(false);

            private readonly WaitHandle[] _handlesWithCreate;
            private readonly WaitHandle[] _handlesWithoutCreate;
            private readonly WaitHandle[] _handlesSaturatedPeek;
            private int _disposed;

            internal PoolWaitHandles()
            {
                _poolSemaphore = new Semaphore(0, MAX_Q_SIZE);
                _errorEvent = new ManualResetEvent(false);
                _creationSemaphore = new Semaphore(s_maxConcurrentCreates, s_maxConcurrentCreates);

                _handlesWithCreate = new WaitHandle[] { _poolSemaphore, _errorEvent, _creationSemaphore };
                _handlesWithoutCreate = new WaitHandle[] { _poolSemaphore, _errorEvent };
                _handlesSaturatedPeek = new WaitHandle[] { _poolSemaphore, _errorEvent, _pendingOpenWakeup };
            }

            internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                try
                {
                    _poolSemaphore.Dispose();
                }
                finally
                {
                    try
                    {
                        _errorEvent.Dispose();
                    }
                    finally
                    {
                        try
                        {
                            _creationSemaphore.Dispose();
                        }
                        finally
                        {
                            _pendingOpenWakeup.Dispose();
                        }
                    }
                }
            }

            internal AutoResetEvent PendingOpenWakeup
            {
                get { return _pendingOpenWakeup; }
            }

            internal WaitHandle[] HandlesSaturatedPeek
            {
                get { return _handlesSaturatedPeek; }
            }

            internal Semaphore CreationSemaphore
            {
                get { return _creationSemaphore; }
            }

            internal ManualResetEvent ErrorEvent
            {
                get { return _errorEvent; }
            }

            internal Semaphore PoolSemaphore
            {
                get { return _poolSemaphore; }
            }

            internal WaitHandle[] GetHandles(bool withCreate)
            {
                return withCreate ? _handlesWithCreate : _handlesWithoutCreate;
            }
        }

        /// <summary>
        /// Helper ref struct to obtain and release a semaphore within a synchronous scope with zero heap/boxing overhead.
        /// </summary>
        internal readonly ref struct SemaphoreHolder
        {
            private readonly Semaphore _semaphore;
            private readonly WaitHandleDbConnectionPool _pool;

            /// <summary>
            /// Whether the semaphore was successfully obtained within the timeout.
            /// </summary>
            internal bool Obtained { get; }

            /// <summary>
            /// Obtains the semaphore, waiting up to the specified timeout.
            /// </summary>
            /// <param name="semaphore"></param>
            /// <param name="timeout"></param>
            /// <param name="pool"></param>
            internal SemaphoreHolder(Semaphore semaphore, int timeout, WaitHandleDbConnectionPool pool = null)
            {
                _semaphore = semaphore;
                _pool = pool;
                Obtained = _semaphore.WaitOne(timeout);
            }

            /// <summary>
            /// Releases the semaphore if it was successfully obtained.
            /// </summary>
            public void Dispose()
            {
                if (Obtained)
                {
                    try
                    {
                        _semaphore.Release(1);
                    }
                    finally
                    {
                        _pool?.OnCreationSemaphoreReleased();
                    }
                }
            }
        }

        private sealed class ConnectionStack
        {
            private readonly Lock _lock = new();
            private DbConnectionInternal[] _items;
            private int _count;

            internal ConnectionStack(int initialCapacity = 8)
            {
                _items = new DbConnectionInternal[initialCapacity > 0 ? initialCapacity : 4];
            }

            internal int Count => Volatile.Read(ref _count);

            internal void Push(DbConnectionInternal item)
            {
                lock (_lock)
                {
                    int count = _count;
                    DbConnectionInternal[] items = _items;
                    if (count == items.Length)
                    {
                        Array.Resize(ref items, items.Length * 2);
                        _items = items;
                    }
                    items[count] = item;
                    _count = count + 1;
                }
            }

            internal bool TryPop(out DbConnectionInternal item)
            {
                lock (_lock)
                {
                    int count = _count;
                    if (count == 0)
                    {
                        item = null;
                        return false;
                    }
                    count--;
                    _count = count;
                    DbConnectionInternal[] items = _items;
                    item = items[count];
                    items[count] = null;
                    return true;
                }
            }
        }

        private const int MAX_Q_SIZE = 0x00100000;

        // The order of these is important; we want the WaitAny call to be signaled
        // for a free object before a creation signal.  Only the index first signaled
        // object is returned from the WaitAny call.
        private const int SEMAPHORE_HANDLE = 0x0;
        private const int ERROR_HANDLE = 0x1;
        private const int CREATION_HANDLE = 0x2;
        private const int BOGUS_HANDLE = 0x3;

        private const int WAIT_ABANDONED = 0x80;

        // we do want a testable, repeatable set of generated random numbers
        private static readonly Lock s_randomLock = new();
        private static readonly Random s_random = new Random(5101977); // Value obtained from Dave Driver

        private readonly int _cleanupWait;
        private readonly DbConnectionPoolIdentity _identity;

        private readonly SqlConnectionFactory _connectionFactory;
        private readonly DbConnectionPoolGroup _connectionPoolGroup;
        private readonly DbConnectionPoolGroupOptions _connectionPoolGroupOptions;
        private DbConnectionPoolProviderInfo _connectionPoolProviderInfo;

        /// <summary>
        /// The private member which carries the set of authenticationcontexts for this pool (based on the user's identity).
        /// </summary>
        private readonly ConcurrentDictionary<DbConnectionPoolAuthenticationContextKey, DbConnectionPoolAuthenticationContext> _pooledDbAuthenticationContexts;

        private readonly ConnectionStack _stackOld = new ConnectionStack();
        private readonly ConnectionStack _stackNew = new ConnectionStack();

        private readonly ConcurrentQueue<PendingGetConnection> _pendingOpens = new ConcurrentQueue<PendingGetConnection>();
        private int _pendingOpenWorkers;
        private int _busyPendingWorkers;
        private int _parkedPendingWorkers;
        private long _watchedDueTime = Timeout.Infinite;
        private int _creatingCount;
        private int _kernelPoolWaiters;
        private int _semaphorePermits;

        internal int _waitCount;
        private readonly PoolWaitHandles _waitHandles;

        private readonly TimeProvider _timeProvider;
        private readonly BlockingPeriodErrorState _errorState;

        internal Timer _cleanupTimer;

        private readonly Lock _objectListLock = new();
        private readonly List<DbConnectionInternal> _objectList;
        private int _totalObjects;

        // only created by DbConnectionPoolGroup.GetConnectionPool
        internal WaitHandleDbConnectionPool(
            SqlConnectionFactory connectionFactory,
            DbConnectionPoolGroup connectionPoolGroup,
            DbConnectionPoolIdentity identity,
            DbConnectionPoolProviderInfo connectionPoolProviderInfo,
            TimeProvider timeProvider = null)
        {
            Debug.Assert(connectionPoolGroup != null, "null connectionPoolGroup");

            _pruningGuard = new PoolPruningGuard(this);

            if (identity.IsRestricted)
            {
                throw ADP.InternalError(ADP.InternalErrorCode.AttemptingToPoolOnRestrictedToken);
            }

            lock (s_randomLock)
            {
                TimeSpan idleTimeout = connectionPoolGroup.PoolGroupOptions.IdleTimeout;
                if (LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior || idleTimeout == TimeSpan.Zero)
                {
                    // Historical 2-4 minute random cleanup window. Used for the legacy switch and for
                    // the "idle eviction disabled" state (IdleTimeout=0) where the timer still runs for
                    // non-idle maintenance but CleanupCallback skips the generational sweep.
                    _cleanupWait = s_random.Next(12, 24) * 10 * 1000; // 2-4 minutes in 10 sec intervals, WebData 103603
                }
                else
                {
                    // New idle-timeout behavior with a configured value: the WaitHandle pool takes two
                    // pruning cycles to evict an idle connection (new->old generation, then old->closed),
                    // so halve the configured timeout to approximate the requested idle lifetime. Floor
                    // the period at 1 second so small IdleTimeout values (e.g. 1s) don't schedule a
                    // sub-second timer that wakes the threadpool just to walk empty stacks.
                    long cleanupWaitMilliseconds = (long)idleTimeout.TotalMilliseconds / 2;
                    cleanupWaitMilliseconds = Math.Max(cleanupWaitMilliseconds, 1000);
                    _cleanupWait = cleanupWaitMilliseconds >= int.MaxValue ? int.MaxValue : (int)cleanupWaitMilliseconds;
                }
            }

            _connectionFactory = connectionFactory;
            _connectionPoolGroup = connectionPoolGroup;
            _connectionPoolGroupOptions = connectionPoolGroup.PoolGroupOptions;
            _connectionPoolProviderInfo = connectionPoolProviderInfo;
            _identity = identity;
            _timeProvider = timeProvider ?? TimeProvider.System;

            _waitHandles = new PoolWaitHandles();

            // Hook the wait-handle event so any thread blocked in WaitAny over the pool's
            // handles wakes up immediately when the blocking period is entered/exited.
            // _timeProvider is the system clock in production; tests inject a fake clock to
            // drive the exit timer deterministically.
            _errorState = new BlockingPeriodErrorState(
                Id,
                errorEvent: _waitHandles.ErrorEvent,
                timeProvider: _timeProvider);

            _objectList = new List<DbConnectionInternal>(MaxPoolSize);

            _pooledDbAuthenticationContexts = new ConcurrentDictionary<DbConnectionPoolAuthenticationContextKey, DbConnectionPoolAuthenticationContext>(concurrencyLevel: 4 * Environment.ProcessorCount /* default value in ConcurrentDictionary*/,
                                                                                                                                                        capacity: 2);

            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.DbConnectionPool|RES|CPOOL> {0}, Constructed.", Id);

            //_cleanupTimer & QueuePoolCreateRequest is delayed until DbConnectionPoolGroup calls
            // StartBackgroundCallbacks after pool is actually in the collection
        }

        private int CreationTimeout
        {
            get { return PoolGroupOptions.CreationTimeout; }
        }

        /// <inheritdoc/>
        public int Count => Volatile.Read(ref _totalObjects);

        /// <inheritdoc/>
        public int IdleCount => _stackNew.Count + _stackOld.Count;

        public SqlConnectionFactory ConnectionFactory => _connectionFactory;

        public bool ErrorOccurred => _errorState.HasError;

        private bool HasTransactionAffinity => PoolGroupOptions.HasTransactionAffinity;

        public TimeSpan LoadBalanceTimeout => PoolGroupOptions.LoadBalanceTimeout;

        private bool NeedToReplenish
        {
            get
            {
                if (!IsRunning) // Don't allow connection create when not running.
                {
                    return false;
                }

                int totalObjects = Count + Volatile.Read(ref _creatingCount);

                if (totalObjects >= MaxPoolSize)
                {
                    return false;
                }

                if (totalObjects < MinPoolSize)
                {
                    return true;
                }

                int freeObjects = IdleCount;
                int waitingRequests = _waitCount;
                bool needToReplenish = (freeObjects < waitingRequests) || ((freeObjects == waitingRequests) && (totalObjects > 1));

                return needToReplenish;
            }
        }

        public DbConnectionPoolIdentity Identity => _identity;

        /// <inheritdoc/>
        /// <remarks>
        /// Derived from the pruning guard's single atomic state, so the pool stops running in the
        /// same step that refuses new admission.
        /// </remarks>
        public bool IsRunning => _pruningGuard.IsRunning;

        internal int MaxPoolSize => PoolGroupOptions.MaxPoolSize;

        internal int MinPoolSize => PoolGroupOptions.MinPoolSize;

        public DbConnectionPoolGroup PoolGroup => _connectionPoolGroup;

        public DbConnectionPoolGroupOptions PoolGroupOptions => _connectionPoolGroupOptions;

        public DbConnectionPoolProviderInfo ProviderInfo => _connectionPoolProviderInfo;

        /// <summary>
        /// Return the pooled authentication contexts.
        /// </summary>
        public ConcurrentDictionary<DbConnectionPoolAuthenticationContextKey, DbConnectionPoolAuthenticationContext> AuthenticationContexts => _pooledDbAuthenticationContexts;

        public bool UseLoadBalancing => PoolGroupOptions.UseLoadBalancing;

        private bool UsingIntegrateSecurity => DbConnectionPoolIdentity.NoIdentity != _identity;

        /// <summary>
        /// Periodic pruning callback invoked by <see cref="_cleanupTimer"/>. Destroys idle
        /// connections that have aged out of the general pool (those above
        /// <see cref="MinPoolSize"/> that have been on <c>_stackOld</c> for a full cleanup
        /// period) and promotes the remaining <c>_stackNew</c> entries onto <c>_stackOld</c>
        /// so they become eligible for pruning on the next tick. Connections held in the
        /// <see cref="TransactedConnectionPool"/> are not touched here; the transaction-end
        /// event is responsible for releasing them.
        /// </summary>
        /// <remarks>
        /// Exposed as <c>internal</c> (rather than <c>private</c>) solely so unit tests can
        /// invoke a deterministic prune cycle without waiting on the cleanup timer.
        /// </remarks>
#nullable enable annotations
        internal void CleanupCallback(object? state)
        {
            // Keep the pruning guard leased across the entire callback so a concurrent Shutdown
            // cannot dispose _waitHandles or _errorState while an in-flight tick runs.
            using PoolPruningGuard.Lease lease = _pruningGuard.TryEnter();
            if (!lease.IsActive)
            {
                return;
            }

            // Called when the cleanup-timer ticks over.

            // This is the automatic pruning method.  Every period, we will
            // perform a two-step process:
            //
            // First, for each free object above MinPoolSize, we will obtain a
            // semaphore representing one object and destroy one from old stack.
            // We will continue this until we either reach MinPoolSize, we are
            // unable to obtain a free object, or we have exhausted all the
            // objects on the old stack.
            //
            // Second we move all free objects on the new stack to the old stack.
            // So, every period the objects on the old stack are destroyed and
            // the objects on the new stack are pushed to the old stack.  All
            // objects that are currently out and in use are not on either stack.
            //
            // With this logic, objects are pruned from the pool if unused for
            // at least one period but not more than two periods.
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.CleanupCallback|RES|INFO|CPOOL> {0}", Id);

            // Idle eviction (the generational destroy/age-into-old-stack sweep below) is enabled under
            // the legacy switch, or when the new behavior is on with a non-zero IdleTimeout. When the
            // new behavior is on and IdleTimeout is 0, eviction is disabled entirely: skip the sweep
            // and only run the MinPoolSize floor maintenance.
            bool idleEvictionEnabled =
                LocalAppContextSwitches.UseLegacyIdleTimeoutBehavior ||
                PoolGroupOptions.IdleTimeout != TimeSpan.Zero;

            // Destroy free objects that put us above MinPoolSize from old stack.
            while (idleEvictionEnabled && Count > MinPoolSize)
            {
                if (_stackOld.TryPop(out DbConnectionInternal obj))
                {
                    Debug.Assert(obj != null, "null connection is not expected");

                    bool shouldDestroy = true;
                    lock (obj.SyncLock)
                    {
                        if (obj.IsTransactionRoot)
                        {
                            shouldDestroy = false;
                        }
                    }

                    if (shouldDestroy)
                    {
                        DestroyObject(obj);
                    }
                    else
                    {
                        obj.SetInStasis();
                    }
                }
                else
                {
                    break;
                }
            }

            // Push to the old-stack.  For each free object, move object from
            // new stack to old stack.
            if (idleEvictionEnabled)
            {
                while (_stackNew.TryPop(out DbConnectionInternal obj))
                {
                    Debug.Assert(obj != null, "null connection is not expected");
                    SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.CleanupCallback|RES|INFO|CPOOL> {0}, ChangeStacks={1}", Id, obj.ObjectID);
                    Debug.Assert(!obj.IsEmancipated, "pooled object not in pool");

                    if (!IsRunning || !obj.CanBePooled || obj.IsConnectionDoomed)
                    {
                        RetireUnpushedObject(obj);
                        continue;
                    }

                    _stackOld.Push(obj);
                    Interlocked.MemoryBarrier();
                    if (!IsRunning)
                    {
                        while (_stackOld.TryPop(out DbConnectionInternal stranded))
                        {
                            RetireUnpushedObject(stranded);
                        }
                        break;
                    }
                    if (Volatile.Read(ref _kernelPoolWaiters) > 0)
                    {
                        ReleasePoolSemaphoreSafe();
                    }
                }
            }

            // Queue up a request to bring us up to MinPoolSize
            QueuePoolCreateRequest();
        }
#nullable restore annotations

        public void Clear()
        {
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.Clear|RES|CPOOL> {0}, Clearing.", Id);
            DbConnectionInternal obj;

            // First, quickly doom everything.
            lock (_objectListLock)
            {
                int count = _objectList.Count;

                for (int i = 0; i < count; ++i)
                {
                    obj = _objectList[i];

                    if (obj != null)
                    {
                        obj.DoNotPoolThisConnection();
                    }
                }
            }

            // Second, dispose of all the free connections.
            while (_stackNew.TryPop(out obj))
            {
                Debug.Assert(obj != null, "null connection is not expected");

                DestroyObject(obj);
            }
            while (_stackOld.TryPop(out obj))
            {
                Debug.Assert(obj != null, "null connection is not expected");

                DestroyObject(obj);
            }

            // Finally, reclaim everything that's emancipated (which, because
            // it's been doomed, will cause it to be disposed of as well)
            ReclaimEmancipatedObjects();
            SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.Clear|RES|CPOOL> {0}, Cleared.", Id);
        }

        private Timer CreateCleanupTimer() =>
            ADP.UnsafeCreateTimer(
                new TimerCallback(CleanupCallback),
                null,
                _cleanupWait,
                _cleanupWait);

        // Callers must already hold a pruning guard lease (admission, replacement, or pool-create lease),
        // so already-admitted work can finish after Shutdown closes the guard.
        private DbConnectionInternal CreateObject(DbConnection owningObject, DbConnectionInternal oldConnection, TimeoutTimer timeout, bool slotReserved = false)
        {
            DbConnectionInternal newObj = null;
            bool slotReleased = !slotReserved;

            try
            {
                newObj = _connectionFactory.CreatePooledConnection(
                    owningObject,
                    this,
                    timeout);

                lock (_objectListLock)
                {
                    if ((oldConnection != null) && (oldConnection.Pool == this))
                    {
                        _objectList.Remove(oldConnection);
                    }
                    _objectList.Add(newObj);
                    Volatile.Write(ref _totalObjects, _objectList.Count);
                    if (!slotReleased)
                    {
                        _creatingCount--;
                        slotReleased = true;
                    }
                }

                SqlClientEventSource.Log.TryPoolerTraceEvent("<prov.DbConnectionPool.CreateObject|RES|CPOOL> {0}, Connection {1}, Added to pool.", Id, newObj?.ObjectID);

                // A successful creation clears any prior error state and resets backoff.
                _errorState.Clear();
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                ADP.TraceExceptionWithoutRethrow(e);

                if (!_connectionPoolGroup.IsBlockingPeriodEnabled())
                {
                    throw;
                }

                // Close associated Parser if connection already established.
                if (newObj?.IsConnectionAlive() == true)
                {
                    newObj.Dispose();
                }

                newObj = null; // set to null, so we do not return bad new object

                // Enter the blocking period: caches the exception, schedules the exit timer,
                // and signals the wait-handle error event via the onEnter callback.
                _errorState.Enter(e);

                throw;
            }
            finally
            {
                if (!slotReleased)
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
            return newObj;
        }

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
                        catch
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
                                            catch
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
