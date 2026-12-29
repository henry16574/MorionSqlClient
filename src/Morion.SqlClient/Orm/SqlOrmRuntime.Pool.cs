using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;

#nullable enable

namespace Morion.SqlClient
{
    public static partial class SqlOrmRuntime
    {
        /// <summary>Rents a <see cref="SqlCommand"/> from the connection's ORM command pool and configures it for execution.</summary>
        public static SqlCommand RentCommand(
            SqlConnection connection,
            string sql,
            SqlTransaction? transaction,
            int? commandTimeout,
            CommandType? commandType,
            bool expectSlotBinding = false)
        {
            SqlCommand cmd = SqlConnection.RentOrmCommand(connection, sql, transaction, commandTimeout, commandType);
            if (!expectSlotBinding)
            {
                SqlCommand.TrimOrmParameters(cmd, 0);
            }

            return cmd;
        }

        /// <summary>Returns a rented <see cref="SqlCommand"/> to the connection's ORM command pool (or disposes it if unowned).</summary>
        public static void ReturnCommand(SqlConnection? connection, SqlCommand? command)
        {
            if (command is null)
            {
                return;
            }

            if (connection is not null)
            {
                SqlConnection.ReturnOrmCommand(connection, command);
            }
            else
            {
                command.DetachNonPooledParametersOnDrop();
                command.Dispose();
            }
        }

        /// <summary>Trims any leftover pooled parameters beyond <paramref name="boundCount"/> slots back into the connection parameter pool.</summary>
        public static void TrimParameters(SqlCommand cmd, int boundCount) => SqlCommand.TrimOrmParameters(cmd, boundCount);

        /// <summary>Binds a typed <see cref="bool"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, bool value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Bit, 0, 0, false, dir, out _); p.SetPrimitiveBool(value); return p; }

        /// <summary>Binds a typed nullable <see cref="bool"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, bool? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.Bit, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="byte"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, byte value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.TinyInt, 0, 0, false, dir, out _); p.SetPrimitiveByte(value); return p; }

        /// <summary>Binds a typed nullable <see cref="byte"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, byte? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.TinyInt, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="short"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, short value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.SmallInt, 0, 0, false, dir, out _); p.SetPrimitiveInt16(value); return p; }

        /// <summary>Binds a typed nullable <see cref="short"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, short? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.SmallInt, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="int"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, int value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Int, 0, 0, false, dir, out _); p.SetPrimitiveInt32(value); return p; }

        /// <summary>Binds a typed nullable <see cref="int"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, int? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.Int, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="long"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, long value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.BigInt, 0, 0, false, dir, out _); p.SetPrimitiveInt64(value); return p; }

        /// <summary>Binds a typed nullable <see cref="long"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, long? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.BigInt, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="float"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, float value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Real, 0, 0, false, dir, out _); p.SetPrimitiveFloat(value); return p; }

        /// <summary>Binds a typed nullable <see cref="float"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, float? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.Real, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="double"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, double value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Float, 0, 0, false, dir, out _); p.SetPrimitiveDouble(value); return p; }

        /// <summary>Binds a typed nullable <see cref="double"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, double? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.Float, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="decimal"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, decimal value, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, bool hasScale = false)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Decimal, precision, scale, hasScale || scale > 0, dir, out _); p.SetPrimitiveDecimal(value); return p; }

        /// <summary>Binds a typed nullable <see cref="decimal"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, decimal? value, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, bool hasScale = false)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, precision, scale, dir, hasScale) : SqlCommand.BindOrmDecimalParam(cmd, slot, name, DBNull.Value, precision, scale, dir, hasScale);

