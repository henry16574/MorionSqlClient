// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;


// NOTE: The current Microsoft.VSDesigner editor attributes are implemented for System.Data.SqlClient, and are not publicly available.
// New attributes that are designed to work with Microsoft.Data.SqlClient and are publicly documented should be included in future.

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlConnection
    {

        internal Task ValidateAndReconnect(Action beforeDisconnect, int timeout)
        {
            Task runningReconnect = _currentReconnectionTask;
            // This loop in the end will return not completed reconnect task or null
            while (runningReconnect != null && runningReconnect.IsCompleted)
            {
                // clean current reconnect task (if it is the same one we checked
                Interlocked.CompareExchange<Task>(ref _currentReconnectionTask, null, runningReconnect);
                // make sure nobody started new task (if which case we did not clean it)
                runningReconnect = _currentReconnectionTask;
            }
            if (runningReconnect == null)
            {
                if (_connectRetryCount > 0)
                {
                    SqlConnectionInternal tdsConn = GetOpenTdsConnection();
                    if (tdsConn._sessionRecoveryAcknowledged)
                    {
                        TdsParserStateObject stateObj = tdsConn.Parser._physicalStateObj;
                        if (!stateObj.ValidateSNIConnection())
                        {
                            if (tdsConn.Parser._sessionPool != null)
                            {
                                if (tdsConn.Parser._sessionPool.ActiveSessionsCount > 0)
                                {
                                    // >1 MARS session
                                    if (beforeDisconnect != null)
                                    {
                                        beforeDisconnect();
                                    }
                                    OnError(SQL.CR_UnrecoverableClient(ClientConnectionId), true, null);
                                }
                            }
                            SessionData cData = tdsConn.CurrentSessionData;
                            cData.AssertUnrecoverableStateCountIsCorrect();
                            if (cData._unrecoverableStatesCount == 0)
                            {
                                bool callDisconnect = false;

                                if (_reconnectLock is null)
                                {
                                    Interlocked.CompareExchange(ref _reconnectLock, new Lock(), null);
                                }

                                lock (_reconnectLock)
                                {
                                    tdsConn.CheckEnlistedTransactionBinding();
                                    runningReconnect = _currentReconnectionTask; // double check after obtaining the lock
                                    if (runningReconnect == null)
                                    {
                                        if (cData._unrecoverableStatesCount == 0)
                                        {
                                            // could change since the first check, but now is stable since connection is know to be broken
                                            _originalConnectionId = ClientConnectionId;
                                            SqlClientEventSource.Log.TryTraceEvent("SqlConnection.ValidateAndReconnect | Info | Connection Client Connection Id {0} is invalid, reconnecting", _originalConnectionId);
                                            _recoverySessionData = cData;

                                            if (beforeDisconnect != null)
                                            {
                                                beforeDisconnect();
                                            }
                                            try
                                            {
                                                _suppressStateChangeForReconnection = true;
                                                tdsConn.DoomThisConnection();
                                            }
                                            catch (SqlException)
                                            {
                                            }
                                            // Use a static lambda + state object to avoid closure allocation and int boxing.
                                            runningReconnect = Task.Factory.StartNew(
                                                static state =>
                                                {
                                                    var args = (ReconnectState)state;
                                                    return args.Connection.ReconnectAsync(args.Timeout);
                                                },
                                                new ReconnectState(this, timeout),
                                                CancellationToken.None,
                                                TaskCreationOptions.DenyChildAttach,
                                                TaskScheduler.Default).Unwrap();
                                            // if current reconnect is not null, somebody already started reconnection task - some kind of race condition
                                            Debug.Assert(_currentReconnectionTask == null, "Duplicate reconnection tasks detected");
                                            _currentReconnectionTask = runningReconnect;
                                        }
                                    }
                                    else
                                    {
                                        callDisconnect = true;
                                    }
                                }
                                if (callDisconnect && beforeDisconnect != null)
                                {
                                    beforeDisconnect();
                                }
                            }
                            else
                            {
                                if (beforeDisconnect != null)
                                {
                                    beforeDisconnect();
                                }
                                OnError(SQL.CR_UnrecoverableServer(ClientConnectionId), true, null);
                            }
                        } // ValidateSNIConnection
                    } // sessionRecoverySupported
                } // connectRetryCount>0
            }
            else
            { // runningReconnect = null
                if (beforeDisconnect != null)
                {
                    beforeDisconnect();
                }
            }
            return runningReconnect;
        }

        // this is straightforward, but expensive method to do connection resiliency - it take locks and all preparations as for TDS request
        private void RepairInnerConnection()
        {
            WaitForPendingReconnection();
            if (_connectRetryCount == 0)
            {
                return;
            }
            SqlConnectionInternal tdsConn = InnerConnection as SqlConnectionInternal;
            if (tdsConn != null)
            {
                tdsConn.ValidateConnectionForExecute(null);
                tdsConn.GetSessionAndReconnectIfNeeded((SqlConnection)this);
            }
        }

        private void WaitForPendingReconnection()
        {
            Task reconnectTask = _currentReconnectionTask;
            if (reconnectTask != null && !reconnectTask.IsCompleted)
            {
                AsyncHelper.WaitForCompletion(reconnectTask, 0, null, rethrowExceptions: false);
            }
        }

        private void CancelOpenAndWait()
        {
            TaskCompletionSource<DbConnectionInternal> completion = Volatile.Read(ref _currentOpenCompletion);
            if (completion != null)
            {
                completion.TrySetCanceled();
                SpinWait spinner = default;
                Task openTask;
                while ((openTask = Volatile.Read(ref _currentOpenTask)) == null &&
                       Volatile.Read(ref _currentOpenCompletion) != null)
                {
                    spinner.SpinOnce(sleep1Threshold: -1);
                }
                if (openTask != null && !openTask.IsCompleted)
                {
                    ((IAsyncResult)openTask).AsyncWaitHandle.WaitOne();
                }
            }
            Debug.Assert(Volatile.Read(ref _currentOpenCompletion) == null, "After waiting for an async call to complete, there should be no completion source");
        }

        // Open->ClosedPreviouslyOpened. Also dooms the internal connection
        internal void Abort(Exception e)
        {
            DbConnectionInternal innerConnection = _innerConnection;
            if (ConnectionState.Open == innerConnection.State)
            {
                Interlocked.CompareExchange(ref _innerConnection, DbConnectionClosedPreviouslyOpened.SingletonInstance, innerConnection);
                innerConnection.DoomThisConnection();
            }

            if (e is OutOfMemoryException)
            {
                SqlClientEventSource.Log.TryTraceEvent("<prov.DbConnectionHelper.Abort|RES|INFO|CPOOL> {0}, Aborting operation due to asynchronous exception: OutOfMemory", ObjectID);
            }
            else
            {
                SqlClientEventSource.Log.TryTraceEvent("<prov.DbConnectionHelper.Abort|RES|INFO|CPOOL> {0}, Aborting operation due to asynchronous exception: {1}", ObjectID, e);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/OpenAsync/*' />
        public override Task OpenAsync(CancellationToken cancellationToken)
            => OpenAsync(SqlConnectionOverrides.None, cancellationToken);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/OpenAsyncWithOverrides/*' />
        public Task OpenAsync(SqlConnectionOverrides overrides, CancellationToken cancellationToken)
            => IsProviderRetriable ?
                InternalOpenWithRetryAsync(overrides, forceNewConnection: false, cancellationToken) :
                InternalOpenAsync(overrides, forceNewConnection: false, cancellationToken);

        private Task InternalOpenWithRetryAsync(SqlConnectionOverrides overrides, bool forceNewConnection, CancellationToken cancellationToken)
            => RetryLogicProvider.ExecuteAsync(this, () => InternalOpenAsync(overrides, forceNewConnection, cancellationToken), cancellationToken);

        private Task InternalOpenAsync(SqlConnectionOverrides overrides, bool forceNewConnection, CancellationToken cancellationToken)
        {
            long scopeID = SqlClientEventSource.Log.TryPoolerScopeEnterEvent("SqlConnection.InternalOpenAsync | API | Object Id {0}", ObjectID);
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlConnection.InternalOpenAsync | API | Correlation | Object Id {0}, Activity Id {1}", ObjectID, ActivityCorrelator.Current);
            }

            try
            {
                PrepareStatisticsForNewConnection();

                SqlStatistics statistics = null;
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    if (cancellationToken.IsCancellationRequested)
                    {
                        return Task.FromCanceled(cancellationToken);
                    }

                    if (!forceNewConnection)
                    {
                        try
                        {
                            if (TryOpenImmediate(overrides))
                            {
                                return Task.CompletedTask;
                            }
                        }
                        catch (Exception e)
                        {
                            return Task.FromException(e);
                        }
                    }

                    TaskCompletionSource<DbConnectionInternal> completion = new TaskCompletionSource<DbConnectionInternal>(null, TaskCreationOptions.RunContinuationsAsynchronously);

                    bool completed;
                    try
                    {
                        completed = TryOpen(completion, forceNewConnection, overrides);
                    }
                    catch (Exception e)
                    {
                        return Task.FromException(e);
                    }

                    if (completed)
                    {
                        return Task.CompletedTask;
                    }

                    if (completion.Task.IsCompleted)
                    {
                        return FinishAlreadyCompletedOpen(completion, overrides, forceNewConnection);
                    }

                    Volatile.Write(ref _currentOpenTask, null);
                    Volatile.Write(ref _currentOpenCompletion, completion);
                    Task openTask = CompleteOpenAsync(completion, overrides, forceNewConnection, cancellationToken);
                    Interlocked.CompareExchange(ref _currentOpenTask, openTask, null);
                    return openTask;
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
            finally
            {
                SqlClientEventSource.Log.TryPoolerScopeLeaveEvent(scopeID);
            }
        }

        private static void OpenAsyncCancel(object state)
        {
            ((TaskCompletionSource<DbConnectionInternal>)state).TrySetCanceled();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/GetSchema2/*' />
        public override DataTable GetSchema()
        {
            return GetSchema(DbMetaDataCollectionNames.MetaDataCollections, null);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/GetSchemaAsync/*' />
#if NET
        public override Task<DataTable> GetSchemaAsync(CancellationToken cancellationToken = default)
#else
        public Task<DataTable> GetSchemaAsync(CancellationToken cancellationToken = default)
#endif
        {
            return GetSchemaAsync(DbMetaDataCollectionNames.MetaDataCollections, cancellationToken);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/GetSchemaCollectionName/*' />
        public override DataTable GetSchema(string collectionName)
        {
            return GetSchema(collectionName, null);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/GetSchemaCollectionNameAsync/*' />
#if NET
        public override Task<DataTable> GetSchemaAsync(string collectionName, CancellationToken cancellationToken = default)
#else
        public Task<DataTable> GetSchemaAsync(string collectionName, CancellationToken cancellationToken = default)
#endif
        {
            return GetSchemaAsync(collectionName, null, cancellationToken);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/GetSchemaCollectionNameRestrictionValues/*' />
        public override DataTable GetSchema(string collectionName, string[] restrictionValues)
        {
            throw new NotSupportedException("GetSchema is not supported in Morion.SqlClient.");
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/GetSchemaCollectionNameRestrictionValuesAsync/*' />
#if NET
        public override Task<DataTable> GetSchemaAsync(string collectionName, string[] restrictionValues, CancellationToken cancellationToken = default)
#else
        public Task<DataTable> GetSchemaAsync(string collectionName, string[] restrictionValues, CancellationToken cancellationToken = default)
#endif
        {
            throw new NotSupportedException("GetSchema is not supported in Morion.SqlClient.");
        }

#if NET
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/CanCreateBatch/*'/>
        public override bool CanCreateBatch => true;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/CreateDbBatch/*'/>
        protected override DbBatch CreateDbBatch() => new SqlBatch(this);
#endif

        private async Task CompleteOpenAsync(
            TaskCompletionSource<DbConnectionInternal> completion,
            SqlConnectionOverrides overrides,
            bool forceNewConnection,
            CancellationToken cancellationToken)
        {
            CancellationTokenRegistration registration = default;
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.UnsafeRegister(s_openAsyncCancel, completion);
            }

            try
            {
                try
                {
                    await completion.Task.ConfigureAwait(false);
                }
                catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                {
                    // Handled uniformly below via retryTask.IsFaulted / retryTask.IsCanceled.
                }

                CompletePendingOpenCore(completion.Task, completion, overrides, forceNewConnection);
            }
            finally
            {
                registration.Dispose();
                _ = Interlocked.Exchange(ref _currentOpenTask, Task.CompletedTask);
                Interlocked.CompareExchange(ref _currentOpenCompletion, null, completion);
            }
        }

        private Task FinishAlreadyCompletedOpen(
            TaskCompletionSource<DbConnectionInternal> completion,
            SqlConnectionOverrides overrides,
            bool forceNewConnection)
        {
            try
            {
                CompletePendingOpenCore(completion.Task, completion, overrides, forceNewConnection);
                return Task.CompletedTask;
            }
            catch (TaskCanceledException)
            {
                return Task.FromCanceled(new CancellationToken(canceled: true));
            }
            catch (Exception e)
            {
                return Task.FromException(e);
            }
        }

        private void CompletePendingOpenCore(
            Task<DbConnectionInternal> retryTask,
            TaskCompletionSource<DbConnectionInternal> completion,
            SqlConnectionOverrides overrides,
            bool forceNewConnection)
        {
            SqlClientEventSource.Log.TryTraceEvent("SqlConnection.Retry | Info | Object Id {0}", ObjectID);

            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                if (retryTask.IsFaulted)
                {
                    CloseInnerConnection();
                    ExceptionDispatchInfo.Throw(retryTask.Exception.InnerException);
                }
                else if (retryTask.IsCanceled)
                {
                    CloseInnerConnection();
                    throw new TaskCanceledException();
                }

                try
                {
                    bool result;
                    // protect continuation from races with close and cancel
                    lock (InnerConnection.SyncLock)
                    {
                        result = TryOpen(completion, forceNewConnection, overrides);
                    }
                    if (!result)
                    {
                        throw ADP.ExceptionWithStackTrace(ADP.InternalError(ADP.InternalErrorCode.CompletedConnectReturnedPending));
                    }
                }
                catch
                {
                    CloseInnerConnection();
                    throw;
                }
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        private void PrepareStatisticsForNewConnection()
        {
            if (StatisticsEnabled)
            {
                if (_statistics == null)
                {
                    _statistics = new SqlStatistics();
                }
                else
                {
                    _statistics.ContinueOnNewConnection();
                }
            }
        }

        private void ValidateOpenOptions(SqlConnectionOverrides overrides)
        {
            if (LocalAppContextSwitches.GlobalizationInvariantMode)
            {
                throw SQL.GlobalizationInvariantModeNotSupported();
            }

            _applyTransientFaultHandling = !overrides.HasFlag(SqlConnectionOverrides.OpenWithoutRetry) && ConnectionOptions != null && ConnectionOptions.ConnectRetryCount > 0;

            if (ConnectionOptions != null &&
                (ConnectionOptions.Authentication == SqlAuthenticationMethod.SqlPassword ||
                #pragma warning disable 0618 // Use of obsolete member 'SqlAuthenticationMethod.ActiveDirectoryPassword'
                    ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryPassword ||
                #pragma warning restore 0618 // Use of obsolete member 'SqlAuthenticationMethod.ActiveDirectoryPassword'
                    ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryServicePrincipal) &&
                (!ConnectionOptions._hasUserIdKeyword || !ConnectionOptions._hasPasswordKeyword) &&
                _credential == null)
            {
                throw SQL.CredentialsNotProvided(ConnectionOptions.Authentication);
            }
        }

        private bool TryOpenImmediate(SqlConnectionOverrides overrides)
        {
            ValidateOpenOptions(overrides);

            DbConnectionInternal currentInner = InnerConnection;
            if (currentInner is not (DbConnectionClosedNeverOpened or DbConnectionClosedPreviouslyOpened))
            {
                return false;
            }

            if (!ConnectionFactory.SetInnerConnectionFrom(this, DbConnectionClosedConnecting.SingletonInstance, currentInner))
            {
                return false;
            }

            try
            {
                ConnectionFactory.PermissionDemand(this);

                if (!ConnectionFactory.TryGetConnectionImmediate(this, timeout: null, out DbConnectionInternal openConnection) || openConnection is null)
                {
                    ConnectionFactory.SetInnerConnectionTo(this, currentInner);
                    return false;
                }

                ConnectionFactory.SetInnerConnectionEvent(this, openConnection);
            }
            catch
            {
                if (ReferenceEquals(InnerConnection, DbConnectionClosedConnecting.SingletonInstance))
                {
                    ConnectionFactory.SetInnerConnectionTo(this, currentInner);
                }
                throw;
            }

            FinalizeOpenedConnection();
            return true;
        }

        private bool TryOpen(TaskCompletionSource<DbConnectionInternal> retry, bool forceNewConnection, SqlConnectionOverrides overrides = SqlConnectionOverrides.None)
        {
            bool result = false;

            ValidateOpenOptions(overrides);

            result = TryOpenInner(retry, forceNewConnection);

            return result;
        }

        /// <summary>
        /// Completes the inner open/replace operation and initializes parser state for the active inner connection.
        /// </summary>
        /// <param name="retry">Retry continuation used by async open paths.</param>
        /// <param name="forceNewConnection">Provide <see langword="true"/> to replace the existing inner connection with a freshly established one (for example, during reconnect after a transient fault); provide <see langword="false"/> when opening for the first time.</param>
        /// <returns><see langword="true"/> when open initialization completed synchronously; otherwise <see langword="false"/>.</returns>
        /// <remarks>
        /// The inner connection is snapshotted after the open call so downstream parser access uses a single observed
        /// instance and does not rely on a second racy read of <see cref="InnerConnection"/>.
        /// <para>
        /// <paramref name="forceNewConnection"/> may be <see langword="true"/> when the connection is currently open, or when
        /// it was previously opened and is now disconnected (the reconnect case handled by
        /// <c>DbConnectionClosedPreviouslyOpened</c> and <c>DbConnectionClosedConnecting</c>). Passing <see langword="true"/>
        /// on a connection that has never been opened will result in an exception.
        /// </para>
        /// <para>
        /// <paramref name="forceNewConnection"/> may be <see langword="false"/> when the connection has never been opened or is
        /// currently disconnected. Passing <see langword="false"/> on a connection that is already open will result in an
        /// exception.
        /// </para>
        /// </remarks>
        internal bool TryOpenInner(TaskCompletionSource<DbConnectionInternal> retry, bool forceNewConnection)
        {
            // Create a single TimeoutTimer that represents the overall connection-open budget for this
            // attempt. The timer is threaded through every layer (inner connection state transitions,
            // connection factory, pool wait, physical connection establishment) so that all of those
            // costs are charged against the same budget. This prevents the cumulative wait from exceeding
            // the configured ConnectTimeout. A fresh timer is created per TryOpen call so that each
            // retry attempt gets its own budget, matching the existing behavior.
            // Note: TimeoutTimer treats 0 seconds as infinite timeout, which matches ConnectTimeout=0 semantics.
            TimeoutTimer timeout = TimeoutTimer.StartNew(
                TimeSpan.FromSeconds(ConnectionOptions?.ConnectTimeout ?? ADP.DefaultConnectionTimeout));

            if (forceNewConnection)
            {
                if (!InnerConnection.TryReplaceConnection(this, ConnectionFactory, retry, timeout))
                {
                    return false;
                }
            }
            else
            {
                if (!InnerConnection.TryOpenConnection(this, ConnectionFactory, retry, timeout))
                {
                    return false;
                }
            }
            // does not require GC.KeepAlive(this) because of ReRegisterForFinalize below.

            // Capture InnerConnection once into a local to avoid a TOCTOU race: another thread
            // concurrently calling Open() on the same SqlConnection instance can change
            // _innerConnection to DbConnectionClosedConnecting between the TryOpenConnection()
            // call above and the cast below. Without this local capture the second read of
            // InnerConnection may return DbConnectionClosedConnecting, which is not assignable
            // to SqlConnectionInternal and would produce an opaque InvalidCastException.
            // See GitHub issue #3314.
            FinalizeOpenedConnection();
            // @TODO: CER Exception Handling was removed here (see GH#3581)

            return true;
        }

        private void FinalizeOpenedConnection()
        {
            var innerConnection = InnerConnection;
            if (innerConnection is not SqlConnectionInternal tdsInnerConnection)
            {
                throw ADP.ConnectionAlreadyOpen(innerConnection.State);
            }

            Debug.Assert(tdsInnerConnection.Parser != null, "Where's the parser?");

            if (!tdsInnerConnection.ConnectionOptions.Pooling)
            {
                // For non-pooled connections, we need to make sure that the finalizer does actually run to avoid leaking SNI handles
                GC.ReRegisterForFinalize(this);
            }

            // The _statistics can change with StatisticsEnabled. Copying to a local variable before checking for a null value.
            if (StatisticsEnabled && _statistics != null)
            {
                _statistics._openTimestamp = ADP.TimerCurrent();
                tdsInnerConnection.Parser.Statistics = _statistics;
            }
            else
            {
                tdsInnerConnection.Parser.Statistics = null;
                _statistics = null; // in case of previous Open/Close/reset_CollectStats sequence
            }
        }

        internal void PermissionDemand()
        {
            Debug.Assert(DbConnectionClosedConnecting.SingletonInstance == _innerConnection, "not connecting");

            DbConnectionPoolGroup poolGroup = PoolGroup;
            SqlConnectionOptions connectionOptions = poolGroup != null ? poolGroup.ConnectionOptions : null;
            if (connectionOptions == null || connectionOptions.IsEmpty)
            {
                throw ADP.NoConnectionString();
            }

            SqlConnectionOptions userConnectionOptions = UserConnectionOptions;
            Debug.Assert(userConnectionOptions != null, "null UserConnectionOptions");

        }


        //
        // INTERNAL PROPERTIES
        //

        internal bool HasLocalTransaction
        {
            get
            {
                return GetOpenTdsConnection().HasLocalTransaction;
            }
        }

        internal bool HasLocalTransactionFromAPI
        {
            get
            {
                Task reconnectTask = _currentReconnectionTask;
                if (reconnectTask != null && !reconnectTask.IsCompleted)
                {
                    return false; //we will not go into reconnection if we are inside the transaction
                }
                return GetOpenTdsConnection().HasLocalTransactionFromAPI;
            }
        }

        internal TdsParser Parser
        {
            get
            {
                SqlConnectionInternal tdsConnection = GetOpenTdsConnection();
                return tdsConnection.Parser;
            }
        }

        //
        // INTERNAL METHODS
        //

        internal void AddWeakReference(object value, int tag)
        {
            InnerConnection.AddWeakReference(value, tag);
        }

        internal void RemoveWeakReference(object value)
        {
            InnerConnection.RemoveWeakReference(value);
        }

        // ClosedBusy->Closed (never opened)
        // Connecting->Closed (exception during open, return to previous closed state)
        /// <summary>
        /// Finalizes a non-evented transition from a transitional inner state to a stable closed state.
        /// </summary>
        /// <param name="to">The target inner connection state object.</param>
        /// <remarks>
        /// This path is restricted to transition sources that intentionally serialize external callers while state is
        /// being updated. A compare-and-swap prevents stale writers from overwriting a newer inner connection state.
        /// </remarks>
        internal void SetInnerConnectionTo(DbConnectionInternal to)
        {
            Debug.Assert(_innerConnection != null, "null InnerConnection");
            Debug.Assert(to != null, "to null InnerConnection");

            DbConnectionInternal originalInnerConnection = _innerConnection;
            if (originalInnerConnection != DbConnectionClosedBusy.SingletonInstance &&
                originalInnerConnection != DbConnectionClosedConnecting.SingletonInstance)
            {
                // SetInnerConnectionTo is only valid while leaving a known transitional state.
                throw ADP.InternalConnectionError(ADP.ConnectionError.InvalidSourceStateForSetInnerConnectionTo);
            }

            if (originalInnerConnection != Interlocked.CompareExchange(ref _innerConnection, to, originalInnerConnection))
            {
                // Reject stale writers when another thread already advanced the state machine.
                throw ADP.InternalConnectionError(ADP.ConnectionError.FailedToCommitSetInnerConnectionTo);
            }
        }

        // Closed->Connecting: prevent set_ConnectionString during Open
        // Open->OpenBusy: guarantee internal connection is returned to correct pool
        // Closed->ClosedBusy: prevent Open during set_ConnectionString
        internal bool SetInnerConnectionFrom(DbConnectionInternal to, DbConnectionInternal from)
        {
            Debug.Assert(_innerConnection != null, "null InnerConnection");
            Debug.Assert(from != null, "from null InnerConnection");
            Debug.Assert(to != null, "to null InnerConnection");

            bool result = (from == Interlocked.CompareExchange<DbConnectionInternal>(ref _innerConnection, to, from));
            return result;
        }

        // OpenBusy->Closed (previously opened)
        // Connecting->Open
        /// <summary>
        /// Finalizes an evented state transition from a transitional inner state to a stable target state.
        /// </summary>
        /// <param name="to">The target inner connection state object.</param>
        /// <remarks>
        /// This path is intentionally restricted to the expected transition sources (<see cref="DbConnectionOpenBusy"/>
        /// and <see cref="DbConnectionClosedConnecting"/>). A compare-and-swap enforces that the transition commits only
        /// if no concurrent writer has already changed <see cref="_innerConnection"/>.
        /// </remarks>
        internal void SetInnerConnectionEvent(DbConnectionInternal to)
        {
            Debug.Assert(_innerConnection != null, "null InnerConnection");
            Debug.Assert(to != null, "to null InnerConnection");

            DbConnectionInternal originalInnerConnection = _innerConnection;
            if (originalInnerConnection != DbConnectionOpenBusy.SingletonInstance &&
                originalInnerConnection != DbConnectionClosedConnecting.SingletonInstance)
            {
                // Evented transitions are valid only from the two expected transitional sources.
                throw ADP.InternalConnectionError(ADP.ConnectionError.InvalidSourceStateForSetInnerConnectionEvent);
            }

            ConnectionState originalState = originalInnerConnection.State & ConnectionState.Open;
            ConnectionState currentState = to.State & ConnectionState.Open;

            if (originalInnerConnection != Interlocked.CompareExchange(ref _innerConnection, to, originalInnerConnection))
            {
                // Ensure event and close-count side effects are tied to a committed transition only.
                throw ADP.InternalConnectionError(ADP.ConnectionError.FailedToCommitSetInnerConnectionEvent);
            }

            if ((originalState != currentState) && (ConnectionState.Closed == currentState))
            {
                unchecked
                {
                    _closeCount++;
                }
            }

            if (ConnectionState.Closed == originalState && ConnectionState.Open == currentState)
            {
                OnStateChange(DbConnectionInternal.StateChangeOpen);
            }
            else if (ConnectionState.Open == originalState && ConnectionState.Closed == currentState)
            {
                OnStateChange(DbConnectionInternal.StateChangeClosed);
            }
            else
            {
                Debug.Fail("unexpected state switch");
                if (originalState != currentState)
                {
                    OnStateChange(new StateChangeEventArgs(originalState, currentState));
                }
            }
        }

        internal void ValidateConnectionForExecute(string method, SqlCommand command)
        {
            Task asyncWaitingForReconnection = _asyncWaitingForReconnection;
            if (asyncWaitingForReconnection != null)
            {
                if (!asyncWaitingForReconnection.IsCompleted)
                {
                    throw SQL.MARSUnsupportedOnConnection();
                }
                else
                {
                    Interlocked.CompareExchange(ref _asyncWaitingForReconnection, null, asyncWaitingForReconnection);
                }
            }
            if (_currentReconnectionTask != null)
            {
                Task currentReconnectionTask = _currentReconnectionTask;
                if (currentReconnectionTask != null && !currentReconnectionTask.IsCompleted)
                {
                    return; // execution will wait for this task later
                }
            }
            SqlConnectionInternal innerConnection = GetOpenTdsConnection(method);
            innerConnection.ValidateConnectionForExecute(command);
        }
    }
}
