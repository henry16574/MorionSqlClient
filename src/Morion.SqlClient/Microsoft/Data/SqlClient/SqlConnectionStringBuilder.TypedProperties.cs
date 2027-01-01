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
    public sealed partial class SqlConnectionStringBuilder
    {
        #region Public APIs

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/DataSource/*' />
        [DisplayName(DbConnectionStringKeywords.DataSource)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_DataSource))]
        [RefreshProperties(RefreshProperties.All)]
        public string DataSource
        {
            get => MaterializeSlice(ref _dataSourceSlice, ref _dataSource);
            set
            {
                SetValue(DbConnectionStringKeywords.DataSource, value);
                _dataSourceSlice = 0;
                _dataSource = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ServerSPN/*' />
        [DisplayName(DbConnectionStringKeywords.ServerSpn)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_ServerSPN))]
        [RefreshProperties(RefreshProperties.All)]
        public string ServerSPN
        {
            get => _serverSPN;
            set
            {
                SetValue(DbConnectionStringKeywords.ServerSpn, value);
                _serverSPN = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Encrypt/*' />
        [DisplayName(DbConnectionStringKeywords.Encrypt)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_Encrypt))]
        [RefreshProperties(RefreshProperties.All)]
        public SqlConnectionEncryptOption Encrypt
        {
            get => _encrypt;
            set
            {
                SqlConnectionEncryptOption newValue = value ?? DbConnectionStringDefaults.Encrypt;
                SetSqlConnectionEncryptionValue(newValue);
                _encrypt = newValue;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/HostNameInCertificate/*' />
        [DisplayName(DbConnectionStringKeywords.HostNameInCertificate)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_HostNameInCertificate))]
        [RefreshProperties(RefreshProperties.All)]
        public string HostNameInCertificate
        {
            get => _hostNameInCertificate;
            set
            {
                SetValue(DbConnectionStringKeywords.HostNameInCertificate, value);
                _hostNameInCertificate = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ServerCertificate/*' />
        [DisplayName(DbConnectionStringKeywords.ServerCertificate)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_ServerCertificate))]
        [RefreshProperties(RefreshProperties.All)]
        public string ServerCertificate
        {
            get => _serverCertificate;
            set
            {
                SetValue(DbConnectionStringKeywords.ServerCertificate, value);
                _serverCertificate = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/IPAddressPreference/*' />
        [DisplayName(DbConnectionStringKeywords.IpAddressPreference)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.TCE_DbConnectionString_IPAddressPreference))]
        [RefreshProperties(RefreshProperties.All)]
        public SqlConnectionIPAddressPreference IPAddressPreference
        {
            get => _ipAddressPreference;
            set
            {
                if (!IpAddressPreferenceUtilities.IsValidIPAddressPreference(value))
                {
                    throw ADP.InvalidEnumerationValue(typeof(SqlConnectionIPAddressPreference), (int)value);
                }

                SetIPAddressPreferenceValue(value);
                _ipAddressPreference = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/TrustServerCertificate/*' />
        [DisplayName(DbConnectionStringKeywords.TrustServerCertificate)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_TrustServerCertificate))]
        [RefreshProperties(RefreshProperties.All)]
        public bool TrustServerCertificate
        {
            get => _trustServerCertificate;
            set
            {
                SetValue(DbConnectionStringKeywords.TrustServerCertificate, value);
                _trustServerCertificate = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Enlist/*' />
        [DisplayName(DbConnectionStringKeywords.Enlist)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_Enlist))]
        [RefreshProperties(RefreshProperties.All)]
        public bool Enlist
        {
            get => _enlist;
            set
            {
                SetValue(DbConnectionStringKeywords.Enlist, value);
                _enlist = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/FailoverPartner/*' />
        [DisplayName(DbConnectionStringKeywords.FailoverPartner)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_FailoverPartner))]
        [RefreshProperties(RefreshProperties.All)]
        public string FailoverPartner
        {
            get => _failoverPartner;
            set
            {
                SetValue(DbConnectionStringKeywords.FailoverPartner, value);
                _failoverPartner = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/FailoverPartnerSPN/*' />
        [DisplayName(DbConnectionStringKeywords.FailoverPartnerSpn)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_FailoverPartnerSPN))]
        [RefreshProperties(RefreshProperties.All)]
        public string FailoverPartnerSPN
        {
            get => _failoverPartnerSPN;
            set
            {
                SetValue(DbConnectionStringKeywords.FailoverPartnerSpn, value);
                _failoverPartnerSPN = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/InitialCatalog/*' />
        [DisplayName(DbConnectionStringKeywords.InitialCatalog)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_InitialCatalog))]
        [RefreshProperties(RefreshProperties.All)]
        public string InitialCatalog
        {
            get => MaterializeSlice(ref _initialCatalogSlice, ref _initialCatalog);
            set
            {
                SetValue(DbConnectionStringKeywords.InitialCatalog, value);
                _initialCatalogSlice = 0;
                _initialCatalog = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/IntegratedSecurity/*' />
        [DisplayName(DbConnectionStringKeywords.IntegratedSecurity)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_IntegratedSecurity))]
        [RefreshProperties(RefreshProperties.All)]
        public bool IntegratedSecurity
        {
            get => _integratedSecurity;
            set
            {
                SetValue(DbConnectionStringKeywords.IntegratedSecurity, value);
                _integratedSecurity = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Authentication/*' />
        [DisplayName(DbConnectionStringKeywords.Authentication)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_Authentication))]
        [RefreshProperties(RefreshProperties.All)]
        public SqlAuthenticationMethod Authentication
        {
            get => _authentication;
            set
            {
                if (!DbConnectionStringUtilities.IsValidAuthenticationTypeValue(value))
                {
                    throw ADP.InvalidEnumerationValue(typeof(SqlAuthenticationMethod), (int)value);
                }

                SetAuthenticationValue(value);
                _authentication = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/LoadBalanceTimeout/*' />
        [DisplayName(DbConnectionStringKeywords.LoadBalanceTimeout)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_LoadBalanceTimeout))]
        [RefreshProperties(RefreshProperties.All)]
        public int LoadBalanceTimeout
        {
            get => _loadBalanceTimeout;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.LoadBalanceTimeout);
                }
                SetValue(DbConnectionStringKeywords.LoadBalanceTimeout, value);
                _loadBalanceTimeout = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/IdleTimeout/*' />
        [DisplayName(DbConnectionStringKeywords.IdleTimeout)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_IdleTimeout))]
        [RefreshProperties(RefreshProperties.All)]
        public int IdleTimeout
        {
            get => _idleTimeout;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.IdleTimeout);
                }
                SetValue(DbConnectionStringKeywords.IdleTimeout, value);
                _idleTimeout = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/MaxPoolSize/*' />
        [DisplayName(DbConnectionStringKeywords.MaxPoolSize)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_MaxPoolSize))]
        [RefreshProperties(RefreshProperties.All)]
        public int MaxPoolSize
        {
            get => _maxPoolSize;
            set
            {
                if (value < 1)
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.MaxPoolSize);
                }
                SetValue(DbConnectionStringKeywords.MaxPoolSize, value);
                _maxPoolSize = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ConnectRetryCount/*' />
        [DisplayName(DbConnectionStringKeywords.ConnectRetryCount)]
        [ResCategory(nameof(Strings.DataCategory_ConnectionResiliency))]
        [ResDescription(nameof(Strings.DbConnectionString_ConnectRetryCount))]
        [RefreshProperties(RefreshProperties.All)]
        public int ConnectRetryCount
        {
            get => _connectRetryCount;
            set
            {
                if ((value < 0) || (value > 255))
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.ConnectRetryCount);
                }
                SetValue(DbConnectionStringKeywords.ConnectRetryCount, value);
                _connectRetryCount = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ConnectRetryInterval/*' />
        [DisplayName(DbConnectionStringKeywords.ConnectRetryInterval)]
        [ResCategory(nameof(Strings.DataCategory_ConnectionResiliency))]
        [ResDescription(nameof(Strings.DbConnectionString_ConnectRetryInterval))]
        [RefreshProperties(RefreshProperties.All)]
        public int ConnectRetryInterval
        {
            get => _connectRetryInterval;
            set
            {
                if ((value < 1) || (value > 60))
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.ConnectRetryInterval);
                }
                SetValue(DbConnectionStringKeywords.ConnectRetryInterval, value);
                _connectRetryInterval = value;
            }
        }


        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/MinPoolSize/*' />
        [DisplayName(DbConnectionStringKeywords.MinPoolSize)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_MinPoolSize))]
        [RefreshProperties(RefreshProperties.All)]
        public int MinPoolSize
        {
            get => _minPoolSize;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.MinPoolSize);
                }
                SetValue(DbConnectionStringKeywords.MinPoolSize, value);
                _minPoolSize = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/MultipleActiveResultSets/*' />
        [DisplayName(DbConnectionStringKeywords.MultipleActiveResultSets)]
        [ResCategory(nameof(Strings.DataCategory_Advanced))]
        [ResDescription(nameof(Strings.DbConnectionString_MultipleActiveResultSets))]
        [RefreshProperties(RefreshProperties.All)]
        public bool MultipleActiveResultSets
        {
            get => _multipleActiveResultSets;
            set
            {
                SetValue(DbConnectionStringKeywords.MultipleActiveResultSets, value);
                _multipleActiveResultSets = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/MultiSubnetFailover/*' />
        [SuppressMessage("Microsoft.Naming", "CA1704:IdentifiersShouldBeSpelledCorrectly", Justification = "Reviewed and Approved by UE")]
        [DisplayName(DbConnectionStringKeywords.MultiSubnetFailover)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_MultiSubnetFailover))]
        [RefreshProperties(RefreshProperties.All)]
        public bool MultiSubnetFailover
        {
            get => _multiSubnetFailover;
            set
            {
                SetValue(DbConnectionStringKeywords.MultiSubnetFailover, value);
                _multiSubnetFailover = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/PacketSize/*' />
        [DisplayName(DbConnectionStringKeywords.PacketSize)]
        [ResCategory(nameof(Strings.DataCategory_Advanced))]
        [ResDescription(nameof(Strings.DbConnectionString_PacketSize))]
        [RefreshProperties(RefreshProperties.All)]
        public int PacketSize
        {
            get => _packetSize;
            set
            {
                if ((value < TdsEnums.MIN_PACKET_SIZE) || (TdsEnums.MAX_PACKET_SIZE < value))
                {
                    throw SQL.InvalidPacketSizeValue();
                }
                SetValue(DbConnectionStringKeywords.PacketSize, value);
                _packetSize = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Password/*' />
        [DisplayName(DbConnectionStringKeywords.Password)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_Password))]
        [PasswordPropertyText(true)]
        [RefreshProperties(RefreshProperties.All)]
        public string Password
        {
            get => _password;
            set
            {
                SetValue(DbConnectionStringKeywords.Password, value);
                _password = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/PersistSecurityInfo/*' />
        [DisplayName(DbConnectionStringKeywords.PersistSecurityInfo)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_PersistSecurityInfo))]
        [RefreshProperties(RefreshProperties.All)]
        public bool PersistSecurityInfo
        {
            get => _persistSecurityInfo;
            set
            {
                SetValue(DbConnectionStringKeywords.PersistSecurityInfo, value);
                _persistSecurityInfo = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/PoolBlockingPeriod/*' />
        [DisplayName(DbConnectionStringKeywords.PoolBlockingPeriod)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_PoolBlockingPeriod))]
        [RefreshProperties(RefreshProperties.All)]
        public PoolBlockingPeriod PoolBlockingPeriod
        {
            get => _poolBlockingPeriod;
            set
            {
                if (!PoolBlockingUtilities.IsValidPoolBlockingPeriodValue(value))
                {
                    throw ADP.InvalidEnumerationValue(typeof(PoolBlockingPeriod), (int)value);
                }

                SetPoolBlockingPeriodValue(value);
                _poolBlockingPeriod = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/VectorTypeSupport/*' />
        [DisplayName(DbConnectionStringKeywords.VectorTypeSupport)]
        [ResCategory(nameof(Strings.DataCategory_Advanced))]
        [ResDescription(nameof(Strings.DbConnectionString_VectorTypeSupport))]
        [RefreshProperties(RefreshProperties.All)]
        public SqlVectorTypeSupport VectorTypeSupport
        {
            get => _vectorTypeSupport;
            set
            {
                if (!VectorTypeSupportUtilities.IsValidVectorTypeSupportValue(value))
                {
                    throw ADP.InvalidEnumerationValue(typeof(SqlVectorTypeSupport), (int)value);
                }

                SetVectorTypeSupportValue(value);
                _vectorTypeSupport = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Pooling/*' />
        [DisplayName(DbConnectionStringKeywords.Pooling)]
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_Pooling))]
        [RefreshProperties(RefreshProperties.All)]
        public bool Pooling
        {
            get => _pooling;
            set
            {
                SetValue(DbConnectionStringKeywords.Pooling, value);
                _pooling = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Replication/*' />
        [DisplayName(DbConnectionStringKeywords.Replication)]
        [ResCategory(nameof(Strings.DataCategory_Replication))]
        [ResDescription(nameof(Strings.DbConnectionString_Replication))]
        [RefreshProperties(RefreshProperties.All)]
        public bool Replication
        {
            get => _replication;
            set
            {
                SetValue(DbConnectionStringKeywords.Replication, value);
                _replication = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/TransactionBinding/*' />
        [DisplayName(DbConnectionStringKeywords.TransactionBinding)]
        [ResCategory(nameof(Strings.DataCategory_Advanced))]
        [ResDescription(nameof(Strings.DbConnectionString_TransactionBinding))]
        [RefreshProperties(RefreshProperties.All)]
        public string TransactionBinding
        {
            get => _transactionBinding;
            set
            {
                SetValue(DbConnectionStringKeywords.TransactionBinding, value);
                _transactionBinding = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/TypeSystemVersion/*' />
        [DisplayName(DbConnectionStringKeywords.TypeSystemVersion)]
        [ResCategory(nameof(Strings.DataCategory_Advanced))]
        [ResDescription(nameof(Strings.DbConnectionString_TypeSystemVersion))]
        [RefreshProperties(RefreshProperties.All)]
        public string TypeSystemVersion
        {
            get => _typeSystemVersion;
            set
            {
                SetValue(DbConnectionStringKeywords.TypeSystemVersion, value);
                _typeSystemVersion = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/UserID/*' />
        [DisplayName(DbConnectionStringKeywords.UserId)]
        [ResCategory(nameof(Strings.DataCategory_Security))]
        [ResDescription(nameof(Strings.DbConnectionString_UserID))]
        [RefreshProperties(RefreshProperties.All)]
        public string UserID
        {
            get => MaterializeSlice(ref _userIDSlice, ref _userID);
            set
            {
                SetValue(DbConnectionStringKeywords.UserId, value);
                _userIDSlice = 0;
                _userID = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/UserInstance/*' />
        [DisplayName(DbConnectionStringKeywords.UserInstance)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_UserInstance))]
        [RefreshProperties(RefreshProperties.All)]
        public bool UserInstance
        {
            get => _userInstance;
            set
            {
                SetValue(DbConnectionStringKeywords.UserInstance, value);
                _userInstance = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/WorkstationID/*' />
        [DisplayName(DbConnectionStringKeywords.WorkstationId)]
        [ResCategory(nameof(Strings.DataCategory_Context))]
        [ResDescription(nameof(Strings.DbConnectionString_WorkstationID))]
        [RefreshProperties(RefreshProperties.All)]
        public string WorkstationID
        {
            get => MaterializeSlice(ref _workstationIDSlice, ref _workstationID);
            set
            {
                SetValue(DbConnectionStringKeywords.WorkstationId, value);
                _workstationIDSlice = 0;
                _workstationID = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/IsFixedSize/*' />
        public override bool IsFixedSize => true;

        private static readonly ReadOnlyCollection<string> s_validKeywordsCollection = new(s_validKeywords);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Keys/*' />
        public override ICollection Keys => s_validKeywordsCollection;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Values/*' />
        public override ICollection Values
        {
            get
            {
                // written this way so if the ordering of Keywords & _validKeywords changes
                // this is one less place to maintain
                object[] values = new object[s_validKeywords.Length];
                for (int i = 0; i < values.Length; ++i)
                {
                    values[i] = GetAt((Keywords)i);
                }
                return new ReadOnlyCollection<object>(values);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Clear/*' />
        public override void Clear()
        {
            ResetSpecifiedKeywords();
            _cachedConnectionString = null;
#if NET
            BaseConnectionString(this) = null;
#endif
            base.Clear();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ContainsKey/*' />
        public override bool ContainsKey(string keyword)
        {
            ADP.CheckArgumentNull(keyword, nameof(keyword));
            return s_keywords.ContainsKey(keyword);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/Remove/*' />
        public override bool Remove(string keyword)
        {
            ADP.CheckArgumentNull(keyword, nameof(keyword));
            if (s_keywords.TryGetValue(keyword, out Keywords index))
            {
                if (IsKeywordSpecified(index))
                {
                    ClearKeywordSpecified(index);
                    Reset(index);
                    return true;
                }
            }
            return false;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ShouldSerialize/*' />
        public override bool ShouldSerialize(string keyword)
        {
            ADP.CheckArgumentNull(keyword, nameof(keyword));
            return s_keywords.TryGetValue(keyword, out Keywords index) && IsKeywordSpecified(index);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/TryGetValue/*' />
        public override bool TryGetValue(string keyword, out object value)
        {
            if (s_keywords.TryGetValue(keyword, out Keywords index))
            {
                value = GetAt(index);
                return true;
            }
            value = null;
            return false;
        }

#if NETFRAMEWORK
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/ConnectionReset/*' />
        [Browsable(false)]
        [DisplayName(DbConnectionStringKeywords.ConnectionReset)]
        [Obsolete("ConnectionReset has been deprecated. SqlConnection will ignore the 'connection reset' keyword and always reset the connection.")] // SQLPT 41700
        [ResCategory(nameof(Strings.DataCategory_Pooling))]
        [ResDescription(nameof(Strings.DbConnectionString_ConnectionReset))]
        [RefreshProperties(RefreshProperties.All)]
        public bool ConnectionReset
        {
            get => _connectionReset;
            set
            {
                SetValue(DbConnectionStringKeywords.ConnectionReset, value);
                _connectionReset = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/TransparentNetworkIPResolution/*' />
        [Obsolete("TransparentNetworkIPResolution has been deprecated and is only supported on .NET Framework. Use MultiSubnetFailover instead.")]
        [DisplayName(DbConnectionStringKeywords.TransparentNetworkIpResolution)]
        [ResCategory(nameof(Strings.DataCategory_Source))]
        [ResDescription(nameof(Strings.DbConnectionString_TransparentNetworkIPResolution))]
        [RefreshProperties(RefreshProperties.All)]
        public bool TransparentNetworkIPResolution
        {
            get => _transparentNetworkIPResolution;
            set
            {
                SetValue(DbConnectionStringKeywords.TransparentNetworkIpResolution, value);
                _transparentNetworkIPResolution = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnectionStringBuilder.xml' path='docs/members[@name="SqlConnectionStringBuilder"]/NetworkLibrary/*' />
        [DisplayName(DbConnectionStringKeywords.NetworkLibrary)]
        [ResCategory(nameof(Strings.DataCategory_Advanced))]
        [ResDescription(nameof(Strings.DbConnectionString_NetworkLibrary))]
        [RefreshProperties(RefreshProperties.All)]
        public string NetworkLibrary
        {
            get => _networkLibrary;
            set
            {
                if (value is not null)
                {
                    value = value.Trim().ToLower(CultureInfo.InvariantCulture) switch
                    {
                        SqlConnectionOptions.NETLIB.AppleTalk => SqlConnectionOptions.NETLIB.AppleTalk,
                        SqlConnectionOptions.NETLIB.BanyanVines => SqlConnectionOptions.NETLIB.BanyanVines,
                        SqlConnectionOptions.NETLIB.IPXSPX => SqlConnectionOptions.NETLIB.IPXSPX,
                        SqlConnectionOptions.NETLIB.Multiprotocol => SqlConnectionOptions.NETLIB.Multiprotocol,
                        SqlConnectionOptions.NETLIB.NamedPipes => SqlConnectionOptions.NETLIB.NamedPipes,
                        SqlConnectionOptions.NETLIB.SharedMemory => SqlConnectionOptions.NETLIB.SharedMemory,
                        SqlConnectionOptions.NETLIB.TCPIP => SqlConnectionOptions.NETLIB.TCPIP,
                        SqlConnectionOptions.NETLIB.VIA => SqlConnectionOptions.NETLIB.VIA,
                        _ => throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.NetworkLibrary),
                    };
                }
                SetValue(DbConnectionStringKeywords.NetworkLibrary, value);
                _networkLibrary = value;
            }
        }
#endif
        #endregion // Public APIs
    }
}
