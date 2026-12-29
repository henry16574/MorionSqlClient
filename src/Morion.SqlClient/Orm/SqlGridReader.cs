using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Reads multiple sequential result sets from a single SQL batch or stored procedure without reflection.
    /// </summary>
    [MorionSqlAot(false)]
    public sealed class SqlGridReader : IDisposable, IAsyncDisposable
    {
        private readonly SqlCommand _command;
        private readonly SqlDataReader _reader;
        private readonly bool _closeConnection;
        private readonly object? _param;
        private readonly Action<SqlCommand, object?>? _readBack;
        private readonly List<DbDataReader>? _tvpReaders;
        private bool _firstResultPending = true;
        private bool _disposed;

        internal SqlGridReader(
            SqlCommand command,
            SqlDataReader reader,
            bool closeConnection,
            object? param,
            Action<SqlCommand, object?>? readBack,
            List<DbDataReader>? tvpReaders)
        {
            _command = command ?? throw new ArgumentNullException(nameof(command));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _closeConnection = closeConnection;
            _param = param;
            _readBack = readBack;
            _tvpReaders = tvpReaders;
        }

        /// <summary>Advances to the next result set (or activates the first result set). For source-generated interceptors.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool AdvanceToNextResult()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_firstResultPending)
            {
                _firstResultPending = false;
                return true;
            }

            return _reader.NextResult();
        }

        /// <summary>Asynchronously advances to the next result set (or activates the first result set). For source-generated interceptors.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public Task<bool> AdvanceToNextResultAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                return Task.FromException<bool>(new ObjectDisposedException(nameof(SqlGridReader)));
            }
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<bool>(cancellationToken);
            }
            if (_firstResultPending)
            {
                _firstResultPending = false;
                return Task.FromResult(true);
            }

            return _reader.NextResultAsync(cancellationToken);
        }

        /// <summary>Returns the underlying active <see cref="SqlDataReader"/>. For source-generated interceptors.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public SqlDataReader GetActiveReader()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _reader;
        }

        /// <summary>Asynchronously reads all rows from the next result set into a <see cref="List{T}"/>.</summary>
        public async Task<List<T>> ReadAsync<T>(CancellationToken cancellationToken = default)
        {
            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            if (!await AdvanceToNextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                return new List<T>();
            }

            var results = new List<T>();
            if (hasMapper && materializer is not null)
            {
                if (await _reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    int[] ordinals = materializer.ResolveOrdinals(_reader);
                    do
                    {
                        results.Add(materializer.Read(_reader, ordinals));
                    }
                    while (await _reader.ReadAsync(cancellationToken).ConfigureAwait(false));
                }
            }
            else
            {
                while (await _reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    results.Add(SqlOrmRuntime.ReadScalarFromReader<T>(_reader, 0));
                }
            }

            return results;
        }

        /// <summary>Asynchronously streams rows from the next result set without buffering all rows in memory.</summary>
        public IAsyncEnumerable<T> ReadUnbufferedAsync<T>(CancellationToken cancellationToken = default)
            => new SqlOrmGridUnbufferedQuery<T, FallbackRowOrdinals<T>, FallbackRowMaterializer<T>>(this, cancellationToken);

        /// <summary>Asynchronously reads the first row from the next result set, throwing if empty.</summary>
        public async Task<T> ReadFirstAsync<T>(CancellationToken cancellationToken = default)
            => (await ReadOneAsync<T>(throwIfEmpty: true, throwIfMultiple: false, cancellationToken).ConfigureAwait(false))!;

        /// <summary>Asynchronously reads the first row from the next result set, or <see langword="default"/> if empty.</summary>
        public Task<T?> ReadFirstOrDefaultAsync<T>(CancellationToken cancellationToken = default)
            => ReadOneAsync<T>(throwIfEmpty: false, throwIfMultiple: false, cancellationToken);

        /// <summary>Asynchronously reads the single row from the next result set, throwing if empty or more than one row.</summary>
        public async Task<T> ReadSingleAsync<T>(CancellationToken cancellationToken = default)
            => (await ReadOneAsync<T>(throwIfEmpty: true, throwIfMultiple: true, cancellationToken).ConfigureAwait(false))!;

        /// <summary>Asynchronously reads the single row from the next result set, or <see langword="default"/> if empty, throwing if more than one row.</summary>
        public Task<T?> ReadSingleOrDefaultAsync<T>(CancellationToken cancellationToken = default)
            => ReadOneAsync<T>(throwIfEmpty: false, throwIfMultiple: true, cancellationToken);

        /// <summary>Synchronously reads all rows from the next result set into a <see cref="List{T}"/>.</summary>
        public List<T> Read<T>()
        {
            bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            if (!AdvanceToNextResult())
            {
                return new List<T>();
            }

            var results = new List<T>();
            if (hasMapper && materializer is not null)
            {
                if (_reader.Read())
                {
                    int[] ordinals = materializer.ResolveOrdinals(_reader);
                    do
                    {
                        results.Add(materializer.Read(_reader, ordinals));
                    }
                    while (_reader.Read());
                }
            }
            else
            {
                while (_reader.Read())
                {
                    results.Add(SqlOrmRuntime.ReadScalarFromReader<T>(_reader, 0));
                }
            }

            return results;
        }

        /// <summary>Synchronously reads the first row from the next result set, throwing if empty.</summary>
        public T ReadFirst<T>() => ReadOne<T>(throwIfEmpty: true, throwIfMultiple: false)!;

        /// <summary>Synchronously reads the first row from the next result set, or <see langword="default"/> if empty.</summary>
        public T? ReadFirstOrDefault<T>() => ReadOne<T>(throwIfEmpty: false, throwIfMultiple: false);

        /// <summary>Synchronously reads the single row from the next result set, throwing if empty or more than one row.</summary>
        public T ReadSingle<T>() => ReadOne<T>(throwIfEmpty: true, throwIfMultiple: true)!;

        /// <summary>Synchronously reads the single row from the next result set, or <see langword="default"/> if empty, throwing if more than one row.</summary>
        public T? ReadSingleOrDefault<T>() => ReadOne<T>(throwIfEmpty: false, throwIfMultiple: true);

        /// <summary>Disposes the underlying reader, reads back output parameters, and returns command and connection resources.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SqlConnection? ownerConn = _command.Connection;
            SqlConnection? closeConn = _closeConnection ? ownerConn : null;
            try
            {
                _reader.Dispose();
                _readBack?.Invoke(_command, _param);
            }
            finally
            {
                SqlOrmRuntime.DisposeTvpReaders(_tvpReaders);
                if (ownerConn is not null)
                {
                    SqlOrmRuntime.ReturnCommand(ownerConn, _command);
                }
                else
                {
                    _command.Dispose();
                }

                closeConn?.Close();
            }
        }

        /// <summary>Asynchronously disposes the underlying reader, reads back output parameters, and returns command and connection resources.</summary>
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            SqlConnection? ownerConn = _command.Connection;
            SqlConnection? closeConn = _closeConnection ? ownerConn : null;
            try
            {
                await _reader.DisposeAsync().ConfigureAwait(false);
                _readBack?.Invoke(_command, _param);
            }
            finally
            {
                SqlOrmRuntime.DisposeTvpReaders(_tvpReaders);
                if (ownerConn is not null)
                {
                    SqlOrmRuntime.ReturnCommand(ownerConn, _command);
                }
                else
                {
                    await _command.DisposeAsync().ConfigureAwait(false);
                }

                if (closeConn is not null)
                {
                    await closeConn.CloseAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task<T?> ReadOneAsync<T>(bool throwIfEmpty, bool throwIfMultiple, CancellationToken cancellationToken)
        {
            SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            if (!await AdvanceToNextResultAsync(cancellationToken).ConfigureAwait(false) ||
                !await _reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements.");
                return default;
            }

            T item = ReadSingleRow(materializer);
            if (throwIfMultiple && await _reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Sequence contains more than one element.");
            }

            return item;
        }

        private T? ReadOne<T>(bool throwIfEmpty, bool throwIfMultiple)
        {
            SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? materializer);
            if (!AdvanceToNextResult() || !_reader.Read())
            {
                if (throwIfEmpty) throw new InvalidOperationException("Sequence contains no elements.");
                return default;
            }

            T item = ReadSingleRow(materializer);
            if (throwIfMultiple && _reader.Read())
            {
                throw new InvalidOperationException("Sequence contains more than one element.");
            }

            return item;
        }

        private T ReadSingleRow<T>(ISqlRowMaterializer<T>? materializer) =>
            materializer is not null
                ? materializer.Read(_reader, materializer.ResolveOrdinals(_reader))
                : SqlOrmRuntime.ReadScalarFromReader<T>(_reader, 0);
    }
}
