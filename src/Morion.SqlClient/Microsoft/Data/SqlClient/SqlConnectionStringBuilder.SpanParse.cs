// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlConnectionStringBuilder : IDictionary, ICollection, IEnumerable
    {
        private ulong _specifiedKeywordsMask;
        private string? _cachedConnectionString;
        private string? _sourceCs;
        private uint _dataSourceSlice;
        private uint _initialCatalogSlice;
        private uint _applicationNameSlice;
        private uint _userIDSlice;
        private uint _workstationIDSlice;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint PackSlice(bool valueInScratch, int start, int length) =>
            (!valueInScratch && (uint)start <= 0xFFFFu && length > 0 && (uint)length <= 0xFFFFu)
                ? (((uint)start << 16) | (uint)length)
                : 0u;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string MaterializeSlice(ref uint slice, ref string backing)
        {
            uint s = slice;
            if (s != 0u)
            {
                string? src = _sourceCs;
                if (src is not null)
                {
                    backing = src.Substring((int)(s >> 16), (int)(s & 0xFFFFu));
                }
                slice = 0u;
            }
            return backing;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ReadOnlySpan<char> GetSliceOrString(uint slice, string backing)
        {
            if (slice != 0u && _sourceCs is string src)
            {
                return src.AsSpan((int)(slice >> 16), (int)(slice & 0xFFFFu));
            }
            return backing.AsSpan();
        }

#if NET
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_connectionString")]
        private static extern ref string? BaseConnectionString(DbConnectionStringBuilder builder);

        private static readonly FrozenDictionary<string, Keywords>.AlternateLookup<ReadOnlySpan<char>> s_keywordsSpanLookup =
            s_keywords.GetAlternateLookup<ReadOnlySpan<char>>();
#endif

        /// <summary>
        /// Gets or sets the connection string associated with the <see cref="SqlConnectionStringBuilder"/>.
        /// Uses zero-allocation span parsing and <see cref="ValueStringBuilder"/> serialization.
        /// </summary>
        public new string ConnectionString
        {
            get
            {
                string? cached = _cachedConnectionString;
                if (cached is not null)
                {
                    return cached;
                }

                string built = BuildConnectionString();
                _cachedConnectionString = built;
#if NET
                BaseConnectionString(this) = built;
#endif
                return built;
            }
            set
            {
                ulong previousMask = _specifiedKeywordsMask;
                string? previousConnectionString = null;
                if (previousMask != 0 && !string.IsNullOrEmpty(value))
                {
                    try
                    {
                        previousConnectionString = _cachedConnectionString ?? BuildConnectionString();
                    }
                    catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                    {
                        previousConnectionString = null;
                    }
                }
                try
                {
                    ResetSpecifiedKeywords();
                    _cachedConnectionString = null;
#if NET
                    BaseConnectionString(this) = null;
#endif
                    if (!string.IsNullOrEmpty(value))
                    {
                        _sourceCs = value;
                        ParseConnectionStringSpan(value.AsSpan());
                    }
                    else
                    {
                        _sourceCs = null;
                    }
                }
                catch
                {
                    ResetSpecifiedKeywords();
                    _cachedConnectionString = null;
#if NET
                    BaseConnectionString(this) = null;
#endif
                    if (!string.IsNullOrEmpty(previousConnectionString))
                    {
                        try
                        {
                            _sourceCs = previousConnectionString;
                            ParseConnectionStringSpan(previousConnectionString.AsSpan());
                            if (_specifiedKeywordsMask == previousMask)
                            {
                                _cachedConnectionString = previousConnectionString;
#if NET
                                BaseConnectionString(this) = previousConnectionString;
#endif
                            }
                            else
                            {
                                // Re-apply empty string for keys whose unquoted empty form cleared their bit
                                // (e.g., ApplicationName="", TypeSystemVersion="", TransactionBinding="").
                                ulong droppedMask = previousMask & ~_specifiedKeywordsMask;
                                while (droppedMask != 0)
                                {
                                    int bit = BitOperations.TrailingZeroCount(droppedMask);
                                    droppedMask &= droppedMask - 1;
                                    ApplyParsedKeyword((Keywords)bit, ReadOnlySpan<char>.Empty, valueInScratch: false, valueStart: 0, valueLength: 0);
                                }
                                _cachedConnectionString = null;
                            }
                        }
                        catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                        {
                            ResetSpecifiedKeywords();
                            _sourceCs = null;
                            _cachedConnectionString = null;
#if NET
                            BaseConnectionString(this) = null;
#endif
                        }
                    }
                    throw;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkKeywordSpecified(Keywords index)
        {
            _specifiedKeywordsMask |= 1UL << (int)index;
            _cachedConnectionString = null;
#if NET
            BaseConnectionString(this) = null;
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ClearKeywordSpecified(Keywords index)
        {
            _specifiedKeywordsMask &= ~(1UL << (int)index);
            _cachedConnectionString = null;
#if NET
            BaseConnectionString(this) = null;
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsKeywordSpecified(Keywords index) =>
            (_specifiedKeywordsMask & (1UL << (int)index)) != 0;

        private void ResetSpecifiedKeywords()
        {
            ulong mask = _specifiedKeywordsMask;
            _specifiedKeywordsMask = 0;
            _sourceCs = null;
            _dataSourceSlice = 0;
            _initialCatalogSlice = 0;
            _applicationNameSlice = 0;
            _userIDSlice = 0;
            _workstationIDSlice = 0;
            while (mask != 0)
            {
                int bit = BitOperations.TrailingZeroCount(mask);
                Reset((Keywords)bit);
                mask &= mask - 1;
            }
        }

        private void ParseConnectionStringSpan(ReadOnlySpan<char> input)
        {
            var parser = new ConnectionStringSpanParser(input, stackalloc char[64], stackalloc char[128]);
            try
            {
                while (parser.TryReadNext())
                {
                    ReadOnlySpan<char> key = parser.CurrentKey;
                    ReadOnlySpan<char> value = parser.CurrentValue;
                    bool hasValue = parser.HasValue;
#if NET
                    if (!s_keywordsSpanLookup.TryGetValue(key, out Keywords index))
                    {
                        throw UnsupportedKeyword(new string(key));
                    }
#else
                    string keyStr = new string(key);
                    if (!s_keywords.TryGetValue(keyStr, out Keywords index))
                    {
                        throw UnsupportedKeyword(keyStr);
                    }
#endif
                    if (hasValue)
                    {
                        ApplyParsedKeyword(index, value, parser.ValueInScratch, parser.ValueStart, parser.ValueLength);
                    }
                    else
                    {
                        Reset(index);
                        ClearKeywordSpecified(index);
                    }
                }
            }
            finally
            {
                parser.Dispose();
            }
        }

        private void ApplyParsedKeyword(Keywords index, ReadOnlySpan<char> value, bool valueInScratch, int valueStart, int valueLength)
        {
            switch (index)
            {
                case Keywords.ApplicationIntent:
                    _applicationIntent = DbConnectionStringUtilities.ConvertToApplicationIntent(DbConnectionStringKeywords.ApplicationIntent, value);
                    break;
                case Keywords.ApplicationName:
                {
                    uint slice = PackSlice(valueInScratch, valueStart, valueLength);
                    _applicationNameSlice = slice;
                    if (slice == 0u) _applicationName = value.IsEmpty ? string.Empty : new string(value);
                    break;
                }
                case Keywords.AttachDBFilename:
                    _attachDBFilename = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.Authentication:
                    _authentication = DbConnectionStringUtilities.ConvertToAuthenticationType(DbConnectionStringKeywords.Authentication, value);
                    break;
                case Keywords.CommandTimeout:
                    _commandTimeout = ValidateCommandTimeout(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.ConnectRetryCount:
                    _connectRetryCount = ValidateConnectRetryCount(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.ConnectRetryInterval:
                    _connectRetryInterval = ValidateConnectRetryInterval(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.ConnectTimeout:
                    _connectTimeout = ValidateConnectTimeout(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.CurrentLanguage:
                    _currentLanguage = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.DataSource:
                {
                    uint slice = PackSlice(valueInScratch, valueStart, valueLength);
                    _dataSourceSlice = slice;
                    if (slice == 0u) _dataSource = value.IsEmpty ? string.Empty : new string(value);
                    break;
                }
                case Keywords.Encrypt:
                    if (!SqlConnectionEncryptOption.TryParse(value, out SqlConnectionEncryptOption? enc))
                    {
                        throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.Encrypt);
                    }
                    _encrypt = enc;
                    break;
                case Keywords.Enlist:
                    _enlist = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.FailoverPartner:
                    _failoverPartner = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.FailoverPartnerSPN:
                    _failoverPartnerSPN = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.HostNameInCertificate:
                    _hostNameInCertificate = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.IdleTimeout:
                    _idleTimeout = ValidateIdleTimeout(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.InitialCatalog:
                {
                    uint slice = PackSlice(valueInScratch, valueStart, valueLength);
                    _initialCatalogSlice = slice;
                    if (slice == 0u) _initialCatalog = value.IsEmpty ? string.Empty : new string(value);
                    break;
                }
                case Keywords.IntegratedSecurity:
                    _integratedSecurity = DbConnectionStringUtilities.ConvertToIntegratedSecurity(value);
                    break;
                case Keywords.IPAddressPreference:
                    _ipAddressPreference = IpAddressPreferenceUtilities.ConvertToIPAddressPreference(DbConnectionStringKeywords.IpAddressPreference, new string(value));
                    break;
                case Keywords.LoadBalanceTimeout:
                    _loadBalanceTimeout = ValidateLoadBalanceTimeout(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.MaxPoolSize:
                    _maxPoolSize = ValidateMaxPoolSize(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.MinPoolSize:
                    _minPoolSize = ValidateMinPoolSize(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.MultipleActiveResultSets:
                    _multipleActiveResultSets = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.MultiSubnetFailover:
                    _multiSubnetFailover = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.PacketSize:
                    _packetSize = ValidatePacketSize(DbConnectionStringUtilities.ConvertToInt32(value));
                    break;
                case Keywords.Password:
                    _password = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.PersistSecurityInfo:
                    _persistSecurityInfo = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.PoolBlockingPeriod:
                    _poolBlockingPeriod = PoolBlockingUtilities.ConvertToPoolBlockingPeriod(DbConnectionStringKeywords.PoolBlockingPeriod, new string(value));
                    break;
                case Keywords.Pooling:
                    _pooling = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.Replication:
                    _replication = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.ServerCertificate:
                    _serverCertificate = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.ServerSPN:
                    _serverSPN = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.TransactionBinding:
                    _transactionBinding = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.TrustServerCertificate:
                    _trustServerCertificate = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.TypeSystemVersion:
                    _typeSystemVersion = value.IsEmpty ? string.Empty : new string(value);
                    break;
                case Keywords.UserID:
                {
                    uint slice = PackSlice(valueInScratch, valueStart, valueLength);
                    _userIDSlice = slice;
                    if (slice == 0u) _userID = value.IsEmpty ? string.Empty : new string(value);
                    break;
                }
                case Keywords.UserInstance:
                    _userInstance = DbConnectionStringUtilities.ConvertToBoolean(value);
                    break;
                case Keywords.VectorTypeSupport:
                    _vectorTypeSupport = VectorTypeSupportUtilities.ConvertToVectorTypeSupport(DbConnectionStringKeywords.VectorTypeSupport, new string(value));
                    break;
                case Keywords.WorkstationID:
                {
                    uint slice = PackSlice(valueInScratch, valueStart, valueLength);
                    _workstationIDSlice = slice;
                    if (slice == 0u) _workstationID = value.IsEmpty ? string.Empty : new string(value);
                    break;
                }
                case Keywords.ContextConnection:
                    if (DbConnectionStringUtilities.ConvertToBoolean(value))
                    {
                        throw SQL.ContextConnectionIsUnsupported();
                    }
                    return;
                default:
                    throw UnsupportedKeyword(s_validKeywords[(int)index]);
            }

            MarkKeywordSpecified(index);
        }

        private string BuildConnectionString()
        {
            ulong mask = _specifiedKeywordsMask;
            if (mask == 0)
            {
                return string.Empty;
            }

            var sb = new ValueStringBuilder(stackalloc char[256]);
            try
            {
                bool first = true;
                for (int i = 0; i < s_validKeywords.Length; i++)
                {
                    if ((mask & (1UL << i)) == 0)
                    {
                        continue;
                    }

                    Keywords kw = (Keywords)i;
                    ReadOnlySpan<char> rawVal = FormatKeywordValue(kw, out int intVal, out bool isInt, out bool hasValue);
                    if (!isInt && !hasValue)
                    {
                        continue;
                    }

                    if (!first)
                    {
                        sb.Append(';');
                    }
                    first = false;

                    string key = s_validKeywords[i];
                    AppendEscapedKey(ref sb, key);
                    sb.Append('=');

                    if (isInt)
                    {
                        sb.AppendInt32(intVal);
                    }
                    else
                    {
                        AppendEscapedValue(ref sb, rawVal);
                    }
                }

                return sb.ToStringAndDispose();
            }
            catch
            {
                sb.Dispose();
                throw;
            }
        }

        private ReadOnlySpan<char> FormatKeywordValue(Keywords index, out int intVal, out bool isInt, out bool hasValue)
        {
            isInt = false;
            intVal = 0;
            hasValue = true;
            switch (index)
            {
                case Keywords.DataSource: return GetSliceOrString(_dataSourceSlice, _dataSource);
                case Keywords.FailoverPartner: return _failoverPartner;
                case Keywords.AttachDBFilename: return _attachDBFilename;
                case Keywords.InitialCatalog: return GetSliceOrString(_initialCatalogSlice, _initialCatalog);
                case Keywords.IntegratedSecurity: return _integratedSecurity ? "True" : "False";
                case Keywords.PersistSecurityInfo: return _persistSecurityInfo ? "True" : "False";
                case Keywords.UserID: return GetSliceOrString(_userIDSlice, _userID);
                case Keywords.Password: return _password;
                case Keywords.Enlist: return _enlist ? "True" : "False";
                case Keywords.Pooling: return _pooling ? "True" : "False";
                case Keywords.MinPoolSize: isInt = true; intVal = _minPoolSize; hasValue = false; return default;
                case Keywords.MaxPoolSize: isInt = true; intVal = _maxPoolSize; hasValue = false; return default;
                case Keywords.PoolBlockingPeriod: return PoolBlockingUtilities.PoolBlockingPeriodToString(_poolBlockingPeriod);
                case Keywords.MultipleActiveResultSets: return _multipleActiveResultSets ? "True" : "False";
                case Keywords.Replication: return _replication ? "True" : "False";
                case Keywords.ConnectTimeout: isInt = true; intVal = _connectTimeout; hasValue = false; return default;
                case Keywords.Encrypt: return _encrypt.ToString();
                case Keywords.HostNameInCertificate: return _hostNameInCertificate;
                case Keywords.ServerCertificate: return _serverCertificate;
                case Keywords.TrustServerCertificate: return _trustServerCertificate ? "True" : "False";
                case Keywords.LoadBalanceTimeout: isInt = true; intVal = _loadBalanceTimeout; hasValue = false; return default;
                case Keywords.IdleTimeout: isInt = true; intVal = _idleTimeout; hasValue = false; return default;
                case Keywords.PacketSize: isInt = true; intVal = _packetSize; hasValue = false; return default;
                case Keywords.TypeSystemVersion: return _typeSystemVersion;
                case Keywords.Authentication: return DbConnectionStringUtilities.AuthenticationTypeToString(_authentication);
                case Keywords.ApplicationName: return GetSliceOrString(_applicationNameSlice, _applicationName);
                case Keywords.CurrentLanguage: return _currentLanguage;
                case Keywords.WorkstationID: return GetSliceOrString(_workstationIDSlice, _workstationID);
                case Keywords.UserInstance: return _userInstance ? "True" : "False";
                case Keywords.TransactionBinding: return _transactionBinding;
                case Keywords.ApplicationIntent: return DbConnectionStringUtilities.ApplicationIntentToString(_applicationIntent);
                case Keywords.MultiSubnetFailover: return _multiSubnetFailover ? "True" : "False";
                case Keywords.ConnectRetryCount: isInt = true; intVal = _connectRetryCount; hasValue = false; return default;
                case Keywords.ConnectRetryInterval: isInt = true; intVal = _connectRetryInterval; hasValue = false; return default;
                case Keywords.CommandTimeout: isInt = true; intVal = _commandTimeout; hasValue = false; return default;
                case Keywords.IPAddressPreference: return IpAddressPreferenceUtilities.IPAddressPreferenceToString(_ipAddressPreference);
                case Keywords.ServerSPN: return _serverSPN;
                case Keywords.FailoverPartnerSPN: return _failoverPartnerSPN;
                case Keywords.VectorTypeSupport: return VectorTypeSupportUtilities.VectorTypeSupportToString(_vectorTypeSupport);
                default: hasValue = false; return default;
            }
        }

        private static void AppendEscapedKey(ref ValueStringBuilder sb, string key)
        {
            if (key.Contains('='))
            {
                foreach (char c in key)
                {
                    sb.Append(c);
                    if (c == '=') sb.Append('=');
                }
            }
            else
            {
                sb.Append(key);
            }
        }

        private static void AppendEscapedValue(ref ValueStringBuilder sb, ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return;
            }

            if (value.Contains('\0'))
            {
                throw ADP.ConnectionStringSyntax(0);
            }

            // Mirror DbConnectionStringBuilder.AppendKeyValuePair quoting semantics, also quoting
            // leading/trailing Unicode whitespace and embedded control characters so round-trips stay exact.
            bool needsQuote = char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[value.Length - 1]);
            if (!needsQuote)
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    if (c is ';' or '=' or '\'' or '"' || char.IsControl(c))
                    {
                        needsQuote = true;
                        break;
                    }
                }
            }
            if (!needsQuote)
            {
                sb.Append(value);
                return;
            }

            bool hasDoubleQuote = value.Contains('"');
            bool hasSingleQuote = value.Contains('\'');
            if (!hasDoubleQuote)
            {
                sb.Append('"');
                sb.Append(value);
                sb.Append('"');
            }
            else if (!hasSingleQuote)
            {
                sb.Append('\'');
                sb.Append(value);
                sb.Append('\'');
            }
            else
            {
                sb.Append('"');
                foreach (char c in value)
                {
                    sb.Append(c);
                    if (c == '"') sb.Append('"');
                }
                sb.Append('"');
            }
        }

        private static int ValidateCommandTimeout(int value)
        {
            if (value < 0) throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.CommandTimeout);
            return value;
        }

        private static int ValidateConnectTimeout(int value)
        {
            if (value < 0) throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.ConnectTimeout);
            return value;
        }

        private static int ValidateConnectRetryCount(int value)
        {
            if (value < 0 || value > 255) throw ADP.InvalidConnectRetryCountValue();
            return value;
        }

        private static int ValidateConnectRetryInterval(int value)
        {
            if (value < 1 || value > 60) throw ADP.InvalidConnectRetryIntervalValue();
            return value;
        }

        private static int ValidateLoadBalanceTimeout(int value)
        {
            if (value < 0) throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.LoadBalanceTimeout);
            return value;
        }

        private static int ValidateIdleTimeout(int value)
        {
            if (value < 0) throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.IdleTimeout);
            return value;
        }

        private static int ValidateMaxPoolSize(int value)
        {
            if (value < 1) throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.MaxPoolSize);
            return value;
        }

        private static int ValidateMinPoolSize(int value)
        {
            if (value < 0) throw ADP.InvalidConnectionOptionValue(DbConnectionStringKeywords.MinPoolSize);
            return value;
        }

        private static int ValidatePacketSize(int value)
        {
            if (value < TdsEnums.MIN_PACKET_SIZE || value > TdsEnums.MAX_PACKET_SIZE)
            {
                throw SQL.InvalidPacketSizeValue();
            }
            return value;
        }

        /// <summary>
        /// Gets the number of explicitly specified keywords currently stored in this builder.
        /// </summary>
        public override int Count => BitOperations.PopCount(_specifiedKeywordsMask);

        /// <summary>
        /// Returns the canonical connection string built from all specified keywords.
        /// </summary>
        public override string ToString() => ConnectionString;

        /// <summary>
        /// Compares the connection information in this builder with the specified builder without allocating.
        /// </summary>
        public override bool EquivalentTo(DbConnectionStringBuilder connectionStringBuilder)
        {
            ArgumentNullException.ThrowIfNull(connectionStringBuilder);
            if (ReferenceEquals(this, connectionStringBuilder))
            {
                return true;
            }
            if (connectionStringBuilder is not SqlConnectionStringBuilder other)
            {
                return false;
            }

            ulong mask = _specifiedKeywordsMask;
            if (mask != other._specifiedKeywordsMask)
            {
                return false;
            }

            while (mask != 0)
            {
                int bit = BitOperations.TrailingZeroCount(mask);
                if (!AreKeywordValuesEqual((Keywords)bit, other))
                {
                    return false;
                }
                mask &= mask - 1;
            }

            return true;
        }

        private bool AreKeywordValuesEqual(Keywords index, SqlConnectionStringBuilder other)
        {
            switch (index)
            {
                case Keywords.DataSource: return GetSliceOrString(_dataSourceSlice, _dataSource).SequenceEqual(other.GetSliceOrString(other._dataSourceSlice, other._dataSource));
                case Keywords.FailoverPartner: return string.Equals(_failoverPartner, other._failoverPartner, StringComparison.Ordinal);
                case Keywords.AttachDBFilename: return string.Equals(_attachDBFilename, other._attachDBFilename, StringComparison.Ordinal);
                case Keywords.InitialCatalog: return GetSliceOrString(_initialCatalogSlice, _initialCatalog).SequenceEqual(other.GetSliceOrString(other._initialCatalogSlice, other._initialCatalog));
                case Keywords.IntegratedSecurity: return _integratedSecurity == other._integratedSecurity;
                case Keywords.PersistSecurityInfo: return _persistSecurityInfo == other._persistSecurityInfo;
                case Keywords.UserID: return GetSliceOrString(_userIDSlice, _userID).SequenceEqual(other.GetSliceOrString(other._userIDSlice, other._userID));
                case Keywords.Password: return string.Equals(_password, other._password, StringComparison.Ordinal);
                case Keywords.Enlist: return _enlist == other._enlist;
                case Keywords.Pooling: return _pooling == other._pooling;
                case Keywords.MinPoolSize: return _minPoolSize == other._minPoolSize;
                case Keywords.MaxPoolSize: return _maxPoolSize == other._maxPoolSize;
                case Keywords.PoolBlockingPeriod: return _poolBlockingPeriod == other._poolBlockingPeriod;
                case Keywords.MultipleActiveResultSets: return _multipleActiveResultSets == other._multipleActiveResultSets;
                case Keywords.Replication: return _replication == other._replication;
                case Keywords.ConnectTimeout: return _connectTimeout == other._connectTimeout;
                case Keywords.Encrypt: return Equals(_encrypt, other._encrypt);
                case Keywords.HostNameInCertificate: return string.Equals(_hostNameInCertificate, other._hostNameInCertificate, StringComparison.Ordinal);
                case Keywords.ServerCertificate: return string.Equals(_serverCertificate, other._serverCertificate, StringComparison.Ordinal);
                case Keywords.TrustServerCertificate: return _trustServerCertificate == other._trustServerCertificate;
                case Keywords.LoadBalanceTimeout: return _loadBalanceTimeout == other._loadBalanceTimeout;
                case Keywords.IdleTimeout: return _idleTimeout == other._idleTimeout;
                case Keywords.PacketSize: return _packetSize == other._packetSize;
                case Keywords.TypeSystemVersion: return string.Equals(_typeSystemVersion, other._typeSystemVersion, StringComparison.Ordinal);
                case Keywords.Authentication: return _authentication == other._authentication;
                case Keywords.ApplicationName: return GetSliceOrString(_applicationNameSlice, _applicationName).SequenceEqual(other.GetSliceOrString(other._applicationNameSlice, other._applicationName));
                case Keywords.CurrentLanguage: return string.Equals(_currentLanguage, other._currentLanguage, StringComparison.Ordinal);
                case Keywords.WorkstationID: return GetSliceOrString(_workstationIDSlice, _workstationID).SequenceEqual(other.GetSliceOrString(other._workstationIDSlice, other._workstationID));
                case Keywords.UserInstance: return _userInstance == other._userInstance;
                case Keywords.TransactionBinding: return string.Equals(_transactionBinding, other._transactionBinding, StringComparison.Ordinal);
                case Keywords.ApplicationIntent: return _applicationIntent == other._applicationIntent;
                case Keywords.MultiSubnetFailover: return _multiSubnetFailover == other._multiSubnetFailover;
                case Keywords.ConnectRetryCount: return _connectRetryCount == other._connectRetryCount;
                case Keywords.ConnectRetryInterval: return _connectRetryInterval == other._connectRetryInterval;
                case Keywords.CommandTimeout: return _commandTimeout == other._commandTimeout;
                case Keywords.IPAddressPreference: return _ipAddressPreference == other._ipAddressPreference;
                case Keywords.ServerSPN: return string.Equals(_serverSPN, other._serverSPN, StringComparison.Ordinal);
                case Keywords.FailoverPartnerSPN: return string.Equals(_failoverPartnerSPN, other._failoverPartnerSPN, StringComparison.Ordinal);
                case Keywords.VectorTypeSupport: return _vectorTypeSupport == other._vectorTypeSupport;
                case Keywords.ContextConnection: return true;
#if NETFRAMEWORK
                case Keywords.ConnectionReset: return _connectionReset == other._connectionReset;
                case Keywords.NetworkLibrary: return string.Equals(_networkLibrary, other._networkLibrary, StringComparison.Ordinal);
                case Keywords.TransparentNetworkIPResolution: return _transparentNetworkIPResolution == other._transparentNetworkIPResolution;
#endif
                default: return Equals(GetAt(index), other.GetAt(index));
            }
        }

        IDictionaryEnumerator IDictionary.GetEnumerator() => new SpecifiedKeywordEnumerator(this);

        IEnumerator IEnumerable.GetEnumerator() => new SpecifiedKeywordEnumerator(this);

        void ICollection.CopyTo(Array array, int index)
        {
            ArgumentNullException.ThrowIfNull(array);
            if (index < 0 || index > array.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            ulong mask = _specifiedKeywordsMask;
            int count = BitOperations.PopCount(mask);
            if (array.Length - index < count)
            {
                throw new ArgumentException("Destination array is not long enough.");
            }
            for (int i = 0; i < s_validKeywords.Length; i++)
            {
                if ((mask & (1UL << i)) != 0)
                {
                    array.SetValue(new DictionaryEntry(s_validKeywords[i], GetAt((Keywords)i)), index++);
                }
            }
        }

        private sealed class SpecifiedKeywordEnumerator : IDictionaryEnumerator
        {
            private readonly SqlConnectionStringBuilder _owner;
            private readonly ulong _mask;
            private int _index = -1;

            internal SpecifiedKeywordEnumerator(SqlConnectionStringBuilder owner)
            {
                _owner = owner;
                _mask = owner._specifiedKeywordsMask;
            }

            public DictionaryEntry Entry
            {
                get
                {
                    int i = _index;
                    if ((uint)i >= (uint)s_validKeywords.Length)
                    {
                        throw new InvalidOperationException();
                    }
                    return new DictionaryEntry(s_validKeywords[i], _owner.GetAt((Keywords)i));
                }
            }

            public object Key
            {
                get
                {
                    int i = _index;
                    if ((uint)i >= (uint)s_validKeywords.Length)
                    {
                        throw new InvalidOperationException();
                    }
                    return s_validKeywords[i];
                }
            }

            public object Value
            {
                get
                {
                    int i = _index;
                    if ((uint)i >= (uint)s_validKeywords.Length)
                    {
                        throw new InvalidOperationException();
                    }
                    return _owner.GetAt((Keywords)i);
                }
            }

            public object Current => Entry;

            public bool MoveNext()
            {
                int next = _index + 1;
                while (next < s_validKeywords.Length)
                {
                    if ((_mask & (1UL << next)) != 0)
                    {
                        _index = next;
                        return true;
                    }
                    next++;
                }
                _index = s_validKeywords.Length;
                return false;
            }

            public void Reset() => _index = -1;
        }
    }
}
