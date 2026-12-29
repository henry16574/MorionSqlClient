using System;
using System.Buffers;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    public static partial class SqlOrmRuntime
    {
        /// <summary>Executes an ORM query command using a connection-scoped reusable internal <see cref="SqlDataReader"/>.</summary>
        public static Task<SqlDataReader> ExecuteOrmReaderAsync(SqlCommand cmd, CommandBehavior behavior, CancellationToken ct = default)
            => cmd.ExecuteOrmReaderFastAsync(behavior, ct);

        /// <summary>Reads buffered rows synchronously and transitions to async only if a packet boundary or pending I/O is hit.</summary>
        public static Task<List<T>> FinishQueryListSync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct = default)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            var builder = new PooledListBuilder<T>();
            bool handedOff = false, readerDisposed = false, started = false;
            TOrd ord = default;
            SqlOrmRowAccessor acc = default;
            try
            {
                while (!ct.IsCancellationRequested && reader.TryReadRowSyncFast(out bool hasRow))
                {
                    if (!hasRow)
                    {
                        ValueTask disposeVt = reader.DisposeAsync();
                        if (!disposeVt.IsCompletedSuccessfully || closeConn)
                        {
                            handedOff = true;
                            return CompleteFinishQueryListCleanupAsync(connection, cmd, reader, disposeVt, builder, closeConn, param, readBack, tvpReaders);
                        }
                        readerDisposed = true;
                        SqlCommand.ReturnOrmInternalReader(connection, reader);
                        readBack?.Invoke(cmd, param);
                        return Task.FromResult(builder.ToListAndDispose());
                    }
                    if (!started) { acc = new SqlOrmRowAccessor(reader); ord = default(TMat)!.ResolveOrdinals(in acc); started = true; }
                    builder.Add(default(TMat)!.Read(in acc, in ord));
                }
                List<T> partial = builder.ToListAndDispose();
                handedOff = true;
                return ContinueQueryListAsync<T, TParam, TOrd, TMat>(connection, cmd, reader, partial, ord, started, closeConn, param, readBack, tvpReaders, ct);
            }
            finally
            {
                if (!handedOff)
                {
                    builder.Dispose();
                    CleanupQueryResources(connection, cmd, readerDisposed ? null : reader, closeConn, tvpReaders);
                }
            }
        }

        private static async Task<List<T>> CompleteFinishQueryListCleanupAsync<T, TParam>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask disposeVt, PooledListBuilder<T> builder,
            bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders)
        {
            bool listReturned = false;
            try
            {
                try
                {
                    await disposeVt.ConfigureAwait(false);
                }
                finally
                {
                    SqlCommand.ReturnOrmInternalReader(connection, reader);
                }
                readBack?.Invoke(cmd, param);
                listReturned = true;
                return builder.ToListAndDispose();
            }
            finally
            {
                if (!listReturned)
                {
                    builder.Dispose();
                }
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        /// <summary>Completes a <c>QueryAsync</c> call when connection open or command execution requires async continuation.</summary>
        public static async Task<List<T>> CompleteQueryListAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, bool needOpen, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                if (needOpen) { closeConn = false; closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false); }
                List<T> list;
                SqlDataReader reader = await cmd.ExecuteOrmReaderFastAsync(behavior, ct).ConfigureAwait(false);
                try
                {
                    list = await ReadListTailAsync<T, TOrd, TMat>(reader, new List<T>(), default, false, ct).ConfigureAwait(false);
                }
                finally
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
                readBack?.Invoke(cmd, param);
                return list;
            }
            finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); }
        }

        /// <summary>Completes a <c>QueryAsync</c> call awaiting an in-flight <see cref="SqlCommand.ExecuteReaderAsync(CommandBehavior, CancellationToken)"/> task.</summary>
        public static async Task<List<T>> CompleteQueryListAwaitingReaderAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Task<SqlDataReader> readerTask, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                List<T> list;
                SqlDataReader reader = await readerTask.ConfigureAwait(false);
                try
                {
                    list = await ReadListTailAsync<T, TOrd, TMat>(reader, new List<T>(), default, false, ct).ConfigureAwait(false);
                }
                finally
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
                readBack?.Invoke(cmd, param);
                return list;
            }
            finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); }
        }

        private static async Task<List<T>> ContinueQueryListAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, List<T> list, TOrd ord, bool started,
            bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                try
                {
                    await ReadListTailAsync<T, TOrd, TMat>(reader, list, ord, started, ct).ConfigureAwait(false);
                }
                finally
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
                readBack?.Invoke(cmd, param);
                return list;
            }
            finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); }
        }

        private static async Task<List<T>> ReadListTailAsync<T, TOrd, TMat>(
            SqlDataReader reader, List<T> list, TOrd ord, bool started, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            var acc = new SqlOrmRowAccessor(reader);
            while (true)
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow)) hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                if (!hasRow) return list;
                if (!started) { ord = default(TMat)!.ResolveOrdinals(in acc); started = true; }
                list.Add(default(TMat)!.Read(in acc, in ord));
            }
        }

        /// <summary>Finishes a single/first-row query synchronously when the reader is already completed.</summary>
        public static Task<T?> FinishQueryOneSync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct = default)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool handedOff = false, readerDisposed = false;
            try
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                {
                    handedOff = true;
                    return ContinueQueryOneAsync<T, TParam, TOrd, TMat>(connection, cmd, reader, default, false, closeConn, param, readBack, tvpReaders, throwIfEmpty, throwIfMultiple, ct);
                }

                T? result;
                if (!hasRow) { if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements."); result = default; }
                else
                {
                    var acc = new SqlOrmRowAccessor(reader);
                    TOrd ord = default(TMat)!.ResolveOrdinals(in acc);
                    result = default(TMat)!.Read(in acc, in ord);
                    if (throwIfMultiple)
                    {
                        if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasSecond))
                        {
                            handedOff = true;
                            return ContinueQueryOneAsync<T, TParam, TOrd, TMat>(connection, cmd, reader, result, true, closeConn, param, readBack, tvpReaders, throwIfEmpty, true, ct);
                        }
                        if (hasSecond) throw new InvalidOperationException("Sequence contains more than one element.");
                    }
                }

                ValueTask disposeVt = reader.DisposeAsync();
                if (!disposeVt.IsCompletedSuccessfully || closeConn)
                {
                    handedOff = true;
                    return CompleteFinishQueryOneCleanupAsync(connection, cmd, reader, disposeVt, result, closeConn, param, readBack, tvpReaders);
                }

                readerDisposed = true;
                SqlCommand.ReturnOrmInternalReader(connection, reader);
                readBack?.Invoke(cmd, param);
                return Task.FromResult(result);
            }
            finally { if (!handedOff) CleanupQueryResources(connection, cmd, readerDisposed ? null : reader, closeConn, tvpReaders); }
        }

        private static async Task<T?> CompleteFinishQueryOneCleanupAsync<T, TParam>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask disposeVt, T? result,
            bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders)
        {
            try
            {
                try
                {
                    await disposeVt.ConfigureAwait(false);
                }
                finally
                {
                    SqlCommand.ReturnOrmInternalReader(connection, reader);
                }
                readBack?.Invoke(cmd, param);
                return result;
            }
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        /// <summary>Non-null variant of <see cref="FinishQueryOneSync{T, TParam, TOrd, TMat}"/> for First/Single.</summary>
        public static Task<T> FinishQueryOneRequiredSync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool throwIfMultiple, CancellationToken ct = default)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        { return SqlOrmLowLevel.AsNonNullTask(FinishQueryOneSync<T, TParam, TOrd, TMat>(connection, cmd, reader, closeConn, param, readBack, tvpReaders, true, throwIfMultiple, ct)); }

        /// <summary>Completes a single/first-row query when connection open or reader execution requires async continuation.</summary>
        public static async Task<T?> CompleteQueryOneAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, bool throwIfEmpty, bool throwIfMultiple, bool needOpen, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                if (needOpen) { closeConn = false; closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false); }
                T? result;
                SqlDataReader reader = await cmd.ExecuteOrmReaderFastAsync(behavior, ct).ConfigureAwait(false);
                try
                {
                    result = await ReadOneCoreAsync<T, TOrd, TMat>(reader, default, false, throwIfEmpty, throwIfMultiple, ct).ConfigureAwait(false);
                }
                finally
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
                readBack?.Invoke(cmd, param);
                return result;
            }
            finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); }
        }

        /// <summary>Non-null variant of <see cref="CompleteQueryOneAsync{T, TParam, TOrd, TMat}"/> for FirstAsync/SingleAsync.</summary>
        public static Task<T> CompleteQueryOneRequiredAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, bool throwIfMultiple, bool needOpen, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        { return SqlOrmLowLevel.AsNonNullTask(CompleteQueryOneAsync<T, TParam, TOrd, TMat>(connection, cmd, closeConn, param, readBack, tvpReaders, behavior, true, throwIfMultiple, needOpen, ct)); }

        /// <summary>Completes a single/first-row query awaiting an in-flight <see cref="SqlCommand.ExecuteReaderAsync(CommandBehavior, CancellationToken)"/> task.</summary>
        public static async Task<T?> CompleteQueryOneAwaitingReaderAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Task<SqlDataReader> readerTask, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                T? result;
                SqlDataReader reader = await readerTask.ConfigureAwait(false);
                try
                {
                    result = await ReadOneCoreAsync<T, TOrd, TMat>(reader, default, false, throwIfEmpty, throwIfMultiple, ct).ConfigureAwait(false);
                }
                finally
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
                readBack?.Invoke(cmd, param);
                return result;
            }
            finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); }
        }

        /// <summary>Non-null variant of <see cref="CompleteQueryOneAwaitingReaderAsync{T, TParam, TOrd, TMat}"/> for FirstAsync/SingleAsync.</summary>
        public static Task<T> CompleteQueryOneRequiredAwaitingReaderAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Task<SqlDataReader> readerTask, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        { return SqlOrmLowLevel.AsNonNullTask(CompleteQueryOneAwaitingReaderAsync<T, TParam, TOrd, TMat>(connection, cmd, readerTask, closeConn, param, readBack, tvpReaders, true, throwIfMultiple, ct)); }

        private static async Task<T?> ContinueQueryOneAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, T? current, bool hasFirst, bool closeConn,
            TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                T? result;
                try
                {
                    result = await ReadOneCoreAsync<T, TOrd, TMat>(reader, current, hasFirst, throwIfEmpty, throwIfMultiple, ct).ConfigureAwait(false);
                }
                finally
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
                readBack?.Invoke(cmd, param);
                return result;
            }
            finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); }
        }

        private static async Task<T?> ReadOneCoreAsync<T, TOrd, TMat>(
            SqlDataReader reader, T? result, bool hasFirst, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            if (!hasFirst)
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow)) hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                if (!hasRow) { if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements."); return default; }
                var acc = new SqlOrmRowAccessor(reader);
                TOrd ord = default(TMat)!.ResolveOrdinals(in acc);
                result = default(TMat)!.Read(in acc, in ord);
            }
            if (throwIfMultiple)
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasSecond)) hasSecond = await reader.ReadAsync(ct).ConfigureAwait(false);
                if (hasSecond) throw new InvalidOperationException("Sequence contains more than one element.");
            }
            return result;
        }

        /// <summary>Finishes a non-query command synchronously after <c>ExecuteNonQueryAsync</c> completed synchronously.</summary>
        public static Task<int> FinishExecuteSync<TParam>(SqlConnection connection, SqlCommand cmd, int affected, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders)
        { try { readBack?.Invoke(cmd, param); return Task.FromResult(affected); } finally { CleanupQueryResources(connection, cmd, null, closeConn, tvpReaders); } }

        /// <summary>Completes an <c>ExecuteAsync</c> call requiring async connection open or non-query execution.</summary>
        public static async Task<int> CompleteExecuteAsync<TParam>(SqlConnection connection, SqlCommand cmd, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool needOpen, CancellationToken ct)
        { try { if (needOpen) { closeConn = false; closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false); } int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false); readBack?.Invoke(cmd, param); return affected; } finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); } }

        /// <summary>Completes an <c>ExecuteAsync</c> call awaiting an in-flight <see cref="SqlCommand.ExecuteNonQueryAsync(CancellationToken)"/> task.</summary>
        public static async Task<int> CompleteExecuteAwaitingAsync<TParam>(SqlConnection connection, SqlCommand cmd, Task<int> execTask, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders)
        { try { int affected = await execTask.ConfigureAwait(false); readBack?.Invoke(cmd, param); return affected; } finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); } }

        /// <summary>Finishes a scalar command synchronously after <c>ExecuteScalarAsync</c> completed synchronously.</summary>
        public static Task<T?> FinishScalarSync<T, TParam>(SqlConnection connection, SqlCommand cmd, object? raw, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, Func<object?, T>? converter = null)
        { try { readBack?.Invoke(cmd, param); return Task.FromResult(ConvertRawScalar(raw, converter)); } finally { CleanupQueryResources(connection, cmd, null, closeConn, tvpReaders); } }

        /// <summary>Completes an <c>ExecuteScalarAsync</c> call requiring async connection open or scalar execution.</summary>
        public static async Task<T?> CompleteScalarAsync<T, TParam>(SqlConnection connection, SqlCommand cmd, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool needOpen, CancellationToken ct, Func<object?, T>? converter = null)
        { try { if (needOpen) { closeConn = false; closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false); } object? raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false); readBack?.Invoke(cmd, param); return ConvertRawScalar(raw, converter); } finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); } }

        /// <summary>Completes an <c>ExecuteScalarAsync</c> call awaiting an in-flight <see cref="SqlCommand.ExecuteScalarAsync(CancellationToken)"/> task.</summary>
        public static async Task<T?> CompleteScalarAwaitingAsync<T, TParam>(SqlConnection connection, SqlCommand cmd, Task<object?> scalarTask, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, Func<object?, T>? converter = null)
        { try { object? raw = await scalarTask.ConfigureAwait(false); readBack?.Invoke(cmd, param); return ConvertRawScalar(raw, converter); } finally { await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); } }

        /// <summary>Finishes a <c>QueryMultipleAsync</c> call synchronously when <c>ExecuteReaderAsync</c> completed synchronously.</summary>
        public static Task<SqlGridReader> FinishQueryMultipleSync<TParam>(SqlCommand cmd, SqlDataReader reader, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders)
            => Task.FromResult(new SqlGridReader(cmd, reader, closeConn, param, WrapGridReadBack(readBack), tvpReaders));

        /// <summary>Completes a <c>QueryMultipleAsync</c> call requiring async connection open or reader execution.</summary>
        public static async Task<SqlGridReader> CompleteQueryMultipleAsync<TParam>(SqlConnection connection, SqlCommand cmd, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, bool needOpen, CancellationToken ct)
        { bool transferred = false; try { if (needOpen) { closeConn = false; closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false); } SqlDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false); transferred = true; return new SqlGridReader(cmd, reader, closeConn, param, WrapGridReadBack(readBack), tvpReaders); } finally { if (!transferred) await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); } }

        /// <summary>Completes a <c>QueryMultipleAsync</c> call awaiting an in-flight <see cref="SqlCommand.ExecuteReaderAsync(CancellationToken)"/> task.</summary>
        public static async Task<SqlGridReader> CompleteQueryMultipleAwaitingReaderAsync<TParam>(SqlConnection connection, SqlCommand cmd, Task<SqlDataReader> readerTask, bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders)
        { bool transferred = false; try { SqlDataReader reader = await readerTask.ConfigureAwait(false); transferred = true; return new SqlGridReader(cmd, reader, closeConn, param, WrapGridReadBack(readBack), tvpReaders); } finally { if (!transferred) await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false); } }

        /// <summary>Finishes a <c>SqlGridReader.ReadAsync</c> call synchronously when buffered rows are ready.</summary>
        public static Task<List<T>> FinishGridQueryListSync<T, TOrd, TMat>(SqlGridReader grid, CancellationToken ct = default)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            SqlDataReader reader = grid.GetActiveReader();
            var list = new List<T>();
            bool started = false;
            TOrd ord = default;
            SqlOrmRowAccessor acc = default;
            while (!ct.IsCancellationRequested && reader.TryReadRowSyncFast(out bool hasRow))
            {
                if (!hasRow) return Task.FromResult(list);
                if (!started) { acc = new SqlOrmRowAccessor(reader); ord = default(TMat)!.ResolveOrdinals(in acc); started = true; }
                list.Add(default(TMat)!.Read(in acc, in ord));
            }
            return ReadListTailAsync<T, TOrd, TMat>(reader, list, ord, started, ct);
        }

        /// <summary>Completes a <c>SqlGridReader.ReadAsync</c> call awaiting <see cref="SqlGridReader.AdvanceToNextResultAsync"/>.</summary>
        public static async Task<List<T>> CompleteGridQueryListAsync<T, TOrd, TMat>(SqlGridReader grid, Task<bool> advanceTask, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => await advanceTask.ConfigureAwait(false) ? await FinishGridQueryListSync<T, TOrd, TMat>(grid, ct).ConfigureAwait(false) : new List<T>();

        /// <summary>Finishes a <c>SqlGridReader.ReadFirst*/ReadSingle*</c> call synchronously when buffered rows are ready.</summary>
        public static Task<T?> FinishGridQueryOneSync<T, TOrd, TMat>(SqlGridReader grid, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct = default)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            SqlDataReader reader = grid.GetActiveReader();
            if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow)) return ReadOneCoreAsync<T, TOrd, TMat>(reader, default, false, throwIfEmpty, throwIfMultiple, ct);
            if (!hasRow) { if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements."); return Task.FromResult<T?>(default); }
            var acc = new SqlOrmRowAccessor(reader);
            TOrd ord = default(TMat)!.ResolveOrdinals(in acc);
            T? result = default(TMat)!.Read(in acc, in ord);
            if (throwIfMultiple)
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasSecond)) return ReadOneCoreAsync<T, TOrd, TMat>(reader, result, true, throwIfEmpty, true, ct);
                if (hasSecond) throw new InvalidOperationException("Sequence contains more than one element.");
            }
            return Task.FromResult<T?>(result);
        }

        /// <summary>Non-null variant of <see cref="FinishGridQueryOneSync{T, TOrd, TMat}"/> for ReadFirstAsync/ReadSingleAsync.</summary>
        public static Task<T> FinishGridQueryOneRequiredSync<T, TOrd, TMat>(SqlGridReader grid, bool throwIfMultiple, CancellationToken ct = default)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        { return SqlOrmLowLevel.AsNonNullTask(FinishGridQueryOneSync<T, TOrd, TMat>(grid, true, throwIfMultiple, ct)); }

        /// <summary>Completes a <c>SqlGridReader.ReadFirst*/ReadSingle*</c> call awaiting <see cref="SqlGridReader.AdvanceToNextResultAsync"/>.</summary>
        public static async Task<T?> CompleteGridQueryOneAsync<T, TOrd, TMat>(SqlGridReader grid, Task<bool> advanceTask, bool throwIfEmpty, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => await advanceTask.ConfigureAwait(false) ? await FinishGridQueryOneSync<T, TOrd, TMat>(grid, throwIfEmpty, throwIfMultiple, ct).ConfigureAwait(false)
                : throwIfEmpty ? throw new InvalidOperationException("Sequence contains no elements.") : default;

        /// <summary>Non-null variant of <see cref="CompleteGridQueryOneAsync{T, TOrd, TMat}"/> for ReadFirstAsync/ReadSingleAsync.</summary>
        public static Task<T> CompleteGridQueryOneRequiredAsync<T, TOrd, TMat>(SqlGridReader grid, Task<bool> advanceTask, bool throwIfMultiple, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        { return SqlOrmLowLevel.AsNonNullTask(CompleteGridQueryOneAsync<T, TOrd, TMat>(grid, advanceTask, true, throwIfMultiple, ct)); }

        private static T? ConvertRawScalar<T>(object? raw, Func<object?, T>? converter) =>
            converter is not null ? (raw is null || raw is DBNull ? NullScalarValue<T>() : converter(raw)) : ConvertScalar<T>(raw);

        private static Action<SqlCommand, object?>? WrapGridReadBack<TParam>(Action<SqlCommand, TParam>? readBack) =>
            readBack is null ? null
            : readBack is Action<SqlCommand, object?> direct ? direct
            : GridReadBackWrapper<TParam>.Wrap(readBack);

        private static class GridReadBackWrapper<TParam>
        {
            private sealed class CachedEntry
            {
                internal readonly Action<SqlCommand, TParam> Source;
                internal readonly Action<SqlCommand, object?> Wrapped;

                internal CachedEntry(Action<SqlCommand, TParam> source, Action<SqlCommand, object?> wrapped)
                {
                    Source = source;
                    Wrapped = wrapped;
                }
            }

            private static CachedEntry? s_last;

            internal static Action<SqlCommand, object?> Wrap(Action<SqlCommand, TParam> readBack)
            {
                // Never statically cache capturing delegates so closures/collectible ALCs are not pinned.
                if (readBack.Target is not null)
                {
                    return WrapUncached(readBack);
                }

                CachedEntry? cached = Volatile.Read(ref s_last);
                if (cached is not null && ReferenceEquals(cached.Source, readBack))
                {
                    return cached.Wrapped;
                }

                return WrapSlow(readBack);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static Action<SqlCommand, object?> WrapUncached(Action<SqlCommand, TParam> readBack) =>
                (cmd, p) => readBack(cmd, (TParam)p!);

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static Action<SqlCommand, object?> WrapSlow(Action<SqlCommand, TParam> readBack)
            {
                Action<SqlCommand, object?> wrapped = (cmd, p) => readBack(cmd, (TParam)p!);
                Volatile.Write(ref s_last, new CachedEntry(readBack, wrapped));
                return wrapped;
            }
        }

        private static void CleanupQueryResources(SqlConnection connection, SqlCommand cmd, SqlDataReader? reader, bool closeConn, List<DbDataReader>? tvpReaders)
        {
            try
            {
                if (reader is not null)
                {
                    reader.Dispose();
                    SqlCommand.ReturnOrmInternalReader(connection, reader);
                }
            }
            finally
            {
                DisposeTvpReaders(tvpReaders);
                ReturnCommand(connection, cmd);
                if (closeConn) connection.Close();
            }
        }

        private static async ValueTask CleanupAsync(SqlConnection connection, SqlCommand cmd, bool closeConn, List<DbDataReader>? tvpReaders)
        {
            try
            {
                DisposeTvpReaders(tvpReaders);
                ReturnCommand(connection, cmd);
            }
            finally
            {
                if (closeConn) await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ComputeNextPooledCapacity(int currentLength, int count)
        {
            if (count >= Array.MaxLength)
            {
                throw new OutOfMemoryException("Result list exceeded the maximum supported array length.");
            }
            return currentLength > (Array.MaxLength / 2) ? Array.MaxLength : currentLength * 2;
        }

        private struct PooledListBuilder<T>
        {
            private T[]? _buffer;
            private int _count;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Add(T item)
            {
                T[]? buf = _buffer;
                int count = _count;
                if (buf is null)
                {
                    buf = ArrayPool<T>.Shared.Rent(16);
                    _buffer = buf;
                }
                else if (count == buf.Length)
                {
                    int newCapacity = ComputeNextPooledCapacity(buf.Length, count);
                    T[] grown = ArrayPool<T>.Shared.Rent(newCapacity);
                    Array.Copy(buf, grown, count);
                    ArrayPool<T>.Shared.Return(buf, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                    _buffer = buf = grown;
                }

                buf[count] = item;
                _count = count + 1;
            }

            internal List<T> ToListAndDispose()
            {
                int count = _count;
                T[]? buf = _buffer;
                _buffer = null;
                _count = 0;
                if (count == 0)
                {
                    if (buf is not null)
                    {
                        ArrayPool<T>.Shared.Return(buf, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                    }
                    return new List<T>();
                }

                List<T> list;
                try
                {
                    list = SqlOrmLowLevel.CopyToNewList(buf!, count);
                }
                finally
                {
                    ArrayPool<T>.Shared.Return(buf!, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                }
                return list;
            }

            internal void Dispose()
            {
                T[]? buf = _buffer;
                _buffer = null;
                _count = 0;
                if (buf is not null)
                {
                    ArrayPool<T>.Shared.Return(buf, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                }
            }
        }
    }
}
