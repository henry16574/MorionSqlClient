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
        #region Public and Internal Methods

        // @TODO: This feature is *far* too big, and has the same issues as the above OnEnvChange
        // @TODO: Consider individual callbacks for the supported features and perhaps an interface of feature callbacks. Or registering with the parser what features are handleable.
        // @TODO: This class should not do low-level parsing of data from the server.
        internal void OnFeatureExtAck(int featureId, byte[] data)
        {
            if (RoutingInfo != null && featureId != TdsEnums.FEATUREEXT_SQLDNSCACHING && featureId != TdsEnums.FEATUREEXT_ENHANCEDROUTINGSUPPORT)
            {
                return;
            }

            switch (featureId)
            {
                case TdsEnums.FEATUREEXT_SRECOVERY:
                {
                    // Session recovery not requested
                    if (!_sessionRecoveryRequested)
                    {
                        throw SQL.ParsingError();
                    }

                    _sessionRecoveryAcknowledged = true;

                    #if DEBUG
                    foreach (var s in _currentSessionData._delta)
                    {
                        Debug.Assert(s == null, "Delta should be null at this point");
                    }
                    #endif

                    Debug.Assert(_currentSessionData._unrecoverableStatesCount == 0,
                        "Unrecoverable states count should be 0");

                    int i = 0;
                    while (i < data.Length)
                    {
                        byte stateId = data[i];
                        i++;
                        int len;
                        byte bLen = data[i];
                        i++;
                        if (bLen == 0xFF)
                        {
                            len = BitConverter.ToInt32(data, i);
                            i += 4;
                        }
                        else
                        {
                            len = bLen;
                        }

                        if (len < 0 || len > data.Length - i)
                        {
                            throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, len);
                        }

                        byte[] stateData = new byte[len];
                        Buffer.BlockCopy(data, i, stateData, 0, len);
                        i += len;
                        if (_recoverySessionData == null)
                        {
                            _currentSessionData._initialState[stateId] = stateData;
                        }
                        else
                        {
                            _currentSessionData._delta[stateId] = new SessionStateRecord
                            {
                                _data = stateData, _dataLength = len, _recoverable = true, _version = 0
                            };
                            _currentSessionData._deltaDirty = true;
                        }
                    }

                    break;
                }

                case TdsEnums.FEATUREEXT_GLOBALTRANSACTIONS:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for GlobalTransactions",
                        ObjectID);

                    if (data.Length < 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown version number for GlobalTransactions",
                            ObjectID);

                        throw SQL.ParsingError();
                    }

                    Capabilities.GlobalTransactionsAvailable = true;
                    Capabilities.GlobalTransactionsSupported = (data[0] == 0x01);
                    break;
                }

                case TdsEnums.FEATUREEXT_FEDAUTH:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for federated authentication",
                        ObjectID);

                    if (!_federatedAuthenticationRequested)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Did not request federated authentication",
                            ObjectID);

                        throw SQL.ParsingErrorFeatureId(ParsingErrorState.UnrequestedFeatureAckReceived, featureId);
                    }

                    Debug.Assert(_fedAuthFeatureExtensionData != null,
                        "_fedAuthFeatureExtensionData must not be null when _federatedAuthenticationRequested == true");

                    switch (_fedAuthFeatureExtensionData.libraryType)
                    {
                        case TdsEnums.FedAuthLibrary.MSAL:
                        case TdsEnums.FedAuthLibrary.SecurityToken:
                            // The server shouldn't have sent any additional data with the ack (like a nonce)
                            if (data.Length != 0)
                            {
                                SqlClientEventSource.Log.TryTraceEvent(
                                    "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                                    "Object ID {0}, " +
                                    "Federated authentication feature extension ack for MSAL and Security Token includes extra data",
                                    ObjectID);

                                throw SQL.ParsingError(ParsingErrorState.FedAuthFeatureAckContainsExtraData);
                            }

                            break;

                        default:
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                                "Object ID {0}, " +
                                "Attempting to use unknown federated authentication library",
                                ObjectID);

                            Debug.Fail("Unknown _fedAuthLibrary type");
                            throw SQL.ParsingErrorLibraryType(
                                ParsingErrorState.FedAuthFeatureAckUnknownLibraryType,
                                (int)_fedAuthFeatureExtensionData.libraryType);
                    }

                    _federatedAuthenticationAcknowledged = true;

                    // If a new authentication context was used as part of this login attempt, try
                    // to update the new context in the cache, i.e.
                    // dbConnectionPool.AuthenticationContexts. ChooseAuthenticationContextToUpdate
                    // will take care that only the context which has more validity will remain in
                    // the cache, based on the Update logic.
                    if (_newDbConnectionPoolAuthenticationContext != null)
                    {
                        Debug.Assert(_dbConnectionPool != null,
                            "_dbConnectionPool should not be null when _newDbConnectionPoolAuthenticationContext != null.");

                        DbConnectionPoolAuthenticationContext newAuthenticationContextInCacheAfterAddOrUpdate =
                            _dbConnectionPool.AuthenticationContexts.AddOrUpdate(
                                _dbConnectionPoolAuthenticationContextKey,
                                _newDbConnectionPoolAuthenticationContext,
                                (_, oldValue) =>
                                    DbConnectionPoolAuthenticationContext.ChooseAuthenticationContextToUpdate(
                                        oldValue,
                                        _newDbConnectionPoolAuthenticationContext));

                        Debug.Assert(newAuthenticationContextInCacheAfterAddOrUpdate != null,
                            "newAuthenticationContextInCacheAfterAddOrUpdate should not be null.");

                        #if DEBUG
                        // For debug purposes, assert and trace if we ended up updating the cache
                        // with the new one or some other thread's context won the expiration race.
                        if (newAuthenticationContextInCacheAfterAddOrUpdate == _newDbConnectionPoolAuthenticationContext)
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                                "Object ID {0}, " +
                                "Updated the new dbAuthenticationContext in the _dbConnectionPool.AuthenticationContexts.",
                                ObjectID);
                        }
                        else
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                                "Object ID {0}, " +
                                "AddOrUpdate attempted on _dbConnectionPool.AuthenticationContexts, " +
                                "but it did not update the new value.",
                                ObjectID);
                        }
                        #endif
                    }

                    break;
                }
                case TdsEnums.FEATUREEXT_AZURESQLSUPPORT:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for AzureSQLSupport",
                        ObjectID);

                    if (data.Length < 1)
                    {
                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    Capabilities.IsAzureSql = true;
                    // Bit 0 for RO/FP support
                    Capabilities.ReadOnlyFailoverPartnerConnection = (data[0] & 0x01) == 0x01;

                    if (Capabilities.ReadOnlyFailoverPartnerConnection && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryAdvancedTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                            "Object ID {0}, " +
                            "FailoverPartner enabled with Readonly intent for AzureSQL DB",
                            ObjectID);
                    }

                    break;
                }
                case TdsEnums.FEATUREEXT_DATACLASSIFICATION:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for DATACLASSIFICATION",
                        ObjectID);

                    if (data.Length < 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown token for DATACLASSIFICATION",
                            ObjectID);

                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    byte supportedDataClassificationVersion = data[0];
                    if (supportedDataClassificationVersion == 0 ||
                        supportedDataClassificationVersion > TdsEnums.DATA_CLASSIFICATION_VERSION_MAX_SUPPORTED)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Invalid version number for DATACLASSIFICATION",
                            ObjectID);

                        throw SQL.ParsingErrorValue(
                            ParsingErrorState.DataClassificationInvalidVersion,
                            supportedDataClassificationVersion);
                    }

                    if (data.Length != 2)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown token for DATACLASSIFICATION",
                            ObjectID);

                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    byte enabled = data[1];
                    Capabilities.DataClassificationVersion = enabled == 0
                        ? TdsEnums.DATA_CLASSIFICATION_NOT_ENABLED
                        : supportedDataClassificationVersion;

                    break;
                }

                case TdsEnums.FEATUREEXT_UTF8SUPPORT:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for UTF8 support",
                        ObjectID);

                    if (data.Length < 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown value for UTF8 support",
                            ObjectID);

                        throw SQL.ParsingError();
                    }
                    // The server can send and receive UTF8-encoded data if bit 0 of the
                    // feature data is set.
                    Capabilities.Utf8 = (data[0] & 0x01) == 0x01;
                    break;
                }
                case TdsEnums.FEATUREEXT_SQLDNSCACHING:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for SQLDNSCACHING",
                        ObjectID);

                    if (data.Length < 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown token for SQLDNSCACHING",
                            ObjectID);

                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    if (data[0] == 1)
                    {
                        Capabilities.DnsCaching = true;
                        _cleanSQLDNSCaching = false;

                        if (RoutingInfo != null)
                        {
                            IsDNSCachingBeforeRedirectSupported = true;
                        }
                    }
                    else
                    {
                        // we receive the IsSupported whose value is 0
                        Capabilities.DnsCaching = false;
                        _cleanSQLDNSCaching = true;
                    }

                    // TODO: need to add more steps for phase 2
                    // get IPv4 + IPv6 + Port number
                    // not put them in the DNS cache at this point but need to store them somewhere
                    // generate pendingSQLDNSObject and turn on IsSQLDNSRetryEnabled flag
                    break;
                }
                case TdsEnums.FEATUREEXT_JSONSUPPORT:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for JSONSUPPORT",
                        ObjectID);

                    if (data.Length != 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown token for JSONSUPPORT",
                            ObjectID);

                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    byte jsonSupportVersion = data[0];
                    if (jsonSupportVersion == 0 || jsonSupportVersion > TdsEnums.MAX_SUPPORTED_JSON_VERSION)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Invalid version number for JSONSUPPORT",
                            ObjectID);

                        throw SQL.ParsingError();
                    }

                    Capabilities.JsonType = true;
                    break;
                }
                case TdsEnums.FEATUREEXT_VECTORSUPPORT:
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for VECTORSUPPORT",
                        ObjectID);

                    if (data.Length != 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown token for VECTORSUPPORT",
                            ObjectID);

                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    // The server is expected to cap its acknowledgement to the version the
                    // connection asked for. Bound it here as well, so that a server which
                    // does not cannot raise this connection above the version it opted in
                    // to: accepting a higher one would return float16 columns in their
                    // binary form to a connection which asked for v1, which is exactly the
                    // change the keyword exists to prevent.
                    byte requestedVersion =
                        VectorTypeSupportUtilities.ToFeatureExtensionVersion(ConnectionOptions.VectorTypeSupport);

                    byte vectorSupportVersion = data[0];
                    if (vectorSupportVersion == 0 || vectorSupportVersion > requestedVersion)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Invalid version number {1} for VECTORSUPPORT, " +
                            "Requested version is {2}",
                            ObjectID,
                            vectorSupportVersion,
                            requestedVersion);

                        throw SQL.ParsingError();
                    }

                    // Record the negotiated version rather than a simple flag: it determines
                    // which vector base types the server returns natively.
                    Capabilities.VectorVersion = vectorSupportVersion;

                    break;
                }
                case TdsEnums.FEATUREEXT_ENHANCEDROUTINGSUPPORT:
                {
                    if (data.Length != 1)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlInternalConnectionTds.OnFeatureExtAck | ERR | " +
                            "Object ID {0}, " +
                            "Unknown token for ENHANCEDROUTINGSUPPORT",
                            ObjectID);

                        throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
                    }

                    // A value of 1 indicates that the server supports the feature.
                    Capabilities.EnhancedRouting = data[0] == 1;

                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for " +
                        "ENHANCEDROUTINGSUPPORT = {1}",
                        ObjectID,
                        IsEnhancedRoutingSupportEnabled);
                    break;
                }
                case TdsEnums.FEATUREEXT_USERAGENT:
                {
                    // Unexpected ack from server but we ignore it entirely
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFeatureExtAck | ADV | " +
                        "Object ID {0}, " +
                        "Received feature extension acknowledgement for USERAGENTSUPPORT (ignored)",
                        ObjectID);

                    break;
                }
                default:
                {
                    // Unknown feature ack
                    throw SQL.ParsingError();
                }
            }
        }

        /// <summary>
        /// Generates (if appropriate) and sends a Federated Authentication Access token to the
        /// server, using the Federated Authentication Info.
        /// </summary>
        /// <param name="fedAuthInfo">Federated Authentication Info.</param>
        internal void OnFedAuthInfo(SqlFedAuthInfo fedAuthInfo)
        {
            // @TODO: Seriously, put this into a hash set or give it a helper or something! We're gonna forget one in *one* spot and cause a big ol bug someday.
            Debug.Assert((ConnectionOptions._hasUserIdKeyword && ConnectionOptions._hasPasswordKeyword)
                         || _credential != null
                         || _accessTokenCallback != null
                         || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryInteractive
                         || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow
                         || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryManagedIdentity
                         || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryMSI
                         || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryDefault
                         || ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity
                         || (ConnectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated && _fedAuthRequired),
                         "Credentials aren't provided for calling MSAL");
            Debug.Assert(fedAuthInfo != null, "info should not be null.");
            Debug.Assert(_dbConnectionPoolAuthenticationContextKey == null,
                "_dbConnectionPoolAuthenticationContextKey should be null.");
            SqlClientEventSource.Log.TryTraceEvent("<sc.SqlInternalConnectionTds.OnFedAuthInfo> {0}, Generating federated authentication token", ObjectID);
            DbConnectionPoolAuthenticationContext dbConnectionPoolAuthenticationContext = null;

            // We want to refresh the token without taking a lock on the context, allowed when the
            // access token is expiring within the next 10 mins.
            bool attemptRefreshTokenUnLocked = false;

            // We want to refresh the token, if taking the lock on the authentication context is
            // successful.
            bool attemptRefreshTokenLocked = false;

            if (_dbConnectionPool != null)
            {
                Debug.Assert(_dbConnectionPool.AuthenticationContexts != null);

                // Construct the dbAuthenticationContextKey with information from FedAuthInfo and
                // store for later use, when inserting in to the token cache.
                _dbConnectionPoolAuthenticationContextKey = new DbConnectionPoolAuthenticationContextKey(
                    fedAuthInfo.StsUrl,
                    fedAuthInfo.Spn);

                // Try to retrieve the authentication context from the pool, if one does exist for
                // this key.
                if (_dbConnectionPool.AuthenticationContexts.TryGetValue(_dbConnectionPoolAuthenticationContextKey, out dbConnectionPoolAuthenticationContext))
                {
                    Debug.Assert(dbConnectionPoolAuthenticationContext != null,
                        "dbConnectionPoolAuthenticationContext should not be null.");

                    // The timespan between UTCNow and the token expiry.
                    TimeSpan contextValidity =
                        dbConnectionPoolAuthenticationContext.ExpirationTime.Subtract(DateTime.UtcNow);


                    if (contextValidity <= _dbAuthenticationContextUnLockedRefreshTimeSpan)
                    {
                        // If the authentication context is expiring within next 10 minutes, lets
                        // just re-create a token for this connection attempt. And on successful
                        // login, try to update the cache with the new token.
                        if (SqlClientEventSource.Log.IsTraceEnabled())
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.OnFedAuthInfo | " +
                                "Object ID {0}, " +
                                "The expiration time is less than 10 mins, trying to get new access " +
                                "token regardless of if an other thread is also trying to update it. " +
                                "The expiration time is {1}. " +
                                "Current Time is {2}.",
                                ObjectID,
                                dbConnectionPoolAuthenticationContext.ExpirationTime.ToString("T"),
                                DateTime.UtcNow.ToString("T"));
                        }
                        attemptRefreshTokenUnLocked = true;
                    }
                    #if DEBUG
                    // Checking if any failpoints are enabled.
                    else if (_forceExpiryUnLocked)
                    {
                        attemptRefreshTokenUnLocked = true;
                    }
                    else if (_forceExpiryLocked)
                    {
                        attemptRefreshTokenLocked = TryGetFedAuthTokenLocked(
                            fedAuthInfo,
                            dbConnectionPoolAuthenticationContext,
                            out _fedAuthToken);
                    }
                    #endif
                    else if (contextValidity <= _dbAuthenticationContextLockedRefreshTimeSpan)
                    {
                        // If the token is expiring within the next 45 mins, try to fetch a new
                        // token, if there is no thread already doing it. If a thread is already
                        // doing the refresh, just use the existing token in the cache and proceed.
                        if (SqlClientEventSource.Log.IsAdvancedTraceOn())
                        {
                            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                "SqlInternalConnectionTds.OnFedAuthInfo | ADV | " +
                                "Object ID {0}, " +
                                "The authentication context needs a refresh. " +
                                "The expiration time is {1}. " +
                                "Current Time is {2}.",
                                ObjectID,
                                dbConnectionPoolAuthenticationContext.ExpirationTime.ToString("T"),
                                DateTime.UtcNow.ToString("T"));
                        }

                        // Call the function which tries to acquire a lock over the authentication
                        // context before trying to update. If the lock could not be obtained, it
                        // will return false, without attempting to fetch a new token.
                        attemptRefreshTokenLocked = TryGetFedAuthTokenLocked(
                            fedAuthInfo,
                            dbConnectionPoolAuthenticationContext,
                            out _fedAuthToken);

                        // If TryGetFedAuthTokenLocked returns true, it means lock was obtained and
                        // _fedAuthToken should not be null. If there was an exception in
                        // retrieving the new token, TryGetFedAuthTokenLocked should have thrown,
                        // so we won't be here.
                        Debug.Assert(!attemptRefreshTokenLocked || _fedAuthToken != null,
                            "Either Lock should not have been obtained or _fedAuthToken should not be null.");
                        Debug.Assert(!attemptRefreshTokenLocked || _newDbConnectionPoolAuthenticationContext != null,
                            "Either Lock should not have been obtained or _newDbConnectionPoolAuthenticationContext should not be null.");

                        // Indicate in EventSource Trace that we are successful with the update.
                        if (attemptRefreshTokenLocked)
                        {
                            SqlClientEventSource.Log.TryTraceEvent(
                                "SqlInternalConnectionTds.OnFedAuthInfo | " +
                                "Object ID {0}, " +
                                "The attempt to get a new access token succeeded under the locked mode.",
                                ObjectID);
                        }
                    }

                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnFedAuthInfo | " +
                        "Object ID {0}, " +
                        "Found an authentication context in the cache that does not need a refresh at this time. " +
                        "Re-using the cached token.",
                        ObjectID);
                }
            }

            // dbConnectionPoolAuthenticationContext will be null if either this is the first
            // connection attempt in the pool or pooling is disabled.
            if (dbConnectionPoolAuthenticationContext == null || attemptRefreshTokenUnLocked)
            {
                // Get the Federated Authentication Token.
                _fedAuthToken = GetFedAuthToken(fedAuthInfo);
                Debug.Assert(_fedAuthToken != null, "_fedAuthToken should not be null.");

                if (_dbConnectionPool != null)
                {
                    // GetFedAuthToken should have updated _newDbConnectionPoolAuthenticationContext.
                    Debug.Assert(_newDbConnectionPoolAuthenticationContext != null,
                        "_newDbConnectionPoolAuthenticationContext should not be null.");

                    if (_newDbConnectionPoolAuthenticationContext != null)
                    {
                        _dbConnectionPool.AuthenticationContexts.TryAdd(
                            _dbConnectionPoolAuthenticationContextKey,
                            _newDbConnectionPoolAuthenticationContext);
                    }
                }
            }
            else if (!attemptRefreshTokenLocked)
            {
                Debug.Assert(dbConnectionPoolAuthenticationContext != null,
                    "dbConnectionPoolAuthenticationContext should not be null.");
                Debug.Assert(_fedAuthToken == null, "_fedAuthToken should be null in this case.");
                Debug.Assert(_newDbConnectionPoolAuthenticationContext == null,
                    "_newDbConnectionPoolAuthenticationContext should be null.");

                // If the code flow is here, then we are re-using the context from the cache for
                // this connection attempt and not generating a new access token on this thread.
                _fedAuthToken = new(
                    dbConnectionPoolAuthenticationContext.AccessToken,
                    dbConnectionPoolAuthenticationContext.ExpirationTime.ToFileTime());
            }

            Debug.Assert(_fedAuthToken?.AccessToken != null,
                "_fedAuthToken and _fedAuthToken.accessToken cannot be null.");

            _parser.SendFedAuthToken(_fedAuthToken);
        }

        internal void OnLoginAck()
        {
            if (_recoverySessionData != null)
            {
                if (_recoverySessionData._tdsVersion != Capabilities.TdsVersion)
                {
                    throw SQL.CR_TDSVersionNotPreserved(this);
                }
            }

            if (_currentSessionData != null)
            {
                _currentSessionData._tdsVersion = Capabilities.TdsVersion;
            }
        }

        /// <summary>
        /// Selects the <see cref="TimeoutTimer"/> that governs the login phase based on
        /// <see cref="LocalAppContextSwitches.UseOverallConnectTimeoutForPoolWait"/>.
        /// </summary>
        /// <remarks>
        /// When the switch is enabled the caller-supplied <paramref name="callerTimeout"/>
        /// is returned as-is so any time already consumed (e.g., waiting for the pool) counts
        /// against the overall ConnectTimeout. When disabled, a fresh timer is started from
        /// <paramref name="connectTimeoutSeconds"/>, preserving legacy behavior. Extracted so
        /// this branch can be unit-tested without standing up a real connection.
        /// </remarks>
        internal static TimeoutTimer ResolveLoginTimeout(TimeoutTimer callerTimeout, int connectTimeoutSeconds)
        {
            return LocalAppContextSwitches.UseOverallConnectTimeoutForPoolWait
                ? callerTimeout
                : TimeoutTimer.StartNew(TimeSpan.FromSeconds(connectTimeoutSeconds));
        }

        internal override bool TryReplaceConnection(
            DbConnection outerConnection,
            SqlConnectionFactory connectionFactory,
            TaskCompletionSource<DbConnectionInternal> retry,
            TimeoutTimer timeout)
        {
            return TryOpenConnectionInternal(outerConnection, connectionFactory, retry, forceNewConnection: true, timeout);
        }

        internal void ValidateConnectionForExecute(SqlCommand command)
        {
            TdsParser parser = _parser;
            if (parser == null || parser.State is TdsParserState.Broken or TdsParserState.Closed)
            {
                throw ADP.ClosedConnectionError();
            }
            else
            {
                SqlDataReader reader = null;
                if (parser.MARSOn)
                {
                    if (command != null)
                    {
                        // Command can't have datareader already associated with it
                        reader = FindLiveReader(command);
                    }
                }
                else
                {
                    // Single execution/datareader per connection
                    if (_asyncCommandCount > 0)
                    {
                        throw SQL.MARSUnsupportedOnConnection();
                    }

                    reader = FindLiveReader(null);
                }

                if (reader != null)
                {
                    // If MARS is on, then a datareader associated with the command exists or if
                    // MARS is off, then a datareader exists
                    throw ADP.OpenReaderExists(parser.MARSOn); // MDAC 66411
                }

                if (!parser.MARSOn && parser._physicalStateObj.HasPendingData)
                {
                    parser.DrainData(parser._physicalStateObj);
                }

                Debug.Assert(!parser._physicalStateObj.HasPendingData,
                    "Should not have a busy physicalStateObject at this point!");

                parser.RollbackOrphanedAPITransactions();
            }
        }

        #endregion

        #region Protected Methods

        protected override void Activate(Transaction transaction, TimeoutTimer timeout)
        {
            try
            {
                if (_isolationLevelDirty &&
                    LocalAppContextSwitches.EnableTransactionIsolationLevelReset &&
                    EnlistedTransaction is null &&
                    !IsTransactionRoot)
                {
                    timeout ??= TimeoutTimer.StartNew(TimeSpan.FromSeconds(ConnectionOptions?.ConnectTimeout ?? ADP.DefaultConnectionTimeout));
                    ResetSessionIsolationLevel(timeout);
                }

                if (transaction is not null)
                {
                    throw new NotSupportedException("System.Transactions enlistment is not supported in Morion.SqlClient.");
                }
            }
            catch (SqlException ex)
            {
                AttachPublishedEncryptionInfo(ex);
                throw;
            }
        }

        protected override void CleanupTransactionOnCompletion(Transaction transaction)
        {
        }

        protected override DbReferenceCollection CreateReferenceCollection() =>
            new SqlReferenceCollection();
        #endregion
    }
}
