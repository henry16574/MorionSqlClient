// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.SqlServer.Server;
using Microsoft.Win32;
using IsolationLevel = System.Data.IsolationLevel;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

#if NETFRAMEWORK
using System.Reflection;
using System.Security.Permissions;
#endif

namespace Microsoft.Data.Common
{
    internal static partial class ADP
    {
#region CommandBuilder, Command, BulkCopy

        internal static void IsNullOrSqlType(object value, out bool isNull, out bool isSqlType)
        {
            if ((value is null) || (value == DBNull.Value))
            {
                isNull = true;
                isSqlType = false;
            }
            else
            {
                if (value is INullable nullable)
                {
                    isNull = nullable.IsNull;
                    // Duplicated from DataStorage.cs
                    // For back-compat, SqlXml is not in this list
                    isSqlType = ((value is SqlBinary) ||
                                (value is SqlBoolean) ||
                                (value is SqlByte) ||
                                (value is SqlBytes) ||
                                (value is SqlChars) ||
                                (value is SqlDateTime) ||
                                (value is SqlDecimal) ||
                                (value is SqlDouble) ||
                                (value is SqlGuid) ||
                                (value is SqlInt16) ||
                                (value is SqlInt32) ||
                                (value is SqlInt64) ||
                                (value is SqlMoney) ||
                                (value is SqlSingle) ||
                                (value is SqlString));
                }
                else
                {
                    isNull = false;
                    isSqlType = false;
                }
            }
        }

        private static Version s_systemDataVersion;

        internal static Version GetAssemblyVersion()
        {
            // NOTE: Using lazy thread-safety since we don't care if two threads both happen to update the value at the same time
            if (s_systemDataVersion is null)
            {
                s_systemDataVersion = new Version(ThisAssembly.FileVersion);
            }

            return s_systemDataVersion;
        }


        private const string ONDEMAND_PREFIX = "-ondemand";
        private const string AZURE_SYNAPSE = ".sql.azuresynapse.";
        private const string AZURE_SYNAPSE_ONDEMAND = ONDEMAND_PREFIX + AZURE_SYNAPSE;
        private const string PRIVATELINK = ".privatelink";
        private static readonly char[] s_dataSourceHostTerminators = { '\\', ',' };
        private const string FABRIC_DATAWAREHOUSE = "datawarehouse.fabric.microsoft.com";
        private const string PBI_DATAWAREHOUSE = "datawarehouse.pbidedicated.microsoft.com";
        private const string PBI_DATAWAREHOUSE2 = ".pbidedicated.microsoft.com";
        private const string PBI_DATAWAREHOUSE3 = ".pbidedicated.windows.net";
        private const string AZURE_SQL = ".database.windows.net";
        private const string AZURE_SQL_GERMANY = ".database.cloudapi.de";
        private const string AZURE_SQL_USGOV = ".database.usgovcloudapi.net";
        private const string AZURE_SQL_CHINA = ".database.chinacloudapi.cn";
        private const string AZURE_SQL_FABRIC = ".database.fabric.microsoft.com";

        /// <summary>
        /// Represents a collection of Azure SQL Server endpoint URLs for various regions and environments.
        /// </summary>
        /// <remarks>This array includes endpoint URLs for Azure SQL in global, Germany, US Government,
        /// China, and Fabric environments. These endpoints are used to identify and interact with Azure SQL services
        /// in their respective regions or environments.</remarks>
        internal static readonly string[] s_azureSqlServerEndpoints = { AZURE_SQL,
                                                                        AZURE_SQL_GERMANY,
                                                                        AZURE_SQL_USGOV,
                                                                        AZURE_SQL_CHINA,
                                                                        AZURE_SQL_FABRIC };

        /// <summary>
        /// Contains endpoint strings for Azure SQL Server on-demand services.
        /// Each entry is a combination of the ONDEMAND_PREFIX and a specific Azure SQL endpoint string.
        /// Example format: "ondemand.database.windows.net".
        /// </summary>
        internal static readonly string[] s_azureSqlServerOnDemandEndpoints = { ONDEMAND_PREFIX + AZURE_SQL,
                                                                                ONDEMAND_PREFIX + AZURE_SQL_GERMANY,
                                                                                ONDEMAND_PREFIX + AZURE_SQL_USGOV,
                                                                                ONDEMAND_PREFIX + AZURE_SQL_CHINA,
                                                                                ONDEMAND_PREFIX + AZURE_SQL_FABRIC };
        /// <summary>
        /// Represents a collection of endpoint identifiers for Azure Synapse and related services.
        /// </summary>
        /// <remarks>This array contains predefined endpoint strings used to identify Azure Synapse and
        /// associated services, such as Fabric Data Warehouse and Power BI Data Warehouse.</remarks>
        internal static readonly string[] s_azureSynapseEndpoints = { FABRIC_DATAWAREHOUSE,
                                                                      PBI_DATAWAREHOUSE,
                                                                      PBI_DATAWAREHOUSE2,
                                                                      PBI_DATAWAREHOUSE3 };

