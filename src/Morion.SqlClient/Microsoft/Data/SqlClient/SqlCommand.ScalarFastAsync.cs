// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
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
        private static readonly Task<object> s_nullObjectTask = Task.FromResult<object>(null);

        /// <summary>
        /// Non-<c>async</c> fused fast entry for <c>ExecuteScalarAsync</c> that borrows a 1-slot
        /// reusable internal <see cref="SqlDataReader"/> and avoids async state machine allocation
        /// whenever the read and result drain complete synchronously.
        /// </summary>
        private Task<object> ExecuteScalarFastAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<object>(cancellationToken);
            }

            SqlConnection activeConnection = _activeConnection;
            if (activeConnection is null)
            {
                return Task.FromException<object>(ADP.ExceptionWithStackTrace(ADP.ClosedConnectionError()));
            }

            // ValidateAsyncCommand must run outside try/catch so a concurrent call throwing
            // PendingBeginXXXExists does not overwrite _pendingCancel or put the active _stateObj back.
            try
            {
                ValidateAsyncCommand();
            }
            catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
            {
                return Task.FromException<object>(e);
            }

            SqlConnectionInternal internalConn = activeConnection.InnerConnection as SqlConnectionInternal;
            CachedContexts contexts = internalConn?.CachedContexts;
            SqlDataReader reader = contexts?.TakeInternalReader();
            if (reader is null)
            {
                reader = new SqlDataReader(this, CommandBehavior.Default) { _isInternalPooled = true };
            }
            else
            {
                reader.ResetForInternalReuse(this, CommandBehavior.Default);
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
                    CommandBehavior.Default,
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
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                ReliablePutStateObject();
                ReturnScalarInternalReader(contexts, reader);
                return Task.FromException<object>(e);
            }

            SqlStatistics.StopTimer(statistics);

            if (writeTask is not null && !writeTask.IsCompletedSuccessfully)
            {
                _asyncReadStagePending = true;
                return CompleteScalarAfterWriteAsync(activeConnection, contexts, reader, writeTask, registration, cancellationToken);
            }

            bool asyncCountDecremented = false;
            try
            {
                CachedAsyncState.SetActiveConnectionAndResult(null, nameof(EndExecuteReader), _activeConnection);
                _asyncReadStagePending = false;
                ValueTask<bool> readVt = _stateObj.ReadSniValueTaskAsync();
                if (!readVt.IsCompletedSuccessfully)
                {
                    return cancellationToken.CanBeCanceled
                        ? CompleteScalarAfterReadAsync(activeConnection, contexts, reader, readVt, registration, cancellationToken)
                        : CompleteScalarAfterReadNoCancelAsync(activeConnection, contexts, reader, readVt);
                }

                readVt.GetAwaiter().GetResult();
                reader = FinishScalarReaderAfterRead(activeConnection, ref asyncCountDecremented);
                return TryDrainScalarSync(activeConnection, contexts, reader, registration, cancellationToken);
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
                ReturnScalarInternalReader(contexts, reader);
                return Task.FromException<object>(e);
            }
        }

        private SqlDataReader FinishScalarReaderAfterRead(SqlConnection activeConnection, ref bool asyncCountDecremented)
        {
            ThrowIfReconnectionHasBeenCanceled();
            if (_activeConnection?.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(_activeConnection))
            {
                _cachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw ADP.ClosedConnectionError();
            }

            TdsParserStateObject stateObj = _stateObj;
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

        private Task<object> TryDrainScalarSync(
            SqlConnection activeConnection,
            CachedContexts contexts,
            SqlDataReader reader,
            CancellationTokenRegistration registration,
            CancellationToken cancellationToken)
        {
            try
            {
                Task<bool> firstReadTask = reader.ReadAsync(cancellationToken);
                if (!firstReadTask.IsCompletedSuccessfully)
                {
                    return CompleteScalarAfterFirstReadAsync(activeConnection, contexts, reader, firstReadTask, registration, cancellationToken);
                }

                object result = (firstReadTask.Result && reader.FieldCount > 0) ? reader.GetValue(0) : null;

                // Drain remaining results synchronously when already buffered (GH #3736).
                Task<bool> nextTask = reader.NextResultAsync(cancellationToken);
                while (nextTask.IsCompletedSuccessfully)
                {
                    if (!nextTask.Result)
                    {
                        reader.Close();
                        ReturnScalarInternalReader(contexts, reader);
                        WriteEndExecuteEvent(success: true, sqlExceptionNumber: null, isSynchronous: false);
                        registration.Dispose();
                        activeConnection.RemoveWeakReference(this);
                        return result is null ? s_nullObjectTask : Task.FromResult(result);
                    }

                    nextTask = reader.NextResultAsync(cancellationToken);
                }

                return CompleteScalarAfterNextResultAsync(activeConnection, contexts, reader, result, nextTask, registration, cancellationToken);
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                try { reader.Close(); } catch (Exception closeEx) when (ADP.IsCatchableExceptionType(closeEx)) { }
                WriteEndExecuteEvent(success: false, (e as SqlException)?.Number, isSynchronous: false);
                registration.Dispose();
                activeConnection.RemoveWeakReference(this);
                return Task.FromException<object>(e);
            }
        }

        private async Task<object> CompleteScalarAfterWriteAsync(
            SqlConnection activeConnection,
            CachedContexts contexts,
            SqlDataReader reader,
            Task writeTask,
            CancellationTokenRegistration registration,
            CancellationToken cancellationToken)
        {
            bool canPoolReader = false;
            bool success = false;
            int? sqlExceptionNumber = null;
            bool readerStarted = false;
            bool asyncCountNeedsDecrement = false;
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
                    reader = FinishScalarReaderAfterRead(activeConnection, ref decremented);
                }
                finally
                {
                    if (decremented)
                    {
                        asyncCountNeedsDecrement = false;
                    }
                }
                readerStarted = true;
                object result = null;
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0)
                {
                    result = reader.GetValue(0);
                }

                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                }

                canPoolReader = true;
                success = true;
                return result;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                if (asyncCountNeedsDecrement)
                {
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountNeedsDecrement = false;
                }
                if (!readerStarted)
                {
                    _asyncReadStagePending = false;
                    _cachedAsyncState?.ResetAsyncState();
                    ReliablePutStateObject();
                }
                throw;
            }
            finally
            {
                if (asyncCountNeedsDecrement)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                try
                {
                    if (readerStarted)
                    {
                        reader.Close();
                    }
                    if (canPoolReader)
                    {
                        ReturnScalarInternalReader(contexts, reader);
                    }
                }
                catch (Exception closeEx) when (ADP.IsCatchableExceptionType(closeEx) && !success)
                {
                }
                finally
                {
                    _asyncReadStagePending = false;
                    WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                }
            }
        }

        private async Task<object> CompleteScalarAfterReadAsync(
            SqlConnection activeConnection,
            CachedContexts contexts,
            SqlDataReader reader,
            ValueTask<bool> readVt,
            CancellationTokenRegistration registration,
            CancellationToken cancellationToken)
        {
            bool canPoolReader = false;
            bool success = false;
            int? sqlExceptionNumber = null;
            bool readerStarted = false;
            bool asyncCountDecremented = false;
            try
            {
                await readVt.ConfigureAwait(false);
                reader = FinishScalarReaderAfterRead(activeConnection, ref asyncCountDecremented);
                readerStarted = true;
                object result = null;
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0)
                {
                    result = reader.GetValue(0);
                }

                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                }

                canPoolReader = true;
                success = true;
                return result;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountDecremented = true;
                }
                if (!readerStarted)
                {
                    _cachedAsyncState?.ResetAsyncState();
                    ReliablePutStateObject();
                }
                throw;
            }
            finally
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                try
                {
                    if (readerStarted)
                    {
                        reader.Close();
                    }
                    if (canPoolReader)
                    {
                        ReturnScalarInternalReader(contexts, reader);
                    }
                }
                catch (Exception closeEx) when (ADP.IsCatchableExceptionType(closeEx) && !success)
                {
                }
                finally
                {
                    WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                }
            }
        }

        private async Task<object> CompleteScalarAfterReadNoCancelAsync(
            SqlConnection activeConnection,
            CachedContexts contexts,
            SqlDataReader reader,
            ValueTask<bool> readVt)
        {
            bool canPoolReader = false;
            bool success = false;
            int? sqlExceptionNumber = null;
            bool readerStarted = false;
            bool asyncCountDecremented = false;
            try
            {
                await readVt.ConfigureAwait(false);
                reader = FinishScalarReaderAfterRead(activeConnection, ref asyncCountDecremented);
                readerStarted = true;
                object result = null;
                if (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false) && reader.FieldCount > 0)
                {
                    result = reader.GetValue(0);
                }

                while (await reader.NextResultAsync(CancellationToken.None).ConfigureAwait(false))
                {
                }

                canPoolReader = true;
                success = true;
                return result;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                    asyncCountDecremented = true;
                }
                if (!readerStarted)
                {
                    ReturnCachedAsyncState(activeConnection);
                    ReliablePutStateObject();
                }
                throw;
            }
            finally
            {
                if (!asyncCountDecremented)
                {
                    TryDecrementAsyncCount(activeConnection);
                }
                try
                {
                    if (readerStarted)
                    {
                        reader.Close();
                    }
                    if (canPoolReader)
                    {
                        ReturnScalarInternalReader(contexts, reader);
                    }
                }
                catch (Exception closeEx) when (ADP.IsCatchableExceptionType(closeEx) && !success)
                {
                }
                finally
                {
                    WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
                    activeConnection.RemoveWeakReference(this);
                }
            }
        }

        private async Task<object> CompleteScalarAfterFirstReadAsync(
            SqlConnection activeConnection,
            CachedContexts contexts,
            SqlDataReader reader,
            Task<bool> firstReadTask,
            CancellationTokenRegistration registration,
            CancellationToken cancellationToken)
        {
            bool canPoolReader = false;
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                object result = (await firstReadTask.ConfigureAwait(false) && reader.FieldCount > 0) ? reader.GetValue(0) : null;
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                }
                canPoolReader = true;
                success = true;
                return result;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                throw;
            }
            finally
            {
                try
                {
                    reader.Close();
                    if (canPoolReader)
                    {
                        ReturnScalarInternalReader(contexts, reader);
                    }
                }
                catch (Exception closeEx) when (ADP.IsCatchableExceptionType(closeEx) && !success)
                {
                }
                finally
                {
                    WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                }
            }
        }

        private async Task<object> CompleteScalarAfterNextResultAsync(
            SqlConnection activeConnection,
            CachedContexts contexts,
            SqlDataReader reader,
            object result,
            Task<bool> pendingNextResultTask,
            CancellationTokenRegistration registration,
            CancellationToken cancellationToken)
        {
            bool canPoolReader = false;
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                if (await pendingNextResultTask.ConfigureAwait(false))
                {
                    while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                    {
                    }
                }
                canPoolReader = true;
                success = true;
                return result;
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                sqlExceptionNumber = (e as SqlException)?.Number;
                throw;
            }
            finally
            {
                try
                {
                    reader.Close();
                    if (canPoolReader)
                    {
                        ReturnScalarInternalReader(contexts, reader);
                    }
                }
                catch (Exception closeEx) when (ADP.IsCatchableExceptionType(closeEx) && !success)
                {
                }
                finally
                {
                    WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
                    registration.Dispose();
                    activeConnection.RemoveWeakReference(this);
                }
            }
        }

        private static void ReturnScalarInternalReader(CachedContexts contexts, SqlDataReader reader)
        {
            if (contexts is not null && reader._isInternalPooled && reader.IsClosed)
            {
                reader.ResetForInternalReuse(command: null, CommandBehavior.Default);
                contexts.ReturnInternalReader(reader);
            }
        }
    }
}
