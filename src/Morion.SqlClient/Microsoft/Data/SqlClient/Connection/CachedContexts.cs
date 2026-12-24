// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;

#nullable enable

namespace Microsoft.Data.SqlClient.Connection
{
    /// <summary>
    /// Provides thread-safe caching and sharing of asynchronous call contexts between objects
    /// within a single SQL connection context.
    /// </summary>
    /// <remarks>
    /// This internal class manages reusable context objects for various asynchronous operations
    /// such as ExecuteNonQueryAsync, ExecuteReaderAsync, etc, performed on a connection, enabling
    /// efficient reuse and reducing allocations.
    ///
    /// Thread safety is ensured via interlocked operations, allowing concurrent access and
    /// updates without explicit locking. All accessors and mutators are designed to be safe for
    /// use by multiple threads.
    ///
    /// Intended for internal use by connection management infrastructure.
    /// </remarks>
    internal sealed class CachedContexts
    {
        #region Fields

        /// <summary>
        /// Single-slot cached <see cref="WeakReference{T}"/> for <see cref="SqlInternalTransaction"/> parent tracking.
        /// </summary>
        private WeakReference<SqlTransaction>? _transactionParentRef;

        /// <summary>
        /// Stores reusable context for ExecuteNonQueryAsync invocations.
        /// </summary>
        private SqlCommand.ExecuteNonQueryAsyncCallContext? _commandExecuteNonQueryAsyncContext;

        /// <summary>
        /// Stores reusable context for ExecuteReaderAsync invocations.
        /// </summary>
        private SqlCommand.ExecuteReaderAsyncCallContext? _commandExecuteReaderAsyncContext;

        /// <summary>
        /// Stores reusable context for ExecuteXmlReaderAsync invocations.
        /// </summary>
        private SqlCommand.ExecuteXmlReaderAsyncCallContext? _commandExecuteXmlReaderAsyncContext;

        /// <summary>
        /// Stores reusable context for IsDBNullAsync invocations.
        /// </summary>
        private SqlDataReader.IsDBNullAsyncCallContext? _dataReaderIsDbNullContext;

        /// <summary>
        /// Stores reusable context for NextResultAsync invocations.
        /// </summary>
        private SqlDataReader.HasNextResultAsyncCallContext? _dataReaderNextResultContext;

        /// <summary>
        /// Stores reusable context for ReadAsync invocations.
        /// </summary>
        private SqlDataReader.ReadAsyncCallContext? _dataReaderReadAsyncContext;

        /// <summary>
        /// Stores a data reader snapshot.
        /// </summary>
        private SqlDataReader.Snapshot? _dataReaderSnapshot;

        internal const int MaxPooledBufferColumns = 64;

        /// <summary>
        /// Stores the connection-scoped 1-slot ORM command and parameter pool.
        /// </summary>
        private OrmCommandCache? _ormCommandCache;

        private SqlBuffer[]? _dataReaderBuffers0;
        private SqlBuffer[]? _dataReaderBuffers1;

        private SqlDataReader? _internalReaderSlot;
        private SqlCommand.AsyncState? _commandAsyncStateSlot;
        private SqlCommand? _batchCommandSlot;

        internal SqlDataReader? TakeInternalReader() =>
            Interlocked.Exchange(ref _internalReaderSlot, null);

        internal void ReturnInternalReader(SqlDataReader reader)
        {
            if (reader is not null)
            {
                Interlocked.CompareExchange(ref _internalReaderSlot, reader, null);
            }
        }

        internal SqlCommand.AsyncState? TakeCommandAsyncState() =>
            Interlocked.Exchange(ref _commandAsyncStateSlot, null);

        internal void ReturnCommandAsyncState(SqlCommand.AsyncState state)
        {
            if (state is not null)
            {
                Interlocked.CompareExchange(ref _commandAsyncStateSlot, state, null);
            }
        }

        internal SqlCommand? TakeBatchCommand() =>
            Interlocked.Exchange(ref _batchCommandSlot, null);

        internal void ReturnBatchCommand(SqlCommand cmd)
        {
            if (cmd is not null)
            {
                Interlocked.CompareExchange(ref _batchCommandSlot, cmd, null);
            }
        }

        internal const int MaxPooledRpcs = 64;
        private readonly Lock _rpcPoolLock = new();
        private Microsoft.Data.SqlClient.Parser._SqlRPC?[]? _rpcPool;
        private int _rpcPoolCount;

