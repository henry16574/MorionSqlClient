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

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ServerProcessId/*' />
        [Browsable(false)]
        [ResDescription(nameof(Strings.SqlConnection_ServerProcessId))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int ServerProcessId
        {
            get
            {
                if ((State & (ConnectionState.Open | ConnectionState.Executing | ConnectionState.Fetching)) != 0)
                {
                    return GetOpenTdsConnection().ServerProcessId;
                }
                return 0;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/State/*' />
        [Browsable(false)]
        [ResDescription(nameof(Strings.DbConnection_State))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public override ConnectionState State
        {
            get
            {
                Task reconnectTask = _currentReconnectionTask;
                if (reconnectTask != null && !reconnectTask.IsCompleted)
                {
                    return ConnectionState.Open;
                }
                return InnerConnection.State;
            }
        }


        internal SqlStatistics Statistics
        {
            get => _statistics;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/WorkstationId/*' />
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.SqlConnection_WorkstationId))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string WorkstationId
        {
            get
            {
                // If not supplied by the user, the default value is the MachineName
                // Note: In Longhorn you'll be able to rename a machine without
                // rebooting.  Therefore, don't cache this machine name.

                return ConnectionOptions?.WorkstationId
                    // Getting machine name requires Environment.Permission.
                    // User must have that permission in order to retrieve this
                    ?? Environment.MachineName;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/Credential/*' />
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        [ResDescription(nameof(Strings.SqlConnection_Credential))]
        public SqlCredential Credential
        {
            get
            {
                SqlCredential result = _credential;

                // When a connection is connecting or is ever opened, make credential available only if "Persist Security Info" is set to true
                //  otherwise, return null
                if (InnerConnection.ShouldHidePassword && UserConnectionOptions != null && !UserConnectionOptions.PersistSecurityInfo)
                {
                    result = null;
                }

                return result;
            }

            set
            {
                // If a connection is connecting or is ever opened, user id/password cannot be set
                if (!InnerConnection.AllowSetConnectionString)
                {
                    throw ADP.OpenConnectionPropertySet(nameof(Credential), InnerConnection.State);
                }

                // check if the usage of credential has any conflict with the keys used in connection string
                if (value != null)
                {
                    // Check for Credential being used with Authentication=ActiveDirectoryIntegrated | ActiveDirectoryInteractive |
                    // ActiveDirectoryDeviceCodeFlow | ActiveDirectoryManagedIdentity/ActiveDirectoryMSI | ActiveDirectoryDefault. Since a different error string is used
                    // for this case in ConnectionString setter vs in Credential setter, check for this error case before calling
                    // CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential, which is common to both setters.
                    if (UsesActiveDirectoryIntegrated(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithIntegratedInvalid();
                    }
                    else if (UsesActiveDirectoryInteractive(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithInteractiveInvalid();
                    }
                    else if (UsesActiveDirectoryDeviceCodeFlow(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithDeviceFlowInvalid();
                    }
                    else if (UsesActiveDirectoryManagedIdentity(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithNonInteractiveInvalid(DbConnectionStringUtilities.ActiveDirectoryManagedIdentityString);
                    }
                    else if (UsesActiveDirectoryMSI(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithNonInteractiveInvalid(DbConnectionStringUtilities.ActiveDirectoryMSIString);
                    }
                    else if (UsesActiveDirectoryDefault(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithNonInteractiveInvalid(DbConnectionStringUtilities.ActiveDirectoryDefaultString);
                    }
                    else if (UsesActiveDirectoryWorkloadIdentity(ConnectionOptions))
                    {
                        throw SQL.SettingCredentialWithNonInteractiveInvalid(DbConnectionStringUtilities.ActiveDirectoryWorkloadIdentityString);
                    }

                    CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential(ConnectionOptions);

                    if (_accessToken != null)
                    {
                        throw ADP.InvalidMixedUsageOfCredentialAndAccessToken();
                    }
                }

                _credential = value;

                // Need to call ConnectionString_Set to do proper pool group check
                ConnectionString_Set(new ConnectionPoolKey(
                    _connectionString,
                    _credential,
                    accessToken: _accessToken,
                    accessTokenCallback: _accessTokenCallback,
                    sspiContextProvider: _sspiContextProvider));
            }
        }

        // CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential: check if the usage of credential has any conflict
        //  with the keys used in connection string
        //  If there is any conflict, it throws InvalidOperationException
        //  This is used in the setter of ConnectionString and Credential properties.
        private void CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential(SqlConnectionOptions connectionOptions)
        {
            if (UsesClearUserIdOrPassword(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfSecureAndClearCredential();
            }

            if (UsesIntegratedSecurity(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfSecureCredentialAndIntegratedSecurity();
            }
        }

        // CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessToken: check if the usage of AccessToken has any conflict
        //  with the keys used in connection string and credential
        //  If there is any conflict, it throws InvalidOperationException
        //  This is to be used setter of ConnectionString and AccessToken properties
        private void CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessToken(SqlConnectionOptions connectionOptions)
        {
            if (UsesClearUserIdOrPassword(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfAccessTokenAndUserIDPassword();
            }

            if (UsesIntegratedSecurity(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfAccessTokenAndIntegratedSecurity();
            }

            if (UsesAuthentication(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfAccessTokenAndAuthentication();
            }

            // Check if the usage of AccessToken has the conflict with credential
            if (_credential != null)
            {
#if NET
                throw ADP.InvalidMixedUsageOfCredentialAndAccessToken();
#else
                throw ADP.InvalidMixedUsageOfAccessTokenAndCredential();
#endif
            }

            if (_accessTokenCallback != null)
            {
                throw ADP.InvalidMixedUsageOfAccessTokenAndTokenCallback();
            }

            if (_sspiContextProvider != null)
            {
                throw ADP.InvalidMixedUsageOfAccessTokenProperties();
            }
        }

        // CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessTokenCallback: check if the usage of AccessTokenCallback has any conflict
        //  with the keys used in connection string and credential
        //  If there is any conflict, it throws InvalidOperationException
        //  This is to be used setter of ConnectionString and AccessTokenCallback properties
        private void CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessTokenCallback(SqlConnectionOptions connectionOptions)
        {
            if (UsesIntegratedSecurity(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfAccessTokenCallbackAndIntegratedSecurity();
            }

            if (UsesAuthentication(connectionOptions))
            {
                throw ADP.InvalidMixedUsageOfAccessTokenCallbackAndAuthentication();
            }

            if (_accessToken != null)
            {
                throw ADP.InvalidMixedUsageOfAccessTokenAndTokenCallback();
            }

            if (_sspiContextProvider != null)
            {
                throw ADP.InvalidMixedUsageOfAccessTokenProperties();
            }
        }

        // CheckAndThrowOnInvalidCombinationOfConnectionOptionAndSspiContextProvider: SSPI is an alternative to
        //  token-based authentication, so a context provider cannot be combined with AccessToken or
        //  AccessTokenCallback. If there is any conflict, it throws InvalidOperationException.
        //  This is to be used by the setter of the SspiContextProvider property.
        private void CheckAndThrowOnInvalidCombinationOfConnectionOptionAndSspiContextProvider()
        {
            if (_accessToken != null || _accessTokenCallback != null)
            {
                throw ADP.InvalidMixedUsageOfAccessTokenProperties();
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/DbProviderFactory/*' />
        protected override DbProviderFactory DbProviderFactory
        {
            get => SqlClientFactory.Instance;
        }

        //
        // PUBLIC EVENTS
        //

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/InfoMessage/*' />
        [ResCategory(nameof(Strings.DataCategory_InfoMessage))]
        [ResDescription(nameof(Strings.DbConnection_InfoMessage))]
#if NET
        public event SqlInfoMessageEventHandler InfoMessage;
#else
        public event SqlInfoMessageEventHandler InfoMessage
        {
            add
            {
                Events.AddHandler(EventInfoMessage, value);
            }
            remove
            {
                Events.RemoveHandler(EventInfoMessage, value);
            }
        }
#endif

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/FireInfoMessageEventOnUserErrors/*' />
        public bool FireInfoMessageEventOnUserErrors
        {
            get => _fireInfoMessageEventOnUserErrors;
            set => _fireInfoMessageEventOnUserErrors = value;
        }

        // Approx. number of times that the internal connection has been reconnected
        internal int ReconnectCount
        {
            get => _reconnectCount;
        }

#if NET
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/OnStateChange/*' />
        protected override void OnStateChange(StateChangeEventArgs stateChange)
        {
            if (!_suppressStateChangeForReconnection)
            {
                base.OnStateChange(stateChange);
            }
        }
#endif

        //
        // PUBLIC METHODS
        //
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/BeginTransaction2/*' />
        public new SqlTransaction BeginTransaction()
        {
            // this is just a delegate. The actual method tracks executiontime
            return BeginTransaction(IsolationLevel.Unspecified, null);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/BeginTransactionIso/*' />
        public new SqlTransaction BeginTransaction(IsolationLevel iso)
        {
            // this is just a delegate. The actual method tracks executiontime
            return BeginTransaction(iso, null);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/BeginTransactionTransactionName/*' />
        public SqlTransaction BeginTransaction(string transactionName)
        {
            // Use transaction names only on the outermost pair of nested
            // BEGIN...COMMIT or BEGIN...ROLLBACK statements.  Transaction names
            // are ignored for nested BEGIN's.  The only way to rollback a nested
            // transaction is to have a save point from a SAVE TRANSACTION call.
            return BeginTransaction(IsolationLevel.Unspecified, transactionName);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/BeginDbTransaction/*' />
        [SuppressMessage("Microsoft.Reliability", "CA2004:RemoveCallsToGCKeepAlive")]
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            using (SqlClientEventScope.Create("SqlConnection.BeginDbTransaction | API | Object Id {0}, Isolation Level {1}", ObjectID, (int)isolationLevel))
            {
                DbTransaction transaction = BeginTransaction(isolationLevel);

                // VSTFDEVDIV# 560355 - InnerConnection doesn't maintain a ref on the outer connection (this) and
                //   subsequently leaves open the possibility that the outer connection could be GC'ed before the SqlTransaction
                //   is fully hooked up (leaving a DbTransaction with a null connection property). Ensure that this is reachable
                //   until the completion of BeginTransaction with KeepAlive
                GC.KeepAlive(this);

                return transaction;
            }
        }

#if NET
        /// <summary>
        /// Begins a database transaction asynchronously without blocking a ThreadPool thread on TDS I/O.
        /// </summary>
        protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task reconnectTask = _currentReconnectionTask;
            if (reconnectTask != null && !reconnectTask.IsCompleted)
            {
                await reconnectTask.ConfigureAwait(false);
            }

            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                SqlTransaction transaction;
                bool isFirstAttempt = true;
                do
                {
                    transaction = await GetOpenTdsConnection()
                        .BeginSqlTransactionAsync(isolationLevel, transactionName: null, shouldReconnect: isFirstAttempt, cancellationToken)
                        .ConfigureAwait(false);
                    isFirstAttempt = false;
                } while (transaction.InternalTransaction.ConnectionHasBeenRestored);

                GC.KeepAlive(this);
                return transaction;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }
#endif

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/BeginTransactionIsoTransactionName/*' />
        public SqlTransaction BeginTransaction(IsolationLevel iso, string transactionName)
        {
            WaitForPendingReconnection();
            SqlStatistics statistics = null;
            using (SqlClientEventScope.Create(SqlClientEventSource.Log.TryScopeEnterEvent("SqlConnection.BeginTransaction | API | Object Id {0}, Iso {1}, Transaction Name '{2}'", ObjectID, (int)iso, transactionName)))
            {
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    SqlTransaction transaction;
                    bool isFirstAttempt = true;
                    do
                    {
                        transaction = GetOpenTdsConnection().BeginSqlTransaction(iso, transactionName, isFirstAttempt); // do not reconnect twice
                        Debug.Assert(isFirstAttempt || !transaction.InternalTransaction.ConnectionHasBeenRestored, "Restored connection on non-first attempt");
                        isFirstAttempt = false;
                    } while (transaction.InternalTransaction.ConnectionHasBeenRestored);


                    //  The GetOpenConnection line above doesn't keep a ref on the outer connection (this),
                    //  and it could be collected before the inner connection can hook it to the transaction, resulting in
                    //  a transaction with a null connection property.  Use GC.KeepAlive to ensure this doesn't happen.
                    GC.KeepAlive(this);

                    return transaction;
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ChangeDatabase/*' />
        public override void ChangeDatabase(string database)
        {
            SqlStatistics statistics = null;
            RepairInnerConnection();
            SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlConnection.ChangeDatabase | API | Correlation | Object Id {0}, Activity Id {1}, Database {2}", ObjectID, ActivityCorrelator.Current, database);

            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                InnerConnection.ChangeDatabase(database);
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ClearAllPools/*' />
        public static void ClearAllPools()
        {
            SqlConnectionFactory.Instance.ClearAllPools();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ClearPool/*' />
        public static void ClearPool(SqlConnection connection)
        {
            ADP.CheckArgumentNull(connection, nameof(connection));

            SqlConnectionOptions connectionOptions = connection.UserConnectionOptions;
            if (connectionOptions != null)
            {
                SqlConnectionFactory.Instance.ClearPool(connection);
            }
        }

        private void CloseInnerConnection()
        {
            // CloseConnection() now handles the lock

            // The SqlInternalConnectionTds is set to OpenBusy during close, once this happens the cast below will fail and
            // the command will no longer be cancelable.  It might be desirable to be able to cancel the close operation, but this is
            // outside of the scope of Whidbey RTM.  See (SqlCommand::Cancel) for other lock.
            _originalConnectionId = ClientConnectionId;
            InnerConnection.CloseConnection(this, ConnectionFactory);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/Close/*' />
        public override void Close()
        {
            using (SqlClientEventScope.Create("SqlConnection.Close | API | Object Id {0}", ObjectID))
            {
                if (SqlClientEventSource.Log.IsCorrelationEnabled())
                {
                    SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlConnection.Close | API | Correlation | Object Id {0}, Activity Id {1}, Client Connection Id {2}", ObjectID, ActivityCorrelator.Current, ClientConnectionId);
                }

                SqlStatistics statistics = null;

                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    Task reconnectTask = _currentReconnectionTask;
                    if (reconnectTask != null && !reconnectTask.IsCompleted)
                    {
                        // Only request cancellation here. ReconnectAsync still owns the
                        // CancellationTokenSource and disposes it in its finally block once it
                        // has stopped using the token; disposing it here while the reconnect
                        // task is still running could surface ObjectDisposedException.
                        try
                        {
                            _reconnectionCancellationSource?.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // ReconnectAsync's finally block disposed the source concurrently;
                            // the reconnect is already completing, so there is nothing to cancel.
                        }
                        AsyncHelper.WaitForCompletion(reconnectTask, 0, null, rethrowExceptions: false); // we do not need to deal with possible exceptions in reconnection
                        if (State != ConnectionState.Open)
                        {// if we cancelled before the connection was opened
                            OnStateChange(DbConnectionInternal.StateChangeClosed);
                        }
                    }
                    CancelOpenAndWait();
                    CloseInnerConnection();
                    GC.SuppressFinalize(this);

                    if (Statistics != null)
                    {
                        _statistics._closeTimestamp = ADP.TimerCurrent();
                    }
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        private OrmCommandCache _fallbackOrmCommandCache;

        internal OrmCommandCache GetOrmCommandCache()
        {
            if (_innerConnection is SqlConnectionInternal internalConnection)
            {
                return internalConnection.CachedContexts.OrmCommandCache;
            }
            return _fallbackOrmCommandCache ??= new OrmCommandCache();
        }

        internal OrmCommandCache GetOrmCommandCacheOrNull()
        {
            if (_innerConnection is SqlConnectionInternal internalConnection)
            {
                return internalConnection.CachedContexts.OrmCommandCache;
            }
            return _fallbackOrmCommandCache;
        }

#nullable enable
        internal static SqlCommand RentOrmCommand(
            SqlConnection connection,
            string sql,
            SqlTransaction? transaction,
            int? commandTimeout,
            CommandType? commandType)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            return connection.GetOrmCommandCache().RentCommand(connection, sql, transaction, commandTimeout, commandType);
        }

        internal static void ReturnOrmCommand(SqlConnection connection, SqlCommand command)
        {
            if (command is null)
            {
                return;
            }

            if (connection is null)
            {
                command.DetachNonPooledParametersOnDrop();
                return;
            }

            OrmCommandCache? cache = connection.GetOrmCommandCacheOrNull();
            if (cache is not null)
            {
                cache.ReturnCommand(command);
            }
            else
            {
                command.DetachNonPooledParametersOnDrop();
            }
        }
#nullable disable

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/CreateCommand/*' />
        public new SqlCommand CreateCommand()
        {
            return new SqlCommand(null, this);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/CreateDbCommand/*' />
        protected override DbCommand CreateDbCommand()
        {
            using (SqlClientEventScope.Create("<prov.DbConnectionHelper.CreateDbCommand|API> {0}", ObjectID))
            {
                DbCommand command = SqlClientFactory.Instance.CreateCommand();
                command.Connection = this;
                return command;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/Dispose/*' />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _userConnectionOptions = null;
                _poolGroup = null;
                _fallbackOrmCommandCache = null;
                Close();
            }
            DisposeMe(disposing);
            base.Dispose(disposing);
        }

        private void DisposeMe(bool disposing)
        {
            _credential = null;
            _accessToken = null;

            if (!disposing)
            {
                // For non-pooled connections we need to make sure that if the SqlConnection was not closed,
                // then we release the GCHandle on the stateObject to allow it to be GCed
                // For pooled connections, we will rely on the pool reclaiming the connection
                var innerConnection = (InnerConnection as SqlConnectionInternal);
                if ((innerConnection != null) && (!innerConnection.ConnectionOptions.Pooling))
                {
                    var parser = innerConnection.Parser;
                    if ((parser != null) && (parser._physicalStateObj != null))
                    {
                        parser._physicalStateObj.DecrementPendingCallbacks(release: false);
                    }
                }
            }
        }


        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/EnlistTransaction/*' />
        public override void EnlistTransaction(System.Transactions.Transaction transaction)
        {
            if (transaction is not null)
            {
                throw new NotSupportedException("System.Transactions enlistment is not supported in Morion.SqlClient.");
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/Open/*' />
        public override void Open() =>
            Open(SqlConnectionOverrides.None);

        private bool TryOpenWithRetry(TaskCompletionSource<DbConnectionInternal> retry, bool forceNewConnection, SqlConnectionOverrides overrides)
            => RetryLogicProvider.Execute(this, () => TryOpen(retry, forceNewConnection, overrides));

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/OpenWithOverrides/*' />
        public void Open(SqlConnectionOverrides overrides)
        {
            using (SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlConnection.Open | API | Correlation | Object Id {0}, Activity Id {1}", ObjectID, ActivityCorrelator.Current)
                : default)
            {
                if (SqlClientEventSource.Log.IsCorrelationEnabled())
                {
                    SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlConnection.Open | API | Correlation | Object Id {0}, Activity Id {1}", ObjectID, ActivityCorrelator.Current);
                }

                PrepareStatisticsForNewConnection();

                SqlStatistics statistics = null;

                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    if (!IsProviderRetriable && TryOpenImmediate(overrides))
                    {
                        return;
                    }

                    if (!(IsProviderRetriable ?
                            TryOpenWithRetry(retry: null, forceNewConnection: false, overrides: overrides) :
                            TryOpen(retry: null, forceNewConnection: false, overrides: overrides)))
                    {
                        throw ADP.InternalError(ADP.InternalErrorCode.SynchronousConnectReturnedPending);
                    }
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        internal void RegisterWaitingForReconnect(Task waitingTask)
        {
            if (ConnectionOptions.MARS)
            {
                return;
            }
            Interlocked.CompareExchange(ref _asyncWaitingForReconnection, waitingTask, null);
            if (_asyncWaitingForReconnection != waitingTask)
            { // somebody else managed to register
                throw SQL.MARSUnsupportedOnConnection();
            }
        }

        private sealed class ReconnectState(SqlConnection connection, int timeout)
        {
            internal readonly SqlConnection Connection = connection;
            internal readonly int Timeout = timeout;
        }

        private async Task ReconnectAsync(int timeout)
        {
            CancellationTokenSource cts = new CancellationTokenSource();
            try
            {
                long commandTimeoutExpiration = 0;
                if (timeout > 0)
                {
                    commandTimeoutExpiration = ADP.TimerCurrent() + ADP.TimerFromSeconds(timeout);
                }

                // Calling Close will request a cancellation on this token source, cancelling the reconnection.
                // Ideally, however, the reconnect should be directly awaited, making it impossible to have a
                // concurrent call to Close.
                // TODO: Note that we do not respect the command timeout in this context. Instead, the reconnect gets
                // a full connect timeout. Investigate if this should be changed.
                _reconnectionCancellationSource = cts;
                CancellationToken ctoken = cts.Token;
                int retryCount = _connectRetryCount; // take a snapshot: could be changed by modifying the connection string
                for (int attempt = 0; attempt < retryCount; attempt++)
                {
                    if (ctoken.IsCancellationRequested)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("SqlConnection.ReconnectAsync | Info | Original Client Connection Id {0}, reconnection cancelled.", _originalConnectionId);
                        return;
                    }
                    try
                    {
                        if (IsProviderRetriable)
                        {
                            await InternalOpenWithRetryAsync(SqlConnectionOverrides.None, forceNewConnection: true, ctoken).ConfigureAwait(false);
                        }
                        else
                        {
                            await InternalOpenAsync(SqlConnectionOverrides.None, forceNewConnection: true, ctoken).ConfigureAwait(false);
                        }

                        // On success, increment the reconnect count - we don't really care if it rolls over since it is approx.
                        _reconnectCount = unchecked(_reconnectCount + 1);
#if DEBUG
                        Debug.Assert(_recoverySessionData._debugReconnectDataApplied, "Reconnect data was not applied !");
#endif

                        SqlClientEventSource.Log.TryTraceEvent("SqlConnection.ReconnectAsync | Info | Reconnection succeeded. Client Connection Id {0} -> {1}", _originalConnectionId, ClientConnectionId);
                        return;
                    }
                    catch (SqlException e)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("SqlConnection.ReconnectAsync | Info | Original Client Connection Id {0}, reconnection attempt failed error {1}", _originalConnectionId, e.Message);
                        if (attempt == retryCount - 1)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("SqlConnection.ReconnectAsync | Info | Original Client Connection Id {0}, give up reconnection", _originalConnectionId);
                            if (e.Class >= TdsEnums.FATAL_ERROR_CLASS)
                            {
                                SqlClientEventSource.Log.TryTraceEvent("<sc.SqlConnection.ReconnectAsync|INFO> Original ClientConnectionID {0} - Fatal Error occured. Error Class: {1}", _originalConnectionId, e.Class);
                                // Error Class: 20-25, usually terminates the database connection
                                InnerConnection.CloseConnection(InnerConnection.Owner, ConnectionFactory);
                            }
                            throw SQL.CR_AllAttemptsFailed(e, _originalConnectionId);
                        }
                        if (timeout > 0 && ADP.TimerRemaining(commandTimeoutExpiration) < ADP.TimerFromSeconds(ConnectRetryInterval))
                        {
                            throw SQL.CR_NextAttemptWillExceedQueryTimeout(e, _originalConnectionId);
                        }
                    }
                    await Task.Delay(1000 * ConnectRetryInterval, ctoken).ConfigureAwait(false);
                }
            }
            finally
            {
                _reconnectionCancellationSource = null;
                cts.Dispose();
                _recoverySessionData = null;
                _suppressStateChangeForReconnection = false;
            }
            Debug.Fail("Should not reach this point");
        }
    }
}