        internal static readonly string[] s_azureSynapseOnDemandEndpoints = [.. s_azureSqlServerOnDemandEndpoints, .. s_azureSynapseEndpoints];

        internal static bool IsAzureSynapseOnDemandEndpoint(string dataSource)
        {
            return IsEndpoint(dataSource, s_azureSynapseOnDemandEndpoints)
                || dataSource.IndexOf(AZURE_SYNAPSE_ONDEMAND, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Determines whether the data source addresses an Azure Synapse Analytics <em>dedicated</em>
        /// SQL pool.
        /// </summary>
        /// <remarks>Like <see cref="IsAzureSynapseOnDemandEndpoint"/>, this recognises Synapse by the
        /// ".sql.azuresynapse." host segment rather than a list of cloud domains. Dedicated pools are
        /// addressed as "&lt;workspace&gt;.sql.azuresynapse.&lt;cloud suffix&gt;", while serverless
        /// (on-demand) pools carry an "-ondemand" suffix on the workspace name, including Private Link
        /// names ("&lt;workspace&gt;-ondemand.privatelink.sql.azuresynapse...."), and are excluded.
        /// Only the host name is inspected: the protocol prefix, port and instance/pipe name are
        /// ignored, and the segment must directly follow the workspace label (optionally followed by
        /// ".privatelink"). Because no list of cloud suffixes is maintained, labels after the
        /// segment are not validated, so a custom DNS name such as
        /// "&lt;workspace&gt;.sql.azuresynapse.net.example" is still treated as Synapse.</remarks>
        internal static bool IsAzureSynapseDedicatedPoolEndpoint(string dataSource)
        {
            if (string.IsNullOrEmpty(dataSource))
            {
                return false;
            }

            GetDataSourceHostRange(dataSource, out int hostStart, out int hostEnd);
            int synapse = dataSource.IndexOf(AZURE_SYNAPSE, hostStart, hostEnd - hostStart, StringComparison.OrdinalIgnoreCase);
            if (synapse <= hostStart)
            {
                return false;
            }

            int workspaceEnd = synapse;
            if (EndsWithOrdinalIgnoreCase(dataSource, hostStart, workspaceEnd, PRIVATELINK))
            {
                workspaceEnd -= PRIVATELINK.Length;
            }

            int workspaceLength = workspaceEnd - hostStart;
            // Synapse workspace names cannot contain '.', so the segment must follow a single label.
            return workspaceLength > 0
                && dataSource.IndexOf('.', hostStart, workspaceLength) < 0
                && !EndsWithOrdinalIgnoreCase(dataSource, hostStart, workspaceEnd, ONDEMAND_PREFIX);
        }

        // Locates, without allocating, the host within a data source of the form
        // "[protocol:]host[\instance][,port]", including named pipe forms such as
        // "np:\\host\pipe\sql\query". The host occupies [start, end) of dataSource.
        internal static void GetDataSourceHostRange(string dataSource, out int start, out int end)
        {
            start = 0;
            end = dataSource.Length;
            TrimRange(dataSource, ref start, ref end);

            int colon = dataSource.IndexOf(':', start, end - start);
            if (colon >= 0)
            {
                start = colon + 1;
                TrimRange(dataSource, ref start, ref end);
            }
            while (start < end && dataSource[start] == '\\')
            {
                start++;
            }

            int separator = dataSource.IndexOfAny(s_dataSourceHostTerminators, start, end - start);
            if (separator >= 0)
            {
                end = separator;
            }
            TrimRange(dataSource, ref start, ref end);
        }

        internal static void TrimRange(string value, ref int start, ref int end)
        {
            while (start < end && char.IsWhiteSpace(value[start]))
            {
                start++;
            }
            while (end > start && char.IsWhiteSpace(value[end - 1]))
            {
                end--;
            }
        }

        // Returns whether value[start, end) ends with suffix, using an ordinal, case-insensitive comparison.
        internal static bool EndsWithOrdinalIgnoreCase(string value, int start, int end, string suffix)
            => end - start >= suffix.Length
                && string.Compare(value, end - suffix.Length, suffix, 0, suffix.Length, StringComparison.OrdinalIgnoreCase) == 0;

        internal static bool IsAzureSqlServerEndpoint(string dataSource)
        {
            return IsEndpoint(dataSource, s_azureSqlServerEndpoints);
        }

        // This method assumes dataSource parameter is in TCP connection string format.
        private static bool IsEndpoint(string dataSource, string[] endpoints)
        {
            int length = dataSource.Length;
            // remove server port
            int foundIndex = dataSource.LastIndexOf(',');
            if (foundIndex >= 0)
            {
                length = foundIndex;
            }

            // Safeguard LastIndexOf call to avoid ArgumentOutOfRangeException when length is 0
            if (length > 0)
            {
                // check for the instance name
                foundIndex = dataSource.LastIndexOf('\\', length - 1, length - 1);
            }
            else
            {
                foundIndex = -1;
            }

            if (foundIndex > 0)
            {
                length = foundIndex;
            }

            // trim trailing whitespace
            while (length > 0 && char.IsWhiteSpace(dataSource[length - 1]))
            {
                length -= 1;
            }

            // check if servername ends with any endpoints
            foreach (var endpoint in endpoints)
            {
                if (length >= endpoint.Length)
                {
                    if (string.Compare(dataSource, length - endpoint.Length, endpoint, 0, endpoint.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal static ArgumentException SingleValuedProperty(string propertyName, string value)
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_SingleValuedProperty, propertyName, value));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentException DoubleValuedProperty(string propertyName, string value1, string value2)
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_DoubleValuedProperty, propertyName, value1, value2));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentException InvalidPrefixSuffix()
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_InvalidPrefixSuffix));
            TraceExceptionAsReturnValue(e);
            return e;
        }
#endregion

#region DbConnectionOptions, DataAccess
        internal static ArgumentException ConnectionStringSyntax(int index) => Argument(StringsHelper.GetString(Strings.ADP_ConnectionStringSyntax, index));

