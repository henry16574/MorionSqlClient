// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Design.Serialization;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;

namespace Microsoft.Data.SqlClient
{
    internal abstract class DataFeed
    {
    }

    internal sealed class StreamDataFeed : DataFeed
    {
        internal Stream _source;

        internal StreamDataFeed(Stream source)
        {
            _source = source;
        }
    }

    internal sealed class TextDataFeed : DataFeed
    {
        private static UnicodeEncoding s_defaultEncoding;
        internal TextReader _source;

        internal TextDataFeed(TextReader source)
        {
            _source = source;
        }
        internal static UnicodeEncoding DefaultEncoding
        {
            get
            {
                UnicodeEncoding encoding = s_defaultEncoding;
                if (encoding is null)
                {
                    encoding = new UnicodeEncoding(false, false);
                    encoding = Interlocked.CompareExchange(ref s_defaultEncoding, encoding, null) ?? encoding;
                }
                return encoding;
            }
        }
    }

    internal sealed class XmlDataFeed : DataFeed
    {
        internal XmlReader _source;

        internal XmlDataFeed(XmlReader source) => _source = source;
    }

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/SqlParameter/*' />
    public sealed partial class SqlParameter : DbParameter, IDbDataParameter, ICloneable
    {
        [Flags]
        private enum SqlParameterFlags : ushort
        {
            None = 0,
            IsNull = 1,
            IsNullable = 2,
            IsSqlParameterSqlType = 4,
            SourceColumnNullMapping = 8,
            CoercedValueIsSqlType = 16,
            CoercedValueIsDataFeed = 32,
            IsDerivedParameterTypeName = 256,
            HasScale = 512,
        }

        private MetaType _metaType;
        private SqlCollation _collation;
        private TdsXmlTypeInfo _xmlTypeInfo;
        private string _udtTypeName;
        private string _typeName;
        private Exception _udtLoadError;
        private string _parameterName;
        private byte _precision;
        private byte _scale;
        private MetaType _internalMetaType;
        private SqlBuffer _sqlBufferReturnValue;
        private INullable _valueAsINullable;
        private int _actualSize;
        private object _value;
        private object _coercedValue;
        private object _parent;
        private ParameterDirection _direction;
        private int _size;
        private int _offset;
        private string _sourceColumn;
        private DataRowVersion _sourceVersion;
        private SqlParameterFlags _flags;
        private int _metadataVersion;
        private bool _isOrmPooled;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctor2/*' />
        public SqlParameter() : base()
        {
            _flags = SqlParameterFlags.IsNull;
            _actualSize = -1;
            _direction = ParameterDirection.Input;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctorParameterNameDbType/*' />
        public SqlParameter(string parameterName, SqlDbType dbType) : this()
        {
            ParameterName = parameterName;
            SqlDbType = dbType;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctorParameterNameValue/*' />
        public SqlParameter(string parameterName, object value) : this()
        {
            Debug.Assert(!(value is SqlDbType), "use SqlParameter(string, SqlDbType)");

            ParameterName = parameterName;
            Value = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctorParameterNameDbTypeSize/*' />
        public SqlParameter(string parameterName, SqlDbType dbType, int size) : this()
        {
            ParameterName = parameterName;
            SqlDbType = dbType;
            Size = size;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctorParameterNameDbTypeSizeSourceColumn/*' />
        public SqlParameter(string parameterName, SqlDbType dbType, int size, string sourceColumn) : this()
        {
            ParameterName = parameterName;
            SqlDbType = dbType;
            Size = size;
            SourceColumn = sourceColumn;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctorParameterNameDbTypeSizeDirectionIsNullablePrecisionScaleSourceColumnSourceVersionValue/*' />
        [EditorBrowsable(EditorBrowsableState.Advanced)]
        public SqlParameter(
            string parameterName,
            SqlDbType dbType,
            int size,
            ParameterDirection direction,
            bool isNullable,
            byte precision,
            byte scale,
            string sourceColumn,
            DataRowVersion sourceVersion,
            object value
        )
            : this(parameterName, dbType, size, sourceColumn)
        {
            Direction = direction;
            IsNullable = isNullable;
#if NETFRAMEWORK
            PrecisionInternal = precision;
            ScaleInternal = scale;
#else
            Precision = precision;
            Scale = scale;
#endif
            SourceVersion = sourceVersion;
            Value = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ctorParameterNameDbTypeSizeDirectionPrecisionScaleSourceColumnSourceVersionSourceColumnNullMappingValue/*' />
        public SqlParameter(
            string parameterName,
            SqlDbType dbType,
            int size,
            ParameterDirection direction,
            byte precision,
            byte scale,
            string sourceColumn,
            DataRowVersion sourceVersion,
            bool sourceColumnNullMapping,
            object value,
            string xmlSchemaCollectionDatabase,
            string xmlSchemaCollectionOwningSchema,
            string xmlSchemaCollectionName
        )
            : this()
        {
            ParameterName = parameterName;
            SqlDbType = dbType;
            Size = size;
            Direction = direction;
#if NETFRAMEWORK
            PrecisionInternal = precision;
            ScaleInternal = scale;
#else
            Precision = precision;
            Scale = scale;
#endif
            SourceColumn = sourceColumn;
            SourceVersion = sourceVersion;
            SourceColumnNullMapping = sourceColumnNullMapping;
            Value = value;
            if (!string.IsNullOrEmpty(xmlSchemaCollectionDatabase) || !string.IsNullOrEmpty(xmlSchemaCollectionOwningSchema) || !string.IsNullOrEmpty(xmlSchemaCollectionName))
            {
                EnsureXmlSchemaCollection();
                _xmlTypeInfo.Database = xmlSchemaCollectionDatabase;
                _xmlTypeInfo.OwningSchema = xmlSchemaCollectionOwningSchema;
                _xmlTypeInfo.Name = xmlSchemaCollectionName;
            }
        }

        private SqlParameter(SqlParameter source) : this()
        {
            ADP.CheckArgumentNull(source, nameof(source));
            source.CloneHelper(this);
            if (_value is ICloneable cloneable)
            {
                _value = cloneable.Clone();
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/CompareInfo/*' />
        [Browsable(false)]
        public SqlCompareOptions CompareInfo
        {
            // Bits 21 through 25 represent the CompareInfo
            get
            {
                SqlCollation collation = _collation;
                if (collation != null)
                {
                    return collation.SqlCompareOptions;
                }
                return SqlCompareOptions.None;
            }
            set
            {
                SqlCollation collation = _collation;

                // Copied from SQLString.x_iValidSqlCompareOptionMask
                SqlCompareOptions validSqlCompareOptionMask =
                    SqlCompareOptions.IgnoreCase | SqlCompareOptions.IgnoreWidth |
                    SqlCompareOptions.IgnoreNonSpace | SqlCompareOptions.IgnoreKanaType |
                    SqlCompareOptions.BinarySort | SqlCompareOptions.BinarySort2;

                if ((value & validSqlCompareOptionMask) != value)
                {
                    throw ADP.ArgumentOutOfRange(nameof(CompareInfo));
                }

                if (collation == null || collation.SqlCompareOptions != value)
                {
                    _collation = SqlCollation.FromLCIDAndSort(collation?.LCID ?? 0, value);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/XmlSchemaCollectionDatabase/*' />
        [ResCategory(nameof(Strings.DataCategory_Xml))]
        public string XmlSchemaCollectionDatabase
        {
            get => _xmlTypeInfo?.Database ?? string.Empty;
            set => EnsureXmlSchemaCollection().Database = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/XmlSchemaCollectionOwningSchema/*' />
        [ResCategory(nameof(Strings.DataCategory_Xml))]
        public string XmlSchemaCollectionOwningSchema
        {
            get => _xmlTypeInfo?.OwningSchema ?? string.Empty;
            set => EnsureXmlSchemaCollection().OwningSchema = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/XmlSchemaCollectionName/*' />
        [ResCategory(nameof(Strings.DataCategory_Xml))]
        public string XmlSchemaCollectionName
        {
            get => _xmlTypeInfo?.Name ?? string.Empty;
            set => EnsureXmlSchemaCollection().Name = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/DbType/*' />
        public override DbType DbType
        {
            get => GetMetaTypeOnly().DbType;
            set
            {
                MetaType metatype = _metaType;
                if (metatype == null || (metatype.DbType != value))
                {
                    PropertyTypeChanging();
                    _metaType = MetaType.GetMetaTypeFromDbType(value);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ResetDbType/*' />
        public override void ResetDbType() => ResetSqlDbType();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ParameterName/*' />
        [ResCategory(nameof(Strings.DataCategory_Data))]
        public override string ParameterName
        {
            get => _parameterName ?? string.Empty;
            set
            {
                if (
                    string.IsNullOrEmpty(value) ||
                    (value.Length < TdsEnums.MAX_PARAMETER_NAME_LENGTH) ||
                    (
                        (value[0] == '@') &&
                        (value.Length <= TdsEnums.MAX_PARAMETER_NAME_LENGTH)
                    )
                )
                {
                    if (_parameterName != value)
                    {
                        PropertyChanging();
                        _parameterName = value;
                    }
                }
                else
                {
                    throw SQL.InvalidParameterNameLength(value);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/LocaleId/*' />
        [Browsable(false)]
        public int LocaleId
        {
            // Lowest 20 bits represent LocaleId
            get
            {
                SqlCollation collation = _collation;
                if (collation != null)
                {
                    return collation.LCID;
                }
                return 0;
            }
            set
            {
                SqlCollation collation = _collation;

                if (value != (SqlCollation.MaskLcid & value))
                {
                    throw ADP.ArgumentOutOfRange(nameof(LocaleId));
                }

                if (collation == null || collation.LCID != value)
                {
                    _collation = SqlCollation.FromLCIDAndSort(value, collation?.SqlCompareOptions ?? SqlCompareOptions.None);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/Precision/*' />
        [
        DefaultValue((byte)0),
        ResCategory(nameof(Strings.DataCategory_Data))
        ]
        public new byte Precision
        {
            get => PrecisionInternal;
            set => PrecisionInternal = value;
        }

        private bool ShouldSerializePrecision() => _precision != 0;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/Scale/*' />
        [
        DefaultValue((byte)0),
        ResCategory(nameof(Strings.DataCategory_Data))
        ]
        public new byte Scale
        {
            get => ScaleInternal;
            set => ScaleInternal = value;
        }

        internal byte ScaleInternal
        {
            get
            {
                byte scale = _scale;
                SqlDbType dbtype = GetMetaSqlDbTypeOnly();
                if ((scale == 0) && (dbtype == SqlDbType.Decimal))
                {
                    scale = (_value == null && _primitiveKind == ParameterPrimitiveKind.Decimal)
                        ? _primitive.Decimal.Scale
                        : ValueScale(SqlValue);
                }
                return scale;
            }
            set
            {
                if (_scale != value || !HasFlag(SqlParameterFlags.HasScale))
                {
                    PropertyChanging();
                    _scale = value;
                    SetFlag(SqlParameterFlags.HasScale, true);
                    _actualSize = -1;   // Invalidate actual size such that it is re-calculated
                }
            }
        }

        private bool ShouldSerializeScale_Legacy() => _scale != 0; // V1.0 compat, ignore _hasScale

        private bool ShouldSerializeScale()
        {
            if (LocalAppContextSwitches.LegacyVarTimeZeroScaleBehaviour)
            {
                return ShouldSerializeScale_Legacy();
            }
            return _scale != 0 || (GetMetaTypeOnly().IsVarTime && HasFlag(SqlParameterFlags.HasScale));
        }


        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/SqlDbType/*' />
        [
        RefreshProperties(RefreshProperties.All),
        ResCategory(nameof(Strings.DataCategory_Data)),
        DbProviderSpecificTypeProperty(true)
        ]
        public SqlDbType SqlDbType
        {
            get => GetMetaTypeOnly().SqlDbType;
            set
            {
                MetaType metatype = _metaType;
                // HACK!!!
                // We didn't want to expose SmallVarBinary on SqlDbType so we
                // stuck it at the end of SqlDbType in v1.0, except that now
                // we have new data types after that and it's smack dab in the
                // middle of the valid range.  To prevent folks from setting
                // this invalid value we have to have this code here until we
                // can take the time to fix it later.
                if (TdsEnums.SmallVarBinary == value)
                {
                    throw SQL.InvalidSqlDbType(value);
                }
                if (metatype == null || (metatype.SqlDbType != value))
                {
                    PropertyTypeChanging();
                    _metaType = MetaType.GetMetaTypeFromSqlDbType(value, value == SqlDbType.Structured);
                }
            }
        }

        private bool ShouldSerializeSqlDbType() => _metaType != null;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ResetSqlDbType/*' />
        public void ResetSqlDbType()
        {
            if (_metaType != null)
            {
                PropertyTypeChanging();
                _metaType = null;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/SqlValue/*' />
        [
        Browsable(false),
        DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden),
        ]
        public object SqlValue
        {
            get
            {
                if (_udtLoadError != null)
                {
                    throw _udtLoadError;
                }

                if (_value != null)
                {
                    if (_value == DBNull.Value)
                    {
                        return MetaType.GetNullSqlValue(GetMetaTypeOnly().SqlType);
                    }
                    if (_value is INullable)
                    {
                        return _value;
                    }

                    // For Date and DateTime2, return the CLR object directly without converting it to a SqlValue
                    // GetMetaTypeOnly() will convert _value to a string in the case of char or char[], so only check
                    // the SqlDbType for DateTime. This is the only case when we might return the CLR value directly.
                    if (_value is DateTime)
                    {
                        SqlDbType sqlDbType = GetMetaTypeOnly().SqlDbType;
                        if (sqlDbType == SqlDbType.Date || sqlDbType == SqlDbType.DateTime2)
                        {
                            return _value;
                        }
                    }

                    return (MetaType.GetSqlValueFromComVariant(_value));
                }
                else if (_primitiveKind != ParameterPrimitiveKind.None)
                {
                    return GetPrimitiveSqlValue();
                }
                else if (_sqlBufferReturnValue != null)
                {
                    return _sqlBufferReturnValue.SqlValue;
                }
                return null;
            }
            set
            {
                Value = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/UdtTypeName/*' />
        [
        Browsable(false),
        EditorBrowsable(EditorBrowsableState.Advanced)
        ]
        public string UdtTypeName
        {
            get => _udtTypeName ?? string.Empty;
            set
            {
                _udtTypeName = value;
                _metadataVersion++;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/TypeName/*' />
        [
        Browsable(false),
        EditorBrowsable(EditorBrowsableState.Advanced)
        ]
        public string TypeName
        {
            get => _typeName ?? string.Empty;
            set
            {
                _typeName = value;
                IsDerivedParameterTypeName = false;
                _metadataVersion++;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/Value/*' />
        [
        RefreshProperties(RefreshProperties.All),
        ResCategory(nameof(Strings.DataCategory_Data)),
        ]
        public override object Value
        {
            get
            {
                if (_udtLoadError != null)
                {
                    throw _udtLoadError;
                }

                if (_value != null)
                {
                    return _value;
                }
                else if (_primitiveKind != ParameterPrimitiveKind.None)
                {
                    return _value = BoxPrimitiveValue();
                }
                else if (_sqlBufferReturnValue != null)
                {
                    if (ParameterIsSqlType)
                    {
                        if (_sqlBufferReturnValue.VariantInternalStorageType == SqlBuffer.StorageType.Vector)
                        {
                            return GetVectorReturnValue();
                        }
                        return _sqlBufferReturnValue.SqlValue;
                    }
                    return _sqlBufferReturnValue.Value;
                }
                return null;
            }
            set
            {
                _primitiveKind = ParameterPrimitiveKind.None;
                _value = value;
                _sqlBufferReturnValue = null;
                _coercedValue = null;
                _valueAsINullable = _value as INullable;
                SetFlag(SqlParameterFlags.IsSqlParameterSqlType, _valueAsINullable != null);
                SetFlag(SqlParameterFlags.IsNull, _value == null || (_value == DBNull.Value) || (HasFlag(SqlParameterFlags.IsSqlParameterSqlType) && _valueAsINullable.IsNull));
                _udtLoadError = null;
                _actualSize = -1;
            }
        }

        private object GetVectorReturnValue()
        {
            var elementType = (MetaType.SqlVectorElementType)_sqlBufferReturnValue.GetVectorInfo()._vectorInfo._elementType;
            int elementCount = _sqlBufferReturnValue.GetVectorInfo()._vectorInfo._elementCount;

            if (IsNull)
            {
                switch (elementType)
                {
                    case MetaType.SqlVectorElementType.Float32:
                        return SqlVector<float>.CreateNullFromServer(elementCount);
                    case MetaType.SqlVectorElementType.Float16:
                        #if NET
                        return SqlVector<Half>.CreateNullFromServer(elementCount);
                        #else
                        // Unlike reader columns, vector-bound output values retain a vector
                        // representation. Framework widens float16 to SqlVector<float>.
                        // A float16 column may declare more dimensions than can be sent as
                        // float32, so the server's count is taken as given.
                        return SqlVector<float>.CreateNullFromServer(elementCount);
                        #endif
                    default:
                        throw SQL.VectorTypeNotSupported(elementType.ToString());
                }
            }
            switch (elementType)
            {
                case MetaType.SqlVectorElementType.Float32:
                    return _sqlBufferReturnValue.GetSqlVector<float>();
                case MetaType.SqlVectorElementType.Float16:
                    #if NET
                    return _sqlBufferReturnValue.GetSqlVector<Half>();
                    #else
                    // Widening binary16 to binary32 is exact, so no information is lost.
                    return _sqlBufferReturnValue.GetSqlVector<float>();
                    #endif
                default:
                    throw SQL.VectorTypeNotSupported(elementType.ToString());
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/Direction/*' />
        [
        RefreshProperties(RefreshProperties.All),
        ResCategory(nameof(Strings.DataCategory_Data)),
        ]
        public override ParameterDirection Direction
        {
            get => _direction;
            set
            {
                if (_direction != value)
                {
                    switch (value)
                    {
                        case ParameterDirection.Input:
                        case ParameterDirection.Output:
                        case ParameterDirection.InputOutput:
                        case ParameterDirection.ReturnValue:
                            PropertyChanging();
                            _direction = value;
                            break;
                        default:
                            throw ADP.InvalidParameterDirection(value);
                    }
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/IsNullable/*' />
        [DefaultValue(false)]
        public override bool IsNullable
        {
            get => HasFlag(SqlParameterFlags.IsNullable);
            set => SetFlag(SqlParameterFlags.IsNullable, value);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/Offset/*' />
        [Browsable(false)]
        [EditorBrowsable(EditorBrowsableState.Advanced)]
        public int Offset
        {
            get => _offset;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidOffsetValue(value);
                }
                _offset = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/Size/*' />
        [ResCategory(nameof(Strings.DataCategory_Data))]
        public override int Size
        {
            get
            {
                int size = _size;
                if (size == 0)
                {
                    size = ValueSize(Value);
                }
                return size;
            }
            set
            {
                if (value != _size)
                {
                    if (value < -1)
                    {
                        throw ADP.InvalidSizeValue(value);
                    }

                    // We ignore the Size property for Vector types, as it is not applicable.
                    if (_metaType == null || _metaType.SqlDbType != SqlDbTypeExtensions.Vector)
                    {
                        PropertyChanging();
                        _size = value;
                    }
                }
            }
        }

        private void ResetSize()
        {
            if (_size != 0)
            {
                PropertyChanging();
                _size = 0;
            }
        }

        private bool ShouldSerializeSize() => _size != 0;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/SourceColumn/*' />
        [ResCategory(nameof(Strings.DataCategory_Update))]
        public override string SourceColumn
        {
            get => _sourceColumn ?? string.Empty;
            set => _sourceColumn = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/SourceColumnNullMapping/*' />
        [ResCategory(nameof(Strings.DataCategory_Update))]
#if NET
        [ResDescription(nameof(Strings.SqlParameter_SourceColumnNullMapping))]
#endif
        public override bool SourceColumnNullMapping
        {
            get => HasFlag(SqlParameterFlags.SourceColumnNullMapping);
            set => SetFlag(SqlParameterFlags.SourceColumnNullMapping, value);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/ToString/*' />
        [ResCategory(nameof(Strings.DataCategory_Data))]
        public override string ToString() => ParameterName;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/SourceVersion/*' />
        [ResCategory(nameof(Strings.DataCategory_Update))]
        public override DataRowVersion SourceVersion
        {
            get
            {
                DataRowVersion sourceVersion = _sourceVersion;
                return (sourceVersion != 0) ? sourceVersion : DataRowVersion.Current;
            }
            set
            {
                switch (value)
                {
                    case DataRowVersion.Original:
                    case DataRowVersion.Current:
                    case DataRowVersion.Proposed:
                    case DataRowVersion.Default:
                        _sourceVersion = value;
                        break;
                    default:
                        throw ADP.InvalidDataRowVersion(value);
                }
            }
        }


        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlParameter.xml' path='docs/members[@name="SqlParameter"]/System.ICloneable.Clone/*' />
        object ICloneable.Clone() => new SqlParameter(this);


        private object CoercedValue
        {
            get => _coercedValue;
            set => _coercedValue = value;
        }

        internal bool CoercedValueIsDataFeed
        {
            get
            {
                if (_coercedValue == null)
                {
                    GetCoercedValue();
                }
                AssertCachedPropertiesAreValid();
                return HasFlag(SqlParameterFlags.CoercedValueIsDataFeed);
            }
        }
    }
}
