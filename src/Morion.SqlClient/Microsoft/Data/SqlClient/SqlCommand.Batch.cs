// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    // @TODO: There's a good question here - should this be a separate type of SqlCommand?
    public sealed partial class SqlCommand
    {
        #region Internal Methods

        internal void AddBatchCommands(List<SqlBatchCommand> commands)
        {
            Debug.Assert(_batchRPCMode, "Command is not in batch RPC Mode");
            Debug.Assert(_RPCList is not null);

            if (commands.Count == 0)
            {
                CommandText = string.Empty;
                return;
            }

            for (int i = 0; i < commands.Count; i++)
            {
                SqlBatchCommand candidate = commands[i];
                if (candidate is null || string.IsNullOrEmpty(candidate.CommandText))
                {
                    ClearBatchCommand();
                    CommandText = string.Empty;
                    return;
                }
            }

            Microsoft.Data.SqlClient.Connection.SqlConnectionInternal sqlConn = _activeConnection?.InnerConnection as Microsoft.Data.SqlClient.Connection.SqlConnectionInternal;
            Microsoft.Data.SqlClient.Connection.CachedContexts cachedContexts = sqlConn?.CachedContexts;

            GetStateObject();
            try
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    SqlBatchCommand batchCommand = commands[i];
                    _SqlRPC rpc = cachedContexts is not null ? cachedContexts.RentSqlRpc() : new _SqlRPC();
                    rpc.batchCommand = batchCommand;
                    string commandText = batchCommand.CommandText;
                    CommandType cmdType = batchCommand.CommandType;

                    CommandText = commandText;
                    CommandType = cmdType;

                    SqlParameterCollection parameters = batchCommand.HasParameters ? batchCommand.Parameters : null;
                    if (cmdType is CommandType.StoredProcedure)
                    {
                        BuildRPC(inSchema: false, parameters, ref rpc);
                    }
                    else
                    {
                        // All batch sql statements must be executed inside sp_executesql, including those
                        // without parameters
                        BuildExecuteSql(batchCommand.CommandBehavior, parameters, ref rpc);
                    }

                    _RPCList.Add(rpc);
                }
            }
            finally
            {
                ReliablePutStateObject();
            }
        }

        internal void AddBatchCommand(SqlBatchCommand batchCommand)
        {
            Debug.Assert(_batchRPCMode, "Command is not in batch RPC Mode");
            Debug.Assert(_RPCList is not null);

            if (batchCommand is null || string.IsNullOrEmpty(batchCommand.CommandText))
            {
                ClearBatchCommand();
                CommandText = string.Empty;
                return;
            }

            Microsoft.Data.SqlClient.Connection.SqlConnectionInternal sqlConn = _activeConnection?.InnerConnection as Microsoft.Data.SqlClient.Connection.SqlConnectionInternal;
            _SqlRPC rpc = sqlConn is not null ? sqlConn.CachedContexts.RentSqlRpc() : new _SqlRPC();
            rpc.batchCommand = batchCommand;
            string commandText = batchCommand.CommandText;
            CommandType cmdType = batchCommand.CommandType;

            CommandText = commandText;
            CommandType = cmdType;

            // @TODO: Hmm, maybe we could have get/put become a IDisposable thing
            GetStateObject();
            try
            {
                SqlParameterCollection parameters = batchCommand.HasParameters ? batchCommand.Parameters : null;
                if (cmdType is CommandType.StoredProcedure)
                {
                    BuildRPC(inSchema: false, parameters, ref rpc);
                }
                else
                {
                    // All batch sql statements must be executed inside sp_executesql, including those
                    // without parameters
                    BuildExecuteSql(batchCommand.CommandBehavior, parameters, ref rpc);
                }

                _RPCList.Add(rpc);
            }
            finally
            {
                ReliablePutStateObject();
            }
        }

        // Errors can arrive after the final DONEPROC, when the index is past the last command.
        internal SqlBatchCommand GetBatchCommand(int index) =>
            _RPCList is not null && index >= 0 && index < _RPCList.Count
                ? _RPCList[index].batchCommand
                : null;

        // @TODO: This should be a property.
        internal SqlBatchCommand GetCurrentBatchCommand()
        {
            return _batchRPCMode
                ? GetBatchCommand(_currentlyExecutingBatch)
                : _rpcArrayOf1?[0].batchCommand;
        }

        // @TODO: 1) This should be a property
        // @TODO: 2) This could be a `int?`
        internal int GetCurrentBatchIndex() =>
            _batchRPCMode ? _currentlyExecutingBatch : -1;

        // @TODO: Indicate this is for batch RPC usage
        internal SqlException GetErrors(int commandIndex)
        {
            SqlException result = null;

            _SqlRPC rpc = _RPCList[commandIndex];
            int length = rpc.errorsIndexEnd - rpc.errorsIndexStart;
            if (length > 0)
            {
                SqlErrorCollection errors = new SqlErrorCollection();
                for (int i = rpc.errorsIndexStart; i < rpc.errorsIndexEnd; i++)
                {
                    errors.Add(rpc.errors[i]);
                }
                for (int i = rpc.warningsIndexStart; i < rpc.warningsIndexEnd; i++)
                {
                    errors.Add(rpc.warnings[i]);
                }

                result = SqlException.CreateException(
                    errors,
                    _activeConnection.ServerVersion,
                    _activeConnection.ClientConnectionId,
                    innerException: null,
                    batchCommand: null);
            }

            return result;
        }

        // @TODO: Should be renamed to indicate only applies to batch RPC mode
        internal int? GetRecordsAffected(int commandIndex)
        {
            Debug.Assert(_batchRPCMode, "Command is not in batch RPC mode");
            Debug.Assert(_RPCList is not null, "Batch commands have been cleared");
            return _RPCList[commandIndex].recordsAffected;
        }

        // @TODO: Rename to match naming conventions
        internal void SetBatchRPCMode(bool value, int commandCount = 1)
        {
            _batchRPCMode = value;
            ClearBatchCommand();
            CommandText = string.Empty;
            if (_batchRPCMode)
            {
                if (_RPCList is null)
                {
                    // @TODO: Could this be done with an array?
                    _RPCList = new List<_SqlRPC>(commandCount);
                }
                else if (_RPCList.Capacity < commandCount)
                {
                    _RPCList.Capacity = commandCount;
                }
            }
        }

        internal void ValidateBatchCommandBeforeSetup(string method)
        {
            ValidateAsyncCommand();

            if (_activeConnection is null)
            {
                throw ADP.ConnectionRequired(method);
            }

            if (_activeConnection.InnerConnection is Connection.SqlConnectionInternal tdsConnection)
            {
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

            _activeConnection.ValidateConnectionForExecute(method, this);

            if (_transaction is not null && _transaction.Connection is null)
            {
                _transaction = null;
            }

            if (_activeConnection.HasLocalTransactionFromAPI && _transaction is null)
            {
                throw ADP.TransactionRequired(method);
            }

            if (_transaction is not null && _activeConnection != _transaction.Connection)
            {
                throw ADP.TransactionConnectionMismatch();
            }
        }

        internal void ResetForBatchPoolReturn(SqlConnection connection)
        {
            ClearBatchCommand();
            if (_parameters is { Count: > 0 })
            {
                _parameters.Clear();
            }
            ReturnCachedAsyncState(connection);
            SetBatchRPCMode(false);
            _commandText = string.Empty;
            _commandType = 0;
            ResetCommandTimeoutForPool();
            _cachedMetaData = null;
            _cachedParamList = null;
            _cachedParamListCollection = null;
            _cachedParamListStructureVersion = 0;
            _cachedParamListMetaVersions = null;
            _cachedParamListVectorShapes = null;
            _cachedParamListCommandType = 0;
            _cachedParamListIncludeReturnValue = false;
            _rowsAffected = -1;
            _pendingCancel = false;
            _asyncReadStagePending = false;
            _reconnectionCompletionSource = null;
            _reconnectionGate = null;
            _retryLogicProvider = null;
            _statementCompletedEventHandler = null;
            _updatedRowSource = UpdateRowSource.Both;
            _designTimeInvisible = false;
            EnableOptimizedParameterBinding = false;
            _transaction = null;
            _activeConnection = null;
        }

        // @TODO: Rename to match naming conventions
        internal void SetBatchRPCModeReadyToExecute()
        {
            Debug.Assert(_batchRPCMode, "Command is not in batch RPC Mode");
            Debug.Assert(_RPCList is not null, "No batch commands specified");

            _currentlyExecutingBatch = 0;
        }

        #endregion

        #region Private Methods

        internal bool CanSafelyPoolAfterBatchDispose()
        {
            if (_stateObj is not null || _asyncReadStagePending)
            {
                return false;
            }
            if (_reconnectionCompletionSource is not null && !_reconnectionCompletionSource.Task.IsCompleted)
            {
                return false;
            }
            if (_reconnectionGate is not null && !_reconnectionGate.Completion.Task.IsCompleted)
            {
                return false;
            }
            if (_cachedAsyncState is not null && _cachedAsyncState.PendingAsyncOperation)
            {
                return false;
            }
            if (_activeConnection?.InnerConnection is Connection.SqlConnectionInternal conn &&
                conn.FindLiveReader(this) is not null)
            {
                return false;
            }
            return true;
        }

        internal void ClearBatchCommand()
        {
            if (_RPCList is not null && _RPCList.Count > 0)
            {
                Microsoft.Data.SqlClient.Connection.SqlConnectionInternal sqlConn = _activeConnection?.InnerConnection as Microsoft.Data.SqlClient.Connection.SqlConnectionInternal;
                if (sqlConn is not null)
                {
                    Microsoft.Data.SqlClient.Connection.CachedContexts ctx = sqlConn.CachedContexts;
                    for (int i = 0; i < _RPCList.Count; i++)
                    {
                        ctx.ReturnSqlRpc(_RPCList[i]);
                    }
                }
                _RPCList.Clear();
            }
            _currentlyExecutingBatch = 0;
        }

        #endregion
    }
}