        internal static ArgumentException KeywordNotSupported(string keyword) => Argument(StringsHelper.GetString(Strings.ADP_KeywordNotSupported, keyword));

        internal static Exception InvalidConnectionOptionValue(string key) => InvalidConnectionOptionValue(key, null);

        internal static Exception InvalidConnectionOptionValue(string key, Exception inner)
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidConnectionOptionValue, key), inner);

        internal static Exception InvalidConnectionOptionValueLength(string key, int limit)
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidConnectionOptionValueLength, key, limit));

        internal static Exception MissingConnectionOptionValue(string key, string requiredAdditionalKey)
            => Argument(StringsHelper.GetString(Strings.ADP_MissingConnectionOptionValue, key, requiredAdditionalKey));

        internal static InvalidOperationException InvalidDataDirectory() => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidDataDirectory));

        internal static ArgumentException CollectionRemoveInvalidObject(Type itemType, ICollection collection)
            => Argument(StringsHelper.GetString(Strings.ADP_CollectionRemoveInvalidObject, itemType.Name, collection.GetType().Name)); // MDAC 68201

        internal static ArgumentNullException CollectionNullValue(string parameter, Type collection, Type itemType)
            => ArgumentNull(parameter, StringsHelper.GetString(Strings.ADP_CollectionNullValue, collection.Name, itemType.Name));

        internal static IndexOutOfRangeException CollectionIndexInt32(int index, Type collection, int count)
            => IndexOutOfRange(StringsHelper.GetString(Strings.ADP_CollectionIndexInt32, index.ToString(CultureInfo.InvariantCulture), collection.Name, count.ToString(CultureInfo.InvariantCulture)));

        internal static IndexOutOfRangeException CollectionIndexString(Type itemType, string propertyName, string propertyValue, Type collection)
            => IndexOutOfRange(StringsHelper.GetString(Strings.ADP_CollectionIndexString, itemType.Name, propertyName, propertyValue, collection.Name));

        internal static InvalidCastException CollectionInvalidType(Type collection, Type itemType, object invalidValue)
            => InvalidCast(StringsHelper.GetString(Strings.ADP_CollectionInvalidType, collection.Name, itemType.FullName, invalidValue.GetType().FullName));

        internal static ArgumentException ConvertFailed(Type fromType, Type toType, Exception innerException)
            => ADP.Argument(StringsHelper.GetString(Strings.SqlConvert_ConvertFailed, fromType.FullName, toType.FullName), innerException);

        internal static ArgumentException InvalidMinMaxPoolSizeValues()
            => ADP.Argument(StringsHelper.GetString(Strings.ADP_InvalidMinMaxPoolSizeValues));
