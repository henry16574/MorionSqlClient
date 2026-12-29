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

        private Task<SqlDataReader> InternalExecuteReaderCoreAsync(
            CommandBehavior commandBehavior,
            CancellationToken cancellationToken)
        {
            SqlConnection activeConnection = _activeConnection;
            if (activeConnection is null)
            {
                return Task.FromException<SqlDataReader>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            // ValidateAsyncCommand must run outside try/catch so a concurrent call throwing
            // PendingBeginXXXExists does not overwrite _pendingCancel or put the active _stateObj back.
            try
            {
                ValidateAsyncCommand();
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                return Task.FromException<SqlDataReader>(e);
            }

            _pendingCancel = false;
            CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(s_cancelIgnoreFailure, state: this)
                : default;

            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            WriteBeginExecuteEvent();

            Task writeTask;
            try
            {
                RunExecuteReaderCore(
                    commandBehavior,
                    RunBehavior.ReturnImmediately,
                    returnStream: true,
                    isAsync: true,
                    CommandTimeout,
                    out writeTask,
                    out _,
                    asyncWrite: true,
                    isRetry: false,
                    nameof(BeginExecuteReader));
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                ReliablePutStateObject();
                return Task.FromException<SqlDataReader>(e);
            }

            SqlStatistics.StopTimer(statistics);

            if (writeTask is not null && !writeTask.IsCompletedSuccessfully)
            {
                _asyncReadStagePending = true;
                return CompleteExecuteReaderAfterWriteAsync(activeConnection, writeTask, registration);
            }

            bool asyncCountDecremented = false;
            try
            {
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteReader), _activeConnection);
                _asyncReadStagePending = false;
                ValueTask<bool> readVt = _stateObj.ReadSniValueTaskAsync();
                if (readVt.IsCompletedSuccessfully)
                {
                    readVt.GetAwaiter().GetResult();
                    SqlDataReader result = FinishExecuteReaderAfterRead(activeConnection, ref asyncCountDecremented);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                    return Task.FromResult(result);
                }

                return cancellationToken.CanBeCanceled
                    ? CompleteExecuteReaderAfterReadAsync(activeConnection, readVt, registration)
                    : CompleteExecuteReaderAfterReadNoCancelAsync(activeConnection, readVt);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                _asyncReadStagePending = false;
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                return Task.FromException<SqlDataReader>(e);
            }
        }

        private SqlDataReader FinishExecuteReaderAfterRead(SqlConnection activeConnection, ref bool asyncCountDecremented)
        {
            ThrowIfReconnectionHasBeenCanceled();
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj is null ||
                _activeConnection?.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(_activeConnection))
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountDecremented = true;
                }
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw ADP.ClosedConnectionError();
            }

            SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                lock (stateObj.SyncLock)
                {
                    stateObj._networkPacketTaskSource = null;
                    stateObj.ClearReadCompletion();
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountDecremented = true;
                    CheckThrowSNIException();

                    SqlDataReader result = CompleteAsyncExecuteReader(isInternal: false, forDescribeParameterEncryption: false);
                    ReturnCachedAsyncState(activeConnection);
                    Debug.Assert(_stateObj is null, "non-null state object in InternalExecuteReaderCoreAsync");
                    success = true;
                    return result;
                }
            }
            catch (Exception e)
            {
                if (e is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                _cachedAsyncState?.ResetAsyncState();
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

        private async Task<SqlDataReader> CompleteExecuteReaderAfterWriteAsync(
            SqlConnection activeConnection,
            Task writeTask,
            CancellationTokenRegistration registration)
        {
            bool asyncCountNeedsDecrement = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await writeTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                if (writeTask.IsFaulted)
                {
                    ExceptionDispatchInfo.Throw(writeTask.Exception.InnerException);
                }

                if (writeTask.IsCanceled)
                {
                    _asyncReadStagePending = false;
                    ThrowIfReconnectionHasBeenCanceled();
                    if (_stateObj is null)
                    {
                        throw new TaskCanceledException(writeTask);
                    }

                    SqlStatistics statistics = SqlStatistics.StartTimer(Statistics);
                    try
                    {
                        lock (_stateObj.SyncLock)
                        {
                            _stateObj.ThrowExceptionAndWarning();
                        }
                    }
                    finally
                    {
                        SqlStatistics.StopTimer(statistics);
                    }
                    throw new TaskCanceledException(writeTask);
                }

                asyncCountNeedsDecrement = true;
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteReader), _activeConnection);
                _asyncReadStagePending = false;
                ValueTask<bool> readVt = _stateObj.ReadSniValueTaskAsync();
                if (!readVt.IsCompletedSuccessfully)
                {
                    await readVt.ConfigureAwait(false);
                }
                else
                {
                    readVt.GetAwaiter().GetResult();
                }

                endEventWritten = true;
                bool decremented = false;
                try
                {
                    return FinishExecuteReaderAfterRead(activeConnection, ref decremented);
                }
                finally
                {
                    if (decremented)
                    {
                        asyncCountNeedsDecrement = false;
                    }
                }
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                _asyncReadStagePending = false;
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw;
            }
            finally
            {
                if (asyncCountNeedsDecrement)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                if (!endEventWritten)
                {
                    WriteEndExecuteEvent(success: false, sqlExceptionNumber, isSynchronous: false);
                }
                _asyncReadStagePending = false;
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
            }
        }

        private async Task<SqlDataReader> CompleteExecuteReaderAfterReadAsync(
            SqlConnection activeConnection,
            ValueTask<bool> readVt,
            CancellationTokenRegistration registration)
        {
            bool asyncCountDecremented = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await readVt.ConfigureAwait(false);
                endEventWritten = true;
                return FinishExecuteReaderAfterRead(activeConnection, ref asyncCountDecremented);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw;
            }
            finally
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                if (!endEventWritten)
                {
                    WriteEndExecuteEvent(success: false, sqlExceptionNumber, isSynchronous: false);
                }
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
            }
        }

        private async Task<SqlDataReader> CompleteExecuteReaderAfterReadNoCancelAsync(
            SqlConnection activeConnection,
            ValueTask<bool> readVt)
        {
            bool asyncCountDecremented = false;
            bool endEventWritten = false;
            int? sqlExceptionNumber = null;
            try
            {
                await readVt.ConfigureAwait(false);
                endEventWritten = true;
                return FinishExecuteReaderAfterRead(activeConnection, ref asyncCountDecremented);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                ReturnCachedAsyncState(activeConnection);
                ReliablePutStateObject();
                throw;
            }
            finally
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                if (!endEventWritten)
                {
                    WriteEndExecuteEvent(success: false, sqlExceptionNumber, isSynchronous: false);
                }
                activeConnection.RemoveWeakReference(this);
            }
        }

        private Task<SqlDataReader> InternalExecuteReaderWithRetryAsync(
            CommandBehavior commandBehavior,
            CancellationToken cancellationToken)
        {
            return RetryLogicProvider.ExecuteAsync(
                sender: this,
                () => InternalExecuteReaderAsync(commandBehavior, cancellationToken),
                cancellationToken);
        }

        private SqlDataReader InternalEndExecuteReader(IAsyncResult asyncResult, bool isInternal, string endMethod)
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.InternalEndExecuteReader | INFO | " +
                "Object Id {0}, " +
                "Client Connection Id {1}, " +
                "MARS={2}, " +
                "AsyncCommandInProgress={3}",
                ObjectID,
                _activeConnection?.ClientConnectionId,
                _activeConnection?.Parser?.MARSOn,
                _activeConnection?.AsyncCommandInProgress);

            VerifyEndExecuteState((Task)asyncResult, endMethod);
            WaitForAsyncResults(asyncResult, isInternal);

            CheckThrowSNIException();

            SqlDataReader reader = CompleteAsyncExecuteReader(isInternal, forDescribeParameterEncryption: false);
            Debug.Assert(_stateObj is null, "non-null state object in InternalEndExecuteReader");
            return reader;
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        // @TODO: We're passing way too many arguments around here... can we simplify this some?
        // task is created in case of pending asynchronous write, returned SqlDataReader should not be utilized until that task is complete
        private SqlDataReader RunExecuteReader(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            TaskCompletionSource<object> completion,
            int timeout,
            out Task executeTask,
            out bool usedCache, // @TODO: This can be eliminated if we do not retry via recursion
            bool asyncWrite = false,
            bool isRetry = false,
            [CallerMemberName] string method = "",
            CancellationToken cancellationToken = default) =>
            RunExecuteReaderCore(
                cmdBehavior,
                runBehavior,
                returnStream,
                completion is not null,
                timeout,
                out executeTask,
                out usedCache,
                asyncWrite,
                isRetry,
                method);

        private SqlDataReader RunExecuteReaderCore(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            bool isAsync,
            int timeout,
            out Task executeTask,
            out bool usedCache,
            bool asyncWrite,
            bool isRetry,
            string method,
            SqlDataReader reusedReader = null)
        {
            usedCache = false;
            executeTask = null;

            _rowsAffected = -1;

            if ((cmdBehavior & CommandBehavior.SingleRow) != 0)
            {
                // CommandBehavior.SingleRow implies CommandBehavior.SingleResult
                cmdBehavior |= CommandBehavior.SingleResult;
            }

            // This function may throw for an invalid connection
            if (!isRetry)
            {
                ValidateCommand(isAsync, method);
            }

            SqlStatistics statistics = Statistics;
            if (statistics is not null)
            {
                if ((!IsDirty && IsPrepared && !_hiddenPrepare) ||
                    (IsPrepared && _execType == EXECTYPE.PREPAREPENDING))
                {
                    statistics.SafeIncrement(ref statistics._preparedExecs);
                }
                else
                {
                    statistics.SafeIncrement(ref statistics._unpreparedExecs);
                }
            }

            return RunExecuteReaderTds(
                cmdBehavior,
                runBehavior,
                returnStream,
                isAsync,
                timeout,
                out executeTask,
                asyncWrite: asyncWrite && isAsync,
                isRetry,
                ds: reusedReader);
        }

        // @TODO: This method *needs* to be broken up into separate ones for each type of execution
        private SqlDataReader RunExecuteReaderTds(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            bool isAsync,
            int timeout,
            out Task task,
            bool asyncWrite,
            bool isRetry, // @TODO: This isn't used in netfx?
            SqlDataReader ds = null,
            bool describeParameterEncryptionRequest = false) // @TODO: This is hidden by an overload
        {
            Debug.Assert(!asyncWrite || isAsync, "AsyncWrite should be always accompanied by Async");

            if (ds == null && returnStream)
            {
                ds = new SqlDataReader(this, cmdBehavior);
            }

            Task reconnectTask = _activeConnection.ValidateAndReconnect(beforeDisconnect: null, timeout);
            if (reconnectTask is not null)
            {
                long reconnectionStart = ADP.TimerCurrent();
                if (isAsync)
                {
                    TaskCompletionSource<object> completion = new TaskCompletionSource<object>();
                    ReconnectGate gate = new ReconnectGate(completion);
                    _activeConnection.RegisterWaitingForReconnect(completion.Task);
                    _reconnectionCompletionSource = completion;
                    Volatile.Write(ref _reconnectionGate, gate);

                    // Sets up a recursive call
                    RunExecuteReaderTdsSetupReconnectContinuation(
                        cmdBehavior,
                        runBehavior,
                        returnStream,
                        isAsync,
                        timeout,
                        asyncWrite,
                        isRetry,
                        ds,
                        reconnectTask,
                        reconnectionStart,
                        completion,
                        gate,
                        describeParameterEncryptionRequest);

                    task = completion.Task;
                    return ds;
                }
                else
                {
                    AsyncHelper.WaitForCompletion(
                        reconnectTask,
                        timeout,
                        onTimeout: static () => throw SQL.CR_ReconnectTimeout());
                    timeout = TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart);
                }
            }

            // Make sure we have good parameter information
            Debug.Assert(_activeConnection.Parser is not null, "TdsParser class should not be null in Command.Execute!");

            bool inSchema = (cmdBehavior & CommandBehavior.SchemaOnly) != 0;

            // Create a new RPC
            _SqlRPC rpc = null;

            task = null;
            string optionSettings = null;
            bool processFinallyBlock = true;
            bool decrementAsyncCountOnFailure = false;

            if (isAsync)
            {
                SqlConnectionInternal innerConnection = _activeConnection.GetOpenTdsConnection();
                innerConnection.IncrementAsyncCount();
                decrementAsyncCountOnFailure = true;
            }

            try
            {
                if (asyncWrite)
                {
                    _activeConnection.AddWeakReference(this, SqlReferenceCollection.CommandTag);
                }

                GetStateObject();
                Task writeTask;

                if (_batchRPCMode)
                {
                    // @TODO: Execute as batch RPC
                    Debug.Assert(inSchema == false, "Batch RPC does not support schema only command behavior");
                    Debug.Assert(!IsPrepared, "Batch RPC should not be prepared!");
                    Debug.Assert(!IsDirty, "Batch RPC should not be marked as dirty!");
                    Debug.Assert(_RPCList != null, "RunExecuteReader rpc array not provided");
                    writeTask = _stateObj.Parser.TdsExecuteRPC(
                        this,
                        _RPCList,
                        timeout,
                        inSchema,
                        _stateObj,
                        CommandType is CommandType.StoredProcedure,
                        sync: !asyncWrite);
                }
                else if (CommandType is CommandType.Text && GetParameterCount(_parameters) == 0)
                {
                    // @TODO: Execute as batch (or text without parameters)
                    // Send over SQL Batch command if we are not a stored proc and have no parameters
                    Debug.Assert(!IsUserPrepared, "CommandType.Text with no params should not be prepared!");

                    if (returnStream && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.RunExecuteReaderTds | Info | " +
                            "Object Id {0}, " +
                            "Activity Id {1}, " +
                            "Client Connection Id {2}, " +
                            "Command executed as SQLBATCH, " +
                            "Command Text '{3}'",
                            ObjectID,
                            ActivityCorrelator.Current,
                            _activeConnection?.ClientConnectionId,
                            CommandText);
                    }

                    string text = GetCommandText(cmdBehavior) + GetOptionsResetString(cmdBehavior);
                    writeTask = _stateObj.Parser.TdsExecuteSQLBatch(
                        text,
                        timeout,
                        _stateObj,
                        sync: !asyncWrite);
                }
                else if (CommandType is CommandType.Text)
                {
                    // @TODO: Execute as RPC (or text with parameters)
                    if (IsDirty)
                    {
                        // Can have cached metadata if dirty because of parameters
                        Debug.Assert(_cachedMetaData == null || !_dirty, "dirty query should not have cached metadata!");

                        // Someone changed the command text or the parameter schema so we must
                        // unprepare the command
                        // remember that IsDirty includes test for IsPrepared! @TODO: Very confusing!
                        if (_execType is EXECTYPE.PREPARED)
                        {
                            _hiddenPrepare = true;
                        }

                        Unprepare();
                        IsDirty = false;
                    }

                    if (_execType is EXECTYPE.PREPARED)
                    {
                        Debug.Assert(IsPrepared && _prepareHandle != s_cachedInvalidPrepareHandle, "invalid attempt to call sp_execute without a handle!");
                        rpc = BuildExecute(inSchema);
                    }
                    else if (_execType is EXECTYPE.PREPAREPENDING)
                    {
                        rpc = BuildPrepExec(cmdBehavior);

                        // Next time through, only do an exec
                        _execType = EXECTYPE.PREPARED;
                        _preparedConnectionCloseCount = _activeConnection.CloseCount;
                        _preparedConnectionReconnectCount = _activeConnection.ReconnectCount;

                        // Mark ourselves as preparing the command
                        _inPrepare = true;
                    }
                    else
                    {
                        Debug.Assert(_execType is EXECTYPE.UNPREPARED, "Invalid execType!");
                        BuildExecuteSql(cmdBehavior, _parameters, ref rpc);
                    }

                    rpc.options = TdsEnums.RPC_NOMETADATA;
                    if (returnStream && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.RunExecuteReaderTds | Info | " +
                            "Object Id {0}, " +
                            "Activity Id {1}, " +
                            "Client Connection Id {2}, " +
                            "Command executed as RPC, " +
                            "RPC Name '{3}'",
                            ObjectID,
                            ActivityCorrelator.Current,
                            _activeConnection?.ClientConnectionId,
                            rpc.rpcName);
                    }

                    Debug.Assert(_rpcArrayOf1[0] == rpc);
                    writeTask = _stateObj.Parser.TdsExecuteRPC(
                        this,
                        _rpcArrayOf1,
                        timeout,
                        inSchema,
                        _stateObj,
                        CommandType is CommandType.StoredProcedure, // @TODO: uhhhhh this shouldn't ever be true?
                        sync: !asyncWrite);
                }
                else
                {
                    // @TODO: Execute as sproc
                    Debug.Assert(CommandType is CommandType.StoredProcedure, "unknown command type!");

                    BuildRPC(inSchema, _parameters, ref rpc);

                    // If we need to augment the command because a user has changed the command
                    // behavior (e.g. FillSchema) then batch sql them over. This is inefficient (3
                    // round trips) but the only way we can get metadata only from a stored proc.
                    optionSettings = GetOptionsSetString(cmdBehavior);

                    if (returnStream && SqlClientEventSource.Log.IsTraceEnabled())
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.RunExecuteReaderTds | Info | " +
                            "Object Id {0}, " +
                            "Activity Id {1}, " +
                            "Client Connection Id {2}, " +
                            "Command executed as RPC, " +
                            "RPC Name '{3}'",
                            ObjectID,
                            ActivityCorrelator.Current,
                            _activeConnection?.ClientConnectionId,
                            CommandText);
                    }

                    // Turn set options ON
                    if (optionSettings is not null)
                    {
                        Task executeTask = _stateObj.Parser.TdsExecuteSQLBatch(
                            optionSettings,
                            timeout,
                            _stateObj,
                            sync: true);

                        Debug.Assert(executeTask is null, "Shouldn't get a task when doing sync writes");
                        Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");

                        TdsOperationStatus result = _stateObj.Parser.TryRun(
                            RunBehavior.UntilDone,
                            cmdHandler: this,
                            dataStream: null,
                            bulkCopyHandler: null,
                            _stateObj,
                            out bool _);
                        if (result is not TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }

                        // And turn OFF when the ds exhausts the stream on Close()
                        optionSettings = GetOptionsResetString(cmdBehavior);
                    }

                    // Execute sproc
                    Debug.Assert(_rpcArrayOf1[0] == rpc);
                    writeTask = _stateObj.Parser.TdsExecuteRPC(
                        this,
                        _rpcArrayOf1,
                        timeout,
                        inSchema,
                        _stateObj,
                        isCommandProc: CommandType is CommandType.StoredProcedure, // @TODO: This should always be true...
                        sync: !asyncWrite);
                }

                Debug.Assert(writeTask is null || isAsync, "Returned task in sync mode");

                if (isAsync)
                {
                    decrementAsyncCountOnFailure = false;
                    if (writeTask is not null)
                    {
                        task = RunExecuteReaderTdsSetupContinuation(
                            runBehavior, ds, optionSettings, writeTask);
                    }
                    else
                    {
                        CachedAsyncState.SetAsyncReaderState(ds, runBehavior, optionSettings);
                    }
                }
                else
                {
                    // Always execute - even if no reader!
                    FinishExecuteReader(
                        ds,
                        runBehavior,
                        optionSettings,
                        isInternal: false);
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);

                if (decrementAsyncCountOnFailure)
                {
                    if (_activeConnection.InnerConnection is SqlConnectionInternal innerConnectionTds)
                    {
                        // It may be closed
                        innerConnectionTds.DecrementAsyncCount();
                    }
                }

                throw;
            }
            finally
            {
                if (processFinallyBlock && !isAsync)
                {
                    // When executing async, we need to keep the _stateObj alive...
                    PutStateObject();
                }
            }

            Debug.Assert(isAsync || _stateObj == null, "non-null state object in RunExecuteReader");
            return ds;
        }

        private Task RunExecuteReaderTdsSetupContinuation(
            RunBehavior runBehavior,
            SqlDataReader ds,
            string optionSettings,
            Task writeTask)
        {
            // @TODO: Why use the state version if we can't make this a static helper?
            return AsyncHelper.CreateContinuationTaskWithState(
                taskToContinue: writeTask,
                state: _activeConnection,
                onSuccess: sqlConnection =>
                {
                    try
                    {
                        // This will throw if the connection is closed.
                        // @TODO: So... can we have something that specifically does that?
                        sqlConnection.GetOpenTdsConnection();
                        CachedAsyncState.SetAsyncReaderState(ds, runBehavior, optionSettings);
                    }
                    catch
                    {
                        TryDecrementAsyncCount(sqlConnection);
                        throw;
                    }
                },
                onFailure: static (sqlConnection, _) =>
                {
                    TryDecrementAsyncCount(sqlConnection);
                },
                onCancellation: static sqlConnection =>
                {
                    TryDecrementAsyncCount(sqlConnection);
                });
        }

        // @TODO: This is way too many parameters being shoveled back and forth. We can do better.
        private void RunExecuteReaderTdsSetupReconnectContinuation(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            bool isAsync,
            int timeout,
            bool asyncWrite,
            bool isRetry,
            SqlDataReader ds,
            Task reconnectTask,
            long reconnectionStart,
            TaskCompletionSource<object> completion, // @TODO: I think this can be an untyped TCS.
            ReconnectGate gate,
            bool describeParameterEncryptionRequest)
        {
            CancellationTokenSource timeoutCts = null;
            int timeoutCtsState = 0; // 0 = active, 1 = delay completed & disposed, 2 = caller claimed cancel/dispose
            if (timeout > 0)
            {
                timeoutCts = new CancellationTokenSource();
                Task.Delay(TimeSpan.FromSeconds(timeout), timeoutCts.Token)
                    .ContinueWith(
                        task =>
                        {
                            try
                            {
                                if (!task.IsCanceled && gate.TrySetTimeout(SQL.CR_ReconnectTimeout()))
                                {
                                    Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                                }
                            }
                            finally
                            {
                                if (Interlocked.CompareExchange(ref timeoutCtsState, 1, 0) == 0)
                                {
                                    timeoutCts.Dispose();
                                }
                            }
                        },
                        cancellationToken: CancellationToken.None,
                        continuationOptions: TaskContinuationOptions.ExecuteSynchronously,
                        scheduler: TaskScheduler.Default);
            }

            // @TODO: With an object to pass around we can use the state-based version
            AsyncHelper.ContinueTask(
                reconnectTask,
                completion,
                onSuccess: () =>
                {
                    if (!gate.TryClaimExecution())
                    {
                        if (!completion.Task.IsCanceled)
                        {
                            Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                        }
                        Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                        CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);
                        return;
                    }

                    Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                    CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);

                    RunExecuteReaderTds(
                        cmdBehavior,
                        runBehavior,
                        returnStream,
                        isAsync,
                        TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart),
                        out Task subTask,
                        asyncWrite,
                        isRetry,
                        ds);

                    if (subTask is null)
                    {
                        completion.TrySetResult(null);
                    }
                    else
                    {
                        AsyncHelper.ContinueTaskWithState(
                            subTask,
                            completion,
                            state: completion,
                            onSuccess: static state => ((TaskCompletionSource<object>)state).TrySetResult(null));
                    }
                },
                onFailure: _ =>
                {
                    gate.MarkTerminated();
                    if (!completion.Task.IsCanceled)
                    {
                        Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    }
                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                    CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);
                },
                onCancellation: () =>
                {
                    gate.MarkTerminated();
                    if (!completion.Task.IsCanceled)
                    {
                        Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    }
                    Interlocked.CompareExchange(ref _reconnectionGate, null, gate);
                    CancelAndDisposeTimeout(timeoutCts, ref timeoutCtsState);
                });
        }

        private static void CancelAndDisposeTimeout(CancellationTokenSource timeoutCts, ref int timeoutCtsState)
        {
            if (timeoutCts is not null && Interlocked.CompareExchange(ref timeoutCtsState, 2, 0) == 0)
            {
                timeoutCts.Cancel();
                timeoutCts.Dispose();
            }
        }

        private SqlDataReader RunExecuteReaderWithRetry(
            CommandBehavior cmdBehavior,
            RunBehavior runBehavior,
            bool returnStream,
            [CallerMemberName] string method = "") =>
            RetryLogicProvider.Execute(
                this,
                () => RunExecuteReader(cmdBehavior, runBehavior, returnStream, method));

        #endregion

        internal sealed class ExecuteReaderAsyncCallContext
            : AAsyncCallContext<SqlCommand, SqlDataReader, CancellationTokenRegistration>
        {
            public SqlCommand Command => _owner;

            public CommandBehavior CommandBehavior { get; set; }

            public Guid OperationId { get; set; }

            public CancellationToken CancellationToken { get; set; }

            public TaskCompletionSource<SqlDataReader> TaskCompletionSource => _source;

            public void Set(
                SqlCommand command,
                TaskCompletionSource<SqlDataReader> source,
                CancellationTokenRegistration disposable,
                CommandBehavior behavior,
                Guid operationId)
            {
                base.Set(command, source, disposable);
                CommandBehavior = behavior;
                OperationId = operationId;
            }

            protected override void AfterCleared(SqlCommand owner)
            {
                DbConnectionInternal internalConnection = owner?._activeConnection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetCommandExecuteReaderAsyncContext(this);
                }
            }

            protected override void Clear()
            {
                OperationId = Guid.Empty;
                CommandBehavior = CommandBehavior.Default;
                CancellationToken = default;
            }
        }
    }
}
