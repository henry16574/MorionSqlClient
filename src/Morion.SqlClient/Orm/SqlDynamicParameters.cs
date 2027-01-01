using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using Microsoft.Data;
using Microsoft.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Zero-reflection dynamic parameter bag supporting typed SQL parameters, TVPs, <c>JSON</c>, <c>VECTOR</c>, and output read-back.
    /// </summary>
    public sealed class SqlDynamicParameters
    {
        private readonly struct ParameterEntry
        {
            public ParameterEntry(
                string name,
                object? value,
                SqlDbType? dbType,
                ParameterDirection direction,
                int? size,
                byte? precision,
                byte? scale,
                string? typeName)
            {
                Name = name;
                Value = value;
                DbType = dbType;
                Direction = direction;
                Size = size;
                Precision = precision;
                Scale = scale;
                TypeName = typeName;
            }

            public readonly string Name;
            public readonly object? Value;
            public readonly SqlDbType? DbType;
            public readonly ParameterDirection Direction;
            public readonly int? Size;
            public readonly byte? Precision;
            public readonly byte? Scale;
            public readonly string? TypeName;

            public ParameterEntry WithValue(object? newValue) => new(Name, newValue, DbType, Direction, Size, Precision, Scale, TypeName);
        }

        private const int DefaultCapacity = 4;
        private const int DictionaryThreshold = 4;
        private const int MaxRetainedCapacity = 64;
        private Dictionary<string, int>? _indexByName;
        private readonly List<ParameterEntry> _entries;
        private int _outputParameterCount;

        /// <summary>
        /// Initializes an empty <see cref="SqlDynamicParameters"/> bag with default initial capacity.
        /// </summary>
        public SqlDynamicParameters() : this(DefaultCapacity)
        {
        }

        /// <summary>
        /// Initializes an empty <see cref="SqlDynamicParameters"/> bag pre-sized for <paramref name="capacity"/> parameters.
        /// </summary>
        /// <param name="capacity">The initial number of parameters that the bag can store without resizing.</param>
        public SqlDynamicParameters(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(capacity);
            _entries = new List<ParameterEntry>(capacity > 0 ? capacity : DefaultCapacity);
        }

        /// <summary>
        /// Removes all parameters so this bag can be reused without reallocating its backing list,
        /// releasing oversized backing buffers above the retention cap.
        /// </summary>
        public void Clear()
        {
            _entries.Clear();
            _outputParameterCount = 0;
            if (_entries.Capacity > MaxRetainedCapacity)
            {
                _entries.Capacity = MaxRetainedCapacity;
                _indexByName = null;
            }
            else
            {
                _indexByName?.Clear();
            }
        }

        private int FindEntryIndex(string normalizedName)
        {
            if (_indexByName is not null)
            {
                return _indexByName.TryGetValue(normalizedName, out int idx) ? idx : -1;
            }

            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Name, normalizedName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// Gets the number of parameters currently stored in this collection.
        /// </summary>
        public int Count => _entries.Count;

        /// <summary>
        /// Adds or replaces a named SQL parameter with optional metadata overrides.
        /// </summary>
        /// <param name="name">The parameter name (with or without leading <c>@</c>).</param>
        /// <param name="value">The parameter value, or <see langword="null"/> for SQL <c>NULL</c>.</param>
        /// <param name="dbType">Optional explicit <see cref="SqlDbType"/>.</param>
        /// <param name="direction">The parameter direction.</param>
        /// <param name="size">Optional explicit size.</param>
        /// <param name="precision">Optional numeric precision.</param>
        /// <param name="scale">Optional numeric scale.</param>
        /// <param name="typeName">Optional SQL type name (for TVP or UDT parameters).</param>
        /// <returns>This <see cref="SqlDynamicParameters"/> instance for fluent chaining.</returns>
        public SqlDynamicParameters Add(
            string name,
            object? value = null,
            SqlDbType? dbType = null,
            ParameterDirection direction = ParameterDirection.Input,
            int? size = null,
            byte? precision = null,
            byte? scale = null,
            string? typeName = null)
        {
            string normalized = NormalizeName(name);
            SqlDbType? resolvedDbType = dbType;
            int? resolvedSize = size;
            string? resolvedTypeName = typeName;

            if (resolvedDbType is null)
            {
                (resolvedDbType, resolvedSize, string? inferredUdtTypeName) = InferTypeSizeAndUdt(value, direction, resolvedSize);
                if (string.IsNullOrEmpty(resolvedTypeName) && !string.IsNullOrEmpty(inferredUdtTypeName))
                {
                    resolvedTypeName = inferredUdtTypeName;
                }
            }
            else if (resolvedDbType == SqlDbType.Udt && string.IsNullOrEmpty(resolvedTypeName) && value is not null &&
                     SqlUdtRegistry.TryGet(value.GetType(), out SqlUdtRegistration? udtReg) && udtReg is not null &&
                     !string.IsNullOrEmpty(udtReg.SqlName))
            {
                resolvedTypeName = udtReg.SqlName;
            }
            else if (resolvedSize is null && direction == ParameterDirection.Input)
            {
                if (value is string s)
                {
                    if (resolvedDbType == SqlDbType.NVarChar)
                    {
                        resolvedSize = s.Length > 4000 ? -1 : 4000;
                    }
                    else if (resolvedDbType == SqlDbType.VarChar)
                    {
                        resolvedSize = s.Length > 8000 ? -1 : 8000;
                    }
                }
                else if (value is byte[] b && resolvedDbType == SqlDbType.VarBinary)
                {
                    resolvedSize = b.Length > 8000 ? -1 : 8000;
                }
                else if (value is ReadOnlyMemory<byte> rom && resolvedDbType == SqlDbType.VarBinary)
                {
                    resolvedSize = rom.Length > 8000 ? -1 : 8000;
                }
                else if (value is Memory<byte> mem && resolvedDbType == SqlDbType.VarBinary)
                {
                    resolvedSize = mem.Length > 8000 ? -1 : 8000;
                }
                else if (value is ArraySegment<byte> seg && resolvedDbType == SqlDbType.VarBinary)
                {
                    resolvedSize = seg.Array is not null && seg.Count > 8000 ? -1 : 8000;
                }
                else if (value is SqlString ss)
                {
                    if (resolvedDbType == SqlDbType.NVarChar)
                    {
                        resolvedSize = !ss.IsNull && ss.Value.Length > 4000 ? -1 : 4000;
                    }
                    else if (resolvedDbType == SqlDbType.VarChar)
                    {
                        resolvedSize = !ss.IsNull && ss.Value.Length > 8000 ? -1 : 8000;
                    }
                }
                else if (value is SqlBinary sb && resolvedDbType == SqlDbType.VarBinary)
                {
                    resolvedSize = !sb.IsNull && sb.Length > 8000 ? -1 : 8000;
                }
                else if (value is null || value is DBNull)
                {
                    if (resolvedDbType == SqlDbType.NVarChar)
                    {
                        resolvedSize = 4000;
                    }
                    else if (resolvedDbType is SqlDbType.VarChar or SqlDbType.VarBinary)
                    {
                        resolvedSize = 8000;
                    }
                }
            }

            var entry = new ParameterEntry(normalized, value, resolvedDbType, direction, resolvedSize, precision, scale, resolvedTypeName);
            bool isOutput = direction != ParameterDirection.Input;
            int existingIndex = FindEntryIndex(normalized);
            if (existingIndex >= 0)
            {
                bool wasOutput = _entries[existingIndex].Direction != ParameterDirection.Input;
                if (wasOutput != isOutput)
                {
                    _outputParameterCount += isOutput ? 1 : -1;
                }
                _entries[existingIndex] = entry;
            }
            else
            {
                if (isOutput)
                {
                    _outputParameterCount++;
                }
                int newIdx = _entries.Count;
                _entries.Add(entry);
                if (_indexByName is not null)
                {
                    _indexByName[normalized] = newIdx;
                }
                else if (_entries.Count > DictionaryThreshold)
                {
                    var dict = new Dictionary<string, int>(_entries.Count * 2, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        dict[_entries[i].Name] = i;
                    }
                    _indexByName = dict;
                }
            }

            return this;
        }

        /// <summary>
        /// Adds or replaces a Table-Valued Parameter backed by a <see cref="DbDataReader"/>.
        /// </summary>
        /// <param name="name">The parameter name.</param>
        /// <param name="typeName">The SQL Server table type name (e.g. <c>dbo.MyTvpType</c>).</param>
        /// <param name="reader">The <see cref="DbDataReader"/> streaming the TVP rows.</param>
        /// <returns>This <see cref="SqlDynamicParameters"/> instance for fluent chaining.</returns>
        public SqlDynamicParameters AddTvp(string name, string typeName, DbDataReader reader)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
            ArgumentNullException.ThrowIfNull(reader);
            return Add(name, reader, SqlDbType.Structured, ParameterDirection.Input, typeName: typeName);
        }

        /// <summary>
        /// Adds or replaces a SQL Server <c>JSON</c> parameter from a JSON string or <see langword="null"/>.
        /// </summary>
        /// <param name="name">The parameter name.</param>
        /// <param name="json">The JSON payload string, or <see langword="null"/> for SQL <c>NULL</c>.</param>
        /// <returns>This <see cref="SqlDynamicParameters"/> instance for fluent chaining.</returns>
        public SqlDynamicParameters AddJson(string name, string? json)
        {
            SqlJson sqlJson = json is null ? new SqlJson() : new SqlJson(json);
            return Add(name, sqlJson, SqlDbTypeExtensions.Json);
        }

        /// <summary>
        /// Adds or replaces a SQL Server <c>VECTOR</c> parameter from a single-precision embedding span/memory.
        /// </summary>
        /// <param name="name">The parameter name.</param>
        /// <param name="vector">The vector elements.</param>
        /// <returns>This <see cref="SqlDynamicParameters"/> instance for fluent chaining.</returns>
        public SqlDynamicParameters AddVector(string name, ReadOnlyMemory<float> vector)
        {
            return Add(name, new SqlVector<float>(vector), SqlDbTypeExtensions.Vector);
        }

        /// <summary>
        /// Gets a parameter value (including values read back from <c>Output</c> / <c>ReturnValue</c> parameters) converted to <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The expected target type.</typeparam>
        /// <param name="name">The parameter name (with or without leading <c>@</c>).</param>
        /// <returns>The converted parameter value.</returns>
        public T? Get<T>(string name)
        {
            string normalized = NormalizeName(name);
            int index = FindEntryIndex(normalized);
            if (index < 0)
            {
                throw new KeyNotFoundException($"Parameter '{name}' was not found in {nameof(SqlDynamicParameters)}.");
            }

            return SqlOrmRuntime.ConvertScalar<T>(_entries[index].Value);
        }

        /// <summary>
        /// Attempts to retrieve a parameter value converted to <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The expected target type.</typeparam>
        /// <param name="name">The parameter name (with or without leading <c>@</c>).</param>
        /// <param name="value">When this method returns <see langword="true"/>, contains the converted value.</param>
        /// <returns><see langword="true"/> if the parameter exists; otherwise <see langword="false"/>.</returns>
        public bool TryGet<T>(string name, out T? value)
        {
            if (name is null)
            {
                value = default;
                return false;
            }

            ReadOnlySpan<char> trimmed = name.AsSpan().Trim();
            if (trimmed.IsEmpty || (trimmed.Length == 1 && trimmed[0] == '@'))
            {
                value = default;
                return false;
            }

            string normalized = NormalizeName(name);
            int index = FindEntryIndex(normalized);
            if (index < 0)
            {
                value = default;
                return false;
            }

            value = SqlOrmRuntime.ConvertScalar<T>(_entries[index].Value);
            return true;
        }

        internal void ApplyTo(SqlCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);

            int baseSlot = command.Parameters.Count;
            for (int i = 0; i < _entries.Count; i++)
            {
                ParameterEntry entry = _entries[i];
                object? coercedValue = SqlOrmRuntime.CoerceParameterValue(entry.Value, entry.DbType);
                SqlParameter parameter;

                if (entry.DbType.HasValue)
                {
                    SqlDbType dbType = entry.DbType.Value;
                    int effectiveSize = 0;
                    if (entry.Size.HasValue)
                    {
                        if (dbType != SqlDbTypeExtensions.Vector)
                        {
                            effectiveSize = entry.Size.Value;
                        }
                    }
                    else if (entry.Direction != ParameterDirection.Input &&
                             SqlOrmRuntime.NeedsExplicitOutputSize(dbType))
                    {
                        effectiveSize = -1;
                    }

                    parameter = SqlCommand.BindOrmDynamicSlot(
                        command,
                        baseSlot + i,
                        entry.Name,
                        dbType,
                        coercedValue,
                        effectiveSize,
                        entry.Precision ?? 0,
                        entry.Scale ?? 0,
                        hasScale: entry.Scale.HasValue,
                        entry.Direction,
                        entry.TypeName);
                }
                else
                {
                    parameter = new SqlParameter
                    {
                        ParameterName = entry.Name,
                        Direction = entry.Direction,
                        Value = coercedValue,
                    };

                    if (entry.Size.HasValue)
                    {
                        parameter.Size = entry.Size.Value;
                    }

                    if (entry.Precision.HasValue)
                    {
                        parameter.Precision = entry.Precision.Value;
                    }

                    if (entry.Scale.HasValue)
                    {
                        parameter.Scale = entry.Scale.Value;
                    }

                    if (!string.IsNullOrEmpty(entry.TypeName))
                    {
                        if (SqlUdtRegistry.TryGetByName(entry.TypeName, out _))
                        {
                            parameter.SqlDbType = SqlDbType.Udt;
                            parameter.UdtTypeName = entry.TypeName;
                        }
                        else
                        {
                            parameter.TypeName = entry.TypeName;
                        }
                    }

                    command.Parameters.Add(parameter);
                }
            }
        }

        internal void ReadBackFrom(SqlCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);

            if (_outputParameterCount == 0)
            {
                return;
            }

            SqlParameterCollection parameters = command.Parameters;
            int paramCount = parameters.Count;
            for (int i = 0; i < _entries.Count; i++)
            {
                ParameterEntry entry = _entries[i];
                if (entry.Direction == ParameterDirection.Input)
                {
                    continue;
                }

                SqlParameter? parameter = null;
                if (i < paramCount)
                {
                    SqlParameter candidate = parameters.InternalGet(i);
                    if (candidate is not null && string.Equals(candidate.ParameterName, entry.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        parameter = candidate;
                    }
                }

                if (parameter is null)
                {
                    int idx = parameters.IndexOf(entry.Name);
                    if (idx >= 0)
                    {
                        parameter = parameters.InternalGet(idx);
                    }
                }

                if (parameter is not null)
                {
                    _entries[i] = entry.WithValue(parameter.Value);
                }
            }
        }

        internal static (SqlDbType? DbType, int? Size) InferTypeAndSize(object? value, ParameterDirection direction, int? existingSize)
        {
            (SqlDbType? dbType, int? size, _) = InferTypeSizeAndUdt(value, direction, existingSize);
            return (dbType, size);
        }

        internal static (SqlDbType? DbType, int? Size, string? UdtTypeName) InferTypeSizeAndUdt(object? value, ParameterDirection direction, int? existingSize)
        {
            int? size = existingSize;
            switch (value)
            {
                case null:
                case DBNull:
                    return (null, size, null);
                case string s:
                    size ??= direction == ParameterDirection.Input ? (s.Length > 4000 ? -1 : 4000) : -1;
                    return (SqlDbType.NVarChar, size, null);
                case char:
                    size ??= 1;
                    return (SqlDbType.NChar, size, null);
                case bool:
                    return (SqlDbType.Bit, size, null);
                case byte:
                    return (SqlDbType.TinyInt, size, null);
                case sbyte:
                    return (SqlDbType.SmallInt, size, null);
                case short:
                    return (SqlDbType.SmallInt, size, null);
                case ushort:
                    return (SqlDbType.Int, size, null);
                case int:
                    return (SqlDbType.Int, size, null);
                case uint:
                    return (SqlDbType.BigInt, size, null);
                case long:
                    return (SqlDbType.BigInt, size, null);
                case ulong:
                    return (SqlDbType.Decimal, size, null);
                case float:
                    return (SqlDbType.Real, size, null);
                case double:
                    return (SqlDbType.Float, size, null);
                case decimal:
                case SqlDecimal:
                    return (SqlDbType.Decimal, size, null);
                case SqlString ss:
                    size ??= direction == ParameterDirection.Input ? (!ss.IsNull && ss.Value.Length > 4000 ? -1 : 4000) : -1;
                    return (SqlDbType.NVarChar, size, null);
                case SqlBinary sb:
                    size ??= direction == ParameterDirection.Input ? (!sb.IsNull && sb.Length > 8000 ? -1 : 8000) : -1;
                    return (SqlDbType.VarBinary, size, null);
                case Enum e:
                    return (Type.GetTypeCode(e.GetType()) switch
                    {
                        TypeCode.Byte => SqlDbType.TinyInt,
                        TypeCode.SByte => SqlDbType.SmallInt,
                        TypeCode.Int16 => SqlDbType.SmallInt,
                        TypeCode.UInt16 => SqlDbType.Int,
                        TypeCode.Int32 => SqlDbType.Int,
                        TypeCode.UInt32 => SqlDbType.BigInt,
                        TypeCode.Int64 => SqlDbType.BigInt,
                        TypeCode.UInt64 => SqlDbType.Decimal,
                        _ => (SqlDbType?)null
                    }, size, null);
                case Guid:
                    return (SqlDbType.UniqueIdentifier, size, null);
                case DateOnly:
                    return (SqlDbType.Date, size, null);
                case TimeOnly:
                    return (SqlDbType.Time, size, null);
                case DateTime:
                    return (SqlDbType.DateTime2, size, null);
                case DateTimeOffset:
                    return (SqlDbType.DateTimeOffset, size, null);
                case TimeSpan:
                    return (SqlDbType.Time, size, null);
                case byte[] b:
                    size ??= direction == ParameterDirection.Input ? (b.Length > 8000 ? -1 : 8000) : -1;
                    return (SqlDbType.VarBinary, size, null);
                case ReadOnlyMemory<byte> rom:
                    size ??= direction == ParameterDirection.Input ? (rom.Length > 8000 ? -1 : 8000) : -1;
                    return (SqlDbType.VarBinary, size, null);
                case Memory<byte> mem:
                    size ??= direction == ParameterDirection.Input ? (mem.Length > 8000 ? -1 : 8000) : -1;
                    return (SqlDbType.VarBinary, size, null);
                case ArraySegment<byte> seg:
                    size ??= direction == ParameterDirection.Input ? (seg.Array is not null && seg.Count > 8000 ? -1 : 8000) : -1;
                    return (SqlDbType.VarBinary, size, null);
                case SqlJson:
                    return (SqlDbTypeExtensions.Json, size, null);
                case ISqlVector:
                    return (SqlDbTypeExtensions.Vector, null, null);
                case SqlXml:
                    return (SqlDbType.Xml, size, null);
                case DbDataReader:
                case IEnumerable<SqlDataRecord>:
                    return (SqlDbType.Structured, size, null);
                default:
                    if (SqlUdtRegistry.TryGet(value.GetType(), out SqlUdtRegistration? udtReg) && udtReg is not null)
                    {
                        return (SqlDbType.Udt, null, string.IsNullOrEmpty(udtReg.SqlName) ? null : udtReg.SqlName);
                    }
                    return (null, size, null);
            }
        }

        private static string NormalizeName(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ReadOnlySpan<char> trimmed = name.AsSpan().Trim();
            if (trimmed.Length == 0 || (trimmed.Length == 1 && trimmed[0] == '@'))
            {
                throw new ArgumentException("Parameter name cannot be empty or '@'.", nameof(name));
            }
            if (trimmed.Length == name.Length)
            {
                return name[0] == '@' ? name : "@" + name;
            }
            return trimmed[0] == '@' ? new string(trimmed) : string.Concat("@", trimmed);
        }
    }
}