#endregion

#region DbConnection
        private static string ConnectionStateMsg(ConnectionState state)
        { // MDAC 82165, if the ConnectionState enum to msg the localization looks weird
            return state switch
            {
                (ConnectionState.Closed) => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg_Closed),
                (ConnectionState.Connecting | ConnectionState.Broken) => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg_Closed),
                (ConnectionState.Connecting) => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg_Connecting),
                (ConnectionState.Open) => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg_Open),
                (ConnectionState.Open | ConnectionState.Executing) => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg_OpenExecuting),
                (ConnectionState.Open | ConnectionState.Fetching) => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg_OpenFetching),
                _ => StringsHelper.GetString(Strings.ADP_ConnectionStateMsg, state.ToString()),
            };
        }

        internal static ArgumentOutOfRangeException InvalidIsolationLevel(IsolationLevel value)
        {
            // @TODO: Use single line debug assert?
            #if DEBUG
            switch (value)
            {
                case IsolationLevel.Unspecified:
                case IsolationLevel.Chaos:
                case IsolationLevel.ReadUncommitted:
                case IsolationLevel.ReadCommitted:
                case IsolationLevel.RepeatableRead:
                case IsolationLevel.Serializable:
                case IsolationLevel.Snapshot:
                    Debug.Fail("valid IsolationLevel " + value.ToString());
                    break;
            }
            #endif

            return InvalidEnumerationValue(typeof(IsolationLevel), (int)value);
        }

        internal static InvalidOperationException NoConnectionString()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_NoConnectionString));

        internal static NotImplementedException MethodNotImplemented([CallerMemberName] string methodName = "")
        {
            NotImplementedException e = new(methodName);
            TraceExceptionAsReturnValue(e);
            return e;
        }
#endregion

#region Stream
        internal static Exception StreamClosed([CallerMemberName] string method = "") => InvalidOperation(StringsHelper.GetString(Strings.ADP_StreamClosed, method));

        internal static Exception InvalidSeekOrigin(string parameterName) => ArgumentOutOfRange(StringsHelper.GetString(Strings.ADP_InvalidSeekOrigin), parameterName);

        internal static IOException ErrorReadingFromStream(Exception internalException) => IO(StringsHelper.GetString(Strings.SqlMisc_StreamErrorMessage), internalException);
#endregion

#region Generic Data Provider Collection
        internal static ArgumentException ParametersIsNotParent(Type parameterType, ICollection collection)
            => Argument(StringsHelper.GetString(Strings.ADP_CollectionIsNotParent, parameterType.Name, collection.GetType().Name));

        internal static ArgumentException ParametersIsParent(Type parameterType, ICollection collection)
            => Argument(StringsHelper.GetString(Strings.ADP_CollectionIsNotParent, parameterType.Name, collection.GetType().Name));
#endregion

