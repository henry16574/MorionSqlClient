// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient
{
    internal partial class SqlConnectionFactory
    {
        private void PruneConnectionPoolGroups(object state)
        {
            // When debugging this method, expect multiple threads at the same time
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<prov.SqlConnectionFactory.PruneConnectionPoolGroups|RES|INFO|CPOOL> {0}", ObjectId);

            // First, walk the pool release list and attempt to clear each pool, when the pool is
            // finally empty, we dispose of it. If the pool isn't empty, it's because there are
            // active connections or distributed transactions that need it.
            lock (_poolsToReleaseLock)
            {
                if (_poolsToRelease.Count != 0)
                {
                    IDbConnectionPool[] poolsToRelease = _poolsToRelease.ToArray();
                    foreach (IDbConnectionPool pool in poolsToRelease)
                    {
                        if (pool is not null)
                        {
                            pool.Clear();

                            if (pool.Count == 0)
                            {
                                _poolsToRelease.Remove(pool);

                                SqlClientEventSource.Log.TryAdvancedTraceEvent("<prov.SqlConnectionFactory.PruneConnectionPoolGroups|RES|INFO|CPOOL> {0}, ReleasePool={1}", ObjectId, pool.Id);
                            }
                        }
                    }
                }
            }

            // Next, walk the pool entry release list and dispose of each pool entry when it is
            // finally empty.  If the pool entry isn't empty, it's because there are active pools
            // that need it.
            lock (_poolGroupsToReleaseLock)
            {
                if (_poolGroupsToRelease.Count != 0)
                {
                    DbConnectionPoolGroup[] poolGroupsToRelease = _poolGroupsToRelease.ToArray();
                    foreach (DbConnectionPoolGroup poolGroup in poolGroupsToRelease)
                    {
                        if (poolGroup != null)
                        {
                            int poolsLeft = poolGroup.Clear(); // may add entries to _poolsToRelease

                            if (poolsLeft == 0)
                            {
                                _poolGroupsToRelease.Remove(poolGroup);
                                SqlClientEventSource.Log.TryAdvancedTraceEvent("<prov.SqlConnectionFactory.PruneConnectionPoolGroups|RES|INFO|CPOOL> {0}, ReleasePoolGroup={1}", ObjectId, poolGroup.ObjectID);
                            }
                        }
                    }
                }
            }

            // Finally, we walk through the collection of connection pool entries and prune each
            // one. This will cause any empty pools to be put into the release list.
            lock (_factoryLock)
            {
                Dictionary<ConnectionPoolKey, DbConnectionPoolGroup> connectionPoolGroups = _connectionPoolGroups;
                Dictionary<ConnectionPoolKey, DbConnectionPoolGroup> newConnectionPoolGroups = null;

                foreach (KeyValuePair<ConnectionPoolKey, DbConnectionPoolGroup> entry in connectionPoolGroups)
                {
                    if (entry.Value != null)
                    {
                        Debug.Assert(!entry.Value.IsDisabled, "Disabled pool entry discovered");

                        // entries start active and go idle during prune if all pools are gone
                        // move idle entries from last prune pass to a queue for pending release
                        // otherwise process entry which may move it from active to idle
                        if (entry.Value.Prune())
                        {
                            // may add entries to _poolsToRelease
                            QueuePoolGroupForRelease(entry.Value);
                            if (!string.IsNullOrEmpty(entry.Key.ConnectionString) &&
                                entry.Key.Credential is null &&
                                entry.Key.AccessToken is null &&
                                entry.Key.AccessTokenCallback is null &&
                                entry.Key.SspiContextProvider is null)
                            {
                                _warmPoolGroupByConnectionString.TryRemove(
                                    new KeyValuePair<string, DbConnectionPoolGroup>(entry.Key.ConnectionString, entry.Value));
                            }

                            if (newConnectionPoolGroups is null)
                            {
                                newConnectionPoolGroups = new Dictionary<ConnectionPoolKey, DbConnectionPoolGroup>(connectionPoolGroups.Count - 1);
                                foreach (KeyValuePair<ConnectionPoolKey, DbConnectionPoolGroup> prev in connectionPoolGroups)
                                {
                                    if (ReferenceEquals(prev.Value, entry.Value))
                                    {
                                        break;
                                    }
                                    if (prev.Value != null)
                                    {
                                        newConnectionPoolGroups.Add(prev.Key, prev.Value);
                                    }
                                }
                            }
                        }
                        else if (newConnectionPoolGroups is not null)
                        {
                            newConnectionPoolGroups.Add(entry.Key, entry.Value);
                        }
                    }
                }

                if (newConnectionPoolGroups is not null)
                {
                    _connectionPoolGroups = newConnectionPoolGroups;
                }
            }

            // Everything above may have drained the last of the pending work. If so, park the
            // timer rather than waking the process every pruning period forever.
            StopPruningTimerIfIdle();
        }

        /// <summary>
        /// Arms the pruning timer if it is not already running.
        /// </summary>
        /// <remarks>
        /// The caller must publish the new pool group before calling this, and must not hold
        /// lock(this). <see cref="StopPruningTimerIfIdle"/> re-reads all three collections under
        /// <see cref="_pruningTimerLock"/>, so it can never disarm on behalf of work that has
        /// already been published.
        /// </remarks>
        private void EnsurePruningTimerRunning()
        {
            lock (_pruningTimerLock)
            {
                if (_pruningTimerEnabled || _pruningTimerDisposed)
                {
                    return;
                }

                _pruningTimerEnabled = true;
                _pruningTimer.Change(_pruningDueTime, _pruningPeriod);

                SqlClientEventSource.Log.TryAdvancedTraceEvent("<prov.SqlConnectionFactory.EnsurePruningTimerRunning|RES|INFO|CPOOL> {0}, pruning timer started", ObjectId);
            }
        }

        /// <summary>
        /// Disarms the pruning timer if there is nothing left to prune. Called at the tail of
        /// <see cref="PruneConnectionPoolGroups"/>.
        /// </summary>
        private void StopPruningTimerIfIdle()
        {
            lock (_pruningTimerLock)
            {
                if (!_pruningTimerEnabled || _pruningTimerDisposed || HasPruningWork())
                {
                    return;
                }

                _pruningTimerEnabled = false;
                _pruningTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

                SqlClientEventSource.Log.TryAdvancedTraceEvent("<prov.SqlConnectionFactory.StopPruningTimerIfIdle|RES|INFO|CPOOL> {0}, pruning timer stopped, nothing left to prune", ObjectId);
            }
        }

        /// <summary>
        /// Whether any of the three collections walked by <see cref="PruneConnectionPoolGroups"/>
        /// still hold work. Must be called while holding <see cref="_pruningTimerLock"/>.
        /// </summary>
        private bool HasPruningWork()
        {
            // _connectionPoolGroups is replaced wholesale rather than mutated in place, so reading
            // the reference without lock(this) is safe and avoids a lock-ordering inversion.
            if (_connectionPoolGroups.Count != 0)
            {
                return true;
            }

            lock (_poolsToReleaseLock)
            {
                if (_poolsToRelease.Count != 0)
                {
                    return true;
                }
            }

            lock (_poolGroupsToReleaseLock)
            {
                return _poolGroupsToRelease.Count != 0;
            }
        }

        /// <summary>
        /// Runs a single pruning pass synchronously on the calling thread. Test hook.
        /// </summary>
        internal void RunPruningPass() => PruneConnectionPoolGroups(state: null);

        private void TryGetConnectionCompletedContinuation(Task<DbConnectionInternal> task, object state)
        {
            // Decompose the state into the parameters we want
            var openState = (NonPooledOpenContinuationState)state;
            CancellationTokenSource cts = openState.CancellationTokenSource;
            TaskCompletionSource<DbConnectionInternal> tcs = openState.Completion;

            cts.Dispose();

            if (task.IsCanceled)
            {
                tcs.TrySetException(ADP.ExceptionWithStackTrace(ADP.NonPooledOpenTimeout()));
            }
            else if (task.IsFaulted)
            {
                tcs.TrySetException(task.Exception.InnerException);
            }
            else
            {
                if (!tcs.TrySetResult(task.Result))
                {
                    // The outer TaskCompletionSource was already completed
                    // Which means that we don't know if someone has messed with the outer connection in the middle of creation
                    // So the best thing to do now is to destroy the newly created connection
                    task.Result.DoomThisConnection();
                    task.Result.Dispose();
                }
            }
        }

        /// <summary>
        /// Disposes the pruning timer and drains the pools when the hosting assembly load context
        /// is going away.
        /// </summary>
        private void Unload(object sender, EventArgs e)
        {
            try
            {
                lock (_pruningTimerLock)
                {
                    _pruningTimerDisposed = true;
                    _pruningTimerEnabled = false;
                    _pruningTimer.Dispose();
                }
            }
            finally
            {
                ClearAllPools();
            }
        }

        private void SqlConnectionFactoryAssemblyLoadContext_Unloading(AssemblyLoadContext obj)
        {
            Unload(obj, EventArgs.Empty);
        }

        private void SubscribeToAssemblyLoadContextUnload()
        {
            var alc = AssemblyLoadContext.GetLoadContext(typeof(SqlConnectionFactory).Assembly);
            if (alc != null)
            {
                alc.Unloading += SqlConnectionFactoryAssemblyLoadContext_Unloading;
            }
        }
    }
}
