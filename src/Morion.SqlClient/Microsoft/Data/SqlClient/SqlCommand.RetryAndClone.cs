// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;


namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        #region Internal/Protected/Private Properties

        private bool IsProviderRetriable => SqlConfigurableRetryFactory.IsRetriable(RetryLogicProvider);

        private bool IsStoredProcedure => CommandType is CommandType.StoredProcedure;

        private bool IsSimpleTextQuery => CommandType is CommandType.Text &&
                                          (_parameters is null || _parameters.Count == 0);

        // @TODO: IsPrepared is part of IsDirty - this is confusing.
        private bool IsUserPrepared => IsPrepared && !_hiddenPrepare && !IsDirty;

        #endregion

        #region Public Methods

        object ICloneable.Clone() =>
            Clone();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Cancel/*'/>
        public override void Cancel()
        {
            // Cancel is supposed to be multi-thread safe.
            // It doesn't make sense to verify the connection exists or that it is open during
            // cancel because immediately after checking the connection can be closed or removed
            // via another thread.

            using var eventScope = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlCommand.Cancel | API | Object Id {0}", ObjectID)
                : default;
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.Cancel | API | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                // If we are in reconnect phase simply cancel the waiting task
                ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
                if (reconnectGate is not null)
                {
                    if (reconnectGate.TryCancel())
                    {
                        Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
                        return;
                    }
                }
                else
                {
                    var reconnectCompletionSource = Volatile.Read(ref _reconnectionCompletionSource);
                    if (reconnectCompletionSource is not null && reconnectCompletionSource.TrySetCanceled())
                    {
                        return;
                    }
                }

                // The pending data flag means that we are awaiting a response or are in the middle
                // of processing a response.
                // * If we have no pending data, then there is nothing to cancel.
                // * If we have pending data, but it is not a result of this command, then we don't
                //   cancel either.
                // Note that this model is implementable because we only allow one active command
                // at any one time. This code will have to change we allow multiple outstanding
                // batches.
                if (_activeConnection?.InnerConnection is not SqlConnectionInternal connection)
                {
                    // @TODO: Really this case only applies if the connection is null.
                    // Fail without locking
                    return;
                }

                // The lock here is to protect against the command.cancel / connection.close race
                // condition. The SqlInternalConnectionTds is set to OpenBusy during close, once
                // this happens the cast below will fail and the command will no longer be
                // cancelable. It might be desirable to be able to cancel the close operation, but
                // this is outside the scope of Whidbey RTM. See (SqlConnection::Close) for other lock.
                lock (connection.SyncLock)
                {
                    // Make sure the connection did not get changed getting the connection and
                    // taking the lock. If it has, the connection has been closed.
                    if (connection != _activeConnection?.InnerConnection as SqlConnectionInternal)
                    {
                        return;
                    }

                    TdsParser parser = connection.Parser;
                    if (parser is null)
                    {
                        return;
                    }

                    if (!_pendingCancel)
                    {
                        // Do nothing if already pending.
                        // Before attempting actual cancel, set the _pendingCancel flag to false.
                        // This denotes to other thread before obtaining stateObject from the
                        // session pool that there is another thread wishing to cancel.
                        // The period in question is between entering the ExecuteAPI and obtaining
                        // a stateObject.
                        _pendingCancel = true;

                        TdsParserStateObject stateObj = _stateObj;
                        if (stateObj is not null)
                        {
                            stateObj.Cancel(this);
                        }
                        else
                        {
                            SqlDataReader reader = connection.FindLiveReader(this);
                            if (reader is not null)
                            {
                                reader.Cancel(this);
                            }
                        }
                    }
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Clone/*'/>
        public SqlCommand Clone()
        {
            SqlCommand clone = new SqlCommand(this);
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.Clone | API | " +
                "Object Id {0}, " +
                "Clone Object Id {1}, " +
                "Client Connection Id {2}",
                ObjectID,
                clone.ObjectID,
                _activeConnection?.ClientConnectionId);

            return clone;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CreateParameter/*'/>
        public new SqlParameter CreateParameter() =>
            new SqlParameter();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Prepare/*'/>
        public override void Prepare()
        {

            using var eventScope = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlCommand.Prepare | API | Object Id {0}", ObjectID)
                : default;
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.Prepare | API | Correlation | " +
                    "Object Id {0}, " +
                    "ActivityID {1}, " +
                    "Client Connection Id {2}",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId);
            }

            // Reset _pendingCancel upon entry into any Execute - used to synchronize state
            // between entry into Execute* API and the thread obtaining the stateObject.
            _pendingCancel = false;

            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                // Only prepare batch that has parameters
                // @TODO: IsPrepared is part of IsDirty - this is confusing.
                if ((IsPrepared && !IsDirty) || IsStoredProcedure || IsSimpleTextQuery)
                {
                    // @TODO: Make a simpler SafeIncrementPrepares
                    Statistics?.SafeIncrement(ref Statistics._prepares);
                    _hiddenPrepare = false;
                }
                else
                {
                    // @TODO: Makethis whole else block "Prepare Internal"

                    // Validate the command outside the try\catch to avoid putting the _stateObj on error
                    ValidateCommand(isAsync: false);

                    bool processFinallyBlock = true;
                    try
                    {
                        // NOTE: The state object isn't actually needed for this, but it is still here for back-compat (since it does a bunch of checks)
                        GetStateObject();

                        // Loop through parameters ensuring that we do not have unspecified types, sizes, scales, or precisions
                        if (_parameters != null)
                        {
                            int count = _parameters.Count;
                            for (int i = 0; i < count; ++i)
                            {
                                _parameters[i].Prepare(this);
                            }
                        }

                        InternalPrepare();
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                    catch (Exception e)
                    {
                        processFinallyBlock = ADP.IsCatchableExceptionType(e);
                        throw;
                    }
                    finally
                    {
                        if (processFinallyBlock)
                        {
                            // The command is now officially prepared
                            _hiddenPrepare = false;
                            ReliablePutStateObject();
                        }
                    }
                }
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ResetCommandTimeout/*'/>
        public void ResetCommandTimeout()
        {
            if (CommandTimeout != ADP.DefaultCommandTimeout)
            {
                PropertyChanging();
                _commandTimeout = DefaultCommandTimeout;
            }
        }

        #endregion

        #region Internal Methods

        /// <summary>
        /// We're being notified that the underlying connection was closed.
        /// </summary>
        internal void OnConnectionClosed() =>
            _stateObj?.OnConnectionClosed();

        internal void OnDoneProc(TdsParserStateObject stateObject)
        {
            // @TODO: Is this not the same stateObj as the currently stored one?

            // Called on RPC batch complete
            if (_batchRPCMode)
            {
                OnDone(stateObject, _currentlyExecutingBatch, _RPCList, _rowsAffected);
                _currentlyExecutingBatch++; // @TODO: Should be interlocked?

                Debug.Assert(_RPCList.Count >= _currentlyExecutingBatch, "OnDoneProc: Too many DONEPROC events");
            }
        }

        internal void OnReturnStatus(int status)
        {
            if (_inPrepare)
            {
                return;
            }

            // @TODO: Replace with call to GetCurrentParameterCollection
            SqlParameterCollection parameters = _parameters;
            if (_batchRPCMode)
            {
                if (_RPCList.Count > _currentlyExecutingBatch)
                {
                    parameters = _RPCList[_currentlyExecutingBatch].userParams;
                }
                else
                {
                    Debug.Fail("OnReturnStatus: SqlCommand got too many DONEPROC events");
                }
            }

            // See if a return value is bound
            int count = GetParameterCount(parameters);
            for (int i = 0; i < count; i++)
            {
                SqlParameter parameter = parameters[i];

                // @TODO: Invert to reduce nesting :)
                if (parameter.Direction is ParameterDirection.ReturnValue)
                {
                    object value = parameter.Value;

                    // if the user bound a SqlInt32 (the only valid one for status) use it
                    // @TODO: Not sure if this can be converted to a ternary since that forces implicit conversion of status to SqlInt32
                    if (value is SqlInt32)
                    {
                        parameter.Value = new SqlInt32(status);
                    }
                    else
                    {
                        parameter.Value = status;
                    }
                }
            }
        }

        internal void OnReturnValue(TdsReturnValueToken returnValue, TdsParserStateObject stateObj)
        {
            // Move the return value to the corresponding output parameter.
            // Return parameters are sent in the order in which they were defined in the procedure.
            // If named, match the parameter name, otherwise fill in based on ordinal position. If
            // the parameter is not bound, then ignore the return value.

            // @TODO: Is stateObj supposed to be different than the currently stored state object?

            if (_inPrepare)
            {
                // Store the returned prepare handle if we are returning from sp_prepare
                if (!returnValue.Value.IsNull)
                {
                    _prepareHandle = returnValue.Value.Int32;
                }

                _inPrepare = false;
                return;
            }

            SqlParameterCollection parameters = GetCurrentParameterCollection();
            int count = GetParameterCount(parameters);

            // @TODO: Rename to "ReturnParam"
            SqlParameter thisParam = GetParameterForOutputValueExtraction(parameters, returnValue.parameter, count);
            if (thisParam is not null)
            {
                {
                    // @TODO: This should be a separate method, too
                    // Copy over the data

                    // If the value user has supplied a SqlType class, then just copy over the
                    // SqlType, otherwise convert to the com type.
                    if (thisParam.SqlDbType is SqlDbType.Udt)
                    {
                        try
                        {
                            _activeConnection.CheckGetExtendedUDTInfo(returnValue, fThrow: true);

                            // Extract the byte array from the param value
                            object data = returnValue.Value.IsNull
                                ? DBNull.Value
                                : returnValue.Value.ByteArray;

                            // Call the connection to instantiate the UDT object
                            thisParam.Value = _activeConnection.GetUdtValue(data, returnValue, returnDBNull: false);
                        }
                        catch (Exception e) when (e is FileNotFoundException or FileLoadException)
                        {
                            // Assign Assembly.Load failure in case where assembly not on client.
                            // This allows execution to complete and failure on SqlParameter.Value.
                            thisParam.SetUdtLoadError(e);
                        }

                        return;
                    }
                    else
                    {
                        thisParam.SetSqlBuffer(returnValue.Value);
                    }

                    // @TODO: This seems fishy to me, it seems like it should be part of the TdsReturnValueToken class
                    MetaType mt = MetaType.GetMetaTypeFromSqlDbType(returnValue.DbType, isMultiValued: false);

                    if (returnValue.DbType is SqlDbType.Decimal)
                    {
                        thisParam.ScaleInternal = returnValue.scale;
                        thisParam.PrecisionInternal = returnValue.precision;
                    }
                    else if (mt.IsVarTime)
                    {
                        thisParam.ScaleInternal = returnValue.scale;
                    }
                    else if (returnValue.DbType is SqlDbType.Xml)
                    {
                        if (thisParam.Value is SqlCachedBuffer cachedBuffer)
                        {
                            thisParam.Value = cachedBuffer.ToString();
                        }
                    }

                    if (returnValue.collation is not null)
                    {
                        Debug.Assert(mt.IsCharType, "Invalid collation structure for non-char type");
                        thisParam.Collation = returnValue.collation;
                    }
                }
            }
        }

        internal void OnStatementCompleted(int recordCount)
        {
            if (recordCount >= 0)
            {
                StatementCompletedEventHandler handler = _statementCompletedEventHandler;
                if (handler is not null)
                {
                    try
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.OnStatementCompleted | Info | " +
                            "Object Id {0}, " +
                            "Record Count {1}, " +
                            "Client Connection Id {2}",
                            ObjectID,
                            recordCount,
                            _activeConnection?.ClientConnectionId);

                        handler(this, new StatementCompletedEventArgs(recordCount));
                    }
                    catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
                    {
                    }
                }
            }
        }

        #endregion

        #region Protected Methods

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CreateDbParameter/*'/>
        protected override DbParameter CreateDbParameter() =>
            CreateParameter();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Dispose/*'/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Release managed objects
                _cachedMetaData = null;

                if (_RPCList is not null && _RPCList.Count > 0)
                {
                    ClearBatchCommand();
                }

                // Reset and return async cache information to the connection pool slot
                ReturnCachedAsyncState();
            }

            // Release unmanaged objects
            base.Dispose(disposing);
        }

        #endregion

        #region Private Methods

        private static void CancelIgnoreFailureCallback(object state) =>
            ((SqlCommand)state).CancelIgnoreFailure();

        // @TODO: Assess if a parameterized version of this method is necessary or if a property on SqlParameterCollection can suffice.
        private static int CountSendableParameters(SqlParameterCollection parameters)
        {
            if (parameters is null)
            {
                return 0;
            }

            int sendableParameters = 0;
            int count = parameters.Count;
            for (int i = 0; i < count; i++)
            {
                if (ShouldSendParameter(parameters[i]))
                {
                    sendableParameters++;
                }
            }

            return sendableParameters;
        }

        /// <summary>
        /// Returns SET option text to turn off format only and key info on and off. When we are
        /// executing as a text command, then we never need to turn off the options since the
        /// command text is executed in the scope of sp_executesql. For a sproc command, however,
        /// we must send over batch sql and then turn off the SET options after we read the data.
        /// </summary>
        private static string GetOptionsSetString(CommandBehavior behavior)
        {
            string s = null;

            bool hasKeyInfo = (behavior & CommandBehavior.KeyInfo) == CommandBehavior.KeyInfo;
            bool hasSchemaOnly = (behavior & CommandBehavior.SchemaOnly) == CommandBehavior.SchemaOnly;
            if (hasKeyInfo || hasSchemaOnly)
            {
                // SET FMTONLY ON will cause the server to ignore other SET OPTIONS, so turn if off
                // before we ask for browse mode metadata
                s = TdsEnums.FMTONLY_OFF;

                if (hasKeyInfo)
                {
                    s += TdsEnums.BROWSE_ON;
                }

                if (hasSchemaOnly)
                {
                    s += TdsEnums.FMTONLY_ON;
                }
            }

            return s;
        }

        private static string GetOptionsResetString(CommandBehavior behavior)
        {
            string s = null;

            if ((behavior & CommandBehavior.SchemaOnly) == CommandBehavior.SchemaOnly)
            {
                s += TdsEnums.FMTONLY_OFF;
            }

            if ((behavior & CommandBehavior.KeyInfo) == CommandBehavior.KeyInfo)
            {
                s += TdsEnums.BROWSE_OFF;
            }

            return s;
        }

        // @TODO: Assess if a parameterized version of this method is necessary or if a property can suffice.
        private static int GetParameterCount(SqlParameterCollection parameters) =>
            parameters?.Count ?? 0;

        private static SqlParameter GetParameterForOutputValueExtraction(
            SqlParameterCollection parameters, // @TODO: Is this ever not Parameters?
            string paramName,
            int paramCount) // @TODO: Is this ever not Parameters.Count?
        {
            SqlParameter thisParam;
            if (paramName is null)
            {
                // rec.parameter should only be null for a return value from a function
                for (int i = 0; i < paramCount; i++)
                {
                    thisParam = parameters[i];
                    if (thisParam.Direction is ParameterDirection.ReturnValue)
                    {
                        return thisParam;
                    }
                }
            }
            else
            {
                for (int i = 0; i < paramCount; i++)
                {
                    thisParam = parameters[i];
                    if (thisParam.Direction is not (ParameterDirection.Input or ParameterDirection.ReturnValue) &&
                        SqlParameter.ParameterNamesEqual(paramName, thisParam.ParameterName, StringComparison.Ordinal))
                    {
                        return thisParam;
                    }
                }
            }

            return null;
        }

        private static bool ShouldSendParameter(SqlParameter p, bool includeReturnValue = false)
        {
            switch (p.Direction)
            {
                case ParameterDirection.ReturnValue:
                    // Return value parameters are not sent, except for the parameter list of
                    // sp_describe_parameter_encryption
                    return includeReturnValue;
                case ParameterDirection.Input:
                case ParameterDirection.Output:
                case ParameterDirection.InputOutput:
                    return true;
                default:
                    Debug.Fail("Invalid ParameterDirection!");
                    return false;
            }
        }

        private static void OnDone(TdsParserStateObject stateObj, int index, IList<_SqlRPC> rpcList, int rowsAffected)
        {
            // @TODO: Is the state object not the same as the currently stored one?

            _SqlRPC current = rpcList[index];
            _SqlRPC previous = index > 0 ? rpcList[index - 1] : null;

            // Track the records affected for the just-completed RPC batch.
            // _rowsAffected is cumulative for ExecuteNonQuery across all RPC batches
            current.cumulativeRecordsAffected = rowsAffected;
            current.recordsAffected = previous is not null && rowsAffected >= 0
                ? rowsAffected - Math.Max(previous.cumulativeRecordsAffected, 0)
                : rowsAffected;

            current.batchCommand?.SetRecordAffected(current.recordsAffected.GetValueOrDefault());

            // Track the error collection (not available from TdsParser after ExecuteNonQuery)
            // and which errors are associated with the just-completed RPC batch.
            current.errorsIndexStart = previous?.errorsIndexEnd ?? 0;
            current.errorsIndexEnd = stateObj.ErrorCount;
            current.errors = stateObj._errors;

            // Track the warning collection (not available from TdsParser after ExecuteNonQuery)
            // and which warnings are associated with the just-completed RPC batch.
            current.warningsIndexStart = previous?.warningsIndexEnd ?? 0;
            current.warningsIndexEnd = stateObj.WarningCount;
            current.warnings = stateObj._warnings;
        }

        /// <summary>
        /// Adds quotes to each part of a SQL identifier that may be multi-part, while leaving the
        /// result as a single composite name.
        /// </summary>
        // @TODO: This little utility is either likely duplicated in other places, and likely belongs in some other class.
        private static string ParseAndQuoteIdentifier(string identifier, bool isUdtTypeName) =>
            QuoteIdentifier(SqlParameter.ParseTypeName(identifier, isUdtTypeName));

        // @TODO: This little utility is either likely duplicated in other places, and likely belongs in some other class.
        private static string QuoteIdentifier(ReadOnlySpan<string> strings)
        {
            // Stitching back together is a little tricky. Assume we want to build a full
            // multipart name with all parts except trimming separators for leading empty names
            // (null or empty strings, but not whitespace). Separators in the middle should be
            // added, even if the name part is null/empty, to maintain proper location of the parts
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < strings.Length; i++)
            {
                if (builder.Length > 0)
                {
                    builder.Append('.');
                }

                string str = strings[i];
                if (!string.IsNullOrEmpty(str))
                {
                    ADP.AppendQuotedString(builder, "[", "]", str);
                }
            }

            return builder.ToString();
        }


        /// <summary>
        /// User value in this format: [server].[database].[schema].[sp_foo];1 This function should
        /// only be passed "[sp_foo];1". This function uses a pretty simple parser that doesn't do
        /// any validation. Ideally, we would have support from the server rather than us having to
        /// do this.
        /// </summary>
        // @TODO: Verify that this method needs to exist, and needs to exist in this class.
        private static string UnquoteProcedureName(string name, out object groupNumber)
        {
            groupNumber = null; // Out param - initialize value to no value.
            string sproc = name;

            if (!string.IsNullOrEmpty(sproc))
            {
                if (char.IsDigit(sproc[sproc.Length - 1]))
                {
                    // If last char is a digit, parse.
                    int semicolon = sproc.LastIndexOf(';');
                    if (semicolon != -1)
                    {
                        // If we found a semicolon, obtain the integer.
                        string part = sproc.Substring(semicolon + 1);
                        int number = 0;
                        if (int.TryParse(part, out number))
                        {
                            // No checking, just fail if this doesn't work.
                            groupNumber = number;
                            sproc = sproc.Substring(0, semicolon);
                        }
                    }
                }
                sproc = UnquoteProcedurePart(sproc);
            }

            return sproc;
        }

        //
        /// <summary>
        /// If the user part is quoted, remove first and last brackets and then unquote any right
        /// square brackets in the procedure.  This is a very simple parser that performs no
        /// validation. As with the function below, ideally we should have support from the server
        /// for this.
        /// </summary>
        // @TODO: Verify that this method needs to exist, and needs to exist in this class.
        private static string UnquoteProcedurePart(string part)
        {
            // @TODO: Combine if statements if this method should exist
            if (part is not null && part.Length >= 2)
            {
                if (part[0] == '[' && part[part.Length - 1] == ']')
                {
                    // strip outer '[' & ']'
                    part = part.Substring(1, part.Length - 2);

                    // undo quoted "]" from "]]" to "]"
                    part = part.Replace("]]", "]");
                }
            }

            return part;
        }
        #endregion
    }
}
