// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Data;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient
{
    internal sealed partial class SqlInternalTransaction
    {
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_innerConnection.IsLockedForBulkCopy)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            _innerConnection.ValidateConnectionForExecute(null);

            try
            {
                await _innerConnection.ExecuteTransactionAsync(
                    TransactionRequest.Commit,
                    name: null,
                    IsolationLevel.Unspecified,
                    internalTransaction: null,
                    isDelegateControlRequest: false,
                    cancellationToken).ConfigureAwait(false);
                ZombieParent();
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                CheckTransactionLevelAndZombie();
                throw;
            }
        }

        internal ValueTask DisposeAsync()
        {
            SqlClientEventSource.Log.TryPoolerTraceEvent("SqlInternalTransaction.DisposeAsync | RES | CPOOL | Object Id {0}, Disposing", ObjectID);
            if (_innerConnection != null)
            {
                _disposing = true;
                return RollbackAsync(CancellationToken.None);
            }

            return ValueTask.CompletedTask;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask RollbackAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SqlConnectionInternal innerConnection = _innerConnection;
            if (innerConnection == null)
            {
                return;
            }

            if (_disposing && IsBrokenOrClosed(innerConnection))
            {
                return;
            }

            if (innerConnection.IsLockedForBulkCopy)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            try
            {
                innerConnection.ValidateConnectionForExecute(null);
            }
            catch (Exception e) when (_disposing && ADP.IsCatchableExceptionType(e) && IsBrokenOrClosed(innerConnection))
            {
                return;
            }

            try
            {
                await innerConnection.ExecuteTransactionAsync(
                    TransactionRequest.IfRollback,
                    name: null,
                    IsolationLevel.Unspecified,
                    internalTransaction: null,
                    isDelegateControlRequest: false,
                    cancellationToken).ConfigureAwait(false);
                Zombie();
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                CheckTransactionLevelAndZombie();
                if (!_disposing)
                {
                    throw;
                }
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask RollbackAsync(string transactionName, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_innerConnection.IsLockedForBulkCopy)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            _innerConnection.ValidateConnectionForExecute(null);

            if (string.IsNullOrEmpty(transactionName))
            {
                throw SQL.NullEmptyTransactionName();
            }

            try
            {
                await _innerConnection.ExecuteTransactionAsync(
                    TransactionRequest.Rollback,
                    transactionName,
                    IsolationLevel.Unspecified,
                    internalTransaction: null,
                    isDelegateControlRequest: false,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                CheckTransactionLevelAndZombie();
                throw;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask SaveAsync(string savePointName, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _innerConnection.ValidateConnectionForExecute(null);

            if (string.IsNullOrEmpty(savePointName))
            {
                throw SQL.NullEmptyTransactionName();
            }

            try
            {
                await _innerConnection.ExecuteTransactionAsync(
                    TransactionRequest.Save,
                    savePointName,
                    IsolationLevel.Unspecified,
                    internalTransaction: null,
                    isDelegateControlRequest: false,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                CheckTransactionLevelAndZombie();
                throw;
            }
        }
    }
}

#endif