        internal Microsoft.Data.SqlClient.Parser._SqlRPC RentSqlRpc()
        {
            Microsoft.Data.SqlClient.Parser._SqlRPC?[]? pool = Volatile.Read(ref _rpcPool);
            if (pool is not null)
            {
                lock (_rpcPoolLock)
                {
                    if (_rpcPoolCount > 0)
                    {
                        int idx = --_rpcPoolCount;
                        Microsoft.Data.SqlClient.Parser._SqlRPC? rpc = pool[idx];
                        pool[idx] = null;
                        if (rpc is not null)
                        {
                            return rpc;
                        }
                    }
                }
            }

            return new Microsoft.Data.SqlClient.Parser._SqlRPC();
        }

        internal void ReturnSqlRpc(Microsoft.Data.SqlClient.Parser._SqlRPC rpc)
        {
            if (rpc is null)
            {
                return;
            }

            rpc.ResetForPool();
            Microsoft.Data.SqlClient.Parser._SqlRPC?[]? pool = Volatile.Read(ref _rpcPool);
            if (pool is null)
            {
                pool = new Microsoft.Data.SqlClient.Parser._SqlRPC?[MaxPooledRpcs];
                pool = Interlocked.CompareExchange(ref _rpcPool, pool, null) ?? pool;
            }

            lock (_rpcPoolLock)
            {
                if (_rpcPoolCount < pool.Length)
                {
                    pool[_rpcPoolCount++] = rpc;
                }
            }
        }

        internal OrmCommandCache OrmCommandCache =>
            _ormCommandCache ?? InitOrmCommandCache();

        internal SqlBuffer[]? TakeDataReaderBuffers(int columnCount)
        {
            SqlBuffer[]? slot0 = Volatile.Read(ref _dataReaderBuffers0);
            if (slot0 is not null && slot0.Length == columnCount)
            {
                slot0 = Interlocked.Exchange(ref _dataReaderBuffers0, null);
                if (slot0 is not null)
                {
                    if (slot0.Length == columnCount)
                    {
                        return slot0;
                    }
                    TrySetDataReaderBuffers(slot0);
                }
            }

            SqlBuffer[]? slot1 = Volatile.Read(ref _dataReaderBuffers1);
            if (slot1 is not null && slot1.Length == columnCount)
            {
                slot1 = Interlocked.Exchange(ref _dataReaderBuffers1, null);
                if (slot1 is not null)
                {
                    if (slot1.Length == columnCount)
                    {
                        return slot1;
                    }
                    TrySetDataReaderBuffers(slot1);
                }
            }

            return null;
        }

        internal bool TrySetDataReaderBuffers(SqlBuffer[] value)
        {
            if (value is null || value.Length == 0 || value.Length > MaxPooledBufferColumns)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _dataReaderBuffers0, value, null) is null)
            {
                return true;
            }

            if (Interlocked.CompareExchange(ref _dataReaderBuffers1, value, null) is null)
            {
                return true;
            }

            SqlBuffer[]? slot0 = Volatile.Read(ref _dataReaderBuffers0);
            SqlBuffer[]? slot1 = Volatile.Read(ref _dataReaderBuffers1);
            if ((slot0 is null || slot0.Length != value.Length) && (slot1 is null || slot1.Length != value.Length))
            {
                Interlocked.Exchange(ref _dataReaderBuffers1, value);
                return true;
            }

