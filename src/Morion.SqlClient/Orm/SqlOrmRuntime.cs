using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>Low-level zero-reflection Micro-ORM runtime helpers consumed by source-generated interceptors and fallback APIs.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static partial class SqlOrmRuntime
    {
        /// <summary>Creates and configures a <see cref="SqlCommand"/> for ORM execution.</summary>
        public static SqlCommand CreateCommand(SqlConnection connection, string sql, SqlTransaction? transaction, int? commandTimeout, CommandType? commandType)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(sql);
            SqlCommand cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            if (transaction is not null) cmd.Transaction = transaction;
            if (commandTimeout.HasValue) cmd.CommandTimeout = commandTimeout.Value;
            if (commandType.HasValue) cmd.CommandType = commandType.Value;
            return cmd;
        }

        /// <summary>Ensures <paramref name="connection"/> is open, returning <see langword="true"/> if this call opened it.</summary>
        public static bool EnsureOpen(SqlConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (connection.State == ConnectionState.Open) return false;
            connection.Open();
            return true;
        }

        /// <summary>Asynchronously ensures <paramref name="connection"/> is open, returning <see langword="true"/> if this call opened it.</summary>
        public static ValueTask<bool> EnsureOpenAsync(SqlConnection connection, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(connection);
            return connection.State == ConnectionState.Open ? new ValueTask<bool>(false) : OpenCoreAsync(connection, cancellationToken);
        }

        private static async ValueTask<bool> OpenCoreAsync(SqlConnection connection, CancellationToken cancellationToken)
        { await connection.OpenAsync(cancellationToken).ConfigureAwait(false); return true; }

        /// <summary>Disposes any source-generated TVP <see cref="DbDataReader"/> instances created during command binding.</summary>
        public static void DisposeTvpReaders(List<DbDataReader>? tvpReaders)
        {
            if (tvpReaders is null) return;
            for (int i = 0; i < tvpReaders.Count; i++)
            {
                try
                {
                    tvpReaders[i]?.Dispose();
                }
                catch (Exception ex) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(ex))
                {
                    Microsoft.Data.SqlClient.Internal.SqlClientEventSource.Log.TryTraceEvent(
                        "<Morion.SqlOrmRuntime.DisposeTvpReaders|ERR> Reader[{0}] Dispose threw: {1}",
                        i,
                        ex.Message);
                }
            }
        }

        /// <summary>Creates a <see cref="SqlGridReader"/> wrapping a multi-result <see cref="SqlDataReader"/>.</summary>
        public static SqlGridReader CreateGridReader(SqlCommand command, SqlDataReader reader, bool closeConnection, object? param, Action<SqlCommand, object?>? readBack, List<DbDataReader>? tvpReaders) =>
            new(command, reader, closeConnection, param, readBack, tvpReaders);

        /// <summary>Applies a <see cref="SqlDynamicParameters"/> bag to <paramref name="cmd"/>.</summary>
        public static void BindDynamicParameters(SqlCommand cmd, object? param) { ArgumentNullException.ThrowIfNull(cmd); if (param is SqlDynamicParameters dp) dp.ApplyTo(cmd); }

        /// <summary>Reads back output and return-value parameters into a <see cref="SqlDynamicParameters"/> bag.</summary>
        public static void ReadBackDynamicParameters(SqlCommand cmd, object? param) { ArgumentNullException.ThrowIfNull(cmd); if (param is SqlDynamicParameters dp) dp.ReadBackFrom(cmd); }

        /// <summary>Binds a single <see cref="SqlParameter"/> directly (or clones an already-parented <see cref="ParameterDirection.Input"/> parameter).</summary>
        public static void BindSingleSqlParameter(SqlCommand cmd, object? param)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            if (param is SqlParameter p)
            {
                SqlParameter toAdd = p.Direction == ParameterDirection.Input && p.CompareExchangeParent(null, null) is not null
                    ? (SqlParameter)((ICloneable)p).Clone()
                    : p;
                cmd.Parameters.Add(toAdd);
            }
        }

        /// <summary>Binds a sequence of <see cref="SqlParameter"/> instances to <paramref name="cmd"/>.</summary>
        public static void BindSqlParameters(SqlCommand cmd, object? param) { ArgumentNullException.ThrowIfNull(cmd); if (param is IEnumerable<SqlParameter> ps) foreach (SqlParameter p in ps) if (p is not null) BindSingleSqlParameter(cmd, p); }

        /// <summary>Binds parameters from an <see cref="IReadOnlyDictionary{TKey, TValue}"/> or <see cref="IDictionary{TKey, TValue}"/> without reflection.</summary>
        public static void BindDictionary(SqlCommand cmd, object? param)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            if (param is IReadOnlyDictionary<string, object?> roDict)
            {
                foreach (KeyValuePair<string, object?> kvp in roDict) AddInferredParam(cmd, kvp.Key, kvp.Value);
            }
            else if (param is IDictionary<string, object?> dict)
            {
                foreach (KeyValuePair<string, object?> kvp in dict) AddInferredParam(cmd, kvp.Key, kvp.Value);
            }
            else if (param is IEnumerable<KeyValuePair<string, object?>> kvps)
            {
                foreach (KeyValuePair<string, object?> kvp in kvps) AddInferredParam(cmd, kvp.Key, kvp.Value);
            }
        }

        internal static void BindFallbackParameters(SqlCommand cmd, object? param)
        {
            if (param is null) return;
            switch (param)
            {
                case SqlDynamicParameters dp: dp.ApplyTo(cmd); break;
                case SqlParameter sp: BindSingleSqlParameter(cmd, sp); break;
                case IEnumerable<SqlParameter> sps: BindSqlParameters(cmd, sps); break;
                case IReadOnlyDictionary<string, object?> dict: BindDictionary(cmd, dict); break;
                case IEnumerable<KeyValuePair<string, object?>> kvps:
                    foreach (KeyValuePair<string, object?> kvp in kvps) AddInferredParam(cmd, kvp.Key, kvp.Value);
                    break;
                default:
                    throw new NotSupportedException(
                        $"Parameter object of type '{param.GetType().FullName}' cannot be bound without source-generator interception. " +
                        "Ensure [MorionSqlAot(false)] is not suppressing interception or pass SqlDynamicParameters, SqlParameter, IEnumerable<SqlParameter>, or IReadOnlyDictionary<string, object?>.");
            }
        }

        /// <summary>Adds a typed <see cref="bool"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, bool value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Bit, value, dir);
        /// <summary>Adds a typed nullable <see cref="bool"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, bool? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Bit, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="byte"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, byte value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.TinyInt, value, dir);
        /// <summary>Adds a typed nullable <see cref="byte"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, byte? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.TinyInt, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="short"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, short value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.SmallInt, value, dir);
        /// <summary>Adds a typed nullable <see cref="short"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, short? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.SmallInt, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="int"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, int value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Int, value, dir);
        /// <summary>Adds a typed nullable <see cref="int"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, int? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Int, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="long"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, long value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.BigInt, value, dir);
        /// <summary>Adds a typed nullable <see cref="long"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, long? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.BigInt, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="float"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, float value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Real, value, dir);
        /// <summary>Adds a typed nullable <see cref="float"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, float? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Real, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="double"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, double value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Float, value, dir);
        /// <summary>Adds a typed nullable <see cref="double"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, double? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Float, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="decimal"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, decimal value, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, bool hasScale = false) => AddDecimalParam(cmd, name, value, precision, scale, hasScale || scale > 0, dir);
        /// <summary>Adds a typed nullable <see cref="decimal"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, decimal? value, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, bool hasScale = false) => AddDecimalParam(cmd, name, value.HasValue ? value.Value : DBNull.Value, precision, scale, hasScale || scale > 0, dir);

        /// <summary>Adds a typed <see cref="string"/> parameter with plan-cache-friendly sizing.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, string? value, int size = -1, SqlDbType dbType = SqlDbType.NVarChar, ParameterDirection dir = ParameterDirection.Input)
        {
            SqlParameter p = AddSimpleParam(cmd, name, dbType, (object?)value ?? DBNull.Value, dir);
            if (dbType != SqlDbTypeExtensions.Json && dbType != SqlDbType.Xml)
            {
                if (size >= 0) p.Size = size;
                else if (dbType == SqlDbType.NVarChar)
                    p.Size = dir == ParameterDirection.Input ? (value is { Length: > 4000 } ? -1 : 4000) : -1;
                else if (dbType == SqlDbType.VarChar)
                    p.Size = dir == ParameterDirection.Input ? (value is { Length: > 8000 } ? -1 : 8000) : -1;
            }
            return p;
        }

        /// <summary>Adds a typed <see cref="char"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, char value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = AddSimpleParam(cmd, name, SqlDbType.NChar, SqlParameter.GetCachedAsciiCharString(value), dir); p.Size = 1; return p; }
        /// <summary>Adds a typed nullable <see cref="char"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, char? value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = AddSimpleParam(cmd, name, SqlDbType.NChar, value.HasValue ? SqlParameter.GetCachedAsciiCharString(value.Value) : DBNull.Value, dir); p.Size = 1; return p; }
        /// <summary>Adds a typed <see cref="Guid"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, Guid value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.UniqueIdentifier, value, dir);
        /// <summary>Adds a typed nullable <see cref="Guid"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, Guid? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.UniqueIdentifier, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="DateTime"/> parameter mapped to <see cref="SqlDbType.DateTime2"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, DateTime value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.DateTime2, value, dir);
        /// <summary>Adds a typed nullable <see cref="DateTime"/> parameter mapped to <see cref="SqlDbType.DateTime2"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, DateTime? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.DateTime2, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="DateTimeOffset"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, DateTimeOffset value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.DateTimeOffset, value, dir);
        /// <summary>Adds a typed nullable <see cref="DateTimeOffset"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, DateTimeOffset? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.DateTimeOffset, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="DateOnly"/> parameter mapped to <see cref="SqlDbType.Date"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, DateOnly value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Date, value, dir);
        /// <summary>Adds a typed nullable <see cref="DateOnly"/> parameter mapped to <see cref="SqlDbType.Date"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, DateOnly? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Date, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="TimeOnly"/> parameter mapped to <see cref="SqlDbType.Time"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, TimeOnly value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Time, value, dir);
        /// <summary>Adds a typed nullable <see cref="TimeOnly"/> parameter mapped to <see cref="SqlDbType.Time"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, TimeOnly? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Time, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="TimeSpan"/> parameter mapped to <see cref="SqlDbType.Time"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, TimeSpan value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Time, value, dir);
        /// <summary>Adds a typed nullable <see cref="TimeSpan"/> parameter mapped to <see cref="SqlDbType.Time"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, TimeSpan? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Time, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="byte"/>[] parameter mapped to <see cref="SqlDbType.VarBinary"/>.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, byte[]? value, int size = -1, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = AddSimpleParam(cmd, name, SqlDbType.VarBinary, (object?)value ?? DBNull.Value, dir); p.Size = size >= 0 ? size : (dir == ParameterDirection.Input ? (value is { Length: > 8000 } ? -1 : 8000) : -1); return p; }
        /// <summary>Adds a typed <see cref="SqlJson"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, SqlJson? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbTypeExtensions.Json, (object?)value ?? DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="SqlXml"/> parameter.</summary>
        public static SqlParameter AddParam(SqlCommand cmd, string name, SqlXml? value, ParameterDirection dir = ParameterDirection.Input) => AddSimpleParam(cmd, name, SqlDbType.Xml, (object?)value ?? DBNull.Value, dir);
        /// <summary>Adds a typed <see cref="SqlVector{T}"/> parameter.</summary>
        public static SqlParameter AddVectorParam<T>(SqlCommand cmd, string name, SqlVector<T> value, ParameterDirection dir = ParameterDirection.Input) where T : unmanaged => AddSimpleParam(cmd, name, SqlDbTypeExtensions.Vector, value, dir);
        /// <summary>Adds a typed nullable <see cref="SqlVector{T}"/> parameter.</summary>
        public static SqlParameter AddVectorParam<T>(SqlCommand cmd, string name, SqlVector<T>? value, ParameterDirection dir = ParameterDirection.Input) where T : unmanaged => AddSimpleParam(cmd, name, SqlDbTypeExtensions.Vector, value.HasValue ? value.Value : DBNull.Value, dir);
        /// <summary>Adds a SQL Server UDT parameter.</summary>
        public static SqlParameter AddUdtParam(SqlCommand cmd, string name, object? value, string udtTypeName, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = AddSimpleParam(cmd, name, SqlDbType.Udt, value ?? DBNull.Value, dir); p.UdtTypeName = udtTypeName; return p; }

        /// <summary>Adds a Table-Valued Parameter and registers its <see cref="DbDataReader"/> for post-execution disposal.</summary>
        public static SqlParameter AddTvpParam(SqlCommand cmd, string name, string typeName, DbDataReader? reader, ref List<DbDataReader>? tvpReaders)
        {
            SqlParameter p = AddSimpleParam(cmd, name, SqlDbType.Structured, reader, ParameterDirection.Input);
            p.TypeName = typeName;
            if (reader is not null) (tvpReaders ??= new List<DbDataReader>()).Add(reader);
            return p;
        }

        /// <summary>Adds an explicitly typed parameter, converting <see cref="DateOnly"/>, <see cref="TimeOnly"/>, and <see cref="char"/> cleanly without reflection.</summary>
        public static SqlParameter AddTypedParam(SqlCommand cmd, string name, object? value, SqlDbType dbType, int size = -1, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, string? typeName = null, bool hasScale = false)
        {
            SqlParameter p = AddSimpleParam(cmd, name, dbType, CoerceParameterValue(value, dbType), dir);
            if (dbType != SqlDbTypeExtensions.Vector && dbType != SqlDbType.Structured && dbType != SqlDbType.Udt)
            {
                if (size >= 0) p.Size = size;
                else if (dir == ParameterDirection.Input && p.Value is string s && dbType == SqlDbType.NVarChar) p.Size = s.Length > 4000 ? -1 : 4000;
                else if (dir == ParameterDirection.Input && p.Value is string s2 && dbType == SqlDbType.VarChar) p.Size = s2.Length > 8000 ? -1 : 8000;
                else if (dir == ParameterDirection.Input && p.Value is byte[] b && dbType == SqlDbType.VarBinary) p.Size = b.Length > 8000 ? -1 : 8000;
                else if (dir == ParameterDirection.Input && p.Value is SqlString ss && dbType == SqlDbType.NVarChar) p.Size = !ss.IsNull && ss.Value.Length > 4000 ? -1 : 4000;
                else if (dir == ParameterDirection.Input && p.Value is SqlString ss2 && dbType == SqlDbType.VarChar) p.Size = !ss2.IsNull && ss2.Value.Length > 8000 ? -1 : 8000;
                else if (dir == ParameterDirection.Input && p.Value is SqlBinary sb && dbType == SqlDbType.VarBinary) p.Size = !sb.IsNull && sb.Length > 8000 ? -1 : 8000;
                else if (dir == ParameterDirection.Input && p.Value == DBNull.Value && dbType == SqlDbType.NVarChar) p.Size = 4000;
                else if (dir == ParameterDirection.Input && p.Value == DBNull.Value && dbType is SqlDbType.VarChar or SqlDbType.VarBinary) p.Size = 8000;
                else if (dir != ParameterDirection.Input && NeedsExplicitOutputSize(dbType)) p.Size = -1;
            }
            if (precision > 0) p.Precision = precision;
            if (hasScale || scale > 0) p.Scale = scale;
            if (!string.IsNullOrEmpty(typeName)) { if (dbType == SqlDbType.Udt) p.UdtTypeName = typeName; else p.TypeName = typeName; }
            return p;
        }

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="int"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<int>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, int v) => AddParam(c, n, v)); }
        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="long"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<long>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, long v) => AddParam(c, n, v)); }
        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="short"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<short>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, short v) => AddParam(c, n, v)); }
        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="byte"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<byte>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, byte v) => AddParam(c, n, v)); }
        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="string"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<string?>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, string? v) => AddParam(c, n, v)); }
        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="Guid"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<Guid>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, Guid v) => AddParam(c, n, v)); }
        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed <see cref="decimal"/> parameters.</summary>
        public static void ExpandInClause(SqlCommand cmd, string paramName, IEnumerable<decimal>? values) { int s = 0; ExpandInClauseCore(cmd, ref s, paramName, values, static (SqlCommand c, ref int _, string n, decimal v) => AddParam(c, n, v)); }

        /// <summary>Reads a <see cref="DateOnly"/> value from <paramref name="reader"/>.</summary>
        public static DateOnly ReadDateOnly(SqlDataReader reader, int ordinal) => DateOnly.FromDateTime(reader.GetDateTime(ordinal));
        /// <summary>Reads a <see cref="TimeOnly"/> value from <paramref name="reader"/>.</summary>
        public static TimeOnly ReadTimeOnly(SqlDataReader reader, int ordinal) => TimeOnly.FromTimeSpan(reader.GetTimeSpan(ordinal));
        /// <summary>Reads a single <see cref="char"/> from a string column in <paramref name="reader"/>.</summary>
        public static char ReadChar(SqlDataReader reader, int ordinal) { string s = reader.GetString(ordinal); return s.Length > 0 ? s[0] : '\0'; }
        /// <summary>Reads a <see cref="byte"/>[] column value from <paramref name="reader"/>.</summary>
        public static byte[] ReadByteArray(SqlDataReader reader, int ordinal) => reader.GetSqlBinary(ordinal).Value;
        /// <summary>Returns <see langword="true"/> when the specified column's CLR field type is <see cref="string"/>.</summary>
        public static bool IsStringColumn(SqlDataReader reader, int ordinal) => reader.GetFieldType(ordinal) == typeof(string);

        /// <summary>Reads an integer or numeric column as <see cref="long"/> for zero-reflection enum hydration.</summary>
        public static long ReadEnumInt64(SqlDataReader reader, int ordinal)
        {
            Type ft = reader.GetFieldType(ordinal);
            if (ft == typeof(int)) return reader.GetInt32(ordinal);
            if (ft == typeof(long)) return reader.GetInt64(ordinal);
            if (ft == typeof(short)) return reader.GetInt16(ordinal);
            if (ft == typeof(byte)) return reader.GetByte(ordinal);
            if (ft == typeof(decimal)) return (long)reader.GetDecimal(ordinal);
            return Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        /// <summary>Reads an integer or numeric column as <see cref="ulong"/> for zero-reflection unsigned 64-bit enum hydration.</summary>
        [CLSCompliant(false)]
        public static ulong ReadEnumUInt64(SqlDataReader reader, int ordinal)
        {
            Type ft = reader.GetFieldType(ordinal);
            if (ft == typeof(decimal)) return (ulong)reader.GetDecimal(ordinal);
            if (ft == typeof(long)) return unchecked((ulong)reader.GetInt64(ordinal));
            if (ft == typeof(int)) return unchecked((ulong)reader.GetInt32(ordinal));
            if (ft == typeof(short)) return unchecked((ulong)reader.GetInt16(ordinal));
            if (ft == typeof(byte)) return reader.GetByte(ordinal);
            return Convert.ToUInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        }

        internal static T NullScalarValue<T>()
        {
            Type t = typeof(T);
            if (t == typeof(SqlVector<float>)) return SqlOrmLowLevel.Reinterpret<SqlVector<float>, T>(SqlVector<float>.CreateNull(0));
            if (t == typeof(SqlVector<Half>)) return SqlOrmLowLevel.Reinterpret<SqlVector<Half>, T>(SqlVector<Half>.CreateNull(0));
            if (t == typeof(SqlJson)) return SqlOrmLowLevel.Reinterpret<SqlJson, T>(SqlJson.Null);
            if (t == typeof(SqlXml)) return SqlOrmLowLevel.Reinterpret<SqlXml, T>(SqlXml.Null);
            if (t == typeof(SqlChars)) return SqlOrmLowLevel.Reinterpret<SqlChars, T>(SqlChars.Null);
            if (t == typeof(SqlBytes)) return SqlOrmLowLevel.Reinterpret<SqlBytes, T>(SqlBytes.Null);
            if (Nullable.GetUnderlyingType(t) is null)
            {
                if (SqlUdtRegistry.TryGetTyped<T>(out SqlUdtRegistration<T>? typedReg) && typedReg is not null)
                {
                    T candidate = typedReg.GetNullValue();
                    if (t.IsValueType || (candidate is INullable inull && inull.IsNull))
                    {
                        return candidate;
                    }
                }
                else if (SqlUdtRegistry.TryGet(t, out SqlUdtRegistration? untypedReg) && untypedReg is not null)
                {
                    object? rawNull = untypedReg.GetNull();
                    if (rawNull is T candidate && (t.IsValueType || (candidate is INullable inull && inull.IsNull)))
                    {
                        return candidate;
                    }
                }
            }
            return default!;
        }

        /// <summary>Converts a boxed SQL/ADO.NET scalar value to <typeparamref name="T"/> without reflection.</summary>
        public static T ConvertScalar<T>(object? value)
        {
            if (value is null || value is DBNull) return NullScalarValue<T>();
            if (value is INullable nullable && nullable.IsNull)
            {
                if (typeof(T) == typeof(SqlVector<float>) && value is SqlVector<Half> nullHalf)
                {
                    return SqlOrmLowLevel.Reinterpret<SqlVector<float>, T>(SqlVector<float>.CreateNullFromServer(nullHalf.Length));
                }
                if (Nullable.GetUnderlyingType(typeof(T)) is not null)
                {
                    return default!;
                }
                if (value is T nullTyped)
                {
                    return nullTyped;
                }
                return NullScalarValue<T>();
            }
            if (value is T typed) return typed;

            if (TryUnwrapSqlType(value, out object? unwrapped, out bool sqlIsNull))
            {
                if (sqlIsNull || unwrapped is null)
                {
                    return Nullable.GetUnderlyingType(typeof(T)) is not null ? default! : NullScalarValue<T>();
                }
                if (unwrapped is T unwrappedTyped) return unwrappedTyped;
                value = unwrapped;
            }

            Type t = typeof(T);
            if (t == typeof(bool)) return SqlOrmLowLevel.Reinterpret<bool, T>(Convert.ToBoolean(value, CultureInfo.InvariantCulture));
            if (t == typeof(bool?)) return SqlOrmLowLevel.Reinterpret<bool?, T>(Convert.ToBoolean(value, CultureInfo.InvariantCulture));
            if (t == typeof(byte)) return SqlOrmLowLevel.Reinterpret<byte, T>(Convert.ToByte(value, CultureInfo.InvariantCulture));
            if (t == typeof(byte?)) return SqlOrmLowLevel.Reinterpret<byte?, T>(Convert.ToByte(value, CultureInfo.InvariantCulture));
            if (t == typeof(sbyte)) return SqlOrmLowLevel.Reinterpret<sbyte, T>(Convert.ToSByte(value, CultureInfo.InvariantCulture));
            if (t == typeof(sbyte?)) return SqlOrmLowLevel.Reinterpret<sbyte?, T>(Convert.ToSByte(value, CultureInfo.InvariantCulture));
            if (t == typeof(short)) return SqlOrmLowLevel.Reinterpret<short, T>(Convert.ToInt16(value, CultureInfo.InvariantCulture));
            if (t == typeof(short?)) return SqlOrmLowLevel.Reinterpret<short?, T>(Convert.ToInt16(value, CultureInfo.InvariantCulture));
            if (t == typeof(ushort)) return SqlOrmLowLevel.Reinterpret<ushort, T>(Convert.ToUInt16(value, CultureInfo.InvariantCulture));
            if (t == typeof(ushort?)) return SqlOrmLowLevel.Reinterpret<ushort?, T>(Convert.ToUInt16(value, CultureInfo.InvariantCulture));
            if (t == typeof(int)) return SqlOrmLowLevel.Reinterpret<int, T>(Convert.ToInt32(value, CultureInfo.InvariantCulture));
            if (t == typeof(int?)) return SqlOrmLowLevel.Reinterpret<int?, T>(Convert.ToInt32(value, CultureInfo.InvariantCulture));
            if (t == typeof(uint)) return SqlOrmLowLevel.Reinterpret<uint, T>(Convert.ToUInt32(value, CultureInfo.InvariantCulture));
            if (t == typeof(uint?)) return SqlOrmLowLevel.Reinterpret<uint?, T>(Convert.ToUInt32(value, CultureInfo.InvariantCulture));
            if (t == typeof(long)) return SqlOrmLowLevel.Reinterpret<long, T>(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            if (t == typeof(long?)) return SqlOrmLowLevel.Reinterpret<long?, T>(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            if (t == typeof(ulong)) return SqlOrmLowLevel.Reinterpret<ulong, T>(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            if (t == typeof(ulong?)) return SqlOrmLowLevel.Reinterpret<ulong?, T>(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            if (t == typeof(float)) return SqlOrmLowLevel.Reinterpret<float, T>(Convert.ToSingle(value, CultureInfo.InvariantCulture));
            if (t == typeof(float?)) return SqlOrmLowLevel.Reinterpret<float?, T>(Convert.ToSingle(value, CultureInfo.InvariantCulture));
            if (t == typeof(double)) return SqlOrmLowLevel.Reinterpret<double, T>(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            if (t == typeof(double?)) return SqlOrmLowLevel.Reinterpret<double?, T>(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            if (t == typeof(decimal)) return SqlOrmLowLevel.Reinterpret<decimal, T>(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
            if (t == typeof(decimal?)) return SqlOrmLowLevel.Reinterpret<decimal?, T>(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
            if (t == typeof(string))
                return SqlOrmLowLevel.Reinterpret<string, T>(
                    value is SqlJson sj ? sj.Value
                    : value is SqlXml sx ? sx.Value
                    : value is SqlVector<float> svf ? svf.GetString()
                    : value is SqlVector<Half> svh ? svh.GetString()
                    : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
            if (t == typeof(char)) return SqlOrmLowLevel.Reinterpret<char, T>(value is string cs ? (cs.Length > 0 ? cs[0] : '\0') : Convert.ToChar(value, CultureInfo.InvariantCulture));
            if (t == typeof(char?)) return SqlOrmLowLevel.Reinterpret<char?, T>(value is string cs ? (cs.Length > 0 ? cs[0] : '\0') : Convert.ToChar(value, CultureInfo.InvariantCulture));
            if (t == typeof(Guid)) return SqlOrmLowLevel.Reinterpret<Guid, T>(value is string gs ? Guid.Parse(gs) : value is byte[] gb ? new Guid(gb) : (Guid)value);
            if (t == typeof(Guid?)) return SqlOrmLowLevel.Reinterpret<Guid?, T>(value is string gs ? Guid.Parse(gs) : value is byte[] gb ? new Guid(gb) : (Guid)value);
            if (t == typeof(DateTime)) return SqlOrmLowLevel.Reinterpret<DateTime, T>(value is DateOnly d ? d.ToDateTime(TimeOnly.MinValue) : value is DateTimeOffset dto ? dto.DateTime : value is string ds ? DateTime.Parse(ds, CultureInfo.InvariantCulture) : Convert.ToDateTime(value, CultureInfo.InvariantCulture));
            if (t == typeof(DateTime?)) return SqlOrmLowLevel.Reinterpret<DateTime?, T>(value is DateOnly d ? d.ToDateTime(TimeOnly.MinValue) : value is DateTimeOffset dto ? dto.DateTime : value is string ds ? DateTime.Parse(ds, CultureInfo.InvariantCulture) : Convert.ToDateTime(value, CultureInfo.InvariantCulture));
            if (t == typeof(DateTimeOffset)) return SqlOrmLowLevel.Reinterpret<DateTimeOffset, T>(value is DateTime dt ? new DateTimeOffset(dt) : value is string dtos ? DateTimeOffset.Parse(dtos, CultureInfo.InvariantCulture) : (DateTimeOffset)value);
            if (t == typeof(DateTimeOffset?)) return SqlOrmLowLevel.Reinterpret<DateTimeOffset?, T>(value is DateTime dt ? new DateTimeOffset(dt) : value is string dtos ? DateTimeOffset.Parse(dtos, CultureInfo.InvariantCulture) : (DateTimeOffset)value);
            if (t == typeof(DateOnly)) return SqlOrmLowLevel.Reinterpret<DateOnly, T>(value is DateTime ddt ? DateOnly.FromDateTime(ddt) : value is DateTimeOffset ddto ? DateOnly.FromDateTime(ddto.DateTime) : value is string dds ? DateOnly.Parse(dds, CultureInfo.InvariantCulture) : (DateOnly)value);
            if (t == typeof(DateOnly?)) return SqlOrmLowLevel.Reinterpret<DateOnly?, T>(value is DateTime ddt ? DateOnly.FromDateTime(ddt) : value is DateTimeOffset ddto ? DateOnly.FromDateTime(ddto.DateTime) : value is string dds ? DateOnly.Parse(dds, CultureInfo.InvariantCulture) : (DateOnly)value);
            if (t == typeof(TimeOnly)) return SqlOrmLowLevel.Reinterpret<TimeOnly, T>(value is TimeSpan tts ? TimeOnly.FromTimeSpan(tts) : value is DateTime tdt ? TimeOnly.FromDateTime(tdt) : value is DateTimeOffset tdto ? TimeOnly.FromDateTime(tdto.DateTime) : value is string ts ? TimeOnly.Parse(ts, CultureInfo.InvariantCulture) : (TimeOnly)value);
            if (t == typeof(TimeOnly?)) return SqlOrmLowLevel.Reinterpret<TimeOnly?, T>(value is TimeSpan tts ? TimeOnly.FromTimeSpan(tts) : value is DateTime tdt ? TimeOnly.FromDateTime(tdt) : value is DateTimeOffset tdto ? TimeOnly.FromDateTime(tdto.DateTime) : value is string ts ? TimeOnly.Parse(ts, CultureInfo.InvariantCulture) : (TimeOnly)value);
            if (t == typeof(TimeSpan)) return SqlOrmLowLevel.Reinterpret<TimeSpan, T>(value is TimeOnly to ? to.ToTimeSpan() : value is string tss ? TimeSpan.Parse(tss, CultureInfo.InvariantCulture) : (TimeSpan)value);
            if (t == typeof(TimeSpan?)) return SqlOrmLowLevel.Reinterpret<TimeSpan?, T>(value is TimeOnly to ? to.ToTimeSpan() : value is string tss ? TimeSpan.Parse(tss, CultureInfo.InvariantCulture) : (TimeSpan)value);
            if (t == typeof(byte[])) return SqlOrmLowLevel.Reinterpret<byte[], T>(value is SqlBinary sb ? sb.Value : (byte[])value);
            if (t == typeof(SqlChars)) return SqlOrmLowLevel.Reinterpret<SqlChars, T>(value is string scs ? new SqlChars(scs.ToCharArray()) : value is char[] scca ? new SqlChars(scca) : (SqlChars)value);
            if (t == typeof(SqlBytes)) return SqlOrmLowLevel.Reinterpret<SqlBytes, T>(value is byte[] sba ? new SqlBytes(sba) : (SqlBytes)value);
            if (t == typeof(SqlJson)) return SqlOrmLowLevel.Reinterpret<SqlJson, T>(value is string js ? new SqlJson(js) : (SqlJson)value);
            if (t == typeof(SqlXml)) return SqlOrmLowLevel.Reinterpret<SqlXml, T>(value is string xs ? CreateSqlXmlFromFragment(xs) : (SqlXml)value);
            if (t == typeof(SqlVector<float>)) return SqlOrmLowLevel.Reinterpret<SqlVector<float>, T>(value is SqlVector<Half> vh2f ? WidenHalfVector(vh2f) : value is ReadOnlyMemory<float> m ? new SqlVector<float>(m) : value is float[] fa ? new SqlVector<float>(fa) : value is string vs ? SqlVector<float>.Parse(vs) : (SqlVector<float>)value);
            if (t == typeof(SqlVector<float>?)) return SqlOrmLowLevel.Reinterpret<SqlVector<float>?, T>(value is SqlVector<Half> vh2fn ? (vh2fn.IsNull ? null : WidenHalfVector(vh2fn)) : value is ReadOnlyMemory<float> m ? new SqlVector<float>(m) : value is float[] fa ? new SqlVector<float>(fa) : value is string vs ? SqlVector<float>.Parse(vs) : (SqlVector<float>)value);
            if (t == typeof(SqlVector<Half>)) return SqlOrmLowLevel.Reinterpret<SqlVector<Half>, T>(value is ReadOnlyMemory<Half> mh ? new SqlVector<Half>(mh) : value is Half[] ha ? new SqlVector<Half>(ha) : (SqlVector<Half>)value);
            if (t == typeof(SqlVector<Half>?)) return SqlOrmLowLevel.Reinterpret<SqlVector<Half>?, T>(value is ReadOnlyMemory<Half> mh ? new SqlVector<Half>(mh) : value is Half[] ha ? new SqlVector<Half>(ha) : (SqlVector<Half>)value);
            Type? underlying = Nullable.GetUnderlyingType(t);
            Type effectiveEnumType = underlying ?? t;
            if (effectiveEnumType.IsEnum) return ConvertEnumScalar<T>(effectiveEnumType, isNullable: underlying is not null, value);
            return (T)value;
        }

        private static T ConvertEnumScalar<T>(Type enumType, bool isNullable, object value)
        {
            if (value is string s)
            {
                if (Enum.TryParse(enumType, s, ignoreCase: true, out object? parsed))
                {
                    return (T)parsed;
                }
                throw new FormatException($"Unable to parse '{s}' as enum type '{enumType.FullName}'.");
            }

            if (!isNullable)
            {
                return Type.GetTypeCode(enumType) switch
                {
                    TypeCode.Byte => SqlOrmLowLevel.Reinterpret<byte, T>(Convert.ToByte(value, CultureInfo.InvariantCulture)),
                    TypeCode.SByte => SqlOrmLowLevel.Reinterpret<sbyte, T>(Convert.ToSByte(value, CultureInfo.InvariantCulture)),
                    TypeCode.Int16 => SqlOrmLowLevel.Reinterpret<short, T>(Convert.ToInt16(value, CultureInfo.InvariantCulture)),
                    TypeCode.UInt16 => SqlOrmLowLevel.Reinterpret<ushort, T>(Convert.ToUInt16(value, CultureInfo.InvariantCulture)),
                    TypeCode.Int32 => SqlOrmLowLevel.Reinterpret<int, T>(Convert.ToInt32(value, CultureInfo.InvariantCulture)),
                    TypeCode.UInt32 => SqlOrmLowLevel.Reinterpret<uint, T>(Convert.ToUInt32(value, CultureInfo.InvariantCulture)),
                    TypeCode.Int64 => SqlOrmLowLevel.Reinterpret<long, T>(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
                    TypeCode.UInt64 => SqlOrmLowLevel.Reinterpret<ulong, T>(Convert.ToUInt64(value, CultureInfo.InvariantCulture)),
                    _ => (T)value
                };
            }

            object boxed = Type.GetTypeCode(enumType) switch
            {
                TypeCode.Byte => Enum.ToObject(enumType, Convert.ToByte(value, CultureInfo.InvariantCulture)),
                TypeCode.SByte => Enum.ToObject(enumType, Convert.ToSByte(value, CultureInfo.InvariantCulture)),
                TypeCode.Int16 => Enum.ToObject(enumType, Convert.ToInt16(value, CultureInfo.InvariantCulture)),
                TypeCode.UInt16 => Enum.ToObject(enumType, Convert.ToUInt16(value, CultureInfo.InvariantCulture)),
                TypeCode.Int32 => Enum.ToObject(enumType, Convert.ToInt32(value, CultureInfo.InvariantCulture)),
                TypeCode.UInt32 => Enum.ToObject(enumType, Convert.ToUInt32(value, CultureInfo.InvariantCulture)),
                TypeCode.Int64 => Enum.ToObject(enumType, Convert.ToInt64(value, CultureInfo.InvariantCulture)),
                TypeCode.UInt64 => Enum.ToObject(enumType, Convert.ToUInt64(value, CultureInfo.InvariantCulture)),
                _ => value
            };
            return (T)boxed;
        }

        internal static Task<T> CreateCanceledOrFaultedTask<T>(OperationCanceledException oce, CancellationToken ct)
        {
            if (oce.CancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(oce.CancellationToken);
            }
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(ct);
            }
            return Task.FromException<T>(oce);
        }

        internal static ValueTask<T> CreateCanceledOrFaultedValueTask<T>(OperationCanceledException oce, CancellationToken ct)
        {
            if (oce.CancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<T>(oce.CancellationToken);
            }
            if (ct.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<T>(ct);
            }
            return ValueTask.FromException<T>(oce);
        }

        private static bool TryUnwrapSqlType(object value, out object? unwrapped, out bool isNull)
        {
            switch (value)
            {
                case SqlBoolean v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlByte v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlInt16 v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlInt32 v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlInt64 v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlSingle v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlDouble v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlDecimal v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlMoney v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlDateTime v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlGuid v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlString v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlChars v: isNull = v.IsNull; unwrapped = isNull ? null : v.ToSqlString().Value; return true;
                case SqlBytes v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                case SqlBinary v: isNull = v.IsNull; unwrapped = isNull ? null : v.Value; return true;
                default: isNull = false; unwrapped = null; return false;
            }
        }

        private static SqlVector<float> WidenHalfVector(SqlVector<Half> halfVec)
        {
            if (halfVec.IsNull)
            {
                return SqlVector<float>.CreateNullFromServer(halfVec.Length);
            }
            ReadOnlySpan<Half> src = halfVec.Memory.Span;
            if (src.Length == 0)
            {
                return new SqlVector<float>(Array.Empty<float>(), (byte)MetaType.SqlVectorElementType.Float32, sizeof(float));
            }
            float[] dst = GC.AllocateUninitializedArray<float>(src.Length);
            SqlVector<float>.WidenHalfSpanToSingle(src, dst);
            return new SqlVector<float>(dst, (byte)MetaType.SqlVectorElementType.Float32, sizeof(float));
        }

        /// <summary>Reads a scalar column of type <typeparamref name="T"/> directly from <paramref name="reader"/>.</summary>
        public static T ReadScalarFromReader<T>(SqlDataReader reader, int ordinal)
        {
            var accessor = new SqlOrmRowAccessor(reader);
            Type t = typeof(T);
            if (t == typeof(SqlJson))
            {
                if (!reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _) || colDbType == SqlDbTypeExtensions.Json)
                    return accessor.TryGetSqlJson(ordinal, out SqlJson? j) ? SqlOrmLowLevel.Reinterpret<SqlJson, T>(j!) : SqlOrmLowLevel.Reinterpret<SqlJson, T>(SqlJson.Null);
                return accessor.IsDBNull(ordinal) ? NullScalarValue<T>() : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(SqlXml))
            {
                if (!reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _) || colDbType == SqlDbType.Xml)
                    return accessor.TryGetSqlXml(ordinal, out SqlXml? x) ? SqlOrmLowLevel.Reinterpret<SqlXml, T>(x!) : SqlOrmLowLevel.Reinterpret<SqlXml, T>(SqlXml.Null);
                return accessor.IsDBNull(ordinal) ? NullScalarValue<T>() : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(SqlVector<float>))
            {
                bool hasMeta = reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _);
                if (hasMeta && colDbType == SqlDbTypeExtensions.Vector)
                    return SqlOrmLowLevel.Reinterpret<SqlVector<float>, T>(reader.GetOrmVector<float>(ordinal));
                if (!hasMeta)
                    return accessor.TryGetVector(ordinal, out SqlVector<float> vf)
                        ? SqlOrmLowLevel.Reinterpret<SqlVector<float>, T>(vf)
                        : SqlOrmLowLevel.Reinterpret<SqlVector<float>, T>(SqlVector<float>.CreateNull(0));
                return accessor.IsDBNull(ordinal) ? NullScalarValue<T>() : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(SqlVector<float>?))
            {
                if (!reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _) || colDbType == SqlDbTypeExtensions.Vector)
                    return accessor.TryGetVector(ordinal, out SqlVector<float> vf) ? SqlOrmLowLevel.Reinterpret<SqlVector<float>?, T>(vf) : default!;
                return accessor.IsDBNull(ordinal) ? default! : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(SqlVector<Half>))
            {
                bool hasMeta = reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _);
                if (hasMeta && colDbType == SqlDbTypeExtensions.Vector)
                    return SqlOrmLowLevel.Reinterpret<SqlVector<Half>, T>(reader.GetOrmVector<Half>(ordinal));
                if (!hasMeta)
                    return accessor.TryGetVector(ordinal, out SqlVector<Half> vh)
                        ? SqlOrmLowLevel.Reinterpret<SqlVector<Half>, T>(vh)
                        : SqlOrmLowLevel.Reinterpret<SqlVector<Half>, T>(SqlVector<Half>.CreateNull(0));
                return accessor.IsDBNull(ordinal) ? NullScalarValue<T>() : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(SqlVector<Half>?))
            {
                if (!reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _) || colDbType == SqlDbTypeExtensions.Vector)
                    return accessor.TryGetVector(ordinal, out SqlVector<Half> vh) ? SqlOrmLowLevel.Reinterpret<SqlVector<Half>?, T>(vh) : default!;
                return accessor.IsDBNull(ordinal) ? default! : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(DateOnly)) return accessor.TryGetDateOnly(ordinal, out DateOnly d) ? SqlOrmLowLevel.Reinterpret<DateOnly, T>(d) : default!;
            if (t == typeof(DateOnly?)) return accessor.TryGetDateOnly(ordinal, out DateOnly d) ? SqlOrmLowLevel.Reinterpret<DateOnly?, T>(d) : default!;
            if (t == typeof(TimeOnly)) return accessor.TryGetTimeOnly(ordinal, out TimeOnly to) ? SqlOrmLowLevel.Reinterpret<TimeOnly, T>(to) : default!;
            if (t == typeof(TimeOnly?)) return accessor.TryGetTimeOnly(ordinal, out TimeOnly to) ? SqlOrmLowLevel.Reinterpret<TimeOnly?, T>(to) : default!;
            if (t == typeof(char))
            {
                if (!reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _) ||
                    colDbType is SqlDbType.Char or SqlDbType.NChar or SqlDbType.VarChar or SqlDbType.NVarChar or SqlDbType.Text or SqlDbType.NText)
                    return accessor.TryGetChar(ordinal, out char ch) ? SqlOrmLowLevel.Reinterpret<char, T>(ch) : default!;
                return accessor.IsDBNull(ordinal) ? default! : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(char?))
            {
                if (!reader.TryGetOrmColumnSqlDbType(ordinal, out SqlDbType colDbType, out _) ||
                    colDbType is SqlDbType.Char or SqlDbType.NChar or SqlDbType.VarChar or SqlDbType.NVarChar or SqlDbType.Text or SqlDbType.NText)
                    return accessor.TryGetChar(ordinal, out char ch) ? SqlOrmLowLevel.Reinterpret<char?, T>(ch) : default!;
                return accessor.IsDBNull(ordinal) ? default! : ConvertScalar<T>(accessor.GetValue(ordinal));
            }
            if (t == typeof(byte[])) return accessor.TryGetBytes(ordinal, out byte[]? bytes) ? SqlOrmLowLevel.Reinterpret<byte[], T>(bytes!) : default!;

            Type? ft = reader.GetFieldType(reader.ResolveOrmColumnOrdinal(ordinal));
            if (ft == typeof(int))
            {
                if (t == typeof(int)) return accessor.TryGetInt32(ordinal, out int i32) ? SqlOrmLowLevel.Reinterpret<int, T>(i32) : default!;
                if (t == typeof(int?)) return accessor.TryGetInt32(ordinal, out int i32) ? SqlOrmLowLevel.Reinterpret<int?, T>(i32) : default!;
            }
            if (ft == typeof(long))
            {
                if (t == typeof(long)) return accessor.TryGetInt64(ordinal, out long i64) ? SqlOrmLowLevel.Reinterpret<long, T>(i64) : default!;
                if (t == typeof(long?)) return accessor.TryGetInt64(ordinal, out long i64) ? SqlOrmLowLevel.Reinterpret<long?, T>(i64) : default!;
            }
            if (t == typeof(string) && ft == typeof(string)) return accessor.TryGetString(ordinal, out string? s) ? SqlOrmLowLevel.Reinterpret<string, T>(s!) : default!;
            if (ft == typeof(bool))
            {
                if (t == typeof(bool)) return accessor.TryGetBoolean(ordinal, out bool b) ? SqlOrmLowLevel.Reinterpret<bool, T>(b) : default!;
                if (t == typeof(bool?)) return accessor.TryGetBoolean(ordinal, out bool b) ? SqlOrmLowLevel.Reinterpret<bool?, T>(b) : default!;
            }
            if (ft == typeof(Guid))
            {
                if (t == typeof(Guid)) return accessor.TryGetGuid(ordinal, out Guid g) ? SqlOrmLowLevel.Reinterpret<Guid, T>(g) : default!;
                if (t == typeof(Guid?)) return accessor.TryGetGuid(ordinal, out Guid g) ? SqlOrmLowLevel.Reinterpret<Guid?, T>(g) : default!;
            }
            if (ft == typeof(decimal))
            {
                if (t == typeof(decimal)) return accessor.TryGetDecimal(ordinal, out decimal dec) ? SqlOrmLowLevel.Reinterpret<decimal, T>(dec) : default!;
                if (t == typeof(decimal?)) return accessor.TryGetDecimal(ordinal, out decimal dec) ? SqlOrmLowLevel.Reinterpret<decimal?, T>(dec) : default!;
            }
            if (ft == typeof(double))
            {
                if (t == typeof(double)) return accessor.TryGetDouble(ordinal, out double dbl) ? SqlOrmLowLevel.Reinterpret<double, T>(dbl) : default!;
                if (t == typeof(double?)) return accessor.TryGetDouble(ordinal, out double dbl) ? SqlOrmLowLevel.Reinterpret<double?, T>(dbl) : default!;
            }
            if (ft == typeof(float))
            {
                if (t == typeof(float)) return accessor.TryGetFloat(ordinal, out float flt) ? SqlOrmLowLevel.Reinterpret<float, T>(flt) : default!;
                if (t == typeof(float?)) return accessor.TryGetFloat(ordinal, out float flt) ? SqlOrmLowLevel.Reinterpret<float?, T>(flt) : default!;
            }
            if (ft == typeof(DateTime))
            {
                if (t == typeof(DateTime)) return accessor.TryGetDateTime(ordinal, out DateTime dt) ? SqlOrmLowLevel.Reinterpret<DateTime, T>(dt) : default!;
                if (t == typeof(DateTime?)) return accessor.TryGetDateTime(ordinal, out DateTime dt) ? SqlOrmLowLevel.Reinterpret<DateTime?, T>(dt) : default!;
            }
            if (ft == typeof(DateTimeOffset))
            {
                if (t == typeof(DateTimeOffset)) return accessor.TryGetDateTimeOffset(ordinal, out DateTimeOffset dto) ? SqlOrmLowLevel.Reinterpret<DateTimeOffset, T>(dto) : default!;
                if (t == typeof(DateTimeOffset?)) return accessor.TryGetDateTimeOffset(ordinal, out DateTimeOffset dto) ? SqlOrmLowLevel.Reinterpret<DateTimeOffset?, T>(dto) : default!;
            }
            if (ft == typeof(TimeSpan))
            {
                if (t == typeof(TimeSpan)) return accessor.TryGetTimeSpan(ordinal, out TimeSpan ts) ? SqlOrmLowLevel.Reinterpret<TimeSpan, T>(ts) : default!;
                if (t == typeof(TimeSpan?)) return accessor.TryGetTimeSpan(ordinal, out TimeSpan ts) ? SqlOrmLowLevel.Reinterpret<TimeSpan?, T>(ts) : default!;
            }
            if (ft == typeof(short))
            {
                if (t == typeof(short)) return accessor.TryGetInt16(ordinal, out short i16) ? SqlOrmLowLevel.Reinterpret<short, T>(i16) : default!;
                if (t == typeof(short?)) return accessor.TryGetInt16(ordinal, out short i16) ? SqlOrmLowLevel.Reinterpret<short?, T>(i16) : default!;
            }
            if (ft == typeof(byte))
            {
                if (t == typeof(byte)) return accessor.TryGetByte(ordinal, out byte u8) ? SqlOrmLowLevel.Reinterpret<byte, T>(u8) : default!;
                if (t == typeof(byte?)) return accessor.TryGetByte(ordinal, out byte u8) ? SqlOrmLowLevel.Reinterpret<byte?, T>(u8) : default!;
            }

            return accessor.IsDBNull(ordinal) ? NullScalarValue<T>() : ConvertScalar<T>(accessor.GetValue(ordinal));
        }

        internal static bool IsKnownScalarType<T>()
        {
            Type t = typeof(T);
            Type? underlying = Nullable.GetUnderlyingType(t);
            if (underlying is not null) t = underlying;
            if (t.IsEnum || Type.GetTypeCode(t) is >= TypeCode.Boolean and <= TypeCode.String) return true;
            return t == typeof(Guid) || t == typeof(DateTimeOffset) || t == typeof(DateOnly) ||
                   t == typeof(TimeOnly) || t == typeof(TimeSpan) || t == typeof(byte[]) ||
                   t == typeof(SqlJson) || t == typeof(SqlXml) || t == typeof(SqlChars) || t == typeof(SqlBytes) ||
                   t == typeof(object) || t == typeof(SqlVector<float>) || t == typeof(SqlVector<Half>) ||
                   SqlUdtRegistry.TryGet(t, out _);
        }

        private static SqlXml CreateSqlXmlFromFragment(string xml)
        {
            // Match SqlCachedBuffer.ToSqlXml() (UTF-16 LE BOM + UTF-16 LE payload) so SQL Server XML fragments (multiple roots, text-only, empty) succeed.
            if (xml.Length == 0)
            {
                return new SqlXml(new MemoryStream(Array.Empty<byte>(), writable: false));
            }

            int byteCount = System.Text.Encoding.Unicode.GetByteCount(xml);
            byte[] bytes = GC.AllocateUninitializedArray<byte>(checked(2 + byteCount));
            bytes[0] = 0xFF;
            bytes[1] = 0xFE;
            System.Text.Encoding.Unicode.GetBytes(xml, bytes.AsSpan(2));
            return new SqlXml(new MemoryStream(bytes, writable: false));
        }

        internal static bool TryReadWithMapperOrScalar<T>([NotNullWhen(true)] out ISqlRowMaterializer<T>? materializer)
        {
            if (SqlRowMapperRegistry.TryGet<T>(out materializer)) return true;
            if (IsKnownScalarType<T>()) return false;
            throw new InvalidOperationException(
                $"No zero-reflection row materializer is registered for '{typeof(T).FullName}'. " +
                $"Annotate '{typeof(T).Name}' with [SqlMap] or [SqlRowSource], or call SqlRowMapperRegistry.Register<{typeof(T).Name}>(...).");
        }

        internal static object? CoerceParameterValue(object? value, SqlDbType? dbType)
        {
            if (value is null) return dbType == SqlDbType.Structured ? null : DBNull.Value;
            if (value is DBNull) return DBNull.Value;
            if (value is char c) return SqlParameter.GetCachedAsciiCharString(c);
            if (value is sbyte sb) return (short)sb;
            if (value is ushort us) return (int)us;
            if (value is uint ui) return (long)ui;
            if (value is ulong ul) return (decimal)ul;
            if (value is ReadOnlyMemory<byte> rom)
            {
                return MemoryMarshal.TryGetArray(rom, out ArraySegment<byte> seg) && seg.Offset == 0 && seg.Array is not null && seg.Count == seg.Array.Length
                    ? seg.Array
                    : rom.ToArray();
            }
            if (value is Memory<byte> mem)
            {
                return MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)mem, out ArraySegment<byte> seg) && seg.Offset == 0 && seg.Array is not null && seg.Count == seg.Array.Length
                    ? seg.Array
                    : mem.ToArray();
            }
            if (value is ArraySegment<byte> byteSeg)
            {
                return byteSeg.Array is null
                    ? DBNull.Value
                    : (byteSeg.Offset == 0 && byteSeg.Count == byteSeg.Array.Length ? byteSeg.Array : byteSeg.AsSpan().ToArray());
            }
            if (value is Enum e)
            {
                if (dbType is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.Char or SqlDbType.Text or SqlDbType.NText)
                {
                    return e.ToString();
                }
                return Type.GetTypeCode(e.GetType()) switch
                {
                    TypeCode.Byte => Convert.ToByte(e, CultureInfo.InvariantCulture),
                    TypeCode.SByte => (short)Convert.ToSByte(e, CultureInfo.InvariantCulture),
                    TypeCode.Int16 => Convert.ToInt16(e, CultureInfo.InvariantCulture),
                    TypeCode.UInt16 => (int)Convert.ToUInt16(e, CultureInfo.InvariantCulture),
                    TypeCode.Int32 => Convert.ToInt32(e, CultureInfo.InvariantCulture),
                    TypeCode.UInt32 => (long)Convert.ToUInt32(e, CultureInfo.InvariantCulture),
                    TypeCode.Int64 => Convert.ToInt64(e, CultureInfo.InvariantCulture),
                    TypeCode.UInt64 => (decimal)Convert.ToUInt64(e, CultureInfo.InvariantCulture),
                    _ => value
                };
            }
            if (value is DateOnly d && dbType.HasValue && dbType.Value != SqlDbType.Date)
            {
                if (dbType.Value == SqlDbType.DateTimeOffset) return new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue));
                if (dbType.Value is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.Char) return d.ToString("O", CultureInfo.InvariantCulture);
                return d.ToDateTime(TimeOnly.MinValue);
            }
            if (value is TimeOnly t && dbType.HasValue && dbType.Value != SqlDbType.Time)
            {
                if (dbType.Value == SqlDbType.DateTime2) return DateOnly.MinValue.ToDateTime(t);
                if (dbType.Value is SqlDbType.DateTime or SqlDbType.SmallDateTime) return new DateOnly(1900, 1, 1).ToDateTime(t);
                if (dbType.Value is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.Char) return t.ToString("O", CultureInfo.InvariantCulture);
                return t.ToTimeSpan();
            }
            return value;
        }

        internal static bool NeedsExplicitOutputSize(SqlDbType dbType) => dbType is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.VarBinary;

        private static SqlParameter AddSimpleParam(SqlCommand cmd, string name, SqlDbType dbType, object? value, ParameterDirection dir)
        { ArgumentNullException.ThrowIfNull(cmd); var p = new SqlParameter { ParameterName = NormalizeParamName(name), SqlDbType = dbType, Direction = dir, Value = value }; cmd.Parameters.Add(p); return p; }
        private static SqlParameter AddDecimalParam(SqlCommand cmd, string name, object value, byte precision, byte scale, bool hasScale, ParameterDirection dir)
        { SqlParameter p = AddSimpleParam(cmd, name, SqlDbType.Decimal, value, dir); if (precision > 0) p.Precision = precision; if (hasScale) p.Scale = scale; return p; }
        private static void AddInferredParam(SqlCommand cmd, string name, object? value)
        {
            (SqlDbType? dbType, int? size, string? udtTypeName) = SqlDynamicParameters.InferTypeSizeAndUdt(value, ParameterDirection.Input, null);
            var p = new SqlParameter { ParameterName = NormalizeParamName(name), Direction = ParameterDirection.Input };
            if (dbType.HasValue) p.SqlDbType = dbType.Value;
            p.Value = CoerceParameterValue(value, dbType);
            if (size.HasValue && (!dbType.HasValue || dbType.Value is not (SqlDbTypeExtensions.Vector or SqlDbType.Udt))) p.Size = size.Value;
            if (!string.IsNullOrEmpty(udtTypeName)) p.UdtTypeName = udtTypeName;
            cmd.Parameters.Add(p);
        }

        private delegate void SlotParamBinder<in T>(SqlCommand cmd, ref int slot, string name, T value);
    }
}
