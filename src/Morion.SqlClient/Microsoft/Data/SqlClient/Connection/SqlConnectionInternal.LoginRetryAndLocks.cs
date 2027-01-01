// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;
using IsolationLevel = System.Data.IsolationLevel;

namespace Microsoft.Data.SqlClient.Connection
{
    internal sealed partial class SqlConnectionInternal
    {
        #region Private Methods

        /// <summary>
        /// Is the given Sql error one that should prevent retrying to connect.
        /// </summary>
        // @TODO: Make static
        private bool IsDoNotRetryConnectError(SqlException exc)
        {
            bool errorNumberMatch = exc.Number is TdsEnums.LOGON_FAILED          // Actual login failed, ie bad password
                                               or TdsEnums.PASSWORD_EXPIRED      // Actual login failed, ie expired password
                                               or TdsEnums.IMPERSONATION_FAILED; // Insufficient privilege for named pipe, etc
            return errorNumberMatch || exc._doNotReconnect;
        }

        /// <summary>
        /// Returns <c>true</c> if the SQL error is transient, as per <see cref="s_transientErrors"/>.
        /// </summary>
        private bool IsTransientError(SqlException exc)
        {
            if (exc == null)
            {
                return false;
            }

            foreach (SqlError error in exc.Errors)
            {
                if (s_transientErrors.Contains(error.Number))
                {
                    // When server timeouts, connection is doomed. Reset here to allow reconnect.
                    UnDoomThisConnection();
                    return true;
                }
            }

            return false;
        }

        private void OpenLoginEnlist(
            TimeoutTimer timeout,
            SqlConnectionOptions connectionOptions,
            SqlCredential credential,
            string newPassword,
            SecureString newSecurePassword,
            bool redirectedUserInstance)
        {
            // Indicates whether we should use primary or secondary first
            bool useFailoverPartner;
            string failoverPartner;

            ServerInfo dataSource = new ServerInfo(connectionOptions);

            if (PoolGroupProviderInfo != null)
            {
                useFailoverPartner = PoolGroupProviderInfo.UseFailoverPartner;
                failoverPartner = PoolGroupProviderInfo.FailoverPartner;
            }
            else
            {
                // Only ChangePassword or SSE User Instance comes through this code path.
                useFailoverPartner = false;
                failoverPartner = ConnectionOptions.FailoverPartner;
            }

            SqlConnectionInternalSourceType sourceType = useFailoverPartner
                ? SqlConnectionInternalSourceType.Failover
                : SqlConnectionInternalSourceType.Principle;
            _timeoutErrorInternal.SetInternalSourceType(sourceType);

            bool hasFailoverPartner = !string.IsNullOrEmpty(failoverPartner);

            try
            {
                // Open the connection and Login
                _timeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.PreLoginBegin);
                if (hasFailoverPartner)
                {
                    // This is a failover scenario
                    _timeoutErrorInternal.SetFailoverScenario(true);
                    LoginWithFailover(
                        useFailoverPartner,
                        dataSource,
                        failoverPartner,
                        newPassword,
                        newSecurePassword,
                        redirectedUserInstance,
                        connectionOptions,
                        credential,
                        timeout);
                }
                else
                {
                    // This is *not* a failover scenario
                    _timeoutErrorInternal.SetFailoverScenario(false);
                    LoginNoFailover(
                        dataSource,
                        newPassword,
                        newSecurePassword,
                        redirectedUserInstance,
                        connectionOptions,
                        credential,
                        timeout);
                }

                if (!Capabilities.IsAzureSql)
                {
                    // If not a connection to Azure SQL, Readonly with FailoverPartner is not supported
                    if (ConnectionOptions.ApplicationIntent == ApplicationIntent.ReadOnly)
                    {
                        if (!string.IsNullOrEmpty(ConnectionOptions.FailoverPartner))
                        {
                            throw SQL.ROR_FailoverNotSupportedConnString();
                        }

                        if (ServerProvidedFailoverPartner != null)
                        {
                            throw SQL.ROR_FailoverNotSupportedServer(this);
                        }
                    }
                }

                _timeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.PostLogin);
            }
            catch (SqlException ex)
            {
                AttachEncryptionInfo(ex);
                LoginFailure();
                throw;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                EncryptionInfoAccumulator = null;
                LoginFailure();
                throw;
            }

