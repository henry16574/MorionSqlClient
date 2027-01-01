// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Globalization;
using System.Data.SqlTypes;
using Microsoft.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.Data.SqlClient.Server
{
    public sealed partial class SqlMetaData
    {

        // Construction for Udt type
        private void Construct(
            string name, 
            SqlDbType dbType,
            Type userDefinedType, 
            string serverTypeName, 
            bool useServerDefault,
            bool isUniqueKey, 
            SortOrder columnSortOrder, 
            int sortOrdinal
        )
        {
            AssertNameIsValid(name);

            ValidateSortOrder(columnSortOrder, sortOrdinal);

            if (SqlDbType.Udt != dbType)
            {
                throw SQL.InvalidSqlDbTypeForConstructor(dbType);
            }

            if (userDefinedType == null)
            {
                throw ADP.ArgumentNull(nameof(userDefinedType));
            }

            SetDefaultsForType(SqlDbType.Udt);

            _name = name;
            _maxLength = SerializationHelperSql9.GetUdtMaxLength(userDefinedType);
            _udtType = userDefinedType;
            _serverTypeName = serverTypeName;
            _useServerDefault = useServerDefault;
            _isUniqueKey = isUniqueKey;
            _columnSortOrder = columnSortOrder;
            _sortOrdinal = sortOrdinal;
        }

        // Construction for Xml type
        private void Construct(
            string name, 
            SqlDbType dbType, 
            string database, 
            string owningSchema,
            string objectName, 
            bool useServerDefault, 
            bool isUniqueKey, 
            SortOrder columnSortOrder,
            int sortOrdinal
        )
        {
            AssertNameIsValid(name);

            ValidateSortOrder(columnSortOrder, sortOrdinal);

            if (SqlDbType.Xml != dbType)
            {
                throw SQL.InvalidSqlDbTypeForConstructor(dbType);
            }

            if (database != null || owningSchema != null)
            {
                if (objectName == null)
                {
                    throw ADP.ArgumentNull(nameof(objectName));
                }
            }

            SetDefaultsForType(SqlDbType.Xml);

            _name = name;
            _xmlSchemaCollectionDatabase = database;
            _xmlSchemaCollectionOwningSchema = owningSchema;
            _xmlSchemaCollectionName = objectName;
            _useServerDefault = useServerDefault;
            _isUniqueKey = isUniqueKey;
            _columnSortOrder = columnSortOrder;
            _sortOrdinal = sortOrdinal;
        }

        private void AssertNameIsValid(string name)
        {
            if (name == null)
            {
                throw ADP.ArgumentNull(nameof(name));
            }

            if (SmiMetaData.MaxNameLength < name.Length)
            {
                throw SQL.NameTooLong(nameof(name));
            }
        }

        private void ValidateSortOrder(SortOrder columnSortOrder, int sortOrdinal)
        {
            // Check that sort order is valid enum value.
            if (
                SortOrder.Unspecified != columnSortOrder &&
                SortOrder.Ascending != columnSortOrder &&
                SortOrder.Descending != columnSortOrder
            )
            {
                throw SQL.InvalidSortOrder(columnSortOrder);
            }

            // Must specify both sort order and ordinal, or neither
            if ((SortOrder.Unspecified == columnSortOrder) != (DefaultSortOrdinal == sortOrdinal))
            {
                throw SQL.MustSpecifyBothSortOrderAndOrdinal(columnSortOrder, sortOrdinal);
            }
        }

        private static void ValidateGlobalizationInvariantLcid(SqlDbType dbType)
        {
            if (LocalAppContextSwitches.GlobalizationInvariantMode &&
                (dbType is SqlDbType.Char or SqlDbType.VarChar or SqlDbType.Text
                    or SqlDbType.NChar or SqlDbType.NVarChar or SqlDbType.NText))
            {
                throw SQL.GlobalizationInvariantModeRequiresLcid();
            }
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue27/*' />
        public short Adjust(short value)
        {
            if (SqlDbType.SmallInt != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue28/*' />
        public int Adjust(int value)
        {
            if (SqlDbType.Int != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue29/*' />
        public long Adjust(long value)
        {
            if (SqlDbType.BigInt != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue31/*' />
        public float Adjust(float value)
        {
            if (SqlDbType.Real != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue25/*' />
        public double Adjust(double value)
        {
            if (SqlDbType.Float != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue32/*' />
        public string Adjust(string value)
        {
            if (SqlDbType.Char == SqlDbType || SqlDbType.NChar == SqlDbType)
            {
                // Don't pad null values
                if (value != null)
                {
                    // Pad if necessary
                    if (value.Length < MaxLength)
                    {
                        value = value.PadRight((int)MaxLength);
                    }
                }
            }
            else if (SqlDbType.VarChar != SqlDbType &&
                     SqlDbType.NVarChar != SqlDbType &&
                     SqlDbType.Text != SqlDbType &&
                     SqlDbType.NText != SqlDbType)
            {
                ThrowInvalidType();
            }

            // Handle null values after type check
            if (value == null)
            {
                return null;
            }

            if (value.Length > MaxLength && Max != MaxLength)
            {
                value = value.Remove((int)MaxLength, (int)(value.Length - MaxLength));
            }

            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue24/*' />
        public decimal Adjust(decimal value)
        {
            if (SqlDbType.Decimal != SqlDbType &&
                SqlDbType.Money != SqlDbType &&
                SqlDbType.SmallMoney != SqlDbType)
            {
                ThrowInvalidType();
            }

            if (SqlDbType.Decimal != SqlDbType)
            {
                VerifyMoneyRange(new SqlMoney(value));
                return value;
            }
            else
            {
                SqlDecimal sdValue = InternalAdjustSqlDecimal(new SqlDecimal(value));
                return sdValue.Value;
            }
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue22/*' />
        public DateTime Adjust(DateTime value)
        {
            if (SqlDbType.DateTime == SqlDbType || SqlDbType.SmallDateTime == SqlDbType)
            {
                VerifyDateTimeRange(value);
            }
            else if (SqlDbType.DateTime2 == SqlDbType)
            {
                return new DateTime(InternalAdjustTimeTicks(value.Ticks));
            }
            else if (SqlDbType.Date == SqlDbType)
            {
                return value.Date;
            }
            else
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue26/*' />
        public Guid Adjust(Guid value)
        {
            if (SqlDbType.UniqueIdentifier != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue7/*' />
        public SqlBoolean Adjust(SqlBoolean value)
        {
            if (SqlDbType.Bit != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue8/*' />
        public SqlByte Adjust(SqlByte value)
        {
            if (SqlDbType.TinyInt != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue15/*' />
        public SqlInt16 Adjust(SqlInt16 value)
        {
            if (SqlDbType.SmallInt != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue16/*' />
        public SqlInt32 Adjust(SqlInt32 value)
        {
            if (SqlDbType.Int != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue17/*' />
        public SqlInt64 Adjust(SqlInt64 value)
        {
            if (SqlDbType.BigInt != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue19/*' />
        public SqlSingle Adjust(SqlSingle value)
        {
            if (SqlDbType.Real != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue13/*' />
        public SqlDouble Adjust(SqlDouble value)
        {
            if (SqlDbType.Float != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue18/*' />
        public SqlMoney Adjust(SqlMoney value)
        {
            if (SqlDbType.Money != SqlDbType && SqlDbType.SmallMoney != SqlDbType)
            {
                ThrowInvalidType();
            }
            if (!value.IsNull)
            {
                VerifyMoneyRange(value);
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue11/*' />
        public SqlDateTime Adjust(SqlDateTime value)
        {
            if (SqlDbType.DateTime != SqlDbType && SqlDbType.SmallDateTime != SqlDbType)
            {
                ThrowInvalidType();
            }
            if (!value.IsNull)
            {
                VerifyDateTimeRange(value.Value);
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue12/*' />
        public SqlDecimal Adjust(SqlDecimal value)
        {
            if (SqlDbType.Decimal != SqlDbType)
            {
                ThrowInvalidType();
            }
            return InternalAdjustSqlDecimal(value);
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue20/*' />
        public SqlString Adjust(SqlString value)
        {
            if (SqlDbType.Char == SqlDbType || SqlDbType.NChar == SqlDbType)
            {
                //DBG.Assert(Max!=MaxLength, "SqlMetaData.Adjust(SqlString): Fixed-length type with Max length!");
                // Don't pad null values
                if (!value.IsNull)
                {
                    // Pad fixed-length types
                    if (value.Value.Length < MaxLength)
                    {
                        return new SqlString(value.Value.PadRight((int)MaxLength));
                    }
                }
            }
            else if (
                SqlDbType.VarChar != SqlDbType &&
                SqlDbType.NVarChar != SqlDbType &&
                SqlDbType.Text != SqlDbType &&
                SqlDbType.NText != SqlDbType
            )
            {
                ThrowInvalidType();
            }

            // Handle null values after type check
            if (value.IsNull)
            {
                return value;
            }

            // trim all types
            if (value.Value.Length > MaxLength && Max != MaxLength)
            {
                value = new SqlString(value.Value.Remove((int)MaxLength, (int)(value.Value.Length - MaxLength)));
            }

            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue6/*' />
        public SqlBinary Adjust(SqlBinary value)
        {
            if (SqlDbType.Binary == SqlDbType || SqlDbType.Timestamp == SqlDbType)
            {
                if (!value.IsNull)
                {
                    // Pad fixed-length types
                    if (value.Length < MaxLength)
                    {
                        byte[] rgbValue = value.Value;
                        byte[] rgbNewValue = new byte[MaxLength];
                        Buffer.BlockCopy(rgbValue, 0, rgbNewValue, 0, rgbValue.Length);
                        Array.Clear(rgbNewValue, rgbValue.Length, rgbNewValue.Length - rgbValue.Length);
                        return new SqlBinary(rgbNewValue);
                    }
                }
            }
            else if (SqlDbType.VarBinary != SqlDbType && SqlDbType.Image != SqlDbType)
            {
                ThrowInvalidType();
            }

            // Handle null values
            if (value.IsNull)
            {
                return value;
            }

            // trim all types
            if (value.Length > MaxLength && Max != MaxLength)
            {
                byte[] rgbValue = value.Value;
                byte[] rgbNewValue = new byte[MaxLength];
                Buffer.BlockCopy(rgbValue,0, rgbNewValue,0, (int)MaxLength);
                value = new SqlBinary(rgbNewValue);
            }

            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue14/*' />
        public SqlGuid Adjust(SqlGuid value)
        {
            if (SqlDbType.UniqueIdentifier != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue10/*' />
        public SqlChars Adjust(SqlChars value)
        {
            if (SqlDbType.Char == SqlDbType || SqlDbType.NChar == SqlDbType)
            {
                //DBG.Assert(Max!=MaxLength, "SqlMetaData.Adjust(SqlChars): Fixed-length type with Max length!");
                // Don't pad null values
                if (value != null && !value.IsNull)
                {
                    // Pad fixed-length types
                    long oldLength = value.Length;
                    if (oldLength < MaxLength)
                    {
                        // Make sure buffer is long enough
                        if (value.MaxLength < MaxLength)
                        {
                            char[] rgchNew = new char[(int)MaxLength];
                            Array.Copy(value.Buffer, rgchNew, (int)oldLength);
                            value = new SqlChars(rgchNew);
                        }

                        // pad extra space
                        char[] rgchTemp = value.Buffer;
                        for (long i = oldLength; i < MaxLength; i++)
                        {
                            rgchTemp[i] = ' ';
                        }

                        value.SetLength(MaxLength);
                        return value;
                    }
                }
            }
            else if (
                SqlDbType.VarChar != SqlDbType &&
                SqlDbType.NVarChar != SqlDbType &&
                SqlDbType.Text != SqlDbType &&
                SqlDbType.NText != SqlDbType
            )
            {
                ThrowInvalidType();
            }

            // Handle null values after type check.
            if (value == null || value.IsNull)
            {
                return value;
            }

            // trim all types
            if (value.Length > MaxLength && Max != MaxLength)
            {
                value.SetLength(MaxLength);
            }

            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue9/*' />
        public SqlBytes Adjust(SqlBytes value)
        {
            if (SqlDbType.Binary == SqlDbType || SqlDbType.Timestamp == SqlDbType)
            {
                //DBG.Assert(Max!=MaxLength, "SqlMetaData.Adjust(SqlBytes): Fixed-length type with Max length!");
                // Don't pad null values
                if (value != null && !value.IsNull)
                {
                    // Pad fixed-length types
                    int oldLength = (int)value.Length;
                    if (oldLength < MaxLength)
                    {
                        // Make sure buffer is long enough
                        if (value.MaxLength < MaxLength)
                        {
                            byte[] rgbNew = new byte[MaxLength];
                            Buffer.BlockCopy(value.Buffer, 0,rgbNew,0, (int)oldLength);
                            value = new SqlBytes(rgbNew);
                        }

                        // pad extra space
                        byte[] rgbTemp = value.Buffer;
                        Array.Clear(rgbTemp, oldLength, rgbTemp.Length - oldLength);
                        value.SetLength(MaxLength);
                        return value;
                    }
                }
            }
            else if (SqlDbType.VarBinary != SqlDbType && SqlDbType.Image != SqlDbType)
            {
                ThrowInvalidType();
            }

            // Handle null values after type check.
            if (value == null || value.IsNull)
            {
                return value;
            }

            // trim all types
            if (value.Length > MaxLength && Max != MaxLength)
            {
                value.SetLength(MaxLength);
            }

            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue21/*' />
        public SqlXml Adjust(SqlXml value)
        {
            if (SqlDbType.Xml != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue33/*' />
        public TimeSpan Adjust(TimeSpan value)
        {
            if (SqlDbType.Time != SqlDbType)
            {
                ThrowInvalidType();
            }
            VerifyTimeRange(value);
            return new TimeSpan(InternalAdjustTimeTicks(value.Ticks));
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue23/*' />
        public DateTimeOffset Adjust(DateTimeOffset value)
        {
            if (SqlDbType.DateTimeOffset != SqlDbType)
            {
                ThrowInvalidType();
            }
            return new DateTimeOffset(InternalAdjustTimeTicks(value.Ticks), value.Offset);
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue30/*' />
        public object Adjust(object value)
        {
            // Pass null references through
            if (value == null)
            {
                return null;
            }

            Type dataType = value.GetType();
            switch (Type.GetTypeCode(dataType))
            {
                case TypeCode.Boolean:
                    value = Adjust((bool)value);
                    break;
                case TypeCode.Byte:
                    value = Adjust((byte)value);
                    break;
                case TypeCode.Char:
                    value = Adjust((char)value);
                    break;
                case TypeCode.DateTime:
                    value = Adjust((DateTime)value);
                    break;
                case TypeCode.DBNull:    /* DBNull passes through as is for all types */
                    break;
                case TypeCode.Decimal:
                    value = Adjust((decimal)value);
                    break;
                case TypeCode.Double:
                    value = Adjust((double)value);
                    break;
                case TypeCode.Empty:
                    throw ADP.InvalidDataType(TypeCode.Empty);
                case TypeCode.Int16:
                    value = Adjust((short)value);
                    break;
                case TypeCode.Int32:
                    value = Adjust((int)value);
                    break;
                case TypeCode.Int64:
                    value = Adjust((long)value);
                    break;
                case TypeCode.SByte:
                    throw ADP.InvalidDataType(TypeCode.SByte);
                case TypeCode.Single:
                    value = Adjust((float)value);
                    break;
                case TypeCode.String:
                    value = Adjust((string)value);
                    break;
                case TypeCode.UInt16:
                    throw ADP.InvalidDataType(TypeCode.UInt16);
                case TypeCode.UInt32:
                    throw ADP.InvalidDataType(TypeCode.UInt32);
                case TypeCode.UInt64:
                    throw ADP.InvalidDataType(TypeCode.UInt64);
                case TypeCode.Object:
                    if (dataType == typeof(byte[]))
                    {
                        value = Adjust((byte[])value);
                    }
                    else if (dataType == typeof(char[]))
                    {
                        value = Adjust((char[])value);
                    }
                    else if (dataType == typeof(Guid))
                    {
                        value = Adjust((Guid)value);
                    }
                    else if (dataType == typeof(object))
                    {
                        throw ADP.InvalidDataType(TypeCode.UInt64);
                    }
                    else if (dataType == typeof(SqlBinary))
                    {
                        value = Adjust((SqlBinary)value);
                    }
                    else if (dataType == typeof(SqlBoolean))
                    {
                        value = Adjust((SqlBoolean)value);
                    }
                    else if (dataType == typeof(SqlByte))
                    {
                        value = Adjust((SqlByte)value);
                    }
                    else if (dataType == typeof(SqlDateTime))
                    {
                        value = Adjust((SqlDateTime)value);
                    }
                    else if (dataType == typeof(SqlDouble))
                    {
                        value = Adjust((SqlDouble)value);
                    }
                    else if (dataType == typeof(SqlGuid))
                    {
                        value = Adjust((SqlGuid)value);
                    }
                    else if (dataType == typeof(SqlInt16))
                    {
                        value = Adjust((SqlInt16)value);
                    }
                    else if (dataType == typeof(SqlInt32))
                    {
                        value = Adjust((SqlInt32)value);
                    }
                    else if (dataType == typeof(SqlInt64))
                    {
                        value = Adjust((SqlInt64)value);
                    }
                    else if (dataType == typeof(SqlMoney))
                    {
                        value = Adjust((SqlMoney)value);
                    }
                    else if (dataType == typeof(SqlDecimal))
                    {
                        value = Adjust((SqlDecimal)value);
                    }
                    else if (dataType == typeof(SqlSingle))
                    {
                        value = Adjust((SqlSingle)value);
                    }
                    else if (dataType == typeof(SqlString))
                    {
                        value = Adjust((SqlString)value);
                    }
                    else if (dataType == typeof(SqlChars))
                    {
                        value = Adjust((SqlChars)value);
                    }
                    else if (dataType == typeof(SqlBytes))
                    {
                        value = Adjust((SqlBytes)value);
                    }
                    else if (dataType == typeof(SqlXml))
                    {
                        value = Adjust((SqlXml)value);
                    }
                    else if (dataType == typeof(TimeSpan))
                    {
                        value = Adjust((TimeSpan)value);
                    }
                    else if (dataType == typeof(DateTimeOffset))
                    {
                        value = Adjust((DateTimeOffset)value);
                    }
                    else
                    {
                        // Handle UDTs?
                        throw ADP.UnknownDataType(dataType);
                    }
                    break;

                default:
                    throw ADP.UnknownDataTypeCode(dataType, Type.GetTypeCode(dataType));
            }

            return value;
        }
    }
}
