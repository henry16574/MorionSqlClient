// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Morion.SqlClient;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlBulkCopy
    {
        /// <summary>
        /// Zero-boxing fast write for <see cref="ISqlTypedRowSource"/> columns when the source CLR type
        /// matches the destination SQL Server column type. Returns <see langword="false"/> to fall back
        /// to the general conversion path when a type coercion or non-standard column is encountered.
        /// </summary>
        internal bool TryWriteTypedColumn(
            ISqlTypedRowSource typed,
            int col,
            out ValueTask<bool> pendingWrite)
        {
            pendingWrite = default;
            var mapping = _sortedColumnMappings[col];
            int srcOrd = mapping._sourceColumnOrdinal;
            TdsColumnMetadata metadata = mapping._metadata;

            if (typed.IsNull(srcOrd))
            {
                if (!metadata.IsNullable)
                {
                    throw SQL.BulkLoadBulkLoadNotAllowDBNull(metadata.column);
                }
                _parser.WriteBulkCopyNullFast(metadata, _stateObj);
                return true;
            }

            SqlDbType destType = metadata.DbType;
            SqlDbType srcType = typed.GetColumnSqlDbType(srcOrd);

            if (srcType != destType &&
                !((srcType == SqlDbType.DateTime2 && destType == SqlDbType.DateTime) ||
                  (srcType == SqlDbType.DateTime && destType == SqlDbType.DateTime2)))
            {
                return false;
            }

            switch (destType)
            {
                case SqlDbType.Bit:
                    _parser.WriteBulkCopyBoolFast(typed.GetBooleanDirect(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.TinyInt:
                    _parser.WriteBulkCopyByteFast(typed.GetByteDirect(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.SmallInt:
                    _parser.WriteBulkCopyInt16Fast(typed.GetInt16Direct(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.Int:
                    _parser.WriteBulkCopyInt32Fast(typed.GetInt32Direct(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.BigInt:
                    _parser.WriteBulkCopyInt64Fast(typed.GetInt64Direct(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.Real:
                    _parser.WriteBulkCopyFloatFast(typed.GetFloatDirect(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.Float:
                    _parser.WriteBulkCopyDoubleFast(typed.GetDoubleDirect(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.UniqueIdentifier:
                    _parser.WriteBulkCopyGuidFast(typed.GetGuidDirect(srcOrd), _stateObj);
                    return true;

                case SqlDbType.Decimal:
                {
                    decimal decVal = typed.GetDecimalDirect(srcOrd);
                    try
                    {
                        _parser.WriteBulkCopyDecimalFast(decVal, metadata, _stateObj);
                    }
                    catch (Exception ex) when (ex is ArgumentException or OverflowException or SqlTypeException)
                    {
                        throw SQL.BulkLoadCannotConvertValue(
                            typeof(decimal),
                            metadata.MetaType,
                            metadata.Ordinal,
                            RowNumber,
                            false,
                            metadata.column,
                            decVal.ToString(CultureInfo.InvariantCulture),
                            ex);
                    }
                    return true;
                }

                case SqlDbType.DateTime:
                {
                    DateTime dtVal = typed.GetDateTimeDirect(srcOrd);
                    try
                    {
                        _parser.WriteBulkCopyDateTimeFast(dtVal, metadata, _stateObj);
                    }
                    catch (Exception ex) when (ex is SqlTypeException or OverflowException or ArgumentException)
                    {
                        throw SQL.BulkLoadCannotConvertValue(
                            typeof(DateTime),
                            metadata.MetaType,
                            metadata.Ordinal,
                            RowNumber,
                            false,
                            metadata.column,
                            dtVal.ToString(CultureInfo.InvariantCulture),
                            ex);
                    }
                    return true;
                }

                case SqlDbType.DateTime2:
                    _parser.WriteBulkCopyDateTime2Fast(typed.GetDateTimeDirect(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.DateTimeOffset:
                    _parser.WriteBulkCopyDateTimeOffsetFast(typed.GetDateTimeOffsetDirect(srcOrd), metadata, _stateObj);
                    return true;

                case SqlDbType.Time:
                {
                    TimeSpan tsVal = typed.GetTimeSpanDirect(srcOrd);
                    if (tsVal < TimeSpan.Zero || tsVal >= TimeSpan.FromDays(1))
                    {
                        throw SQL.BulkLoadCannotConvertValue(
                            typeof(TimeSpan),
                            metadata.MetaType,
                            metadata.Ordinal,
                            RowNumber,
                            false,
                            metadata.column,
                            tsVal.ToString(),
                            ADP.InvalidMetaDataValue());
                    }
                    _parser.WriteBulkCopyTimeFast(tsVal, metadata, _stateObj);
                    return true;
                }

                case SqlDbType.NVarChar:
                case SqlDbType.NChar:
                {
                    string? s = typed.GetStringDirect(srcOrd);
                    if (s is null)
                    {
                        if (!metadata.IsNullable)
                        {
                            throw SQL.BulkLoadBulkLoadNotAllowDBNull(metadata.column);
                        }
                        _parser.WriteBulkCopyNullFast(metadata, _stateObj);
                        return true;
                    }
                    if (!metadata.MetaType.IsLong && s.Length > (metadata.length >> 1))
                    {
                        return false;
                    }
                    ValueTask<bool> vt = _parser.WriteBulkCopyNStringFastAsync(s, metadata, _stateObj);
                    if (!vt.IsCompletedSuccessfully)
                    {
                        pendingWrite = vt;
                    }
                    else
                    {
                        _ = vt.GetAwaiter().GetResult();
                    }
                    return true;
                }

                case SqlDbType.VarBinary:
                case SqlDbType.Binary:
                {
                    byte[]? bytes = typed.GetBytesDirect(srcOrd);
                    if (bytes is null)
                    {
                        if (!metadata.IsNullable)
                        {
                            throw SQL.BulkLoadBulkLoadNotAllowDBNull(metadata.column);
                        }
                        _parser.WriteBulkCopyNullFast(metadata, _stateObj);
                        return true;
                    }
                    if (!metadata.MetaType.IsLong && bytes.Length > metadata.length)
                    {
                        return false;
                    }
                    ValueTask<bool> vt = _parser.WriteBulkCopyBytesFastAsync(bytes, metadata, _stateObj);
                    if (!vt.IsCompletedSuccessfully)
                    {
                        pendingWrite = vt;
                    }
                    else
                    {
                        _ = vt.GetAwaiter().GetResult();
                    }
                    return true;
                }

                default:
                    return false;
            }
        }
    }
}