            _timeoutErrorInternal.SetAllCompleteMarker();

            EncryptionInfo = EncryptionInfoAccumulator?.ToSnapshot() ?? SqlConnectionEncryptionInfo.Empty;
            EncryptionInfoAccumulator = null;

            #if DEBUG
            _parser._physicalStateObj.InvalidateDebugOnlyCopyOfSniContext();
            #endif
        }

        /// <inheritdoc/>
        internal override void ResetConnection()
        {
            // For implicit pooled connections, if connection reset behavior is specified, reset
            // the database and language properties back to default. It is important to do this on
            // activate so that the dictionary is correct before SqlConnection obtains a clone.

            Debug.Assert(!HasLocalTransactionFromAPI,
                "Upon ResetConnection SqlInternalConnectionTds has a currently ongoing local transaction.");
            Debug.Assert(!_parser._physicalStateObj.HasPendingData,
                "Upon ResetConnection SqlInternalConnectionTds has pending data.");

            if (_fResetConnection)
            {
                // Pooled connections that are tied to a transaction must have that transaction
                // preserved when resetting the connection state. Otherwise, future uses of the
                // connection from the pool will execute outside the transaction, in auto-commit
                // mode. See ShouldPreserveTransactionOnReset for the full rationale.
                bool preserveTransaction = ShouldPreserveTransactionOnReset(
                    isPooled: Pool is not null,
                    isTransactionRoot: IsTransactionRoot,
                    hasEnlistedTransaction: EnlistedTransaction is not null);
                _parser.PrepareResetConnection(preserveTransaction);

                // Reset dictionary values, since calling reset will not send us env_changes.
                CurrentDatabase = _originalDatabase;
                _currentLanguage = _originalLanguage;
                if (!preserveTransaction)
                {
                    _currentSessionData?.Reset();
                }
            }
        }

        // Issues "SET TRANSACTION ISOLATION LEVEL READ COMMITTED;" on the physical state object so
        // this user of the pooled connection observes the default session isolation level.
        internal void ResetSessionIsolationLevel(TimeoutTimer timeout)
        {
            if (IsConnectionDoomed)
            {
                return;
            }

            // Consumed unconditionally: whether the statement succeeds, is skipped, or is rejected
            // by the server, there is no point re-issuing it on every subsequent checkout of this
            // connection. On the failure paths below the connection is doomed and destroyed, so the
            // flag's value stops mattering.
            _isolationLevelDirty = false;

            // Dedicated Synapse pools reject this SET statement with error 104409. Their effective
            // isolation is controlled by the service/database configuration, not this reset.
            if (ADP.IsAzureSynapseDedicatedPoolEndpoint(ConnectionOptions.DataSource))
            {
                Debug.Fail("A dedicated Synapse connection should never require an isolation level reset.");
                return;
            }

            try
            {
                // Use the caller's remaining Open budget, including time spent in the pool.
                // Only Connect Timeout=0 intentionally permits an unlimited reset.
                long timeoutMilliseconds = 0;
                if (!timeout.IsInfinite)
                {
                    timeoutMilliseconds = timeout.MillisecondsRemaining;
                    if (timeoutMilliseconds == 0)
                    {
                        // A zero value would mean "no timeout" to the parser, so fail before sending.
                        throw ADP.IsolationLevelResetTimeout();
                    }
                }

                // A Broken or Closed parser makes the send and Run below silent no-ops, which would
                // hand out a connection whose session level was never scrubbed. Fail instead.
                ValidateConnectionForExecute(null);

                _parser.TdsExecuteSQLBatchWithMillisecondTimeout(
                        text: "SET TRANSACTION ISOLATION LEVEL READ COMMITTED;",
                        timeoutMilliseconds: timeoutMilliseconds,
                        stateObj: _parser._physicalStateObj,
                        sync: true);
                _parser.Run(RunBehavior.UntilDone, null, null, null, _parser._physicalStateObj);

                if (_parser.State is not TdsParserState.OpenLoggedIn)
                {
                    throw ADP.ClosedConnectionError();
                }
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                // We could not confirm that the session isolation level was scrubbed. This covers a
                // timeout, where an attention was sent and the batch may or may not have taken
                // effect, as well as any other catchable failure. Because the state is unknown, the
                // connection may still be carrying an elevated isolation level and is not safe to
                // hand to the caller or to return to the pool.
                //
                // Doom it and rethrow. Both pool implementations wrap ActivateConnection in a
                // try/catch that calls ReturnInternalConnection and rethrows, so the doomed
                // connection is destroyed rather than pooled and the caller's Open observes the
                // original error instead of receiving an unusable connection.
                DoomThisConnection();
                throw;
            }
        }

        /// <summary>
        /// Decides whether a connection reset must preserve the server-side transaction, i.e.
        /// whether <c>ST_RESET_CONNECTION_PRESERVE_TRANSACTION</c> should be sent instead of a
        /// plain <c>ST_RESET_CONNECTION</c>.
        /// </summary>
        /// <param name="isPooled">Whether this connection belongs to a pool.</param>
        /// <param name="isTransactionRoot">
        /// Whether this connection is the root of a delegated transaction, i.e.
        /// <see cref="IsTransactionRoot"/>.
        /// </param>
        /// <param name="hasEnlistedTransaction">
        /// Whether this connection has a non-null <see cref="DbConnectionInternal.EnlistedTransaction"/>.
        /// </param>
        /// <remarks>
        /// <para>
        /// A pooled connection can be tied to a transaction in two independent ways, and both
        /// must be preserved across a reset:
        /// </para>
        /// <list type="bullet">
        /// <item>
        /// It is the <b>root of a delegated transaction</b>: the transaction was delegated to
        /// this connection, so it lives on the server session this connection owns. Missing this
        /// case resets the server-side transaction out from under System.Transactions, which
        /// later breaks the connection while it is being recycled through the pool.
        /// See https://github.com/dotnet/SqlClient/issues/4001.
        /// </item>
        /// <item>
        /// It has <b>enlisted in a transaction</b>, so <c>EnlistedTransaction</c> is set. Missing
        /// this case causes subsequent uses of the connection to run outside the transaction, in
        /// auto-commit mode. See https://github.com/dotnet/SqlClient/issues/2970.
        /// </item>
        /// </list>
        /// <para>
        /// These two conditions overlap but neither implies the other. A freshly delegated root
        /// has both flags set, because enlistment sets <c>EnlistedTransaction</c> unconditionally.
        /// However, once the transaction is no longer <c>Active</c>,
        /// <c>DetachCurrentTransactionIfEnded</c> clears <c>EnlistedTransaction</c> while the
        /// delegated transaction can still report itself as active. That transient half-state is
        /// root-only, and it is exactly the state issue #4001 reproduces in.
        /// </para>
        /// <para>
        /// There is deliberately no server-version guard here. Before
        /// https://github.com/dotnet/SqlClient/pull/3019, a delegated root on a pre-2008 server
        /// was excluded via <c>IsNonPoolableTransactionRoot</c>, but that property also routed
        /// such connections into stasis rather than back into the pool, which is what made
        /// suppressing the preserve bit safe. #3019 removed the property, and neither pool puts a
        /// poolable root into stasis today, so a version guard would now return the connection to
        /// the general pool with its transaction silently reset. That is issue #4001 again.
        /// SQL Server 2005 is also outside the supported matrix.
        /// </para>
        /// </remarks>
        internal static bool ShouldPreserveTransactionOnReset(
            bool isPooled,
            bool isTransactionRoot,
            bool hasEnlistedTransaction)
        {
            // A connection with no pool is not recycled, so there is nothing to preserve for.
            if (!isPooled)
            {
                return false;
            }

            return isTransactionRoot || hasEnlistedTransaction;
        }

        private void ResolveExtendedServerName(ServerInfo serverInfo, bool aliasLookup, SqlConnectionOptions options)
        {
            // @TODO: Invert to save on indentation
            if (serverInfo.ExtendedServerName == null)
            {
                string host = serverInfo.UserServerName;
                string protocol = serverInfo.UserProtocol;

                if (aliasLookup)
                {
                    // We skip this for UserInstances...
                    // Perform registry lookup to see if host is an alias. It will appropriately
                    // set host and protocol, if an Alias. Check if it was already resolved, during
                    // CR reconnection _currentSessionData values will be copied from
                    // _reconnectSessionData of the previous connection.
                    if (_currentSessionData != null && !string.IsNullOrEmpty(host))
                    {
                        Tuple<string, string> hostPortPair;
                        if (_currentSessionData._resolvedAliases.TryGetValue(host, out hostPortPair))
                        {
                            host = hostPortPair.Item1;
                            protocol = hostPortPair.Item2;
                        }
                        else
                        {
                            // @TODO: What are these refs doing here?? Just return the values!
                            TdsParserStaticMethods.AliasRegistryLookup(ref host, ref protocol);
                            _currentSessionData._resolvedAliases.Add(
                                serverInfo.UserServerName,
                                new Tuple<string, string>(host, protocol));
                        }
                    }
                    else
                    {
                        TdsParserStaticMethods.AliasRegistryLookup(ref host, ref protocol);
                    }

                    // TODO: fix local host enforcement with datadirectory and failover
                    if (options.EnforceLocalHost)
                    {
                        // Verify LocalHost for |DataDirectory| usage
                        SqlConnectionOptions.VerifyLocalHostAndFixup(
                            ref host,
                            fixup: true);
                    }
                }

                serverInfo.SetDerivedNames(protocol, host);
            }
        }


        /// <summary>
        /// Tries to acquire a lock on the authentication context. If successful in acquiring the
        /// lock, gets a new token and assigns it in the out parameter. Else returns false.
        /// </summary>
        /// <param name="fedAuthInfo">Federated Authentication Info</param>
        /// <param name="dbConnectionPoolAuthenticationContext">
        /// Authentication Context cached in the connection pool.
        /// </param>
        /// <param name="fedAuthToken">
        /// Out parameter, carrying the token if we acquired a lock and got the token.
        /// </param>
        private bool TryGetFedAuthTokenLocked(
            SqlFedAuthInfo fedAuthInfo,
            DbConnectionPoolAuthenticationContext dbConnectionPoolAuthenticationContext,
            out SqlFedAuthToken fedAuthToken)
        {

            Debug.Assert(fedAuthInfo != null, "fedAuthInfo should not be null.");
            Debug.Assert(dbConnectionPoolAuthenticationContext != null,
                "dbConnectionPoolAuthenticationContext should not be null.");

            fedAuthToken = null;

            // Variable which indicates if we did indeed manage to acquire the lock on the
            // authentication context, to try update it.
            bool authenticationContextLocked = false;

            try
            {
                // Try to obtain a lock on the context. If acquired, this thread got the
                // opportunity to update. Else some other thread is already updating it, so just
                // proceed forward with the existing token in the cache.
                if (dbConnectionPoolAuthenticationContext.LockToUpdate())
                {
                    if (SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.TryGetFedAuthTokenLocked | " +
                            "Object ID {0}, " +
                            "Acquired the lock to update the authentication context. " +
                            "The expiration time is {1}. " +
                            "Current Time is {2}.",
                            ObjectID,
                            dbConnectionPoolAuthenticationContext.ExpirationTime.ToString("T"),
                            DateTime.UtcNow.ToString("T"));
                    }

                    authenticationContextLocked = true;
                }
                else
                {
                    SqlClientEventSource.Log.TryTraceEvent(
                        "SqlInternalConnectionTds.TryGetFedAuthTokenLocked | " +
                        "Object ID {0}, " +
                        "Refreshing the context is already in progress by another thread.",
                        ObjectID);
                }

                if (authenticationContextLocked)
                {
                    // Get the Federated Authentication Token.
                    fedAuthToken = GetFedAuthToken(fedAuthInfo);

                    Debug.Assert(fedAuthToken != null, "fedAuthToken should not be null.");
                }
            }
            finally
            {
                if (authenticationContextLocked)
                {
                    // Release the lock we took on the authentication context, even if we have not
                    // yet updated the cache with the new context. Login process can fail at
                    // several places after this step and so there is no guarantee that the new
                    // context will make it to the cache. So we shouldn't miss resetting the flag.
                    // With the reset, at-least another thread may have a chance to update it.
                    dbConnectionPoolAuthenticationContext.ReleaseLockToUpdate();
                }
            }

            return authenticationContextLocked;
        }

        #endregion

        /// <remarks>
        /// How to use these locks:
        /// 1. Whenever writing to the connection (except Cancellation) the _parserLock MUST be
        ///    taken.
        /// 2. _parserLock will also be taken during close (to prevent closing in the middle of a
        ///    write operation)
        /// 3. Whenever you have the _parserLock and are calling a method that would cause the
        ///    connection to close if it failed (except for any writing method), you MUST set
        ///    ThreadHasParserLockForClose to true.
        ///    a. This is to prevent the connection deadlocking with itself (since you already have
        ///       the _parserLock, and Closing the connection will attempt to re-take that lock).
        ///    b. It is safe to set ThreadHasParserLockForClose to true when writing as well, but
        ///       it is unnecessary.
        ///    c. If you have a method that takes _parserLock, it is a good idea check
        ///       ThreadHasParserLockForClose first (if you don't expect _parserLock to be taken by
        ///       something higher on the stack, then you should at least assert that it is false).
        /// 4. ThreadHasParserLockForClose is thread-specific - this means that you must set it to
        ///    false before returning a Task, and set it back to true in the continuation.
        /// 5. ThreadHasParserLockForClose should only be modified if you currently own the _parserLock
        /// 6. Reading ThreadHasParserLockForClose is thread-safe
        /// </remarks>
        // @TODO: This really should be private
        // @TODO: This is a ridiculous number of rules to use this class - it is guaranteed someone will fail these rules.
        internal sealed class SyncAsyncLock
        {
            private readonly Lock _threadLock = new();
            private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1);

            internal bool CanBeReleasedFromAnyThread
            {
                get => _semaphore.CurrentCount == 0;
            }

            /// <remarks>
            /// Necessary but not sufficient condition for thread to have lock (since semaphore may
            /// be obtained by any thread).
            /// </remarks>
            // @TODO: This is only used for debug checks. It's really dicey, too, calling it "May Have" - it should either have it or not!
            internal bool ThreadMayHaveLock
            {
                get => _threadLock.IsHeldByCurrentThread || CanBeReleasedFromAnyThread;
            }

            internal void Release()
            {
                if (_semaphore.CurrentCount == 0)
                {
                    // Semaphore methods were used for locking
                    _semaphore.Release();
                }
                else
                {
                    _threadLock.Exit();
                }
            }

            internal void Wait(bool canReleaseFromAnyThread)
            {
                _threadLock.Enter();
                if (canReleaseFromAnyThread || CanBeReleasedFromAnyThread)
                {
                    _semaphore.Wait();
                    if (canReleaseFromAnyThread)
                    {
                        _threadLock.Exit();
                    }
                    else
                    {
                        _semaphore.Release();
                    }
                }
            }

            internal void Wait(bool canReleaseFromAnyThread, int timeout, ref bool lockTaken)
            {
                lockTaken = false;
                bool hasLock = false;
                try
                {
                    hasLock = _threadLock.TryEnter(timeout);
                    if (hasLock)
                    {
                        if (canReleaseFromAnyThread || CanBeReleasedFromAnyThread)
                        {
                            if (_semaphore.Wait(timeout))
                            {
                                if (canReleaseFromAnyThread)
                                {
                                    _threadLock.Exit();
                                    hasLock = false;
                                }
                                else
                                {
                                    _semaphore.Release();
                                }
                                lockTaken = true;
                            }
                        }
                        else
                        {
                            lockTaken = true;
                        }
                    }
                }
                finally
                {
                    if (!lockTaken && hasLock)
                    {
                        _threadLock.Exit();
                    }
                }
            }
        }
    }
}
