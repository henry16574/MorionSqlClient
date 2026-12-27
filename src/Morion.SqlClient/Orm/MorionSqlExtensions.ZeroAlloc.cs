using System;
using System.Collections.Generic;
using System.Data;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    public static partial class MorionSqlExtensions
    {
        /// <summary>
        /// Synchronously executes a query and writes materialized rows directly into a caller-owned
        /// <paramref name="destination"/> span without allocating a result list.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="destination">The caller-owned span receiving materialized rows.</param>
        /// <param name="param">Optional parameter object (<see cref="SqlDynamicParameters"/>, <see cref="SqlParameter"/>, enumerable, or dictionary).</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <returns>The number of rows written into <paramref name="destination"/>.</returns>
        /// <exception cref="ArgumentException">Thrown when the query returns more rows than <paramref name="destination"/> can hold.</exception>
        public static int QueryInto<T>(
            this SqlConnection connection,
            string sql,
            Span<T> destination,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = SqlOrmRuntime.EnsureOpen(connection);
                int written = 0;

                using (SqlDataReader reader = cmd.ExecuteReader(CommandBehavior.SingleResult))
                {
                    if (hasMapper && materializer is not null)
                    {
                        if (reader.Read())
                        {
                            int[] ordinals = materializer.ResolveOrdinals(reader);
                            do
                            {
                                if ((uint)written >= (uint)destination.Length)
                                {
                                    SqlOrmRuntime.ThrowDestinationTooShort(nameof(destination));
                                }
                                destination[written] = materializer.Read(reader, ordinals);
                                written = checked(written + 1);
                            }
                            while (reader.Read());
                        }
                    }
                    else
                    {
                        while (reader.Read())
                        {
                            if ((uint)written >= (uint)destination.Length)
                            {
                                SqlOrmRuntime.ThrowDestinationTooShort(nameof(destination));
                            }
                            destination[written] = SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0);
                            written = checked(written + 1);
                        }
                    }
                }

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return written;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    connection.Close();
                }
            }
        }

        /// <summary>
        /// Synchronously executes a query and appends materialized rows directly into a caller-owned
        /// <paramref name="destination"/> list, reusing a pooled command.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="destination">The caller-owned list receiving materialized rows.</param>
        /// <param name="param">Optional parameter object (<see cref="SqlDynamicParameters"/>, <see cref="SqlParameter"/>, enumerable, or dictionary).</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <returns>The number of rows appended to <paramref name="destination"/>.</returns>
        [OverloadResolutionPriority(1)]
        public static int QueryInto<T>(
            this SqlConnection connection,
            string sql,
            List<T> destination,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            ArgumentNullException.ThrowIfNull(destination);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = SqlOrmRuntime.EnsureOpen(connection);
                int added = 0;

                using (SqlDataReader reader = cmd.ExecuteReader(CommandBehavior.SingleResult))
                {
                    if (hasMapper && materializer is not null)
                    {
                        if (reader.Read())
                        {
                            int[] ordinals = materializer.ResolveOrdinals(reader);
                            do
                            {
                                destination.Add(materializer.Read(reader, ordinals));
                                added = checked(added + 1);
                            }
                            while (reader.Read());
                        }
                    }
                    else
                    {
                        while (reader.Read())
                        {
                            destination.Add(SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0));
                            added = checked(added + 1);
                        }
                    }
                }

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return added;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    connection.Close();
                }
            }
        }

        /// <summary>
        /// Asynchronously executes a query and writes materialized rows directly into a caller-owned
        /// <paramref name="destination"/> memory buffer using a pooled <see cref="ValueTask{TResult}"/>.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="destination">The caller-owned memory buffer receiving materialized rows.</param>
        /// <param name="param">Optional parameter object (<see cref="SqlDynamicParameters"/>, <see cref="SqlParameter"/>, enumerable, or dictionary).</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns>The number of rows written into <paramref name="destination"/>.</returns>
        /// <exception cref="ArgumentException">Thrown when the query returns more rows than <paramref name="destination"/> can hold.</exception>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public static async ValueTask<int> QueryIntoAsync<T>(
            this SqlConnection connection,
            string sql,
            Memory<T> destination,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                int written = 0;

                SqlDataReader reader = await SqlOrmRuntime.ExecuteOrmReaderAsync(cmd, CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (hasMapper && materializer is not null)
                    {
                        bool started = false;
                        int[]? ordinals = null;
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            if (!started)
                            {
                                ordinals = materializer.ResolveOrdinals(reader);
                                started = true;
                            }
                            Span<T> destSpan = destination.Span;
                            if ((uint)written >= (uint)destSpan.Length)
                            {
                                SqlOrmRuntime.ThrowDestinationTooShort(nameof(destination));
                            }
                            destSpan[written] = materializer.Read(reader, ordinals!);
                            written = checked(written + 1);
                        }
                    }
                    else
                    {
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            Span<T> destSpan = destination.Span;
                            if ((uint)written >= (uint)destSpan.Length)
                            {
                                SqlOrmRuntime.ThrowDestinationTooShort(nameof(destination));
                            }
                            destSpan[written] = SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0);
                            written = checked(written + 1);
                        }
                    }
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

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return written;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Asynchronously executes a query and appends materialized rows directly into a caller-owned
        /// <paramref name="destination"/> list, reusing a pooled command and internal reader.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="destination">The caller-owned list receiving materialized rows.</param>
        /// <param name="param">Optional parameter object (<see cref="SqlDynamicParameters"/>, <see cref="SqlParameter"/>, enumerable, or dictionary).</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns>The number of rows appended to <paramref name="destination"/>.</returns>
        [OverloadResolutionPriority(1)]
        public static async Task<int> QueryIntoAsync<T>(
            this SqlConnection connection,
            string sql,
            List<T> destination,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            ArgumentNullException.ThrowIfNull(destination);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                int added = 0;

                SqlDataReader reader = await SqlOrmRuntime.ExecuteOrmReaderAsync(cmd, CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (hasMapper && materializer is not null)
                    {
                        bool started = false;
                        int[]? ordinals = null;
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            if (!started)
                            {
                                ordinals = materializer.ResolveOrdinals(reader);
                                started = true;
                            }
                            destination.Add(materializer.Read(reader, ordinals!));
                            added++;
                        }
                    }
                    else
                    {
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            destination.Add(SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0));
                            added++;
                        }
                    }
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

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return added;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Asynchronously executes a query and streams each materialized row directly to <paramref name="onRow"/>
        /// without allocating a result <see cref="List{T}"/>.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="onRow">The callback invoked once per materialized row.</param>
        /// <param name="param">Optional parameter object (<see cref="SqlDynamicParameters"/>, <see cref="SqlParameter"/>, enumerable, or dictionary).</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns>The total number of rows delivered to <paramref name="onRow"/>.</returns>
        public static async Task<int> QueryEachAsync<T>(
            this SqlConnection connection,
            string sql,
            Action<T> onRow,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            ArgumentNullException.ThrowIfNull(onRow);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                int count = 0;

                SqlDataReader reader = await SqlOrmRuntime.ExecuteOrmReaderAsync(cmd, CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (hasMapper && materializer is not null)
                    {
                        bool started = false;
                        int[]? ordinals = null;
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            if (!started)
                            {
                                ordinals = materializer.ResolveOrdinals(reader);
                                started = true;
                            }
                            onRow(materializer.Read(reader, ordinals!));
                            count++;
                        }
                    }
                    else
                    {
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            onRow(SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0));
                            count++;
                        }
                    }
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

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return count;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Asynchronously executes a query and streams each materialized row to a static/non-capturing
        /// callback with explicit <paramref name="state"/>, avoiding both result <see cref="List{T}"/>
        /// and closure delegate allocations.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize (supports <see langword="struct"/> DTOs).</typeparam>
        /// <typeparam name="TState">The caller-owned state passed into <paramref name="onRow"/>.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="state">The state object forwarded to every callback invocation.</param>
        /// <param name="onRow">The callback invoked once per materialized row.</param>
        /// <param name="param">Optional parameter object.</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns>The total number of rows delivered to <paramref name="onRow"/>.</returns>
        public static async Task<int> QueryEachAsync<T, TState>(
            this SqlConnection connection,
            string sql,
            TState state,
            Action<T, TState> onRow,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            ArgumentNullException.ThrowIfNull(onRow);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                int count = 0;

                SqlDataReader reader = await SqlOrmRuntime.ExecuteOrmReaderAsync(cmd, CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (hasMapper && materializer is not null)
                    {
                        bool started = false;
                        int[]? ordinals = null;
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            if (!started)
                            {
                                ordinals = materializer.ResolveOrdinals(reader);
                                started = true;
                            }
                            onRow(materializer.Read(reader, ordinals!), state);
                            count++;
                        }
                    }
                    else
                    {
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            onRow(SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0), state);
                            count++;
                        }
                    }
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

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return count;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Asynchronously executes a query and folds every materialized row directly into
        /// <paramref name="seed"/> using <paramref name="accumulator"/> without allocating a result list
        /// or capturing closure state.
        /// </summary>
        /// <typeparam name="T">The row or scalar type to materialize (supports <see langword="struct"/> DTOs).</typeparam>
        /// <typeparam name="TAccumulate">The accumulator value type.</typeparam>
        /// <param name="connection">The SQL Server connection.</param>
        /// <param name="sql">The SQL statement or stored procedure name.</param>
        /// <param name="seed">The initial accumulator value.</param>
        /// <param name="accumulator">The folding function invoked once per row.</param>
        /// <param name="param">Optional parameter object.</param>
        /// <param name="transaction">Optional transaction.</param>
        /// <param name="commandTimeout">Optional command timeout in seconds.</param>
        /// <param name="commandType">Optional command type.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns>The final accumulated value.</returns>
        public static async Task<TAccumulate> QueryAggregateAsync<T, TAccumulate>(
            this SqlConnection connection,
            string sql,
            TAccumulate seed,
            Func<TAccumulate, T, TAccumulate> accumulator,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            ArgumentNullException.ThrowIfNull(accumulator);

            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType);
            bool closeConn = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                closeConn = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                TAccumulate current = seed;

                SqlDataReader reader = await SqlOrmRuntime.ExecuteOrmReaderAsync(cmd, CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (hasMapper && materializer is not null)
                    {
                        bool started = false;
                        int[]? ordinals = null;
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            if (!started)
                            {
                                ordinals = materializer.ResolveOrdinals(reader);
                                started = true;
                            }
                            current = accumulator(current, materializer.Read(reader, ordinals!));
                        }
                    }
                    else
                    {
                        while (true)
                        {
                            if (cancellationToken.IsCancellationRequested || !reader.TryReadRowSyncFast(out bool hasRow))
                            {
                                hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                            }
                            if (!hasRow)
                            {
                                break;
                            }
                            current = accumulator(current, SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0));
                        }
                    }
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

                if (param is SqlDynamicParameters dp)
                {
                    dp.ReadBackFrom(cmd);
                }

                return current;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (closeConn)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
