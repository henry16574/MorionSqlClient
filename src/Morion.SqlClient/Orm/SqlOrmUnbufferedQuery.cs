using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>Empty ordinal marker struct used by scalar and tuple fast materializers.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct SqlOrmNoOrdinals
    {
    }

    /// <summary>Zero-allocation struct materializer contract consumed by fast buffered loops and unbuffered streams.</summary>
    /// <typeparam name="T">The materialized row or scalar type.</typeparam>
    /// <typeparam name="TOrd">The value-type ordinal cache struct.</typeparam>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface ISqlOrmFastMaterializer<T, TOrd> where TOrd : struct
    {
        /// <summary>Resolves column ordinals from <paramref name="accessor"/> once per result set.</summary>
        TOrd ResolveOrdinals(in SqlOrmRowAccessor accessor);

        /// <summary>Materializes the current row using resolved <paramref name="ordinals"/>.</summary>
        T Read(in SqlOrmRowAccessor accessor, in TOrd ordinals);
    }

    /// <summary>Static-friendly parameter binding delegate supporting optional TVP reader tracking without closures.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public delegate void SqlOrmBindHandler<in TParam>(SqlCommand cmd, TParam param, ref List<DbDataReader>? tvpReaders);

    /// <summary>Low-overhead unbuffered <see cref="IAsyncEnumerable{T}"/> + <see cref="IAsyncEnumerator{T}"/> with synchronous buffered row fast-path.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class SqlOrmUnbufferedQuery<T, TParam, TOrd, TMat> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
        where TOrd : struct
        where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
    {
        private readonly SqlConnection _connection;
        private readonly string _sql;
        private readonly TParam _param;
        private readonly SqlTransaction? _transaction;
        private readonly int? _commandTimeout;
        private readonly CommandType? _commandType;
        private readonly bool _expectSlotBinding;
        private readonly SqlOrmBindHandler<TParam>? _bind;
        private readonly Action<SqlCommand, TParam>? _readBack;
        private readonly CommandBehavior _behavior;
        private readonly CancellationToken _ctorCt;

        private int _ownedState;
        private CancellationTokenSource? _linkedCts;
        private CancellationToken _effectiveCt;
        private SqlCommand? _cmd;
        private List<DbDataReader>? _tvpReaders;
        private bool _openedHere;
        private SqlDataReader? _reader;
        private SqlOrmRowAccessor _accessor;
        private TOrd _ordinals;
        private bool _started;
        private bool _completed;
        private bool _readBackDone;
        private bool _faulted;
        private bool _disposed;
        private T _current = default!;

        /// <summary>Initializes a new unbuffered query stream.</summary>
        public SqlOrmUnbufferedQuery(
            SqlConnection connection,
            string sql,
            TParam param,
            SqlTransaction? transaction,
            int? commandTimeout,
            CommandType? commandType,
            bool expectSlotBinding,
            SqlOrmBindHandler<TParam>? bind,
            Action<SqlCommand, TParam>? readBack,
            CommandBehavior behavior = CommandBehavior.SingleResult,
            CancellationToken cancellationToken = default)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _sql = sql ?? throw new ArgumentNullException(nameof(sql));
            _param = param;
            _transaction = transaction;
            _commandTimeout = commandTimeout;
            _commandType = commandType;
            _expectSlotBinding = expectSlotBinding;
            _bind = bind;
            _readBack = readBack;
            _behavior = behavior;
            _ctorCt = cancellationToken;
            _effectiveCt = cancellationToken;
        }

        /// <inheritdoc />
        public T Current => _current;

        /// <inheritdoc />
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _ownedState, 1, 0) != 0)
            {
                var clone = new SqlOrmUnbufferedQuery<T, TParam, TOrd, TMat>(
                    _connection, _sql, _param, _transaction, _commandTimeout, _commandType,
                    _expectSlotBinding, _bind, _readBack, _behavior, _ctorCt);
                return clone.GetAsyncEnumerator(cancellationToken);
            }

            if (cancellationToken.CanBeCanceled)
            {
                if (!_ctorCt.CanBeCanceled || _ctorCt == cancellationToken)
                {
                    _effectiveCt = cancellationToken;
                }
                else
                {
                    _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_ctorCt, cancellationToken);
                    _effectiveCt = _linkedCts.Token;
                }
            }

            return this;
        }

        /// <inheritdoc />
        public ValueTask<bool> MoveNextAsync()
        {
            if (_disposed || _completed || _faulted)
            {
                return new ValueTask<bool>(false);
            }

            if (_effectiveCt.IsCancellationRequested)
            {
                _faulted = true;
                return ValueTask.FromCanceled<bool>(_effectiveCt);
            }

            if (_started)
            {
                try
                {
                    if (_reader!.TryReadRowSyncFast(out bool hasRow))
                    {
                        if (hasRow)
                        {
                            _current = default(TMat)!.Read(in _accessor, in _ordinals);
                            return new ValueTask<bool>(true);
                        }

                        if (_readBack is not null)
                        {
                            return FinishReadBackAsync();
                        }

                        _completed = true;
                        _current = default!;
                        return new ValueTask<bool>(false);
                    }
                }
                catch
                {
                    _faulted = true;
                    throw;
                }

                return MoveNextContinueAsync();
            }

            return MoveNextStartAsync();
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> MoveNextStartAsync()
        {
            try
            {
                _cmd = SqlOrmRuntime.RentCommand(_connection, _sql, _transaction, _commandTimeout, _commandType, _expectSlotBinding);
                if (_bind is not null)
                {
                    _bind(_cmd, _param, ref _tvpReaders);
                }

                if (_connection.State != ConnectionState.Open)
                {
                    _openedHere = await SqlOrmRuntime.EnsureOpenAsync(_connection, _effectiveCt).ConfigureAwait(false);
                }

                if (_cmd.TryStartOrmReaderFast(_behavior, _effectiveCt, out SqlDataReader? fastReader, out ValueTask<bool> readVt, out Task? writeTask, out CancellationTokenRegistration reg, out bool completedSync))
                {
                    if (completedSync)
                    {
                        _reader = fastReader!;
                    }
                    else if (writeTask is not null)
                    {
                        _reader = await _cmd.CompleteOrmReaderAfterWriteInternalAsync(_connection, fastReader!, writeTask, reg).ConfigureAwait(false);
                    }
                    else
                    {
                        bool asyncCountDecremented = false;
                        bool readerReady = false;
                        try
                        {
                            await readVt.ConfigureAwait(false);
                            _reader = _cmd.CompleteOrmReaderAfterReadCore(_connection, ref asyncCountDecremented);
                            readerReady = true;
                            _cmd.FinishOrmReaderCleanup(_connection, reg);
                        }
                        catch
                        {
                            if (!readerReady)
                            {
                                _cmd.AbortOrmReaderOnError(_connection, fastReader!, reg, asyncCountDecremented);
                            }
                            throw;
                        }
                    }
                }
                else
                {
                    _reader = await SqlOrmRuntime.ExecuteOrmReaderAsync(_cmd, _behavior, _effectiveCt).ConfigureAwait(false);
                }
                _accessor = new SqlOrmRowAccessor(_reader);

                if (_effectiveCt.IsCancellationRequested || !_reader.TryReadRowSyncFast(out bool hasRow))
                {
                    hasRow = await _reader.ReadAsync(_effectiveCt).ConfigureAwait(false);
                }

                if (hasRow)
                {
                    _ordinals = default(TMat)!.ResolveOrdinals(in _accessor);
                    _started = true;
                    _current = default(TMat)!.Read(in _accessor, in _ordinals);
                    return true;
                }

                if (_readBack is not null)
                {
                    return await FinishReadBackAsync().ConfigureAwait(false);
                }

                _completed = true;
                _current = default!;
                return false;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> MoveNextContinueAsync()
        {
            try
            {
                if (await _reader!.ReadAsync(_effectiveCt).ConfigureAwait(false))
                {
                    _current = default(TMat)!.Read(in _accessor, in _ordinals);
                    return true;
                }

                if (_readBack is not null)
                {
                    return await FinishReadBackAsync().ConfigureAwait(false);
                }

                _completed = true;
                _current = default!;
                return false;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> FinishReadBackAsync()
        {
            try
            {
                _completed = true;
                _current = default!;
                if (_reader is not null)
                {
                    SqlDataReader r = _reader;
                    _reader = null;
                    try
                    {
                        await r.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        SqlCommand.ReturnOrmInternalReader(_connection, r);
                    }
                }

                if (!_readBackDone && _readBack is not null && _cmd is not null)
                {
                    _readBackDone = true;
                    _readBack(_cmd, _param);
                }

                return false;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _current = default!;

            if (_reader is null && !_openedHere)
            {
                CleanupSyncTail();
                return ValueTask.CompletedTask;
            }

            return DisposeSlowAsync();
        }

        private void CleanupSyncTail()
        {
            SqlOrmRuntime.DisposeTvpReaders(_tvpReaders);
            _tvpReaders = null;

            if (_cmd is not null)
            {
                SqlCommand c = _cmd;
                _cmd = null;
                SqlOrmRuntime.ReturnCommand(_connection, c);
            }

            _linkedCts?.Dispose();
            _linkedCts = null;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask DisposeSlowAsync()
        {
            try
            {
                if (_reader is not null)
                {
                    SqlDataReader r = _reader;
                    _reader = null;
                    try
                    {
                        await r.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        SqlCommand.ReturnOrmInternalReader(_connection, r);
                    }
                }

                if (_started && !_faulted && !_readBackDone && _readBack is not null && _cmd is not null)
                {
                    _readBackDone = true;
                    _readBack(_cmd, _param);
                }
            }
            finally
            {
                CleanupSyncTail();

                if (_openedHere)
                {
                    _openedHere = false;
                    await _connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Low-overhead unbuffered <see cref="IAsyncEnumerable{T}"/> + <see cref="IAsyncEnumerator{T}"/> for <see cref="SqlGridReader"/> result sets.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class SqlOrmGridUnbufferedQuery<T, TOrd, TMat> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
        where TOrd : struct
        where TMat : struct, ISqlOrmFastMaterializer<T, TOrd>
    {
        private readonly SqlGridReader _grid;
        private readonly CancellationToken _ctorCt;
        private int _ownedState;
        private CancellationTokenSource? _linkedCts;
        private CancellationToken _effectiveCt;
        private SqlDataReader? _reader;
        private SqlOrmRowAccessor _accessor;
        private TOrd _ordinals;
        private bool _started;
        private bool _completed;
        private bool _faulted;
        private bool _disposed;
        private T _current = default!;

        /// <summary>Initializes a new unbuffered grid result-set stream.</summary>
        public SqlOrmGridUnbufferedQuery(SqlGridReader grid, CancellationToken cancellationToken = default)
        {
            _grid = grid ?? throw new ArgumentNullException(nameof(grid));
            _ctorCt = cancellationToken;
            _effectiveCt = cancellationToken;
        }

        /// <inheritdoc />
        public T Current => _current;

        /// <inheritdoc />
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _ownedState, 1, 0) != 0)
            {
                return new SqlOrmGridUnbufferedQuery<T, TOrd, TMat>(_grid, _ctorCt).GetAsyncEnumerator(cancellationToken);
            }

            if (cancellationToken.CanBeCanceled)
            {
                if (!_ctorCt.CanBeCanceled || _ctorCt == cancellationToken)
                {
                    _effectiveCt = cancellationToken;
                }
                else
                {
                    _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_ctorCt, cancellationToken);
                    _effectiveCt = _linkedCts.Token;
                }
            }

            return this;
        }

        /// <inheritdoc />
        public ValueTask<bool> MoveNextAsync()
        {
            if (_disposed || _completed || _faulted)
            {
                return new ValueTask<bool>(false);
            }

            if (_effectiveCt.IsCancellationRequested)
            {
                _faulted = true;
                return ValueTask.FromCanceled<bool>(_effectiveCt);
            }

            if (_started)
            {
                try
                {
                    if (_reader!.TryReadRowSyncFast(out bool hasRow))
                    {
                        if (hasRow)
                        {
                            _current = default(TMat)!.Read(in _accessor, in _ordinals);
                            return new ValueTask<bool>(true);
                        }

                        _completed = true;
                        _current = default!;
                        return new ValueTask<bool>(false);
                    }
                }
                catch
                {
                    _faulted = true;
                    throw;
                }

                return MoveNextContinueAsync();
            }

            return MoveNextStartAsync();
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> MoveNextStartAsync()
        {
            try
            {
                if (!await _grid.AdvanceToNextResultAsync(_effectiveCt).ConfigureAwait(false))
                {
                    _completed = true;
                    _current = default!;
                    return false;
                }

                _reader = _grid.GetActiveReader();
                _accessor = new SqlOrmRowAccessor(_reader);

                if (_effectiveCt.IsCancellationRequested || !_reader.TryReadRowSyncFast(out bool hasRow))
                {
                    hasRow = await _reader.ReadAsync(_effectiveCt).ConfigureAwait(false);
                }

                if (hasRow)
                {
                    _ordinals = default(TMat)!.ResolveOrdinals(in _accessor);
                    _started = true;
                    _current = default(TMat)!.Read(in _accessor, in _ordinals);
                    return true;
                }

                _completed = true;
                _current = default!;
                return false;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> MoveNextContinueAsync()
        {
            try
            {
                if (await _reader!.ReadAsync(_effectiveCt).ConfigureAwait(false))
                {
                    _current = default(TMat)!.Read(in _accessor, in _ordinals);
                    return true;
                }

                _completed = true;
                _current = default!;
                return false;
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            _disposed = true;
            _current = default!;
            _linkedCts?.Dispose();
            _linkedCts = null;
            return ValueTask.CompletedTask;
        }
    }

    internal struct FallbackRowOrdinals<T>
    {
        public ISqlRowMaterializer<T>? Materializer;
        public int[]? Ordinals;
    }

    internal readonly struct FallbackRowMaterializer<T> : ISqlOrmFastMaterializer<T, FallbackRowOrdinals<T>>
    {
        public FallbackRowOrdinals<T> ResolveOrdinals(in SqlOrmRowAccessor accessor)
        {
            SqlOrmRuntime.TryReadWithMapperOrScalar<T>(out ISqlRowMaterializer<T>? m);
            return new FallbackRowOrdinals<T> { Materializer = m, Ordinals = m?.ResolveOrdinals(accessor.Reader) };
        }

        public T Read(in SqlOrmRowAccessor accessor, in FallbackRowOrdinals<T> ordinals) =>
            ordinals.Materializer is not null
                ? ordinals.Materializer.Read(accessor.Reader, ordinals.Ordinals!)
                : SqlOrmRuntime.ReadScalarFromReader<T>(accessor.Reader, 0);
    }
}
