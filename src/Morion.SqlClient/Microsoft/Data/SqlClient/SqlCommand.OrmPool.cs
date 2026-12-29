// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        private string? _cachedParamList;
        private SqlParameterCollection? _cachedParamListCollection;
        private int _cachedParamListStructureVersion;
        private int[]? _cachedParamListMetaVersions;
        private int _cachedMetaVer0, _cachedMetaVer1, _cachedMetaVer2, _cachedMetaVer3;
        private int[]? _cachedParamListVectorShapes;
        private CommandType _cachedParamListCommandType;
        private bool _cachedParamListIncludeReturnValue;
        private int _inOrmPool;

        internal bool TryMarkEnteredOrmPool() => System.Threading.Interlocked.Exchange(ref _inOrmPool, 1) == 0;

        internal void MarkExitedOrmPool() => System.Threading.Volatile.Write(ref _inOrmPool, 0);

        internal static SqlCommand RentOrmCommand(
            SqlConnection connection, string sql, SqlTransaction? transaction, int? commandTimeout, CommandType? commandType) =>
            SqlConnection.RentOrmCommand(connection, sql, transaction, commandTimeout, commandType);

        internal static void ReturnOrmCommand(SqlConnection connection, SqlCommand command) =>
            SqlConnection.ReturnOrmCommand(connection, command);

        internal static SqlParameter BindOrmPrimitiveSlot(
            SqlCommand cmd, int slotIndex, string name, SqlDbType dbType,
            byte precision, byte scale, bool hasScale, ParameterDirection direction, out bool isNew)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            string normalizedName = name[0] == '@' ? name : "@" + name;

            SqlParameterCollection parameters = cmd.Parameters;
            int count = parameters.Count;
            if ((uint)slotIndex > (uint)count)
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex));
            }

            OrmCommandCache? cache = cmd._activeConnection?.GetOrmCommandCache();
            if (slotIndex < count)
            {
                SqlParameter existing = parameters.InternalGet(slotIndex);
                if (existing.IsOrmPooled)
                {
                    if (existing.MatchesOrmSlot(normalizedName, dbType, direction, size: 0, precision, scale, hasScale, typeName: null))
                    {
                        isNew = false;
                        return existing;
                    }

                    existing.ReconfigureOrmSlotHeader(normalizedName, dbType, direction, size: 0, precision, scale, hasScale, typeName: null);
                    isNew = false;
                    return existing;
                }

                SqlParameter replacement = cache?.RentParameter() ?? new SqlParameter { IsOrmPooled = true };
                replacement.ReconfigureOrmSlotHeader(normalizedName, dbType, direction, size: 0, precision, scale, hasScale, typeName: null);
                SqlParameter oldParam = parameters.ReplaceOrmSlotFast(slotIndex, replacement);
                if (oldParam.IsValidForOrmReuse())
                {
                    cache?.TryPushParameter(oldParam);
                }
                isNew = true;
                return replacement;
            }

            SqlParameter added = cache?.RentParameter() ?? new SqlParameter { IsOrmPooled = true };
            added.ReconfigureOrmSlotHeader(normalizedName, dbType, direction, size: 0, precision, scale, hasScale, typeName: null);
            parameters.AddOrmSlotFast(added);
            isNew = true;
            return added;
        }

        internal static SqlParameter BindOrmParam(
            SqlCommand cmd, int slotIndex, string name, SqlDbType dbType, object? value, ParameterDirection direction = ParameterDirection.Input) =>
            BindOrmParamCore(cmd, slotIndex, name, dbType, value, size: 0, precision: 0, scale: 0, hasScale: false, direction, typeName: null, isUdt: false);

        internal static SqlParameter BindOrmParam(
            SqlCommand cmd, int slotIndex, string name, SqlDbType dbType, object? value, int size, ParameterDirection direction = ParameterDirection.Input) =>
            BindOrmParamCore(cmd, slotIndex, name, dbType, value, size: size, precision: 0, scale: 0, hasScale: false, direction, typeName: null, isUdt: false);

        internal static SqlParameter BindOrmDecimalParam(
            SqlCommand cmd, int slotIndex, string name, object? value, byte precision = 0, byte scale = 0, ParameterDirection direction = ParameterDirection.Input, bool hasScale = false) =>
            BindOrmParamCore(cmd, slotIndex, name, SqlDbType.Decimal, value, size: 0, precision: precision, scale: scale, hasScale: hasScale || scale > 0, direction, typeName: null, isUdt: false);

        internal static SqlParameter BindOrmTypedParam(
            SqlCommand cmd, int slotIndex, string name, SqlDbType dbType, object? value, int size = -1, byte precision = 0, byte scale = 0, ParameterDirection direction = ParameterDirection.Input, string? typeName = null, bool hasScale = false)
        {
            int effectiveSize = size >= 0
                ? size
                : (size == -1 && dbType is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.VarBinary ? -1 : 0);
            bool isUdt = dbType == SqlDbType.Udt;
            string? resolvedTypeName = string.IsNullOrEmpty(typeName) ? null : typeName;
            return BindOrmParamCore(cmd, slotIndex, name, dbType, value, effectiveSize, precision, scale, hasScale: hasScale || scale > 0, direction, resolvedTypeName, isUdt);
        }

        internal static SqlParameter BindOrmDynamicSlot(
            SqlCommand cmd, int slotIndex, string name, SqlDbType dbType, object? value,
            int size, byte precision, byte scale, bool hasScale, ParameterDirection direction, string? typeName)
        {
            bool isUdt = dbType == SqlDbType.Udt;
            string? resolvedTypeName = string.IsNullOrEmpty(typeName) ? null : typeName;
            return BindOrmParamCore(cmd, slotIndex, name, dbType, value, size, precision, scale, hasScale, direction, resolvedTypeName, isUdt);
        }

        internal static void TrimOrmParameters(SqlCommand cmd, int boundCount)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            if (boundCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(boundCount));
            }

            SqlParameterCollection? parameters = cmd._parameters;
            if (parameters is null)
            {
                return;
            }

            int count = parameters.Count;
            if (count <= boundCount)
            {
                return;
            }

            OrmCommandCache? cache = cmd._activeConnection?.GetOrmCommandCacheOrNull();
            for (int i = count - 1; i >= boundCount; i--)
            {
                SqlParameter param = parameters.InternalGet(i);
                parameters.RemoveAtOrmFast(i);
                if (param.IsValidForOrmReuse() && cache is not null)
                {
                    cache.TryPushParameter(param);
                }
                else
                {
                    param.ResetParent();
                }
            }
            parameters.NotifyOrmStructureChanged();
        }

        private static SqlParameter BindOrmParamCore(
            SqlCommand cmd, int slotIndex, string name, SqlDbType dbType, object? value,
            int size, byte precision, byte scale, bool hasScale, ParameterDirection direction, string? typeName, bool isUdt)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            string normalizedName = name[0] == '@' ? name : "@" + name;

            SqlParameterCollection parameters = cmd.Parameters;
            int count = parameters.Count;
            if ((uint)slotIndex > (uint)count)
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex));
            }

            bool allowReuse = dbType is not SqlDbType.Structured and not SqlDbType.Udt;
            OrmCommandCache? cache = cmd._activeConnection?.GetOrmCommandCache();

            if (slotIndex < count)
            {
                SqlParameter existing = parameters.InternalGet(slotIndex);
                if (allowReuse && existing.IsOrmPooled)
                {
                    if (existing.MatchesOrmSlot(normalizedName, dbType, direction, size, precision, scale, hasScale, typeName))
                    {
                        existing.SetOrmValueFast(value);
                        return existing;
                    }

                    existing.ReconfigureOrmSlot(normalizedName, dbType, value, direction, size, precision, scale, hasScale, typeName, isUdt: false);
                    return existing;
                }

                SqlParameter replacement = allowReuse
                    ? (cache?.RentParameter() ?? new SqlParameter { IsOrmPooled = true })
                    : new SqlParameter { IsOrmPooled = false };
                replacement.ReconfigureOrmSlot(normalizedName, dbType, value, direction, size, precision, scale, hasScale, typeName, isUdt);

                SqlParameter oldParam = parameters.ReplaceOrmSlotFast(slotIndex, replacement);
                if (oldParam.IsValidForOrmReuse())
                {
                    cache?.TryPushParameter(oldParam);
                }
                return replacement;
            }

            SqlParameter added = allowReuse
                ? (cache?.RentParameter() ?? new SqlParameter { IsOrmPooled = true })
                : new SqlParameter { IsOrmPooled = false };
            added.ReconfigureOrmSlot(normalizedName, dbType, value, direction, size, precision, scale, hasScale, typeName, isUdt);
            parameters.AddOrmSlotFast(added);
            return added;
        }

        internal void InitializeNewForOrm(
            SqlConnection connection, string sql, SqlTransaction? transaction, int? commandTimeout, CommandType? commandType)
        {
            if (commandTimeout.HasValue && commandTimeout.Value < 0)
            {
                throw ADP.InvalidCommandTimeout(commandTimeout.Value);
            }
            _activeConnection = connection;
            _commandText = sql;
            _transaction = transaction;
            if (commandTimeout.HasValue)
            {
                _commandTimeout = commandTimeout.Value;
            }
            if (commandType.HasValue && commandType.Value != CommandType.Text)
            {
                ValidateAndSetOrmCommandType(commandType.Value);
            }
        }

        internal void PrepareForOrmRent(
            SqlConnection connection, string sql, SqlTransaction? transaction, int? commandTimeout, CommandType? commandType)
        {
            _activeConnection = connection;
            if (!string.Equals(_commandText, sql, StringComparison.Ordinal))
            {
                _commandText = sql;
                _cachedMetaData = null;
            }

            CommandType targetType = commandType ?? CommandType.Text;
            if (CommandType != targetType)
            {
                ValidateAndSetOrmCommandType(targetType);
            }

            if (commandTimeout.HasValue)
            {
                if (commandTimeout.Value < 0)
                {
                    throw ADP.InvalidCommandTimeout(commandTimeout.Value);
                }
                _commandTimeout = commandTimeout.Value;
            }
            else
            {
                _commandTimeout = null;
            }

            _transaction = transaction;
            _pendingCancel = false;
            _rowsAffected = -1;
        }

        internal bool CanReturnToOrmPool() =>
            _stateObj is null &&
            !_batchRPCMode &&
            !_asyncReadStagePending &&
            _execType == EXECTYPE.UNPREPARED &&
            !_inPrepare &&
            (_reconnectionCompletionSource is null || _reconnectionCompletionSource.Task.IsCompleted) &&
            (_reconnectionGate is null || _reconnectionGate.Completion.Task.IsCompleted) &&
            _statementCompletedEventHandler is null &&
            (_cachedAsyncState is null || !_cachedAsyncState.PendingAsyncOperation);

        private const int MaxRetainedParamListMetadataArrayLength = 64;

        internal void ResetForOrmReturn(OrmCommandCache cache)
        {
            _activeConnection = null;
            _transaction = null;
            _cachedMetaData = null;
            _cachedAsyncState?.ResetAsyncState();
            _rowsAffected = -1;
            _pendingCancel = false;
            _reconnectionCompletionSource = null;
            _reconnectionGate = null;
            _commandTimeout = null;
            _commandType = 0;
            _designTimeInvisible = false;
            _retryLogicProvider = null;
            _updatedRowSource = UpdateRowSource.Both;
            EnableOptimizedParameterBinding = false;

            if (_cachedParamListMetaVersions is { Length: > MaxRetainedParamListMetadataArrayLength })
            {
                _cachedParamListMetaVersions = null;
                _cachedParamList = null;
            }
            if (_cachedParamListVectorShapes is { Length: > MaxRetainedParamListMetadataArrayLength })
            {
                _cachedParamListVectorShapes = null;
                _cachedParamList = null;
            }

            _SqlRPC? rpc = _rpcArrayOf1?[0];
            if (rpc is not null)
            {
                rpc.ResetForPool();
            }

            SqlParameterCollection? parameters = _parameters;
            if (parameters is null || parameters.Count == 0)
            {
                return;
            }

            int count = parameters.Count;
            int kept = 0;
            bool modified = false;

            for (int i = 0; i < count; i++)
            {
                SqlParameter p = parameters.InternalGet(i);
                if (p.IsValidForOrmReuse())
                {
                    if (kept < OrmCommandCache.MaxCommandRetainedParameters)
                    {
                        p.ClearValueForOrmReturn();
                        if (kept != i)
                        {
                            parameters.SetOrmSlotRaw(kept, p);
                        }
                        kept++;
                    }
                    else
                    {
                        cache.TryPushParameter(p);
                        modified = true;
                    }
                }
                else
                {
                    p.ResetParent();
                    modified = true;
                }
            }

            if (kept < count)
            {
                parameters.TruncateOrmSlots(kept);
                modified = true;
            }

            if (modified)
            {
                parameters.NotifyOrmStructureChanged();
            }
        }

        internal void DrainOrmParametersToPool(OrmCommandCache cache)
        {
            SqlParameterCollection? parameters = _parameters;
            if (parameters is null || parameters.Count == 0)
            {
                return;
            }

            int count = parameters.Count;
            for (int i = count - 1; i >= 0; i--)
            {
                SqlParameter p = parameters.InternalGet(i);
                if (p.IsValidForOrmReuse())
                {
                    cache.TryPushParameter(p);
                }
                else
                {
                    p.ResetParent();
                }
            }
            parameters.ClearOrmFast();
            parameters.NotifyOrmStructureChanged();
        }

        internal void DetachNonPooledParametersOnDrop()
        {
            if (System.Threading.Volatile.Read(ref _inOrmPool) != 0)
            {
                return;
            }

            SqlParameterCollection? parameters = _parameters;
            if (parameters is null || parameters.Count == 0)
            {
                return;
            }

            int count = parameters.Count;
            for (int i = count - 1; i >= 0; i--)
            {
                parameters.InternalGet(i).ResetParent();
            }

            if (_stateObj is null && (_cachedAsyncState is null || !_cachedAsyncState.PendingAsyncOperation))
            {
                parameters.ClearOrmFast();
                parameters.NotifyOrmStructureChanged();
            }
        }

        private void ValidateAndSetOrmCommandType(CommandType value)
        {
            switch (value)
            {
                case CommandType.Text:
                case CommandType.StoredProcedure:
                    _cachedMetaData = null;
                    _commandType = value;
                    break;
                case CommandType.TableDirect:
                    throw SQL.NotSupportedCommandType(value);
                default:
                    throw ADP.InvalidCommandType(value);
            }
        }

        private const int MaxSingleFixedParamListCacheEntries = 256;
        private const int MaxHomogeneousIndexedParamListCacheEntries = 128;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Name, SqlDbType DbType), string> s_singleFixedParamListCache = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string FirstName, SqlDbType DbType, int Count), string> s_homogeneousIndexedParamListCache = new();
        private static int s_singleFixedParamListCacheCount;
        private static int s_homogeneousIndexedParamListCacheCount;

        private static void TryCacheSingleFixedParamList((string Name, SqlDbType DbType) key, string builtParamList)
        {
            if (System.Threading.Volatile.Read(ref s_singleFixedParamListCacheCount) < MaxSingleFixedParamListCacheEntries &&
                s_singleFixedParamListCache.TryAdd(key, builtParamList))
            {
                System.Threading.Interlocked.Increment(ref s_singleFixedParamListCacheCount);
            }
        }

        private static void TryCacheHomogeneousIndexedParamList((string FirstName, SqlDbType DbType, int Count) key, string builtParamList)
        {
            if (System.Threading.Volatile.Read(ref s_homogeneousIndexedParamListCacheCount) < MaxHomogeneousIndexedParamListCacheEntries &&
                s_homogeneousIndexedParamListCache.TryAdd(key, builtParamList))
            {
                System.Threading.Interlocked.Increment(ref s_homogeneousIndexedParamListCacheCount);
            }
        }

        private static bool IsFixedCacheableDbType(SqlDbType dbType) =>
            dbType is SqlDbType.Int or SqlDbType.BigInt or SqlDbType.SmallInt or SqlDbType.TinyInt
                or SqlDbType.Bit or SqlDbType.Float or SqlDbType.Real or SqlDbType.UniqueIdentifier
                or SqlDbType.DateTime or SqlDbType.SmallDateTime or SqlDbType.Date or SqlDbType.Money or SqlDbType.SmallMoney;

        private static bool IsSingleFixedParamCacheEligible(SqlParameterCollection parameters, bool includeReturnValue, out SqlParameter singleParam)
        {
            if (parameters.Count == 1 && !includeReturnValue)
            {
                SqlParameter p = parameters.InternalGet(0);
                if (p.Direction == ParameterDirection.Input &&
                    !string.IsNullOrEmpty(p.ParameterName) &&
                    p.ParameterName[0] == '@' &&
                    IsFixedCacheableDbType(p.SqlDbType))
                {
                    singleParam = p;
                    return true;
                }
            }

            singleParam = null!;
            return false;
        }

        private static bool TryMatchHomogeneousIndexedFixedParams(
            SqlParameterCollection parameters, bool includeReturnValue, out string firstName, out SqlDbType dbType)
        {
            int count = parameters.Count;
            if (count >= 2 && count <= 512 && !includeReturnValue)
            {
                SqlParameter p0 = parameters.InternalGet(0);
                string n0 = p0.ParameterName;
                if (p0.Direction == ParameterDirection.Input &&
                    IsFixedCacheableDbType(p0.SqlDbType) &&
                    !string.IsNullOrEmpty(n0) &&
                    n0.Length >= 3 &&
                    n0[0] == '@' &&
                    n0[^2] == '_' &&
                    n0[^1] == '0')
                {
                    SqlDbType expectedType = p0.SqlDbType;
                    int prefixLen = n0.Length - 2;
                    ReadOnlySpan<char> prefix = n0.AsSpan(0, prefixLen);
                    Span<char> numBuf = stackalloc char[16];
                    bool allMatch = true;
                    for (int i = 1; i < count; i++)
                    {
                        SqlParameter p = parameters.InternalGet(i);
                        string name = p.ParameterName;
                        if (p.Direction != ParameterDirection.Input ||
                            p.SqlDbType != expectedType ||
                            string.IsNullOrEmpty(name) ||
                            name.Length <= prefixLen + 1 ||
                            name[prefixLen] != '_' ||
                            !name.AsSpan(0, prefixLen).SequenceEqual(prefix) ||
                            !i.TryFormat(numBuf, out int numLen, provider: System.Globalization.CultureInfo.InvariantCulture) ||
                            !name.AsSpan(prefixLen + 1).SequenceEqual(numBuf.Slice(0, numLen)))
                        {
                            allMatch = false;
                            break;
                        }
                    }

                    if (allMatch)
                    {
                        firstName = n0;
                        dbType = expectedType;
                        return true;
                    }
                }
            }

            firstName = null!;
            dbType = default;
            return false;
        }

        private bool TryGetCachedParamList(
            SqlParameterCollection parameters, bool includeReturnValue, [NotNullWhen(true)] out string? cachedParamList)
        {
            string? cached = _cachedParamList;
            if (cached is null ||
                !ReferenceEquals(_cachedParamListCollection, parameters) ||
                _cachedParamListCommandType != CommandType ||
                _cachedParamListIncludeReturnValue != includeReturnValue ||
                _cachedParamListStructureVersion != parameters.StructureVersion)
            {
                cachedParamList = null;
                return false;
            }

            int count = parameters.Count;
            int[]? metaVersions = _cachedParamListMetaVersions;
            int[]? vectorShapes = _cachedParamListVectorShapes;
            if (count > 4 && (metaVersions is null || metaVersions.Length < count))
            {
                cachedParamList = null;
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                SqlParameter p = parameters.InternalGet(i);
                int expectedMetaVer = i switch
                {
                    0 => _cachedMetaVer0,
                    1 => _cachedMetaVer1,
                    2 => _cachedMetaVer2,
                    3 => _cachedMetaVer3,
                    _ => metaVersions![i]
                };
                if (p.MetadataVersion != expectedMetaVer || !p.IsParamListStateStable())
                {
                    cachedParamList = null;
                    return false;
                }

                if (p.SqlDbType == SqlDbTypeExtensions.Vector)
                {
                    int shape = p.Value is ISqlVector vec ? ((vec.ElementType << 16) | (vec.Length & 0xFFFF)) : -1;
                    if (vectorShapes is null || vectorShapes.Length <= i || vectorShapes[i] != shape)
                    {
                        cachedParamList = null;
                        return false;
                    }
                }
            }

            cachedParamList = cached;
            return true;
        }

        private void InvalidateParamListCache()
        {
            _cachedParamList = null;
            _cachedParamListVectorShapes = null;
        }

        private void CacheParamList(SqlParameterCollection parameters, bool includeReturnValue, string builtParamList, bool allowCache = true)
        {
            if (!allowCache)
            {
                InvalidateParamListCache();
                return;
            }

            int count = parameters.Count;
            bool hasVector = false;
            for (int i = 0; i < count; i++)
            {
                SqlParameter p = parameters.InternalGet(i);
                if (!p.IsParamListStateStable())
                {
                    InvalidateParamListCache();
                    return;
                }
                if (p.SqlDbType == SqlDbTypeExtensions.Vector)
                {
                    hasVector = true;
                }
            }

            if (count > 4 && (_cachedParamListMetaVersions is null || _cachedParamListMetaVersions.Length < count))
            {
                _cachedParamListMetaVersions = new int[count];
            }

            for (int i = 0; i < count; i++)
            {
                SqlParameter p = parameters.InternalGet(i);
                int mv = p.MetadataVersion;
                switch (i)
                {
                    case 0: _cachedMetaVer0 = mv; break;
                    case 1: _cachedMetaVer1 = mv; break;
                    case 2: _cachedMetaVer2 = mv; break;
                    case 3: _cachedMetaVer3 = mv; break;
                    default: _cachedParamListMetaVersions![i] = mv; break;
                }
            }

            if (hasVector)
            {
                if (_cachedParamListVectorShapes is null || _cachedParamListVectorShapes.Length < count)
                {
                    _cachedParamListVectorShapes = new int[count];
                }
                for (int i = 0; i < count; i++)
                {
                    SqlParameter p = parameters.InternalGet(i);
                    _cachedParamListVectorShapes[i] = p.SqlDbType == SqlDbTypeExtensions.Vector && p.Value is ISqlVector vec
                        ? ((vec.ElementType << 16) | (vec.Length & 0xFFFF))
                        : -1;
                }
            }
            else
            {
                _cachedParamListVectorShapes = null;
            }

            _cachedParamList = builtParamList;
            _cachedParamListCollection = parameters;
            _cachedParamListStructureVersion = parameters.StructureVersion;
            _cachedParamListCommandType = CommandType;
            _cachedParamListIncludeReturnValue = includeReturnValue;
        }
    }
}
