// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlTransaction
    {
        /// <summary>
        /// Commits the database transaction asynchronously without blocking a ThreadPool thread.
        /// </summary>
        public override Task CommitAsync(CancellationToken cancellationToken = default)
        {
            SqlStatistics statistics = null;
            try
            {
                ZombieCheck();
                cancellationToken.ThrowIfCancellationRequested();

                statistics = SqlStatistics.StartTimer(Statistics);
                _isFromApi = true;

                ValueTask commitTask = InternalTransaction.CommitAsync(cancellationToken);
                if (commitTask.IsCompletedSuccessfully)
                {
                    commitTask.GetAwaiter().GetResult();
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                    return Task.CompletedTask;
                }

                return FinishCommitAsync(commitTask, statistics);
            }
            catch (System.OperationCanceledException oce)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                return FromCanceledOrException(oce, cancellationToken);
            }
            catch (SqlException ex)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                if (ex.InnerException is Win32Exception innerException && innerException.NativeErrorCode == TdsEnums.SNI_WAIT_TIMEOUT)
                {
                    _connection.Abort(ex);
                }
                return Task.FromException(ex);
            }
            catch (System.Exception ex)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                return Task.FromException(ex);
            }
        }

        private static Task FromCanceledOrException(System.OperationCanceledException oce, CancellationToken fallbackToken)
        {
            CancellationToken canceledToken = oce.CancellationToken.IsCancellationRequested
                ? oce.CancellationToken
                : fallbackToken;
            return canceledToken.IsCancellationRequested
                ? Task.FromCanceled(canceledToken)
                : Task.FromException(oce);
        }

        private async Task FinishCommitAsync(ValueTask commitTask, SqlStatistics statistics)
        {
            try
            {
                await commitTask.ConfigureAwait(false);
            }
            catch (SqlException ex)
            {
                // GH #130: abort connection on timeout during transaction completion so it cannot return to pool.
                if (ex.InnerException is Win32Exception innerException && innerException.NativeErrorCode == TdsEnums.SNI_WAIT_TIMEOUT)
                {
                    _connection.Abort(ex);
                }
                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
            }
        }

        /// <summary>
        /// Disposes the transaction asynchronously, issuing an async rollback if it is still active.
        /// </summary>
        public override ValueTask DisposeAsync()
        {
            if (IsZombied || IsPartialZombie)
            {
                return ValueTask.CompletedTask;
            }

            return InternalTransaction.DisposeAsync();
        }

        /// <summary>
        /// Rolls back the transaction asynchronously without blocking a ThreadPool thread.
        /// </summary>
        public override Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            if (IsPartialZombie)
            {
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlTransaction.RollbackAsync | ADV | Object Id {0}, partial zombie no rollback required",
                    ObjectId);
                InternalTransaction = null;
                return cancellationToken.IsCancellationRequested
                    ? Task.FromCanceled(cancellationToken)
                    : Task.CompletedTask;
            }

            try
            {
                ZombieCheck();
            }
            catch (System.Exception ex) when (ADP.IsCatchableExceptionType(ex))
            {
                return Task.FromException(ex);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            return RollbackCoreAsync(cancellationToken);
        }

        private Task RollbackCoreAsync(CancellationToken cancellationToken)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                _isFromApi = true;

                ValueTask rollbackTask = InternalTransaction.RollbackAsync(cancellationToken);
                if (rollbackTask.IsCompletedSuccessfully)
                {
                    rollbackTask.GetAwaiter().GetResult();
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                    return Task.CompletedTask;
                }

                return FinishRollbackAsync(rollbackTask, statistics);
            }
            catch (System.OperationCanceledException oce)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                return FromCanceledOrException(oce, cancellationToken);
            }
            catch (System.Exception ex)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                return Task.FromException(ex);
            }
        }

        private async Task FinishRollbackAsync(ValueTask rollbackTask, SqlStatistics statistics)
        {
            try
            {
                await rollbackTask.ConfigureAwait(false);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
            }
        }

        /// <summary>
        /// Rolls back the transaction to a savepoint or named transaction asynchronously.
        /// </summary>
        public override Task RollbackAsync(string savepointName, CancellationToken cancellationToken = default)
        {
            SqlStatistics statistics = null;
            try
            {
                ZombieCheck();
                cancellationToken.ThrowIfCancellationRequested();

                statistics = SqlStatistics.StartTimer(Statistics);
                _isFromApi = true;

                ValueTask rollbackTask = InternalTransaction.RollbackAsync(savepointName, cancellationToken);
                if (rollbackTask.IsCompletedSuccessfully)
                {
                    rollbackTask.GetAwaiter().GetResult();
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                    return Task.CompletedTask;
                }

                return FinishRollbackAsync(rollbackTask, statistics);
            }
            catch (System.OperationCanceledException oce)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                return FromCanceledOrException(oce, cancellationToken);
            }
            catch (System.Exception ex)
            {
                SqlStatistics.StopTimer(statistics);
                _isFromApi = false;
                return Task.FromException(ex);
            }
        }

        /// <summary>
        /// Creates a savepoint in the transaction asynchronously.
        /// </summary>
        public override Task SaveAsync(string savepointName, CancellationToken cancellationToken = default)
        {
            SqlStatistics statistics = null;
            try
            {
                ZombieCheck();
                cancellationToken.ThrowIfCancellationRequested();

                statistics = SqlStatistics.StartTimer(Statistics);

                ValueTask saveTask = InternalTransaction.SaveAsync(savepointName, cancellationToken);
                if (saveTask.IsCompletedSuccessfully)
                {
                    saveTask.GetAwaiter().GetResult();
                    SqlStatistics.StopTimer(statistics);
                    return Task.CompletedTask;
                }

                return FinishSaveAsync(saveTask, statistics);
            }
            catch (System.OperationCanceledException oce)
            {
                SqlStatistics.StopTimer(statistics);
                return FromCanceledOrException(oce, cancellationToken);
            }
            catch (System.Exception ex)
            {
                SqlStatistics.StopTimer(statistics);
                return Task.FromException(ex);
            }
        }

        private async Task FinishSaveAsync(ValueTask saveTask, SqlStatistics statistics)
        {
            try
            {
                await saveTask.ConfigureAwait(false);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }
    }
}

#endif
