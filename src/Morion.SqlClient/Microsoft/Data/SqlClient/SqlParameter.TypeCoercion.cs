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

        internal bool CoercedValueIsSqlType
        {
            get
            {
                if (_coercedValue == null)
                {
                    GetCoercedValue();
                }
                AssertCachedPropertiesAreValid();
                return HasFlag(SqlParameterFlags.CoercedValueIsSqlType);
            }
        }

        //
        // currently the user can't set this value.  it gets set by the returnvalue from tds
        //
        internal SqlCollation Collation
        {
            get => _collation;
            set => _collation = value;
        }

        private bool HasFlag(SqlParameterFlags flag)
        {
            return (_flags & flag) != 0;
        }

        internal bool IsNull
        {
            get
            {
                // NOTE: Udts can change their value any time
                if (_internalMetaType.SqlDbType == SqlDbType.Udt)
                {
                    SetFlag(SqlParameterFlags.IsNull, (!HasUnboxedPrimitive && (_value == null)) || (_value == DBNull.Value) || (HasFlag(SqlParameterFlags.IsSqlParameterSqlType) && _valueAsINullable.IsNull));
                }
                return HasFlag(SqlParameterFlags.IsNull);
            }
        }

        internal MetaType InternalMetaType
        {
            get
            {
                Debug.Assert(_internalMetaType != null, "null InternalMetaType");
                return _internalMetaType;
            }
            set => _internalMetaType = value;
        }

        internal byte PrecisionInternal
        {
            get
            {
                byte precision = _precision;
                SqlDbType dbtype = GetMetaSqlDbTypeOnly();
                if ((0 == precision) && (SqlDbType.Decimal == dbtype))
                {
                    precision = (_value == null && _primitiveKind == ParameterPrimitiveKind.Decimal)
                        ? ((SqlDecimal)_primitive.Decimal).Precision
                        : ValuePrecision(SqlValue);
                }
                return precision;
            }
            set
            {
                SqlDbType sqlDbType = SqlDbType;
                if (sqlDbType == SqlDbType.Decimal && value > TdsEnums.MAX_NUMERIC_PRECISION)
                {
                    throw SQL.PrecisionValueOutOfRange(value);
                }
                if (_precision != value)
                {
                    PropertyChanging();
                    _precision = value;
                }
            }
        }

        internal bool ParameterIsSqlType
        {
            get => HasFlag(SqlParameterFlags.IsSqlParameterSqlType);
            set => SetFlag(SqlParameterFlags.IsSqlParameterSqlType, value);
        }

        internal string GetPrefixedParameterName()
        {
            string parameterName = ParameterName;
            if ((parameterName.Length > 0) && (parameterName[0] != '@'))
            {
                parameterName = "@" + parameterName;
            }
            Debug.Assert(parameterName.Length <= TdsEnums.MAX_PARAMETER_NAME_LENGTH, "parameter name too long");
            return parameterName;
        }

        /// <summary>
        /// Checks the parameter name for the @ prefix and appends it if it is missing, then appends the parameter name
        /// </summary>
        /// <param name="builder"></param>
        /// <param name="rawParameterName"></param>
        // @TODO: This is only used in SqlCommand, and literally just adds a '@' at the beginning. This belongs in SqlCommand, without the append logic.
        internal static void AppendPrefixedParameterName(StringBuilder builder, string rawParameterName)
        {
            if (!string.IsNullOrEmpty(rawParameterName))
            {
                if (rawParameterName[0] != '@')
                {
                    builder.Append('@');
                }
                builder.Append(rawParameterName);
            }
        }

        internal static void AppendPrefixedParameterName(ref Microsoft.Data.Common.ValueStringBuilder builder, string rawParameterName)
        {
            if (!string.IsNullOrEmpty(rawParameterName))
            {
                if (rawParameterName[0] != '@')
                {
                    builder.Append('@');
                }
                builder.Append(rawParameterName);
            }
        }

        /// <summary>
        /// Compares the two input names for equality discounting the @ prefix on either or both arguments
        /// </summary>
        /// <returns></returns>
        internal static bool ParameterNamesEqual(string lhs, string rhs, StringComparison comparison = StringComparison.Ordinal)
        {
            if (!string.IsNullOrEmpty(lhs))
            {
                if (string.IsNullOrEmpty(rhs))
                {
                    return false;
                }
                else
                {
                    ReadOnlySpan<char> lhsSpan = lhs.AsSpan();
                    if (lhs[0] == '@')
                    {
                        lhsSpan = lhsSpan.Slice(1);
                    }
                    ReadOnlySpan<char> rhsSpan = rhs.AsSpan();
                    if (rhsSpan[0] == '@')
                    {
                        rhsSpan = rhsSpan.Slice(1);
                    }
                    return MemoryExtensions.Equals(lhsSpan, rhsSpan, comparison);
                }
            }
            else
            {
                // lhs is null or empty so equality is only possible if the rhs is the same
                return string.IsNullOrEmpty(rhs);
            }
        }

        internal bool SizeInferred => 0 == _size;

        internal INullable ValueAsINullable => _valueAsINullable;

        internal bool IsDerivedParameterTypeName
        {
            get => HasFlag(SqlParameterFlags.IsDerivedParameterTypeName);
            set => SetFlag(SqlParameterFlags.IsDerivedParameterTypeName, value);
        }

        private void CloneHelper(SqlParameter destination)
        {
            // NOTE: _parent is not cloned
            destination._value = _value;
            destination._primitive = _primitive;
            destination._primitiveKind = _primitiveKind;
            destination._direction = _direction;
            destination._size = _size;
            destination._offset = _offset;
            destination._sourceColumn = _sourceColumn;
            destination._sourceVersion = _sourceVersion;
            destination._flags = _flags & (
                SqlParameterFlags.SourceColumnNullMapping |
                SqlParameterFlags.IsNull |
                SqlParameterFlags.IsNullable |
                SqlParameterFlags.IsSqlParameterSqlType |
                SqlParameterFlags.CoercedValueIsDataFeed |
                SqlParameterFlags.CoercedValueIsSqlType |
                SqlParameterFlags.IsDerivedParameterTypeName
            // HasScale deliberately omitted
            );
            destination._metaType = _metaType;
            destination._collation = _collation;

            destination._xmlTypeInfo = _xmlTypeInfo?.Clone();
            destination._udtTypeName = _udtTypeName;
            destination._typeName = _typeName;
            destination._udtLoadError = _udtLoadError;
            destination._parameterName = _parameterName;
            destination._precision = _precision;
            destination._scale = _scale;
            destination._sqlBufferReturnValue = _sqlBufferReturnValue;
            destination._internalMetaType = _internalMetaType;
            destination.CoercedValue = CoercedValue; // copy cached value reference because of XmlReader problem
            destination._valueAsINullable = _valueAsINullable;
            destination._actualSize = _actualSize;
        }

        internal void CopyTo(SqlParameter destination)
        {
            ADP.CheckArgumentNull(destination, nameof(destination));
            CloneHelper(destination);
        }

        internal object CompareExchangeParent(object value, object comparand)
        {
            // the interlock guarantees same parameter won't belong to multiple collections
            // at the same time, but to actually occur the user must really try
            // since we never declared thread safety, we don't care at this time
            //return System.Threading.Interlocked.CompareExchange(ref _parent, value, comparand);
            object parent = _parent;
            if (comparand == parent)
            {
                _parent = value;
            }
            return parent;
        }

        private TdsXmlTypeInfo EnsureXmlSchemaCollection()
        {
            if (_xmlTypeInfo is null)
            {
                _xmlTypeInfo = new TdsXmlTypeInfo();
            }
            return _xmlTypeInfo;
        }

        internal void FixStreamDataForNonPLP()
        {
            if (HasUnboxedPrimitive)
            {
                return;
            }

            object value = GetCoercedValue();
            AssertCachedPropertiesAreValid();
            if (!HasFlag(SqlParameterFlags.CoercedValueIsDataFeed))
            {
                return;
            }

            SetFlag(SqlParameterFlags.CoercedValueIsDataFeed, false);

            if (value is TextDataFeed textFeed)
            {
                if (Size > 0)
                {
                    char[] buffer = new char[Size];
                    int nRead = textFeed._source.ReadBlock(buffer, 0, Size);
                    CoercedValue = new string(buffer, 0, nRead);
                }
                else
                {
                    CoercedValue = textFeed._source.ReadToEnd();
                }
                return;
            }

            if (value is StreamDataFeed streamFeed)
            {
                if (Size > 0)
                {
                    byte[] buffer = new byte[Size];
                    int totalRead = 0;
                    Stream sourceStream = streamFeed._source;
                    while (totalRead < Size)
                    {
                        int nRead = sourceStream.Read(buffer, totalRead, Size - totalRead);
                        if (nRead == 0)
                        {
                            break;
                        }
                        totalRead += nRead;
                    }
                    if (totalRead < Size)
                    {
                        Array.Resize(ref buffer, totalRead);
                    }
                    CoercedValue = buffer;
                }
                else
                {
                    MemoryStream ms = new MemoryStream();
                    streamFeed._source.CopyTo(ms);
                    CoercedValue = ms.ToArray();
                }
                return;
            }

            if (value is XmlDataFeed xmlFeed)
            {
                CoercedValue = MetaType.GetStringFromXml(xmlFeed._source);
                return;
            }

            // We should have returned before reaching here
            Debug.Fail("_coercedValueIsDataFeed was true, but the value was not a known DataFeed type");
        }

        private void GetActualFieldsAndProperties(out List<SmiExtendedMetaData> fields, out SmiMetaDataPropertyCollection props, out ParameterPeekAheadValue peekAhead)
        {
            fields = null;
            props = null;
            peekAhead = null;

            object value = GetCoercedValue();
            if (value is SqlDataReader sqlReader)
            {
                fields = new List<SmiExtendedMetaData>(sqlReader.GetInternalSmiMetaData());
                if (fields.Count <= 0)
                {
                    throw SQL.NotEnoughColumnsInStructuredType();
                }

                bool[] keyCols = new bool[fields.Count];
                bool hasKey = false;
                for (int i = 0; i < fields.Count; i++)
                {
                    if (fields[i] is SmiQueryMetaData qmd && !qmd.IsKey.IsNull && qmd.IsKey.Value)
                    {
                        keyCols[i] = true;
                        hasKey = true;
                    }
                }

                // Add unique key property, if any found.
                if (hasKey)
                {
                    props = new SmiMetaDataPropertyCollection();
                    props[SmiPropertySelector.UniqueKey] = new SmiUniqueKeyProperty(new List<bool>(keyCols));
                }
            }
            else if (value is IEnumerable<SqlDataRecord> enumerable)
            {
                // Fast path for IList<SqlDataRecord>: avoid enumerator boxing and ParameterPeekAheadValue allocation.
                IEnumerator<SqlDataRecord> enumerator = null;
                SqlDataRecord firstRecord = null;
                bool isList = value is List<SqlDataRecord> or SqlDataRecord[];
                try
                {
                    if (value is List<SqlDataRecord> recList)
                    {
                        if (recList.Count == 0)
                        {
                            throw SQL.IEnumerableOfSqlDataRecordHasNoRows();
                        }
                        firstRecord = recList[0];
                    }
                    else if (value is SqlDataRecord[] recArray)
                    {
                        if (recArray.Length == 0)
                        {
                            throw SQL.IEnumerableOfSqlDataRecordHasNoRows();
                        }
                        firstRecord = recArray[0];
                    }
                    else
                    {
                        enumerator = enumerable.GetEnumerator();
                        if (!enumerator.MoveNext())
                        {
                            throw SQL.IEnumerableOfSqlDataRecordHasNoRows();
                        }
                        firstRecord = enumerator.Current;
                    }

                    // no need for fields if there's no rows or no columns -- we'll be sending a null instance anyway.
                    int fieldCount = firstRecord.FieldCount;
                    if (0 < fieldCount)
                    {
                        bool[] keyCols = null;
                        bool[] defaultFields = null;
                        bool[] sortOrdinalSpecified = null;
                        int maxSortOrdinal = -1;  // largest sort ordinal seen, used to optimize locating holes in the list
                        int sortCount = 0;
                        SmiOrderProperty.SmiColumnOrder[] sort = null;
                        fields = new List<SmiExtendedMetaData>(fieldCount);
                        bool isExactRecord = firstRecord.GetType() == typeof(SqlDataRecord);
                        for (int i = 0; i < fieldCount; i++)
                        {
                            SmiExtendedMetaData smiMeta = isExactRecord
                                ? firstRecord.GetSmiMetaData(i)
                                : MetaDataUtilsSmi.SqlMetaDataToSmiExtendedMetaData(firstRecord.GetSqlMetaData(i));
                            SqlMetaData colMeta = firstRecord.GetSqlMetaData(i);
                            fields.Add(smiMeta);
                            if (colMeta.IsUniqueKey)
                            {
                                keyCols ??= new bool[fieldCount];
                                keyCols[i] = true;
                            }

                            if (colMeta.UseServerDefault)
                            {
                                defaultFields ??= new bool[fieldCount];
                                defaultFields[i] = true;
                            }

                            if (SortOrder.Unspecified != colMeta.SortOrder)
                            {
                                // SqlMetaData takes care of checking for negative sort ordinals with specified sort order

                                // bail early if there's no way sort order could be monotonically increasing
                                if (fieldCount <= colMeta.SortOrdinal)
                                {
                                    throw SQL.SortOrdinalGreaterThanFieldCount(i, colMeta.SortOrdinal);
                                }

                                if (sort == null)
                                {
                                    sort = new SmiOrderProperty.SmiColumnOrder[fieldCount];
                                    sortOrdinalSpecified = new bool[fieldCount];
                                }

                                // Check to make sure we haven't seen this ordinal before
                                if (sortOrdinalSpecified[colMeta.SortOrdinal])
                                {
                                    throw SQL.DuplicateSortOrdinal(colMeta.SortOrdinal);
                                }

                                sort[i]._order = colMeta.SortOrder;
                                sort[i]._sortOrdinal = colMeta.SortOrdinal;
                                sortOrdinalSpecified[colMeta.SortOrdinal] = true;
                                if (colMeta.SortOrdinal > maxSortOrdinal)
                                {
                                    maxSortOrdinal = colMeta.SortOrdinal;
                                }
                                sortCount++;
                            }
                        }

                        if (keyCols != null)
                        {
                            props = new SmiMetaDataPropertyCollection();
                            props[SmiPropertySelector.UniqueKey] = new SmiUniqueKeyProperty(new List<bool>(keyCols));
                        }

                        if (defaultFields != null)
                        {
                            // May have already created props list in unique key handling
                            props ??= new SmiMetaDataPropertyCollection();
                            props[SmiPropertySelector.DefaultFields] = new SmiDefaultFieldsProperty(new List<bool>(defaultFields));
                        }

                        if (0 < sortCount)
                        {
                            // validate monotonically increasing sort order.
                            //  Since we already checked for duplicates, we just need
                            //  to watch for values outside of the sortCount range.
                            if (maxSortOrdinal >= sortCount)
                            {
                                // there is at least one hole, find the first one
                                int i;
                                for (i = 0; i < sortCount; i++)
                                {
                                    if (!sortOrdinalSpecified[i])
                                    {
                                        break;
                                    }
                                }
                                Debug.Assert(i < sortCount, "SqlParameter.GetActualFieldsAndProperties: SortOrdinal hole-finding algorithm failed!");
                                throw SQL.MissingSortOrdinal(i);
                            }

                            // May have already created props list
                            props ??= new SmiMetaDataPropertyCollection();
                            props[SmiPropertySelector.SortOrder] = new SmiOrderProperty(
                                    new List<SmiOrderProperty.SmiColumnOrder>(sort));
                        }

                        if (!isList)
                        {
                            // pack it up so we don't have to rewind to send the first value
                            peekAhead = new ParameterPeekAheadValue()
                            {
                                Enumerator = enumerator,
                                FirstRecord = firstRecord
                            };

                            // now that it's all packaged, make sure we don't dispose it.
                            enumerator = null;
                        }
                    }
                    else
                    {
                        throw SQL.NotEnoughColumnsInStructuredType();
                    }
                }
                finally
                {
                    if (enumerator != null)
                    {
                        enumerator.Dispose();
                    }
                }
            }
            else if (value is Morion.SqlClient.ISqlTypedRowSource typedSource)
            {
                int fieldCount = typedSource.FieldCount;
                if (fieldCount <= 0)
                {
                    throw SQL.NotEnoughColumnsInStructuredType();
                }

                fields = new List<SmiExtendedMetaData>(fieldCount);
                for (int i = 0; i < fieldCount; i++)
                {
                    SqlDbType sqlDbType = typedSource.GetColumnSqlDbType(i);
                    int maxLen = typedSource.GetColumnMaxLength(i);
                    byte prec = typedSource.GetColumnPrecision(i);
                    byte sc = typedSource.GetColumnScale(i);
                    string colName = typedSource.GetColumnName(i);
                    fields.Add(new SmiExtendedMetaData(
                        sqlDbType,
                        maxLen,
                        prec,
                        sc,
                        0,
                        SqlCompareOptions.None,
                        userDefinedType: null,
                        isMultiValued: false,
                        fieldMetaData: null,
                        extendedProperties: null,
                        name: colName,
                        typeSpecificNamePart1: null,
                        typeSpecificNamePart2: null,
                        typeSpecificNamePart3: null));
                }
            }
            else if (value is DbDataReader dbReader)
            {
                DataTable schema = dbReader.GetSchemaTable();
                if (schema.Rows.Count <= 0)
                {
                    throw SQL.NotEnoughColumnsInStructuredType();
                }

                int fieldCount = schema.Rows.Count;
                fields = new List<SmiExtendedMetaData>(fieldCount);
                bool[] keyCols = new bool[fieldCount];
                bool hasKey = false;
                int ordinalForIsKey = schema.Columns[SchemaTableColumn.IsKey].Ordinal;
                int ordinalForColumnOrdinal = schema.Columns[SchemaTableColumn.ColumnOrdinal].Ordinal;
                // Extract column metadata
                for (int rowOrdinal = 0; rowOrdinal < fieldCount; rowOrdinal++)
                {
                    DataRow row = schema.Rows[rowOrdinal];
                    SmiExtendedMetaData candidateMd = MetaDataUtilsSmi.SmiMetaDataFromSchemaTableRow(row);

                    // Determine destination ordinal.  Allow for ordinal not specified by assuming rowOrdinal *is* columnOrdinal
                    // in that case, but don't worry about mix-and-match of the two techniques
                    int columnOrdinal = rowOrdinal;
                    if (!row.IsNull(ordinalForColumnOrdinal))
                    {
                        columnOrdinal = (int)row[ordinalForColumnOrdinal];
                    }

                    // After this point, things we are creating (keyCols, fields) should be accessed by columnOrdinal
                    // while the source should just be accessed via "row".

                    // Watch for out-of-range ordinals
                    if (columnOrdinal >= fieldCount || columnOrdinal < 0)
                    {
                        throw SQL.InvalidSchemaTableOrdinals();
                    }

                    // extend empty space if out-of-order ordinal
                    while (columnOrdinal > fields.Count)
                    {
                        fields.Add(null);
                    }

                    // Now add the candidate to the list
                    if (fields.Count == columnOrdinal)
                    {
                        fields.Add(candidateMd);
                    }
                    else
                    {
                        // Disallow two columns using the same ordinal (even if due to mixing null and non-null columnOrdinals)
                        if (fields[columnOrdinal] != null)
                        {
                            throw SQL.InvalidSchemaTableOrdinals();
                        }

                        // Don't use insert, since it shifts all later columns down a notch
                        fields[columnOrdinal] = candidateMd;
                    }

                    // Propagate key information
                    if (!row.IsNull(ordinalForIsKey) && (bool)row[ordinalForIsKey])
                    {
                        keyCols[columnOrdinal] = true;
                        hasKey = true;
                    }
                }

#if DEBUG
                // Check for holes
                //  Above loop logic prevents holes since:
                //      1) loop processes fieldcount # of columns
                //      2) no ordinals outside continuous range from 0 to fieldcount - 1 are allowed
                //      3) no duplicate ordinals are allowed
                // But assert no holes to be sure.
                foreach (SmiExtendedMetaData md in fields)
                {
                    Debug.Assert(md != null, "Shouldn't be able to have holes, since original loop algorithm prevents such.");
                }
#endif

                // Add unique key property, if any defined.
                if (hasKey)
                {
                    props = new SmiMetaDataPropertyCollection();
                    props[SmiPropertySelector.UniqueKey] = new SmiUniqueKeyProperty(new List<bool>(keyCols));
                }
            }
        }

        internal byte GetActualScale()
        {
            if (ShouldSerializeScale())
            {
                return ScaleInternal;
            }

            if (GetMetaTypeOnly().IsVarTime)
            {
                return TdsEnums.DEFAULT_VARTIME_SCALE;
            }
            if (HasUnboxedPrimitive)
            {
                if (_primitiveKind == ParameterPrimitiveKind.Decimal)
                {
                    return _primitive.Decimal.Scale;
                }
                if (GetMetaTypeOnly().SqlDbType != SqlDbType.Decimal)
                {
                    return 0;
                }
            }
            return ValueScale(CoercedValue);
        }

        //
        // always returns data in bytes - except for non-unicode chars, which will be in number of chars
        //
        internal int GetActualSize()
        {
            MetaType mt = InternalMetaType;
            SqlDbType actualType = mt.SqlDbType;
            // NOTE: Users can change the Udt at any time, so we may need to recalculate
            if ((_actualSize == -1) || (actualType == SqlDbType.Udt))
            {
                if (HasUnboxedPrimitive && TryGetUnboxedActualSize(mt, out int unboxedSize))
                {
                    _actualSize = unboxedSize;
                    return unboxedSize;
                }

                _actualSize = 0;
                object val = GetCoercedValue();
                bool isSqlVariant = false;

                if (IsNull && !mt.IsVarTime)
                {
                    return 0;
                }

                // if this is a backend SQLVariant type, then infer the TDS type from the SQLVariant type
                if (actualType == SqlDbType.Variant)
                {
                    mt = MetaType.GetMetaTypeFromValue(val, streamAllowed: false);
                    actualType = MetaType.GetSqlDataType(mt.TDSType, 0 /*no user type*/, 0 /*non-nullable type*/).SqlDbType;
                    isSqlVariant = true;
                }

                if (mt.IsFixed)
                {
                    _actualSize = mt.FixedLength;
                }
                else
                {
                    // @hack: until we have ForceOffset behavior we have the following semantics:
                    // @hack: if the user supplies a Size through the Size property or constructor,
                    // @hack: we only send a MAX of Size bytes over.  If the actualSize is < Size, then
                    // @hack: we send over actualSize
                    int coercedSize = 0;

                    // get the actual length of the data, in bytes
                    switch (actualType)
                    {
                        case SqlDbType.NChar:
                        case SqlDbType.NVarChar:
                        case SqlDbType.NText:
                        case SqlDbType.Xml:
                        case SqlDbTypeExtensions.Json:
                            {
                                coercedSize = ((!HasFlag(SqlParameterFlags.IsNull)) && (!HasFlag(SqlParameterFlags.CoercedValueIsDataFeed))) ? StringSize(val, HasFlag(SqlParameterFlags.CoercedValueIsSqlType)) : 0;
                                _actualSize = (ShouldSerializeSize() ? Size : 0);
                                _actualSize = (ShouldSerializeSize() && (_actualSize <= coercedSize)) ? _actualSize : coercedSize;
                                if (_actualSize == -1)
                                {
                                    _actualSize = coercedSize;
                                }
                                _actualSize <<= 1;
                            }
                            break;
                        case SqlDbType.Char:
                        case SqlDbType.VarChar:
                        case SqlDbType.Text:
                            {
                                // for these types, ActualSize is the num of chars, not actual bytes - since non-unicode chars are not always uniform size
                                coercedSize = (!HasFlag(SqlParameterFlags.IsNull) && (!HasFlag(SqlParameterFlags.CoercedValueIsDataFeed))) ? (StringSize(val, HasFlag(SqlParameterFlags.CoercedValueIsSqlType))) : 0;
                                _actualSize = (ShouldSerializeSize() ? Size : 0);
                                _actualSize = (ShouldSerializeSize() && (_actualSize <= coercedSize)) ? _actualSize : coercedSize;
                                if (_actualSize == -1)
                                {
                                    _actualSize = coercedSize;
                                }
                            }
                            break;
                        case SqlDbType.Binary:
                        case SqlDbType.VarBinary:
                        case SqlDbType.Image:
                        case SqlDbType.Timestamp:
                        case SqlDbTypeExtensions.Vector:
                            coercedSize = (!HasFlag(SqlParameterFlags.IsNull) && (!HasFlag(SqlParameterFlags.CoercedValueIsDataFeed))) ? (BinarySize(val, HasFlag(SqlParameterFlags.CoercedValueIsSqlType))) : 0;
                            _actualSize = (ShouldSerializeSize() ? Size : 0);
                            _actualSize = ((ShouldSerializeSize() && (_actualSize <= coercedSize)) ? _actualSize : coercedSize);
                            if (_actualSize == -1)
                            {
                                _actualSize = coercedSize;
                            }
                            break;
                        case SqlDbType.Udt:
                            if (!IsNull)
                            {
                                coercedSize = SerializationHelperSql9.SizeInBytes(val);
                            }
                            break;
                        case SqlDbType.Structured:
                            coercedSize = -1;
                            break;
                        case SqlDbType.Time:
                            _actualSize = isSqlVariant ? 5 : MetaType.GetTimeSizeFromScale(GetActualScale());
                            break;
                        case SqlDbType.DateTime2:
                            // Date in number of days (3 bytes) + time
                            _actualSize = 3 + (isSqlVariant ? 5 : MetaType.GetTimeSizeFromScale(GetActualScale()));
                            break;
                        case SqlDbType.DateTimeOffset:
                            // Date in days (3 bytes) + offset in minutes (2 bytes) + time
                            _actualSize = 5 + (isSqlVariant ? 5 : MetaType.GetTimeSizeFromScale(GetActualScale()));
                            break;
                        default:
                            Debug.Fail("Unknown variable length type!");
                            break;
                    }

                    // don't even send big values over to the variant
                    if (isSqlVariant && (coercedSize > TdsEnums.TYPE_SIZE_LIMIT))
                    {
                        throw SQL.ParameterInvalidVariant(ParameterName);
                    }
                }
            }

            return _actualSize;
        }

        internal byte GetActualPrecision()
        {
            if (ShouldSerializePrecision())
            {
                return PrecisionInternal;
            }
            if (HasUnboxedPrimitive)
            {
                if (_primitiveKind == ParameterPrimitiveKind.Decimal)
                {
                    return ((SqlDecimal)_primitive.Decimal).Precision;
                }
                if (GetMetaTypeOnly().SqlDbType != SqlDbType.Decimal)
                {
                    return 0;
                }
            }
            return ValuePrecision(CoercedValue);
        }
    }
}
