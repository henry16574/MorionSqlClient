// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Data.SqlTypes;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlParameter
    {
        internal int MetadataVersion => _metadataVersion;

        internal bool IsOrmPooled
        {
            get => _isOrmPooled;
            set => _isOrmPooled = value;
        }

        internal void SetParentFast(object parent) => _parent = parent;

        internal bool IsValidForOrmReuse() =>
            _isOrmPooled &&
            (_metaType is null || (_metaType.SqlDbType is not SqlDbType.Structured and not SqlDbType.Udt));

        internal void SetOrmValueFast(object? value)
        {
            _primitiveKind = ParameterPrimitiveKind.None;
            _value = value;
            _sqlBufferReturnValue = null;
            _coercedValue = null;
            _valueAsINullable = value as INullable;
            _udtLoadError = null;
            _actualSize = -1;

            SqlParameterFlags flags = _flags & ~(SqlParameterFlags.IsSqlParameterSqlType | SqlParameterFlags.IsNull);
            if (_valueAsINullable is not null)
            {
                flags |= SqlParameterFlags.IsSqlParameterSqlType;
            }
            if (value is null || value == DBNull.Value || (_valueAsINullable is not null && _valueAsINullable.IsNull))
            {
                flags |= SqlParameterFlags.IsNull;
            }
            _flags = flags;
        }

        internal bool MatchesOrmSlot(
            string parameterName,
            SqlDbType dbType,
            ParameterDirection direction,
            int size,
            byte precision,
            byte scale,
            bool hasScale,
            string? typeName)
        {
            MetaType? mt = _metaType;
            if (mt is null || mt.SqlDbType != dbType)
            {
                return false;
            }

            if (mt.IsPlp && size >= 0 && dbType is not SqlDbType.Xml and not SqlDbTypeExtensions.Json)
            {
                return false;
            }

            return string.Equals(_parameterName, parameterName, StringComparison.Ordinal) &&
                   _direction == direction &&
                   _size == size &&
                   _precision == precision &&
                   _scale == scale &&
                   HasFlag(SqlParameterFlags.HasScale) == hasScale &&
                   _offset == 0 &&
                   _collation is null &&
                   _xmlTypeInfo is null &&
                   string.Equals(_typeName, typeName, StringComparison.Ordinal) &&
                   _udtTypeName is null;
        }

        internal void ReconfigureOrmSlotHeader(
            string parameterName,
            SqlDbType dbType,
            ParameterDirection direction,
            int size,
            byte precision,
            byte scale,
            bool hasScale,
            string? typeName,
            bool isUdt = false)
        {
            ValidateOrmParameterName(parameterName);
            ValidateOrmDirection(direction);
            if (size < -1)
            {
                throw ADP.InvalidSizeValue(size);
            }
            if (dbType == SqlDbType.Decimal && precision > TdsEnums.MAX_NUMERIC_PRECISION)
            {
                throw SQL.PrecisionValueOutOfRange(precision);
            }

            MetaType mt = MetaType.GetMetaTypeFromSqlDbType(dbType, dbType == SqlDbType.Structured);
            _parameterName = parameterName;
            _metaType = mt;
            _internalMetaType = mt;
            _direction = direction;
            _size = size;
            _offset = 0;
            _precision = precision;
            _scale = scale;
            _udtTypeName = isUdt ? typeName : null;
            _typeName = isUdt ? null : typeName;
            _collation = null;
            _xmlTypeInfo = null;
            _sourceColumn = null;
            _sourceVersion = 0;
            _primitiveKind = ParameterPrimitiveKind.None;
            _value = null;
            _sqlBufferReturnValue = null;
            _coercedValue = null;
            _valueAsINullable = null;
            _udtLoadError = null;
            _actualSize = -1;
            _metadataVersion++;
            _flags = SqlParameterFlags.IsNull | (hasScale ? SqlParameterFlags.HasScale : SqlParameterFlags.None);
        }

        internal void ReconfigureOrmSlot(
            string parameterName,
            SqlDbType dbType,
            object? value,
            ParameterDirection direction,
            int size,
            byte precision,
            byte scale,
            bool hasScale,
            string? typeName,
            bool isUdt = false)
        {
            ValidateOrmParameterName(parameterName);
            ValidateOrmDirection(direction);
            if (size < -1)
            {
                throw ADP.InvalidSizeValue(size);
            }
            if (dbType == SqlDbType.Decimal && precision > TdsEnums.MAX_NUMERIC_PRECISION)
            {
                throw SQL.PrecisionValueOutOfRange(precision);
            }

            MetaType mt = MetaType.GetMetaTypeFromSqlDbType(dbType, dbType == SqlDbType.Structured);
            _parameterName = parameterName;
            _metaType = mt;
            _internalMetaType = mt;
            _direction = direction;
            _size = size;
            _offset = 0;
            _precision = precision;
            _scale = scale;
            _udtTypeName = isUdt ? typeName : null;
            _typeName = isUdt ? null : typeName;
            _collation = null;
            _xmlTypeInfo = null;
            _sourceColumn = null;
            _sourceVersion = 0;
            _metadataVersion++;
            _flags = hasScale ? SqlParameterFlags.HasScale : SqlParameterFlags.None;

            SetOrmValueFast(value);
        }

        internal void ClearValueForOrmReturn()
        {
            _primitiveKind = ParameterPrimitiveKind.None;
            _value = null;
            _coercedValue = null;
            _sqlBufferReturnValue = null;
            _valueAsINullable = null;
            _udtLoadError = null;
            _collation = null;
            _xmlTypeInfo = null;
            _actualSize = -1;
            _flags = (_flags & ~(SqlParameterFlags.IsSqlParameterSqlType | SqlParameterFlags.CoercedValueIsSqlType | SqlParameterFlags.CoercedValueIsDataFeed))
                     | SqlParameterFlags.IsNull;
        }

        internal void ResetForOrmPool()
        {
            _primitiveKind = ParameterPrimitiveKind.None;
            _parent = null;
            _metaType = null;
            _internalMetaType = null;
            _collation = null;
            _xmlTypeInfo = null;
            _udtTypeName = null;
            _typeName = null;
            _udtLoadError = null;
            _parameterName = null;
            _precision = 0;
            _scale = 0;
            _sqlBufferReturnValue = null;
            _valueAsINullable = null;
            _actualSize = -1;
            _value = null;
            _coercedValue = null;
            _direction = ParameterDirection.Input;
            _size = 0;
            _offset = 0;
            _sourceColumn = null;
            _sourceVersion = 0;
            _flags = SqlParameterFlags.IsNull;
            _metadataVersion++;
        }

        internal bool IsParamListStateStable()
        {
            MetaType? mt = _metaType;
            if (mt is null)
            {
                return false;
            }

            SqlDbType dbType = mt.SqlDbType;
            if (dbType is SqlDbType.Udt or SqlDbType.Structured or SqlDbType.Variant)
            {
                return false;
            }

            if (dbType == SqlDbTypeExtensions.Vector)
            {
                return _value is ISqlVector;
            }

            if (dbType == SqlDbType.Decimal)
            {
                return _precision > 0 && (_scale > 0 || HasFlag(SqlParameterFlags.HasScale));
            }

            if (mt.IsFixed)
            {
                return true;
            }

            if (mt.IsPlp)
            {
                return dbType != SqlDbType.Xml ||
                       _value is not (DataFeed or System.IO.Stream or System.IO.TextReader or System.Xml.XmlReader);
            }

            if (mt.IsLong)
            {
                return _value is not (DataFeed or System.IO.Stream or System.IO.TextReader or System.Xml.XmlReader);
            }

            if (_offset != 0 || _value is DataFeed or SqlChars or SqlBytes or char[])
            {
                return false;
            }

            int size = _size;
            if (size <= 0 || size > TdsEnums.TYPE_SIZE_LIMIT)
            {
                return false;
            }

            if (mt.IsNCharType)
            {
                if (size > (TdsEnums.TYPE_SIZE_LIMIT >> 1))
                {
                    return false;
                }
                if (!HasUnboxedPrimitive && (_value is null || _value == DBNull.Value))
                {
                    return true;
                }
                if (_value is string s)
                {
                    return s.Length <= size;
                }
                if (_value is SqlString sqlStr)
                {
                    return sqlStr.IsNull || sqlStr.Value.Length <= size;
                }
                return false;
            }

            if (mt.IsAnsiType)
            {
                if (!HasUnboxedPrimitive && (_value is null || _value == DBNull.Value))
                {
                    return true;
                }
                if (_value is string s)
                {
                    return s.Length <= (size >> 2);
                }
                return false;
            }

            if (!HasUnboxedPrimitive && (_value is null || _value == DBNull.Value))
            {
                return true;
            }
            if (_value is byte[] bytes)
            {
                return bytes.Length <= size;
            }
            if (_value is SqlBinary sqlBin)
            {
                return sqlBin.IsNull || sqlBin.Length <= size;
            }
            return false;
        }

        private static void ValidateOrmParameterName(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length < TdsEnums.MAX_PARAMETER_NAME_LENGTH ||
                (value[0] == '@' && value.Length <= TdsEnums.MAX_PARAMETER_NAME_LENGTH))
            {
                return;
            }

            throw SQL.InvalidParameterNameLength(value);
        }

        private static void ValidateOrmDirection(ParameterDirection value)
        {
            switch (value)
            {
                case ParameterDirection.Input:
                case ParameterDirection.Output:
                case ParameterDirection.InputOutput:
                case ParameterDirection.ReturnValue:
                    return;
                default:
                    throw ADP.InvalidParameterDirection(value);
            }
        }
    }
}