            return false;
        }

        private OrmCommandCache InitOrmCommandCache() =>
            Interlocked.CompareExchange(ref _ormCommandCache, new OrmCommandCache(), null) ?? _ormCommandCache!;

        #endregion

        #region Access Methods

        /// <summary>
        /// Removes and returns the cached ExecuteNonQueryAsync context.
        /// </summary>
        /// <returns>The previously cached context or null when empty.</returns>
        internal SqlCommand.ExecuteNonQueryAsyncCallContext? TakeCommandExecuteNonQueryAsyncContext() =>
            Interlocked.Exchange(ref _commandExecuteNonQueryAsyncContext, null);

        /// <summary>
        /// Removes and returns the cached ExecuteReaderAsync context.
        /// </summary>
        /// <returns>The previously cached context or null when empty.</returns>
        internal SqlCommand.ExecuteReaderAsyncCallContext? TakeCommandExecuteReaderAsyncContext() =>
            Interlocked.Exchange(ref _commandExecuteReaderAsyncContext, null);

        /// <summary>
        /// Removes and returns the cached ExecuteXmlReaderAsync context.
        /// </summary>
        /// <returns>The previously cached context or null when empty.</returns>
        internal SqlCommand.ExecuteXmlReaderAsyncCallContext? TakeCommandExecuteXmlReaderAsyncContext() =>
            Interlocked.Exchange(ref _commandExecuteXmlReaderAsyncContext, null);

        /// <summary>
        /// Removes and returns the cached ReadAsync context.
        /// </summary>
        /// <returns>The previously cached context or null when empty.</returns>
        internal SqlDataReader.ReadAsyncCallContext? TakeDataReaderReadAsyncContext() =>
            Interlocked.Exchange(ref _dataReaderReadAsyncContext, null);

        /// <summary>
        /// Removes and returns the cached IsDBNullAsync context.
        /// </summary>
        /// <returns>The previously cached context or null when empty.</returns>
        internal SqlDataReader.IsDBNullAsyncCallContext? TakeDataReaderIsDbNullContext() =>
            Interlocked.Exchange(ref _dataReaderIsDbNullContext, null);

        /// <summary>
        /// Removes and returns the cached NextResultAsync context.
        /// </summary>
        /// <returns>The previously cached context or null when empty.</returns>
        internal SqlDataReader.HasNextResultAsyncCallContext? TakeDataReaderNextResultContext() =>
            Interlocked.Exchange(ref _dataReaderNextResultContext, null);

        /// <summary>
        /// Removes and returns the cached data reader snapshot.
        /// </summary>
        /// <returns>The previously cached snapshot or null when empty.</returns>
        internal SqlDataReader.Snapshot? TakeDataReaderSnapshot() =>
            Interlocked.Exchange(ref _dataReaderSnapshot, null);

        /// <summary>
        /// Attempts to cache the provided ExecuteNonQueryAsync context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the context is cached; false if an existing value is preserved.
        /// </returns>
        internal bool TrySetCommandExecuteNonQueryAsyncContext(SqlCommand.ExecuteNonQueryAsyncCallContext value) =>
            TrySetContext(value, ref _commandExecuteNonQueryAsyncContext);

        /// <summary>
        /// Attempts to cache the provided ExecuteReaderAsync context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the context is cached; false if an existing value is preserved.
        /// </returns>
        internal bool TrySetCommandExecuteReaderAsyncContext(SqlCommand.ExecuteReaderAsyncCallContext value) =>
            TrySetContext(value, ref _commandExecuteReaderAsyncContext);

        /// <summary>
        /// Attempts to cache the provided ExecuteXmlReaderAsync context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the context is cached; false if an existing value is preserved.
        /// </returns>
        internal bool TrySetCommandExecuteXmlReaderAsyncContext(SqlCommand.ExecuteXmlReaderAsyncCallContext value) =>
            TrySetContext(value, ref _commandExecuteXmlReaderAsyncContext);

        /// <summary>
        /// Attempts to cache the provided ReadAsync context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the context is cached; false if an existing value is preserved.
        /// </returns>
        internal bool TrySetDataReaderReadAsyncContext(SqlDataReader.ReadAsyncCallContext value) =>
            TrySetContext(value, ref _dataReaderReadAsyncContext);

        /// <summary>
        /// Attempts to cache the provided IsDBNullAsync context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the context is cached; false if an existing value is preserved.
        /// </returns>
        internal bool TrySetDataReaderIsDbNullContext(SqlDataReader.IsDBNullAsyncCallContext value) =>
            TrySetContext(value, ref _dataReaderIsDbNullContext);

        /// <summary>
        /// Attempts to cache the provided NextResultAsync context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the context is cached; false if an existing value is preserved.
        /// </returns>
        internal bool TrySetDataReaderNextResultContext(SqlDataReader.HasNextResultAsyncCallContext value) =>
            TrySetContext(value, ref _dataReaderNextResultContext);

        /// <summary>
        /// Attempts to cache the provided data reader snapshot context.
        /// </summary>
        /// <param name="value">Context instance to store.</param>
        /// <returns>
        /// True when the snapshot is cached; false if an existing snapshot is preserved.
        /// </returns>
        internal bool TrySetDataReaderSnapshot(SqlDataReader.Snapshot value) =>
            TrySetContext(value, ref _dataReaderSnapshot);

        #endregion

        /// <summary>
        /// Borrows a reusable <see cref="WeakReference{T}"/> targeting <paramref name="target"/>.
        /// </summary>
        internal WeakReference<SqlTransaction> TakeTransactionParentRef(SqlTransaction target)
        {
            WeakReference<SqlTransaction>? weakRef = Interlocked.Exchange(ref _transactionParentRef, null);
            if (weakRef is not null)
            {
                weakRef.SetTarget(target);
                return weakRef;
            }
            return new WeakReference<SqlTransaction>(target);
        }

        /// <summary>
        /// Clears and returns a <see cref="WeakReference{T}"/> to the single-slot cache.
        /// </summary>
        internal void ReturnTransactionParentRef(WeakReference<SqlTransaction> weakRef)
        {
            weakRef.SetTarget(null!);
            Interlocked.CompareExchange(ref _transactionParentRef, weakRef, null);
        }

        private static bool TrySetContext<TContext>(TContext value, ref TContext? location)
            where TContext : class
        {
            if (value is null)
            {
                throw new ArgumentNullException(nameof(value));
            }

            return Interlocked.CompareExchange(ref location, value, null) is null;
        }
    }
}
