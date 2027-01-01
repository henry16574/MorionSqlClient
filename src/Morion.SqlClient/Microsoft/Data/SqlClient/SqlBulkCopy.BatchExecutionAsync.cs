// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlBulkCopy
    {

        // Rest of the WriteToServerInternalAsync method.
        // It carries on the source from its caller WriteToServerInternal.
        // source is null in case of Sync bcp. But valid in case of Async bcp.
        // It calls the WriteToServerInternalRestContinuedAsync as a continuation of the initial query task.
        private async Task WriteToServerInternalRestAsync(CancellationToken cts)
        {
            Debug.Assert(_hasMoreRowToCopy, "first time it is true, otherwise this method would not have been called.");
            _hasMoreRowToCopy = true;
            BulkCopySimpleResultSet internalResults;
            SqlConnectionInternal internalConnection = _connection.GetOpenTdsConnection();

            _parser = _connection.Parser;
            _parser._asyncWrite = _isAsyncBulkCopy; // Very important!

            Task reconnectTask;
            try
            {
                reconnectTask = _connection.ValidateAndReconnect(
                    () =>
                    {
                        _parserLock?.Release();
                        _parserLock = null;
                    }, BulkCopyTimeout);
            }
            catch (SqlException ex)
            {
                throw SQL.BulkLoadInvalidDestinationTable(_destinationTableName, ex);
            }

            if (reconnectTask != null)
            {
                if (_isAsyncBulkCopy)
                {
                    // @TODO: A failure to reconnect to the server throws an exception indicating
                    //        that the destination table is invalid. Replace this message with a
                    //        more meaningful one.
                    try
                    {
                        if (BulkCopyTimeout > 0)
                        {
                            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts);
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(BulkCopyTimeout));
                            await reconnectTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await reconnectTask.WaitAsync(cts).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (!cts.IsCancellationRequested)
                        {
                            throw SQL.BulkLoadInvalidDestinationTable(_destinationTableName, SQL.CR_ReconnectTimeout());
                        }

                        throw;
                    }
                    catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                    {
                        throw SQL.BulkLoadInvalidDestinationTable(_destinationTableName, ex);
                    }

                    _parserLock?.Release();
                    _parserLock = null;
                }
                else
                {
                    try
                    {
                        AsyncHelper.WaitForCompletion(reconnectTask, BulkCopyTimeout, static () => throw SQL.CR_ReconnectTimeout());
                    }
                    catch (SqlException ex)
                    {
                        throw SQL.BulkLoadInvalidDestinationTable(_destinationTableName, ex); // Preserve behavior (throw InvalidOperationException on failure to connect)
                    }
                }

                // At the conclusion of a successful reconnect, the SqlConnection's internal
                // connection will have changed - and with it, its parser. Refresh the internal
                // variables to ensure that we have a reference to the new parser.
                internalConnection = _connection.GetOpenTdsConnection();
                _parser = _connection.Parser;
                _parser._asyncWrite = _isAsyncBulkCopy;
                SqlConnectionInternal.SyncAsyncLock parserLock = internalConnection._parserLock;
                parserLock.Wait(canReleaseFromAnyThread: _isAsyncBulkCopy);
                _parserLock = parserLock;
            }

            if (_isAsyncBulkCopy)
            {
                _connection.AddWeakReference(this, SqlReferenceCollection.BulkCopyTag);
            }

            try
            {
                internalConnection.ThreadHasParserLockForClose = true;    // In case of error, let the connection know that we already have the parser lock.

                try
                {
                    _stateObj = _parser.GetSession(this);
                    _stateObj._bulkCopyOpperationInProgress = true;
                    _stateObj.StartSession(this);
                }
                finally
                {
                    internalConnection.ThreadHasParserLockForClose = false;
                }

                try
                {
                    internalResults = await CreateAndExecuteInitialQueryAsync().ConfigureAwait(false);
                }
                catch (SqlException ex)
                {
                    throw SQL.BulkLoadInvalidDestinationTable(_destinationTableName, ex);
                }

                Debug.Assert(internalResults != null, "Executing initial query finished synchronously, but there were no results");
                await WriteToServerInternalRestContinuedAsync(internalResults, cts).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    CleanUpStateObject(isCancelRequested: true);
                }
                catch (Exception cleanupEx)
                {
                    SqlClientEventSource.Log.TryTraceEvent($"{nameof(SqlBulkCopy)}.{nameof(WriteToServerInternalRestAsync)} " +
                        $"| ERR | Unexpected exception during {nameof(CleanUpStateObject)} (ignored): {{0}}", cleanupEx);

                    Debug.Fail($"Unexpected exception during {nameof(CleanUpStateObject)} (ignored)", cleanupEx.ToString());
                }
                throw;
            }
        }

        private async Task WriteToServerInternalAsync(CancellationToken ctoken)
        {
            if (_connection == null)
            {
                // No connection
                throw ADP.ClosedConnectionError();
            }

            if (_destinationTableName == null)
            {
                // No table to copy
                throw SQL.BulkLoadMissingDestinationTable();
            }

            // readTask == reading task. This is the first read call. "more" is valid only if readTask == null;
            Task readTask = ReadFromRowSourceAsync(ctoken);
            if (readTask != null)
            {
                Debug.Assert(_isAsyncBulkCopy, "Read must not return a Task in the Sync mode");
                await readTask.ConfigureAwait(false);
            }

            if (!_hasMoreRowToCopy)
            {
                // No rows in the source to copy!
                return;
            }

            try
            {
                await WriteToServerInternalRestAsync(ctoken).ConfigureAwait(false);
            }
            finally
            {
                if (_isAsyncBulkCopy)
                {
                    _connection?.RemoveWeakReference(this);
                }
            }
        }

        private void ResetWriteToServerGlobalVariables()
        {
            _batchDoneSent = false;
            _dbDataReaderRowSource = null;
            _isAsyncBulkCopy = false;
            _operationMetaData = null;
            _rowSource = null;
            _rowSourceType = ValueSourceType.Unspecified;
            _sqlDataReaderRowSource = null;
        }
    }
}
