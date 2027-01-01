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
#nullable enable
    internal sealed partial class SqlConnectionInternal
    {
        #region Private Methods

        #nullable disable

        private void Login(
            ServerInfo server,
            TimeoutTimer timeout,
            string newPassword,
            SecureString newSecurePassword,
            SqlConnectionEncryptOption encrypt)
        {
            // create a new login record
            SqlLogin login = new SqlLogin();

            // Gather all the settings the user set in the connection string or properties and do
            // the login
            CurrentDatabase = server.ResolvedDatabaseName;
            PacketSize = ConnectionOptions.PacketSize;
            _currentLanguage = ConnectionOptions.CurrentLanguage;

            int timeoutInSeconds = 0;

            // If a timeout tick value is specified, compute the timeout based upon the amount of
            // time left in seconds.
            if (!timeout.IsInfinite)
            {
                long t = timeout.MillisecondsRemaining / 1000;
                if (t == 0 && LocalAppContextSwitches.UseMinimumLoginTimeout)
                {
                    // Take 1 as the minimum value, since 0 is treated as an infinite timeout to
                    // allow 1 second more for login to complete, since it should take only a few
                    // milliseconds.
                    t = 1;
                }

                if (int.MaxValue > t)
                {
                    timeoutInSeconds = (int)t;
                }
            }

            // @TODO: How about we define all the easy ones in one block, then have the conditional ones below that
            login.timeout = timeoutInSeconds;
            login.userInstance = ConnectionOptions.UserInstance;
            login.hostName = ConnectionOptions.ObtainWorkstationId();
            login.userName = ConnectionOptions.UserID;
            login.password = ConnectionOptions.Password;
            login.applicationName = ConnectionOptions.ApplicationName;
            login.language = _currentLanguage;
            login.appId = _registeredApplication;

            if (!login.userInstance)
            {
                // Do not send attachdbfilename or database to SSE primary instance
                login.database = CurrentDatabase;
                login.attachDBFilename = ConnectionOptions.AttachDBFilename;
            }

            // Ensure ServerName is sent during TdsLogin to enable SQL Azure connectivity.
            // Using server.UserServerName (versus ConnectionOptions.DataSource) since TdsLogin
            // requires serverName to always be non-null.
            login.serverName = server.UserServerName;

            login.useReplication = ConnectionOptions.Replication;

            // Treat AD Integrated like Windows integrated when against a non-FedAuth endpoint
            login.useSSPI = ConnectionOptions.IntegratedSecurity || (ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated && !_fedAuthRequired);

            login.packetSize = PacketSize;
            login.newPassword = newPassword;
            login.readOnlyIntent = ConnectionOptions.ApplicationIntent == ApplicationIntent.ReadOnly;
            login.credential = _credential;

            if (newSecurePassword != null)
            {
                // @TODO: Isn't this already null?
                login.newSecurePassword = newSecurePassword;
            }

            TdsEnums.FeatureExtension requestedFeatures = TdsEnums.FeatureExtension.None;
            if (ConnectionOptions.ConnectRetryCount > 0)
            {
                requestedFeatures |= TdsEnums.FeatureExtension.SessionRecovery;
                _sessionRecoveryRequested = true;
            }

            // If the workflow being used is Active Directory Authentication and server's prelogin
            // response for FEDAUTHREQUIRED option indicates Federated Authentication is required,
            // we have to insert FedAuth Feature Extension in Login7, indicating the intent to use
            // Active Directory Authentication for SQL Server.
            // @TODO: Rewrite using a static readonly hash set of federated auth types
            #pragma warning disable 0618 // Type or member is obsolete
            if (ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryPassword
            #pragma warning restore 0618 // Type or member is obsolete
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryInteractive
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryServicePrincipal
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryManagedIdentity
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryMSI
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryDefault
                || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity
                // Since AD Integrated may be acting like Windows integrated, additionally check _fedAuthRequired
                || (ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated && _fedAuthRequired)
                || _accessTokenCallback != null)
            {
                requestedFeatures |= TdsEnums.FeatureExtension.FedAuth;
                _federatedAuthenticationInfoRequested = true;
                _fedAuthFeatureExtensionData =
                    new FederatedAuthenticationFeatureExtensionData
                    {
                        libraryType = TdsEnums.FedAuthLibrary.MSAL,
                        authentication = ConnectionOptions.Authentication,
                        fedAuthRequiredPreLoginResponse = _fedAuthRequired
                    };
            }

            if (_accessTokenInBytes != null)
            {
                requestedFeatures |= TdsEnums.FeatureExtension.FedAuth;
                _fedAuthFeatureExtensionData = new FederatedAuthenticationFeatureExtensionData
                {
                    libraryType = TdsEnums.FedAuthLibrary.SecurityToken,
                    fedAuthRequiredPreLoginResponse = _fedAuthRequired,
                    accessToken = _accessTokenInBytes
                };

                // No need any further info from the server for token based authentication. So set
                // _federatedAuthenticationRequested to true
                _federatedAuthenticationRequested = true;
            }

            // The DATACLASSIFICATION and UTF8 support features are implicitly requested
            requestedFeatures |= TdsEnums.FeatureExtension.DataClassification |
                                 TdsEnums.FeatureExtension.UTF8Support;

            // The AzureSQLSupport feature is implicitly set for ReadOnly login
            if (ConnectionOptions.ApplicationIntent == ApplicationIntent.ReadOnly)
            {
                requestedFeatures |= TdsEnums.FeatureExtension.AzureSQLSupport;
            }

            // The following features are implicitly set
            // @TODO: Request all the implicit features in one place (probably at the very top)
            requestedFeatures |= TdsEnums.FeatureExtension.SQLDNSCaching;
            requestedFeatures |= TdsEnums.FeatureExtension.JsonSupport;

            // The vector feature extension is only requested when the connection asks for a
            // version of it. Omitting the request leaves vector columns as varchar(max)
            // containing a JSON array, which is how they were presented before the type
            // was introduced.
            if (VectorTypeSupportUtilities.ToFeatureExtensionVersion(ConnectionOptions.VectorTypeSupport)
                != TdsEnums.VECTOR_VERSION_NOT_SUPPORTED)
            {
                requestedFeatures |= TdsEnums.FeatureExtension.VectorSupport;
            }

            requestedFeatures |= TdsEnums.FeatureExtension.EnhancedRoutingSupport;
            requestedFeatures |= TdsEnums.FeatureExtension.UserAgent;

            _parser.TdsLogin(login, requestedFeatures, _recoverySessionData, _fedAuthFeatureExtensionData, encrypt);
        }

        private void LoginFailure()
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlInternalConnectionTds.LoginFailure | RES | CPOOL | " +
                "Object ID {0}",
                ObjectID);

            // If the parser was allocated, and we failed, then we must have failed on either the
            // Connect or Login, either way we should call Disconnect. Disconnect can be called if
            // the connection is already closed - becomes no-op, so no issues there.
            _parser?.Disconnect();
        }

        /// <summary>
        /// Attaches the encryption values recorded by the terminal login attempt to a
        /// <see cref="SqlException"/> thrown while opening the connection, and releases the
        /// accumulator. Exceptions raised before any value was recorded are left unchanged.
        /// </summary>
        private void AttachEncryptionInfo(SqlException ex)
        {
            EncryptionInfoAccumulator accumulator = EncryptionInfoAccumulator;
            EncryptionInfoAccumulator = null;

            if (accumulator is { HasValues: true })
            {
                Debug.Assert(ex.EncryptionInfo.IsEmpty, "Encryption info is attached only once, by the failed open.");
                ex.EncryptionInfo = accumulator.ToSnapshot();
            }
        }

        /// <summary>
        /// Attaches the snapshot this physical connection published at login to a
        /// <see cref="SqlException"/> thrown while a pooled checkout resets the session isolation
        /// level during <c>Open</c>.
        /// </summary>
        private void AttachPublishedEncryptionInfo(SqlException ex)
        {
            if (!EncryptionInfo.IsEmpty)
            {
                Debug.Assert(ex.EncryptionInfo.IsEmpty, "Encryption info is attached only once, by the failed open.");
                ex.EncryptionInfo = EncryptionInfo;
            }
        }

        /// <summary>
        /// Attempt to log in to a host that does not have a failover partner.
        /// </summary>
        /// <remarks>
        /// Will repeatedly attempt to connect, but back off between each attempt so as not to clog
        /// the network. Back off period increases for first few failures: 100ms, 200ms, 400ms,
        /// 800ms, then 1000ms for subsequent attempts.
        ///
        /// The logic in this method is paralleled by the logic in LoginWithFailover. Changes to
        /// either one should be examined to see if they need to be reflected in the other.
        /// </remarks>
        // @TODO: If the code is parallel with LoginWithFailover ... surely there's a way to factor it out a bit
        private void LoginNoFailover(
            ServerInfo serverInfo,
            string newPassword,
            SecureString newSecurePassword,
            bool redirectedUserInstance,
            SqlConnectionOptions connectionOptions,
            SqlCredential credential,
            TimeoutTimer timeout)
        {
            Debug.Assert(ReferenceEquals(connectionOptions, ConnectionOptions),
                "ConnectionOptions argument and property must be the same");

            int routingAttempts = 0;

            // ServerInfo may end up pointing to new object due to routing, original object is used
            // to set CurrentDatasource
            ServerInfo originalServerInfo = serverInfo;

            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                "SqlInternalConnectionTds.LoginNoFailover | ADV | " +
                "Object ID {0}, " +
                "Host={1}",
                ObjectID,
                serverInfo.UserServerName);

            // Milliseconds to sleep (back off) between attempts.
            int sleepInterval = 100;

            ResolveExtendedServerName(serverInfo, !redirectedUserInstance, connectionOptions);
            ApplyDefaultMultiSubnetFailoverForProtocol(serverInfo);

            #if NET
            bool isParallel = MultiSubnetFailover;
            #else
            bool disableTnir = ShouldDisableTnir(
                connectionOptions,
                isAccessTokenProvided: IsAccessTokenProvided);
            TnirDisabledDuringLogin = disableTnir;
            bool isParallel = MultiSubnetFailover ||
                              (connectionOptions.TransparentNetworkIPResolution && !disableTnir);
            #endif

            long timeoutUnitInterval = 0;
            if (isParallel)
            {
                // @TODO: Can we just use an int or a timespan or something? This math is annoying.
                #if NET
                float failoverTimeoutStep = ADP.FailoverTimeoutStep;
                #else
                float failoverTimeoutStep = MultiSubnetFailover
                    ? ADP.FailoverTimeoutStep
                    : ADP.FailoverTimeoutStepForTnir;
                #endif

                // Determine unit interval
                timeoutUnitInterval = timeout.IsInfinite
                    ? checked((long)(failoverTimeoutStep * (1000L * ADP.DefaultConnectionTimeout)))
                    : checked((long)(failoverTimeoutStep * timeout.MillisecondsRemaining));
            }

            // Only three ways out of this loop:
            //  1) Successfully connected
            //  2) Parser threw exception while main timer was expired
            //  3) Parser threw logon failure-related exception
            //  4) Parser threw exception in post-initial connect code,
            //      such as pre-login handshake or during actual logon. (parser state != Closed)
            //
            //  Of these methods, only #1 exits normally. This preserves the call stack on the exception
            //  back into the parser for the error cases.
            int attemptNumber = 0;
            TimeoutTimer intervalTimer = null;
            TimeoutTimer attemptOneLoginTimeout = timeout;

            // @TODO: Break down this while true loop, consider replacing with for, since it is a fixed number of tries
            while (true)
            {

                if (isParallel)
                {
                    int multiplier = ++attemptNumber;


                    // Set timeout for this attempt, but don't exceed original timer
                    long nextTimeoutInterval = checked(timeoutUnitInterval * multiplier);


                    // StartChild propagates the parent TimeProvider, caps the
                    // requested duration at the parent's remaining time, and
                    // returns an already-expired timer when the parent has no
                    // remaining budget (no 0-means-infinite ambiguity).
                    intervalTimer = timeout.StartChild(TimeSpan.FromMilliseconds(nextTimeoutInterval));
                }

                // Re-allocate parser each time to make sure state is known.
                // If parser was created by previous attempt, dispose it to properly close the
                // socket, if created.
                _parser?.Disconnect();

                _parser = new TdsParser(ConnectionOptions.MARS, ConnectionOptions.Asynchronous);
                Debug.Assert(SniContext.Undefined == Parser._physicalStateObj.SniContext,
                    $"SniContext should be Undefined; actual Value: {Parser._physicalStateObj.SniContext}");

                try
                {
                    if (isParallel)
                    {
                        attemptOneLoginTimeout = intervalTimer;
                    }

                    #if NET
                    AttemptOneLogin(
                        serverInfo,
                        newPassword,
                        newSecurePassword,
                        attemptOneLoginTimeout);
                    #else
                    AttemptOneLogin(
                        serverInfo,
                        newPassword,
                        newSecurePassword,
                        attemptOneLoginTimeout,
                        isFirstTransparentAttempt: isFirstTransparentAttempt,
                        disableTnir: disableTnir);
                    #endif

                    if (MultiSubnetFailover && ServerProvidedFailoverPartner != null &&
                        !TryDisableDefaultMultiSubnetFailover())
                    {
                        // connection succeeded: trigger exception if server sends failover partner
                        // and MultiSubnetFailover is set explicitly
                        throw SQL.MultiSubnetFailoverWithFailoverPartner(
                            serverProvidedFailoverPartner: true,
                            internalConnection: this);
                    }

                    if (RoutingInfo != null)
                    {
                        // Check if we received enhanced routing info, but not the ack for the feature.
                        // In this case, we should ignore the routing info and connect to the current server.
                        if (!string.IsNullOrEmpty(RoutingInfo.DatabaseName) && !IsEnhancedRoutingSupportEnabled)
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.LoginNoFailover | " +
                                "Ignoring enhanced routing info because the server did not acknowledge the feature.");
                            RoutingInfo = null;
                            break;
                        }

                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.LoginNoFailover | " +
                            "Routed to {0}",
                            serverInfo.ExtendedServerName);

                        if (routingAttempts > MaxNumberOfRedirectRoute)
                        {
                            throw SQL.ROR_RecursiveRoutingNotSupported(this, MaxNumberOfRedirectRoute);
                        }

                        if (timeout.IsExpired)
                        {
                            throw SQL.ROR_TimeoutAfterRoutingInfo(this);
                        }

                        serverInfo = new ServerInfo(
                            ConnectionOptions,
                            RoutingInfo,
                            serverInfo.ResolvedServerName,
                            serverInfo.ServerSPN);
                        _timeoutErrorInternal.SetInternalSourceType(SqlConnectionInternalSourceType.RoutingDestination);
                        OriginalClientConnectionId = _clientConnectionId;
                        RoutingDestination = serverInfo.UserServerName;

                        // Restore properties that could be changed by the environment tokens
                        PacketSize = ConnectionOptions.PacketSize;
                        _currentLanguage = _originalLanguage = ConnectionOptions.CurrentLanguage;
                        CurrentDatabase = _originalDatabase = ConnectionOptions.InitialCatalog;
                        ServerProvidedFailoverPartner = null;
                        _instanceName = string.Empty;

                        routingAttempts++;

                        // Repeat the loop, but skip code reserved for failed connections (after the catch)
                        continue;
                    }
                    else
                    {
                        // Leave the while loop -- we've successfully connected
                        break;
                    }
                }
                catch (SqlException sqlex)
                {
                    // If state != closed, indicates that the parser encountered an error while
                    // processing the login response (e.g. an explicit error token). Transient
                    // network errors that impact connectivity will result in parser state being
                    // closed.
                    if (_parser?.State is not TdsParserState.Closed ||
                        IsDoNotRetryConnectError(sqlex) ||
                        timeout.IsExpired)
                    {
                        // No more time to try again
                        // Caller will call LoginFailure()
                        throw;
                    }

                    // Check sleep interval to make sure we won't exceed the timeout. Do this in
                    // the catch block so we can re-throw the current exception.
                    if (timeout.MillisecondsRemaining <= sleepInterval)
                    {
                        throw;
                    }
                }

                // We only get here when we failed to connect, but are going to re-try

                // Switch to failover logic if the server provided a partner
                if (ServerProvidedFailoverPartner != null)
                {
                    if (MultiSubnetFailover && !TryDisableDefaultMultiSubnetFailover())
                    {
                        // connection failed: do not allow failover to server-provided failover partner if MultiSubnetFailover is set
                        throw SQL.MultiSubnetFailoverWithFailoverPartner(serverProvidedFailoverPartner: true, internalConnection: this);
                    }
                    Debug.Assert(ConnectionOptions.ApplicationIntent != ApplicationIntent.ReadOnly, "FAILOVER+AppIntent=RO: Should already fail (at LOGSHIPNODE in OnEnvChange)");

                    _timeoutErrorInternal.ResetAndRestartPhase();
                    _timeoutErrorInternal.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.PreLoginBegin);
                    _timeoutErrorInternal.SetInternalSourceType(SqlConnectionInternalSourceType.Failover);

                    // This is a failover scenario
                    _timeoutErrorInternal.SetFailoverScenario(true);

                    // Start by using failover partner, since we already failed to connect to the primary
                    LoginWithFailover(
                        useFailoverHost: true,
                        serverInfo,
                        ServerProvidedFailoverPartner,
                        newPassword,
                        newSecurePassword,
                        redirectedUserInstance,
                        connectionOptions,
                        credential,
                        timeout);

                    // LoginWithFailover successfully connected and handled entire connection setup
                    return;
                }

                // Sleep for a bit to prevent clogging the network with requests, then update sleep
                // interval for next iteration (max 1 second interval)
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlInternalConnectionTds.LoginNoFailover | ADV " +
                    "Object ID {0}, " +
                    "Sleeping {1}ms",
                    ObjectID,
                    sleepInterval);

                Thread.Sleep(sleepInterval);

                sleepInterval = sleepInterval < 500
                    ? sleepInterval * 2
                    : 1000;
            }

            if (PoolGroupProviderInfo != null)
            {
                // We must wait for CompleteLogin to finish for to have the env change from the
                // server to know its designated failover partner; save this information in
                // ServerProvidedFailoverPartner.

                // When ignoring server provided failover partner, we must pass in the original
                // failover partner from the connection string. Otherwise, the pool group's
                // failover partner designation will be updated to point to the server provided
                // value.
                string actualFailoverPartner = LocalAppContextSwitches.IgnoreServerProvidedFailoverPartner
                    ? string.Empty
                    : ServerProvidedFailoverPartner;

                PoolGroupProviderInfo.FailoverCheck(false, connectionOptions, actualFailoverPartner);
            }
            CurrentDataSource = originalServerInfo.UserServerName;
        }

        /// <summary>
        /// Attempt to log in to a host that has a failover partner.
        /// </summary>
        /// <remarks>
        /// Connection and timeout sequence is:
        /// - First target, timeout = interval * 1
        /// - second target, timeout = interval * 1
        /// - sleep for 100ms
        /// - First target, timeout = interval * 2
        /// - Second target, timeout = interval * 2
        /// - sleep for 200ms
        /// - First Target, timeout = interval * 3
        /// - etc.
        ///
        /// The logic in this method is paralleled by the logic in LoginNoFailover. Changes to
        /// either one should be examined to see if they need to be reflected in the other.
        /// </remarks>
        // @TODO: If it's so similar, then why don't we factor out some common code from it?
        private void LoginWithFailover(
            bool useFailoverHost,
            ServerInfo primaryServerInfo,
            string failoverHost,
            string newPassword,
            SecureString newSecurePassword,
            bool redirectedUserInstance,
            SqlConnectionOptions connectionOptions,
            SqlCredential credential, // @TODO: This isn't used anywhere
            TimeoutTimer timeout)
        {
            // A pool group can also cache a partner learned from an earlier connection.
            TryDisableDefaultMultiSubnetFailover();
            Debug.Assert(!MultiSubnetFailover,
                "MultiSubnetFailover should not be set if failover partner is used");

            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                "SqlInternalConnectionTds.LoginWithFailover | ADV | " +
                "Object ID {0}, " +
                "useFailover={1}, " +
                "primary={2}, " +
                "failover={3}",
                ObjectID,
                useFailoverHost,
                primaryServerInfo.UserServerName,
                failoverHost);


            ServerInfo failoverServerInfo = new ServerInfo(
                connectionOptions,
                failoverHost,
                connectionOptions.FailoverPartnerSPN);

            ResolveExtendedServerName(primaryServerInfo, !redirectedUserInstance, connectionOptions);
            if (ServerProvidedFailoverPartner == null)
            {
                ResolveExtendedServerName(
                    failoverServerInfo,
                    aliasLookup: !redirectedUserInstance && failoverHost != primaryServerInfo.UserServerName,
                    connectionOptions);
            }

            // Milliseconds to sleep (back off) between attempts.
            // @TODO: Rename to include units (or use TimeSpan!)
            int sleepInterval = 100;

            // Determine unit interval
            // @TODO: Use ints or timespans or something that doesn't requires floating point math
            long timeoutUnitInterval = timeout.IsInfinite
                ? checked((long)(ADP.FailoverTimeoutStep * ADP.TimerFromSeconds(ADP.DefaultConnectionTimeout)))
                : checked((long)(ADP.FailoverTimeoutStep * timeout.MillisecondsRemaining));

            // Initialize loop variables
            // Have we demanded for partner information yet (as necessary)?
            bool failoverDemandDone = false;
            int attemptNumber = 0;

            // Only three ways out of this loop:
            //  1) Successfully connected
            //  2) Parser threw exception while main timer was expired
            //  3) Parser threw logon failure-related exception (LOGON_FAILED, PASSWORD_EXPIRED, etc)
            //
            //  Of these methods, only #1 exits normally. This preserves the call stack on the exception
            //  back into the parser for the error cases.
            while (true)
            {
                // Set timeout for this attempt, but don't exceed original timer
                long nextTimeoutInterval = checked(timeoutUnitInterval * ((attemptNumber / 2) + 1));

                // StartChild propagates the parent TimeProvider, caps the
                // requested duration at the parent's remaining time, and
                // returns an already-expired timer when the parent has no
                // remaining budget (no 0-means-infinite ambiguity).
                TimeoutTimer intervalTimer = timeout.StartChild(TimeSpan.FromMilliseconds(nextTimeoutInterval));

                // Re-allocate parser each time to make sure state is known. If parser was created
                // by previous attempt, dispose it to properly close the socket, if created.
                _parser?.Disconnect();
                _parser = new TdsParser(ConnectionOptions.MARS, ConnectionOptions.Asynchronous);

                Debug.Assert(SniContext.Undefined == Parser._physicalStateObj.SniContext,
                    $"SniContext should be Undefined; actual Value: {Parser._physicalStateObj.SniContext}");

                ServerInfo currentServerInfo;
                if (useFailoverHost)
                {
                    if (!failoverDemandDone)
                    {

                        failoverDemandDone = true;
                    }

                    // Primary server may give us a different failover partner than the connection
                    // string indicates. Update it only if we are respecting server-provided
                    // failover partner values.
                    if (ServerProvidedFailoverPartner != null && failoverServerInfo.ResolvedServerName != ServerProvidedFailoverPartner)
                    {
                        if (LocalAppContextSwitches.IgnoreServerProvidedFailoverPartner)
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.LoginWithFailover | ADV | " +
                                "Object ID {0}, " +
                                "Ignoring server provided failover partner '{1}' " +
                                "due to IgnoreServerProvidedFailoverPartner AppContext switch.",
                                ObjectID,
                                ServerProvidedFailoverPartner);
                        }
                        else
                        {
                            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                "SqlInternalConnectionTds.LoginWithFailover | ADV | " +
                                "Object ID {0}, " +
                                "new failover partner={1}",
                                ObjectID,
                                ServerProvidedFailoverPartner);

                            #if NET
                            failoverServerInfo.SetDerivedNames(string.Empty, ServerProvidedFailoverPartner);
                            #else
                            failoverServerInfo.SetDerivedNames(protocol, ServerProvidedFailoverPartner);
                            #endif
                        }
                    }

                    currentServerInfo = failoverServerInfo;
                    _timeoutErrorInternal.SetInternalSourceType(SqlConnectionInternalSourceType.Failover);
                }
                else
                {
                    currentServerInfo = primaryServerInfo;
                    _timeoutErrorInternal.SetInternalSourceType(SqlConnectionInternalSourceType.Principle);
                }

                try
                {
                    // Attempt login. Use timerInterval for attempt timeout unless infinite timeout
                    // was requested.
                    AttemptOneLogin(
                        currentServerInfo,
                        newPassword,
                        newSecurePassword,
                        intervalTimer,
                        withFailover: true);

                    int routingAttempts = 0;
                    while (RoutingInfo != null)
                    {
                        // Check if we received enhanced routing info, but not the ack for the feature.
                        // In this case, we should ignore the routing info and connect to the current server.
                        if (!string.IsNullOrEmpty(RoutingInfo.DatabaseName) && !IsEnhancedRoutingSupportEnabled)
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.LoginWithFailover | " +
                                "Ignoring enhanced routing info because the server did not acknowledge the feature.");
                            RoutingInfo = null;
                            continue;
                        }

                        if (routingAttempts > MaxNumberOfRedirectRoute)
                        {
                            throw SQL.ROR_RecursiveRoutingNotSupported(this, MaxNumberOfRedirectRoute);
                        }
                        routingAttempts++;

                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.LoginWithFailover | " +
                            "Routed to {0}",
                            RoutingInfo.ServerName);

                        _parser?.Disconnect();
                        _parser = new TdsParser(ConnectionOptions.MARS, connectionOptions.Asynchronous);

                        Debug.Assert(SniContext.Undefined == Parser._physicalStateObj.SniContext,
                            $"SniContext should be Undefined; actual Value: {Parser._physicalStateObj.SniContext}");

                        currentServerInfo = new ServerInfo(
                            ConnectionOptions,
                            RoutingInfo,
                            currentServerInfo.ResolvedServerName,
                            currentServerInfo.ServerSPN);
                        _timeoutErrorInternal.SetInternalSourceType(SqlConnectionInternalSourceType.RoutingDestination);
                        OriginalClientConnectionId = _clientConnectionId;
                        RoutingDestination = currentServerInfo.UserServerName;

                        // Restore properties that could be changed by the environment tokens
                        PacketSize = connectionOptions.PacketSize;
                        _currentLanguage = _originalLanguage = ConnectionOptions.CurrentLanguage;
                        CurrentDatabase = _originalDatabase = connectionOptions.InitialCatalog;
                        ServerProvidedFailoverPartner = null;
                        _instanceName = string.Empty;

                        AttemptOneLogin(
                            currentServerInfo,
                            newPassword,
                            newSecurePassword,
                            intervalTimer,
                            withFailover: true);
                    }

                    // Leave the while loop -- we've successfully connected
                    break;
                }
                catch (SqlException sqlex)
                {
                    bool isLoginPhaseSqlError = _parser?.State is not TdsParserState.Closed;

                    // If state != closed, indicates that the parser encountered an error while
                    // processing the login response (e.g. an explicit error token). Transient
                    // network errors that impact connectivity will result in parser state being
                    // closed. Only network-level errors should trigger failover alternation;
                    // login-phase errors (like transient errors) should be thrown so they can
                    // be handled by the outer ConnectRetryCount loop.
                    if ((isLoginPhaseSqlError && !LocalAppContextSwitches.UseLegacyFailoverAlternationOnLoginSqlErrors) ||
                        IsDoNotRetryConnectError(sqlex) ||
                        timeout.IsExpired)
                    {
                        // No more time to try again.
                        // Caller will call LoginFailure()
                        throw;
                    }

                    // TODO: It doesn't make sense to connect to an azure sql server instance with a failover partner
                    // specified. Azure SQL Server does not support failover partners. Other availability technologies
                    // like Failover Groups should be used instead.
                    if (!ADP.IsAzureSqlServerEndpoint(connectionOptions.DataSource) && IsConnectionDoomed)
                    {
                        throw;
                    }

                    if (attemptNumber % 2 == 1)
                    {
                        // Check sleep interval to make sure we won't exceed the original timeout.
                        // Do this in the catch block so we can re-throw the current exception
                        if (timeout.MillisecondsRemaining <= sleepInterval)
                        {
                            throw;
                        }
                    }
                }

                // We only get here when we failed to connect, but are going to re-try

                // After trying to connect to both servers fails, sleep for a bit to prevent
                // clogging the network with requests, then update sleep interval for next
                // iteration (max 1 second interval).
                if (attemptNumber % 2 == 1)
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.LoginWithFailover | ADV | " +
                        "Object ID {0}, " +
                        "sleeping {1}ms",
                        ObjectID,
                        sleepInterval);

                    Thread.Sleep(sleepInterval);

                    sleepInterval = sleepInterval < 500
                        ? sleepInterval * 2
                        : 1000;
                }

                // Update attempt number and target host
                attemptNumber++;
                useFailoverHost = !useFailoverHost;
            }

            // If we get here, connection/login succeeded!  Just a few more checks & record-keeping
            // if connected to failover host, but said host doesn't have DbMirroring set up, throw an error
            if (useFailoverHost && ServerProvidedFailoverPartner == null)
            {
                throw SQL.InvalidPartnerConfiguration(failoverHost, CurrentDatabase);
            }

            if (PoolGroupProviderInfo != null)
            {
                // We must wait for CompleteLogin to finish for to have the env change from the
                // server to know its designated failover partner.

                // When ignoring server provided failover partner, we must pass in the original
                // failover partner from the connection string. Otherwise, the pool group's
                // failover partner designation will be updated to point to the server provided
                // value.
                string actualFailoverPartner = LocalAppContextSwitches.IgnoreServerProvidedFailoverPartner
                    ? failoverHost
                    : ServerProvidedFailoverPartner;

                PoolGroupProviderInfo.FailoverCheck(useFailoverHost, connectionOptions, actualFailoverPartner);
            }

            CurrentDataSource = useFailoverHost
                ? failoverHost
                : primaryServerInfo.UserServerName;
        }
        #endregion
    }
}
