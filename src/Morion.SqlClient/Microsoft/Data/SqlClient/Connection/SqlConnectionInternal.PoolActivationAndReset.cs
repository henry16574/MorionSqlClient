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
        #region Protected Methods

        /// <inheritdoc/>
        protected override void Deactivate()
        {
            try
            {
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlInternalConnection.Deactivate | ADV | " +
                    "Object ID {0} deactivating, " +
                    "Client Connection Id {1}",
                    ObjectID,
                    Connection?.ClientConnectionId);

                // Close any live reader held in the non-MARS fast slot.
                while (true)
                {
                    int state = Volatile.Read(ref _fastReaderState);
                    if (state == 0)
                    {
                        break;
                    }
                    if (state == 2 && Interlocked.CompareExchange(ref _fastReaderState, 1, 2) == 2)
                    {
                        SqlDataReader fastReader = _activeFastReader.TryGetTarget(out SqlDataReader r) ? r : null;
                        _activeFastReader.SetTarget(null);
                        Volatile.Write(ref _fastReaderState, 0);
                        if (fastReader is not null && !fastReader.IsClosed)
                        {
                            fastReader.CloseReaderFromConnection();
                        }
                        break;
                    }
                    Thread.SpinWait(1);
                }

                SqlCommand fastCmd = Interlocked.Exchange(ref _activeFastCommand, null);
                fastCmd?.OnConnectionClosed();

                SqlReferenceCollection referenceCollection = (SqlReferenceCollection)ReferenceCollection;
                referenceCollection?.Deactivate();

                // When we're deactivated, the user must have called End on all the async commands,
                // or we don't know that we're in a state that we can recover from. We doom the
                // connection in this case, to prevent odd cases when we go to the wire.
                if (_asyncCommandCount != 0)
                {
                    DoomThisConnection();
                }

                // If we're deactivating with a delegated transaction, we should not be cleaning up
                // the parser just yet, that will cause our transaction to be rolled back and the
                // connection to be reset. We'll get called again once the delegated transaction is
                // completed, and we can do it all then.
                // TODO: I think this logic cares about pooling because the pool will handle deactivation of pool-associated trasaction roots?
                if (!(IsTransactionRoot && Pool == null))
                {
                    Debug.Assert(_parser != null || IsConnectionDoomed, "Deactivating a disposed connection?");
                    if (_parser != null)
                    {
                        _parser.Deactivate(IsConnectionDoomed);

                        if (!IsConnectionDoomed)
                        {
                            ResetConnection();
                        }
                    }
                }
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                // If an exception occurred, the inner connection will be marked as unusable and
                // destroyed upon returning to the pool
                DoomThisConnection();

            }
        }

        protected override bool ObtainAdditionalLocksForClose()
        {
            bool obtainParserLock = !ThreadHasParserLockForClose;

            Debug.Assert(obtainParserLock || _parserLock.ThreadMayHaveLock,
                "Thread claims to have lock, but lock is not taken");

            if (obtainParserLock)
            {
                _parserLock.Wait(canReleaseFromAnyThread: false);
                ThreadHasParserLockForClose = true;
            }

            return obtainParserLock;
        }

        protected override void ReleaseAdditionalLocksForClose(bool lockToken)
        {
            if (lockToken)
            {
                ThreadHasParserLockForClose = false;
                _parserLock.Release();
            }
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Common code path for making one attempt to establish a connection and log in to server.
        /// </summary>
        private void AttemptOneLogin(
            ServerInfo serverInfo,
            string newPassword,
            SecureString newSecurePassword,
            TimeoutTimer timeout,
            bool withFailover = false)
        {
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.SqlInternalConnectionTds.AttemptOneLogin|ADV> {0}, timeout={1}[msec], server={2}", ObjectID, timeout.MillisecondsRemaining, serverInfo.ExtendedServerName);
            RoutingInfo = null; // forget routing information

            // Each physical attempt (retry, redirect, routing, failover) starts with a clean accumulator
            // so only the terminal attempt's values are published.
            (EncryptionInfoAccumulator ??= new()).Reset();

            _parser._physicalStateObj.SniContext = SniContext.Snix_Connect;

            _parser.Connect(
                serverInfo,
                this,
                timeout,
                ConnectionOptions,
                withFailover);

            _timeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake);
            _timeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.LoginBegin);

            _parser._physicalStateObj.SniContext = SniContext.Snix_Login;
            Login(serverInfo, timeout, newPassword, newSecurePassword, ConnectionOptions.Encrypt);

            _timeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth);
            _timeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.PostLogin);

            CompleteLogin(!ConnectionOptions.Pooling);

            _timeoutErrorInternal.EndPhase(SqlConnectionTimeoutErrorPhase.PostLogin);
        }

        private void CompleteLogin(bool enlistOK) // @TODO: Rename as per guidelines
        {
            // Scope the diagnostic flag to the login response parsed by the Run below, so a
            // database ENV_CHANGE from an earlier login or a later USE cannot be mistaken
            // for one sent by this recovery.
            _databaseEnvChangeReceived = false;

            try
            {
                _parser.Run(
                    RunBehavior.UntilDone,
                    cmdHandler: null,
                    dataStream: null,
                    bulkCopyHandler: null,
                    _parser._physicalStateObj);
            }
            finally
            {
                _parser.DisposeAuthenticationProvider();
            }

            if (RoutingInfo == null)
            {
                // ROR should not affect state of connection recovery
                if (_federatedAuthenticationRequested && !_federatedAuthenticationAcknowledged)
                {
                    SqlClientEventSource.Log.TryTraceEvent(
                        "SqlInternalConnectionTds.CompleteLogin | ERR | " +
                        "Object ID {0}, " +
                        "Server did not acknowledge the federated authentication request",
                        ObjectID);
                    throw SQL.ParsingError(ParsingErrorState.FedAuthNotAcknowledged);
                }

                if (_federatedAuthenticationInfoRequested && !_federatedAuthenticationInfoReceived)
                {
                    SqlClientEventSource.Log.TryTraceEvent(
                        "SqlInternalConnectionTds.CompleteLogin | ERR | " +
                        "Object ID {0}, " +
                        "Server never sent the requested federated authentication info",
                        ObjectID);
                    throw SQL.ParsingError(ParsingErrorState.FedAuthInfoNotReceived);
                }

                if (!_sessionRecoveryAcknowledged)
                {
                    _currentSessionData = null;
                    if (_recoverySessionData != null)
                    {
                        throw SQL.CR_NoCRAckAtReconnection(this);
                    }
                }

                if (_currentSessionData != null && _recoverySessionData == null)
                {
                    _currentSessionData._initialDatabase = CurrentDatabase;
                    _currentSessionData._initialCollation = _currentSessionData._collation;
                    _currentSessionData._initialLanguage = _currentLanguage;
                }

                bool isEncrypted = (_parser.EncryptionOptions & EncryptionOptions.OPTIONS_MASK) == EncryptionOptions.ON;
                if (_recoverySessionData != null)
                {
                    if (_recoverySessionData._encrypted != isEncrypted)
                    {
                        throw SQL.CR_EncryptionChanged(this);
                    }
                }

                if (_currentSessionData != null)
                {
                    _currentSessionData._encrypted = isEncrypted;
                }

                // Diagnostic only: compare the database captured before the connection
                // dropped with the database the server reported during the recovery
                // login, and trace a mismatch. Recovery behavior is deliberately left
                // unchanged so that the mismatch can be observed without altering it.
                //
                // Compare ordinally: a case-sensitive server can host databases whose
                // names differ only by case, so a case-insensitive match would treat two
                // distinct recovery targets as equal and miss the mismatch.
                if (_recoverySessionData != null)
                {
                    string recoveredDatabase = _recoverySessionData._database
                        ?? _recoverySessionData._initialDatabase;

                    if (recoveredDatabase != null
                        && !string.Equals(CurrentDatabase, recoveredDatabase, StringComparison.Ordinal))
                    {
                        // Distinguish the two server behaviors. A server that reported the
                        // wrong database and one that reported none are different faults,
                        // and the fallback value is indistinguishable from a reported one.
                        if (_databaseEnvChangeReceived)
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.CompleteLogin | ERR | " +
                                "Object Id {0}, Database context mismatch after session recovery. " +
                                "Expected database '{1}', server reported '{2}'.",
                                ObjectID,
                                recoveredDatabase,
                                CurrentDatabase);
                        }
                        else
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.CompleteLogin | ERR | " +
                                "Object Id {0}, Database context mismatch after session recovery. " +
                                "Expected database '{1}', but the recovery response carried no " +
                                "database ENV_CHANGE and the connection fell back to '{2}'.",
                                ObjectID,
                                recoveredDatabase,
                                CurrentDatabase);
                        }
                    }
                }

                _recoverySessionData = null;
            }

            Debug.Assert(SniContext.Snix_Login == Parser._physicalStateObj.SniContext,
                $"SniContext should be Snix_Login; actual Value: {Parser._physicalStateObj.SniContext}");

            _parser._physicalStateObj.SniContext = SniContext.Snix_EnableMars;
            _parser.EnableMars();

            // Mark connection as open
            _fConnectionOpen = true;
            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                "SqlInternalConnectionTds.CompleteLogin | ADV | Post-Login Phase: Server connection obtained.");

            // Distributed transaction auto-enlistment pruned in Morion.SqlClient.

            _parser._physicalStateObj.SniContext = SniContext.Snix_Login;
        }

        private void ExecuteTransactionInternal(
            TransactionRequest transactionRequest,
            string transactionName,
            System.Data.IsolationLevel iso, // @TODO: We have three different IsolationTypes, maybe we can indicate which one is which a bit better.
            SqlInternalTransaction internalTransaction,
            bool isDelegateControlRequest)
        {
            TdsEnums.TransactionManagerRequestType requestType = TdsEnums.TransactionManagerRequestType.Begin;
            TdsEnums.TransactionManagerIsolationLevel isoLevel = TdsEnums.TransactionManagerIsolationLevel.ReadCommitted;

            switch (iso)
            {
                case System.Data.IsolationLevel.Unspecified:
                    isoLevel = TdsEnums.TransactionManagerIsolationLevel.Unspecified;
                    break;
                case System.Data.IsolationLevel.ReadCommitted:
                    isoLevel = TdsEnums.TransactionManagerIsolationLevel.ReadCommitted;
                    break;
                case System.Data.IsolationLevel.ReadUncommitted:
                    isoLevel = TdsEnums.TransactionManagerIsolationLevel.ReadUncommitted;
                    break;
                case System.Data.IsolationLevel.RepeatableRead:
                    isoLevel = TdsEnums.TransactionManagerIsolationLevel.RepeatableRead;
                    break;
                case System.Data.IsolationLevel.Serializable:
                    isoLevel = TdsEnums.TransactionManagerIsolationLevel.Serializable;
                    break;
                case System.Data.IsolationLevel.Snapshot:
                    isoLevel = TdsEnums.TransactionManagerIsolationLevel.Snapshot;
                    break;
                case System.Data.IsolationLevel.Chaos:
                    throw SQL.NotSupportedIsolationLevel(iso);
                default:
                    throw ADP.InvalidIsolationLevel(iso);
            }

            TdsParserStateObject stateObj = _parser._physicalStateObj;
            TdsParser parser = _parser;
            bool mustPutSession = false;
            bool releaseConnectionLock = false;

            Debug.Assert(!ThreadHasParserLockForClose || _parserLock.ThreadMayHaveLock,
                "Thread claims to have parser lock, but lock is not taken");

            if (!ThreadHasParserLockForClose)
            {
                _parserLock.Wait(canReleaseFromAnyThread: false);

                // In case of error, let the connection know that we already own the parser lock
                ThreadHasParserLockForClose = true;
                releaseConnectionLock = true;
            }
            try
            {
                switch (transactionRequest)
                {
                    case TransactionRequest.Begin:
                        requestType = TdsEnums.TransactionManagerRequestType.Begin;
                        break;
                    case TransactionRequest.Promote:
                        requestType = TdsEnums.TransactionManagerRequestType.Promote;
                        break;
                    case TransactionRequest.Commit:
                        requestType = TdsEnums.TransactionManagerRequestType.Commit;
                        break;
                    case TransactionRequest.IfRollback:
                        // Map IfRollback to Rollback: the server notifies us when a transaction
                        // completes after an error, so no conditional rollback is needed.
                    case TransactionRequest.Rollback:
                        requestType = TdsEnums.TransactionManagerRequestType.Rollback;
                        break;
                    case TransactionRequest.Save:
                        requestType = TdsEnums.TransactionManagerRequestType.Save;
                        break;
                    default:
                        Debug.Fail("Unknown transaction type");
                        break;
                }

                // Only enter reconnect closure path when ConnectRetryCount > 0 (avoids per-BeginTransaction closure allocation).
                if (internalTransaction != null && internalTransaction.RestoreBrokenConnection && releaseConnectionLock && ConnectionOptions.ConnectRetryCount > 0)
                {
                    if (TryReconnectForTransaction(internalTransaction, ref releaseConnectionLock))
                    {
                        return;
                    }
                }

                // Promote, Commit and Rollback requests for delegated transactions often happen
                // while there is an open result set, so we need to handle them by using a
                // different MARS session. Otherwise, we'll write on the physical state objects
                // while someone else is using it. When we don't have MARS enabled, we need to lock
                // the physical state object to synchronize its use, at least until we increment
                // the open results count. Once it's been incremented the delegated transaction
                // requests will fail, so they won't stomp on anything.

                // We need to keep this lock through the duration of the TM request so that we
                // won't hijack a different request's data stream and a different request won't
                // hijack ours, so we have a lock here on an object that the ExecTMReq will also
                // lock, but since we're on the same thread, the lock is a no-op.

                if (internalTransaction != null && internalTransaction.IsDelegated)
                {
                    if (_parser.MARSOn)
                    {
                        stateObj = _parser.GetSession(this);
                        mustPutSession = true;
                    }

                    if (internalTransaction.OpenResultsCount != 0)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.SqlInternalConnectionTds.ExecuteTransactionInternal|DATA|CATCH> {0}, Connection is marked to be doomed when closed. Transaction ended with OpenResultsCount {1} > 0, MARSOn {2}",
                                                               ObjectID,
                                                               internalTransaction.OpenResultsCount,
                                                               _parser.MARSOn);
                        throw SQL.CannotCompleteDelegatedTransactionWithOpenResults(this, _parser.MARSOn);
                    }
                }

                // _parser may be nulled out during TdsExecuteTransactionManagerRequest. Only use
                // local variable after this call.
                _parser.TdsExecuteTransactionManagerRequest(
                    buffer: null,
                    requestType,
                    transactionName,
                    isoLevel,
                    ConnectionOptions.ConnectTimeout,
                    internalTransaction,
                    stateObj,
                    isDelegateControlRequest);

                // TdsExecuteTransactionManagerRequest throws if Begin fails, so reaching this point
                // means a non-default isolation level was applied successfully.
                //
                // Dedicated Synapse pools are excluded. Note that the TM request itself does
                // succeed there even for levels the equivalent T-SQL statement rejects with 104409,
                // so the absence of an exception is not evidence that the session level actually
                // changed: those pools operate exclusively at READ UNCOMMITTED and coerce the
                // request. Marking the connection dirty would therefore schedule a reset that can
                // only fail, for a session level that never diverged in the first place.
                if (requestType == TdsEnums.TransactionManagerRequestType.Begin &&
                    isoLevel != TdsEnums.TransactionManagerIsolationLevel.Unspecified &&
                    isoLevel != TdsEnums.TransactionManagerIsolationLevel.ReadCommitted &&
                    !ADP.IsAzureSynapseDedicatedPoolEndpoint(ConnectionOptions.DataSource))
                {
                    _isolationLevelDirty = true;
                }
            }
            finally
            {
                if (mustPutSession)
                {
                    parser.PutSession(stateObj);
                }

                if (releaseConnectionLock)
                {
                    ThreadHasParserLockForClose = false;
                    _parserLock.Release();
                }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool TryReconnectForTransaction(SqlInternalTransaction internalTransaction, ref bool releaseConnectionLock)
        {
            bool released = false;
            Task reconnectTask = internalTransaction.Parent.Connection.ValidateAndReconnect(
                () =>
                {
                    ThreadHasParserLockForClose = false;
                    _parserLock.Release();
                    released = true;
                },
                ADP.InfiniteConnectionTimeout);

            if (released)
            {
                releaseConnectionLock = false;
            }

            if (reconnectTask != null)
            {
                AsyncHelper.WaitForCompletion(reconnectTask, ADP.InfiniteConnectionTimeout);
                internalTransaction.ConnectionHasBeenRestored = true;
                return true;
            }

            return false;
        }


        #nullable enable

        /// <summary>
        /// Get the Federated Authentication Token.
        /// </summary>
        /// <param name="fedAuthInfo">Information obtained from server as Federated Authentication Info.</param>
        private SqlFedAuthToken GetFedAuthToken(SqlFedAuthInfo fedAuthInfo)
        {
            // Number of milliseconds to sleep for the initial back off, if a
            // retry period is not specified by the provider.
            const int defaultRetryPeriod = 100;

            // Number of attempts we are willing to perform.
            const int maxAttempts = 2;

            // Username to use in error messages.
            string? username = null;

            SqlAuthenticationProvider? authProvider = SqlAuthenticationProvider.GetProvider(ConnectionOptions.Authentication);
            if (authProvider == null && _accessTokenCallback == null)
            {
                throw SQL.CannotFindAuthProvider(ConnectionOptions.Authentication, this);
            }

            // We will perform retries if the provider indicates an error that
            // is retryable.
            for (int attempt = 1; attempt <= maxAttempts; ++attempt)
            {
                try
                {
                    var authParamsBuilder = new SqlAuthenticationParametersBuilder(
                            authenticationMethod: ConnectionOptions.Authentication,
                            resource: fedAuthInfo.Spn,
                            authority: fedAuthInfo.StsUrl,
                            serverName: ConnectionOptions.DataSource,
                            databaseName: ConnectionOptions.InitialCatalog)
                        .WithConnectionId(_clientConnectionId)
                        .WithAuthenticationTimeout(ConnectionOptions.ConnectTimeout);
                    switch (ConnectionOptions.Authentication)
                    {
                        case SqlAuthenticationMethod.ActiveDirectoryIntegrated:
                            // In some scenarios for .NET Core, MSAL cannot detect the current user and needs it passed in
                            // for Integrated auth. Allow the user/application to pass it in to work around those scenarios.
                            if (!string.IsNullOrEmpty(ConnectionOptions.UserID))
                            {
                                username = ConnectionOptions.UserID;
                                authParamsBuilder.WithUserId(username);
                            }
                            else
                            {
                                username = TdsEnums.NTAUTHORITYANONYMOUSLOGON;
                            }

                            // We use Task.Run here to unwrap AcquireTokenAsync off any SynchronizationContext without an extra async state machine.
                            // Fixes block-over-async deadlock possibilities https://github.com/dotnet/SqlClient/issues/1209
                            _fedAuthToken = new(Task.Run(() => authProvider!.AcquireTokenAsync(authParamsBuilder)).GetAwaiter().GetResult());
                            break;
                        case SqlAuthenticationMethod.ActiveDirectoryInteractive:
                        case SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow:
                        case SqlAuthenticationMethod.ActiveDirectoryManagedIdentity:
                        case SqlAuthenticationMethod.ActiveDirectoryMSI:
                        case SqlAuthenticationMethod.ActiveDirectoryDefault:
                        case SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity:
                            authParamsBuilder.WithUserId(ConnectionOptions.UserID);
                            _fedAuthToken = new(Task.Run(() => authProvider!.AcquireTokenAsync(authParamsBuilder)).GetAwaiter().GetResult());
                            break;
                        #pragma warning disable 0618 // Type or member is obsolete
                        case SqlAuthenticationMethod.ActiveDirectoryPassword:
                        #pragma warning restore 0618 // Type or member is obsolete
                        case SqlAuthenticationMethod.ActiveDirectoryServicePrincipal:
                            if (_credential != null)
                            {
                                username = _credential.UserId;
                                authParamsBuilder.WithUserId(username).WithPassword(_credential.Password);
                                _fedAuthToken = new(Task.Run(() => authProvider!.AcquireTokenAsync(authParamsBuilder)).GetAwaiter().GetResult());
                            }
                            else
                            {
                                username = ConnectionOptions.UserID;
                                authParamsBuilder.WithUserId(username).WithPassword(ConnectionOptions.Password);
                                _fedAuthToken = new(Task.Run(() => authProvider!.AcquireTokenAsync(authParamsBuilder)).GetAwaiter().GetResult());
                            }
                            break;
                        default:
                            if (_accessTokenCallback == null)
                            {
                                throw SQL.UnsupportedAuthenticationSpecified(ConnectionOptions.Authentication);
                            }

                            if (_credential != null)
                            {
                                username = _credential.UserId;
                                authParamsBuilder.WithUserId(username).WithPassword(_credential.Password);
                            }
                            else
                            {
                                authParamsBuilder.WithUserId(ConnectionOptions.UserID);
                                authParamsBuilder.WithPassword(ConnectionOptions.Password);
                            }
                            SqlAuthenticationParameters parameters = authParamsBuilder;
                            {
                                using CancellationTokenSource cts = new();
                                // Use Connection timeout value to cancel token acquire request after certain period of time.(int)
                                if (_timeout.MillisecondsRemaining < Int32.MaxValue)
                                {
                                    cts.CancelAfter((int)_timeout.MillisecondsRemaining);
                                }
                                _fedAuthToken = new(Task.Run(() => _accessTokenCallback(parameters, cts.Token)).GetAwaiter().GetResult());
                            }
                            break;
                    }

                    Debug.Assert(_fedAuthToken.AccessToken != null, "AccessToken should not be null.");

                    // Break out of the retry loop in successful case.
                    break;
                }
                catch (SqlAuthenticationProviderException ex)
                {
                    // Is the error fatal or retryable?
                    if (!ex.ShouldRetry)
                    {
                        // It's fatal, so translate into a SqlException.
                        throw ADP.CreateSqlException(ex, ConnectionOptions, this, username);
                    }

                    // We should retry.

                    // Could we retry if we wanted to?
                    if (_timeout.IsExpired || _timeout.MillisecondsRemaining <= 0)
                    {
                        // No, so we throw.
                        SqlClientEventSource.Log.TryTraceEvent(
                            "<sc.SqlInternalConnectionTds.GetFedAuthToken error:> Attempt: {0}, FailureCode: {1}",
                            attempt,
                            ex.FailureCode);
                        throw SQL.ActiveDirectoryTokenRetrievingTimeout(Enum.GetName(typeof(SqlAuthenticationMethod), ConnectionOptions.Authentication), ex.FailureCode, ex);
                    }

                    // We use a linear backoff if the provider didn't provide
                    // a retry period.
                    int retryPeriod =
                      ex.RetryPeriod > 0
                      ? ex.RetryPeriod
                      : defaultRetryPeriod * attempt;

                    SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.SqlInternalConnectionTds.GetFedAuthToken|ADV> {0}, Attempt: {1}, sleeping {2}[Milliseconds]", ObjectID, attempt, retryPeriod);
                    SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.SqlInternalConnectionTds.GetFedAuthToken|ADV> {0}, Attempt: {1}, remaining {2}[Milliseconds]", ObjectID, attempt, _timeout.MillisecondsRemaining);

                    // Sleep for the desired period.
                    Thread.Sleep(retryPeriod);

                    // Fall through to retry...
                }
                // If the provider throws anything else, it's an API violation, which we must
                // consume to avoid breaking our API promise.
                catch (Exception ex)
                {
                    // Some exceptions should escape as-is.
                    if (! ADP.IsCatchableExceptionType(ex))
                    {
                        throw;
                    }

                    // Wrap the exception in a SqlAuthenticationProviderException to maintain our
                    // API promise.
                    throw ADP.CreateSqlException(
                        new ProviderApiViolationException(
                            message:
                                "API violation; provider threw unexpected exception " +
                                ex.GetType().FullName + ": " + ex.Message,
                            causedBy: ex),
                        ConnectionOptions,
                        this,
                        username);
                }
            }

            // Nullable context has exposed that _fedAuthToken may be null here,
            // which the existing code didn't handle.
            if (_fedAuthToken is null)
            {
                // We failed to acquire a token, so use a default one.
                //
                // TODO: The old code actually allowed the AccessToken byte
                // array to be null, and then had Debug.Assert()s to verify it
                // wasn't null.  We never test in debug, so those were never
                // firing, and we were happily using a _fedAuthToken with a null
                // AccessToken.  Now that SqlFedAuthToken doesn't allow a null
                // AccessToken, we just create an empty one instead.
                _fedAuthToken = new SqlFedAuthToken([], 0);
            }

            // Store the newly generated token in _newDbConnectionPoolAuthenticationContext, only if using pooling.
            if (_dbConnectionPool != null)
            {
                DateTime expirationTime = DateTime.FromFileTimeUtc(_fedAuthToken.ExpirationFileTime);
                _newDbConnectionPoolAuthenticationContext = new DbConnectionPoolAuthenticationContext(_fedAuthToken.AccessToken, expirationTime);
            }
            SqlClientEventSource.Log.TryTraceEvent("<sc.SqlInternalConnectionTds.GetFedAuthToken> {0}, Finished generating federated authentication token.", ObjectID);
            return _fedAuthToken;
        }

        // Thrown when an authentication provider violates the expected API contract.
        private sealed class ProviderApiViolationException : SqlAuthenticationProviderException
        {
            public ProviderApiViolationException(string message, Exception causedBy)
                : base(message, causedBy)
            {
            }
        }
        #endregion
    }
}
