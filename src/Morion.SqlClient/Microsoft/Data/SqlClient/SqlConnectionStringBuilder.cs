// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.Design.Serialization;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/SqlConnectionStringBuilder/*' />
    [DefaultProperty(DbConnectionStringKeywords.DataSource)]
    [SqlConnectionKeywordMap]
    public sealed partial class SqlConnectionStringBuilder : DbConnectionStringBuilder
    {
        /// <summary>
        /// specific ordering for ConnectionString output construction
        /// </summary>
        private enum Keywords
        {
            DataSource,
            FailoverPartner,
            AttachDBFilename,
            InitialCatalog,
            IntegratedSecurity,
            PersistSecurityInfo,
            UserID,
            Password,
            Enlist,
            Pooling,
            MinPoolSize,
            MaxPoolSize,
            PoolBlockingPeriod,
            MultipleActiveResultSets,
            Replication,
            ConnectTimeout,
            Encrypt,
            HostNameInCertificate,
            ServerCertificate,
            TrustServerCertificate,
            LoadBalanceTimeout,
            IdleTimeout,
            PacketSize,
            TypeSystemVersion,
            Authentication,
            ApplicationName,
            CurrentLanguage,
            WorkstationID,
            UserInstance,
            TransactionBinding,
            ApplicationIntent,
            MultiSubnetFailover,
            ConnectRetryCount,
            ConnectRetryInterval,
            CommandTimeout,
            IPAddressPreference,
            ServerSPN,
            FailoverPartnerSPN,
            ContextConnection,
            VectorTypeSupport,
#if NETFRAMEWORK
            ConnectionReset,
            NetworkLibrary,
            TransparentNetworkIPResolution,
#endif
            // keep the KeywordsCount value last
            KeywordsCount
        }

        #region Fields
        internal const int KeywordsCount = (int)Keywords.KeywordsCount;

        private static readonly string[] s_validKeywords = CreateValidKeywords();
        private static readonly FrozenDictionary<string, Keywords> s_keywords = CreateKeywordsDictionary();

        private ApplicationIntent _applicationIntent = DbConnectionStringDefaults.ApplicationIntent;
        private string _applicationName = DbConnectionStringDefaults.ApplicationName;
        private string _attachDBFilename = DbConnectionStringDefaults.AttachDbFilename;
        private string _currentLanguage = DbConnectionStringDefaults.CurrentLanguage;
        private string _dataSource = DbConnectionStringDefaults.DataSource;
        private string _failoverPartner = DbConnectionStringDefaults.FailoverPartner;
        private string _initialCatalog = DbConnectionStringDefaults.InitialCatalog;
        private string _password = DbConnectionStringDefaults.Password;
        private string _transactionBinding = DbConnectionStringDefaults.TransactionBinding;
        private string _typeSystemVersion = DbConnectionStringDefaults.TypeSystemVersion;
        private string _userID = DbConnectionStringDefaults.UserId;
        private string _workstationID = DbConnectionStringDefaults.WorkstationId;

        private int _commandTimeout = DbConnectionStringDefaults.CommandTimeout;
        private int _connectTimeout = DbConnectionStringDefaults.ConnectTimeout;
        private int _loadBalanceTimeout = DbConnectionStringDefaults.LoadBalanceTimeout;
        private int _idleTimeout = DbConnectionStringDefaults.IdleTimeout;
        private int _maxPoolSize = DbConnectionStringDefaults.MaxPoolSize;
        private int _minPoolSize = DbConnectionStringDefaults.MinPoolSize;
        private int _packetSize = DbConnectionStringDefaults.PacketSize;
        private int _connectRetryCount = DbConnectionStringDefaults.ConnectRetryCount;
        private int _connectRetryInterval = DbConnectionStringDefaults.ConnectRetryInterval;
        private SqlConnectionEncryptOption _encrypt = DbConnectionStringDefaults.Encrypt;
        private string _hostNameInCertificate = DbConnectionStringDefaults.HostNameInCertificate;
        private string _serverCertificate = DbConnectionStringDefaults.ServerCertificate;
        private bool _trustServerCertificate = DbConnectionStringDefaults.TrustServerCertificate;
        private bool _enlist = DbConnectionStringDefaults.Enlist;
        private bool _integratedSecurity = DbConnectionStringDefaults.IntegratedSecurity;
        private bool _multipleActiveResultSets = DbConnectionStringDefaults.MultipleActiveResultSets;
        private bool _multiSubnetFailover = DbConnectionStringDefaults.MultiSubnetFailover;

        private bool _persistSecurityInfo = DbConnectionStringDefaults.PersistSecurityInfo;
        private PoolBlockingPeriod _poolBlockingPeriod = DbConnectionStringDefaults.PoolBlockingPeriod;
        private SqlVectorTypeSupport _vectorTypeSupport = DbConnectionStringDefaults.VectorTypeSupport;
        private bool _pooling = DbConnectionStringDefaults.Pooling;
        private bool _replication = DbConnectionStringDefaults.Replication;
        private bool _userInstance = DbConnectionStringDefaults.UserInstance;
        private SqlAuthenticationMethod _authentication = DbConnectionStringDefaults.Authentication;
        private SqlConnectionIPAddressPreference _ipAddressPreference = DbConnectionStringDefaults.IpAddressPreference;
        private string _serverSPN = DbConnectionStringDefaults.ServerSpn;
        private string _failoverPartnerSPN = DbConnectionStringDefaults.FailoverPartnerSpn;

#if NETFRAMEWORK
        private bool _connectionReset = DbConnectionStringDefaults.ConnectionReset;
        private bool _transparentNetworkIPResolution = DbConnectionStringDefaults.TransparentNetworkIpResolution;
        private string _networkLibrary = DbConnectionStringDefaults.NetworkLibrary;
#endif
        #endregion //Fields

        #region Private Methods
        // CreateValidKeywords and CreateKeywordsDictionary are source-generated by Morion.SqlClient.SourceGen.

        // @TODO These methods are completely unnecessary.

        private static bool ConvertToBoolean(object value) => DbConnectionStringUtilities.ConvertToBoolean(value);

        private static int ConvertToInt32(object value) => DbConnectionStringUtilities.ConvertToInt32(value);

        private static bool ConvertToIntegratedSecurity(object value) => DbConnectionStringUtilities.ConvertToIntegratedSecurity(value);

        private static SqlAuthenticationMethod ConvertToAuthenticationType(string keyword, object value) => DbConnectionStringUtilities.ConvertToAuthenticationType(keyword, value);

        private static string ConvertToString(object value) => DbConnectionStringUtilities.ConvertToString(value);

        private static ApplicationIntent ConvertToApplicationIntent(string keyword, object value) => DbConnectionStringUtilities.ConvertToApplicationIntent(keyword, value);

        private static SqlConnectionEncryptOption ConvertToSqlConnectionEncryptOption(string keyword, object value)
           => DbConnectionStringUtilities.ConvertToSqlConnectionEncryptOption(keyword, value);

        private static SqlConnectionIPAddressPreference ConvertToIPAddressPreference(string keyword, object value)
            => IpAddressPreferenceUtilities.ConvertToIPAddressPreference(keyword, value);

        private static PoolBlockingPeriod ConvertToPoolBlockingPeriod(string keyword, object value)
            => PoolBlockingUtilities.ConvertToPoolBlockingPeriod(keyword, value);

        private static SqlVectorTypeSupport ConvertToVectorTypeSupport(string keyword, object value)
            => VectorTypeSupportUtilities.ConvertToVectorTypeSupport(keyword, value);

        private object GetAt(Keywords index)
        {
            switch (index)
            {
                case Keywords.ApplicationIntent:
                    return ApplicationIntent;
                case Keywords.ApplicationName:
                    return ApplicationName;
                case Keywords.AttachDBFilename:
                    return AttachDBFilename;
                case Keywords.PoolBlockingPeriod:
                    return PoolBlockingPeriod;
                case Keywords.VectorTypeSupport:
                    return VectorTypeSupport;
                case Keywords.CommandTimeout:
                    return CommandTimeout;
                case Keywords.ConnectTimeout:
                    return ConnectTimeout;
                case Keywords.CurrentLanguage:
                    return CurrentLanguage;
                case Keywords.DataSource:
                    return DataSource;
                case Keywords.Encrypt:
                    return Encrypt;
                case Keywords.HostNameInCertificate:
                    return HostNameInCertificate;
                case Keywords.ServerCertificate:
                    return ServerCertificate;
                case Keywords.Enlist:
                    return Enlist;
                case Keywords.FailoverPartner:
                    return FailoverPartner;
                case Keywords.InitialCatalog:
                    return InitialCatalog;
                case Keywords.IntegratedSecurity:
                    return IntegratedSecurity;
                case Keywords.LoadBalanceTimeout:
                    return LoadBalanceTimeout;
                case Keywords.IdleTimeout:
                    return IdleTimeout;
                case Keywords.MultipleActiveResultSets:
                    return MultipleActiveResultSets;
                case Keywords.MaxPoolSize:
                    return MaxPoolSize;
                case Keywords.MinPoolSize:
                    return MinPoolSize;
                case Keywords.MultiSubnetFailover:
                    return MultiSubnetFailover;
                case Keywords.PacketSize:
                    return PacketSize;
                case Keywords.Password:
                    return Password;
                case Keywords.PersistSecurityInfo:
                    return PersistSecurityInfo;
                case Keywords.Pooling:
                    return Pooling;
                case Keywords.Replication:
                    return Replication;
                case Keywords.TransactionBinding:
                    return TransactionBinding;
                case Keywords.TrustServerCertificate:
                    return TrustServerCertificate;
                case Keywords.TypeSystemVersion:
                    return TypeSystemVersion;
                case Keywords.UserID:
                    return UserID;
                case Keywords.UserInstance:
                    return UserInstance;
                case Keywords.WorkstationID:
                    return WorkstationID;
                case Keywords.ConnectRetryCount:
                    return ConnectRetryCount;
                case Keywords.ConnectRetryInterval:
                    return ConnectRetryInterval;
                case Keywords.Authentication:
                    return Authentication;
                case Keywords.IPAddressPreference:
                    return IPAddressPreference;
                case Keywords.ServerSPN:
                    return ServerSPN;
                case Keywords.FailoverPartnerSPN:
                    return FailoverPartnerSPN;
                case Keywords.ContextConnection:
                    return false;
#if NETFRAMEWORK
#pragma warning disable 618 // Obsolete properties
                case Keywords.ConnectionReset:
                    return ConnectionReset;
#pragma warning restore 618
                case Keywords.TransparentNetworkIPResolution:
#pragma warning disable 618 // Obsolete properties
                    return TransparentNetworkIPResolution;
#pragma warning restore 618
                case Keywords.NetworkLibrary:
                    return NetworkLibrary;
#endif
                default:
                    Debug.Fail("unexpected keyword");
                    throw UnsupportedKeyword(s_validKeywords[(int)index]);
            }
        }

        private Keywords GetIndex(string keyword)
        {
            ADP.CheckArgumentNull(keyword, nameof(keyword));
            if (s_keywords.TryGetValue(keyword, out Keywords index))
            {
                return index;
            }

            throw UnsupportedKeyword(keyword);
        }

        private void Reset(Keywords index)
        {
            switch (index)
            {
                case Keywords.ApplicationIntent:
                    _applicationIntent = DbConnectionStringDefaults.ApplicationIntent;
                    break;
                case Keywords.ApplicationName:
                    _applicationNameSlice = 0;
                    _applicationName = DbConnectionStringDefaults.ApplicationName;
                    break;
                case Keywords.AttachDBFilename:
                    _attachDBFilename = DbConnectionStringDefaults.AttachDbFilename;
                    break;
                case Keywords.Authentication:
                    _authentication = DbConnectionStringDefaults.Authentication;
                    break;
                case Keywords.PoolBlockingPeriod:
                    _poolBlockingPeriod = DbConnectionStringDefaults.PoolBlockingPeriod;
                    break;
                case Keywords.VectorTypeSupport:
                    _vectorTypeSupport = DbConnectionStringDefaults.VectorTypeSupport;
                    break;
                case Keywords.CommandTimeout:
                    _commandTimeout = DbConnectionStringDefaults.CommandTimeout;
                    break;
                case Keywords.ConnectTimeout:
                    _connectTimeout = DbConnectionStringDefaults.ConnectTimeout;
                    break;
                case Keywords.CurrentLanguage:
                    _currentLanguage = DbConnectionStringDefaults.CurrentLanguage;
                    break;
                case Keywords.DataSource:
                    _dataSourceSlice = 0;
                    _dataSource = DbConnectionStringDefaults.DataSource;
                    break;
                case Keywords.Encrypt:
                    _encrypt = DbConnectionStringDefaults.Encrypt;
                    break;
                case Keywords.HostNameInCertificate:
                    _hostNameInCertificate = DbConnectionStringDefaults.HostNameInCertificate;
                    break;
                case Keywords.ServerCertificate:
                    _serverCertificate = DbConnectionStringDefaults.ServerCertificate;
                    break;
                case Keywords.Enlist:
                    _enlist = DbConnectionStringDefaults.Enlist;
                    break;
                case Keywords.FailoverPartner:
                    _failoverPartner = DbConnectionStringDefaults.FailoverPartner;
                    break;
                case Keywords.InitialCatalog:
                    _initialCatalogSlice = 0;
                    _initialCatalog = DbConnectionStringDefaults.InitialCatalog;
                    break;
                case Keywords.IntegratedSecurity:
                    _integratedSecurity = DbConnectionStringDefaults.IntegratedSecurity;
                    break;
                case Keywords.LoadBalanceTimeout:
                    _loadBalanceTimeout = DbConnectionStringDefaults.LoadBalanceTimeout;
                    break;
                case Keywords.IdleTimeout:
                    _idleTimeout = DbConnectionStringDefaults.IdleTimeout;
                    break;
                case Keywords.MultipleActiveResultSets:
                    _multipleActiveResultSets = DbConnectionStringDefaults.MultipleActiveResultSets;
                    break;
                case Keywords.MaxPoolSize:
                    _maxPoolSize = DbConnectionStringDefaults.MaxPoolSize;
                    break;
                case Keywords.MinPoolSize:
                    _minPoolSize = DbConnectionStringDefaults.MinPoolSize;
                    break;
                case Keywords.MultiSubnetFailover:
                    _multiSubnetFailover = DbConnectionStringDefaults.MultiSubnetFailover;
                    break;
                case Keywords.PacketSize:
                    _packetSize = DbConnectionStringDefaults.PacketSize;
                    break;
                case Keywords.Password:
                    _password = DbConnectionStringDefaults.Password;
                    break;
                case Keywords.PersistSecurityInfo:
                    _persistSecurityInfo = DbConnectionStringDefaults.PersistSecurityInfo;
                    break;
                case Keywords.Pooling:
                    _pooling = DbConnectionStringDefaults.Pooling;
                    break;
                case Keywords.ConnectRetryCount:
                    _connectRetryCount = DbConnectionStringDefaults.ConnectRetryCount;
                    break;
                case Keywords.ConnectRetryInterval:
                    _connectRetryInterval = DbConnectionStringDefaults.ConnectRetryInterval;
                    break;
                case Keywords.Replication:
                    _replication = DbConnectionStringDefaults.Replication;
                    break;
                case Keywords.TransactionBinding:
                    _transactionBinding = DbConnectionStringDefaults.TransactionBinding;
                    break;
                case Keywords.TrustServerCertificate:
                    _trustServerCertificate = DbConnectionStringDefaults.TrustServerCertificate;
                    break;
                case Keywords.TypeSystemVersion:
                    _typeSystemVersion = DbConnectionStringDefaults.TypeSystemVersion;
                    break;
                case Keywords.UserID:
                    _userIDSlice = 0;
                    _userID = DbConnectionStringDefaults.UserId;
                    break;
                case Keywords.UserInstance:
                    _userInstance = DbConnectionStringDefaults.UserInstance;
                    break;
                case Keywords.WorkstationID:
                    _workstationIDSlice = 0;
                    _workstationID = DbConnectionStringDefaults.WorkstationId;
                    break;
                case Keywords.IPAddressPreference:
                    _ipAddressPreference = DbConnectionStringDefaults.IpAddressPreference;
                    break;
                case Keywords.ServerSPN:
                    _serverSPN = DbConnectionStringDefaults.ServerSpn;
                    break;
                case Keywords.FailoverPartnerSPN:
                    _failoverPartnerSPN = DbConnectionStringDefaults.FailoverPartnerSpn;
                    break;
                case Keywords.ContextConnection:
                    break;
#if NETFRAMEWORK
                case Keywords.ConnectionReset:
                    _connectionReset = DbConnectionStringDefaults.ConnectionReset;
                    break;
                case Keywords.TransparentNetworkIPResolution:
                    _transparentNetworkIPResolution = DbConnectionStringDefaults.TransparentNetworkIpResolution;
                    break;
                case Keywords.NetworkLibrary:
                    _networkLibrary = DbConnectionStringDefaults.NetworkLibrary;
                    break;
#endif
                default:
                    Debug.Fail("unexpected keyword");
                    throw UnsupportedKeyword(s_validKeywords[(int)index]);
            }
        }

        // @TODO: These methods can be inlined with the property setters.

        private void SetValue(string keyword, bool value) => SetKeywordSpecifiedByName(keyword);

        private void SetValue(string keyword, int value) => SetKeywordSpecifiedByName(keyword);

        private void SetValue(string keyword, string value)
        {
            ADP.CheckArgumentNull(value, keyword);
            SetKeywordSpecifiedByName(keyword);
        }

        private void SetKeywordSpecifiedByName(string keyword)
        {
            if (s_keywords.TryGetValue(keyword, out Keywords index))
            {
                MarkKeywordSpecified(index);
            }
        }

        private void SetApplicationIntentValue(ApplicationIntent value)
        {
            Debug.Assert(DbConnectionStringUtilities.IsValidApplicationIntentValue(value), "invalid value for ApplicationIntent");
            MarkKeywordSpecified(Keywords.ApplicationIntent);
        }

        private void SetSqlConnectionEncryptionValue(SqlConnectionEncryptOption value)
        {
            MarkKeywordSpecified(Keywords.Encrypt);
        }

        private void SetIPAddressPreferenceValue(SqlConnectionIPAddressPreference value)
        {
            Debug.Assert(IpAddressPreferenceUtilities.IsValidIPAddressPreference(value), "Invalid value for SqlConnectionIPAddressPreference");
            MarkKeywordSpecified(Keywords.IPAddressPreference);
        }

        private void SetAuthenticationValue(SqlAuthenticationMethod value)
        {
            Debug.Assert(DbConnectionStringUtilities.IsValidAuthenticationTypeValue(value), "Invalid value for AuthenticationType");
            if (value == SqlAuthenticationMethod.NotSpecified)
            {
                ClearKeywordSpecified(Keywords.Authentication);
            }
            else
            {
                MarkKeywordSpecified(Keywords.Authentication);
            }
        }

        private void SetPoolBlockingPeriodValue(PoolBlockingPeriod value)
        {
            Debug.Assert(PoolBlockingUtilities.IsValidPoolBlockingPeriodValue(value), "Invalid value for PoolBlockingPeriod");
            MarkKeywordSpecified(Keywords.PoolBlockingPeriod);
        }

        private void SetVectorTypeSupportValue(SqlVectorTypeSupport value)
        {
            Debug.Assert(VectorTypeSupportUtilities.IsValidVectorTypeSupportValue(value), "Invalid value for VectorTypeSupport");
            MarkKeywordSpecified(Keywords.VectorTypeSupport);
        }

        private Exception UnsupportedKeyword(string keyword)
        {
#if NET
            for (int index = 0; index < s_notSupportedKeywords.Length; index++)
            {
                if (string.Equals(keyword, s_notSupportedKeywords[index], StringComparison.OrdinalIgnoreCase))
                {
                    return SQL.UnsupportedKeyword(keyword);
                }
            }

            for (int index = 0; index < s_notSupportedNetworkLibraryKeywords.Length; index++)
            {
                if (string.Equals(keyword, s_notSupportedNetworkLibraryKeywords[index], StringComparison.OrdinalIgnoreCase))
                {
                    return SQL.NetworkLibraryKeywordNotSupported();
                }
            }
#endif
            return ADP.KeywordNotSupported(keyword);
        }

#if NET
        private static readonly string[] s_notSupportedKeywords = {
            DbConnectionStringKeywords.ConnectionReset,
            DbConnectionStringKeywords.TransactionBinding,
            DbConnectionStringKeywords.TransparentNetworkIpResolution,
            DbConnectionStringSynonyms.TransparentNetworkIpResolution,
            DbConnectionStringKeywords.ColumnEncryptionSetting,
            DbConnectionStringSynonyms.ColumnEncryption,
            DbConnectionStringKeywords.EnclaveAttestationUrl,
            DbConnectionStringKeywords.AttestationProtocol,
        };

        private static readonly string[] s_notSupportedNetworkLibraryKeywords = {
            DbConnectionStringKeywords.NetworkLibrary,

            DbConnectionStringSynonyms.Net,
            DbConnectionStringSynonyms.Network,
        };
#endif
        #endregion //Private Methods

        #region Public APIs
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ctor2/*' />
        public SqlConnectionStringBuilder() : this(null)
        {
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ctorConnectionString/*' />
        public SqlConnectionStringBuilder(string connectionString) : base()
        {
            if (!string.IsNullOrEmpty(connectionString))
            {
                ConnectionString = connectionString;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Item/*' />
        public override object this[string keyword]
        {
            get => GetAt(GetIndex(keyword));
            set
            {
                if (value is not null)
                {
                    Keywords index = GetIndex(keyword);
                    switch (index)
                    {
                        case Keywords.ApplicationIntent:
                            ApplicationIntent = ConvertToApplicationIntent(keyword, value);
                            break;
                        case Keywords.ApplicationName:
                            ApplicationName = ConvertToString(value);
                            break;
                        case Keywords.AttachDBFilename:
                            AttachDBFilename = ConvertToString(value);
                            break;
                        case Keywords.CurrentLanguage:
                            CurrentLanguage = ConvertToString(value);
                            break;
                        case Keywords.DataSource:
                            DataSource = ConvertToString(value);
                            break;
                        case Keywords.FailoverPartner:
                            FailoverPartner = ConvertToString(value);
                            break;
                        case Keywords.InitialCatalog:
                            InitialCatalog = ConvertToString(value);
                            break;
                        case Keywords.Password:
                            Password = ConvertToString(value);
                            break;
                        case Keywords.UserID:
                            UserID = ConvertToString(value);
                            break;
                        case Keywords.TransactionBinding:
                            TransactionBinding = ConvertToString(value);
                            break;
                        case Keywords.TypeSystemVersion:
                            TypeSystemVersion = ConvertToString(value);
                            break;
                        case Keywords.WorkstationID:
                            WorkstationID = ConvertToString(value);
                            break;

                        case Keywords.CommandTimeout:
                            CommandTimeout = ConvertToInt32(value);
                            break;
                        case Keywords.ConnectTimeout:
                            ConnectTimeout = ConvertToInt32(value);
                            break;
                        case Keywords.LoadBalanceTimeout:
                            LoadBalanceTimeout = ConvertToInt32(value);
                            break;
                        case Keywords.IdleTimeout:
                            IdleTimeout = ConvertToInt32(value);
                            break;
                        case Keywords.MaxPoolSize:
                            MaxPoolSize = ConvertToInt32(value);
                            break;
                        case Keywords.MinPoolSize:
                            MinPoolSize = ConvertToInt32(value);
                            break;
                        case Keywords.PacketSize:
                            PacketSize = ConvertToInt32(value);
                            break;

                        case Keywords.IntegratedSecurity:
                            IntegratedSecurity = ConvertToIntegratedSecurity(value);
                            break;
                        case Keywords.Authentication:
                            Authentication = ConvertToAuthenticationType(keyword, value);
                            break;
                        case Keywords.IPAddressPreference:
                            IPAddressPreference = ConvertToIPAddressPreference(keyword, value);
                            break;
                        case Keywords.PoolBlockingPeriod:
                            PoolBlockingPeriod = ConvertToPoolBlockingPeriod(keyword, value);
                            break;
                        case Keywords.VectorTypeSupport:
                            VectorTypeSupport = ConvertToVectorTypeSupport(keyword, value);
                            break;
                        case Keywords.Encrypt:
                            Encrypt = ConvertToSqlConnectionEncryptOption(keyword, value);
                            break;
                        case Keywords.HostNameInCertificate:
                            HostNameInCertificate = ConvertToString(value);
                            break;
                        case Keywords.ServerCertificate:
                            ServerCertificate = ConvertToString(value);
                            break;
                        case Keywords.TrustServerCertificate:
                            TrustServerCertificate = ConvertToBoolean(value);
                            break;
                        case Keywords.Enlist:
                            Enlist = ConvertToBoolean(value);
                            break;
                        case Keywords.MultipleActiveResultSets:
                            MultipleActiveResultSets = ConvertToBoolean(value);
                            break;
                        case Keywords.MultiSubnetFailover:
                            MultiSubnetFailover = ConvertToBoolean(value);
                            break;
                        case Keywords.PersistSecurityInfo:
                            PersistSecurityInfo = ConvertToBoolean(value);
                            break;
                        case Keywords.Pooling:
                            Pooling = ConvertToBoolean(value);
                            break;
                        case Keywords.Replication:
                            Replication = ConvertToBoolean(value);
                            break;
                        case Keywords.UserInstance:
                            UserInstance = ConvertToBoolean(value);
                            break;
                        case Keywords.ConnectRetryCount:
                            ConnectRetryCount = ConvertToInt32(value);
                            break;
                        case Keywords.ConnectRetryInterval:
                            ConnectRetryInterval = ConvertToInt32(value);
                            break;
                        case Keywords.ServerSPN:
                            ServerSPN = ConvertToString(value);
                            break;
                        case Keywords.FailoverPartnerSPN:
                            FailoverPartnerSPN = ConvertToString(value);
                            break;
                        case Keywords.ContextConnection:
                            if (ConvertToBoolean(value))
                            {
                                throw SQL.ContextConnectionIsUnsupported();
                            }
                            break;
#if NETFRAMEWORK
#pragma warning disable 618 // Obsolete properties
                        case Keywords.ConnectionReset:
                            ConnectionReset = ConvertToBoolean(value);
                            break;
#pragma warning restore 618
                        case Keywords.NetworkLibrary:
                            NetworkLibrary = ConvertToString(value);
                            break;
                        case Keywords.TransparentNetworkIPResolution:
#pragma warning disable 618 // Obsolete properties
                            TransparentNetworkIPResolution = ConvertToBoolean(value);
#pragma warning restore 618
                            break;
#endif
                        default:
                            Debug.Fail("unexpected keyword");
                            throw UnsupportedKeyword(keyword);
                    }
                }
                else
                {
                    Remove(keyword);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ApplicationIntent/*' />
        [DisplayName(DbConnectionStringKeywords.ApplicationIntent)]
        [ResCategory(nameof(Strings.DataCategory_Initialization))]
        [ResDescription(nameof(Strings.DbConnectionString_ApplicationIntent))]
        [RefreshProperties(RefreshProperties.All)]
        public ApplicationIntent ApplicationIntent
        {
            get => _applicationIntent;
            set
            {
                if (!DbConnectionStringUtilities.IsValidApplicationIntentValue(value))
                {
                    throw ADP.InvalidEnumerationValue(typeof(ApplicationIntent), (int)value);
                }

                SetApplicationIntentValue(value);
                _applicationIntent = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ApplicationName/*' />
        [DisplayName(DbConnectionStringKeywords.ApplicationName)]
        [ResCategory(nameof(Strings.DataCategory_Context))]
        [ResDescription(nameof(Strings.DbConnectionString_ApplicationName))]
        [RefreshProperties(RefreshProperties.All)]
        public string ApplicationName
        {
            get => MaterializeSlice(ref _applicationNameSlice, ref _applicationName);
            set
            {
                SetValue(DbConnectionStringKeywords.ApplicationName, value);
                _applicationNameSlice = 0;
                _applicationName = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/AttachDBFilename/*' />
        [DisplayName(DbConnectionStringKeywords.AttachDbFilename)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_AttachDBFilename))]
        [Editor("System.Windows.Forms.Design.FileNameEditor, System.Design, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a", "System.Drawing.Design.UITypeEditor, System.Drawing, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
        [RefreshProperties(RefreshProperties.All)]
        public string AttachDBFilename
        {
            get => _attachDBFilename;
            set
            {
                SetValue(DbConnectionStringKeywords.AttachDbFilename, value);
                _attachDBFilename = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/CommandTimeout/*' />
        [DisplayName(DbConnectionStringKeywords.CommandTimeout)]
        [ResCategory(nameof(Strings.DataCategory_Initialization))]
        [ResDescription(nameof(Strings.DbCommand_CommandTimeout))]
        [RefreshProperties(RefreshProperties.All)]
        public int CommandTimeout
        {
            get => _commandTimeout;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.CommandTimeout);
                }
                SetValue(DbConnectionStringKeywords.CommandTimeout, value);
                _commandTimeout = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ConnectTimeout/*' />
        [DisplayName(DbConnectionStringKeywords.ConnectTimeout)]
        [ResCategory(nameof(Strings.DataCategory_Initialization))]
        [ResDescription(nameof(Strings.DbConnectionString_ConnectTimeout))]
        [RefreshProperties(RefreshProperties.All)]
        public int ConnectTimeout
        {
            get => _connectTimeout;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.ConnectTimeout);
                }
                SetValue(DbConnectionStringKeywords.ConnectTimeout, value);
                _connectTimeout = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/CurrentLanguage/*' />
        [DisplayName(DbConnectionStringKeywords.CurrentLanguage)]
        [ResCategory(nameof(Strings.DataCategory_Initialization))]
        [ResDescription(nameof(Strings.DbConnectionString_CurrentLanguage))]
        [RefreshProperties(RefreshProperties.All)]
        public string CurrentLanguage
        {
            get => _currentLanguage;
            set
            {
                SetValue(DbConnectionStringKeywords.CurrentLanguage, value);
                _currentLanguage = value;
            }
        }
        #endregion
    }
}