#region ConnectionUtil
        internal enum InternalErrorCode
        {
            UnpooledObjectHasOwner = 0,
            UnpooledObjectHasWrongOwner = 1,
            PushingObjectSecondTime = 2,
            PooledObjectHasOwner = 3,
            PooledObjectInPoolMoreThanOnce = 4,
            CreateObjectReturnedNull = 5,
            NewObjectCannotBePooled = 6,
            NonPooledObjectUsedMoreThanOnce = 7,
            AttemptingToPoolOnRestrictedToken = 8,
            //          ConnectionOptionsInUse                                  =  9,
            ConvertSidToStringSidWReturnedNull = 10,
            //          UnexpectedTransactedObject                              = 11,
            AttemptingToConstructReferenceCollectionOnStaticObject = 12,
            AttemptingToEnlistTwice = 13,
            CreateReferenceCollectionReturnedNull = 14,
            PooledObjectWithoutPool = 15,
            UnexpectedWaitAnyResult = 16,
            SynchronousConnectReturnedPending = 17,
            CompletedConnectReturnedPending = 18,

            NameValuePairNext = 20,
            InvalidParserState1 = 21,
            InvalidParserState2 = 22,
            InvalidParserState3 = 23,

            InvalidBuffer = 30,

            UnimplementedSMIMethod = 40,
            InvalidSmiCall = 41,

            SqlDependencyObtainProcessDispatcherFailureObjectHandle = 50,
            SqlDependencyProcessDispatcherFailureCreateInstance = 51,

            SqlDependencyCommandHashIsNotAssociatedWithNotification = 53,

            UnknownTransactionFailure = 60,
        }

        internal static Exception InternalError(InternalErrorCode internalError)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InternalProviderError, (int)internalError));

        internal static Exception ClosedConnectionError() => InvalidOperation(StringsHelper.GetString(Strings.ADP_ClosedConnectionError));
        internal static Exception ConnectionAlreadyOpen(ConnectionState state)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_ConnectionAlreadyOpen, ADP.ConnectionStateMsg(state)));

        internal static Exception TransactionPresent() => InvalidOperation(StringsHelper.GetString(Strings.ADP_TransactionPresent));

        internal static Exception LocalTransactionPresent() => InvalidOperation(StringsHelper.GetString(Strings.ADP_LocalTransactionPresent));

        internal static Exception OpenConnectionPropertySet(string property, ConnectionState state)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_OpenConnectionPropertySet, property, ADP.ConnectionStateMsg(state)));

        internal static Exception EmptyDatabaseName() => Argument(StringsHelper.GetString(Strings.ADP_EmptyDatabaseName));

        internal enum ConnectionError
        {
            BeginGetConnectionReturnsNull,
            GetConnectionReturnsNull,
            ConnectionOptionsMissing,
            CouldNotSwitchToClosedPreviouslyOpenedState,
            InvalidSourceStateForSetInnerConnectionTo,
            FailedToCommitSetInnerConnectionTo,
            InvalidSourceStateForSetInnerConnectionEvent,
            FailedToCommitSetInnerConnectionEvent,
        }

        internal static Exception InternalConnectionError(ConnectionError internalError)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InternalConnectionError, (int)internalError));

        internal static Exception InvalidConnectRetryCountValue() => Argument(StringsHelper.GetString(Strings.SQLCR_InvalidConnectRetryCountValue));

        internal static Exception InvalidConnectRetryIntervalValue() => Argument(StringsHelper.GetString(Strings.SQLCR_InvalidConnectRetryIntervalValue));
#endregion

#region DbDataReader
        internal static Exception DataReaderClosed([CallerMemberName] string method = "")
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_DataReaderClosed, method));

        internal static ArgumentOutOfRangeException InvalidSourceBufferIndex(int maxLen, long srcOffset, string parameterName)
            => ArgumentOutOfRange(StringsHelper.GetString(Strings.ADP_InvalidSourceBufferIndex,
                                                          maxLen.ToString(CultureInfo.InvariantCulture),
                                                          srcOffset.ToString(CultureInfo.InvariantCulture)), parameterName);

        internal static ArgumentOutOfRangeException InvalidDestinationBufferIndex(int maxLen, int dstOffset, string parameterName)
            => ArgumentOutOfRange(StringsHelper.GetString(Strings.ADP_InvalidDestinationBufferIndex,
                                                          maxLen.ToString(CultureInfo.InvariantCulture),
                                                          dstOffset.ToString(CultureInfo.InvariantCulture)), parameterName);

        internal static IndexOutOfRangeException InvalidBufferSizeOrIndex(int numBytes, int bufferIndex)
            => IndexOutOfRange(StringsHelper.GetString(Strings.SQL_InvalidBufferSizeOrIndex,
                                                       numBytes.ToString(CultureInfo.InvariantCulture),
                                                       bufferIndex.ToString(CultureInfo.InvariantCulture)));

        internal static Exception InvalidDataLength(long length)
            => IndexOutOfRange(StringsHelper.GetString(Strings.SQL_InvalidDataLength, length.ToString(CultureInfo.InvariantCulture)));

        internal static void SetCurrentTransaction(Transaction transaction) => Transaction.Current = transaction;

        internal static Exception NonSeqByteAccess(long badIndex, long currIndex, string method)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_NonSeqByteAccess,
                                                        badIndex.ToString(CultureInfo.InvariantCulture),
                                                        currIndex.ToString(CultureInfo.InvariantCulture),
                                                        method));

        internal static Exception NegativeParameter(string parameterName) => InvalidOperation(StringsHelper.GetString(Strings.ADP_NegativeParameter, parameterName));

        internal static InvalidOperationException AsyncOperationPending() => InvalidOperation(StringsHelper.GetString(Strings.ADP_PendingAsyncOperation));
#endregion

