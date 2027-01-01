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
        #region Private Methods

        /// <summary>
        /// Generates a parameter list string for use with sp_executesql, sp_prepare, and sp_prepexec.
        /// </summary>
        // @TODO: How does this compare with BuildStoredProcedureStatementForColumnEncryption
        private string BuildParamList(TdsParser parser, SqlParameterCollection parameters, bool includeReturnValue)
        {
            if (TryGetCachedParamList(parameters, includeReturnValue, out string cachedParamList))
            {
                return cachedParamList;
            }

            SqlParameter singleFixedParam = null;
            bool canCacheSingleFixed = CommandType == CommandType.Text &&
                IsSingleFixedParamCacheEligible(parameters, includeReturnValue, out singleFixedParam);
            if (canCacheSingleFixed &&
                s_singleFixedParamListCache.TryGetValue((singleFixedParam.ParameterName, singleFixedParam.SqlDbType), out string sharedParamList))
            {
                singleFixedParam.Validate(0, isCommandProc: false);
                return sharedParamList;
            }

            string firstIndexedName = null;
            SqlDbType indexedDbType = default;
            bool canCacheIndexedFixed = !canCacheSingleFixed &&
                CommandType == CommandType.Text &&
                TryMatchHomogeneousIndexedFixedParams(parameters, includeReturnValue, out firstIndexedName, out indexedDbType);
            if (canCacheIndexedFixed &&
                s_homogeneousIndexedParamListCache.TryGetValue((firstIndexedName, indexedDbType, parameters.Count), out string sharedIndexedList))
            {
                for (int i = 0; i < parameters.Count; i++)
                {
                    parameters.InternalGet(i).Validate(i, isCommandProc: false);
                }
                return sharedIndexedList;
            }

            Span<char> stackBuf = stackalloc char[256];
            var paramList = new Microsoft.Data.Common.ValueStringBuilder(stackBuf);
            try
            {
                bool fAddSeparator = false; // @TODO: Drop f prefix
                bool ansiSizeExpanded = false;

                int count = parameters.Count;
                for (int i = 0; i < count; i++)
                {
                    SqlParameter sqlParam = parameters[i];
                    sqlParam.Validate(i, isCommandProc: CommandType is CommandType.StoredProcedure);

                    if (!ShouldSendParameter(sqlParam, includeReturnValue))
                    {
                        continue;
                    }

                    if (fAddSeparator)
                    {
                        paramList.Append(',');
                    }

                    SqlParameter.AppendPrefixedParameterName(ref paramList, sqlParam.ParameterName);

                    MetaType mt = sqlParam.InternalMetaType;

                    paramList.Append(' ');
                    if (mt.SqlDbType is SqlDbType.Udt)
                    {
                        string fullTypeName = sqlParam.UdtTypeName;
                        if (string.IsNullOrEmpty(fullTypeName))
                        {
                            throw SQL.MustSetUdtTypeNameForUdtParams();
                        }

                        paramList.Append(ParseAndQuoteIdentifier(fullTypeName, isUdtTypeName: true));
                    }
                    else if (mt.SqlDbType is SqlDbType.Structured)
                    {
                        string typeName = sqlParam.TypeName;
                        if (string.IsNullOrEmpty(typeName))
                        {
                            throw SQL.MustSetTypeNameForParam(mt.TypeName, sqlParam.GetPrefixedParameterName());
                        }

                        paramList.Append(ParseAndQuoteIdentifier(typeName, isUdtTypeName: false));
                        paramList.Append(" READONLY");
                    }
                    else
                    {
                        mt = sqlParam.ValidateTypeLengths();
                        if (!mt.IsPlp && sqlParam.Direction is not ParameterDirection.Output)
                        {
                            sqlParam.FixStreamDataForNonPLP();
                        }

                        paramList.Append(mt.TypeName);
                    }

                    fAddSeparator = true;

                    if (mt.SqlDbType is SqlDbType.Decimal)
                    {
                        byte precision = sqlParam.GetActualPrecision();
                        if (precision == 0)
                        {
                            precision = TdsEnums.DEFAULT_NUMERIC_PRECISION;
                        }

                        byte scale = sqlParam.GetActualScale();

                        paramList.Append('(');
                        paramList.AppendInt32(precision);
                        paramList.Append(',');
                        paramList.AppendInt32(scale);
                        paramList.Append(')');
                    }
                    else if (mt.IsVarTime)
                    {
                        byte scale = sqlParam.GetActualScale();
                        paramList.Append('(');
                        paramList.AppendInt32(scale);
                        paramList.Append(')');
                    }
                    else if (mt.SqlDbType is SqlDbTypeExtensions.Vector)
                    {
                        ISqlVector vectorProps = (ISqlVector)sqlParam.Value;
                        MetaType.AppendVectorTypeArguments(
                            ref paramList, vectorProps.Length, vectorProps.ElementType);
                    }
                    else if (!mt.IsFixed && !mt.IsLong && mt.SqlDbType is not  SqlDbType.Timestamp
                                                                       and not SqlDbType.Udt
                                                                       and not SqlDbType.Structured)
                    {
                        int size = sqlParam.Size;

                        if (mt.IsAnsiType)
                        {
                            object val = sqlParam.GetCoercedValue();
                            string s = null;

                            if (val is not null && val != DBNull.Value)
                            {
                                s = val as string;
                                if (s is null)
                                {
                                    SqlString sval = val is SqlString sqlVal ? sqlVal : SqlString.Null;
                                    if (!sval.IsNull)
                                    {
                                        s = sval.Value;
                                    }
                                }
                            }

                            if (s is not null)
                            {
                                int actualBytes = parser.GetEncodingCharLength(
                                    value: s,
                                    numChars: sqlParam.GetActualSize(),
                                    charOffset: sqlParam.Offset,
                                    encoding: null);
                                if (actualBytes > size)
                                {
                                    size = actualBytes;
                                    ansiSizeExpanded = true;
                                }
                            }
                        }

                        if (size == 0)
                        {
                            size = mt.IsSizeInCharacters
                                ? TdsEnums.MAXSIZE >> 1
                                : TdsEnums.MAXSIZE;
                        }

                        paramList.Append('(');
                        paramList.AppendInt32(size);
                        paramList.Append(')');
                    }
                    else if (mt.IsPlp && mt.SqlDbType is not  SqlDbType.Xml
                                                      and not SqlDbType.Udt
                                                      and not SqlDbTypeExtensions.Json)
                    {
                        paramList.Append("(max) ");
                    }

                    if (sqlParam.Direction is not ParameterDirection.Input)
                    {
                        paramList.Append(' ');
                        paramList.Append(TdsEnums.PARAM_OUTPUT);
                    }
                }

                string builtParamList = paramList.ToString();
                if (canCacheSingleFixed)
                {
                    TryCacheSingleFixedParamList((singleFixedParam.ParameterName, singleFixedParam.SqlDbType), builtParamList);
                }
                else if (canCacheIndexedFixed)
                {
                    TryCacheHomogeneousIndexedParamList((firstIndexedName, indexedDbType, parameters.Count), builtParamList);
                }
                CacheParamList(parameters, includeReturnValue, builtParamList, allowCache: !ansiSizeExpanded);
                return builtParamList;
            }
            finally
            {
                paramList.Dispose();
            }
        }

        /// <summary>
        /// This method is used to route CancellationTokens to the Cancel method. Cancellation is a
        /// suggestion, and exceptions should be ignored rather than allowed to be unhandled, as
        /// there is no way to route them to the caller. It would be expected that the error will
        /// be observed anyway from the regular method. An example is cancelling an operation on a
        /// closed connection.
        /// </summary>
        // @TODO: If this is only used in above callback, just combine them together.
        private void CancelIgnoreFailure()
        {
            try
            {
                Cancel();
            }
            catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
            {
                // We are ignoring failure here.
            }
        }

        // @TODO: Rename to match naming convention
        private void CheckThrowSNIException() =>
            _stateObj?.CheckThrowSNIException();

        // @TODO: The naming of this is a bit sketchy, it implies we're just returning CommandText, but we're adding the options string to it. I'd suggest either removing the method entirely or renaming to indicate the
        private string GetCommandText(CommandBehavior behavior)
        {
            // Build the batch string we send over, since we execute within a stored proc
            // (sp_executesql), the SET options never need to be turned off since they are scoped
            // to the sproc.
            Debug.Assert(CommandType is CommandType.Text,
                "invalid call to GetCommandText for stored proc!");
            return GetOptionsSetString(behavior) + CommandText;
        }

        private SqlParameterCollection GetCurrentParameterCollection()
        {
            if (!_batchRPCMode)
            {
                return _parameters;
            }

            if (_RPCList.Count > _currentlyExecutingBatch)
            {
                return _RPCList[_currentlyExecutingBatch].userParams;
            }

            // @TODO: Is there any point to us failing here?
            Debug.Fail("OnReturnValue: SqlCommand got too many DONEPROC events");
            return null;
        }

        // @TODO: Why not *return* it? (update: ok, this is because the intention is to reuse existing RPC objects, but the way it is doing it is confusing)
        // @TODO: Rename to match naming conventions GetRpcObject
        // @TODO: This method would be less confusing if the initialized rpc is always provided (ie, the caller knows which member to grab an existing rpc from), and this method just initializes it.
        private void GetRPCObject(
            int systemParamCount,
            int userParamCount,
            ref _SqlRPC rpc, // @TODO: When is this not null?
            bool forSpDescribeParameterEncryption)
        {
            // @TODO: This method seems like its overoptimizing for no good reason. It basically exists just to allow reuse of an _SqlRPC object.

            // Designed to minimize necessary allocations
            if (rpc is null)
            {
                if (_rpcArrayOf1 is null)
                {
                    _rpcArrayOf1 = new _SqlRPC[1];
                    _rpcArrayOf1[0] = new _SqlRPC();
                }

                rpc = _rpcArrayOf1[0];
            }

            // @TODO: This should be a "clear" or "reset" method on the _SqlRPC object. But reuse of an object like this is dangerous.
            rpc.ProcID = 0;
            rpc.rpcName = null;
            rpc.options = 0;
            rpc.useInlineExecSql = false;
            rpc.sysCommandText = null;
            rpc.sysParamList = null;
            rpc.systemParamCount = systemParamCount;
            rpc.needsFetchParameterEncryptionMetadata = false;

            // Make sure there is enough space in the parameters and param options arrays
            int currentSystemParamCount = rpc.systemParams?.Length ?? 0;
            if (currentSystemParamCount < systemParamCount)
            {
                // @TODO: It's especially dangerous because we'll be leaking parameters and data.
                Array.Resize(ref rpc.systemParams, systemParamCount);
                Array.Resize(ref rpc.systemParamOptions, systemParamCount);

                // Initialize new elements in the array
                for (int index = currentSystemParamCount; index < systemParamCount; index++)
                {
                    rpc.systemParams[index] = new SqlParameter();
                }
            }

            for (int i = 0; i < systemParamCount; i++)
            {
                rpc.systemParamOptions[i] = 0;
            }

            int currentUserParamCount = rpc.userParamMap?.Length ?? 0;
            if (currentUserParamCount < userParamCount)
            {
                Array.Resize(ref rpc.userParamMap, userParamCount);
            }
        }

        // @TODO: This method is smelly - it gets the parser state object from the parser and stores it, but also handles the cancelled exception throwing and connection closed exception throwing.
        private void GetStateObject(TdsParser parser = null) // @TODO: Is this ever not null?
        {
            Debug.Assert(_stateObj is null, "StateObject not null on GetStateObject");
            Debug.Assert(_activeConnection is not null, "no active connection?");

            if (_pendingCancel)
            {
                _pendingCancel = false; // Not really needed, but we'll reset anyway.

                // If a pendingCancel exists on the object, we must have had a Cancel() call
                // between the point that we entered an Execute* API and the point in Execute* that
                // we proceeded to call this function and obtain a stateObject. In that case, we
                // now throw a cancelled error.
                throw SQL.OperationCancelled();
            }

            if (parser == null)
            {
                parser = _activeConnection.Parser;
                if (parser == null || parser.State is TdsParserState.Broken or TdsParserState.Closed)
                {
                    // Connection's parser is null as well, therefore we must be closed
                    throw ADP.ClosedConnectionError();
                }
            }

            TdsParserStateObject stateObj = parser.GetSession(this);
            stateObj.StartSession(this);

            _stateObj = stateObj;

            if (_pendingCancel)
            {
                _pendingCancel = false; // Not really needed, but we'll reset anyway.

                // If a pendingCancel exists on the object, we must have had a Cancel() call
                // between the point that we entered this function and the point where we obtained
                // and actually assigned the stateObject to the local member. It is possible that
                // the flag is set as well as a call to stateObj.Cancel - though that would be a
                // no-op. So - throw.
                throw SQL.OperationCancelled();
            }
        }

        // @TODO: Rename PrepareInternal
        private void InternalPrepare()
        {
            if (IsDirty)
            {
                Debug.Assert(_cachedMetaData is null || !_dirty, "dirty query should not have cached metadata!");

                // Someone changed the command text or the parameter schema so we must unprepare the command
                Unprepare();
                IsDirty = false;
            }

            Debug.Assert(_execType is not EXECTYPE.PREPARED, "Invalid attempt to Prepare already Prepared command!");
            Debug.Assert(_activeConnection is not null, "must have an open connection to Prepare");
            Debug.Assert(_stateObj is not null, "TdsParserStateObject should not be null");
            Debug.Assert(_stateObj.Parser is not null, "TdsParser class should not be null in Command.Execute!");
            Debug.Assert(_stateObj.Parser == _activeConnection.Parser, "stateobject parser not same as connection parser");
            Debug.Assert(!_inPrepare, "Already in Prepare cycle, this.inPrepare should be false!");

            // Remember that the user wants to prepare but don't actually do an RPC
            _execType = EXECTYPE.PREPAREPENDING;

            // Note the current close count of the connection - this will tell us if the
            // connection has been closed between calls to Prepare() and Execute
            _preparedConnectionCloseCount = _activeConnection.CloseCount;
            _preparedConnectionReconnectCount = _activeConnection.ReconnectCount;

            Statistics?.SafeIncrement(ref Statistics._prepares);
        }

        private void PropertyChanging()
        {
            IsDirty = true;
        }

        private void PutStateObject()
        {
            TdsParserStateObject stateObject = _stateObj;
            _stateObj = null;

            stateObject?.CloseSession();
        }

        private Task<T> RegisterForConnectionCloseNotification<T>(Task<T> outerTask)
        {
            SqlConnection connection = _activeConnection;
            if (connection is null)
            {
                throw ADP.ClosedConnectionError();
            }

            return connection.RegisterForConnectionCloseNotification(
                outerTask,
                this,
                SqlReferenceCollection.CommandTag);
        }

        // @TODO: THERE IS NOTHING RELIABLE ABOUT THIS!!! REMOVE!!!
        private void ReliablePutStateObject() =>
            PutStateObject();

        // @TODO Rename to match naming conventions
        private void SetUpRPCParameters(_SqlRPC rpc, bool inSchema, SqlParameterCollection parameters)
        {
            int paramCount = GetParameterCount(parameters);
            int userParamCount = 0;

            for (int index = 0; index < paramCount; index++)
            {
                SqlParameter parameter = parameters[index];
                parameter.Validate(index, isCommandProc: CommandType is CommandType.StoredProcedure);

                // Func will change type to that with a 4 byte length if the type has a 2 byte
                // length and a parameter length > than that expressible in 2 bytes.
                if (!parameter.ValidateTypeLengths().IsPlp && parameter.Direction is not ParameterDirection.Output)
                {
                    parameter.FixStreamDataForNonPLP();
                }

                if (ShouldSendParameter(parameter))
                {
                    byte options = 0;

                    // Set output bit
                    if (parameter.Direction is ParameterDirection.InputOutput or ParameterDirection.Output)
                    {
                        options |= TdsEnums.RPC_PARAM_BYREF;
                    }

                    // Set default value bit
                    if (parameter.Direction is not ParameterDirection.Output)
                    {
                        // Remember that Convert.IsEmpty is null, DBNull.Value is a database null!

                        // Don't assume a default value exists for parameters in the case when the
                        // user is simply requesting schema. TVPs use DEFAULT and do not allow
                        // NULL, even for schema only.
                        if (parameter.Value is null && (!inSchema || parameter.SqlDbType is SqlDbType.Structured))
                        {
                            options |= TdsEnums.RPC_PARAM_DEFAULT;
                        }

                        // Detect incorrectly derived type names unchanged by the caller and fix
                        if (parameter.IsDerivedParameterTypeName)
                        {
                            string[] parts = MultipartIdentifier.ParseMultipartIdentifier(
                                parameter.TypeName,
                                property: Strings.SQL_TDSParserTableName,
                                throwOnEmptyMultipartIdentifier: false);
                            // @TODO: Combine this and inner if statement
                            if (parts?.Length == 4)
                            {
                                if (parts[3] is not null && // Name must not be null
                                    parts[2] is not null && // Schema must not be null
                                    parts[1] is not null)   // Server should not be null or we don't need to remove it
                                {
                                    parameter.TypeName = QuoteIdentifier(parts.AsSpan(2, 2));
                                }
                            }
                        }
                    }

                    rpc.userParamMap[userParamCount] = ((long)options << 32) | (long)index;
                    userParamCount++;

                    // Must set parameter option bit for LOB_COOKIE if unfilled LazyMat blob
                }
            }

            rpc.userParamCount = userParamCount;
            rpc.userParams = parameters;
        }

        private void ClearCompletedReconnectionState()
        {
            TaskCompletionSource<object> reconnectCompletionSource = Volatile.Read(ref _reconnectionCompletionSource);
            if (reconnectCompletionSource is not null && reconnectCompletionSource.Task.IsCompleted)
            {
                Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, reconnectCompletionSource);
            }

            ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
            if (reconnectGate is not null && reconnectGate.Completion.Task.IsCompleted)
            {
                Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
            }
        }

        private void ThrowIfReconnectionHasBeenCanceled()
        {
            if (_stateObj is not null)
            {
                return;
            }

            TaskCompletionSource<object> reconnectTcs = Volatile.Read(ref _reconnectionCompletionSource);
            if (reconnectTcs?.Task.IsCanceled ?? false)
            {
                Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, reconnectTcs);
                ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
                if (reconnectGate is not null && ReferenceEquals(reconnectGate.Completion, reconnectTcs))
                {
                    Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
                }
                throw SQL.CR_ReconnectionCancelled();
            }
        }

        private bool TriggerInternalEndAndRetryIfNecessary(
            CommandBehavior behavior,
            object stateObject,
            int timeout,
            bool usedCache,
            bool isRetry,
            bool asyncWrite,
            TaskCompletionSource<object> globalCompletion,
            TaskCompletionSource<object> localCompletion,
            Func<SqlCommand, IAsyncResult, bool, string, object> endFunc,
            Func<SqlCommand, CommandBehavior, AsyncCallback, object, int, bool, bool, IAsyncResult> retryFunc,
            string endMethod,
            CancellationToken cancellationToken = default)
        {
            // We shouldn't be using the cache if we are in retry.
            Debug.Assert(!usedCache || !isRetry);

            return false;
        }

        private void Unprepare()
        {
            Debug.Assert(IsPrepared, "Invalid attempt to Unprepare a non-prepared command!");
            Debug.Assert(_activeConnection is not null, "must have an open connection to UnPrepare");
            Debug.Assert(!_inPrepare, "_inPrepare should be false!");

            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.UnPrepare | Info | " +
                "Object Id {0}, " +
                "Current Prepared Handle {1}",
                ObjectID,
                _prepareHandle);

            _execType = EXECTYPE.PREPAREPENDING;

            // Don't zero out the handle because we'll pass it in to sp_prepexec on the next prepare
            // Unless the close count isn't the same as when we last prepared
            if (_activeConnection.CloseCount != _preparedConnectionCloseCount ||
                _activeConnection.ReconnectCount != _preparedConnectionReconnectCount)
            {
                // Reset our handle
                _prepareHandle = s_cachedInvalidPrepareHandle;
            }

            _cachedMetaData = null;

            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.UnPrepare | Info | " +
                "Object Id {0}, Command unprepared.",
                ObjectID);
        }

        private void ValidateAsyncCommand()
        {
            if (_asyncReadStagePending)
            {
                throw SQL.PendingBeginXXXExists();
            }

            if (_cachedAsyncState is not null && _cachedAsyncState.PendingAsyncOperation)
            {
                // Enforce only one pending async execute at a time.
                if (_cachedAsyncState.IsActiveConnectionValid(_activeConnection))
                {
                    throw SQL.PendingBeginXXXExists();
                }

                // @TODO: This is smelly - why are we mucking with parser state obj here?
                _stateObj = null; // Session was re-claimed by session pool upon connection close.
                _cachedAsyncState.ResetAsyncState();
            }
        }

        // @TODO: isAsync isn't used.
        private void ValidateCommand(bool isAsync, [CallerMemberName] string method = "")
        {
            if (_activeConnection is null)
            {
                throw ADP.ConnectionRequired(method);
            }

            // Ensure that the connection is open and that the parser is in the correct state
            SqlConnectionInternal tdsConnection = _activeConnection.InnerConnection as SqlConnectionInternal;

            if (tdsConnection is not null) // @TODO: Why would it ever be null??
            {
                // @TODO: We check state here and in GetStateObject ... one or the other seems fishy.
                TdsParser parser = tdsConnection.Parser;
                if (parser is null || parser.State is TdsParserState.Closed)
                {
                    throw ADP.OpenConnectionRequired(method, ConnectionState.Closed);
                }

                if (parser.State is not TdsParserState.OpenLoggedIn)
                {
                    throw ADP.OpenConnectionRequired(method, ConnectionState.Broken);
                }
            }
            else if (_activeConnection.State is ConnectionState.Closed)
            {
                throw ADP.OpenConnectionRequired(method, ConnectionState.Closed);
            }
            else if (_activeConnection.State is ConnectionState.Broken)
            {
                throw ADP.OpenConnectionRequired(method, ConnectionState.Broken);
            }

            // @TODO: Ok, so ... why do we have other places calling this method?
            ValidateAsyncCommand();

            // Close any dead, non-MARS readers, if applicable, and throw if still busy. Throw if
            // we have a live reader for this command.
            _activeConnection.ValidateConnectionForExecute(method, this);

            // Check to see if the currently set transaction has completed. If so, null out our
            // local reference.
            if (_transaction is not null && _transaction.Connection is null)
            {
                _transaction = null;
            }

            // Throw if the connection is in a transaction but there is no locally assigned
            // transaction object.
            if (_activeConnection.HasLocalTransactionFromAPI && _transaction is null)
            {
                throw ADP.TransactionRequired(method);
            }

            // If we have a transaction, check to ensure that the active connection associated with
            // the transaction.
            if (_transaction is not null && _activeConnection != _transaction.Connection)
            {
                throw ADP.TransactionConnectionMismatch();
            }

            if (string.IsNullOrEmpty(CommandText))
            {
                throw ADP.CommandTextRequired(method);
            }

            ClearCompletedReconnectionState();
        }

        private void VerifyEndExecuteState(
            Task completionTask,
            string endMethod,
            bool fullCheckForColumnEncryption = false)
        {
            Debug.Assert(completionTask is not null);

            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.VerifyEndExecuteState | API | " +
                "Object Id {0}, " +
                "Client Connection Id {1}, " +
                "MARS={2}, " +
                "AsyncCommandInProgress={3}",
                ObjectID,
                _activeConnection?.ClientConnectionId,
                _activeConnection?.Parser?.MARSOn,
                _activeConnection?.AsyncCommandInProgress);

            if (completionTask.IsCanceled)
            {
                TryDecrementPendingAsyncCount();
                if (_stateObj is not null)
                {
                    // We failed to respond to attention, we have to quit!
                    _stateObj.Parser.State = TdsParserState.Broken;
                    _stateObj.Parser.Connection.BreakConnection();
                    _stateObj.Parser.ThrowExceptionAndWarning(_stateObj, this);
                }
                else
                {
                    TaskCompletionSource<object> reconnectTcs = Volatile.Read(ref _reconnectionCompletionSource);
                    Debug.Assert(reconnectTcs is null || reconnectTcs.Task.IsCanceled,
                        "ReconnectCompletionSource should be null or cancelled");
                    if (reconnectTcs is not null && reconnectTcs.Task.IsCanceled)
                    {
                        Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, reconnectTcs);
                        ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
                        if (reconnectGate is not null && ReferenceEquals(reconnectGate.Completion, reconnectTcs))
                        {
                            Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
                        }
                    }
                    throw SQL.CR_ReconnectionCancelled();
                }
            }
            else if (completionTask.IsFaulted)
            {
                TryDecrementPendingAsyncCount();
                throw completionTask.Exception.InnerException;
            }

            if (CachedAsyncState.EndMethodName is null)
            {
                throw ADP.MethodCalledTwice(endMethod);
            }

            if (CachedAsyncState.EndMethodName != endMethod)
            {
                TryDecrementPendingAsyncCount();
                throw ADP.MismatchedAsyncResult(CachedAsyncState.EndMethodName, endMethod);
            }

            if (_activeConnection?.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(_activeConnection))
            {
                // @TODO: Why do we have multiple checks for an "invalid" connection?
                // If the connection is not 'valid' then it was closed while we were executing
                TryDecrementPendingAsyncCount();
                throw ADP.ClosedConnectionError();
            }
        }

        private void TryDecrementPendingAsyncCount()
        {
            if (_cachedAsyncState is { PendingAsyncOperation: true } asyncState &&
                asyncState.TryClaimAsyncCountDecrement())
            {
                SqlConnection connection = asyncState.CachedAsyncConnection;
                if (connection is not null)
                {
                    if (asyncState.IsActiveConnectionValid(connection))
                    {
                        TryDecrementAsyncCount(connection);
                    }
                }
                else
                {
                    TryDecrementAsyncCount(_activeConnection);
                }
            }
        }

        private void WaitForAsyncResults(IAsyncResult asyncResult, bool isInternal)
        {
            Task completionTask = (Task)asyncResult;
            if (!asyncResult.IsCompleted)
            {
                try
                {
                    completionTask.GetAwaiter().GetResult();
                }
                catch (Exception catchableEx) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(catchableEx))
                {
                    // Preserve wait-only contract: callers inspect completionTask afterwards without allocating a kernel WaitHandle.
                }
            }

            if (_stateObj is not null)
            {
                _stateObj._networkPacketTaskSource = null;
            }

            // If this is an internal command we will decrement the count when the End method is
            // actually called by the user. If we are using Column Encryption and the previous task
            // failed, the async count should have already been fixed up. There is a generic issue
            // in how we handle the async count because:
            // 1) BeginExecute might or might not clean it up on failure.
            // 2) In EndExecute, we check the task state before waiting and throw if it's failed, whereas if we wait we will always adjust the count.
            if (!isInternal)
            {
                _cachedAsyncState?.MarkAsyncCountDecremented();
                _activeConnection.GetOpenTdsConnection().DecrementAsyncCount();
            }
        }

        private void WriteBeginExecuteEvent()
        {
            if (!SqlClientEventSource.Log.IsExecutionTraceEnabled())
            {
                return;
            }

            SqlClientEventSource.Log.TryBeginExecuteEvent(
                ObjectID,
                _activeConnection?.DataSource,
                _activeConnection?.Database,
                CommandText,
                _activeConnection?.ClientConnectionId);
        }
        #endregion
    }
}
