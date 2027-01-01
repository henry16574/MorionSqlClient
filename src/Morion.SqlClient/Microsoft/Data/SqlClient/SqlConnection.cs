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
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/SqlConnection/*' />
    [DefaultEvent("InfoMessage")]
    [DesignerCategory("")]
    public sealed partial class SqlConnection : DbConnection, ICloneable
    {
        private static readonly SqlConnectionFactory s_connectionFactory = SqlConnectionFactory.Instance;
        private static int _objectTypeCount; // EventSource Counter

        private SqlConnectionOptions _userConnectionOptions;
        private DbConnectionPoolGroup _poolGroup;
        private DbConnectionInternal _innerConnection;
        private int _closeCount;

        internal readonly int ObjectID = Interlocked.Increment(ref _objectTypeCount);

        private bool _AsyncCommandInProgress;

        // SQLStatistics support
        internal SqlStatistics _statistics;
        private bool _collectstats;

        private bool _fireInfoMessageEventOnUserErrors; // False by default

        // root task associated with current async open invocation
        private TaskCompletionSource<DbConnectionInternal> _currentOpenCompletion;
        private Task _currentOpenTask;

        private SqlCredential _credential;
        private string _connectionString;
        private int _connectRetryCount;
        private string _accessToken; // Access Token to be used for token based authentication

        // connection resiliency
        private Lock _reconnectLock;
        internal Task _currentReconnectionTask;
        private Task _asyncWaitingForReconnection; // current async task waiting for reconnection in non-MARS connections
        private Guid _originalConnectionId = Guid.Empty;
        private CancellationTokenSource _reconnectionCancellationSource;
        internal SessionData _recoverySessionData;
        internal bool _suppressStateChangeForReconnection;
        private int _reconnectCount;

        // Retry Logic
        private SqlRetryLogicBaseProvider _retryLogicProvider;

        // Transient Fault handling flag. This is needed to convey to the downstream mechanism of connection establishment, if Transient Fault handling should be used or not
        // The downstream handling of Connection open is the same for idle connection resiliency. Currently we want to apply transient fault handling only to the connections opened
        // using SqlConnection.Open() method.
        internal bool _applyTransientFaultHandling = false;

        private Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> _accessTokenCallback;

        private SspiContextProvider _sspiContextProvider;

        private static readonly Action<object> s_openAsyncCancel = OpenAsyncCancel;

        private bool IsProviderRetriable => SqlConfigurableRetryFactory.IsRetriable(RetryLogicProvider);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/RetryLogicProvider/*' />
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public SqlRetryLogicBaseProvider RetryLogicProvider
        {
            get
            {
                if (_retryLogicProvider == null)
                {
                    _retryLogicProvider = SqlConfigurableRetryFactory.NoneRetryProvider;
                }
                return _retryLogicProvider;
            }
            set
            {
                _retryLogicProvider = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ctor2/*' />
        public SqlConnection() : base()
        {
            GC.SuppressFinalize(this);
            _innerConnection = DbConnectionClosedNeverOpened.SingletonInstance;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ctorConnectionString/*' />
        public SqlConnection(string connectionString) : this()
        {
            ConnectionString = connectionString;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ctorConnectionStringCredential/*' />
        public SqlConnection(string connectionString, SqlCredential credential) : this()
        {
            ConnectionString = connectionString; // setting connection string first so that ConnectionOption is available
            if (credential != null)
            {
                // The following checks are necessary as setting Credential property will call CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential
                //  CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential it will throw InvalidOperationException rather than ArgumentException
                //  Need to call setter on Credential property rather than setting _credential directly as pool groups need to be checked
                if (UsesClearUserIdOrPassword(ConnectionOptions))
                {
                    throw ADP.InvalidMixedArgumentOfSecureAndClearCredential();
                }

                if (UsesIntegratedSecurity(ConnectionOptions))
                {
                    throw ADP.InvalidMixedArgumentOfSecureCredentialAndIntegratedSecurity();
                }
                else if (UsesActiveDirectoryIntegrated(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithIntegratedArgument();
                }
                else if (UsesActiveDirectoryInteractive(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithInteractiveArgument();
                }
                else if (UsesActiveDirectoryDeviceCodeFlow(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithDeviceFlowArgument();
                }
                else if (UsesActiveDirectoryManagedIdentity(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithNonInteractiveArgument(DbConnectionStringUtilities.ActiveDirectoryManagedIdentityString);
                }
                else if (UsesActiveDirectoryMSI(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithNonInteractiveArgument(DbConnectionStringUtilities.ActiveDirectoryMSIString);
                }
                else if (UsesActiveDirectoryDefault(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithNonInteractiveArgument(DbConnectionStringUtilities.ActiveDirectoryDefaultString);
                }
                else if (UsesActiveDirectoryWorkloadIdentity(ConnectionOptions))
                {
                    throw SQL.SettingCredentialWithNonInteractiveArgument(DbConnectionStringUtilities.ActiveDirectoryWorkloadIdentityString);
                }

                Credential = credential;
            }
            // else
            //      credential == null:  we should not set "Credential" as this will do additional validation check and
            //      checking pool groups which is not necessary. All necessary operation is already done by calling "ConnectionString = connectionString"
        }

        private SqlConnection(SqlConnection connection)
        {
            GC.SuppressFinalize(this);
            CopyFrom(connection);
            _connectionString = connection._connectionString;
            if (connection._credential != null)
            {
                SecureString password = connection._credential.Password.Copy();
                password.MakeReadOnly();
                _credential = new SqlCredential(connection._credential.UserId, password);
            }

            _accessToken = connection._accessToken;
            _accessTokenCallback = connection._accessTokenCallback;
            RegisteredApplication = connection.RegisteredApplication;

            // CopyFrom retains the source PoolGroup, and therefore the source ConnectionPoolKey.
            // The provider must be copied along with it, otherwise the clone would authenticate
            // with a provider that its public property does not report, and would let the caller
            // set AccessToken/AccessTokenCallback without tripping the mutual-exclusivity checks.
            _sspiContextProvider = connection._sspiContextProvider;

            CacheConnectionStringProperties();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/RegisteredApplication/*' />
        [CLSCompliant(false)]
        public RegisteredApplication RegisteredApplication
        {
            get;
            set
            {
                DbConnectionInternal connectionInternal = InnerConnection;
                bool canSet = connectionInternal.AllowSetConnectionString;
                if (canSet)
                {
                    // Reserve the closed state so Open cannot read the old value while this setter
                    // publishes the new one.
                    canSet = SetInnerConnectionFrom(DbConnectionClosedBusy.SingletonInstance, connectionInternal);
                    if (canSet)
                    {
                        field = value;
                        SetInnerConnectionTo(connectionInternal);
                    }
                }

                if (!canSet)
                {
                    throw ADP.OpenConnectionPropertySet(nameof(RegisteredApplication), connectionInternal.State);
                }
            }
        }

        /// <remarks>
        /// We use the _closeCount to avoid having to know about all our
        /// children; instead of keeping a collection of all the objects that
        /// would be affected by a close, we simply increment the _closeCount
        /// and have each of our children check to see if they're "orphaned".
        /// </remarks>
        internal int CloseCount => _closeCount;

        internal SqlConnectionFactory ConnectionFactory => s_connectionFactory;

        internal SqlConnectionOptions ConnectionOptions => PoolGroup?.ConnectionOptions;

        internal SqlConnectionOptions UserConnectionOptions => _userConnectionOptions;

        internal DbConnectionInternal InnerConnection => _innerConnection;

        internal DbConnectionPoolGroup PoolGroup
        {
            get => _poolGroup;
            set
            {
                // When a poolgroup expires and the connection eventually activates, the pool entry will be replaced
                Debug.Assert(value != null, "null poolGroup");
                _poolGroup = value;
            }
        }

        /// <summary>
        /// Get IP address preference
        /// </summary>
        internal SqlConnectionIPAddressPreference iPAddressPreference
        {
            get => ConnectionOptions.IPAddressPreference;
        }

        // This method will be called once connection string is set or changed.
        private void CacheConnectionStringProperties()
        {
            if (ConnectionOptions != null)
            {
                _connectRetryCount = ConnectionOptions.ConnectRetryCount;
                // For Azure Synapse ondemand connections, set _connectRetryCount to 5 instead of 1 to greatly improve recovery
                //  success rate. Note: Synapse should be detected first as it could be detected as a regular Azure SQL DB endpoint.
                if (_connectRetryCount == 1 && ADP.IsAzureSynapseOnDemandEndpoint(ConnectionOptions.DataSource))
                {
                    _connectRetryCount = 5;
                }
                // For Azure SQL connection, set _connectRetryCount to 2 instead of 1 will greatly improve recovery
                //  success rate
                else if (_connectRetryCount == 1 && ADP.IsAzureSqlServerEndpoint(ConnectionOptions.DataSource))
                {
                    _connectRetryCount = 2;
                }
            }
        }

        //
        // PUBLIC PROPERTIES
        //

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/StatisticsEnabled/*' />
        // used to start/stop collection of statistics data and do verify the current state
        //
        // devnote: start/stop should not performed using a property since it requires execution of code
        //
        // start statistics
        //  set the internal flag (_statisticsEnabled) to true.
        //  Create a new SqlStatistics object if not already there.
        //  connect the parser to the object.
        //  if there is no parser at this time we need to connect it after creation.
        [DefaultValue(false)]
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.SqlConnection_StatisticsEnabled))]
        public bool StatisticsEnabled
        {
            get
            {
                return (_collectstats);
            }
            set
            {
                if (value)
                {
                    // start
                    if (ConnectionState.Open == State)
                    {
                        if (_statistics == null)
                        {
                            _statistics = new SqlStatistics();
                            _statistics._openTimestamp = ADP.TimerCurrent();
                        }
                        // set statistics on the parser
                        // update timestamp;
                        Debug.Assert(Parser != null, "Where's the parser?");
                        Parser.Statistics = _statistics;
                    }
                }
                else
                {
                    // stop
                    if (_statistics != null)
                    {
                        if (ConnectionState.Open == State)
                        {
                            // remove statistics from parser
                            // update timestamp;
                            TdsParser parser = Parser;
                            Debug.Assert(parser != null, "Where's the parser?");
                            parser.Statistics = null;
                            _statistics._closeTimestamp = ADP.TimerCurrent();
                        }
                    }
                }
                _collectstats = value;
            }
        }

        internal bool AsyncCommandInProgress
        {
            get => _AsyncCommandInProgress;
            set => _AsyncCommandInProgress = value;
        }

        private bool UsesActiveDirectoryIntegrated(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated;
        }

        private bool UsesActiveDirectoryInteractive(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryInteractive;
        }

        private bool UsesActiveDirectoryDeviceCodeFlow(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow;
        }

        private bool UsesActiveDirectoryManagedIdentity(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
        }

        private bool UsesActiveDirectoryMSI(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryMSI;
        }

        private bool UsesActiveDirectoryDefault(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryDefault;
        }

        private bool UsesActiveDirectoryWorkloadIdentity(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication == SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity;
        }

        private bool UsesAuthentication(SqlConnectionOptions opt)
        {
            return opt != null && opt.Authentication != SqlAuthenticationMethod.NotSpecified;
        }

        // Does this connection use Integrated Security?
        private bool UsesIntegratedSecurity(SqlConnectionOptions opt)
        {
            return opt != null && opt.IntegratedSecurity;
        }

        // Does this connection use old style of clear userID or Password in connection string?
        private bool UsesClearUserIdOrPassword(SqlConnectionOptions opt)
        {
            bool result = false;
            if (opt != null)
            {
                result = (!string.IsNullOrEmpty(opt.UserID) || !string.IsNullOrEmpty(opt.Password));
            }
            return result;
        }

        internal SqlConnectionOptions.TransactionBindingEnum TransactionBinding
        {
            get => ConnectionOptions.TransactionBinding;
        }

        internal SqlConnectionOptions.TypeSystem TypeSystem
        {
            get => ConnectionOptions.TypeSystemVersion;
        }

        internal Version TypeSystemAssemblyVersion
        {
            get => ConnectionOptions.TypeSystemAssemblyVersion;
        }

        internal int ConnectRetryInterval
        {
            get => ConnectionOptions.ConnectRetryInterval;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ConnectionString/*' />
        [DefaultValue("")]
#pragma warning disable 618 // ignore obsolete warning about RecommendedAsConfigurable to use SettingsBindableAttribute
        [RecommendedAsConfigurable(true)]
#pragma warning restore 618
        [SettingsBindable(true)]
        [RefreshProperties(RefreshProperties.All)]
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.SqlConnection_ConnectionString))]
        public override string ConnectionString
        {
            get
            {
                return ConnectionString_Get();
            }
            set
            {
                if (_credential != null || _accessToken != null || _accessTokenCallback != null)
                {
                    SqlConnectionOptions connectionOptions = new SqlConnectionOptions(value);
                    if (_credential != null)
                    {
                        // Check for Credential being used with Authentication=ActiveDirectoryIntegrated | ActiveDirectoryInteractive |
                        //  ActiveDirectoryDeviceCodeFlow | ActiveDirectoryManagedIdentity/ActiveDirectoryMSI | ActiveDirectoryDefault. Since a different error string is used
                        // for this case in ConnectionString setter vs in Credential setter, check for this error case before calling
                        // CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential, which is common to both setters.
                        if (UsesActiveDirectoryIntegrated(connectionOptions))
                        {
                            throw SQL.SettingIntegratedWithCredential();
                        }
                        else if (UsesActiveDirectoryInteractive(connectionOptions))
                        {
                            throw SQL.SettingInteractiveWithCredential();
                        }
                        else if (UsesActiveDirectoryDeviceCodeFlow(connectionOptions))
                        {
                            throw SQL.SettingDeviceFlowWithCredential();
                        }
                        else if (UsesActiveDirectoryManagedIdentity(connectionOptions))
                        {
                            throw SQL.SettingNonInteractiveWithCredential(DbConnectionStringUtilities.ActiveDirectoryManagedIdentityString);
                        }
                        else if (UsesActiveDirectoryMSI(connectionOptions))
                        {
                            throw SQL.SettingNonInteractiveWithCredential(DbConnectionStringUtilities.ActiveDirectoryMSIString);
                        }
                        else if (UsesActiveDirectoryDefault(connectionOptions))
                        {
                            throw SQL.SettingNonInteractiveWithCredential(DbConnectionStringUtilities.ActiveDirectoryDefaultString);
                        }
                        else if (UsesActiveDirectoryWorkloadIdentity(connectionOptions))
                        {
                            throw SQL.SettingNonInteractiveWithCredential(DbConnectionStringUtilities.ActiveDirectoryWorkloadIdentityString);
                        }

                        CheckAndThrowOnInvalidCombinationOfConnectionStringAndSqlCredential(connectionOptions);
                    }

                    if (_accessToken != null)
                    {
                        CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessToken(connectionOptions);
                    }

                    if (_accessTokenCallback != null)
                    {
                        CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessTokenCallback(connectionOptions);
                    }
                }
                if (_credential == null && _accessToken == null && _accessTokenCallback == null && _sspiContextProvider == null)
                {
                    ConnectionString_Set(value);
                }
                else
                {
                    ConnectionString_Set(new ConnectionPoolKey(value, _credential, _accessToken, _accessTokenCallback, _sspiContextProvider));
                }
                _connectionString = value;  // Change _connectionString value only after value is validated
                CacheConnectionStringProperties();
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ConnectionTimeout/*' />
        [ResDescription(nameof(Strings.SqlConnection_ConnectionTimeout))]
        [ResCategory(nameof(Strings.SqlConnection_DataSource))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public override int ConnectionTimeout
        {
            get
            {
                return ConnectionOptions != null ? ConnectionOptions.ConnectTimeout : DbConnectionStringDefaults.ConnectTimeout;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/CommandTimeout/*' />
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        [ResDescription(nameof(Strings.SqlConnection_ConnectionTimeout))]
        public int CommandTimeout
        {
            get
            {
                return ConnectionOptions != null ? ConnectionOptions.CommandTimeout : DbConnectionStringDefaults.CommandTimeout;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/AccessToken/*' />
        // AccessToken: To be used for token based authentication
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        [ResDescription(nameof(Strings.SqlConnection_AccessToken))]
        public string AccessToken
        {
            get
            {
                // When a connection is connecting or is ever opened, make AccessToken available only if "Persist Security Info" is set to true
                // otherwise, return null
                return InnerConnection.ShouldHidePassword && UserConnectionOptions != null && !UserConnectionOptions.PersistSecurityInfo ? null : _accessToken;
            }
            set
            {
                // If a connection is connecting or is ever opened, AccessToken cannot be set
                if (!InnerConnection.AllowSetConnectionString)
                {
                    throw ADP.OpenConnectionPropertySet("AccessToken", InnerConnection.State);
                }

                if (value != null)
                {
                    // Check if the usage of AccessToken has any conflict with the keys used in connection string and credential
                    CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessToken(ConnectionOptions);
                }

                // Need to call ConnectionString_Set to do proper pool group check.
                // AccessTokenCallback and SspiContextProvider are mutually exclusive with AccessToken
                // (validated above), so they are always null here when a token is supplied. Passing the
                // current values through matters only when the token is being cleared.
                ConnectionString_Set(new ConnectionPoolKey(
                    _connectionString,
                    credential: _credential,
                    accessToken: value,
                    accessTokenCallback: _accessTokenCallback,
                    sspiContextProvider: _sspiContextProvider));
                _accessToken = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/AccessTokenCallback/*' />
        public Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> AccessTokenCallback
        {
            get { return _accessTokenCallback; }
            set
            {
                // If a connection is connecting or is ever opened, AccessToken callback cannot be set
                if (!InnerConnection.AllowSetConnectionString)
                {
                    throw ADP.OpenConnectionPropertySet(nameof(AccessTokenCallback), InnerConnection.State);
                }

                if (value != null)
                {
                    // Check if the usage of AccessToken has any conflict with the keys used in connection string and credential
                    CheckAndThrowOnInvalidCombinationOfConnectionOptionAndAccessTokenCallback(ConnectionOptions);
                }

                ConnectionString_Set(new ConnectionPoolKey(
                    _connectionString,
                    credential: _credential,
                    accessToken: _accessToken,
                    accessTokenCallback: value,
                    sspiContextProvider: _sspiContextProvider));
                _accessTokenCallback = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/SspiContextProvider/*' />
        public SspiContextProvider SspiContextProvider
        {
            get { return _sspiContextProvider; }
            set
            {
                // If a connection is connecting or is ever opened, SspiContextProvider cannot be set
                if (!InnerConnection.AllowSetConnectionString)
                {
                    throw ADP.OpenConnectionPropertySet(nameof(SspiContextProvider), InnerConnection.State);
                }

                if (value != null)
                {
                    // SSPI is an alternative to token-based authentication, so the two are mutually exclusive.
                    CheckAndThrowOnInvalidCombinationOfConnectionOptionAndSspiContextProvider();
                }

                // Because SSPI and token authentication are mutually exclusive (validated above), the token
                // state is always null when a provider is supplied. Passing the current values through
                // matters only when the provider is being cleared, where any token state must survive.
                ConnectionString_Set(new ConnectionPoolKey(
                    _connectionString,
                    credential: _credential,
                    accessToken: _accessToken,
                    accessTokenCallback: _accessTokenCallback,
                    sspiContextProvider: value));
                _sspiContextProvider = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/Database/*' />
        [ResDescription(nameof(Strings.SqlConnection_Database))]
        [ResCategory(nameof(Strings.SqlConnection_DataSource))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public override string Database
        {
            // if the connection is open, we need to ask the inner connection what it's
            // current catalog is because it may have gotten changed, otherwise we can
            // just return what the connection string had.
            get
            {
                string result;
                if (InnerConnection is SqlConnectionInternal innerConnection)
                {
                    result = innerConnection.CurrentDatabase;
                }
                else
                {
                    result = ConnectionOptions != null ? ConnectionOptions.InitialCatalog : DbConnectionStringDefaults.InitialCatalog;
                }

                return result;
            }
        }

        ///
        /// To indicate the IsSupported flag sent by the server for DNS Caching. This property is for internal testing only.
        ///
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal string SQLDNSCachingSupportedState
        {
            get
            {
                SqlConnectionInternal innerConnection = InnerConnection as SqlConnectionInternal;
                string result;

                if (innerConnection != null)
                {
                    result = innerConnection.IsSQLDNSCachingSupported ? "true" : "false";
                }
                else
                {
                    result = "innerConnection is null!";
                }

                return result;
            }
        }

        ///
        /// To indicate the IsSupported flag sent by the server for DNS Caching before redirection. This property is for internal testing only.
        ///
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal string SQLDNSCachingSupportedStateBeforeRedirect
        {
            get
            {
                SqlConnectionInternal innerConnection = InnerConnection as SqlConnectionInternal;
                string result;

                if (innerConnection != null)
                {
                    result = innerConnection.IsDNSCachingBeforeRedirectSupported ? "true" : "false";
                }
                else
                {
                    result = "innerConnection is null!";
                }

                return result;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/DataSource/*' />
        [Browsable(true)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        [ResDescription(nameof(Strings.SqlConnection_DataSource))]
        [ResCategory(nameof(Strings.SqlConnection_DataSource))]
        public override string DataSource
        {
            get
            {
                string result;
                if (InnerConnection is SqlConnectionInternal innerConnection)
                {
                    result = innerConnection.CurrentDataSource;
                }
                else
                {
                    result = ConnectionOptions != null ? ConnectionOptions.DataSource : DbConnectionStringDefaults.DataSource;
                }

                return result;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/PacketSize/*' />
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.SqlConnection_PacketSize))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int PacketSize
        {
            // if the connection is open, we need to ask the inner connection what it's
            // current packet size is because it may have gotten changed, otherwise we
            // can just return what the connection string had.
            get
            {
                int result;

                if (InnerConnection is SqlConnectionInternal innerConnection)
                {
                    result = innerConnection.PacketSize;
                }
                else
                {
                    result = ConnectionOptions != null ? ConnectionOptions.PacketSize : DbConnectionStringDefaults.PacketSize;
                }

                return result;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ClientConnectionId/*' />
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.SqlConnection_ClientConnectionId))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Guid ClientConnectionId
        {
            get
            {
                SqlConnectionInternal innerConnection = InnerConnection as SqlConnectionInternal;

                if (innerConnection != null)
                {
                    return innerConnection.ClientConnectionId;
                }
                else
                {
                    Task reconnectTask = _currentReconnectionTask;
                    // Connection closed but previously open should return the correct ClientConnectionId
                    DbConnectionClosedPreviouslyOpened innerConnectionClosed = (InnerConnection as DbConnectionClosedPreviouslyOpened);
                    if ((reconnectTask != null && !reconnectTask.IsCompleted) || innerConnectionClosed != null)
                    {
                        return _originalConnectionId;
                    }
                    return Guid.Empty;
                }
            }
        }

        /// <summary>
        /// Gets the immutable encryption and server certificate details captured when this
        /// connection was opened, or an empty snapshot if unavailable.
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public SqlConnectionEncryptionInfo EncryptionInfo =>
            InnerConnection is SqlConnectionInternal innerConnection
                ? innerConnection.EncryptionInfo
                : SqlConnectionEncryptionInfo.Empty;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ServerVersion/*' />
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        [ResDescription(nameof(Strings.SqlConnection_ServerVersion))]
        public override string ServerVersion
        {
            get => GetOpenTdsConnection().ServerVersion;
        }
    }
}