#region IDbCommand
        // IDbCommand.CommandType
        internal static ArgumentOutOfRangeException InvalidCommandType(CommandType value)
        {
#if DEBUG
            switch (value)
            {
                case CommandType.Text:
                case CommandType.StoredProcedure:
                case CommandType.TableDirect:
                    Debug.Assert(false, "valid CommandType " + value.ToString());
                    break;
            }
#endif
            return InvalidEnumerationValue(typeof(CommandType), (int)value);
        }

        internal static Exception TooManyRestrictions(string collectionName)
            => Argument(StringsHelper.GetString(Strings.MDF_TooManyRestrictions, collectionName));

        internal static Exception CommandTextRequired(string method)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_CommandTextRequired, method));

        internal static Exception UninitializedParameterSize(int index, Type dataType)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_UninitializedParameterSize, index.ToString(CultureInfo.InvariantCulture), dataType.Name));

        internal static Exception PrepareParameterType(DbCommand cmd)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_PrepareParameterType, cmd.GetType().Name));

        internal static Exception PrepareParameterSize(DbCommand cmd)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_PrepareParameterSize, cmd.GetType().Name));

        internal static Exception PrepareParameterScale(DbCommand cmd, string type)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_PrepareParameterScale, cmd.GetType().Name, type));

        internal static Exception MismatchedAsyncResult(string expectedMethod, string gotMethod)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_MismatchedAsyncResult, expectedMethod, gotMethod));

        // IDataParameter.SourceVersion
        internal static ArgumentOutOfRangeException InvalidDataRowVersion(DataRowVersion value)
        {
#if DEBUG
            switch (value)
            {
                case DataRowVersion.Default:
                case DataRowVersion.Current:
                case DataRowVersion.Original:
                case DataRowVersion.Proposed:
                    Debug.Fail($"Invalid DataRowVersion {value}");
                    break;
            }
#endif
            return InvalidEnumerationValue(typeof(DataRowVersion), (int)value);
        }

        internal static ArgumentOutOfRangeException NotSupportedCommandBehavior(CommandBehavior value, string method)
            => NotSupportedEnumerationValue(typeof(CommandBehavior), value.ToString(), method);

        internal static ArgumentException BadParameterName(string parameterName)
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_BadParameterName, parameterName));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static Exception NullOutputParameterValueForVector(string paramName)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_NullOutputParameterValueForVector, paramName));

        internal static ArgumentException InvalidVectorHeader()
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidVectorHeader));

        internal static Exception InvalidJsonStringForVector(string value, Exception inner)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidJsonStringForVector, value), inner);

        internal static Exception DeriveParametersNotSupported(IDbCommand value)
            => DataAdapter(StringsHelper.GetString(Strings.ADP_DeriveParametersNotSupported, value.GetType().Name, value.CommandType.ToString()));

        internal static Exception NoStoredProcedureExists(string sproc) => InvalidOperation(StringsHelper.GetString(Strings.ADP_NoStoredProcedureExists, sproc));

        internal static Exception InvalidCommandTimeout(int value, [CallerMemberName] string property = "")
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidCommandTimeout, value.ToString(CultureInfo.InvariantCulture)), property);
#endregion

#region SqlMetaDataFactory
        internal static Exception DataTableDoesNotExist(string collectionName)
            => Argument(StringsHelper.GetString(Strings.MDF_DataTableDoesNotExist, collectionName));

        // IDbCommand.UpdateRowSource
        internal static ArgumentOutOfRangeException InvalidUpdateRowSource(UpdateRowSource value)
        {
#if DEBUG
            switch (value)
            {
                case UpdateRowSource.None:
                case UpdateRowSource.OutputParameters:
                case UpdateRowSource.FirstReturnedRecord:
                case UpdateRowSource.Both:
                    Debug.Fail("valid UpdateRowSource " + value.ToString());
                    break;
            }
#endif
            return InvalidEnumerationValue(typeof(UpdateRowSource), (int)value);
        }

        internal static Exception QueryFailed(string collectionName, Exception e)
            => InvalidOperation(StringsHelper.GetString(Strings.MDF_QueryFailed, collectionName), e);

        internal static Exception NoColumns() => Argument(StringsHelper.GetString(Strings.MDF_NoColumns));

        internal static InvalidOperationException ConnectionRequired(string method)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_ConnectionRequired, method));

        internal static InvalidOperationException OpenConnectionRequired(string method, ConnectionState state)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_OpenConnectionRequired, method, ADP.ConnectionStateMsg(state)));

        internal static Exception OpenReaderExists(bool marsOn) => OpenReaderExists(null, marsOn);

        internal static Exception OpenReaderExists(Exception e, bool marsOn)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_OpenReaderExists, marsOn ? ADP.Command : ADP.Connection), e);

        internal static Exception InvalidXmlInvalidValue(string collectionName, string columnName)
            => Argument(StringsHelper.GetString(Strings.MDF_InvalidXmlInvalidValue, collectionName, columnName));

        internal static Exception CollectionNameIsNotUnique(string collectionName)
            => Argument(StringsHelper.GetString(Strings.MDF_CollectionNameISNotUnique, collectionName));

        internal static Exception UnableToBuildCollection(string collectionName)
            => Argument(StringsHelper.GetString(Strings.MDF_UnableToBuildCollection, collectionName));

        internal static Exception UndefinedCollection(string collectionName)
            => Argument(StringsHelper.GetString(Strings.MDF_UndefinedCollection, collectionName));

        internal static Exception UnsupportedVersion(string collectionName) => Argument(StringsHelper.GetString(Strings.MDF_UnsupportedVersion, collectionName));

        internal static Exception AmbiguousCollectionName(string collectionName)
            => Argument(StringsHelper.GetString(Strings.MDF_AmbiguousCollectionName, collectionName));

        internal static Exception MissingRestrictionRow() => Argument(StringsHelper.GetString(Strings.MDF_MissingRestrictionRow));

        internal static Exception UndefinedPopulationMechanism(string populationMechanism)
