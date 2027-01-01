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
    public sealed partial class SqlParameter
    {

        internal object GetCoercedValue()
        {
            // NOTE: User can change the Udt at any time
            if ((_coercedValue == null) || (_internalMetaType.SqlDbType == SqlDbType.Udt))
            {  // will also be set during parameter Validation
                if (_primitiveKind != ParameterPrimitiveKind.None && _value == null)
                {
                    _value = BoxPrimitiveValue();
                }
                bool isDataFeed = Value is DataFeed;
                if (IsNull || isDataFeed)
                {
                    // No coercion is done for DataFeeds and Nulls
                    _coercedValue = Value;
                    SetFlag(SqlParameterFlags.CoercedValueIsSqlType, _coercedValue != null && HasFlag(SqlParameterFlags.IsSqlParameterSqlType)); // set to null for output parameters that keeps _isSqlParameterSqlType
                    SetFlag(SqlParameterFlags.CoercedValueIsDataFeed, isDataFeed);
                    _actualSize = IsNull ? 0 : -1;
                }
                else
                {
                    _coercedValue = CoerceValue(Value, _internalMetaType, out bool coercedValueIsDataFeed, out bool typeChanged);
                    SetFlag(SqlParameterFlags.CoercedValueIsDataFeed, coercedValueIsDataFeed);
                    SetFlag(SqlParameterFlags.CoercedValueIsSqlType, HasFlag(SqlParameterFlags.IsSqlParameterSqlType) && (!typeChanged));  // Type changed always results in a CLR type
                    _actualSize = -1;
                }
            }
            AssertCachedPropertiesAreValid();
            return _coercedValue;
        }

        internal int GetParameterSize()
        {
            if (ShouldSerializeSize())
            {
                return Size;
            }
            if (HasUnboxedPrimitive)
            {
                return _primitiveKind == ParameterPrimitiveKind.Byte ? 1 : 0;
            }
            return ValueSize(CoercedValue);
        }

        internal SmiParameterMetaData MetaDataForSmi(out ParameterPeekAheadValue peekAhead)
        {
            peekAhead = null;
            MetaType mt = ValidateTypeLengths();
            long actualLen = GetActualSize();
            long maxLen = Size;

            // GetActualSize returns bytes length, but smi expects char length for
            //  character types, so adjust
            if (!mt.IsLong)
            {
                if (mt.SqlDbType == SqlDbType.NChar || mt.SqlDbType == SqlDbType.NVarChar)
                {
                    actualLen /= sizeof(char);
                }

                if (actualLen > maxLen)
                {
                    maxLen = actualLen;
                }
            }

            // Determine maxLength for types that ValidateTypeLengths won't figure out
            if (maxLen == 0)
            {
                if (mt.SqlDbType == SqlDbType.Binary || mt.SqlDbType == SqlDbType.VarBinary)
                {
                    maxLen = SmiMetaData.MaxBinaryLength;
                }
                else if (mt.SqlDbType == SqlDbType.Char || mt.SqlDbType == SqlDbType.VarChar)
                {
                    maxLen = SmiMetaData.MaxANSICharacters;
                }
                else if (mt.SqlDbType == SqlDbType.NChar || mt.SqlDbType == SqlDbType.NVarChar)
                {
                    maxLen = SmiMetaData.MaxUnicodeCharacters;
                }
            }
            else if (
                (maxLen > SmiMetaData.MaxBinaryLength && (SqlDbType.Binary == mt.SqlDbType || SqlDbType.VarBinary == mt.SqlDbType)) ||
                (maxLen > SmiMetaData.MaxANSICharacters && (SqlDbType.Char == mt.SqlDbType || SqlDbType.VarChar == mt.SqlDbType)) ||
                (maxLen > SmiMetaData.MaxUnicodeCharacters && (SqlDbType.NChar == mt.SqlDbType || SqlDbType.NVarChar == mt.SqlDbType))
            )
            {
                maxLen = -1;
            }


            int localeId = LocaleId;
            if (localeId == 0 && mt.IsCharType)
            {
                if (GetCoercedValue() is SqlString sqlString && !sqlString.IsNull)
                {
                    localeId = sqlString.LCID;
                }
                else
                {
                    localeId = CultureInfo.CurrentCulture.LCID;
                }
            }

            SqlCompareOptions compareOpts = CompareInfo;
            if (compareOpts == 0 && mt.IsCharType)
            {
                if (GetCoercedValue() is SqlString sqlString && !sqlString.IsNull)
                {
                    compareOpts = sqlString.SqlCompareOptions;
                }
                else
                {
                    compareOpts = SmiMetaData.GetDefaultForType(mt.SqlDbType).CompareOptions;
                }
            }

            string typeSpecificNamePart1 = null;
            string typeSpecificNamePart2 = null;
            string typeSpecificNamePart3 = null;

            if (SqlDbType.Xml == mt.SqlDbType)
            {
                typeSpecificNamePart1 = XmlSchemaCollectionDatabase;
                typeSpecificNamePart2 = XmlSchemaCollectionOwningSchema;
                typeSpecificNamePart3 = XmlSchemaCollectionName;
            }
            else if (SqlDbType.Udt == mt.SqlDbType || (SqlDbType.Structured == mt.SqlDbType && !string.IsNullOrEmpty(TypeName)))
            {
                // Split the input name. The type name is specified as single 3 part name.
                // NOTE: ParseTypeName throws if format is incorrect
                string[] names;
                if (mt.SqlDbType == SqlDbType.Udt)
                {
                    names = ParseTypeName(UdtTypeName, true /* is UdtTypeName */);
                }
                else
                {
                    names = ParseTypeName(TypeName, false /* not UdtTypeName */);
                }

                if (names.Length == 1)
                {
                    typeSpecificNamePart3 = names[0];
                }
                else if (names.Length == 2)
                {
                    typeSpecificNamePart2 = names[0];
                    typeSpecificNamePart3 = names[1];
                }
                else if (names.Length == 3)
                {
                    typeSpecificNamePart1 = names[0];
                    typeSpecificNamePart2 = names[1];
                    typeSpecificNamePart3 = names[2];
                }
                else
                {
                    throw ADP.ArgumentOutOfRange(nameof(names));
                }

                if (
                    (!string.IsNullOrEmpty(typeSpecificNamePart1) && TdsEnums.MAX_SERVERNAME < typeSpecificNamePart1.Length) ||
                    (!string.IsNullOrEmpty(typeSpecificNamePart2) && TdsEnums.MAX_SERVERNAME < typeSpecificNamePart2.Length) ||
                    (!string.IsNullOrEmpty(typeSpecificNamePart3) && TdsEnums.MAX_SERVERNAME < typeSpecificNamePart3.Length)
                )
                {
                    throw ADP.ArgumentOutOfRange(nameof(names));
                }
            }

            byte precision = GetActualPrecision();
            byte scale = GetActualScale();

            // precision for decimal types may still need adjustment.
            if (mt.SqlDbType == SqlDbType.Decimal)
            {
                if (precision == 0)
                {
                    precision = TdsEnums.DEFAULT_NUMERIC_PRECISION;
                }
            }

            // Sub-field determination
            List<SmiExtendedMetaData> fields = null;
            SmiMetaDataPropertyCollection extendedProperties = null;
            if (mt.SqlDbType == SqlDbType.Structured)
            {
                GetActualFieldsAndProperties(out fields, out extendedProperties, out peekAhead);
            }

            return new SmiParameterMetaData(
                mt.SqlDbType,
                maxLen,
                precision,
                scale,
                localeId,
                compareOpts,
                null,           // Udt type not used for parameters
                SqlDbType.Structured == mt.SqlDbType,
                fields,
                extendedProperties,
                GetPrefixedParameterName(),
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3,
                Direction
            );
        }

        [Conditional("DEBUG")]
        internal void AssertCachedPropertiesAreValid()
        {
            AssertPropertiesAreValid(_coercedValue, HasFlag(SqlParameterFlags.CoercedValueIsSqlType), HasFlag(SqlParameterFlags.CoercedValueIsDataFeed), IsNull);
        }

        [Conditional("DEBUG")]
        internal void AssertPropertiesAreValid(object value, bool? isSqlType = null, bool? isDataFeed = null, bool? isNull = null)
        {
            Debug.Assert(!isSqlType.HasValue || (isSqlType.Value == (value is INullable)), "isSqlType is incorrect");
            Debug.Assert(!isDataFeed.HasValue || (isDataFeed.Value == (value is DataFeed)), "isDataFeed is incorrect");
            Debug.Assert(!isNull.HasValue || (isNull.Value == ADP.IsNull(value)), "isNull is incorrect");
        }

        private SqlDbType GetMetaSqlDbTypeOnly()
        {
            MetaType metaType = _metaType;
            if (metaType == null)
            { // infer the type from the value
                metaType = _primitiveKind != ParameterPrimitiveKind.None
                    ? GetMetaTypeFromPrimitiveKind()
                    : MetaType.GetDefaultMetaType();
            }
            return metaType.SqlDbType;
        }

        // This may not be a good thing to do in case someone overloads the parameter type but I
        // don't want to go from SqlDbType -> metaType -> TDSType
        private MetaType GetMetaTypeOnly()
        {
            if (_metaType != null)
            {
                if (_metaType.SqlDbType == SqlDbTypeExtensions.Vector &&
                    _direction == ParameterDirection.Input &&
                    (_value == null || _value == DBNull.Value))
                {
                    _value = DBNull.Value;
                    return MetaType.GetDefaultMetaType();
                }
                return _metaType;
            }
            if (_primitiveKind != ParameterPrimitiveKind.None)
            {
                return GetMetaTypeFromPrimitiveKind();
            }
            if (_value != null && DBNull.Value != _value)
            {
                // We have a value set by the user then just use that value
                // char and char[] are not directly supported so we convert those values to string
                Type valueType = _value.GetType();
                if (valueType == typeof(char))
                {
                    _value = _value.ToString();
                    valueType = typeof(string);
                }
                else if (_value is char[] chars)
                {
                    _value = new string(chars);
                    valueType = typeof(string);
                }
                return MetaType.GetMetaTypeFromType(valueType);
            }
            else if (_sqlBufferReturnValue != null)
            {  // value came back from the server
                Type valueType = _sqlBufferReturnValue.GetTypeFromStorageType(HasFlag(SqlParameterFlags.IsSqlParameterSqlType));
                if (valueType != null)
                {
                    return MetaType.GetMetaTypeFromType(valueType);
                }
            }

            return MetaType.GetDefaultMetaType();
        }

        internal void Prepare(SqlCommand cmd)
        {
            if (_metaType == null)
            {
                throw ADP.PrepareParameterType(cmd);
            }
            // For vector datatype we do not require size to be specified. It is inferred from the SqlParameter.Value.
            else if (!ShouldSerializeSize() && !_metaType.IsFixed && _metaType.SqlDbType != SqlDbTypeExtensions.Vector)
            {
                throw ADP.PrepareParameterSize(cmd);
            }
            else if ((!ShouldSerializePrecision() && !ShouldSerializeScale()) && (_metaType.SqlDbType == SqlDbType.Decimal))
            {
                throw ADP.PrepareParameterScale(cmd, SqlDbType.ToString());
            }
        }

        private void PropertyChanging()
        {
            _internalMetaType = null;
            _metadataVersion++;
        }

        private void PropertyTypeChanging()
        {
            PropertyChanging();
            CoercedValue = null;
        }

        internal void ResetParent() => _parent = null;

        private void SetFlag(SqlParameterFlags flag, bool value)
        {
            _flags = value ? _flags | flag : _flags & ~flag;
        }

        internal void SetSqlBuffer(SqlBuffer buff)
        {
            _sqlBufferReturnValue = buff;
            _primitiveKind = ParameterPrimitiveKind.None;
            _value = null;
            _coercedValue = null;
            SetFlag(SqlParameterFlags.IsNull, _sqlBufferReturnValue.IsNull);
            SetFlag(SqlParameterFlags.CoercedValueIsDataFeed, false);
            SetFlag(SqlParameterFlags.CoercedValueIsSqlType, false);
            _udtLoadError = null;
            _actualSize = -1;
        }

        internal void SetUdtLoadError(Exception e) => _udtLoadError = e;

        internal void Validate(int index, bool isCommandProc)
        {
            MetaType metaType = GetMetaTypeOnly();
            _internalMetaType = metaType;

            // SqlParameter does a Size Validation check and would fail if the size is 0.
            // This condition filters all scenarios where we view a valid size 0.
            if (
                ADP.IsDirection(this, ParameterDirection.Output) &&
                !ADP.IsDirection(this, ParameterDirection.ReturnValue) &&
                (!metaType.IsFixed) &&
                !ShouldSerializeSize() &&
                (!HasUnboxedPrimitive && (_value == null || Convert.IsDBNull(_value))) &&
                (SqlDbType != SqlDbType.Timestamp) &&
                (SqlDbType != SqlDbType.Udt) &&
                // BUG: (VSTFDevDiv - 479609): Output parameter with size 0 throws for XML, TEXT, NTEXT, IMAGE.
                // NOTE: (VSTFDevDiv - 479609): Not Fixed for TEXT, NTEXT, IMAGE as these are deprecated LOB types.
                (SqlDbType != SqlDbType.Xml && SqlDbType != SqlDbTypeExtensions.Json) &&
                !metaType.IsVarTime
            )
            {
                throw ADP.UninitializedParameterSize(index, metaType.ClassType);
            }

            if (metaType.IsVarTime && ShouldSerializeScale() && ScaleInternal > TdsEnums.DEFAULT_VARTIME_SCALE)
            {
                throw SQL.TimeScaleValueOutOfRange(ScaleInternal);
            }

            if (metaType.SqlDbType != SqlDbType.Udt && Direction != ParameterDirection.Output)
            {
                if (!(HasUnboxedPrimitive && CanWriteUnboxed(metaType)))
                {
                    GetCoercedValue();
                }
            }

            if (metaType.SqlDbType == SqlDbTypeExtensions.Vector &&
                (_value == null || _value == DBNull.Value) &&
                (Direction == ParameterDirection.Output || Direction == ParameterDirection.InputOutput))
            {
                throw ADP.NullOutputParameterValueForVector(_parameterName);
            }

            //check if the UdtTypeName is specified for Udt params
            if (metaType.SqlDbType == SqlDbType.Udt)
            {
                if (string.IsNullOrEmpty(UdtTypeName))
                {
                    throw SQL.MustSetUdtTypeNameForUdtParams();
                }
            }
            else if (!string.IsNullOrEmpty(UdtTypeName))
            {
                throw SQL.UnexpectedUdtTypeNameForNonUdtParams();
            }

            // Validate structured-type-specific details.
            if (metaType.SqlDbType == SqlDbType.Structured)
            {
                if (!isCommandProc && string.IsNullOrEmpty(TypeName))
                {
                    throw SQL.MustSetTypeNameForParam(metaType.TypeName, ParameterName);
                }

                if (Direction != ParameterDirection.Input)
                {
                    throw SQL.UnsupportedTVPOutputParameter(Direction, ParameterName);
                }

                if (GetCoercedValue() == DBNull.Value)
                {
                    throw SQL.DBNullNotSupportedForTVPValues(ParameterName);
                }
            }
            else if (!string.IsNullOrEmpty(TypeName))
            {
                throw SQL.UnexpectedTypeNameForNonStructParams(ParameterName);
            }
        }

        // func will change type to that with a 4 byte length if the type has a two
        // byte length and a parameter length > than that expressible in 2 bytes
        internal MetaType ValidateTypeLengths()
        {
            MetaType mt = InternalMetaType;
            // Since the server will automatically reject any
            // char, varchar, binary, varbinary, nchar, or nvarchar parameter that has a
            // byte sizeInCharacters > 8000 bytes, we promote the parameter to image, text, or ntext.  This
            // allows the user to specify a parameter type using a COM+ datatype and be able to
            // use that parameter against a BLOB column.
            if ((mt.SqlDbType != SqlDbType.Udt) && !mt.IsFixed && !mt.IsLong)
            { // if type has 2 byte length
                long actualSizeInBytes = GetActualSize();
                long sizeInCharacters = Size;

                // Bug: VSTFDevDiv #636867
                // Notes:
                // 'actualSizeInBytes' is the size of value passed;
                // 'sizeInCharacters' is the parameter size;
                // 'actualSizeInBytes' is in bytes;
                // 'this.Size' is in charaters;
                // 'sizeInCharacters' is in characters;
                // 'TdsEnums.TYPE_SIZE_LIMIT' is in bytes;
                // Convert Unicode character sizes to bytes before comparing with the byte limit;
                // other types retain their declared size in bytes.
                // Reverting changes from bug VSTFDevDiv # 479739 as it caused an regression;
                // Modifed variable names from 'size' to 'sizeInCharacters', 'actualSize' to 'actualSizeInBytes', and
                // 'maxSize' to 'maxSizeInBytes'
                // The idea is to
                //  1) revert the regression from bug 479739
                //  2) fix as many scenarios as possible including bug 636867
                //  3) cause no additional regression from 3.5 sp1
                // Keeping these goals in mind - the following are the changes we are making

                long maxSizeInBytes;
                if (mt.IsNCharType)
                {
                    maxSizeInBytes = ((sizeInCharacters * sizeof(char)) > actualSizeInBytes) ? sizeInCharacters * sizeof(char) : actualSizeInBytes;
                }
                else
                {
                    // Non-NChar types are measured in bytes, so compare the size in characters
                    // against the actual size in bytes and keep the larger of the two.
                    maxSizeInBytes = (sizeInCharacters > actualSizeInBytes) ? sizeInCharacters : actualSizeInBytes;
                }

                if (
                    (maxSizeInBytes > TdsEnums.TYPE_SIZE_LIMIT) ||
                    HasFlag(SqlParameterFlags.CoercedValueIsDataFeed) ||
                    (sizeInCharacters == -1) ||
                    (actualSizeInBytes == -1)
                   )
                {
                    mt = MetaType.GetMaxMetaTypeFromMetaType(mt);
                    _metaType = mt;
                    InternalMetaType = mt;
                    if (!mt.IsPlp)
                    {
                        if (mt.SqlDbType == SqlDbType.Xml)
                        {
                            throw ADP.InvalidMetaDataValue();     //Xml should always have IsPartialLength = true
                        }
                        if (
                            mt.SqlDbType == SqlDbType.NVarChar ||
                            mt.SqlDbType == SqlDbType.VarChar ||
                            mt.SqlDbType == SqlDbType.VarBinary
                        )
                        {
                            Size = (int)SmiMetaData.UnlimitedMaxLengthIndicator;
                        }
                    }
                }
            }
            return mt;
        }

        private byte ValuePrecision(object value)
        {
            if (value is SqlDecimal sqlDecimal)
            {
                if (sqlDecimal.IsNull)
                {
                    return 0;
                }
                return sqlDecimal.Precision;
            }
            return ValuePrecisionCore(value);
        }

        private byte ValueScale(object value)
        {
            if (value is SqlDecimal sqlDecimal)
            {
                if (sqlDecimal.IsNull)
                {
                    return 0;
                }
                return sqlDecimal.Scale;
            }
            return ValueScaleCore(value);
        }

        private int ValueSize(object value)
        {
            if (value is SqlString sqlString)
            {
                if (sqlString.IsNull)
                {
                    return 0;
                }
                return sqlString.Value.Length;
            }
            if (value is ISqlVector sqlVector)
            {
                return sqlVector.Size;
            }
            if (value is SqlChars sqlChars)
            {
                if (sqlChars.IsNull)
                {
                    return 0;
                }
                return sqlChars.Value.Length;
            }

            if (value is SqlBinary sqlBinary)
            {
                if (sqlBinary.IsNull)
                {
                    return 0;
                }
                return sqlBinary.Length;
            }
            if (value is SqlBytes sqlBytes)
            {
                if (sqlBytes.IsNull)
                {
                    return 0;
                }
                return (int)(sqlBytes.Length);
            }
            if (value is DataFeed)
            {
                // Unknown length
                return 0;
            }
            return ValueSizeCore(value);
        }

        private byte ValuePrecisionCore(object value)
        {
            if (value is decimal decimalValue)
            {
                return ((SqlDecimal)decimalValue).Precision;
            }
            return 0;
        }

        private byte ValueScaleCore(object value)
        {
            if (value is decimal decimalValue)
            {
#if NET
                Span<int> decimalBits = stackalloc int[4];
                decimal.GetBits(decimalValue, decimalBits);
#else
                int[] decimalBits = decimal.GetBits(decimalValue);
#endif
                return (byte)((decimalBits[3] & 0x00ff0000) >> 0x10);
            }
            return 0;
        }

        private int ValueSizeCore(object value)
        {
            if (!ADP.IsNull(value))
            {
                switch (value)
                {
                    case string svalue:
                        return svalue.Length;
                    case byte[] bvalue:
                        return bvalue.Length;
                    case char[] cvalue:
                        return cvalue.Length;
                    case byte _:
                    case char _:
                        return 1;
                }
            }
            return 0;
        }


        // Coerced Value is also used in SqlBulkCopy.ConvertValue(object value, _SqlMetaData metadata)
        internal static object CoerceValue(object value, MetaType destinationType, out bool coercedToDataFeed, out bool typeChanged, bool allowStreaming = true)
        {
            Debug.Assert(!(value is DataFeed), "Value provided should not already be a data feed");
            Debug.Assert(!ADP.IsNull(value), "Value provided should not be null");
            Debug.Assert(destinationType != null, "null destinationType");

            coercedToDataFeed = false;
            typeChanged = false;
            Type currentType = value.GetType();

            if (
                (destinationType.ClassType != typeof(object)) &&
                (destinationType.ClassType != currentType) &&
                (
                    (destinationType.SqlType != currentType) ||
                    (destinationType.SqlDbType == SqlDbType.Xml)
                )
            )
            {   // Special case for Xml types (since we need to convert SqlXml into a string)
                try
                {
                    // Assume that the type changed
                    typeChanged = true;
                    if (destinationType.ClassType == typeof(string))
                    {
                        // For Xml data, destination Type is always string
                        if (currentType == typeof(SqlXml))
                        {
                            value = MetaType.GetStringFromXml((XmlReader)(((SqlXml)value).CreateReader()));
                        }
                        else if (currentType == typeof(SqlJson))
                        {
                            value = (value as SqlJson).Value;
                        }
                        else if (currentType == typeof(SqlString))
                        {
                            typeChanged = false;   // Do nothing
                        }
                        else if (typeof(XmlReader).IsAssignableFrom(currentType))
                        {
                            if (allowStreaming)
                            {
                                coercedToDataFeed = true;
                                value = new XmlDataFeed((XmlReader)value);
                            }
                            else
                            {
                                value = MetaType.GetStringFromXml((XmlReader)value);
                            }
                        }
                        else if (currentType == typeof(char[]))
                        {
                            value = new string((char[])value);
                        }
                        else if (currentType == typeof(SqlChars))
                        {
                            value = new string(((SqlChars)value).Value);
                        }
                        else if (value is TextReader textReader && allowStreaming)
                        {
                            coercedToDataFeed = true;
                            value = new TextDataFeed(textReader);
                        }
                        else
                        {
                            value = Convert.ChangeType(value, destinationType.ClassType, null);
                        }
                    }
                    else if ((destinationType.DbType == DbType.Currency) && (currentType == typeof(string)))
                    {
                        value = decimal.Parse((string)value, NumberStyles.Currency, null);
                    }
                    else if ((currentType == typeof(SqlBytes)) && (destinationType.ClassType == typeof(byte[])))
                    {
                        typeChanged = false;    // Do nothing
                    }
                    else if ((currentType == typeof(string)) && (destinationType.SqlDbType == SqlDbType.Time))
                    {
                        value = TimeSpan.Parse((string)value);
                    }
                    else if ((currentType == typeof(string)) && (destinationType.SqlDbType == SqlDbType.DateTimeOffset))
                    {
                        value = DateTimeOffset.Parse((string)value, (IFormatProvider)null);
                    }
                    else if ((currentType == typeof(DateTime)) && (destinationType.SqlDbType == SqlDbType.DateTimeOffset))
                    {
                        value = new DateTimeOffset((DateTime)value);
                    }
#if NET
                    else if ((currentType == typeof(DateOnly)) && (destinationType.SqlDbType == SqlDbType.Date))
                    {
                        value = ((DateOnly)value).ToDateTime(new TimeOnly(0, 0));
                    }
                    else if ((currentType == typeof(TimeOnly)) && (destinationType.SqlDbType == SqlDbType.Time))
                    {
                        value = ((TimeOnly)value).ToTimeSpan();
                    }
#endif
                    else if (currentType == typeof(SqlVector<float>))
                    {
                        if (destinationType.SqlDbType != SqlDbTypeExtensions.Vector)
                        {
                            value = ((ISqlVector)value).VectorPayload;
                        }
                        else
                        {
                            typeChanged = false;
                        }
                    }
                    #if NET
                    else if (currentType == typeof(SqlVector<Half>))
                    {
                        if (destinationType.SqlDbType != SqlDbTypeExtensions.Vector)
                        {
                            value = ((ISqlVector)value).VectorPayload;
                        }
                        else
                        {
                            typeChanged = false;
                        }
                    }
                    #endif
                    else if (currentType == typeof(string) && destinationType.SqlDbType == SqlDbTypeExtensions.Vector)
                    {
                        value = SqlVector<float>.Parse((string)value);
                    }
                    else if (
                        TdsEnums.SQLTABLE == destinationType.TDSType &&
                        (
                            value is DbDataReader ||
                            value is IEnumerable<SqlDataRecord>
                        )
                    )
                    {
                        // no conversion for TVPs.
                        typeChanged = false;
                    }
                    else if (destinationType.ClassType == typeof(byte[]) && allowStreaming && value is Stream stream)
                    {
                        coercedToDataFeed = true;
                        value = new StreamDataFeed(stream);
                    }
                    else
                    {
                        value = Convert.ChangeType(value, destinationType.ClassType, null);
                    }
                }
                catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                {
                    throw ADP.ParameterConversionFailed(value, destinationType.ClassType, e);
                }
            }

            Debug.Assert(allowStreaming || !coercedToDataFeed, "Streaming is not allowed, but type was coerced into a data feed");
            Debug.Assert(value.GetType() == currentType ^ typeChanged, "Incorrect value for typeChanged");
            return value;
        }

        private static int StringSize(object value, bool isSqlType)
        {
            if (isSqlType)
            {
                Debug.Assert(!((INullable)value).IsNull, "Should not call StringSize on null values");
                if (value is SqlString sqlString)
                {
                    return sqlString.Value.Length;
                }
                if (value is SqlChars sqlChars)
                {
                    return sqlChars.Value.Length;
                }
            }
            else
            {
                if (value is string svalue)
                {
                    return svalue.Length;
                }
                if (value is char[] cvalue)
                {
                    return cvalue.Length;
                }
                if (value is char)
                {
                    return 1;
                }
            }

            // Didn't match, unknown size
            return 0;
        }
    }
}
