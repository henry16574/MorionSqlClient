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

        // Surround name in brackets and then escape any end bracket to protect against SQL Injection.
        // NOTE: if the user escapes it themselves it will not work, but this was the case in V1 as well
        // as native OleDb and Odbc.
        internal static string FixupDatabaseTransactionName(string name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                return SqlServerEscapeHelper.EscapeIdentifier(name);
            }
            else
            {
                return name;
            }
        }

        // If wrapCloseInAction is defined, then the action it defines will be run with the connection close action passed in as a parameter
        // The close action also supports being run asynchronously
        internal void OnError(SqlException exception, bool breakConnection, Action<Action> wrapCloseInAction)
        {
            Debug.Assert(exception != null && exception.Errors.Count != 0, "SqlConnection: OnError called with null or empty exception!");

            if (breakConnection && (ConnectionState.Open == State))
            {
                if (wrapCloseInAction != null)
                {
                    int capturedCloseCount = _closeCount;

                    Action closeAction = () =>
                    {
                        if (capturedCloseCount == _closeCount)
                        {
                            SqlClientEventSource.Log.TryTraceEvent("SqlConnection.OnError | Info | Object Id {0}, Connection broken.", ObjectID);
                            Close();
                        }
                    };

                    wrapCloseInAction(closeAction);
                }
                else
                {
                    SqlClientEventSource.Log.TryTraceEvent("SqlConnection.OnError | Info | Object Id {0}, Connection broken.", ObjectID);
                    Close();
                }
            }

            if (exception.Class >= TdsEnums.MIN_ERROR_CLASS)
            {
                // It is an error, and should be thrown.  Class of TdsEnums.MIN_ERROR_CLASS or above is an error,
                // below TdsEnums.MIN_ERROR_CLASS denotes an info message.
                throw exception;
            }
            else
            {
                // If it is a class < TdsEnums.MIN_ERROR_CLASS, it is a warning collection - so pass to handler
                this.OnInfoMessage(new SqlInfoMessageEventArgs(exception));
            }
        }

        //
        // PRIVATE METHODS
        //

        private string ConnectionString_Get()
        {
            SqlClientEventSource.Log.TryTraceEvent("<prov.DbConnectionHelper.ConnectionString_Get|API> {0}", ObjectID);
            bool hidePassword = InnerConnection.ShouldHidePassword;
            SqlConnectionOptions connectionOptions = UserConnectionOptions;
            return connectionOptions != null ? connectionOptions.UsersConnectionString(hidePassword) : "";
        }

        private void ConnectionString_Set(ConnectionPoolKey key)
        {
            SqlConnectionOptions connectionOptions = null;
            DbConnectionPoolGroup poolGroup = ConnectionFactory.GetConnectionPoolGroup(key, null, ref connectionOptions);
            ApplyConnectionPoolGroup(poolGroup, connectionOptions);
        }

        private void ConnectionString_Set(string connectionString)
        {
            DbConnectionPoolGroup poolGroup = ConnectionFactory.GetConnectionPoolGroup(connectionString, out SqlConnectionOptions connectionOptions);
            ApplyConnectionPoolGroup(poolGroup, connectionOptions);
        }

        private void ApplyConnectionPoolGroup(DbConnectionPoolGroup poolGroup, SqlConnectionOptions connectionOptions)
        {
            DbConnectionInternal connectionInternal = InnerConnection;
            bool flag = connectionInternal.AllowSetConnectionString;
            if (flag)
            {
                // Closed->Busy: prevent Open during set_ConnectionString
                flag = SetInnerConnectionFrom(DbConnectionClosedBusy.SingletonInstance, connectionInternal);
                if (flag)
                {
                    // Publish option/pool metadata before releasing the busy state back to a stable closed state.
                    _userConnectionOptions = connectionOptions;
                    _poolGroup = poolGroup;
                    SetInnerConnectionTo(DbConnectionClosedNeverOpened.SingletonInstance);
                }
            }
            if (!flag)
            {
                throw ADP.OpenConnectionPropertySet(nameof(ConnectionString), connectionInternal.State);
            }

            if (SqlClientEventSource.Log.IsTraceEnabled())
            {
                SqlClientEventSource.Log.TraceEvent("<prov.DbConnectionHelper.ConnectionString_Set|API> {0}, '{1}'", ObjectID, connectionOptions?.UsersConnectionStringForTrace());
            }
        }

        internal SqlConnectionInternal GetOpenTdsConnection()
        {
            SqlConnectionInternal innerConnection = InnerConnection as SqlConnectionInternal;
            if (innerConnection == null)
            {
                throw ADP.ClosedConnectionError();
            }
            return innerConnection;
        }

        internal SqlConnectionInternal GetOpenTdsConnection(string method)
        {
            SqlConnectionInternal innerConnection = InnerConnection as SqlConnectionInternal;
            if (innerConnection == null)
            {
                throw ADP.OpenConnectionRequired(method, InnerConnection.State);
            }
            return innerConnection;
        }

        internal void OnInfoMessage(SqlInfoMessageEventArgs imevent)
        {
            OnInfoMessage(imevent, out _);
        }

        internal void OnInfoMessage(SqlInfoMessageEventArgs imevent, out bool notified)
        {
            Debug.Assert(imevent != null, "null SqlInfoMessageEventArgs");
            SqlClientEventSource.Log.TryTraceEvent("SqlConnection.OnInfoMessage | API | Info | Object Id {0}, Message '{1}'", ObjectID, imevent.Message);
#if NET
            SqlInfoMessageEventHandler handler = InfoMessage;
#else
            SqlInfoMessageEventHandler handler = (SqlInfoMessageEventHandler)Events[EventInfoMessage];
#endif

            if (handler != null)
            {
                notified = true;
                try
                {
                    handler(this, imevent);
                }
                catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
                {
                    ADP.TraceExceptionWithoutRethrow(e);
                }
            }
            else
            {
                notified = false;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ChangePasswordConnectionStringNewPassword/*' />
        public static void ChangePassword(string connectionString, string newPassword)
        {
            using (SqlClientEventScope.Create("SqlConnection.ChangePassword | API | Password change requested."))
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlConnection.ChangePassword | API | Correlation | ActivityID {0}", ActivityCorrelator.Current);

                if (string.IsNullOrEmpty(connectionString))
                {
                    throw SQL.ChangePasswordArgumentMissing(nameof(connectionString));
                }
                if (string.IsNullOrEmpty(newPassword))
                {
                    throw SQL.ChangePasswordArgumentMissing(nameof(newPassword));
                }
                if (TdsEnums.MAXLEN_NEWPASSWORD < newPassword.Length)
                {
                    throw ADP.InvalidArgumentLength(nameof(newPassword), TdsEnums.MAXLEN_NEWPASSWORD);
                }

                ConnectionPoolKey key = new ConnectionPoolKey(connectionString, credential: null, accessToken: null, accessTokenCallback: null, sspiContextProvider: null);

                SqlConnectionOptions connectionOptions = SqlConnectionFactory.Instance.FindSqlConnectionOptions(key);
                if (connectionOptions.IntegratedSecurity || connectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated)
                {
                    throw SQL.ChangePasswordConflictsWithSSPI();
                }
                if (!string.IsNullOrEmpty(connectionOptions.AttachDBFilename))
                {
                    throw SQL.ChangePasswordUseOfUnallowedKey(DbConnectionStringKeywords.AttachDbFilename);
                }


                ChangePassword(connectionString, connectionOptions, null, newPassword, null);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ChangePasswordConnectionStringCredentialNewSecurePassword/*' />
        public static void ChangePassword(string connectionString, SqlCredential credential, SecureString newSecurePassword)
        {
            using (SqlClientEventScope.Create("SqlConnection.ChangePassword | API | Password change requested."))
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlConnection.ChangePassword | API | Correlation | ActivityID {0}", ActivityCorrelator.Current);

                if (string.IsNullOrEmpty(connectionString))
                {
                    throw SQL.ChangePasswordArgumentMissing(nameof(connectionString));
                }

                // check credential; not necessary to check the length of password in credential as the check is done by SqlCredential class
                if (credential == null)
                {
                    throw SQL.ChangePasswordArgumentMissing(nameof(credential));
                }

                if (newSecurePassword == null || newSecurePassword.Length == 0)
                {
                    throw SQL.ChangePasswordArgumentMissing(nameof(newSecurePassword));
                }

                if (!newSecurePassword.IsReadOnly())
                {
                    throw ADP.MustBeReadOnly(nameof(newSecurePassword));
                }

                if (TdsEnums.MAXLEN_NEWPASSWORD < newSecurePassword.Length)
                {
                    throw ADP.InvalidArgumentLength(nameof(newSecurePassword), TdsEnums.MAXLEN_NEWPASSWORD);
                }

                ConnectionPoolKey key = new ConnectionPoolKey(connectionString, credential, accessToken: null, accessTokenCallback: null, sspiContextProvider: null);

                SqlConnectionOptions connectionOptions = SqlConnectionFactory.Instance.FindSqlConnectionOptions(key);

                // Check for connection string values incompatible with SqlCredential
                if (!string.IsNullOrEmpty(connectionOptions.UserID) || !string.IsNullOrEmpty(connectionOptions.Password))
                {
                    throw ADP.InvalidMixedArgumentOfSecureAndClearCredential();
                }

                if (connectionOptions.IntegratedSecurity || connectionOptions.Authentication == SqlAuthenticationMethod.ActiveDirectoryIntegrated)
                {
                    throw SQL.ChangePasswordConflictsWithSSPI();
                }

                if (!string.IsNullOrEmpty(connectionOptions.AttachDBFilename))
                {
                    throw SQL.ChangePasswordUseOfUnallowedKey(DbConnectionStringKeywords.AttachDbFilename);
                }


                ChangePassword(connectionString, connectionOptions, credential, null, newSecurePassword);
            }
        }

        private static void ChangePassword(string connectionString, SqlConnectionOptions connectionOptions, SqlCredential credential, string newPassword, SecureString newSecurePassword)
        {
            // note: This is the only case where we directly construct the internal connection, passing in the new password.
            // Normally we would simply create a regular connection and open it, but there is no other way to pass the
            // new password down to the constructor. This would have an unwanted impact on the connection pool.
            SqlConnectionInternal con = null;
            try
            {
                con = new SqlConnectionInternal(
                    identity: null,
                    connectionOptions,
                    TimeoutTimer.StartNew(TimeSpan.FromSeconds(connectionOptions.ConnectTimeout)),
                    credential,
                    providerInfo: null,
                    newPassword,
                    newSecurePassword,
                    redirectedUserInstance: false);
            }
            finally
            {
                con?.Dispose();
            }
            ConnectionPoolKey key = new ConnectionPoolKey(connectionString, credential, accessToken: null, accessTokenCallback: null, sspiContextProvider: null);

            SqlConnectionFactory.Instance.ClearPool(key);
        }

        internal Task<T> RegisterForConnectionCloseNotification<T>(Task<T> outerTask, object value, int tag)
        {
            // Connection exists, schedule removal, will be added to ref collection after calling ValidateAndReconnect
            if (outerTask.IsCompleted)
            {
                RemoveWeakReference(value);
                return outerTask;
            }

            return RegisterForConnectionCloseNotificationCore(outerTask, value);
        }

        private async Task<T> RegisterForConnectionCloseNotificationCore<T>(Task<T> outerTask, object value)
        {
            try
            {
                return await outerTask.ConfigureAwait(false);
            }
            finally
            {
                RemoveWeakReference(value);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/ResetStatistics/*' />
        public void ResetStatistics()
        {
            if (Statistics != null)
            {
                Statistics.Reset();
                if (ConnectionState.Open == State)
                {
                    // update timestamp;
                    _statistics._openTimestamp = ADP.TimerCurrent();
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/RetrieveStatistics/*' />
        public IDictionary RetrieveStatistics()
        {
            if (Statistics != null)
            {
                UpdateStatistics();
                return Statistics.GetDictionary();
            }
            else
            {
                return new SqlStatistics().GetDictionary();
            }
        }

        private void UpdateStatistics()
        {
            if (ConnectionState.Open == State)
            {
                // update timestamp
                _statistics._closeTimestamp = ADP.TimerCurrent();
            }
            // delegate the rest of the work to the SqlStatistics class
            Statistics.UpdateStatistics();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/RetrieveInternalInfo/*' />
        public IDictionary<string, object> RetrieveInternalInfo()
        {
            IDictionary<string, object> internalDictionary = new Dictionary<string, object>();

            internalDictionary.Add("SQLDNSCachingSupportedState", SQLDNSCachingSupportedState);
            internalDictionary.Add("SQLDNSCachingSupportedStateBeforeRedirect", SQLDNSCachingSupportedStateBeforeRedirect);

            return internalDictionary;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlConnection.xml' path='docs/members[@name="SqlConnection"]/System.ICloneable.Clone/*' />
        object ICloneable.Clone() => new SqlConnection(this);

        private void CopyFrom(SqlConnection connection)
        {
            ADP.CheckArgumentNull(connection, nameof(connection));
            _userConnectionOptions = connection.UserConnectionOptions;
            _poolGroup = connection.PoolGroup;

            // SQLBU 432115
            //  Match the original connection's behavior for whether the connection was never opened,
            //  but ensure Clone is in the closed state.
            if (DbConnectionClosedNeverOpened.SingletonInstance == connection._innerConnection)
            {
                _innerConnection = DbConnectionClosedNeverOpened.SingletonInstance;
            }
            else
            {
                _innerConnection = DbConnectionClosedPreviouslyOpened.SingletonInstance;
            }
        }

        // UDT SUPPORT
        internal void CheckGetExtendedUDTInfo(TdsTypeInfo metaData, bool fThrow)
        {
            if (metaData.UdtTypeInfo?.Type == null)
            { // If null, we have not obtained extended info.
                string aqn = metaData.UdtTypeInfo?.AssemblyQualifiedName;
                if (!string.IsNullOrEmpty(aqn) && SqlUdtRegistry.TryGetByName(aqn, out SqlUdtRegistration reg))
                {
                    metaData.UdtTypeInfo.Type = reg.ClrType;
                }
                else if (SqlUdtRegistry.TryGetBySchemaAndName(metaData.UdtTypeInfo?.SchemaName, metaData.UdtTypeInfo?.TypeName, out reg))
                {
                    metaData.UdtTypeInfo.Type = reg.ClrType;
                }

                if (fThrow && metaData.UdtTypeInfo?.Type == null)
                {
                    throw SQL.UDTUnexpectedResult(metaData.UdtTypeInfo?.AssemblyQualifiedName);
                }
            }
        }

        internal object GetUdtValue(object value, TdsTypeInfo metaData, bool returnDBNull)
        {
            if (returnDBNull && ADP.IsNull(value))
            {
                return DBNull.Value;
            }

            object o = null;

            // Since the serializer doesn't handle nulls...
            if (ADP.IsNull(value))
            {
                Type t = metaData.UdtTypeInfo?.Type;
                Debug.Assert(t != null, "Unexpected null of udtType on GetUdtValue!");
                o = SqlUdtRegistry.GetRequired(t).GetNull();
                Debug.Assert(o != null);
                return o;
            }
            else
            {
                Type t = metaData.UdtTypeInfo?.Type;
                byte[] data = (byte[])value;
                if (t != null && Morion.SqlClient.SqlUdtRegistry.TryGet(t, out Morion.SqlClient.SqlUdtRegistration reg) && reg.DeserializeFromBytes != null)
                {
                    o = reg.DeserializeFromBytes(data);
                }
                else
                {
                    using MemoryStream stm = new MemoryStream(data);
                    o = Server.SerializationHelperSql9.Deserialize(stm, t);
                }

                Debug.Assert(o != null, "object could NOT be created");
                return o;
            }
        }

        internal byte[] GetBytes(object o, out int maxSize)
        {
            Type t = o.GetType();
            Morion.SqlClient.SqlUdtRegistration reg = null;
            SqlUdtInfo attr;
            if (Morion.SqlClient.SqlUdtRegistry.TryGet(t, out reg))
            {
                attr = reg.CachedUdtInfo;
                if (attr == null)
                {
                    attr = GetInfoFromType(t);
                    reg.CachedUdtInfo = attr;
                }
            }
            else
            {
                attr = GetInfoFromType(t);
            }
            maxSize = attr.MaxByteSize;

            if (maxSize < -1 || maxSize >= ushort.MaxValue)
            {
                throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_InvalidUdtSize, t.FullName));
            }

            if (reg?.SerializeToBytes != null)
            {
                return reg.SerializeToBytes(o);
            }

            byte[] retval;

            using (MemoryStream stm = new MemoryStream(maxSize < 0 ? 0 : maxSize))
            {
                Server.SerializationHelperSql9.Serialize(stm, o);
                retval = stm.ToArray();
            }
            return retval;
        }

        private SqlUdtInfo GetInfoFromType(Type t)
        {
            Debug.Assert(t != null, "Type object can't be NULL");
            Type orig = t;
            do
            {
                SqlUdtInfo attr = SqlUdtInfo.TryGetFromType(t);
                if (attr != null)
                {
                    return attr;
                }

                t = t.BaseType;
            }
            while (t != null);

            throw SQL.UDTInvalidSqlType(orig.AssemblyQualifiedName);
        }
    }
}