#if NETFRAMEWORK
            => Argument(StringsHelper.GetString(Strings.MDF_UndefinedPopulationMechanism, populationMechanism));
#else
            => throw new NotImplementedException();
#endif
#endregion

#region DbConnectionPool and related
        internal static Exception PooledOpenTimeout()
            => ADP.InvalidOperation(StringsHelper.GetString(Strings.ADP_PooledOpenTimeout));

        internal static Exception IsolationLevelResetTimeout()
            => ADP.InvalidOperation(StringsHelper.GetString(Strings.ADP_IsolationLevelResetTimeout));

        internal static Exception NonPooledOpenTimeout()
            => ADP.TimeoutException(StringsHelper.GetString(Strings.ADP_NonPooledOpenTimeout));
#endregion

#region DbProviderException
        internal static InvalidOperationException TransactionConnectionMismatch()
            => Provider(StringsHelper.GetString(Strings.ADP_TransactionConnectionMismatch));

        internal static InvalidOperationException TransactionRequired(string method)
            => Provider(StringsHelper.GetString(Strings.ADP_TransactionRequired, method));

        internal static InvalidOperationException TransactionCompletedButNotDisposed() => Provider(StringsHelper.GetString(Strings.ADP_TransactionCompletedButNotDisposed));

#endregion

#region SqlMetaData, SqlTypes
        internal static Exception InvalidMetaDataValue() => ADP.Argument(StringsHelper.GetString(Strings.ADP_InvalidMetaDataValue));

        internal static InvalidOperationException NonSequentialColumnAccess(int badCol, int currCol)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_NonSequentialColumnAccess,
                                                        badCol.ToString(CultureInfo.InvariantCulture),
                                                        currCol.ToString(CultureInfo.InvariantCulture)));
#endregion

#region IDataParameter
        internal static ArgumentException InvalidDataType(TypeCode typecode) => Argument(StringsHelper.GetString(Strings.ADP_InvalidDataType, typecode.ToString()));

        internal static ArgumentException UnknownDataType(Type dataType) => Argument(StringsHelper.GetString(Strings.ADP_UnknownDataType, dataType.FullName));

        internal static ArgumentException DbTypeNotSupported(DbType type, Type enumtype)
            => Argument(StringsHelper.GetString(Strings.ADP_DbTypeNotSupported, type.ToString(), enumtype.Name));

        internal static ArgumentException UnknownDataTypeCode(Type dataType, TypeCode typeCode)
            => Argument(StringsHelper.GetString(Strings.ADP_UnknownDataTypeCode, ((int)typeCode).ToString(CultureInfo.InvariantCulture), dataType.FullName));

        internal static ArgumentException InvalidOffsetValue(int value)
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidOffsetValue, value.ToString(CultureInfo.InvariantCulture)));

        internal static ArgumentOutOfRangeException InvalidParameterDirection(ParameterDirection value)
        {
            // @TODO: Use single line debug assert?
            #if DEBUG
            switch (value)
            {
                case ParameterDirection.Input:
                case ParameterDirection.Output:
                case ParameterDirection.InputOutput:
                case ParameterDirection.ReturnValue:
                    Debug.Fail("valid ParameterDirection " + value.ToString());
                    break;
            }
            #endif

            return InvalidEnumerationValue(typeof(ParameterDirection), (int)value);
        }

        internal static ArgumentException InvalidSizeValue(int value)
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidSizeValue, value.ToString(CultureInfo.InvariantCulture)));

        internal static ArgumentException ParameterValueOutOfRange(SqlDecimal value) => ADP.Argument(StringsHelper.GetString(Strings.ADP_ParameterValueOutOfRange, value.ToString()));

        internal static ArgumentException ParameterValueOutOfRange(string value) => ADP.Argument(StringsHelper.GetString(Strings.ADP_ParameterValueOutOfRange, value));

        internal static ArgumentException VersionDoesNotSupportDataType(string typeName) => Argument(StringsHelper.GetString(Strings.ADP_VersionDoesNotSupportDataType, typeName));

        internal static Exception ParameterConversionFailed(object value, Type destType, Exception inner)
        {
            Debug.Assert(value != null, "null value on conversion failure");
            Debug.Assert(inner != null, "null inner on conversion failure");

            Exception e;
            string message = StringsHelper.GetString(Strings.ADP_ParameterConversionFailed, value.GetType().Name, destType.Name);
            if (inner is ArgumentException)
            {
                e = new ArgumentException(message, inner);
            }
            else if (inner is FormatException)
            {
                e = new FormatException(message, inner);
            }
            else if (inner is InvalidCastException)
            {
                e = new InvalidCastException(message, inner);
            }
            else if (inner is OverflowException)
            {
                e = new OverflowException(message, inner);
            }
            else
            {
                e = inner;
            }
            TraceExceptionAsReturnValue(e);
            return e;
        }
