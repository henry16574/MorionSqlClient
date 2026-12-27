// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient
{
    public static partial class SqlOrmRuntime
    {
        /// <summary>
        /// Fused single-state-machine entry for <c>QueryFirst*</c> / <c>QuerySingle*</c> on an open connection.
        /// Eliminates the intermediate <see cref="Task{TResult}"/> for <see cref="SqlDataReader"/> and inner row-reading wrapper.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<T?> StartQueryOneFastAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            SqlDataReader? reader;
            ValueTask<bool> readVt;
            Task? writeTask;
            CancellationTokenRegistration reg;
            bool completedSync;
            bool started;
            try
            {
                started = cmd.TryStartOrmReaderFast(behavior, ct, out reader, out readVt, out writeTask, out reg, out completedSync);
            }
            catch (OperationCanceledException oce)
            {
                CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                return CreateCanceledOrFaultedTask<T?>(oce, ct);
            }
            catch (Exception ex)
            {
                CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                return Task.FromException<T?>(ex);
            }

            if (!started)
            {
                Task<SqlDataReader> readerTask;
                try
                {
                    readerTask = cmd.ExecuteOrmReaderFastAsync(behavior, ct);
                }
                catch (OperationCanceledException oce)
                {
                    CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                    return CreateCanceledOrFaultedTask<T?>(oce, ct);
                }
                catch (Exception ex)
                {
                    CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                    return Task.FromException<T?>(ex);
                }
                return readerTask.IsCompletedSuccessfully
                    ? FinishQueryOneSync<T, TParam, TOrd, TMat>(connection, cmd, readerTask.Result, false, param, readBack, tvpReaders, throwIfEmpty, throwIfMultiple, ct)
                    : CompleteQueryOneAwaitingReaderAsync<T, TParam, TOrd, TMat>(connection, cmd, readerTask, false, param, readBack, tvpReaders, throwIfEmpty, throwIfMultiple, ct);
            }

            if (completedSync)
            {
                return FinishQueryOneSync<T, TParam, TOrd, TMat>(connection, cmd, reader!, false, param, readBack, tvpReaders, throwIfEmpty, throwIfMultiple, ct);
            }

            if (writeTask is null && readBack is null && tvpReaders is null && !ct.CanBeCanceled)
            {
                return CompleteQueryOneFusedNoCancelAsync<T, TOrd, TMat>(connection, cmd, reader!, readVt, throwIfEmpty, throwIfMultiple);
            }

            return CompleteQueryOneFusedGeneralAsync<T, TParam, TOrd, TMat>(
                connection, cmd, reader!, readVt, writeTask, reg, param, readBack, tvpReaders, throwIfEmpty, throwIfMultiple, ct);
        }

        /// <summary>Non-null variant of <see cref="StartQueryOneFastAsync{T, TParam, TOrd, TMat}"/> for FirstAsync/SingleAsync.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<T> StartQueryOneRequiredFastAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            return SqlOrmLowLevel.AsNonNullTask(StartQueryOneFastAsync<T, TParam, TOrd, TMat>(
                connection, cmd, param, readBack, tvpReaders, behavior, throwIfEmpty: true, throwIfMultiple, ct));
        }

        /// <summary>
        /// Fused single-state-machine entry for <c>QueryAsync</c> on an open connection.
        /// Eliminates the intermediate <see cref="Task{TResult}"/> for <see cref="SqlDataReader"/>.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<List<T>> StartQueryListFastAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            SqlDataReader? reader;
            ValueTask<bool> readVt;
            Task? writeTask;
            CancellationTokenRegistration reg;
            bool completedSync;
            bool started;
            try
            {
                started = cmd.TryStartOrmReaderFast(behavior, ct, out reader, out readVt, out writeTask, out reg, out completedSync);
            }
            catch (OperationCanceledException oce)
            {
                CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                return CreateCanceledOrFaultedTask<List<T>>(oce, ct);
            }
            catch (Exception ex)
            {
                CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                return Task.FromException<List<T>>(ex);
            }

            if (!started)
            {
                Task<SqlDataReader> readerTask;
                try
                {
                    readerTask = cmd.ExecuteOrmReaderFastAsync(behavior, ct);
                }
                catch (OperationCanceledException oce)
                {
                    CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                    return CreateCanceledOrFaultedTask<List<T>>(oce, ct);
                }
                catch (Exception ex)
                {
                    CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                    return Task.FromException<List<T>>(ex);
                }
                return readerTask.IsCompletedSuccessfully
                    ? FinishQueryListSync<T, TParam, TOrd, TMat>(connection, cmd, readerTask.Result, false, param, readBack, tvpReaders, ct)
                    : CompleteQueryListAwaitingReaderAsync<T, TParam, TOrd, TMat>(connection, cmd, readerTask, false, param, readBack, tvpReaders, ct);
            }

            if (completedSync)
            {
                return FinishQueryListSync<T, TParam, TOrd, TMat>(connection, cmd, reader!, false, param, readBack, tvpReaders, ct);
            }

            if (writeTask is null && readBack is null && tvpReaders is null && !ct.CanBeCanceled)
            {
                return CompleteQueryListFusedNoCancelAsync<T, TOrd, TMat>(connection, cmd, reader!, readVt);
            }

            return CompleteQueryListFusedGeneralAsync<T, TParam, TOrd, TMat>(
                connection, cmd, reader!, readVt, writeTask, reg, param, readBack, tvpReaders, ct);
        }

        private static async Task<T?> CompleteQueryOneFusedNoCancelAsync<T, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt,
            bool throwIfEmpty, bool throwIfMultiple)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool readerReady = false;
            bool asyncCountDecremented = false;
            try
            {
                await readVt.ConfigureAwait(false);
                reader = cmd.CompleteOrmReaderAfterReadCore(connection, ref asyncCountDecremented);
                readerReady = true;
                cmd.FinishOrmReaderCleanup(connection, default);

                if (!reader.TryReadRowSyncFast(out bool hasRow))
                {
                    hasRow = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                }

                if (!hasRow)
                {
                    if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements.");
                    return default;
                }

                var acc = new SqlOrmRowAccessor(reader);
                TOrd ord = default(TMat)!.ResolveOrdinals(in acc);
                T result = default(TMat)!.Read(in acc, in ord);

                if (throwIfMultiple)
                {
                    if (!reader.TryReadRowSyncFast(out bool hasSecond))
                    {
                        hasSecond = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    if (hasSecond) throw new InvalidOperationException("Sequence contains more than one element.");
                }

                return result;
            }
            catch
            {
                if (!readerReady)
                {
                    cmd.AbortOrmReaderOnError(connection, reader, default, asyncCountDecremented);
                }
                throw;
            }
            finally
            {
                try
                {
                    if (readerReady)
                    {
                        try
                        {
                            ValueTask disposeVt = reader.DisposeAsync();
                            if (!disposeVt.IsCompletedSuccessfully)
                            {
                                await disposeVt.AsTask().ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            SqlCommand.ReturnOrmInternalReader(connection, reader);
                        }
                    }
                }
                finally
                {
                    ReturnCommand(connection, cmd);
                }
            }
        }

        private static async Task<T?> CompleteQueryOneFusedGeneralAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt,
            Task? writeTask, CancellationTokenRegistration reg, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders,
            bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool readerReady = false;
            bool readerDisposed = false;
            bool asyncCountDecremented = false;
            try
            {
                if (writeTask is not null)
                {
                    reader = await cmd.CompleteOrmReaderAfterWriteInternalAsync(connection, reader, writeTask, reg).ConfigureAwait(false);
                    readerReady = true;
                }
                else
                {
                    await readVt.ConfigureAwait(false);
                    reader = cmd.CompleteOrmReaderAfterReadCore(connection, ref asyncCountDecremented);
                    readerReady = true;
                    cmd.FinishOrmReaderCleanup(connection, reg);
                }

                T? result;
                bool found;
                try
                {
                    if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                    {
                        hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                    }

                    if (!hasRow)
                    {
                        if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements.");
                        found = false;
                        result = default;
                    }
                    else
                    {
                        var acc = new SqlOrmRowAccessor(reader);
                        TOrd ord = default(TMat)!.ResolveOrdinals(in acc);
                        result = default(TMat)!.Read(in acc, in ord);
                        found = true;

                        if (throwIfMultiple)
                        {
                            if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasSecond))
                            {
                                hasSecond = await reader.ReadAsync(ct).ConfigureAwait(false);
                            }
                            if (hasSecond) throw new InvalidOperationException("Sequence contains more than one element.");
                        }
                    }
                }
                finally
                {
                    readerDisposed = true;
                    try
                    {
                        await reader.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        SqlCommand.ReturnOrmInternalReader(connection, reader);
                    }
                }

                readBack?.Invoke(cmd, param);
                return found ? result : default;
            }
            catch
            {
                if (!readerReady && writeTask is null)
                {
                    cmd.AbortOrmReaderOnError(connection, reader, reg, asyncCountDecremented);
                }
                throw;
            }
            finally
            {
                try
                {
                    if (readerReady && !readerDisposed)
                    {
                        try
                        {
                            await reader.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            SqlCommand.ReturnOrmInternalReader(connection, reader);
                        }
                    }
                }
                finally
                {
                    await CleanupAsync(connection, cmd, closeConn: false, tvpReaders).ConfigureAwait(false);
                }
            }
        }

        private static async Task<List<T>> CompleteQueryListFusedNoCancelAsync<T, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool readerReady = false;
            bool asyncCountDecremented = false;
            var builder = new PooledListBuilder<T>();
            try
            {
                await readVt.ConfigureAwait(false);
                reader = cmd.CompleteOrmReaderAfterReadCore(connection, ref asyncCountDecremented);
                readerReady = true;
                cmd.FinishOrmReaderCleanup(connection, default);

                bool started = false;
                TOrd ord = default;
                SqlOrmRowAccessor acc = default;
                while (true)
                {
                    if (!reader.TryReadRowSyncFast(out bool hasRow))
                    {
                        hasRow = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    if (!hasRow)
                    {
                        break;
                    }
                    if (!started)
                    {
                        acc = new SqlOrmRowAccessor(reader);
                        ord = default(TMat)!.ResolveOrdinals(in acc);
                        started = true;
                    }
                    builder.Add(default(TMat)!.Read(in acc, in ord));
                }

                return builder.ToListAndDispose();
            }
            catch
            {
                builder.Dispose();
                if (!readerReady)
                {
                    cmd.AbortOrmReaderOnError(connection, reader, default, asyncCountDecremented);
                }
                throw;
            }
            finally
            {
                try
                {
                    if (readerReady)
                    {
                        try
                        {
                            ValueTask disposeVt = reader.DisposeAsync();
                            if (!disposeVt.IsCompletedSuccessfully)
                            {
                                await disposeVt.AsTask().ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            SqlCommand.ReturnOrmInternalReader(connection, reader);
                        }
                    }
                }
                finally
                {
                    ReturnCommand(connection, cmd);
                }
            }
        }

        private static async Task<List<T>> CompleteQueryListFusedGeneralAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt,
            Task? writeTask, CancellationTokenRegistration reg, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool readerReady = false;
            bool readerDisposed = false;
            bool asyncCountDecremented = false;
            var builder = new PooledListBuilder<T>();
            try
            {
                if (writeTask is not null)
                {
                    reader = await cmd.CompleteOrmReaderAfterWriteInternalAsync(connection, reader, writeTask, reg).ConfigureAwait(false);
                    readerReady = true;
                }
                else
                {
                    await readVt.ConfigureAwait(false);
                    reader = cmd.CompleteOrmReaderAfterReadCore(connection, ref asyncCountDecremented);
                    readerReady = true;
                    cmd.FinishOrmReaderCleanup(connection, reg);
                }

                try
                {
                    bool started = false;
                    TOrd ord = default;
                    SqlOrmRowAccessor acc = default;
                    while (true)
                    {
                        if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                        {
                            hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                        }
                        if (!hasRow)
                        {
                            break;
                        }
                        if (!started)
                        {
                            acc = new SqlOrmRowAccessor(reader);
                            ord = default(TMat)!.ResolveOrdinals(in acc);
                            started = true;
                        }
                        builder.Add(default(TMat)!.Read(in acc, in ord));
                    }
                }
                finally
                {
                    readerDisposed = true;
                    try
                    {
                        await reader.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        SqlCommand.ReturnOrmInternalReader(connection, reader);
                    }
                }

                readBack?.Invoke(cmd, param);
                return builder.ToListAndDispose();
            }
            catch
            {
                builder.Dispose();
                if (!readerReady && writeTask is null)
                {
                    cmd.AbortOrmReaderOnError(connection, reader, reg, asyncCountDecremented);
                }
                throw;
            }
            finally
            {
                try
                {
                    if (readerReady && !readerDisposed)
                    {
                        try
                        {
                            await reader.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            SqlCommand.ReturnOrmInternalReader(connection, reader);
                        }
                    }
                }
                finally
                {
                    await CleanupAsync(connection, cmd, closeConn: false, tvpReaders).ConfigureAwait(false);
                }
            }
        }
    }
}
