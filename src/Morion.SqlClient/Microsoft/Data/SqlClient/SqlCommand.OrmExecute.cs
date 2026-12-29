// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        /// <summary>
        /// Executes an ORM-internal query using a 1-slot reusable internal <see cref="SqlDataReader"/>
        /// from <see cref="CachedContexts"/> and <see cref="TdsAsyncReadCompletion"/>.
        /// Callers must pass the returned reader to <see cref="ReturnOrmInternalReader(SqlConnection?, SqlDataReader?)"/> upon close.
        /// </summary>
        internal Task<SqlDataReader> ExecuteOrmReaderFastAsync(CommandBehavior commandBehavior, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SqlDataReader>(cancellationToken);
            }

            if (IsProviderRetriable || _batchRPCMode)
            {
                return ExecuteReaderAsync(commandBehavior, cancellationToken);
            }

            SqlConnection? activeConnection = _activeConnection;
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

            SqlConnectionInternal? internalConn = activeConnection.InnerConnection as SqlConnectionInternal;
            CachedContexts? contexts = internalConn?.CachedContexts;
            SqlDataReader? reader = contexts?.TakeInternalReader();
            if (reader is null)
            {
                reader = new SqlDataReader(this, commandBehavior) { _isInternalPooled = true };
            }
            else
            {
                reader.ResetForInternalReuse(this, commandBehavior);
            }

            _pendingCancel = false;
            CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(s_cancelIgnoreFailure, state: this)
                : default;

            Task? writeTask;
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
                    nameof(BeginExecuteReader),
                    reusedReader: reader);
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                ReliablePutStateObject();
                ReturnOrmInternalReader(activeConnection, reader, force: true);
                return Task.FromException<SqlDataReader>(e);
            }

            if (writeTask is not null && !writeTask.IsCompletedSuccessfully)
            {
                _asyncReadStagePending = true;
                return CompleteOrmReaderAfterWriteAsync(activeConnection, reader, writeTask, registration);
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
                    SqlDataReader completed = FinishOrmReaderAfterRead(activeConnection, ref asyncCountDecremented);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                    return Task.FromResult(completed);
                }

                return CompleteOrmReaderAfterReadAsync(activeConnection, reader, readVt, registration);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                ReturnOrmInternalReader(activeConnection, reader, force: true);
                return Task.FromException<SqlDataReader>(e);
            }
        }

        /// <summary>
        /// Attempts to start an ORM query without allocating an intermediate <see cref="Task{TResult}"/>
        /// for <see cref="SqlDataReader"/>. Returns <see langword="false"/> if the command must fall back
        /// to <see cref="ExecuteOrmReaderFastAsync"/> (retriable provider or batch RPC mode).
        /// </summary>
        internal bool TryStartOrmReaderFast(
            CommandBehavior commandBehavior,
            CancellationToken cancellationToken,
            out SqlDataReader? reader,
            out ValueTask<bool> readVt,
            out Task? writeTask,
            out CancellationTokenRegistration registration,
            out bool completedSync)
        {
            reader = null;
            readVt = default;
            writeTask = null;
            registration = default;
            completedSync = false;

            if (IsProviderRetriable || _batchRPCMode)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            SqlConnection? activeConnection = _activeConnection;
            if (activeConnection is null)
            {
                throw ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError());
            }

            // ValidateAsyncCommand must run before touching _pendingCancel or entering the
            // catch block that calls ReliablePutStateObject().
            ValidateAsyncCommand();

            SqlConnectionInternal? internalConn = activeConnection.InnerConnection as SqlConnectionInternal;
            CachedContexts? contexts = internalConn?.CachedContexts;
            reader = contexts?.TakeInternalReader();
            if (reader is null)
            {
                reader = new SqlDataReader(this, commandBehavior) { _isInternalPooled = true };
            }
            else
            {
                reader.ResetForInternalReuse(this, commandBehavior);
            }

            _pendingCancel = false;
            registration = cancellationToken.CanBeCanceled
                ? cancellationToken.UnsafeRegister(s_cancelIgnoreFailure, state: this)
                : default;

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
                    nameof(BeginExecuteReader),
                    reusedReader: reader);
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                ReliablePutStateObject();
                ReturnOrmInternalReader(activeConnection, reader, force: true);
                throw;
            }

            if (writeTask is not null)
            {
                if (!writeTask.IsCompletedSuccessfully)
                {
                    _asyncReadStagePending = true;
                    return true;
                }
                writeTask = null;
            }

            bool asyncCountDecremented = false;
            try
            {
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteReader), _activeConnection);
                _asyncReadStagePending = false;
                readVt = _stateObj.ReadSniValueTaskAsync();
                if (readVt.IsCompletedSuccessfully)
                {
                    readVt.GetAwaiter().GetResult();
                    reader = FinishOrmReaderAfterRead(activeConnection, ref asyncCountDecremented);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                    completedSync = true;
                }
                return true;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                AbortOrmReaderOnError(activeConnection, reader, registration, asyncCountDecremented);
                throw;
            }
        }

        internal SqlDataReader CompleteOrmReaderAfterReadCore(SqlConnection activeConnection, ref bool asyncCountDecremented)
        {
            return FinishOrmReaderAfterRead(activeConnection, ref asyncCountDecremented);
        }

        internal void FinishOrmReaderCleanup(SqlConnection activeConnection, CancellationTokenRegistration registration)
        {
            _asyncReadStagePending = false;
            registration.Dispose();
            activeConnection.RemoveWeakReference(this);
        }

        internal void AbortOrmReaderOnError(SqlConnection activeConnection, SqlDataReader reader, CancellationTokenRegistration registration, bool asyncCountDecremented = false)
        {
            if (!asyncCountDecremented)
            {
                TryDecrementAsyncCount(activeConnection);
            }
            _asyncReadStagePending = false;
            registration.Dispose();
            activeConnection.RemoveWeakReference(this);
            ReturnCachedAsyncState(activeConnection);
            ReliablePutStateObject();
            ReturnOrmInternalReader(activeConnection, reader, force: true);
        }

        internal Task<SqlDataReader> CompleteOrmReaderAfterWriteInternalAsync(
            SqlConnection activeConnection,
            SqlDataReader reader,
            Task writeTask,
            CancellationTokenRegistration registration) =>
            CompleteOrmReaderAfterWriteAsync(activeConnection, reader, writeTask, registration);

        private SqlDataReader FinishOrmReaderAfterRead(SqlConnection activeConnection, ref bool asyncCountDecremented)
        {
            ThrowIfReconnectionHasBeenCanceled();
            if (activeConnection.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(activeConnection))
            {
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw ADP.ClosedConnectionError();
            }

            TdsParserStateObject? stateObj = _stateObj;
            if (stateObj is null)
            {
                _cachedAsyncState?.ResetAsyncState();
                throw ADP.ClosedConnectionError();
            }

            lock (stateObj.SyncLock)
            {
                stateObj._networkPacketTaskSource = null;
                stateObj.ClearReadCompletion();
                activeConnection.GetOpenTdsConnection().DecrementAsyncCount();
                asyncCountDecremented = true;
                CheckThrowSNIException();
                SqlDataReader result = CompleteAsyncExecuteReader(isInternal: false, forDescribeParameterEncryption: false);
                ReturnCachedAsyncState(activeConnection);
                return result;
            }
        }

        private async Task<SqlDataReader> CompleteOrmReaderAfterWriteAsync(
            SqlConnection activeConnection,
            SqlDataReader reader,
            Task writeTask,
            CancellationTokenRegistration registration)
        {
            bool asyncCountNeedsDecrement = false;
            try
            {
                await writeTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                if (writeTask.IsFaulted)
                {
                    ExceptionDispatchInfo.Throw(writeTask.Exception!.InnerException!);
                }

                if (writeTask.IsCanceled)
                {
                    ThrowIfReconnectionHasBeenCanceled();
                    if (_stateObj is null)
                    {
                        throw new TaskCanceledException(writeTask);
                    }

                    lock (_stateObj.SyncLock)
                    {
                        _stateObj.ThrowExceptionAndWarning();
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

                bool decremented = false;
                try
                {
                    return FinishOrmReaderAfterRead(activeConnection, ref decremented);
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
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                ReturnOrmInternalReader(activeConnection, reader, force: true);
                throw;
            }
            finally
            {
                if (asyncCountNeedsDecrement)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                _asyncReadStagePending = false;
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
            }
        }

        private async Task<SqlDataReader> CompleteOrmReaderAfterReadAsync(
            SqlConnection activeConnection,
            SqlDataReader reader,
            ValueTask<bool> readVt,
            CancellationTokenRegistration registration)
        {
            bool asyncCountDecremented = false;
            try
            {
                await readVt.ConfigureAwait(false);
                return FinishOrmReaderAfterRead(activeConnection, ref asyncCountDecremented);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                ReturnOrmInternalReader(activeConnection, reader, force: true);
                throw;
            }
            finally
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                _asyncReadStagePending = false;
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
            }
        }

        internal static void ReturnOrmInternalReader(SqlConnection? connection, SqlDataReader? reader) =>
            ReturnOrmInternalReader(connection, reader, force: false);

        internal static void ReturnOrmInternalReader(SqlConnection? connection, SqlDataReader? reader, bool force)
        {
            if (reader is null || !reader._isInternalPooled || (!force && !reader.IsClosed))
            {
                return;
            }

            if (connection?.InnerConnection is SqlConnectionInternal internalConn)
            {
                reader.ResetForInternalReuse(command: null, CommandBehavior.Default);
                internalConn.CachedContexts.ReturnInternalReader(reader);
            }
        }
    }
}
