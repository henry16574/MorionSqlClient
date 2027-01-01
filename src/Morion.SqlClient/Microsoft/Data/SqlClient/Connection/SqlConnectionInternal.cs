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
    internal sealed partial class SqlConnectionInternal : DbConnectionInternal, IDisposable
    {
        #region Constants

        /// <summary>
        /// Maximum number of times the connection should be rerouted.
        /// </summary>
        // @TODO: Can be private?
        internal const int MaxNumberOfRedirectRoute = 10;

        /// <summary>
        /// The timespan defining the amount of time the authentication context needs to be valid
        /// for at-least, to re-use the cached context, without making an attempt to refresh it. IF
        /// the context is expiring within the next 45 mins, then try to take a lock and refresh
        /// the context, if the lock is acquired.
        /// </summary>
        // @TODO: Rename to match naming conventions (s_camelCase or PascalCase)
        private static readonly TimeSpan _dbAuthenticationContextLockedRefreshTimeSpan =
            new TimeSpan(hours: 0, minutes: 45, seconds: 00);

        /// <summary>
        /// The timespan defining the minimum amount of time the authentication context needs to be
        /// valid for re-using the cached context. If the context is expiring within the next 10
        /// mins, then create a new context, irrespective of if another thread is trying to do the
        /// same.
        /// </summary>
        // @TODO: Rename to match naming conventions (s_camelCase or PascalCase)
        private static readonly TimeSpan _dbAuthenticationContextUnLockedRefreshTimeSpan =
            new TimeSpan(hours: 0, minutes: 10, seconds: 00);

        /// <summary>
        /// ID of the Azure SQL DB Transaction Manager (Non-MSDTC)
        /// </summary>
        // @TODO: Rename to a match naming conventions (s_camelCase or PascalCase)
        private static readonly Guid s_globalTransactionTMID = new("1C742CAF-6680-40EA-9C26-6B6846079764");

        private static readonly HashSet<int> s_transientErrors =
        [
            // SQL Error Code: 4060
            // Cannot open database "%.*ls" requested by the login. The login failed.
            4060,

            // SQL Error Code: 10928
            // Resource ID: %d. The %s limit for the database is %d and has been reached.
            10928,

            // SQL Error Code: 10929
            // Resource ID: %d. The %s minimum guarantee is %d, maximum limit is %d and the current
            // usage for the database is %d. However, the server is currently too busy to support
            // requests greater than %d for this database.
            10929,


            // SQL Error Code: 40197
            // You will receive this error, when the service is down due to software or hardware
            // upgrades, hardware failures, or any other failover problems. The error code (%d)
            // embedded within the message of error 40197 provides additional information about the
            // kind of failure or failover that occurred. Some examples of the error codes are
            // embedded within the message of error 40197 are 40020, 40143, 40166, and 40540.
            40197,

            // The service is currently busy. Retry the request after 10 seconds. Incident ID: %ls.
            // Code: %d.
            40501,


            // Database '%.*ls' on server '%.*ls' is not currently available. Please retry the
            // connection later. If the problem persists, contact customer support, and provide
            // them the session tracing ID of '%.*ls'.
            40613,

            // Can not connect to the SQL pool since it is paused. Please resume the SQL pool and
            // try again.
            42108,

            // The SQL pool is warming up. Please try again.
            42109

            // @TODO: From netfx: Do federation errors deserve to be here ?
            // Note: Federation errors 10053 and 10054 might also deserve inclusion in your retry logic.
            // 10053
            // 10054
        ];

        #endregion

        #region Fields

        #region Debug/Test Behavior Overrides
        #if DEBUG
        /// <summary>
        /// This is a test hook to simulate a token expiring within the next 45 minutes.
        /// </summary>
        private static bool _forceExpiryLocked = false;

        /// <summary>
        /// This is a test hook to simulate a token expiring within the next 10 minutes.
        /// </summary>
        private static bool _forceExpiryUnLocked = false;
        #endif
        #endregion

        // @TODO: Should be private and accessed via internal property
        internal readonly byte[] _accessTokenInBytes;

        // @TODO: Should be private and accessed via internal property
        // @TODO: Probably a good idea to introduce a delegate type
        internal readonly Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> _accessTokenCallback;

        /// <summary>
        /// True when the caller supplied a federated authentication access token directly, either
        /// as a literal token via <see cref="global::Microsoft.Data.SqlClient.SqlConnection.AccessToken"/> or as a token provider
        /// via <see cref="global::Microsoft.Data.SqlClient.SqlConnection.AccessTokenCallback"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Use this property wherever the only question is whether the caller supplied a token at
        /// all, and the two paths are equivalent: the prelogin FEDAUTHREQUIRED handshake, server
        /// certificate validation, and Transparent Network IP Resolution. Those all key off the
        /// authentication <em>mode</em>, so treating the two paths differently would be a bug.
        /// </para>
        /// <para>
        /// Do <b>not</b> use this property where the two paths diverge. Login feature-extension
        /// negotiation must keep testing the fields individually because they select different
        /// federated authentication library types: <c>_accessTokenCallback</c> requests
        /// <see cref="TdsEnums.FedAuthLibrary.MSAL"/>, while <c>_accessTokenInBytes</c> requests
        /// <see cref="TdsEnums.FedAuthLibrary.SecurityToken"/> and carries the token bytes.
        /// </para>
        /// </remarks>
        internal bool IsAccessTokenProvided =>
            _accessTokenInBytes != null || _accessTokenCallback != null;


        // @TODO: Should be private and accessed via internal property
        // @TODO: Rename to match naming conventions
        internal bool _cleanSQLDNSCaching = false;

        // Non-MARS 1-slot fast tracking avoids DbReferenceCollection lock, linear scan, and upfront allocation.
        private SqlCommand _activeFastCommand;
        private readonly WeakReference<SqlDataReader> _activeFastReader = new WeakReference<SqlDataReader>(null, false);
        // 0 = Empty, 1 = Transitioning, 2 = Active
        private int _fastReaderState;

        internal Guid _clientConnectionId = Guid.Empty;

        /// <remarks>
        /// Internal for use from TdsParser only, other should use CurrentSessionData property that will fix database and language
        /// @TODO: No... all external usages should be via property.
        /// </remarks>
        internal SessionData _currentSessionData;

        // @TODO: Should be private and accessed via internal property
        internal bool _sessionRecoveryAcknowledged;

        // @TODO: Should be private and accessed via internal property
        // @TODO: Could these federated auth fields be contained in a single record/struct/object?
        internal bool _fedAuthRequired;

        // @TODO: Should be private and accessed via internal property
        internal bool _federatedAuthenticationAcknowledged;

        // @TODO: Should be private and accessed via internal property
        internal bool _federatedAuthenticationInfoReceived;

        /// <remarks>
        /// Keep this distinct from _federatedAuthenticationRequested, since some fedauth library types may not need more info
        /// </remarks>
        // @TODO: Should be private and accessed via internal property
        internal bool _federatedAuthenticationInfoRequested;

        // @TODO: Should be private and accessed via internal property
        internal bool _federatedAuthenticationRequested;

        /// <summary>
        /// Flag indicating whether enhanced routing is supported by the server.
        /// </summary>
        internal bool IsEnhancedRoutingSupportEnabled => Capabilities.EnhancedRouting;

        // @TODO: This should be private
        internal readonly SyncAsyncLock _parserLock = new SyncAsyncLock();

        // @TODO: Should be private and accessed via internal property
        internal SQLDNSInfo pendingSQLDNSObject = null;

        // @TODO: Should be private and accessed via internal property
        internal readonly SspiContextProvider _sspiContextProvider;

        /// <summary>
        /// Number of async Begins minus number of async Ends.
        /// </summary>
        private int _asyncCommandCount;

        // @TODO: Rename for naming conventions (remove f prefix)
        private bool _fConnectionOpen = false;

        /// <summary>
        /// Whether a database <c>ENV_CHANGE</c> token arrived while the most recent login
        /// response was being parsed.
        /// </summary>
        /// <remarks>
        /// Diagnostic only. <see cref="CurrentDatabase"/> alone cannot distinguish a server
        /// that reported a database from one that reported none, because the value a login
        /// falls back to is the initial catalog and a server may legitimately report exactly
        /// that. Reset immediately before the login response is parsed and read only while
        /// completing that same login, so a later <c>USE</c> cannot leave it stale.
        /// </remarks>
        private bool _databaseEnvChangeReceived;

        private readonly SqlCredential _credential;

        internal string _currentLanguage;



        /// <summary>
        /// Pool this connection is associated with, if any.
        /// </summary>
        private IDbConnectionPool _dbConnectionPool;

        /// <summary>
        /// Key of the authentication context, built from information found in the FedAuthInfoToken.
        /// </summary>
        private DbConnectionPoolAuthenticationContextKey _dbConnectionPoolAuthenticationContextKey;

        // @TODO: Rename to match naming conventions
        private bool _dnsCachingBeforeRedirect = false;

        private FederatedAuthenticationFeatureExtensionData _fedAuthFeatureExtensionData;

        private SqlFedAuthToken _fedAuthToken = null;

        /// <summary>
        /// Used to lookup info for notification matching Start().
        /// </summary>
        private readonly DbConnectionPoolIdentity _identity;

        private string _instanceName = string.Empty;

        /// <summary>
        /// This is used to preserve the authentication context object if we decide to cache it for
        /// subsequent connections in the same pool. This will finally end up in
        /// _dbConnectionPool.AuthenticationContexts, but only after 1 successful login to SQL
        /// Server using this context. This variable is to persist the context after we have
        /// generated it, but before we have successfully completed the login with this new
        /// context. If this connection attempt ended up re-using the existing context and not
        /// create a new one, this will be null (since the context is not new).
        /// </summary>
        private DbConnectionPoolAuthenticationContext _newDbConnectionPoolAuthenticationContext;



        private string _originalDatabase;

        private string _originalLanguage;

        private TdsParser _parser;

        /// <remarks>
        /// Will only be null when called for ChangePassword, or creating SSE User Instance.
        /// </remarks>
        private readonly SqlConnectionPoolGroupProviderInfo _poolGroupProviderInfo;

        private SessionData _recoverySessionData;

        // @TODO: Rename to match naming conventions (remove f prefix)
        private readonly bool _fResetConnection;

        // Tracks whether a SQL Server session transaction isolation level
        // change has been issued on this connection (via SqlTransaction or
        // System.Transactions enlistment) but not yet undone. SQL Server's
        // sp_reset_connection does not reset the session isolation level, so
        // without compensation a pooled connection leaks the level to its
        // next user.
        private bool _isolationLevelDirty;

        /// <summary>
        /// Gets or sets whether a session transaction isolation level change is pending reset.
        /// Exposed for tests that must observe or seed this state.
        /// </summary>
        internal bool IsolationLevelDirty
        {
            get => _isolationLevelDirty;
            set => _isolationLevelDirty = value;
        }



        // @TODO: Rename to match naming conventions
        private bool _SQLDNSRetryEnabled = false;

        private bool _sessionRecoveryRequested;

        /// <summary>
        /// The middleware application identity of the <see cref="SqlConnection"/> that caused
        /// this physical connection to be created. Reported once, at login.
        /// </summary>
        private readonly RegisteredApplication _registeredApplication;

        private int _threadIdOwningParserLock = -1;

        // @TODO: Rename to indicate this has to do with routing
        private readonly TimeoutTimer _timeout;

        private readonly SqlConnectionTimeoutErrorInternal _timeoutErrorInternal;

        #endregion

        #region Constructors

        /// <remarks>
        /// - Although the new password is generally not used it must be passed to the ctor. The
        ///   new Login7 packet will always write out the new password (or a length of zero and no
        ///   bytes if not present).
        /// </remarks>
        // @TODO: We really really need simplify what we pass into this. All these optional parameters need to go!
        internal SqlConnectionInternal(
            DbConnectionPoolIdentity identity,
            SqlConnectionOptions connectionOptions,
            TimeoutTimer timeout,
            SqlCredential credential,
            DbConnectionPoolGroupProviderInfo providerInfo,
            string newPassword,
            SecureString newSecurePassword,
            bool redirectedUserInstance,
            SessionData reconnectSessionData = null,
            bool applyTransientFaultHandling = false,
            string accessToken = null,
            IDbConnectionPool pool = null,
            Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> accessTokenCallback = null,
            SspiContextProvider sspiContextProvider = null,
            RegisteredApplication registeredApplication = RegisteredApplication.Unknown)
            : base()
        {
            Debug.Assert(connectionOptions is not null, "null connectionOptions");

            ConnectionOptions = connectionOptions;
            MultiSubnetFailover = connectionOptions.MultiSubnetFailover;
            _registeredApplication = registeredApplication;

            #if DEBUG
            if (reconnectSessionData != null)
            {
                reconnectSessionData._debugReconnectDataApplied = true;
            }
            #endif

            Debug.Assert(reconnectSessionData == null || connectionOptions.ConnectRetryCount > 0,
                "Reconnect data supplied with CR turned off");

            _dbConnectionPool = pool;

            if (connectionOptions.ConnectRetryCount > 0)
            {
                _recoverySessionData = reconnectSessionData;
                if (reconnectSessionData == null)
                {
                    _currentSessionData = new SessionData();
                }
                else
                {
                    _currentSessionData = new SessionData(_recoverySessionData);
                    _originalDatabase = _recoverySessionData._initialDatabase;
                    _originalLanguage = _recoverySessionData._initialLanguage;
                }
            }

            if (accessToken != null)
            {
                _accessTokenInBytes = Encoding.Unicode.GetBytes(accessToken);
            }

            _accessTokenCallback = accessTokenCallback;
            _sspiContextProvider = sspiContextProvider;

            _identity = identity;

            Debug.Assert(newSecurePassword != null || newPassword != null,
                "cannot have both new secure change password and string based change password to be null");
            Debug.Assert(credential == null || (string.IsNullOrEmpty(connectionOptions.UserID) &&
                                                string.IsNullOrEmpty(connectionOptions.Password)),
                "cannot mix the new secure password system and the connection string based password");

            Debug.Assert(credential == null || !connectionOptions.IntegratedSecurity,
                "Cannot use SqlCredential and Integrated Security");

            _poolGroupProviderInfo = (SqlConnectionPoolGroupProviderInfo)providerInfo;
            _fResetConnection = connectionOptions.ConnectionReset;
            if (_fResetConnection && _recoverySessionData == null)
            {
                _originalDatabase = connectionOptions.InitialCatalog;
                _originalLanguage = connectionOptions.CurrentLanguage;
            }

            _timeoutErrorInternal = new SqlConnectionTimeoutErrorInternal();
            _credential = credential;

            _parserLock.Wait(canReleaseFromAnyThread: false);

            // In case of error, let ourselves know that we already own the parser lock
            ThreadHasParserLockForClose = true;

            try
            {
                // If we want to consider pool operations against the overall connect timeout,
                // use the provided timeout. Otherwise, start a fresh timeout to receive the full
                // connect timeout.
                _timeout = ResolveLoginTimeout(timeout, connectionOptions.ConnectTimeout);

                // If transient fault handling is enabled then we can retry the login up to the
                // ConnectRetryCount.
                int connectionEstablishCount = applyTransientFaultHandling
                    ? connectionOptions.ConnectRetryCount + 1
                    : 1;

                // Max value of transientRetryInterval is 60*1000 ms. The max value allowed for
                // ConnectRetryInterval is 60
                int transientRetryIntervalInMilliSeconds = connectionOptions.ConnectRetryInterval * 1000;
                for (int i = 0; i < connectionEstablishCount; i++)
                {
                    try
                    {
                        OpenLoginEnlist(
                            _timeout,
                            connectionOptions,
                            credential,
                            newPassword,
                            newSecurePassword,
                            redirectedUserInstance);
                        break;
                    }
                    catch (SqlException sqlex)
                        when (
                            connectionEstablishCount != i + 1
                            && applyTransientFaultHandling
                            && !_timeout.IsExpired
                            && _timeout.MillisecondsRemaining >= transientRetryIntervalInMilliSeconds
                            && IsTransientError(sqlex))
                    {
                        Thread.Sleep(transientRetryIntervalInMilliSeconds);
                    }
                }
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            finally
            {
                ThreadHasParserLockForClose = false;
                _parserLock.Release();
            }

            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                "SqlInternalConnectionTds.ctor | ADV | " +
                "Object ID {0}, " +
                "constructed new TDS internal connection",
                ObjectID);
        }

        #endregion

        #region Properties

        // @TODO: Make internal
        public override string ServerVersion =>
            Capabilities.ServerVersion;

        public override ConnectionCapabilities Capabilities =>
            _parser.Capabilities;

        /// <summary>
        /// Gets the collection of async call contexts that belong to this connection.
        /// </summary>
        internal CachedContexts CachedContexts { get; private set; } = new CachedContexts();

        // @TODO: Make auto-property
        internal Guid ClientConnectionId
        {
            get => _clientConnectionId;
        }

        /// <summary>
        /// A reference to the SqlConnection that owns this internal connection.
        /// </summary>
        internal SqlConnection Connection => (SqlConnection)Owner;

        /// <summary>
        /// The connection options to be used for this connection.
        /// </summary>
        internal SqlConnectionOptions ConnectionOptions { get; }

        /// <summary>
        /// MultiSubnetFailover in effect for this connection. A default (not explicit) value is
        /// turned off when the resolved protocol is not TCP, or when the server sends a database
        /// mirroring failover partner.
        /// </summary>
        internal bool MultiSubnetFailover { get; private set; }

        // Turns off MultiSubnetFailover when it came from the default, so database mirroring
        // keeps working. Returns false when it was set explicitly.
        private bool TryDisableDefaultMultiSubnetFailover()
        {
            if (ConnectionOptions.IsMultiSubnetFailoverExplicit)
            {
                return false;
            }

            MultiSubnetFailover = false;
            return true;
        }

        // Turns off a default MultiSubnetFailover when SNI will not use TCP only, e.g. named
        // pipes, shared memory, LocalDB, or a non-TCP alias. An explicit value is kept, so SNI
        // still reports its existing error for non-TCP protocols.
        private void ApplyDefaultMultiSubnetFailoverForProtocol(ServerInfo serverInfo)
        {
            if (MultiSubnetFailover &&
                !SqlConnectionOptions.UsesTcpProtocol(serverInfo.ExtendedServerName, LocalAppContextSwitches.UseManagedNetworking))
            {
                TryDisableDefaultMultiSubnetFailover();
            }
        }

        /// <summary>
        /// The current database for this connection. Null if the connection is not open yet.
        /// </summary>
        internal string CurrentDatabase { get; private set; }

        /// <summary>
        /// The current data source for this connection.
        /// </summary>
        /// <remarks>
        /// If connection is not open yet, CurrentDataSource is null
        /// If connection is open:
        /// * for regular connections, it is set to the Data Source value from connection string
        /// * for failover connections, it is set to the FailoverPartner value from the connection string
        /// </remarks>
        internal string CurrentDataSource { get; set; }

        internal SessionData CurrentSessionData
        {
            get
            {
                if (_currentSessionData != null)
                {
                    _currentSessionData._database = CurrentDatabase;
                    _currentSessionData._language = _currentLanguage;
                }
                return _currentSessionData;
            }
        }

        /// <summary>
        /// The Transaction currently associated with this connection.
        /// </summary>
        internal SqlInternalTransaction CurrentTransaction
        {
            get => _parser.CurrentTransaction;
        }

        /// <summary>
        /// Whether this connection has a local (non-delegated) transaction.
        /// </summary>
        internal bool HasLocalTransaction
        {
            get => CurrentTransaction?.IsLocal == true;
        }

        /// <summary>
        /// Whether this connection has a local transaction started from the API (i.e.,
        /// SqlConnection.BeginTransaction) or had a TSQL transaction and later got wrapped by an
        /// API transaction.
        /// </summary>
        internal bool HasLocalTransactionFromAPI
        {
            get => CurrentTransaction?.HasParentTransaction == true;
        }

        #nullable enable
        /// <summary>
        /// Gets the mutable accumulator for the in-progress physical login attempt, or
        /// <see langword="null"/> when no login is in progress.
        /// </summary>
        internal EncryptionInfoAccumulator? EncryptionInfoAccumulator { get; private set; }
        #nullable restore

        /// <summary>
        /// Gets the immutable encryption snapshot for this physical connection.
        /// </summary>
        internal SqlConnectionEncryptionInfo EncryptionInfo { get; private set; } = SqlConnectionEncryptionInfo.Empty;

        // @TODO: Make auto-property
        internal DbConnectionPoolIdentity Identity
        {
            get => _identity;
        }

        /// <summary>
        /// Returns <c>true</c> if we are only draining environment change tokens, used by
        /// <see cref="TdsParser"/>. This is the case when the connection has been re-routed.
        /// </summary>
        internal bool IgnoreEnvChange
        {
            get => RoutingInfo != null;
        }

        // @TODO: Make auto-property
        internal string InstanceName
        {
            get => _instanceName;
        }

        /// <summary>
        /// Validates if federated authentication is used, Access Token used by this connection is
        /// active for the value of 'accessTokenExpirationBufferTime'.
        /// </summary>
        internal override bool IsAccessTokenExpired
        {
            get => _federatedAuthenticationInfoRequested &&
                   DateTime.FromFileTimeUtc(_fedAuthToken.ExpirationFileTime) < DateTime.UtcNow.AddSeconds(accessTokenExpirationBufferTime);
        }

        /// <summary>
        /// Get or set if the control ring send redirect token and feature ext ack with true for
        /// DNSCaching.
        /// </summary>
        /// @TODO: Make auto-property
        internal bool IsDNSCachingBeforeRedirectSupported
        {
            get => _dnsCachingBeforeRedirect;
            set => _dnsCachingBeforeRedirect = value;
        }

        /// <summary>
        /// Indicates whether the connection is currently enlisted in a transaction.
        /// </summary>
        internal bool IsEnlistedInTransaction { get; private set; }

        /// <summary>
        /// Whether the server is capable of supporting a Global Transaction (Non-MSDTC, Azure SQL DB Transaction)
        /// </summary>
        internal bool IsGlobalTransaction => Capabilities.GlobalTransactionsAvailable;

        /// <summary>
        /// Whether Global Transactions are enabled. Only supported by Azure SQL. False if disabled
        /// or connected to on-prem SQL Server.
        /// </summary>
        internal bool IsGlobalTransactionsEnabledForServer => Capabilities.GlobalTransactionsSupported;

        /// <summary>
        /// Whether this connection is locked for bulk copy operations.
        /// </summary>
        internal bool IsLockedForBulkCopy
        {
            get
            {
                // The parser is released when the connection is disposed, which can happen on another thread.
                TdsParser parser = _parser;
                return parser != null && !parser.MARSOn && parser._physicalStateObj.BcpLock;
            }
        }

        /// <summary>
        /// Get or set if SQLDNSCaching is supported by the server.
        /// </summary>
        // @TODO: Make auto-property
        internal bool IsSQLDNSCachingSupported => Capabilities.DnsCaching;

        /// <summary>
        /// Get or set if we need retrying with IP received from FeatureExtAck.
        /// </summary>
        // @TODO: Make auto-property
        internal bool IsSQLDNSRetryEnabled
        {
            get => _SQLDNSRetryEnabled;
            set => _SQLDNSRetryEnabled = value;
        }

        /// <summary>
        /// Whether this connection is the root of a delegated or promoted transaction.
        /// </summary>
        internal override bool IsTransactionRoot => false;

        internal Guid OriginalClientConnectionId { get; private set; } = Guid.Empty;

        internal int PacketSize { get; private set; }

        // @TODO: Make auto-property
        internal TdsParser Parser
        {
            get => _parser;
        }

        /// <summary>
        /// TODO: need to understand this property better
        /// </summary>
        internal SqlInternalTransaction PendingTransaction
        {
            get => _parser.PendingTransaction;
        }

        // @TODO: Make auto-property
        internal SqlConnectionPoolGroupProviderInfo PoolGroupProviderInfo
        {
            get => _poolGroupProviderInfo;
        }

        /// <summary>
        /// A token returned by the server when we promote transaction.
        /// </summary>
        internal byte[] PromotedDtcToken { get; private set; }

        internal string RoutingDestination { get; private set; }

        internal TdsEnvChangeRoutingInfo RoutingInfo { get; private set; } = null;

        internal int ServerProcessId
        {
            get => _parser._physicalStateObj._spid;
        }

        internal string ServerProvidedFailoverPartner { get; set; }

        // @TODO: Make auto-property
        internal SqlConnectionTimeoutErrorInternal TimeoutErrorInternal
        {
            get => _timeoutErrorInternal;
        }

        /// <summary>
        /// Indicates if the current thread claims to hold the parser lock.
        /// </summary>
        internal bool ThreadHasParserLockForClose
        {
            // @TODO: Replace with Environment.CurrentManagedThreadId in netcore
            get => _threadIdOwningParserLock == Thread.CurrentThread.ManagedThreadId;
            set
            {
                Debug.Assert(_parserLock.ThreadMayHaveLock,
                    "Should not modify ThreadHasParserLockForClose without taking the lock first");
                Debug.Assert(_threadIdOwningParserLock == -1 || _threadIdOwningParserLock == Thread.CurrentThread.ManagedThreadId,
                    "Another thread already claims to own the parser lock");

                if (value)
                {
                    // If setting to true, then the thread owning the lock is the current thread
                    _threadIdOwningParserLock = Thread.CurrentThread.ManagedThreadId;
                }
                else if (_threadIdOwningParserLock == Thread.CurrentThread.ManagedThreadId)
                {
                    // If setting to false and currently owns the lock, then no-one owns the lock
                    _threadIdOwningParserLock = -1;
                }
                // else This thread didn't own the parser lock and doesn't claim to own it, so do nothing
            }
        }

        // @TODO: Rename to be "IsReadyToPrepareTransaction"
        protected override bool ReadyToPrepareTransaction
        {
            // TODO: probably need to use a different method but that's a different bug
            get => FindLiveReader(null) is null; // Can't prepare with a live data reader...
        }

        /// <summary>
        /// Get boolean that specifies whether an enlisted transaction can be unbound from the
        /// connection when that transaction completes. This override always returns <c>false</c>.
        /// </summary>
        /// <remarks>
        /// The SqlInternalConnectionTds.CheckEnlistedTransactionBinding method handles implicit
        /// unbinding for disposed transactions.
        /// </remarks>
        protected override bool UnbindOnTransactionCompletion
        {
            get => false;
        }

        /// <summary>
        /// Returns buffer time allowed before access token expiry to continue using the access token.
        /// </summary>
        // @TODO: Rename to match naming convention
        private int accessTokenExpirationBufferTime
        {
            get => ConnectionOptions.ConnectTimeout == ADP.InfiniteConnectionTimeout ||
                   ConnectionOptions.ConnectTimeout >= ADP.MaxBufferAccessTokenExpiry
                ? ADP.MaxBufferAccessTokenExpiry
                : ConnectionOptions.ConnectTimeout;
        }
        #endregion
    }
}
