// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient
{
    // @TODO: Facade pattern (interface, use interface, add constructor overloads for providing non-default interface, reseal)
    internal partial class SqlConnectionFactory
    {
        #region Member Variables
        
        private static readonly TimeSpan PruningDueTime = TimeSpan.FromMinutes(4);
        private static readonly TimeSpan PruningPeriod = TimeSpan.FromSeconds(30);
        private static readonly Task<DbConnectionInternal> CompletedTask =
            Task.FromResult<DbConnectionInternal>(null);
        
        // s_pendingOpenNonPooled is an array of tasks used to throttle creation of non-pooled
        // connections to a maximum of Environment.ProcessorCount at a time.
        private static readonly Lock s_pendingOpenNonPooledLock = new();
        private static readonly Task<DbConnectionInternal>[] s_pendingOpenNonPooled =
            new Task<DbConnectionInternal>[Environment.ProcessorCount];
        
        private static int s_objectTypeCount;
        private static uint s_pendingOpenNonPooledNext = 0;

        private readonly Lock _factoryLock = new();
        private readonly Lock _poolGroupsToReleaseLock = new();
        private readonly Lock _poolsToReleaseLock = new();
        private readonly List<DbConnectionPoolGroup> _poolGroupsToRelease;
        private readonly List<IDbConnectionPool> _poolsToRelease;
        private readonly Timer _pruningTimer;
        private readonly TimeSpan _pruningDueTime;
        private readonly TimeSpan _pruningPeriod;

        // Guards every state transition of _pruningTimer.
        //
        // Lock ordering: _pruningTimerLock is outermost. StopPruningTimerIfIdle takes it and then
        // the release-list locks, so neither may be held when arming. It deliberately reads
        // _connectionPoolGroups without taking _factoryLock (the dictionary is swapped wholesale, so
        // reading the reference is safe), which keeps the lock graph acyclic.
        private readonly Lock _pruningTimerLock = new();
        private bool _pruningTimerEnabled;
        private bool _pruningTimerDisposed;

        private Dictionary<ConnectionPoolKey, DbConnectionPoolGroup> _connectionPoolGroups;
        private const int MaxWarmPoolGroupCacheEntries = 256;
        private readonly ConcurrentDictionary<string, DbConnectionPoolGroup> _warmPoolGroupByConnectionString =
            new ConcurrentDictionary<string, DbConnectionPoolGroup>(StringComparer.Ordinal);

        #endregion
        
        #region Constructors
        
        protected SqlConnectionFactory()
            : this(PruningDueTime, PruningPeriod)
        {
        }

        /// <summary>
        /// Constructs a factory with a custom pruning cadence. Intended for tests, which would
        /// otherwise have to wait minutes for the default schedule to produce an observable
        /// result.
        /// </summary>
        /// <param name="pruningDueTime">Delay before the first pruning pass.</param>
        /// <param name="pruningPeriod">Interval between subsequent pruning passes.</param>
        protected SqlConnectionFactory(TimeSpan pruningDueTime, TimeSpan pruningPeriod)
        {
            _pruningDueTime = pruningDueTime;
            _pruningPeriod = pruningPeriod;
            _connectionPoolGroups = new Dictionary<ConnectionPoolKey, DbConnectionPoolGroup>();
            _poolsToRelease = new List<IDbConnectionPool>();
            _poolGroupsToRelease = new List<DbConnectionPoolGroup>();

            // The timer is created disarmed. It is armed on demand whenever there is something to
            // prune and disarmed again by the callback once everything has drained, so that an
            // idle process is not woken every pruning period for the life of the process.
            _pruningTimer = ADP.UnsafeCreateTimer(
                PruneConnectionPoolGroups,
                state: null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            
            SubscribeToAssemblyLoadContextUnload();
        }
        
        #endregion
        
        #region Properties
        
        internal static SqlConnectionFactory Instance { get; } = new SqlConnectionFactory(); 
        
        internal int ObjectId { get; } = Interlocked.Increment(ref s_objectTypeCount);

        /// <summary>
        /// Whether the pruning timer is currently armed. Test hook.
        /// </summary>
        internal bool IsPruningTimerActive
        {
            get
            {
                lock (_pruningTimerLock)
                {
                    return _pruningTimerEnabled;
                }
            }
        }
        
        #endregion

        #region Public Methods
        
        internal void ClearAllPools()
        {
            using SqlClientEventScope scope = SqlClientEventScope.Create(nameof(SqlConnectionFactory));
            foreach (DbConnectionPoolGroup group in _connectionPoolGroups.Values)
            {
                group?.Clear();
            }
        }
        
        internal void ClearPool(DbConnection connection)
        {
            ADP.CheckArgumentNull(connection, nameof(connection));
            
            using SqlClientEventScope scope = SqlClientEventScope.Create("<prov.SqlConnectionFactory.ClearPool|API> {0}", GetObjectId(connection));
            DbConnectionPoolGroup poolGroup = GetConnectionPoolGroup(connection);
            poolGroup?.Clear();
        }
        
        internal void ClearPool(ConnectionPoolKey key)
        {
            ADP.CheckArgumentNull(key.ConnectionString, $"{nameof(key)}.{nameof(key.ConnectionString)}");
            
            using SqlClientEventScope scope = SqlClientEventScope.Create("<prov.SqlConnectionFactory.ClearPool|API> connectionString");
            if (_connectionPoolGroups.TryGetValue(key, out DbConnectionPoolGroup poolGroup))
            {
                poolGroup?.Clear();
            }
        }

        internal DbConnectionPoolProviderInfo CreateConnectionPoolProviderInfo(SqlConnectionOptions connectionOptions) =>
            connectionOptions.UserInstance
                ? new SqlConnectionPoolProviderInfo()
                : null;
        
        internal DbConnectionInternal CreateNonPooledConnection(
            DbConnection owningConnection,
            DbConnectionPoolGroup poolGroup,
            TimeoutTimer timeout)
        {
            Debug.Assert(owningConnection is not null, "null owningConnection?");
            Debug.Assert(poolGroup is not null, "null poolGroup?");

            DbConnectionInternal newConnection = CreateConnection(
                poolGroup.ConnectionOptions,
                poolGroup.PoolKey,
                poolGroup.ProviderInfo,
                pool: null,
                owningConnection,
                timeout);
            if (newConnection is not null)
            {
                newConnection.MakeNonPooledObject(owningConnection);
            }
            
            SqlClientEventSource.Log.TryTraceEvent("<prov.SqlConnectionFactory.CreateNonPooledConnection|RES|CPOOL> {0}, Non-pooled database connection created.", ObjectId);
            return newConnection;
        }

        internal DbConnectionInternal CreatePooledConnection(
            DbConnection owningConnection,
            IDbConnectionPool pool,
            TimeoutTimer timeout)
        {
            Debug.Assert(pool != null, "null pool?");

            DbConnectionInternal newConnection = CreateConnection(
                pool.PoolGroup.ConnectionOptions,
                pool.PoolGroup.PoolKey,
                pool.PoolGroup.ProviderInfo,
                pool,
                owningConnection,
                timeout);

            if (newConnection is null)
            {
                throw ADP.InternalError(ADP.InternalErrorCode.CreateObjectReturnedNull);    // CreateObject succeeded, but null object
            }

            if (!newConnection.CanBePooled)
            {
                throw ADP.InternalError(ADP.InternalErrorCode.NewObjectCannotBePooled);        // CreateObject succeeded, but non-poolable object
            }

            newConnection.MakePooledConnection(pool);

            SqlClientEventSource.Log.TryTraceEvent("<prov.SqlConnectionFactory.CreatePooledConnection|RES|CPOOL> {0}, Pooled database connection created.", ObjectId);

            newConnection.PrePush(null);

            return newConnection;
        }

        internal DbConnectionPoolGroup GetConnectionPoolGroup(
            string connectionString,
            out SqlConnectionOptions userConnectionOptions)
        {
            if (string.IsNullOrEmpty(connectionString))
            {
                userConnectionOptions = null;
                return null;
            }

            if (_warmPoolGroupByConnectionString.TryGetValue(connectionString, out DbConnectionPoolGroup connectionPoolGroup))
            {
                if (!connectionPoolGroup.IsDisabled || connectionPoolGroup.PoolGroupOptions is null)
                {
                    userConnectionOptions = connectionPoolGroup.ConnectionOptions;
                    return connectionPoolGroup;
                }

                _warmPoolGroupByConnectionString.TryRemove(
                    new KeyValuePair<string, DbConnectionPoolGroup>(connectionString, connectionPoolGroup));
            }

            userConnectionOptions = null;
            ConnectionPoolKey key = new ConnectionPoolKey(
                connectionString,
                credential: null,
                accessToken: null,
                accessTokenCallback: null,
                sspiContextProvider: null);
            return GetConnectionPoolGroup(key, null, ref userConnectionOptions);
        }

        internal DbConnectionPoolGroup GetConnectionPoolGroup(
            ConnectionPoolKey key,
            DbConnectionPoolGroupOptions poolOptions,
            ref SqlConnectionOptions userConnectionOptions)
        {
            if (string.IsNullOrEmpty(key.ConnectionString))
            {
                return null;
            }
            
            if (!_connectionPoolGroups.TryGetValue(key, out DbConnectionPoolGroup connectionPoolGroup) || 
                (connectionPoolGroup.IsDisabled && connectionPoolGroup.PoolGroupOptions != null))
            {
                // If we can't find an entry for the connection string in
                // our collection of pool entries, then we need to create a
                // new pool entry and add it to our collection.

                SqlConnectionOptions connectionOptions = new SqlConnectionOptions(key.ConnectionString);

                if (userConnectionOptions is null)
                {
					// We only allow one expansion on the connection string
                    userConnectionOptions = connectionOptions;
                    string expandedConnectionString = connectionOptions.Expand();

                    // if the expanded string is same instance (default implementation), then use the already created options
                    if ((object)expandedConnectionString != (object)key.ConnectionString)
                    {
                        // CONSIDER: caching the original string to reduce future parsing
                        ConnectionPoolKey newKey = (ConnectionPoolKey)key.Clone();
                        newKey.ConnectionString = expandedConnectionString;
                        return GetConnectionPoolGroup(newKey, null, ref userConnectionOptions);
                    }
                }

                if (poolOptions is null)
                {
                    if (connectionPoolGroup is not null)
                    {
                        // reusing existing pool option in case user originally used SetConnectionPoolOptions
                        poolOptions = connectionPoolGroup.PoolGroupOptions;
                    }
                    else
                    {
                        // Note: may return null for non-pooled connections
                        poolOptions = CreateConnectionPoolGroupOptions(connectionOptions);
                    }
                }

                lock (_factoryLock)
                {
                    if (!_connectionPoolGroups.TryGetValue(key, out connectionPoolGroup))
                    {
                        DbConnectionPoolGroup newConnectionPoolGroup =
                            new DbConnectionPoolGroup(connectionOptions, key, poolOptions)
                            {
                                ProviderInfo = CreateConnectionPoolGroupProviderInfo(connectionOptions)
                            };

                        // build new dictionary with space for new connection string
                        Dictionary<ConnectionPoolKey, DbConnectionPoolGroup> newConnectionPoolGroups = 
                            new Dictionary<ConnectionPoolKey, DbConnectionPoolGroup>(1 + _connectionPoolGroups.Count);
                        foreach (KeyValuePair<ConnectionPoolKey, DbConnectionPoolGroup> entry in _connectionPoolGroups)
                        {
                            newConnectionPoolGroups.Add(entry.Key, entry.Value);
                        }

                        // lock prevents race condition with PruneConnectionPoolGroups
                        newConnectionPoolGroups.Add(key, newConnectionPoolGroup);

                        connectionPoolGroup = newConnectionPoolGroup;
                        _connectionPoolGroups = newConnectionPoolGroups;
                    }
                    else
                    {
                        Debug.Assert(!connectionPoolGroup.IsDisabled, "Disabled pool entry discovered");
                    }
                }
                
                Debug.Assert(connectionPoolGroup != null, "how did we not create a pool entry?");
                Debug.Assert(userConnectionOptions != null, "how did we not have user connection options?");

                // Registering a pool group is the only way pruning work enters the factory: pools
                // and pool groups are only ever queued for release while a group is still
                // registered, and the timer cannot disarm until every collection is empty. Armed
                // outside lock(this) to keep _pruningTimerLock outermost.
                EnsurePruningTimerRunning();
            }
            else if (userConnectionOptions is null)
            {
                userConnectionOptions = connectionPoolGroup.ConnectionOptions;
            }

            if (connectionPoolGroup is not null &&
                (!connectionPoolGroup.IsDisabled || connectionPoolGroup.PoolGroupOptions is null) &&
                key.Credential is null &&
                key.AccessToken is null &&
                key.AccessTokenCallback is null &&
                key.SspiContextProvider is null &&
                ReferenceEquals(userConnectionOptions, connectionPoolGroup.ConnectionOptions) &&
                _warmPoolGroupByConnectionString.Count < MaxWarmPoolGroupCacheEntries)
            {
                _warmPoolGroupByConnectionString.TryAdd(key.ConnectionString, connectionPoolGroup);
            }

            return connectionPoolGroup;
        }

        internal void QueuePoolForRelease(IDbConnectionPool pool, bool clearing)
        {
            // Queue the pool up for release -- we'll clear it out and dispose of it as the last
            // part of the pruning timer callback so we don't do it with the pool entry or the pool
            // collection locked.
            Debug.Assert(pool != null, "null pool?");

            // Set the pool to the shutdown state to force all active connections to be
            // automatically disposed when they are returned to the pool
            pool.Shutdown();

            lock (_poolsToReleaseLock)
            {
                if (clearing)
                {
                    pool.Clear();
                }
                _poolsToRelease.Add(pool);
            }
        }

        internal void QueuePoolGroupForRelease(DbConnectionPoolGroup poolGroup)
        {
            Debug.Assert(poolGroup != null, "null poolGroup?");
            SqlClientEventSource.Log.TryTraceEvent("<prov.SqlConnectionFactory.QueuePoolGroupForRelease|RES|INFO|CPOOL> {0}, poolGroup={1}", ObjectId, poolGroup.ObjectID);

            lock (_poolGroupsToReleaseLock)
            {
                _poolGroupsToRelease.Add(poolGroup);
            }
        }

        internal bool TryGetConnectionImmediate(
            DbConnection owningConnection,
            TimeoutTimer timeout,
            out DbConnectionInternal connection)
        {
            Debug.Assert(owningConnection is not null, "null owningConnection?");

            DbConnectionPoolGroup poolGroup = GetConnectionPoolGroup(owningConnection);
            if (poolGroup is null)
            {
                connection = null;
                return false;
            }

            IDbConnectionPool connectionPool = GetConnectionPool(owningConnection, poolGroup);
            if (connectionPool is WaitHandleDbConnectionPool waitPool && waitPool.IsRunning)
            {
                return waitPool.TryGetConnectionImmediate(owningConnection, timeout, out connection);
            }

            connection = null;
            return false;
        }

        internal bool TryGetConnection(
            DbConnection owningConnection,
            TaskCompletionSource<DbConnectionInternal> retry,
            DbConnectionInternal oldConnection,
            TimeoutTimer timeout,
            bool forceNewConnection,
            out DbConnectionInternal connection)
        {
            Debug.Assert(owningConnection is not null, "null owningConnection?");

            connection = null;

            //  Work around race condition with clearing the pool between GetConnectionPool obtaining pool 
            //  and GetConnection on the pool checking the pool state.  Clearing the pool in this window
            //  will switch the pool into the ShuttingDown state, and GetConnection will return null.
            //  There is probably a better solution involving locking the pool/group, but that entails a major
            //  re-design of the connection pooling synchronization, so is postponed for now.

            // Use retriesLeft to prevent CPU spikes with incremental sleep
            // start with one msec, double the time every retry
            // max time is: 1 + 2 + 4 + ... + 2^(retries-1) == 2^retries -1 == 1023ms (for 10 retries)
            int retriesLeft = 10;
            int timeBetweenRetriesMilliseconds = 1;

            do
            {
                DbConnectionPoolGroup poolGroup = GetConnectionPoolGroup(owningConnection);
                
                // Doing this on the callers thread is important because it looks up the WindowsIdentity from the thread.
                IDbConnectionPool connectionPool = GetConnectionPool(owningConnection, poolGroup);
                if (connectionPool == null)
                {
                    // If GetConnectionPool returns null, we can be certain that this connection
                    // should not be pooled via DbConnectionPool or have a disabled pool entry.
                    poolGroup = GetConnectionPoolGroup(owningConnection); // previous entry have been disabled

                    if (retry is not null)
                    {
                        Task<DbConnectionInternal> newTask;
                        CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
                        lock (s_pendingOpenNonPooledLock)
                        {
                            // look for an available task slot (completed or empty)
                            int idx;
                            for (idx = 0; idx < s_pendingOpenNonPooled.Length; idx++)
                            {
                                Task task = s_pendingOpenNonPooled[idx];
                                if (task is null)
                                {
                                    s_pendingOpenNonPooled[idx] = CompletedTask;
                                    break;
                                }
                                
                                if (task.IsCompleted)
                                {
                                    break;
                                }
                            }

                            // if didn't find one, pick the next one in round-robin fashion
                            if (idx == s_pendingOpenNonPooled.Length)
                            {
                                idx = (int)(s_pendingOpenNonPooledNext % s_pendingOpenNonPooled.Length);
                                unchecked
                                {
                                    s_pendingOpenNonPooledNext++;
                                }
                            }

                            // now that we have an antecedent task, schedule our work when it is completed.
                            // If it is a new slot or a completed task, this continuation will start right away.
                            newTask = CreateReplaceConnectionContinuation(
                                s_pendingOpenNonPooled[idx],
                                owningConnection,
                                retry,
                                oldConnection,
                                poolGroup,
                                timeout,
                                cancellationTokenSource);

                            // Place this new task in the slot so any future work will be queued behind it
                            s_pendingOpenNonPooled[idx] = newTask;
                        }

                        // Set up the timeout (if needed)
                        try
                        {
                            int connectionTimeoutMilliseconds = ResolveNonPooledConnectTimeoutMs(owningConnection.ConnectionTimeout);
                            if (connectionTimeoutMilliseconds > 0)
                            {
                                cancellationTokenSource.CancelAfter(connectionTimeoutMilliseconds);
                            }

                            // once the task is done, propagate the final results to the original caller
                            newTask.ContinueWith(
                                continuationAction: TryGetConnectionCompletedContinuation,
                                state: new NonPooledOpenContinuationState(cancellationTokenSource, retry),
                                scheduler: TaskScheduler.Default
                            );
                        }
                        catch
                        {
                            cancellationTokenSource.Dispose();
                            throw;
                        }

                        return false;
                    }

                    connection = CreateNonPooledConnection(owningConnection, poolGroup, timeout);
                }
                else
                {
                    if (forceNewConnection)
                    {
                        Debug.Assert(oldConnection is not DbConnectionClosed, "Force new connection, but there is no old connection");
                        
                        connection = connectionPool.ReplaceConnection(owningConnection, oldConnection, timeout);
                    }
                    else
                    {
                        if (!connectionPool.TryGetConnection(owningConnection, retry, timeout, out connection))
                        {
                            return false;
                        }
                    }

                    if (connection is null)
                    {
                        // connection creation failed on semaphore waiting or if max pool reached
                        if (connectionPool.IsRunning)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("<prov.SqlConnectionFactory.GetConnection|RES|CPOOL> {0}, GetConnection failed because a pool timeout occurred.", ObjectId);
                            // If GetConnection failed while the pool is running, the pool timeout occurred.
                            throw ADP.PooledOpenTimeout();
                        }

                        // We've hit the race condition, where the pool was shut down after we
                        // got it from the group. Yield time slice to allow shutdown activities
                        // to complete and a new, running pool to be instantiated before
                        // retrying.
                        Thread.Sleep(timeBetweenRetriesMilliseconds);
                        timeBetweenRetriesMilliseconds *= 2; // double the wait time for next iteration
                    }
                }
            } while (connection == null && retriesLeft-- > 0);

            if (connection == null)
            {
                SqlClientEventSource.Log.TryTraceEvent("<prov.SqlConnectionFactory.GetConnection|RES|CPOOL> {0}, GetConnection failed because a pool timeout occurred and all retries were exhausted.", ObjectId);
                // exhausted all retries or timed out - give up
                throw ADP.PooledOpenTimeout();
            }

            return true;
        }
        
        #endregion

        internal static int ResolveNonPooledConnectTimeoutMs(int connectionTimeoutSeconds)
        {
            if (connectionTimeoutSeconds <= 0)
            {
                return 0;
            }

            return connectionTimeoutSeconds > int.MaxValue / 1000
                ? int.MaxValue
                : connectionTimeoutSeconds * 1000;
        }

        private sealed class NonPooledOpenContinuationState(
            CancellationTokenSource cancellationTokenSource,
            TaskCompletionSource<DbConnectionInternal> completion)
        {
            internal readonly CancellationTokenSource CancellationTokenSource = cancellationTokenSource;
            internal readonly TaskCompletionSource<DbConnectionInternal> Completion = completion;
        }

        internal DbConnectionPoolGroupProviderInfo CreateConnectionPoolGroupProviderInfo(
            SqlConnectionOptions connectionOptions) =>
            new SqlConnectionPoolGroupProviderInfo(connectionOptions);

        internal SqlConnectionOptions FindSqlConnectionOptions(ConnectionPoolKey key)
        {
            Debug.Assert(key is not null, "Key cannot be null");

            SqlConnectionOptions connectionOptions = null;
            
            if (!string.IsNullOrEmpty(key.ConnectionString) &&
                _connectionPoolGroups.TryGetValue(key, out DbConnectionPoolGroup poolGroup))
            {
                connectionOptions = poolGroup.ConnectionOptions;
            }
            
            if (connectionOptions is null)
            {
                connectionOptions = new SqlConnectionOptions(key.ConnectionString);
            }
            
            if (connectionOptions.IsEmpty)
            {
                throw ADP.NoConnectionString();
            }
            
            return connectionOptions;
        }

        // @TODO: All these methods seem redundant ... shouldn't we always have a SqlConnection?
        internal DbConnectionPoolGroup GetConnectionPoolGroup(DbConnection connection)
        {
            SqlConnection c = (connection as SqlConnection);
            if (c != null)
            {
                return c.PoolGroup;
            }
            return null;
        }

        internal DbConnectionInternal GetInnerConnection(DbConnection connection)
        {
            SqlConnection c = (connection as SqlConnection);
            if (c != null)
            {
                return c.InnerConnection;
            }
            return null;
        }

        internal int GetObjectId(DbConnection connection)
        {
            SqlConnection c = (connection as SqlConnection);
            if (c != null)
            {
                return c.ObjectID;
            }
            return 0;
        }

        internal void PermissionDemand(DbConnection outerConnection)
        {
            SqlConnection c = (outerConnection as SqlConnection);
            if (c != null)
            {
                c.PermissionDemand();
            }
        }

        internal void SetConnectionPoolGroup(DbConnection outerConnection, DbConnectionPoolGroup poolGroup)
        {
            SqlConnection c = (outerConnection as SqlConnection);
            if (c != null)
            {
                c.PoolGroup = poolGroup;
            }
        }

        internal void SetInnerConnectionEvent(DbConnection owningObject, DbConnectionInternal to)
        {
            SqlConnection c = (owningObject as SqlConnection);
            if (c != null)
            {
                c.SetInnerConnectionEvent(to);
            }
        }

        internal bool SetInnerConnectionFrom(DbConnection owningObject, DbConnectionInternal to, DbConnectionInternal from)
        {
            SqlConnection c = (owningObject as SqlConnection);
            if (c != null)
            {
                return c.SetInnerConnectionFrom(to, from);
            }
            return false;
        }

        internal void SetInnerConnectionTo(DbConnection owningObject, DbConnectionInternal to)
        {
            SqlConnection c = (owningObject as SqlConnection);
            if (c != null)
            {
                c.SetInnerConnectionTo(to);
            }
        }

        #region Private Methods
        
        // @TODO: I think this could be broken down into methods more specific to use cases above
        protected virtual DbConnectionInternal CreateConnection(
            SqlConnectionOptions options,
            ConnectionPoolKey poolKey,
            DbConnectionPoolGroupProviderInfo poolGroupProviderInfo,
            IDbConnectionPool pool,
            DbConnection owningConnection,
            TimeoutTimer timeout)
        {
            SqlConnectionOptions opt = options;
            ConnectionPoolKey key = poolKey;
            SessionData recoverySessionData = null;

            SqlConnection sqlOwningConnection = owningConnection as SqlConnection;
            bool applyTransientFaultHandling = sqlOwningConnection?._applyTransientFaultHandling ?? false;

            if (sqlOwningConnection != null)
            {
                recoverySessionData = sqlOwningConnection._recoverySessionData;
            }

            bool redirectedUserInstance = false;
            DbConnectionPoolIdentity identity = null;

            // Pass DbConnectionPoolIdentity to SqlInternalConnectionTds if using integrated security.
            // Used by notifications.
            if (opt.IntegratedSecurity || opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated)
            {
                if (pool != null)
                {
                    identity = pool.Identity;
                }
                else
                {
                    identity = DbConnectionPoolIdentity.GetCurrent();
                }
            }

            // FOLLOWING IF BLOCK IS ENTIRELY FOR SSE USER INSTANCES
            // If "user instance=true" is in the connection string, we're using SSE user instances
            if (opt.UserInstance)
            {
                // opt.DataSource is used to create the SSE connection
                redirectedUserInstance = true;
                string instanceName;

                if (pool == null || pool.Count <= 0)
                {
                    // Non-pooled or pooled and no connections in the pool.

                    // NOTE: Cloning connection option opt to set 'UserInstance=True' and 'Enlist=False'
                    //       This first connection is established to SqlExpress to get the instance name
                    //       of the UserInstance.
                    SqlConnectionOptions sseopt = new SqlConnectionOptions(
                        opt,
                        opt.DataSource,
                        userInstance: true,
                        setEnlistValue: false);

                    SqlConnectionInternal sseConnection = new SqlConnectionInternal(
                        identity,
                        sseopt,
                        timeout,
                        key.Credential,
                        providerInfo: null,
                        newPassword: string.Empty,
                        newSecurePassword: null,
                        redirectedUserInstance: false,
                        applyTransientFaultHandling: applyTransientFaultHandling,
                        sspiContextProvider: key.SspiContextProvider,
                        registeredApplication: sqlOwningConnection?.RegisteredApplication ?? RegisteredApplication.Unknown);
                    using (sseConnection)
                    {
                        // NOTE: Retrieve <UserInstanceName> here. This user instance name will be
                        //     used below to connect to the SQL Express User Instance.
                        instanceName = sseConnection.InstanceName;

                        // Set future transient fault handling based on connection options.
                        // sqlOwningConnection is null for background warmup/replenishment creations,
                        // which have no owning connection to carry this state forward; only propagate
                        // it when an owning connection is present (matches the null-safe reads above).
                        if (sqlOwningConnection != null)
                        {
                            sqlOwningConnection._applyTransientFaultHandling = opt != null && opt.ConnectRetryCount > 0;
                        }

                        if (!instanceName.StartsWith(@"\\.\", StringComparison.Ordinal))
                        {
                            throw SQL.NonLocalSSEInstance();
                        }

                        if (pool != null)
                        {
                            // Pooled connection - cache result
                            SqlConnectionPoolProviderInfo providerInfo = (SqlConnectionPoolProviderInfo)pool.ProviderInfo;

                            // No lock since we are already in creation mutex
                            providerInfo.InstanceName = instanceName;
                        }
                    }
                }
                else
                {
                    // Cached info from pool.
                    SqlConnectionPoolProviderInfo providerInfo = (SqlConnectionPoolProviderInfo)pool.ProviderInfo;

                    // No lock since we are already in creation mutex
                    instanceName = providerInfo.InstanceName;
                }

                // NOTE: Here connection option opt is cloned to set 'instanceName=<UserInstanceName>' that was
                //       retrieved from the previous SSE connection. For this UserInstance connection 'Enlist=True'.
                // options immutable - stored in global hash - don't modify
                opt = new SqlConnectionOptions(opt, instanceName, userInstance: false, setEnlistValue: null);
                poolGroupProviderInfo = null; // null so we do not pass to constructor below...
            }

            return new SqlConnectionInternal(
                identity,
                opt,
                timeout,
                key.Credential,
                poolGroupProviderInfo,
                newPassword: string.Empty,
                newSecurePassword: null,
                redirectedUserInstance,
                recoverySessionData,
                applyTransientFaultHandling,
                key.AccessToken,
                pool,
                key.AccessTokenCallback,
                key.SspiContextProvider,
                registeredApplication: sqlOwningConnection?.RegisteredApplication ?? RegisteredApplication.Unknown);
        }

        private static DbConnectionPoolGroupOptions CreateConnectionPoolGroupOptions(SqlConnectionOptions connectionOptions)
        {
            SqlConnectionOptions opt = connectionOptions;

            DbConnectionPoolGroupOptions poolingOptions = null;

            if (opt.Pooling)
            {    // never pool context connections.
                int connectionTimeout = opt.ConnectTimeout;

                if (connectionTimeout > 0 && connectionTimeout < int.MaxValue / 1000)
                {
                    connectionTimeout *= 1000;
                }
                else if (connectionTimeout >= int.MaxValue / 1000)
                {
                    connectionTimeout = int.MaxValue;
                }
                
                if (opt.Authentication is SqlAuthenticationMethod.ActiveDirectoryInteractive
                                       or SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow)
                {
                    // interactive/device code flow mode will always have pool's CreateTimeout = 10 x ConnectTimeout.
                    if (connectionTimeout >= Int32.MaxValue / 10)
                    {
                        connectionTimeout = Int32.MaxValue;
                    }
                    else
                    {
                        connectionTimeout *= 10;
                    }
                    SqlClientEventSource.Log.TryTraceEvent("SqlConnectionFactory.CreateConnectionPoolGroupOptions | Set connection pool CreateTimeout '{0}' when Authentication mode '{1}' is used.", connectionTimeout, opt.Authentication);
                }

                poolingOptions = new DbConnectionPoolGroupOptions(
                    opt.IntegratedSecurity || opt.Authentication is SqlAuthenticationMethod.ActiveDirectoryIntegrated,
                    opt.MinPoolSize,
                    opt.MaxPoolSize,
                    connectionTimeout,
                    opt.LoadBalanceTimeout,
                    opt.Enlist,
                    opt.IdleTimeout);
            }
            return poolingOptions;
        }

        private Task<DbConnectionInternal> CreateReplaceConnectionContinuation(
            Task<DbConnectionInternal> task,
            DbConnection owningConnection,
            TaskCompletionSource<DbConnectionInternal> retry,
            DbConnectionInternal oldConnection,
            DbConnectionPoolGroup poolGroup,
            TimeoutTimer timeout,
            CancellationTokenSource cancellationTokenSource)
        {
            return task.ContinueWith(
                _ =>
                {
                    System.Transactions.Transaction originalTransaction = ADP.GetCurrentTransaction();
                    try
                    {
                        ADP.SetCurrentTransaction(retry.Task.AsyncState as System.Transactions.Transaction);
                        
                        DbConnectionInternal newConnection = CreateNonPooledConnection(owningConnection, poolGroup, timeout);
                        
                        if (oldConnection?.State == ConnectionState.Open)
                        {
                            oldConnection.Dispose();
                        }
                        
                        return newConnection;
                    }
                    finally
                    {
                        ADP.SetCurrentTransaction(originalTransaction);
                    }
                },
                cancellationTokenSource.Token,
                TaskContinuationOptions.LongRunning,
                TaskScheduler.Default
            );
        }

        private IDbConnectionPool GetConnectionPool(
            DbConnection owningObject,
            DbConnectionPoolGroup connectionPoolGroup)
        {
            // If poolgroup is disabled, it will be replaced with a new entry

            Debug.Assert(owningObject != null, "null owningObject?");
            Debug.Assert(connectionPoolGroup != null, "null connectionPoolGroup?");

            // It is possible that while the outer connection object has been sitting around in a
            // closed and unused state in some long-running app, the pruner may have come along and
            // remove this the pool entry from the master list. If we were to use a pool entry in
            // this state, we would create "unmanaged" pools, which would be bad. To avoid this
            // problem, we automagically re-create the pool entry whenever it's disabled.

            // however, don't rebuild connectionOptions if no pooling is involved - let new connections do that work
            if (connectionPoolGroup.IsDisabled && connectionPoolGroup.PoolGroupOptions != null)
            {
                SqlClientEventSource.Log.TryTraceEvent("<prov.SqlConnectionFactory.GetConnectionPool|RES|INFO|CPOOL> {0}, DisabledPoolGroup={1}", ObjectId, connectionPoolGroup.ObjectID);

                // reusing existing pool option in case user originally used SetConnectionPoolOptions
                DbConnectionPoolGroupOptions poolOptions = connectionPoolGroup.PoolGroupOptions;

                // get the string to hash on again
                SqlConnectionOptions connectionOptions = connectionPoolGroup.ConnectionOptions;
                Debug.Assert(connectionOptions != null, "prevent expansion of connectionString");

                connectionPoolGroup = GetConnectionPoolGroup(connectionPoolGroup.PoolKey, poolOptions, ref connectionOptions);
                Debug.Assert(connectionPoolGroup != null, "null connectionPoolGroup?");
                SetConnectionPoolGroup(owningObject, connectionPoolGroup);
            }
            
            IDbConnectionPool connectionPool = connectionPoolGroup.GetConnectionPool(this);
            return connectionPool;
        }
        
        #endregion
    }
}