#endregion

#region IDataParameterCollection
        internal static Exception ParametersMappingIndex(int index, DbParameterCollection collection) => CollectionIndexInt32(index, collection.GetType(), collection.Count);

        internal static Exception ParametersSourceIndex(string parameterName, DbParameterCollection collection, Type parameterType)
            => CollectionIndexString(parameterType, ADP.ParameterName, parameterName, collection.GetType());

        internal static Exception ParameterNull(string parameter, DbParameterCollection collection, Type parameterType)
            => CollectionNullValue(parameter, collection.GetType(), parameterType);

        internal static Exception InvalidParameterType(DbParameterCollection collection, Type parameterType, object invalidValue)
            => CollectionInvalidType(collection.GetType(), parameterType, invalidValue);
#endregion

#region IDbTransaction
        internal static Exception ParallelTransactionsNotSupported(DbConnection obj)
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_ParallelTransactionsNotSupported, obj.GetType().Name));

        internal static Exception TransactionZombied(DbTransaction obj) => InvalidOperation(StringsHelper.GetString(Strings.ADP_TransactionZombied, obj.GetType().Name));
#endregion

#region DbProviderConfigurationHandler
        internal static InvalidOperationException InvalidMixedUsageOfSecureAndClearCredential()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfSecureAndClearCredential));

        internal static ArgumentException InvalidMixedArgumentOfSecureAndClearCredential()
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfSecureAndClearCredential));

        internal static InvalidOperationException InvalidMixedUsageOfSecureCredentialAndIntegratedSecurity()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfSecureCredentialAndIntegratedSecurity));

        internal static ArgumentException InvalidMixedArgumentOfSecureCredentialAndIntegratedSecurity()
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfSecureCredentialAndIntegratedSecurity));

        internal static InvalidOperationException InvalidMixedUsageOfAccessTokenAndIntegratedSecurity()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAccessTokenAndIntegratedSecurity));

        internal static InvalidOperationException InvalidMixedUsageOfAccessTokenAndUserIDPassword()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAccessTokenAndUserIDPassword));

        internal static InvalidOperationException InvalidMixedUsageOfAccessTokenAndAuthentication()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAccessTokenAndAuthentication));

        internal static Exception InvalidMixedUsageOfCredentialAndAccessToken()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfCredentialAndAccessToken));

        internal static Exception InvalidMixedUsageOfAccessTokenAndTokenCallback()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAccessTokenAndTokenCallback));

        internal static Exception InvalidMixedUsageOfAccessTokenCallbackAndAuthentication()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAuthenticationAndTokenCallback));

        internal static Exception InvalidMixedUsageOfAccessTokenCallbackAndIntegratedSecurity()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAccessTokenCallbackAndIntegratedSecurity));

        internal static Exception InvalidMixedUsageOfAccessTokenProperties()
            => InvalidOperation(StringsHelper.GetString(Strings.ADP_InvalidMixedUsageOfAccessTokenProperties));
        #endregion

        internal static readonly IntPtr s_ptrZero = IntPtr.Zero;
    }
}
