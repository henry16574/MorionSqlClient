using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Zero-reflection Micro-ORM extension methods on <see cref="SqlConnection"/> accelerated at compile time via C# source-generator interceptors.
    /// </summary>
    [MorionSqlAot(false)]
    public static partial class MorionSqlExtensions
    {
        /// <summary>Asynchronously executes a query and materializes all rows into a <see cref="List{T}"/>.</summary>
        public static async Task<List<T>> QueryAsync<T>(
            this SqlConnection connection,
            string sql,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default)
        {
            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                var results = new List<T>();
                await using (SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false))
                {
                    if (hasMapper && materializer is not null)
                    {
                        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            int[] ordinals = materializer.ResolveOrdinals(reader);
                            do
                            {
                                results.Add(materializer.Read(reader, ordinals));
                            }
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));
                        }
                    }
                    else
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            results.Add(SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0));
                        }
                    }
                }

                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return results;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Asynchronously executes a query and streams rows as an unbuffered <see cref="IAsyncEnumerable{T}"/>.</summary>
        public static IAsyncEnumerable<T> QueryUnbufferedAsync<T>(
            this SqlConnection connection,
            string sql,
            object? param = null,
            SqlTransaction? transaction = null,
            int? commandTimeout = null,
            CommandType? commandType = null,
            CancellationToken cancellationToken = default) =>
            new SqlOrmUnbufferedQuery<T, object?, FallbackRowOrdinals<T>, FallbackRowMaterializer<T>>(
                connection,
                sql,
                param,
                transaction,
                commandTimeout,
                commandType,
                expectSlotBinding: false,
                FallbackUnbufferedHelper<T>.Bind,
                param is SqlDynamicParameters ? FallbackUnbufferedHelper<T>.ReadBack : null,
                CommandBehavior.SingleResult,
                cancellationToken);

        /// <summary>Asynchronously executes a query and returns the first row, throwing if the result set is empty.</summary>
        public static async Task<T> QueryFirstAsync<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
            => (await QueryOneAsync<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: true, throwIfMultiple: false, cancellationToken).ConfigureAwait(false))!;

        /// <summary>Asynchronously executes a query and returns the first row, or <see langword="default"/> if empty.</summary>
        public static Task<T?> QueryFirstOrDefaultAsync<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
            => QueryOneAsync<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: false, throwIfMultiple: false, cancellationToken);

        /// <summary>Asynchronously executes a query and returns the single row, throwing if empty or more than one row.</summary>
        public static async Task<T> QuerySingleAsync<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
            => (await QueryOneAsync<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: true, throwIfMultiple: true, cancellationToken).ConfigureAwait(false))!;

        /// <summary>Asynchronously executes a query and returns the single row, or <see langword="default"/> if empty, throwing if more than one row.</summary>
        public static Task<T?> QuerySingleOrDefaultAsync<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
            => QueryOneAsync<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: false, throwIfMultiple: true, cancellationToken);

        /// <summary>Asynchronously executes a multi-result query and returns a <see cref="SqlGridReader"/>.</summary>
        public static async Task<SqlGridReader> QueryMultipleAsync(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
        {
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
                Action<SqlCommand, object?>? readBack = param is SqlDynamicParameters
                    ? static (c, p) => SqlOrmRuntime.ReadBackDynamicParameters(c, p)
                    : null;
                return new SqlGridReader(cmd, reader, openedHere, param, readBack, null);
            }
            catch
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) await connection.CloseAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>Asynchronously executes a non-query command and returns the number of affected rows.</summary>
        public static async Task<int> ExecuteAsync(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
        {
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                int affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return affected;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Asynchronously executes a command and returns the first column of the first row converted to <typeparamref name="T"/>.</summary>
        public static async Task<T?> ExecuteScalarAsync<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)
        {
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                object? raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return SqlOrmRuntime.ConvertScalar<T>(raw);
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Synchronously executes a query and materializes all rows into a <see cref="List{T}"/>.</summary>
        public static List<T> Query<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
        {
            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = SqlOrmRuntime.EnsureOpen(connection);
                var results = new List<T>();
                using (SqlDataReader reader = cmd.ExecuteReader(CommandBehavior.SingleResult))
                {
                    if (hasMapper && materializer is not null)
                    {
                        if (reader.Read())
                        {
                            int[] ordinals = materializer.ResolveOrdinals(reader);
                            do
                            {
                                results.Add(materializer.Read(reader, ordinals));
                            }
                            while (reader.Read());
                        }
                    }
                    else
                    {
                        while (reader.Read())
                        {
                            results.Add(SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0));
                        }
                    }
                }

                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return results;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) connection.Close();
            }
        }

        /// <summary>Synchronously executes a query and returns the first row, throwing if empty.</summary>
        public static T QueryFirst<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
            => QueryOne<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: true, throwIfMultiple: false)!;

        /// <summary>Synchronously executes a query and returns the first row, or <see langword="default"/> if empty.</summary>
        public static T? QueryFirstOrDefault<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
            => QueryOne<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: false, throwIfMultiple: false);

        /// <summary>Synchronously executes a query and returns the single row, throwing if empty or more than one row.</summary>
        public static T QuerySingle<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
            => QueryOne<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: true, throwIfMultiple: true)!;

        /// <summary>Synchronously executes a query and returns the single row, or <see langword="default"/> if empty, throwing if more than one row.</summary>
        public static T? QuerySingleOrDefault<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
            => QueryOne<T>(connection, sql, param, transaction, commandTimeout, commandType, throwIfEmpty: false, throwIfMultiple: true);

        /// <summary>Synchronously executes a multi-result query and returns a <see cref="SqlGridReader"/>.</summary>
        public static SqlGridReader QueryMultiple(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
        {
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = SqlOrmRuntime.EnsureOpen(connection);
                SqlDataReader reader = cmd.ExecuteReader(CommandBehavior.Default);
                Action<SqlCommand, object?>? readBack = param is SqlDynamicParameters
                    ? static (c, p) => SqlOrmRuntime.ReadBackDynamicParameters(c, p)
                    : null;
                return new SqlGridReader(cmd, reader, openedHere, param, readBack, null);
            }
            catch
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) connection.Close();
                throw;
            }
        }

        /// <summary>Synchronously executes a non-query command and returns the number of affected rows.</summary>
        public static int Execute(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
        {
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = SqlOrmRuntime.EnsureOpen(connection);
                int affected = cmd.ExecuteNonQuery();
                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return affected;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) connection.Close();
            }
        }

        /// <summary>Synchronously executes a command and returns the first column of the first row converted to <typeparamref name="T"/>.</summary>
        public static T? ExecuteScalar<T>(
            this SqlConnection connection, string sql, object? param = null, SqlTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)
        {
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = SqlOrmRuntime.EnsureOpen(connection);
                object? raw = cmd.ExecuteScalar();
                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return SqlOrmRuntime.ConvertScalar<T>(raw);
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) connection.Close();
            }
        }

        private static async Task<T?> QueryOneAsync<T>(
            SqlConnection connection, string sql, object? param, SqlTransaction? transaction, int? commandTimeout, CommandType? commandType, bool throwIfEmpty, bool throwIfMultiple, CancellationToken cancellationToken)
        {
            SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = await SqlOrmRuntime.EnsureOpenAsync(connection, cancellationToken).ConfigureAwait(false);
                T? result;
                await using (SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements.");
                        result = default;
                    }
                    else
                    {
                        result = ReadSingleRow(reader, materializer);
                        if (throwIfMultiple && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            throw new InvalidOperationException("Sequence contains more than one element.");
                    }
                }

                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return result;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) await connection.CloseAsync().ConfigureAwait(false);
            }
        }

        private static T? QueryOne<T>(
            SqlConnection connection, string sql, object? param, SqlTransaction? transaction, int? commandTimeout, CommandType? commandType, bool throwIfEmpty, bool throwIfMultiple)
        {
            SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            SqlCommand cmd = SqlOrmRuntime.RentCommand(connection, sql, transaction, commandTimeout, commandType, expectSlotBinding: false);
            bool openedHere = false;
            try
            {
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
                openedHere = SqlOrmRuntime.EnsureOpen(connection);
                T? result;
                using (SqlDataReader reader = cmd.ExecuteReader(CommandBehavior.SingleResult))
                {
                    if (!reader.Read())
                    {
                        if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements.");
                        result = default;
                    }
                    else
                    {
                        result = ReadSingleRow(reader, materializer);
                        if (throwIfMultiple && reader.Read())
                            throw new InvalidOperationException("Sequence contains more than one element.");
                    }
                }

                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
                return result;
            }
            finally
            {
                SqlOrmRuntime.ReturnCommand(connection, cmd);
                if (openedHere) connection.Close();
            }
        }

        private static T ReadSingleRow<T>(SqlDataReader reader, ISqlRowMaterializer<T>? materializer) =>
            materializer is not null
                ? materializer.Read(reader, materializer.ResolveOrdinals(reader))
                : SqlOrmRuntime.ReadScalarFromReader<T>(reader, 0);

        private static class FallbackUnbufferedHelper<T>
        {
            public static readonly SqlOrmBindHandler<object?> Bind = static (SqlCommand cmd, object? param, ref List<DbDataReader>? tvpReaders) =>
            {
                SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out _);
                SqlOrmRuntime.BindFallbackParameters(cmd, param);
            };

            public static readonly Action<SqlCommand, object?> ReadBack = static (SqlCommand cmd, object? param) =>
                SqlOrmRuntime.ReadBackDynamicParameters(cmd, param);
        }
    }
}
