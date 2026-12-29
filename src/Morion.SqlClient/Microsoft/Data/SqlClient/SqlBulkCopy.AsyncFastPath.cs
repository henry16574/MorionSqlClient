// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Morion.SqlClient;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlBulkCopy
    {
        /// <summary>
        /// Flat <c>async Task</c> batch/row/column loop for async <see cref="SqlBulkCopy"/>.
        /// Eliminates per-row <c>ContinueWith().Unwrap()</c>, <c>CopyRowsAsync</c> / <c>CopyColumnsAsync</c>
        /// CPS chains, and <c>TaskCompletionSource&lt;object&gt;</c> allocations.
        /// </summary>
        private async Task CopyBatchesFlatAsync(BulkCopySimpleResultSet internalResults, string updateBulkCommandText, CancellationToken cts)
        {
            ISqlTypedRowSource? typedSource = _rowSource as ISqlTypedRowSource;
            int colCount = _sortedColumnMappings.Count;
            int totalRows = _savedBatchSize;

            while (_hasMoreRowToCopy)
            {
                SqlConnectionInternal internalConnection = _connection.GetOpenTdsConnection();
                if (IsCopyOption(SqlBulkCopyOptions.UseInternalTransaction))
                {
                    internalConnection.ThreadHasParserLockForClose = true;
                    try
                    {
                        _internalTransaction = _connection.BeginTransaction();
                    }
                    finally
                    {
                        internalConnection.ThreadHasParserLockForClose = false;
                    }
                }

                Task? commandTask = SubmitUpdateBulkCommand(updateBulkCommandText);
                if (commandTask != null)
                {
                    await commandTask.ConfigureAwait(false);
                }

                bool batchCompleted = false;
                bool atRowBoundary = false;
                bool doneWritten = false;
                try
                {
                    WriteMetaData(internalResults);
                    atRowBoundary = true;

                    for (int rowsSoFar = 0; (totalRows <= 0 || rowsSoFar < totalRows) && _hasMoreRowToCopy; rowsSoFar++)
                    {
                        cts.ThrowIfCancellationRequested();

                        atRowBoundary = false;
                        _stateObj.WriteByte(TdsEnums.SQLROW);

                        if (typedSource != null)
                        {
                            for (int col = 0; col < colCount; col++)
                            {
                                if (TryWriteTypedColumn(typedSource, col, out ValueTask<bool> vt))
                                {
                                    if (!vt.IsCompletedSuccessfully)
                                    {
                                        await vt.ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        _ = vt.GetAwaiter().GetResult();
                                    }
                                }
                                else
                                {
                                    Task? fallbackTask = ReadWriteColumnValueAsync(col);
                                    if (fallbackTask != null)
                                    {
                                        await fallbackTask.ConfigureAwait(false);
                                    }
                                }
                            }
                        }
                        else
                        {
                            for (int col = 0; col < colCount; col++)
                            {
                                Task? writeTask = ReadWriteColumnValueAsync(col);
                                if (writeTask != null)
                                {
                                    await writeTask.ConfigureAwait(false);
                                }
                            }
                        }

                        atRowBoundary = true;

                        if (_stateObj.AsyncWriteCount >= 4)
                        {
                            ValueTask<bool> bp = _stateObj.WaitForWriteWindowValueTask(4, 2);
                            if (!bp.IsCompletedSuccessfully)
                            {
                                await bp.ConfigureAwait(false);
                            }
                            else
                            {
                                _ = bp.GetAwaiter().GetResult();
                            }
                        }

                        CheckAndRaiseNotification();

                        if (typedSource != null)
                        {
                            bool semaphoreLock = internalConnection._parserLock.CanBeReleasedFromAnyThread;
                            internalConnection._parserLock.Release();
                            _hasMoreRowToCopy = false;
                            try
                            {
                                _hasMoreRowToCopy = typedSource.ReadRow();
                            }
                            finally
                            {
                                internalConnection._parserLock.Wait(canReleaseFromAnyThread: semaphoreLock);
                            }
                        }
                        else if (_dbDataReaderRowSource != null)
                        {
                            _hasMoreRowToCopy = await _dbDataReaderRowSource.ReadAsync(cts).ConfigureAwait(false);
                        }
                        else
                        {
                            Task? readTask = ReadFromRowSourceAsync(cts);
                            if (readTask != null)
                            {
                                await readTask.ConfigureAwait(false);
                            }
                        }
                    }

                    atRowBoundary = false;
                    doneWritten = true;
                    ValueTask<bool> doneVt = _parser.WriteBulkCopyDoneValueTaskAsync(_stateObj);
                    if (!doneVt.IsCompletedSuccessfully)
                    {
                        await doneVt.ConfigureAwait(false);
                    }
                    else
                    {
                        _ = doneVt.GetAwaiter().GetResult();
                    }

                    RunParser();
                    CommitTransaction();
                    batchCompleted = true;
                }
                catch (OperationCanceledException) when (!batchCompleted)
                {
                    CopyBatchesAsyncContinuedOnError(cleanupParser: atRowBoundary && !doneWritten && !_batchDoneSent);
                    throw;
                }
                catch when (!batchCompleted)
                {
                    CopyBatchesAsyncContinuedOnError(cleanupParser: false);
                    throw;
                }
            }
        }
    }
}
