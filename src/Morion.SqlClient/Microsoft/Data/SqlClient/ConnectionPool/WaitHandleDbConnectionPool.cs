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
    }
}
