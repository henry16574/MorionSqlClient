// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient
{
    internal interface ISqlOrmRowSink<T, TResult>
    {
        void Accept(T item);
        TResult Result { get; }
    }

    internal struct ListRowSink<T>(List<T> destination) : ISqlOrmRowSink<T, int>
    {
        private int _written;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Accept(T item)
        {
            destination.Add(item);
            _written = checked(_written + 1);
        }

        public readonly int Result => _written;
    }

    internal struct ActionRowSink<T>(Action<T> onRow) : ISqlOrmRowSink<T, int>
    {
        private int _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Accept(T item)
        {
            onRow(item);
            _count = checked(_count + 1);
        }

        public readonly int Result => _count;
    }

    internal struct StateActionRowSink<T, TState>(TState state, Action<T, TState> onRow) : ISqlOrmRowSink<T, int>
    {
        private int _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Accept(T item)
        {
            onRow(item, state);
            _count = checked(_count + 1);
        }

        public readonly int Result => _count;
    }

    internal struct AggregateRowSink<T, TAccumulate>(TAccumulate seed, Func<TAccumulate, T, TAccumulate> accumulator) : ISqlOrmRowSink<T, TAccumulate>
    {
        private TAccumulate _current = seed;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Accept(T item) => _current = accumulator(_current, item);

        public readonly TAccumulate Result => _current;
    }

    public static partial class SqlOrmRuntime
    {
        /// <summary>Throws an <see cref="ArgumentException"/> when a caller-supplied destination span or memory is too short.</summary>
        [DoesNotReturn]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static void ThrowDestinationTooShort(string paramName) =>
            throw new ArgumentException("Destination buffer is too short to hold all rows returned by the query.", paramName);

        /// <summary>Fused fast entry for intercepted <c>QueryIntoAsync(List&lt;T&gt;)</c> on an open connection.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> StartQueryIntoListFastAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, List<T> destination, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => StartQuerySinkFastAsync<T, int, ListRowSink<T>, TParam, TOrd, TMat>(
                connection, cmd, new ListRowSink<T>(destination), param, readBack, tvpReaders, behavior, ct);

        /// <summary>Cold open-connection entry for intercepted <c>QueryIntoAsync(List&lt;T&gt;)</c>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> CompleteQueryIntoListOpenAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, List<T> destination, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => CompleteQuerySinkOpenAsync<T, int, ListRowSink<T>, TParam, TOrd, TMat>(
                connection, cmd, new ListRowSink<T>(destination), closeConn, param, readBack, tvpReaders, behavior, ct);

        /// <summary>Fused fast entry for intercepted <c>QueryEachAsync(Action&lt;T&gt;)</c> on an open connection.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> StartQueryEachFastAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Action<T> onRow, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => StartQuerySinkFastAsync<T, int, ActionRowSink<T>, TParam, TOrd, TMat>(
                connection, cmd, new ActionRowSink<T>(onRow), param, readBack, tvpReaders, behavior, ct);

        /// <summary>Cold open-connection entry for intercepted <c>QueryEachAsync(Action&lt;T&gt;)</c>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> CompleteQueryEachOpenAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Action<T> onRow, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => CompleteQuerySinkOpenAsync<T, int, ActionRowSink<T>, TParam, TOrd, TMat>(
                connection, cmd, new ActionRowSink<T>(onRow), closeConn, param, readBack, tvpReaders, behavior, ct);

        /// <summary>Fused fast entry for intercepted <c>QueryEachAsync(TState, Action&lt;T, TState&gt;)</c> on an open connection.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> StartQueryEachStateFastAsync<T, TState, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TState state, Action<T, TState> onRow, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => StartQuerySinkFastAsync<T, int, StateActionRowSink<T, TState>, TParam, TOrd, TMat>(
                connection, cmd, new StateActionRowSink<T, TState>(state, onRow), param, readBack, tvpReaders, behavior, ct);

        /// <summary>Cold open-connection entry for intercepted <c>QueryEachAsync(TState, Action&lt;T, TState&gt;)</c>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> CompleteQueryEachStateOpenAsync<T, TState, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TState state, Action<T, TState> onRow, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => CompleteQuerySinkOpenAsync<T, int, StateActionRowSink<T, TState>, TParam, TOrd, TMat>(
                connection, cmd, new StateActionRowSink<T, TState>(state, onRow), closeConn, param, readBack, tvpReaders, behavior, ct);

        /// <summary>Fused fast entry for intercepted <c>QueryAggregateAsync</c> on an open connection.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<TAccumulate> StartQueryAggregateFastAsync<T, TAccumulate, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TAccumulate seed, Func<TAccumulate, T, TAccumulate> accumulator,
            TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => StartQuerySinkFastAsync<T, TAccumulate, AggregateRowSink<T, TAccumulate>, TParam, TOrd, TMat>(
                connection, cmd, new AggregateRowSink<T, TAccumulate>(seed, accumulator), param, readBack, tvpReaders, behavior, ct);

        /// <summary>Cold open-connection entry for intercepted <c>QueryAggregateAsync</c>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<TAccumulate> CompleteQueryAggregateOpenAsync<T, TAccumulate, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TAccumulate seed, Func<TAccumulate, T, TAccumulate> accumulator,
            bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
            => CompleteQuerySinkOpenAsync<T, TAccumulate, AggregateRowSink<T, TAccumulate>, TParam, TOrd, TMat>(
                connection, cmd, new AggregateRowSink<T, TAccumulate>(seed, accumulator), closeConn, param, readBack, tvpReaders, behavior, ct);

        /// <summary>Zero-allocation <see cref="ValueTask{TResult}"/> fused fast entry for intercepted <c>QueryIntoAsync(Memory&lt;T&gt;)</c>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static ValueTask<int> StartQueryIntoMemoryFastAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Memory<T> destination, TParam param, Action<SqlCommand, TParam>? readBack,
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
                return CreateCanceledOrFaultedValueTask<int>(oce, ct);
            }
            catch (Exception ex)
            {
                CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                return ValueTask.FromException<int>(ex);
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
                    return CreateCanceledOrFaultedValueTask<int>(oce, ct);
                }
                catch (Exception ex)
                {
                    CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                    return ValueTask.FromException<int>(ex);
                }
                return readerTask.IsCompletedSuccessfully
                    ? FinishQueryIntoMemorySync<T, TParam, TOrd, TMat>(connection, cmd, readerTask.Result, destination, false, param, readBack, tvpReaders, ct)
                    : CompleteQueryIntoMemoryAwaitingReaderAsync<T, TParam, TOrd, TMat>(connection, cmd, readerTask, destination, false, param, readBack, tvpReaders, ct);
            }

            if (completedSync)
            {
                return FinishQueryIntoMemorySync<T, TParam, TOrd, TMat>(connection, cmd, reader!, destination, false, param, readBack, tvpReaders, ct);
            }

            return CompleteQueryIntoMemoryFusedAsync<T, TParam, TOrd, TMat>(
                connection, cmd, reader!, readVt, writeTask, reg, destination, param, readBack, tvpReaders, ct);
        }

        /// <summary>Cold open-connection <see cref="ValueTask{TResult}"/> entry for intercepted <c>QueryIntoAsync(Memory&lt;T&gt;)</c>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public static async ValueTask<int> CompleteQueryIntoMemoryOpenAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Memory<T> destination, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                closeConn = false;
                closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false);
                SqlDataReader reader = await cmd.ExecuteOrmReaderFastAsync(behavior, ct).ConfigureAwait(false);
                int written = 0;
                try
                {
                    written = await DrainMemoryAsync<T, TOrd, TMat>(reader, destination, 0, default, started: false, ct).ConfigureAwait(false);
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
                return written;
            }
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        private static ValueTask<int> FinishQueryIntoMemorySync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, Memory<T> destination, bool closeConn,
            TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool handedOff = false, readerDisposed = false;
            try
            {
                Span<T> destSpan = destination.Span;
                int written = 0;
                bool started = false;
                TOrd ord = default;
                SqlOrmRowAccessor acc = default;
                while (!ct.IsCancellationRequested && reader.TryReadRowSyncFast(out bool hasRow))
                {
                    if (!hasRow)
                    {
                        ValueTask disposeVt = reader.DisposeAsync();
                        if (!disposeVt.IsCompletedSuccessfully || closeConn)
                        {
                            handedOff = true;
                            return CompleteFinishQueryIntoMemoryCleanupAsync(connection, cmd, reader, disposeVt, written, closeConn, param, readBack, tvpReaders);
                        }
                        readerDisposed = true;
                        SqlCommand.ReturnOrmInternalReader(connection, reader);
                        readBack?.Invoke(cmd, param);
                        return new ValueTask<int>(written);
                    }
                    if (!started)
                    {
                        acc = new SqlOrmRowAccessor(reader);
                        ord = default(TMat)!.ResolveOrdinals(in acc);
                        started = true;
                    }
                    if ((uint)written >= (uint)destSpan.Length)
                    {
                        ThrowDestinationTooShort(nameof(destination));
                    }
                    destSpan[written] = default(TMat)!.Read(in acc, in ord);
                    written = checked(written + 1);
                }

                handedOff = true;
                return ContinueQueryIntoMemoryAsync<T, TParam, TOrd, TMat>(
                    connection, cmd, reader, destination, written, ord, started, closeConn, param, readBack, tvpReaders, ct);
            }
            finally
            {
                if (!handedOff)
                {
                    CleanupQueryResources(connection, cmd, readerDisposed ? null : reader, closeConn, tvpReaders);
                }
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<int> CompleteFinishQueryIntoMemoryCleanupAsync<TParam>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask disposeVt, int written,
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
                return written;
            }
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<int> CompleteQueryIntoMemoryAwaitingReaderAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Task<SqlDataReader> readerTask, Memory<T> destination, bool closeConn,
            TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                SqlDataReader reader = await readerTask.ConfigureAwait(false);
                int written;
                try
                {
                    written = await DrainMemoryAsync<T, TOrd, TMat>(reader, destination, 0, default, started: false, ct).ConfigureAwait(false);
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
                return written;
            }
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<int> ContinueQueryIntoMemoryAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, Memory<T> destination, int written, TOrd ord, bool started,
            bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                try
                {
                    written = await DrainMemoryAsync<T, TOrd, TMat>(reader, destination, written, ord, started, ct).ConfigureAwait(false);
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
                return written;
            }
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<int> CompleteQueryIntoMemoryFusedAsync<T, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt,
            Task? writeTask, CancellationTokenRegistration reg, Memory<T> destination, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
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

                int written;
                try
                {
                    written = await DrainMemoryAsync<T, TOrd, TMat>(reader, destination, 0, default, started: false, ct).ConfigureAwait(false);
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
                return written;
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

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<int> DrainMemoryAsync<T, TOrd, TMat>(
            SqlDataReader reader, Memory<T> destination, int written, TOrd ord, bool started, CancellationToken ct)
            where TOrd : struct where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            SqlOrmRowAccessor acc = started ? new SqlOrmRowAccessor(reader) : default;
            while (true)
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                {
                    hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                }
                if (!hasRow)
                {
                    return written;
                }
                if (!started)
                {
                    acc = new SqlOrmRowAccessor(reader);
                    ord = default(TMat)!.ResolveOrdinals(in acc);
                    started = true;
                }
                Span<T> destSpan = destination.Span;
                if ((uint)written >= (uint)destSpan.Length)
                {
                    ThrowDestinationTooShort(nameof(destination));
                }
                destSpan[written] = default(TMat)!.Read(in acc, in ord);
                written = checked(written + 1);
            }
        }

        private static Task<TResult> StartQuerySinkFastAsync<T, TResult, TSink, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TSink sink, TParam param, Action<SqlCommand, TParam>? readBack,
            List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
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
                return CreateCanceledOrFaultedTask<TResult>(oce, ct);
            }
            catch (Exception ex)
            {
                CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                return Task.FromException<TResult>(ex);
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
                    return CreateCanceledOrFaultedTask<TResult>(oce, ct);
                }
                catch (Exception ex)
                {
                    CleanupQueryResources(connection, cmd, null, closeConn: false, tvpReaders);
                    return Task.FromException<TResult>(ex);
                }
                return readerTask.IsCompletedSuccessfully
                    ? FinishQuerySinkSync<T, TResult, TSink, TParam, TOrd, TMat>(connection, cmd, readerTask.Result, sink, false, param, readBack, tvpReaders, ct)
                    : CompleteQuerySinkAwaitingReaderAsync<T, TResult, TSink, TParam, TOrd, TMat>(connection, cmd, readerTask, sink, false, param, readBack, tvpReaders, ct);
            }

            if (completedSync)
            {
                return FinishQuerySinkSync<T, TResult, TSink, TParam, TOrd, TMat>(connection, cmd, reader!, sink, false, param, readBack, tvpReaders, ct);
            }

            if (writeTask is null && readBack is null && tvpReaders is null && !ct.CanBeCanceled)
            {
                return CompleteQuerySinkFusedNoCancelAsync<T, TResult, TSink, TOrd, TMat>(connection, cmd, reader!, readVt, sink);
            }

            return CompleteQuerySinkFusedGeneralAsync<T, TResult, TSink, TParam, TOrd, TMat>(
                connection, cmd, reader!, readVt, writeTask, reg, sink, param, readBack, tvpReaders, ct);
        }

        private static Task<TResult> FinishQuerySinkSync<T, TResult, TSink, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, TSink sink, bool closeConn,
            TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool handedOff = false, readerDisposed = false;
            try
            {
                bool started = false;
                TOrd ord = default;
                SqlOrmRowAccessor acc = default;
                while (!ct.IsCancellationRequested && reader.TryReadRowSyncFast(out bool hasRow))
                {
                    if (!hasRow)
                    {
                        ValueTask disposeVt = reader.DisposeAsync();
                        if (!disposeVt.IsCompletedSuccessfully || closeConn)
                        {
                            handedOff = true;
                            return CompleteFinishQuerySinkCleanupAsync(connection, cmd, reader, disposeVt, sink.Result, closeConn, param, readBack, tvpReaders);
                        }
                        readerDisposed = true;
                        SqlCommand.ReturnOrmInternalReader(connection, reader);
                        readBack?.Invoke(cmd, param);
                        return Task.FromResult(sink.Result);
                    }
                    if (!started)
                    {
                        acc = new SqlOrmRowAccessor(reader);
                        ord = default(TMat)!.ResolveOrdinals(in acc);
                        started = true;
                    }
                    sink.Accept(default(TMat)!.Read(in acc, in ord));
                }

                handedOff = true;
                return ContinueQuerySinkAsync<T, TResult, TSink, TParam, TOrd, TMat>(
                    connection, cmd, reader, sink, ord, started, closeConn, param, readBack, tvpReaders, ct);
            }
            finally
            {
                if (!handedOff)
                {
                    CleanupQueryResources(connection, cmd, readerDisposed ? null : reader, closeConn, tvpReaders);
                }
            }
        }

        private static async Task<TResult> CompleteFinishQuerySinkCleanupAsync<TResult, TParam>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask disposeVt, TResult result,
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

        private static async Task<TResult> CompleteQuerySinkOpenAsync<T, TResult, TSink, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, TSink sink, bool closeConn, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CommandBehavior behavior, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                closeConn = false;
                closeConn = await EnsureOpenAsync(connection, ct).ConfigureAwait(false);
                SqlDataReader reader = await cmd.ExecuteOrmReaderFastAsync(behavior, ct).ConfigureAwait(false);
                TResult result;
                try
                {
                    result = await DrainSinkAsync<T, TResult, TSink, TOrd, TMat>(reader, sink, default, started: false, ct).ConfigureAwait(false);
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
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        private static async Task<TResult> CompleteQuerySinkAwaitingReaderAsync<T, TResult, TSink, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, Task<SqlDataReader> readerTask, TSink sink, bool closeConn,
            TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                SqlDataReader reader = await readerTask.ConfigureAwait(false);
                TResult result;
                try
                {
                    result = await DrainSinkAsync<T, TResult, TSink, TOrd, TMat>(reader, sink, default, started: false, ct).ConfigureAwait(false);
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
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        private static async Task<TResult> ContinueQuerySinkAsync<T, TResult, TSink, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, TSink sink, TOrd ord, bool started,
            bool closeConn, TParam param, Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            try
            {
                TResult result;
                try
                {
                    result = await DrainSinkAsync<T, TResult, TSink, TOrd, TMat>(reader, sink, ord, started, ct).ConfigureAwait(false);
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
            finally
            {
                await CleanupAsync(connection, cmd, closeConn, tvpReaders).ConfigureAwait(false);
            }
        }

        private static async Task<TResult> CompleteQuerySinkFusedNoCancelAsync<T, TResult, TSink, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt, TSink sink)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            bool readerReady = false;
            bool asyncCountDecremented = false;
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
                        return sink.Result;
                    }
                    if (!started)
                    {
                        acc = new SqlOrmRowAccessor(reader);
                        ord = default(TMat)!.ResolveOrdinals(in acc);
                        started = true;
                    }
                    sink.Accept(default(TMat)!.Read(in acc, in ord));
                }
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

        private static async Task<TResult> CompleteQuerySinkFusedGeneralAsync<T, TResult, TSink, TParam, TOrd, TMat>(
            SqlConnection connection, SqlCommand cmd, SqlDataReader reader, ValueTask<bool> readVt,
            Task? writeTask, CancellationTokenRegistration reg, TSink sink, TParam param,
            Action<SqlCommand, TParam>? readBack, List<DbDataReader>? tvpReaders, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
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

                TResult result;
                try
                {
                    result = await DrainSinkAsync<T, TResult, TSink, TOrd, TMat>(reader, sink, default, started: false, ct).ConfigureAwait(false);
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
                return result;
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

        private static async ValueTask<TResult> DrainSinkAsync<T, TResult, TSink, TOrd, TMat>(
            SqlDataReader reader, TSink sink, TOrd ord, bool started, CancellationToken ct)
            where TSink : struct, ISqlOrmRowSink<T, TResult>
            where TOrd : struct
            where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
        {
            SqlOrmRowAccessor acc = started ? new SqlOrmRowAccessor(reader) : default;
            while (true)
            {
                if (ct.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                {
                    hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                }
                if (!hasRow)
                {
                    return sink.Result;
                }
                if (!started)
                {
                    acc = new SqlOrmRowAccessor(reader);
                    ord = default(TMat)!.ResolveOrdinals(in acc);
                    started = true;
                }
                sink.Accept(default(TMat)!.Read(in acc, in ord));
            }
        }
    }
}