        /// <summary>Binds a typed <see cref="decimal"/> parameter at <paramref name="slot"/> with explicit precision and scale.</summary>
        public static SqlParameter SetDecimalParam(SqlCommand cmd, int slot, string name, decimal value, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, bool hasScale = false)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Decimal, precision, scale, hasScale || scale > 0, dir, out _); p.SetPrimitiveDecimal(value); return p; }

        /// <summary>Binds a typed nullable <see cref="decimal"/> parameter at <paramref name="slot"/> with explicit precision and scale.</summary>
        public static SqlParameter SetDecimalParam(SqlCommand cmd, int slot, string name, decimal? value, byte precision = 0, byte scale = 0, ParameterDirection dir = ParameterDirection.Input, bool hasScale = false)
            => SqlCommand.BindOrmDecimalParam(cmd, slot, name, value.HasValue ? value.Value : DBNull.Value, precision, scale, dir, hasScale);

        /// <summary>Binds a typed <see cref="string"/> parameter at <paramref name="slot"/> with plan-cache-friendly sizing.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, string? value, int size = -1, SqlDbType dbType = SqlDbType.NVarChar, ParameterDirection dir = ParameterDirection.Input)
        {
            object val = (object?)value ?? DBNull.Value;
            if (dbType == SqlDbTypeExtensions.Json || dbType == SqlDbType.Xml)
            {
                return size >= 0
                    ? SqlCommand.BindOrmParam(cmd, slot, name, dbType, val, size, dir)
                    : SqlCommand.BindOrmParam(cmd, slot, name, dbType, val, dir);
            }

            int effectiveSize;
            if (size >= 0)
            {
                effectiveSize = size;
            }
            else if (dbType == SqlDbType.NVarChar)
            {
                effectiveSize = dir == ParameterDirection.Input ? (value is { Length: > 4000 } ? -1 : 4000) : -1;
            }
            else if (dbType == SqlDbType.VarChar)
            {
                effectiveSize = dir == ParameterDirection.Input ? (value is { Length: > 8000 } ? -1 : 8000) : -1;
            }
            else
            {
                effectiveSize = 0;
            }
            return SqlCommand.BindOrmParam(cmd, slot, name, dbType, val, effectiveSize, dir);
        }

        /// <summary>Binds a typed <see cref="char"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, char value, ParameterDirection dir = ParameterDirection.Input)
            => SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.NChar, SqlParameter.GetCachedAsciiCharString(value), 1, dir);

        /// <summary>Binds a typed nullable <see cref="char"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, char? value, ParameterDirection dir = ParameterDirection.Input)
            => SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.NChar, value.HasValue ? SqlParameter.GetCachedAsciiCharString(value.Value) : DBNull.Value, 1, dir);

        /// <summary>Binds a typed <see cref="Guid"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, Guid value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.UniqueIdentifier, 0, 0, false, dir, out _); p.SetPrimitiveGuid(value); return p; }

        /// <summary>Binds a typed nullable <see cref="Guid"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, Guid? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.UniqueIdentifier, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="DateTime"/> parameter mapped to <see cref="SqlDbType.DateTime2"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, DateTime value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.DateTime2, 0, scale, hasScale || scale > 0, dir, out _); p.SetPrimitiveDateTime(value); return p; }

        /// <summary>Binds a typed nullable <see cref="DateTime"/> parameter mapped to <see cref="SqlDbType.DateTime2"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, DateTime? value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir, scale, hasScale) : SqlCommand.BindOrmTypedParam(cmd, slot, name, SqlDbType.DateTime2, DBNull.Value, -1, 0, scale, dir, null, hasScale);

        /// <summary>Binds a typed <see cref="DateTimeOffset"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, DateTimeOffset value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.DateTimeOffset, 0, scale, hasScale || scale > 0, dir, out _); p.SetPrimitiveDateTimeOffset(value); return p; }

        /// <summary>Binds a typed nullable <see cref="DateTimeOffset"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, DateTimeOffset? value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir, scale, hasScale) : SqlCommand.BindOrmTypedParam(cmd, slot, name, SqlDbType.DateTimeOffset, DBNull.Value, -1, 0, scale, dir, null, hasScale);

        /// <summary>Binds a typed <see cref="DateOnly"/> parameter mapped to <see cref="SqlDbType.Date"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, DateOnly value, ParameterDirection dir = ParameterDirection.Input)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Date, 0, 0, false, dir, out _); p.SetPrimitiveDateOnly(value); return p; }

        /// <summary>Binds a typed nullable <see cref="DateOnly"/> parameter mapped to <see cref="SqlDbType.Date"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, DateOnly? value, ParameterDirection dir = ParameterDirection.Input)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir) : SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.Date, DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="TimeOnly"/> parameter mapped to <see cref="SqlDbType.Time"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, TimeOnly value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Time, 0, scale, hasScale || scale > 0, dir, out _); p.SetPrimitiveTimeOnly(value); return p; }

        /// <summary>Binds a typed nullable <see cref="TimeOnly"/> parameter mapped to <see cref="SqlDbType.Time"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, TimeOnly? value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir, scale, hasScale) : SqlCommand.BindOrmTypedParam(cmd, slot, name, SqlDbType.Time, DBNull.Value, -1, 0, scale, dir, null, hasScale);

        /// <summary>Binds a typed <see cref="TimeSpan"/> parameter mapped to <see cref="SqlDbType.Time"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, TimeSpan value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
        { SqlParameter p = SqlCommand.BindOrmPrimitiveSlot(cmd, slot, name, SqlDbType.Time, 0, scale, hasScale || scale > 0, dir, out _); p.SetPrimitiveTimeSpan(value); return p; }

        /// <summary>Binds a typed nullable <see cref="TimeSpan"/> parameter mapped to <see cref="SqlDbType.Time"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, TimeSpan? value, ParameterDirection dir = ParameterDirection.Input, byte scale = 0, bool hasScale = false)
            => value.HasValue ? SetParam(cmd, slot, name, value.Value, dir, scale, hasScale) : SqlCommand.BindOrmTypedParam(cmd, slot, name, SqlDbType.Time, DBNull.Value, -1, 0, scale, dir, null, hasScale);

        /// <summary>Binds a typed <see cref="byte"/>[] parameter mapped to <see cref="SqlDbType.VarBinary"/> at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, byte[]? value, int size = -1, ParameterDirection dir = ParameterDirection.Input)
        {
            int effectiveSize = size >= 0 ? size : (dir == ParameterDirection.Input ? (value is { Length: > 8000 } ? -1 : 8000) : -1);
            return SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.VarBinary, (object?)value ?? DBNull.Value, effectiveSize, dir);
        }

        /// <summary>Binds a typed <see cref="SqlJson"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, SqlJson? value, ParameterDirection dir = ParameterDirection.Input)
            => SqlCommand.BindOrmParam(cmd, slot, name, SqlDbTypeExtensions.Json, (object?)value ?? DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="SqlXml"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetParam(SqlCommand cmd, int slot, string name, SqlXml? value, ParameterDirection dir = ParameterDirection.Input)
            => SqlCommand.BindOrmParam(cmd, slot, name, SqlDbType.Xml, (object?)value ?? DBNull.Value, dir);

        /// <summary>Binds a typed <see cref="SqlVector{T}"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetVectorParam<T>(SqlCommand cmd, int slot, string name, SqlVector<T> value, ParameterDirection dir = ParameterDirection.Input) where T : unmanaged
            => SqlCommand.BindOrmParam(cmd, slot, name, SqlDbTypeExtensions.Vector, value, dir);

        /// <summary>Binds a typed nullable <see cref="SqlVector{T}"/> parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetVectorParam<T>(SqlCommand cmd, int slot, string name, SqlVector<T>? value, ParameterDirection dir = ParameterDirection.Input) where T : unmanaged
            => SqlCommand.BindOrmParam(cmd, slot, name, SqlDbTypeExtensions.Vector, value.HasValue ? value.Value : DBNull.Value, dir);

        /// <summary>Binds a SQL Server UDT parameter at <paramref name="slot"/>.</summary>
        public static SqlParameter SetUdtParam(SqlCommand cmd, int slot, string name, object? value, string udtTypeName, ParameterDirection dir = ParameterDirection.Input)
            => SqlCommand.BindOrmTypedParam(cmd, slot, name, SqlDbType.Udt, value ?? DBNull.Value, size: -1, precision: 0, scale: 0, direction: dir, typeName: udtTypeName);

        /// <summary>Binds a Table-Valued Parameter at <paramref name="slot"/> and registers its <see cref="DbDataReader"/> for post-execution disposal.</summary>
        public static SqlParameter SetTvpParam(SqlCommand cmd, int slot, string name, string typeName, DbDataReader? reader, ref List<DbDataReader>? tvpReaders)
        {
            if (reader is not null)
            {
                (tvpReaders ??= new List<DbDataReader>()).Add(reader);
            }

            return SqlCommand.BindOrmTypedParam(cmd, slot, name, SqlDbType.Structured, reader, size: -1, precision: 0, scale: 0, direction: ParameterDirection.Input, typeName: typeName);
        }

        /// <summary>Binds an explicitly typed parameter at <paramref name="slot"/>, converting <see cref="DateOnly"/>, <see cref="TimeOnly"/>, and <see cref="char"/> cleanly without reflection.</summary>
        public static SqlParameter SetTypedParam(
            SqlCommand cmd,
            int slot,
            string name,
            object? value,
            SqlDbType dbType,
            int size = -1,
            byte precision = 0,
            byte scale = 0,
            ParameterDirection dir = ParameterDirection.Input,
            string? typeName = null,
            bool hasScale = false)
        {
            object? coerced = CoerceParameterValue(value, dbType);
            int effectiveSize = size;
            if (effectiveSize < 0 && dbType != SqlDbTypeExtensions.Vector && dbType != SqlDbType.Structured && dbType != SqlDbType.Udt)
            {
                if (dir == ParameterDirection.Input && coerced is string s && dbType == SqlDbType.NVarChar)
                {
                    effectiveSize = s.Length > 4000 ? -1 : 4000;
                }
                else if (dir == ParameterDirection.Input && coerced is string s2 && dbType == SqlDbType.VarChar)
                {
                    effectiveSize = s2.Length > 8000 ? -1 : 8000;
                }
                else if (dir == ParameterDirection.Input && coerced is byte[] b && dbType == SqlDbType.VarBinary)
                {
                    effectiveSize = b.Length > 8000 ? -1 : 8000;
                }
                else if (dir == ParameterDirection.Input && coerced is SqlString ss && dbType == SqlDbType.NVarChar)
                {
                    effectiveSize = !ss.IsNull && ss.Value.Length > 4000 ? -1 : 4000;
                }
                else if (dir == ParameterDirection.Input && coerced is SqlString ss2 && dbType == SqlDbType.VarChar)
                {
                    effectiveSize = !ss2.IsNull && ss2.Value.Length > 8000 ? -1 : 8000;
                }
                else if (dir == ParameterDirection.Input && coerced is SqlBinary sb && dbType == SqlDbType.VarBinary)
                {
                    effectiveSize = !sb.IsNull && sb.Length > 8000 ? -1 : 8000;
                }
                else if (dir == ParameterDirection.Input && coerced == DBNull.Value)
                {
                    effectiveSize = dbType == SqlDbType.NVarChar
                        ? 4000
                        : (dbType is SqlDbType.VarChar or SqlDbType.VarBinary ? 8000 : -1);
                }
                else if (dir != ParameterDirection.Input && NeedsExplicitOutputSize(dbType))
                {
                    effectiveSize = -1;
                }
            }

            return SqlCommand.BindOrmTypedParam(cmd, slot, name, dbType, coerced, effectiveSize, precision, scale, dir, typeName, hasScale);
        }

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="int"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<int>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, int v) => SetParam(c, s++, n, v), isSlotBased: true);

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="long"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<long>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, long v) => SetParam(c, s++, n, v), isSlotBased: true);

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="short"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<short>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, short v) => SetParam(c, s++, n, v), isSlotBased: true);

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="byte"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<byte>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, byte v) => SetParam(c, s++, n, v), isSlotBased: true);

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="string"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<string?>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, string? v) => SetParam(c, s++, n, v), isSlotBased: true);

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="Guid"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<Guid>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, Guid v) => SetParam(c, s++, n, v), isSlotBased: true);

        /// <summary>Expands an <c>IN @Param</c> placeholder into indexed pooled <see cref="decimal"/> parameter slots starting at <paramref name="slot"/>.</summary>
        public static void ExpandInClause(SqlCommand cmd, ref int slot, string paramName, IEnumerable<decimal>? values)
            => ExpandInClauseCore(cmd, ref slot, paramName, values, static (SqlCommand c, ref int s, string n, decimal v) => SetParam(c, s++, n, v), isSlotBased: true);
    }
}
