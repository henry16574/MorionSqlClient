// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.Connection
{
    internal partial class SqlConnectionInternal
    {
        /// <summary>
        /// Begins a local SQL transaction asynchronously using true async TDS I/O.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<SqlTransaction> BeginSqlTransactionAsync(
            IsolationLevel iso,
            string transactionName,
            bool shouldReconnect,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsLockedForBulkCopy)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            ValidateConnectionForExecute(null);

            if (HasLocalTransactionFromAPI)
            {
                throw ADP.ParallelTransactionsNotSupported(Connection);
            }

            if (iso == IsolationLevel.Unspecified)
            {
                iso = IsolationLevel.ReadCommitted;
            }

            SqlInternalTransaction existingInternalTx = AvailableInternalTransaction;
            SqlTransaction transaction = new(this, Connection, iso, existingInternalTx);
            SqlInternalTransaction internalTransaction = transaction.InternalTransaction;
            internalTransaction.RestoreBrokenConnection = shouldReconnect;
            try
            {
                await ExecuteTransactionAsync(
                    TransactionRequest.Begin,
                    transactionName,
                    iso,
                    internalTransaction,
                    isDelegateControlRequest: false,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (existingInternalTx is not null && ReferenceEquals(CurrentTransaction, existingInternalTx))
                {
                    existingInternalTx.DetachParentIfMatching(transaction);
                }
                throw;
            }
            finally
            {
                internalTransaction.RestoreBrokenConnection = false;
            }
            return transaction;
        }

        /// <summary>
        /// Validates connection state and dispatches a TDS transaction manager request asynchronously.
        /// </summary>
        internal ValueTask ExecuteTransactionAsync(
            TransactionRequest transactionRequest,
            string name,
            IsolationLevel iso,
            SqlInternalTransaction internalTransaction,
            bool isDelegateControlRequest,
            CancellationToken cancellationToken)
        {
            if (IsConnectionDoomed)
            {
                if (transactionRequest is TransactionRequest.Rollback or TransactionRequest.IfRollback)
                {
                    return ValueTask.CompletedTask;
                }

                return ValueTask.FromException(SQL.ConnectionDoomed());
            }

            if (IsLockedForBulkCopy)
            {
                return ValueTask.FromException(SQL.ConnectionLockedForBcpEvent());
            }

            return ExecuteTransactionInternalAsync(
                transactionRequest,
                name ?? string.Empty,
                iso,
                internalTransaction,
                isDelegateControlRequest,
                cancellationToken);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask ExecuteTransactionInternalAsync(
            TransactionRequest transactionRequest,
            string transactionName,
            IsolationLevel iso,
            SqlInternalTransaction internalTransaction,
            bool isDelegateControlRequest,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TdsEnums.TransactionManagerIsolationLevel isoLevel = iso switch
            {
                IsolationLevel.Unspecified => TdsEnums.TransactionManagerIsolationLevel.Unspecified,
                IsolationLevel.ReadCommitted => TdsEnums.TransactionManagerIsolationLevel.ReadCommitted,
                IsolationLevel.ReadUncommitted => TdsEnums.TransactionManagerIsolationLevel.ReadUncommitted,
                IsolationLevel.RepeatableRead => TdsEnums.TransactionManagerIsolationLevel.RepeatableRead,
                IsolationLevel.Serializable => TdsEnums.TransactionManagerIsolationLevel.Serializable,
                IsolationLevel.Snapshot => TdsEnums.TransactionManagerIsolationLevel.Snapshot,
                IsolationLevel.Chaos => throw SQL.NotSupportedIsolationLevel(iso),
                _ => throw ADP.InvalidIsolationLevel(iso),
            };

            TdsEnums.TransactionManagerRequestType requestType = transactionRequest switch
            {
                TransactionRequest.Begin => TdsEnums.TransactionManagerRequestType.Begin,
                TransactionRequest.Promote => TdsEnums.TransactionManagerRequestType.Promote,
                TransactionRequest.Commit => TdsEnums.TransactionManagerRequestType.Commit,
                TransactionRequest.IfRollback => TdsEnums.TransactionManagerRequestType.Rollback,
                TransactionRequest.Rollback => TdsEnums.TransactionManagerRequestType.Rollback,
                TransactionRequest.Save => TdsEnums.TransactionManagerRequestType.Save,
                _ => TdsEnums.TransactionManagerRequestType.Begin,
            };

            if (internalTransaction != null && internalTransaction.RestoreBrokenConnection && ConnectionOptions.ConnectRetryCount > 0)
            {
                bool lockReleased = false;
                Task reconnectTask;
                _parserLock.Wait(canReleaseFromAnyThread: false);
                ThreadHasParserLockForClose = true;
                try
                {
                    reconnectTask = internalTransaction.Parent.Connection.ValidateAndReconnect(
                        () =>
                        {
                            ThreadHasParserLockForClose = false;
                            _parserLock.Release();
                            lockReleased = true;
                        },
                        ADP.InfiniteConnectionTimeout);
                }
                finally
                {
                    if (!lockReleased)
                    {
                        ThreadHasParserLockForClose = false;
                        _parserLock.Release();
                    }
                }

                if (reconnectTask != null)
                {
                    await reconnectTask.ConfigureAwait(false);
                    internalTransaction.ConnectionHasBeenRestored = true;
                    return;
                }
            }

            TdsParser parser = _parser;
            if (parser == null || parser.State == TdsParserState.Closed || parser.State == TdsParserState.Broken)
            {
                throw ADP.ClosedConnectionError();
            }

            TdsParserStateObject stateObj = parser._physicalStateObj;
            bool mustPutSession = false;

            try
            {
                if (internalTransaction != null && internalTransaction.IsDelegated)
                {
                    if (internalTransaction.OpenResultsCount != 0)
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "<sc.SqlInternalConnectionTds.ExecuteTransactionInternalAsync|DATA|CATCH> {0}, Connection is marked to be doomed when closed. Transaction ended with OpenResultsCount {1} > 0, MARSOn {2}",
                            ObjectID,
                            internalTransaction.OpenResultsCount,
                            parser.MARSOn);
                        throw SQL.CannotCompleteDelegatedTransactionWithOpenResults(this, parser.MARSOn);
                    }

                    if (parser.MARSOn)
                    {
                        stateObj = parser.GetSession(this);
                        mustPutSession = true;
                    }
                }

                ValueTask requestVt = parser.TdsExecuteTransactionManagerRequestAsync(
                    requestType,
                    transactionName,
                    isoLevel,
                    ConnectionOptions.ConnectTimeout,
                    internalTransaction,
                    stateObj,
                    isDelegateControlRequest,
                    cancellationToken);

                if (!requestVt.IsCompletedSuccessfully)
                {
                    await requestVt.ConfigureAwait(false);
                }
                else
                {
                    requestVt.GetAwaiter().GetResult();
                }

                if (requestType == TdsEnums.TransactionManagerRequestType.Begin &&
                    isoLevel != TdsEnums.TransactionManagerIsolationLevel.Unspecified &&
                    isoLevel != TdsEnums.TransactionManagerIsolationLevel.ReadCommitted &&
                    !ADP.IsAzureSynapseDedicatedPoolEndpoint(ConnectionOptions.DataSource))
                {
                    _isolationLevelDirty = true;
                }
            }
            finally
            {
                if (mustPutSession)
                {
                    parser.PutSession(stateObj);
                }
            }
        }
    }
}

#endif
