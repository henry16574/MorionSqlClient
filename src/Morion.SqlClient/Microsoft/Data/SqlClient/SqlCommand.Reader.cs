// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Utilities;


namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        #region Public/Internal Methods

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/BeginExecuteReader[@name="default"]/*'/>
        public IAsyncResult BeginExecuteReader() =>
            BeginExecuteReader(callback: null, stateObject: null, CommandBehavior.Default);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/BeginExecuteReader[@name="AsyncCallbackAndStateObject"]/*'/>
        public IAsyncResult BeginExecuteReader(AsyncCallback callback, object stateObject) =>
            BeginExecuteReader(callback, stateObject, CommandBehavior.Default);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/BeginExecuteReader[@name="AsyncCallbackAndStateObjectAndCommandBehavior"]/*'/>
        public IAsyncResult BeginExecuteReader(AsyncCallback callback, object stateObject, CommandBehavior behavior)
        {

            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlCommand.BeginExecuteReader | API | Correlation | Object Id {0}, Behavior {1}, Activity Id {2}, Client Connection Id {3}, Command Text '{4}'", ObjectID, (int)behavior, ActivityCorrelator.Current, Connection?.ClientConnectionId, CommandText);
            }
            return BeginExecuteReaderInternal(behavior, callback, stateObject, 0, isRetry: false);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/BeginExecuteReader[@name="CommandBehavior"]/*'/>
        public IAsyncResult BeginExecuteReader(CommandBehavior behavior) =>
            BeginExecuteReader(callback: null, stateObject: null, behavior);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/EndExecuteReader[@name="IAsyncResult"]/*'/>
        public SqlDataReader EndExecuteReader(IAsyncResult asyncResult)
        {
            try
            {
                return EndExecuteReaderInternal(asyncResult);
            }
            finally
            {
                if (SqlClientEventSource.Log.IsCorrelationEnabled())
                {
                    SqlClientEventSource.Log.TryCorrelationTraceEvent(
                        "SqlCommand.EndExecuteReader | API | Correlation | " +
                        "Object Id {0}, " +
                        "Activity Id {1}, " +
                        "Client Connection Id {2}, " +
                        "Command Text '{3}'",
                        ObjectID,
                        ActivityCorrelator.Current,
                        _activeConnection?.ClientConnectionId,
                        CommandText);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteReader[@name="default"]/*'/>
        public new SqlDataReader ExecuteReader()
        {
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.ExecuteReader | API | Correlation | " +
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
                return ExecuteReader(CommandBehavior.Default);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteReader[@name="CommandBehavior"]/*'/>
        public new SqlDataReader ExecuteReader(CommandBehavior behavior)
        {

            // Reset _pendingCancel upon entry into any Execute - used to synchronize state
            // between entry into Execute* API and the thread obtaining the stateObject.
            _pendingCancel = false;

            using var eventScope = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlCommand.ExecuteReader | API | Object Id {0}", ObjectID)
                : default;
            // @TODO: Do we want to have a correlation trace event here like nonquery and xml?
            // @TODO: Basically, this doesn't follow the same pattern as nonquery, scalar, or xml. Doesn't seem right.

            SqlStatistics statistics = null;
            bool success = false;
            int? sqlExceptionNumber = null;

            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                WriteBeginExecuteEvent();

                SqlDataReader result = IsProviderRetriable
                    ? RunExecuteReaderWithRetry(behavior, RunBehavior.ReturnImmediately, returnStream: true)
                    : RunExecuteReader(behavior, RunBehavior.ReturnImmediately, returnStream: true);
                success = true;
                return result;
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            catch (Exception ex)
            {
                if (ex is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: true);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteReaderAsync[@name="default"]/*'/>
        public new Task<SqlDataReader> ExecuteReaderAsync() =>
            ExecuteReaderAsync(CommandBehavior.Default, CancellationToken.None);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteReaderAsync[@name="CancellationToken"]/*'/>
        public new Task<SqlDataReader> ExecuteReaderAsync(CancellationToken cancellationToken) =>
            ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteReaderAsync[@name="CommandBehavior"]/*'/>
        public new Task<SqlDataReader> ExecuteReaderAsync(CommandBehavior behavior) =>
            ExecuteReaderAsync(behavior, CancellationToken.None);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteReaderAsync[@name="commandBehaviorAndCancellationToken"]/*'/>
        public new Task<SqlDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
            IsProviderRetriable
                ? InternalExecuteReaderWithRetryAsync(behavior, cancellationToken)
                : InternalExecuteReaderAsync(behavior, cancellationToken);

        // @TODO: This is only used for synchronous execution
        internal SqlDataReader RunExecuteReader(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            [CallerMemberName] string method = "")
        {
            SqlDataReader reader = RunExecuteReader(
                cmdBehavior,
                runBehavior,
                returnStream,
                completion: null,
                timeout: CommandTimeout,
                executeTask: out Task unused,
                usedCache: out _,
                method: method);

            // @TODO: This really isn't necessary...
            Debug.Assert(unused == null, "returned task during synchronous execution");
            return reader;
        }

        #endregion

        #region Private Methods

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteDbDataReader[@name="CommandBehavior"]/*'/>
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            // @TODO: Yknow, we use this all over the place. It could be factored out.
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.ExecuteDbDataReader | API | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            return ExecuteReader(behavior);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteDbDataReaderAsync/*'/>
        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken)
            => await ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);

        private IAsyncResult BeginExecuteReaderInternal(
            CommandBehavior behavior,
            AsyncCallback callback,
            object stateObject,
            int timeout,
            bool isRetry,
            bool asyncWrite = false,
            CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<object> completion = new TaskCompletionSource<object>(stateObject);

            if (!isRetry)
            {
                // Special case - done outside of try/catches to prevent putting a stateObj
                // back into pool when we should not.
                ValidateAsyncCommand();

                // Reset _pendingCancel upon entry into any Execute - used to synchronize state
                // between entry into Execute* API and the thread obtaining the stateObject.
                _pendingCancel = false;
            }

            SqlStatistics statistics = null;
            try
            {
                if (!isRetry)
                {
                    statistics = SqlStatistics.StartTimer(Statistics);
                    WriteBeginExecuteEvent();
                }

                Task writeTask = null;
                try
                {
                    // InternalExecuteNonQuery already has reliability block, but if failure will
                    // not put stateObj back into pool.
                    RunExecuteReaderCore(
                        behavior,
                        RunBehavior.ReturnImmediately,
                        returnStream: true,
                        isAsync: true,
                        timeout,
                        out writeTask,
                        out _,
                        asyncWrite,
                        isRetry,
                        nameof(BeginExecuteReader));
                }
                catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
                {
                    // For async, RunExecuteReader will never put the stateObj back into the pool,
                    // so, do so now.
                    ReliablePutStateObject();
                    throw;
                }
                // Allow other exceptions to bubble up as-is.

                if (writeTask is not null)
                {
                    _asyncReadStagePending = true;
                    AsyncHelper.ContinueTaskWithState(
                        writeTask,
                        completion,
                        state1: this,
                        state2: completion,
                        onSuccess: static (sqlCommand, comp) =>
                        {
                            sqlCommand.BeginExecuteReaderInternalReadStage(comp);
                        },
                        onFailure: static (sqlCommand, _, _) => sqlCommand._asyncReadStagePending = false,
                        onCancellation: static (sqlCommand, _) => sqlCommand._asyncReadStagePending = false);
                }
                else
                {
                    BeginExecuteReaderInternalReadStage(completion);
                }

                // Add callback after work is done to avoid overlapping Begin/End methods
                if (callback is not null)
                {
                    completion.Task.ContinueWith(
                        static (task, state) => ((AsyncCallback)state)(task),
                        state: callback);
                }

                return completion.Task;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        private void BeginExecuteReaderInternalReadStage(TaskCompletionSource<object> completion)
        {
            Debug.Assert(completion is not null, "CompletionSource should not be null");

            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.BeginExecuteReaderInternalReadStage | INFO | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            // Read SNI does not have catches for async exceptions, handle here.
            try
            {
                // Must finish caching information before ReadSni which can activate the callback
                // before returning
                CachedAsyncState.SetActiveConnectionAndResult(completion, nameof(EndExecuteReader), _activeConnection);
                _asyncReadStagePending = false;
                _stateObj.ReadSni(completion);
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                _asyncReadStagePending = false;
                if (_cachedAsyncState is { PendingAsyncOperation: true })
                {
                    TryDecrementPendingAsyncCount();
                }
                else
                {
                    TryDecrementAsyncCount(_activeConnection);
                }
                // Similarly, if an exception occurs put the stateObj back into the pool.
                // and reset async cache information to allow a second async execute
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                completion.TrySetException(e);
            }
        }

        /// <summary>
        /// Build the RPC record header for sp_execute.
        /// </summary>
        /// <remarks>
        /// Prototype for sp_execute is:
        /// <c>sp_execute(@handle int, param1value, param2value...)</c>
        /// </remarks>
        private _SqlRPC BuildExecute(bool inSchema)
        {
            Debug.Assert(_prepareHandle != s_cachedInvalidPrepareHandle, "Invalid call to sp_execute without a valid handle!");

            const int systemParameterCount = 1;
            int userParameterCount = CountSendableParameters(_parameters);

            _SqlRPC rpc = null;
            GetRPCObject(
                systemParameterCount,
                userParameterCount,
                ref rpc,
                forSpDescribeParameterEncryption: false);
            rpc.ProcID = TdsEnums.RPC_PROCID_EXECUTE;
            rpc.rpcName = TdsEnums.SP_EXECUTE;

            // @handle
            SqlParameter sqlParam = rpc.systemParams[0];
            sqlParam.SqlDbType = SqlDbType.Int;
            sqlParam.Size = 4;
            sqlParam.Value = _prepareHandle;
            sqlParam.Direction = ParameterDirection.Input;

            SetUpRPCParameters(rpc, inSchema, _parameters);
            return rpc;
        }

        /// <summary>
        /// Build the RPC record header for sp_executesql and add the parameters.
        /// </summary>
        /// <remarks>
        /// Prototype for sp_executesql is:
        /// sp_executesql(@batch_text nvarchar(4000), @batch_params nvarchar(4000), param1, param2, ...)
        /// </remarks>
        // @TODO Does parameters need to be passed in or can _parameters be used?
        // @TODO: Can we return the RPC here like BuildExecute does?
        private void BuildExecuteSql(
            CommandBehavior behavior,
            SqlParameterCollection parameters,
            ref _SqlRPC rpc)
        {
            Debug.Assert(_prepareHandle == s_cachedInvalidPrepareHandle, "This command has an existing handle, use sp_execute!");
            Debug.Assert(CommandType is CommandType.Text, "invalid use of sp_executesql for stored proc invocation!");

            int userParamCount = CountSendableParameters(parameters);
            int systemParamCount = userParamCount > 0 ? 2 : 1;

            GetRPCObject(
                systemParamCount: 0,
                userParamCount,
                ref rpc,
                forSpDescribeParameterEncryption: false);
            rpc.ProcID = TdsEnums.RPC_PROCID_EXECUTESQL;
            rpc.rpcName = TdsEnums.SP_EXECUTESQL;
            rpc.useInlineExecSql = true;
            rpc.systemParamCount = systemParamCount;

            // @batch_text
            rpc.sysCommandText = GetCommandText(behavior);

            // @batch_params
            if (userParamCount > 0)
            {
                // @TODO: Why does batch RPC mode use different parameters?
                rpc.sysParamList = BuildParamList(
                    _stateObj.Parser,
                    _batchRPCMode ? parameters : _parameters,
                    includeReturnValue: false);

                // @TODO: This is passed into BuildRPC ... should we do that or vice versa?
                bool inSchema = (behavior & CommandBehavior.SchemaOnly) != 0;
                SetUpRPCParameters(rpc, inSchema, parameters);
            }
            else
            {
                rpc.sysParamList = null;
            }
        }

        private _SqlRPC BuildPrepExec(CommandBehavior behavior)
        {
            Debug.Assert(CommandType is CommandType.Text, "invalid use of sp_prepexec for stored proc invocation!");

            const int systemParameterCount = 3;
            int userParameterCount = CountSendableParameters(_parameters);

            _SqlRPC rpc = null;
            GetRPCObject(
                systemParameterCount,
                userParameterCount,
                ref rpc,
                forSpDescribeParameterEncryption: false);
            rpc.ProcID = TdsEnums.RPC_PROCID_PREPEXEC;
            rpc.rpcName = TdsEnums.SP_PREPEXEC;

            SqlParameter sqlParam;

            // @handle
            sqlParam = rpc.systemParams[0];
            sqlParam.SqlDbType = SqlDbType.Int;
            sqlParam.Value = _prepareHandle;
            sqlParam.Size = 4;
            sqlParam.Direction = ParameterDirection.InputOutput;
            rpc.systemParamOptions[0] = TdsEnums.RPC_PARAM_BYREF;

            // @batch_params
            string paramList = BuildParamList(
                _stateObj.Parser,
                _parameters,
                includeReturnValue: false);
            sqlParam = rpc.systemParams[1];
            // @TODO: This pattern is used quite a bit - it could be factored out
            sqlParam.SqlDbType = (paramList.Length << 1) <= TdsEnums.TYPE_SIZE_LIMIT
                ? SqlDbType.NVarChar
                : SqlDbType.NText;
            sqlParam.Value = paramList;
            sqlParam.Size = paramList.Length;
            sqlParam.Direction = ParameterDirection.Input;

            // @batch_text
            string text = GetCommandText(behavior);
            sqlParam = rpc.systemParams[2];
            sqlParam.SqlDbType = (text.Length << 1) <= TdsEnums.TYPE_SIZE_LIMIT
                ? SqlDbType.NVarChar
                : SqlDbType.NText;
            sqlParam.Value = text;
            sqlParam.Size = text.Length;
            sqlParam.Direction = ParameterDirection.Input;

            SetUpRPCParameters(rpc, inSchema: false, _parameters);
            return rpc;
        }

        /// <summary>
        /// Build the RPC record header for this stored proc and add parameters.
        /// </summary>
        // @TODO: Rename to fit guidelines
        // @TODO: Does parameters need to be passed in or can _parameters be used?
        // @TODO: Can we return the RPC here like BuildExecute does?
        private void BuildRPC(bool inSchema, SqlParameterCollection parameters, ref _SqlRPC rpc)
        {
            Debug.Assert(CommandType is CommandType.StoredProcedure, "Command must be a stored proc to execute an RPC");

            int userParameterCount = CountSendableParameters(parameters);
            GetRPCObject(
                systemParamCount: 0,
                userParameterCount,
                ref rpc,
                forSpDescribeParameterEncryption: false);
            rpc.ProcID = 0;

            // TDS Protocol allows rpc name with maximum length of 1046 bytes for ProcName
            // 4-part name 1 + 128 + 1 + 1 + 1 + 128 + 1 + 1 + 1 + 128 + 1 + 1 + 1 + 128 + 1 = 523
            // each char takes 2 bytes. 523 * 2 = 1046
            int commandTextLength = ADP.CharSize * CommandText.Length;
            if (commandTextLength <= MaxRPCNameLength)
            {
                // Just use the raw command text
                rpc.rpcName = CommandText;
            }
            else
            {
                throw ADP.InvalidArgumentLength(nameof(CommandText), MaxRPCNameLength);
            }

            SetUpRPCParameters(rpc, inSchema, parameters);
        }

        private SqlDataReader CompleteAsyncExecuteReader(bool isInternal, bool forDescribeParameterEncryption)
        {
            SqlDataReader reader = CachedAsyncState.CachedAsyncReader;
            // TODO(GH-3604): Fix this failing assertion.
            // Debug.Assert(reader is not null);

            bool processFinallyBlock = true;
            try
            {
                FinishExecuteReader(
                    reader,
                    CachedAsyncState.CachedRunBehavior,
                    CachedAsyncState.CachedSetOptions,
                    isInternal);
                return reader;
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);
                throw;
            }
            finally
            {
                if (processFinallyBlock)
                {
                    // Don't reset the state for internal End. The user End will do that eventually.
                    if (!isInternal)
                    {
                        CachedAsyncState.ResetAsyncState();
                    }

                    PutStateObject();
                }
            }
        }

        private SqlDataReader EndExecuteReaderAsync(IAsyncResult asyncResult)
        {
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.EndExecuteReaderAsync | API | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            Exception asyncException = ((Task)asyncResult).Exception;
            if (asyncException is not null)
            {
                TryDecrementPendingAsyncCount();
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();

                throw asyncException.InnerException;
            }

            ThrowIfReconnectionHasBeenCanceled();

            if (((Task)asyncResult).IsCanceled && _stateObj is null)
            {
                TryDecrementPendingAsyncCount();
                _cachedAsyncState?.ResetAsyncState();
                throw new TaskCanceledException((Task)asyncResult);
            }

            // Lock on _stateObj prevents race with close/cancel
            lock (_stateObj.SyncLock)
            {
                return EndExecuteReaderInternal(asyncResult);
            }
        }

        private SqlDataReader EndExecuteReaderInternal(IAsyncResult asyncResult)
        {
            if (SqlClientEventSource.Log.IsTraceEnabled())
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.EndExecuteReaderInternal | API | " +
                    "Object Id {0}, " +
                    "Client Connection Id {1}, " +
                    "MARS={2}, " +
                    "AsyncCommandInProgress={3}",
                    ObjectID,
                    _activeConnection?.ClientConnectionId,
                    _activeConnection?.Parser?.MARSOn,
                    _activeConnection?.AsyncCommandInProgress);
            }

            SqlStatistics statistics = null;
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                SqlDataReader result = InternalEndExecuteReader(
                    asyncResult,
                    isInternal: false,
                    nameof(EndExecuteReader));

                success = true;
                return result;
            }
            catch (Exception e)
            {
                if (e is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                if (_cachedAsyncState is not null)
                {
                    _cachedAsyncState.ResetAsyncState();
                }

                if (ADP.IsCatchableExceptionType(e))
                {
                    ReliablePutStateObject();
                }

                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
            }
        }

        private void FinishExecuteReader(
            SqlDataReader ds,
            RunBehavior runBehavior,
            string resetOptionsString,
            bool isInternal)
        {
            if (runBehavior is RunBehavior.UntilDone)
            {
                try
                {
                    Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                    TdsOperationStatus result = _stateObj.Parser.TryRun(
                        RunBehavior.UntilDone,
                        cmdHandler: this,
                        ds,
                        bulkCopyHandler: null,
                        _stateObj,
                        out _);

                    if (result is not TdsOperationStatus.Done)
                    {
                        throw SQL.SynchronousCallMayNotPend();
                    }
                }
                catch (Exception e)
                {
                    if (ADP.IsCatchableExceptionType(e))
                    {
                        if (_inPrepare)
                        {
                            // The flag is expected to be reset by OnReturnValue. We should receive
                            // the handle unless command execution failed. If it fails, move back
                            // to pending state.
                            _inPrepare = false;                  // reset the flag
                            IsDirty = true;                      // mark command as dirty so it will be
                                                                 // prepared next time we're coming through
                            _execType = EXECTYPE.PREPAREPENDING; // reset execution type to pending
                        }
                    }

                    if (ds is not null)
                    {
                        try
                        {
                            ds.Close();
                        }
                        catch (Exception eClose)
                        {
                            Debug.WriteLine($"Received this exception from SqlDataReader.Close() while in another catch block: {eClose}");
                        }
                    }

                    throw;
                }
            }

            // Bind the parser to the reader if we get this far
            if (ds is not null)
            {
                ds.Bind(_stateObj);
                _stateObj = null; // The reader now owns this...
                ds.ResetOptionsString = resetOptionsString;

                // Bind the reader to this connection now
                _activeConnection.AddWeakReference(ds, SqlReferenceCollection.DataReaderTag);

                // Force this command to start reading data off the wire.
                // This will cause an error to be reported at Execute() time instead of Read() time
                // if the command is not set
                try
                {
                    _cachedMetaData = ds.MetaData;

                    // @TODO: Why does the command set whether the reader is initialized??
                    ds.IsInitialized = true;
                }
                catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                {
                    if (_inPrepare)
                    {
                        // The flag is expected to be reset by OnReturnValue. We should receive
                        // the handle unless command execution failed. If it fails, move back
                        // to pending state.
                        _inPrepare = false;                  // reset the flag
                        IsDirty = true;                      // mark command as dirty so it will be prepared next time we're coming through
                        _execType = EXECTYPE.PREPAREPENDING; // reset execution type to pending
                    }

                    try
                    {
                        ds.Close();
                    }
                    catch (Exception eClose)
                    {
                        Debug.WriteLine($"Received this exception from SqlDataReader.Close() while in another catch block: {eClose}");
                    }

                    throw;
                }
            }
        }

        private Task<SqlDataReader> InternalExecuteReaderAsync(
            CommandBehavior commandBehavior,
            CancellationToken cancellationToken)
        {
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.InternalExecuteReaderAsync | API | Correlation | " +
                    "Object Id {0}, " +
                    "Behavior {1}, " +
                    "Activity Id {2}, " +
                    "Client Connection Id {3}, " +
                    "Command Text '{4}'",
                    ObjectID,
                    (int)commandBehavior,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }
            if (SqlClientEventSource.Log.IsTraceEnabled())
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.InternalExecuteReaderAsync | INFO | " +
                    "Object Id {0}, " +
                    "Client Connection Id {1}, " +
                    "Command Text '{2}'",
                    ObjectID,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SqlDataReader>(cancellationToken);
            }

            return InternalExecuteReaderCoreAsync(commandBehavior, cancellationToken);
        }
        #endregion
    }
}
