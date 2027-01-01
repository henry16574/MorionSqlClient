// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
#if NET
using System.Diagnostics.CodeAnalysis;
#endif
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {

        private void CleanPartialReadReliable()
        {
            AssertReaderState(requireData: true, permitAsync: true);

            TdsOperationStatus result = TryCleanPartialRead();
            Debug.Assert(result == TdsOperationStatus.Done, "Should not pend on sync call");
            Debug.Assert(!_sharedState._dataReady, "_dataReady should be cleared");
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/Dispose/*' />
        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    Close();
                }
                base.Dispose(disposing);
            }
            catch (SqlException ex)
            {
                SqlClientEventSource.Log.TryTraceEvent("SqlDataReader.Dispose | ERR | Error Message: {0}, Stack Trace: {1}", ex.Message, ex.StackTrace);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/Close/*' />
        public override void Close()
        {
            using (SqlClientEventSource.Log.IsScopeEnabled() ? SqlClientEventScope.Create("SqlDataReader.Close | API | Object Id {0}, Command Object Id {1}", ObjectID, Command?.ObjectID) : default)
            {
                SqlStatistics statistics = null;
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);
                    TdsParserStateObject stateObj = _stateObj;

                    // Request that the current task is stopped
                    _cancelAsyncOnCloseRequested = true;
                    Interlocked.MemoryBarrier();
                    while (true)
                    {
                        Task currentTask = Volatile.Read(ref _currentTask);
                        if (currentTask != null
                            && ReferenceEquals(currentTask, Volatile.Read(ref _drainClosingOwnedTask))
                            && Volatile.Read(ref _drainClosingThreadId) == Environment.CurrentManagedThreadId)
                        {
                            break;
                        }
                        if (ReferenceEquals(currentTask, s_syncNextResultPending))
                        {
                            if (stateObj != null)
                            {
                                lock (stateObj.SyncLock)
                                {
                                    currentTask = Volatile.Read(ref _currentTask);
                                }
                            }
                            if (ReferenceEquals(currentTask, s_syncNextResultPending))
                            {
                                Thread.Yield();
                                continue;
                            }
                        }

                        if ((currentTask != null) && (!currentTask.IsCompleted))
                        {
                            try
                            {
                                // Wait for the task to complete without allocating a kernel WaitHandle
                                WaitWithoutAllocatingHandle(currentTask);

                                // Ensure that we've finished reading any pending data
                                var networkPacketTaskSource = stateObj?._networkPacketTaskSource;
                                if (networkPacketTaskSource != null)
                                {
                                    WaitWithoutAllocatingHandle(networkPacketTaskSource.Task);
                                }
                            }
                            catch (Exception)
                            {
                                // If we receive any exceptions while waiting, something has gone horribly wrong and we need to doom the connection and fast-fail the reader
                                _connection.InnerConnection.DoomThisConnection();
                                _isClosed = true;

                                if (stateObj != null)
                                {
                                    lock (stateObj.SyncLock)
                                    {
                                        _stateObj = null;
                                        _command = null;
                                        _connection = null;
                                    }
                                }

                                throw;
                            }
                            continue;
                        }

                        break;
                    }

                    // Close down any active Streams and TextReaders (this will also wait for them to finish their async tasks)
                    // NOTE: This must be done outside of the lock on the stateObj otherwise it will deadlock with CleanupAfterAsyncInvocation
                    CloseActiveSequentialStreamAndTextReader();

                    if (stateObj != null)
                    {
                        // protect against concurrent close and cancel
                        lock (stateObj.SyncLock)
                        {
                            if (_stateObj != null)
                            {  // reader not closed while we waited for the lock
                                // TryCloseInternal will clear out the snapshot when it is done
                                if (_snapshot != null)
                                {
#if DEBUG
                                    // The stack trace for replays will differ since they weren't captured during close
                                    stateObj._permitReplayStackTraceToDiffer = true;
#endif
                                    PrepareForAsyncContinuation();
                                }

                                SetTimeout(_defaultTimeoutMilliseconds);

                                // Close can be called from async methods in error cases,
                                // in which case we need to switch to syncOverAsync
                                stateObj._syncOverAsync = true;

                                if (TryCloseInternal(closeReader: true) != TdsOperationStatus.Done)
                                {
                                    throw SQL.SynchronousCallMayNotPend();
                                }
                                // DO NOT USE stateObj after this point - it has been returned to the TdsParser's session pool and potentially handed out to another thread
                            }
                        }
                    }
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        private TdsOperationStatus TryCloseInternal(bool closeReader)
        {
            TdsParser parser = _parser;
            TdsParserStateObject stateObj = _stateObj;
            bool closeConnection = (IsCommandBehavior(CommandBehavior.CloseConnection));
            bool cleanDataFailed = false;
            TdsOperationStatus result;

            try
            {
                if ((!_isClosed) && (parser != null) && (stateObj != null) && (stateObj.HasPendingData))
                {
                    // It is possible for this to be called during connection close on a
                    // broken connection, so check state first.
                    if (parser.State == TdsParserState.OpenLoggedIn)
                    {
                        // if user called read but didn't fetch any values, skip the row
                        // same applies after NextResult on ALTROW because NextResult starts rowconsumption in that case ...

                        Debug.Assert(SniContext.Snix_Read == stateObj.SniContext, $"The SniContext should be Snix_Read but it actually is {stateObj.SniContext}");

                        if (_altRowStatus == ALTROWSTATUS.AltRow)
                        {
                            _sharedState._dataReady = true;      // set _sharedState._dataReady to not confuse CleanPartialRead
                        }
                        _stateObj.SetTimeoutStateStopped();
                        if (_sharedState._dataReady)
                        {
                            cleanDataFailed = true;
                            result = TryCleanPartialRead();
                            if (result == TdsOperationStatus.Done)
                            {
                                cleanDataFailed = false;
                            }
                            else
                            {
                                return result;
                            }
                        }
#if DEBUG
                        else
                        {
                            byte token;
                            result = _stateObj.TryPeekByte(out token);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }

                            Debug.Assert(TdsParser.IsValidTdsToken(token), $"DataReady is false, but next token is invalid: {token,-2:X2}");
                        }
#endif


                        result = parser.TryRun(RunBehavior.Clean, _command, this, null, stateObj, out _);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                }

                RestoreServerSettings(parser, stateObj);
                return TdsOperationStatus.Done;
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            finally
            {
                if (closeReader)
                {
                    bool wasClosed = _isClosed;
                    _isClosed = true;
                    _fastReadPendingRowBuffer = false;
                    ReturnBufferArray(canPool: !cleanDataFailed && (parser == null || parser.State != TdsParserState.Broken));
                    ReturnColumnScratch();
                    _parser = null;
                    _stateObj = null;

                    if (_snapshot != null)
                    {
                        CleanupAfterAsyncInvocationInternal(stateObj);
                    }

                    // Note the order here is extremely important:
                    //
                    // (1) First, we remove the reader from the reference collection
                    //     to prevent it from being forced closed by the parser if
                    //     any future work occurs.
                    //
                    // (2) Next, we ensure that cancellation can no longer happen by
                    //     calling CloseSession.

                    if (Connection != null)
                    {
                        Connection.RemoveWeakReference(this);  // This doesn't catch everything -- the connection may be closed, but it prevents dead readers from clogging the collection
                    }

                    // IsClosed may be true if CloseReaderFromConnection was called - in which case, the session has already been closed
                    if (!wasClosed && stateObj != null)
                    {
                        if (!cleanDataFailed)
                        {
                            stateObj.CloseSession();
                        }
                        else
                        {
                            if (parser != null)
                            {
                                parser.State = TdsParserState.Broken; // We failed while draining data, so TDS pointer can be between tokens - cannot recover
                                parser.PutSession(stateObj);
                                parser.Connection.BreakConnection();
                            }
                        }
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)

                    // DO NOT USE stateObj after this point - it has been returned to the TdsParser's session pool and potentially handed out to another thread

                    // do not retry here
                    result = TrySetMetaData(null, false);
                    Debug.Assert(result == TdsOperationStatus.Done, "Should not pend a synchronous request");
                    _fieldNameLookup = null;

                    // if the user calls ExecuteReader(CommandBehavior.CloseConnection)
                    // then we close down the connection when we are done reading results
                    if (closeConnection)
                    {
                        if (Connection != null)
                        {
                            Connection.Close();
                        }
                    }
                    if (_command != null)
                    {
                        // cache recordsaffected to be returnable after DataReader.Close();
                        _recordsAffected = _command.InternalRecordsAffected;
                    }

                    _command = null; // we are done at this point, don't allow navigation to the connection
                    _connection = null;
                    _statistics = null;
                }
            }
        }

        internal virtual void CloseReaderFromConnection()
        {
            var parser = _parser;
            Debug.Assert(parser == null || parser.State != TdsParserState.OpenNotLoggedIn, "Reader on a connection that is not logged in");
            if ((parser != null) && (parser.State == TdsParserState.OpenLoggedIn))
            {
                // Connection is ok - proper cleanup
                // NOTE: This is NOT thread-safe
                Close();
            }
            else
            {
                // Connection is broken - quick cleanup
                // NOTE: This MUST be thread-safe as a broken connection can happen at any time

                var stateObj = _stateObj;
                _isClosed = true;
                _fastReadPendingRowBuffer = false;
                // Request that the current task is stopped
                _cancelAsyncOnCloseRequested = true;
                if (stateObj != null)
                {
                    var networkPacketTaskSource = stateObj._networkPacketTaskSource;
                    if (networkPacketTaskSource != null)
                    {
                        // If the connection is closed or broken, this will never complete
                        networkPacketTaskSource.TrySetException(ADP.ClosedConnectionError());
                    }
                    stateObj.FailPendingReadCompletion(ADP.ClosedConnectionError());
                    lock (stateObj.SyncLock)
                    {
                        if (_snapshot != null)
                        {
                            // CleanWire will do cleanup - so we don't really care about the snapshot
                            CleanupAfterAsyncInvocationInternal(stateObj, resetNetworkPacketTaskSource: false);
                        }
                        // Switch to sync to prepare for cleanwire
                        stateObj._syncOverAsync = true;
                        // Remove owner (this will allow the stateObj to be disposed after the connection is closed)
                        stateObj.RemoveOwner();
                    }
                }
            }
        }

        private TdsOperationStatus TryConsumeMetaData()
        {
            // warning:  Don't check the MetaData property within this function
            // warning:  as it will be a reentrant call
            while (_parser != null && _stateObj != null && _stateObj.HasPendingData && !_metaDataConsumed)
            {
                if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
                {
                    // Happened for DEVDIV2:180509	(SqlDataReader.ConsumeMetaData Hangs In 100% CPU Loop Forever When TdsParser._state == TdsParserState.Broken)
                    // during request for DTC address.
                    // NOTE: We doom connection for TdsParserState.Closed since it indicates that it is in some abnormal and unstable state, probably as a result of
                    // closing from another thread. In general, TdsParserState.Closed does not necessitate dooming the connection.
                    if (_parser.Connection != null)
                    {
                        _parser.Connection.DoomThisConnection();
                    }
                    throw SQL.ConnectionDoomed();
                }
                bool ignored;
                TdsOperationStatus result = _parser.TryRun(RunBehavior.ReturnImmediately, _command, this, null, _stateObj, out ignored);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                Debug.Assert(!ignored, "Parser read a row token while trying to read metadata");
            }

            return TdsOperationStatus.Done;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetDataTypeName/*' />
        public override string GetDataTypeName(int i)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                CheckMetaDataIsReady(columnIndex: i);

                return GetDataTypeNameInternal(_metaData[i]);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        private string GetDataTypeNameInternal(TdsColumnMetadata metaData)
        {
            string dataTypeName = null;

            if (metaData.DbType == SqlDbType.Udt)
            {
                dataTypeName = metaData.UdtTypeInfo?.DatabaseName + "." + metaData.UdtTypeInfo?.SchemaName + "." + metaData.UdtTypeInfo?.TypeName;
            }
            else
            { // For all other types, including Xml - use data in MetaType.
                dataTypeName = metaData.MetaType.TypeName;
            }

            return dataTypeName;
        }

        internal virtual SqlBuffer.StorageType GetVariantInternalStorageType(int i)
        {
            Debug.Assert(_data != null, "Attempting to get variant internal storage type");
            Debug.Assert(i < _data.Length, "Reading beyond data length?");

            return _data[i].VariantInternalStorageType;
        }

        internal bool IsSmallMoney(int i) => _data[i].IsSmallMoney;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetEnumerator/*' />
        public override IEnumerator GetEnumerator()
        {
            return new DbEnumerator(this, IsCommandBehavior(CommandBehavior.CloseConnection));
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetFieldType/*' />
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        public override Type GetFieldType(int i)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                CheckMetaDataIsReady(columnIndex: i);

                return GetFieldTypeInternal(_metaData[i]);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        private Type GetFieldTypeInternal(TdsColumnMetadata metaData)
        {
            Type fieldType = null;

            if (metaData.DbType == SqlDbType.Udt)
            {
                Connection.CheckGetExtendedUDTInfo(metaData, false);
                fieldType = metaData.UdtTypeInfo?.Type;
            }
            else if (metaData.DbType == SqlDbTypeExtensions.Vector)
            {
                fieldType = MetaType.GetVectorFieldType(metaData.scale, providerSpecific: false);
            }
            else
            { // For all other types, including Xml - use data in MetaType.
                fieldType = metaData.MetaType.ClassType; // Com+ type.
            }

            return fieldType;
        }

        internal virtual int GetLocaleId(int i)
        {
            TdsColumnMetadata tdsColumnMetadata = MetaData[i];
            int lcid;

            if (tdsColumnMetadata.collation != null)
            {
                lcid = tdsColumnMetadata.collation.LCID;
            }
            else
            {
                lcid = 0;
            }

            return lcid;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetName/*' />
        public override string GetName(int i)
        {
            CheckMetaDataIsReady(columnIndex: i);

            Debug.Assert(_metaData[i].column != null, "MDAC 66681");
            return _metaData[i].column;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetProviderSpecificFieldType/*' />
#if NET
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
#endif
        public override Type GetProviderSpecificFieldType(int i)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                CheckMetaDataIsReady(columnIndex: i);

                return GetProviderSpecificFieldTypeInternal(_metaData[i]);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        private Type GetProviderSpecificFieldTypeInternal(TdsColumnMetadata metaData)
        {
            Type providerSpecificFieldType = null;

            if (metaData.DbType == SqlDbType.Udt)
            {
                Connection.CheckGetExtendedUDTInfo(metaData, false);
                providerSpecificFieldType = metaData.UdtTypeInfo?.Type;
            }
            else if (metaData.DbType == SqlDbTypeExtensions.Vector)
            {
                providerSpecificFieldType = MetaType.GetVectorFieldType(
                    metaData.scale, providerSpecific: true);
            }
            else
            {
                // For all other types, including Xml - use data in MetaType.
                providerSpecificFieldType = metaData.MetaType.SqlType; // SqlType type.
            }

            return providerSpecificFieldType;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetOrdinal/*' />
        // named field access
        public override int GetOrdinal(string name)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                if (_fieldNameLookup == null)
                {
                    CheckMetaDataIsReady();
                    _fieldNameLookup = new FieldNameLookup(this, _defaultLCID);
                }
                return _fieldNameLookup.GetOrdinal(name);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetProviderSpecificValue/*' />
        public override object GetProviderSpecificValue(int i)
        {
            return GetSqlValue(i);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetProviderSpecificValues/*' />
        public override int GetProviderSpecificValues(object[] values)
        {
            return GetSqlValues(values);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSchemaTable/*' />
        public override DataTable GetSchemaTable()
        {
            SqlStatistics statistics = null;
            using (SqlClientEventSource.Log.IsScopeEnabled() ? SqlClientEventScope.Create("SqlDataReader.GetSchemaTable | API | Object Id {0}, Command Object Id {1}", ObjectID, Command?.ObjectID) : default)
            {
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);
                    if (_metaData == null || _metaData.SchemaTable == null)
                    {
                        if (this.MetaData != null)
                        {
                            if (_metaData.IsCachedImmutable)
                            {
                                _metaData = _metaData.Clone();
                                if (_stateObj != null)
                                {
                                    _stateObj._cleanupMetaData = _metaData;
                                }
                            }
                            _metaData.SchemaTable = BuildSchemaTable();
                            Debug.Assert(_metaData.SchemaTable != null, "No schema information yet!");
                        }
                    }
                    return _metaData?.SchemaTable;
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetBoolean/*' />
        public override bool GetBoolean(int i)
        {
            ReadColumn(i);
            return _data[i].Boolean;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetXmlReader/*' />
        public virtual XmlReader GetXmlReader(int i)
        {
            // NOTE: sql_variant can not contain a XML data type: http://msdn.microsoft.com/en-us/library/ms173829.aspx
            // If this ever changes, the following code should be changed to be like GetStream/GetTextReader
            CheckDataIsReady(columnIndex: i);

            MetaType mt = _metaData[i].MetaType;

            // XmlReader only allowed on XML types
            if (mt.SqlDbType != SqlDbType.Xml)
            {
                throw SQL.XmlReaderNotSupportOnColumnType(_metaData[i].column);
            }

            if (IsCommandBehavior(CommandBehavior.SequentialAccess))
            {
                // Wrap the sequential stream in an XmlReader
                _currentStream = new SqlSequentialStream(this, i);
                _lastColumnWithDataChunkRead = i;
                return SqlTypeWorkarounds.SqlXmlCreateSqlXmlReader(_currentStream, closeInput: true, async: false);
            }
            else
            {
                // Need to call ReadColumn, since we want to access the internal data structures (i.e. SqlBinary) rather than calling anther Get*() method
                ReadColumn(i);

                if (_data[i].IsNull)
                {
                    // A 'null' stream
                    return SqlTypeWorkarounds.SqlXmlCreateSqlXmlReader(new MemoryStream(Array.Empty<byte>(), writable: false), closeInput: true, async: false);
                }
                else
                {
                    // Grab already read data
                    return _data[i].SqlXml.CreateReader();
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetStream/*' />
        public override Stream GetStream(int i)
        {
            CheckDataIsReady(columnIndex: i);

            // Stream is only for Binary, Image, VarBinary, Udt and Xml types
            // NOTE: IsBinType also includes Timestamp for some reason...
            MetaType mt = _metaData[i].MetaType;
            if (((!mt.IsBinType) || (mt.SqlDbType == SqlDbType.Timestamp)) && (mt.SqlDbType != SqlDbType.Variant))
            {
                throw SQL.StreamNotSupportOnColumnType(_metaData[i].column);
            }

            // For non-variant types with sequential access, we support proper streaming
            if ((mt.SqlDbType != SqlDbType.Variant) && (IsCommandBehavior(CommandBehavior.SequentialAccess)))
            {
                _currentStream = new SqlSequentialStream(this, i);
                _lastColumnWithDataChunkRead = i;
                return _currentStream;
            }
            else
            {
                // Need to call ReadColumn, since we want to access the internal data structures (i.e. SqlBinary) rather than calling anther Get*() method
                ReadColumn(i);

                byte[] data;
                if (_data[i].IsNull)
                {
                    // A 'null' stream
                    data = Array.Empty<byte>();
                }
                else
                {
                    // Grab already read data
                    data = _data[i].SqlBinary.Value;
                }

                // If non-sequential then we just have a read-only MemoryStream
                return new MemoryStream(data, writable: false);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetByte/*' />
        public override byte GetByte(int i)
        {
            ReadColumn(i);
            return _data[i].Byte;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetBytes/*' />
        public override long GetBytes(int i, long dataIndex, byte[] buffer, int bufferIndex, int length)
        {
            SqlStatistics statistics = null;
            long cbBytes = 0;

            CheckDataIsReady(columnIndex: i, allowPartiallyReadColumn: true);

            // don't allow get bytes on non-long or non-binary columns
            MetaType mt = _metaData[i].MetaType;
            if (!(mt.IsLong || mt.IsBinType) || (SqlDbType.Xml == mt.SqlDbType))
            {
                throw SQL.NonBlobColumn(_metaData[i].column);
            }

            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                SetTimeout(_defaultTimeoutMilliseconds);
                cbBytes = GetBytesInternal(i, dataIndex, buffer, bufferIndex, length);
                _lastColumnWithDataChunkRead = i;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
            return cbBytes;
        }

        // Used (indirectly) by SqlCommand.CompleteXmlReader
        internal virtual long GetBytesInternal(int i, long dataIndex, byte[] buffer, int bufferIndex, int length)
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            long value;
            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryGetBytesInternal(i, dataIndex, buffer, bufferIndex, length, out value);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return value;
        }
    }
}
