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

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/InferFromValue/*' />
        public static SqlMetaData InferFromValue(object value, string name)
        {
            if (value == null)
            {
                throw ADP.ArgumentNull(nameof(value));
            }
            SqlMetaData smd;
            Type dataType = value.GetType();
            switch (Type.GetTypeCode(dataType))
            {
                case TypeCode.Boolean:
                    smd = new SqlMetaData(name, SqlDbType.Bit);
                    break;
                case TypeCode.Byte:
                    smd = new SqlMetaData(name, SqlDbType.TinyInt);
                    break;
                case TypeCode.Char:
                    smd = new SqlMetaData(name, SqlDbType.NVarChar, 1);
                    break;
                case TypeCode.DateTime:
                    smd = new SqlMetaData(name, SqlDbType.DateTime);
                    break;
                case TypeCode.DBNull:
                    throw ADP.InvalidDataType(TypeCode.DBNull);
                case TypeCode.Decimal:
                    {
                        SqlDecimal sd = new SqlDecimal((decimal)value);
                        smd = new SqlMetaData(name, SqlDbType.Decimal, sd.Precision, sd.Scale);
                    }
                    break;
                case TypeCode.Double:
                    smd = new SqlMetaData(name, SqlDbType.Float);
                    break;
                case TypeCode.Empty:
                    throw ADP.InvalidDataType(TypeCode.Empty);
                case TypeCode.Int16:
                    smd = new SqlMetaData(name, SqlDbType.SmallInt);
                    break;
                case TypeCode.Int32:
                    smd = new SqlMetaData(name, SqlDbType.Int);
                    break;
                case TypeCode.Int64:
                    smd = new SqlMetaData(name, SqlDbType.BigInt);
                    break;
                case TypeCode.SByte:
                    throw ADP.InvalidDataType(TypeCode.SByte);
                case TypeCode.Single:
                    smd = new SqlMetaData(name, SqlDbType.Real);
                    break;
                case TypeCode.String:
                    {
                        long maxLen = ((string)value).Length;
                        if (maxLen < 1)
                        {
                            maxLen = 1;
                        }
                        if (MaxUnicodeLength < maxLen)
                        {
                            maxLen = Max;
                        }
                        smd = new SqlMetaData(name, SqlDbType.NVarChar, maxLen);
                    }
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
                        long maxLen = ((byte[])value).Length;
                        if (maxLen < 1)
                        {
                            maxLen = 1;
                        }
                        if (MaxBinaryLength < maxLen)
                        {
                            maxLen = Max;
                        }
                        smd = new SqlMetaData(name, SqlDbType.VarBinary, maxLen);
                    }
                    else if (dataType == typeof(char[]))
                    {
                        long maxLen = ((char[])value).Length;
                        if (maxLen < 1)
                        {
                            maxLen = 1;
                        }
                        if (MaxUnicodeLength < maxLen)
                        {
                            maxLen = Max;
                        }
                        smd = new SqlMetaData(name, SqlDbType.NVarChar, maxLen);
                    }
                    else if (dataType == typeof(Guid))
                    {
                        smd = new SqlMetaData(name, SqlDbType.UniqueIdentifier);
                    }
                    else if (dataType == typeof(object))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Variant);
                    }
                    else if (dataType == typeof(SqlBinary))
                    {
                        long maxLen;
                        SqlBinary sb = ((SqlBinary)value);
                        if (!sb.IsNull)
                        {
                            maxLen = sb.Length;
                            if (maxLen < 1)
                            {
                                maxLen = 1;
                            }
                            if (MaxBinaryLength < maxLen)
                            {
                                maxLen = Max;
                            }
                        }
                        else
                        {
                            maxLen = s_defaults[(int)SqlDbType.VarBinary].MaxLength;
                        }
                        smd = new SqlMetaData(name, SqlDbType.VarBinary, maxLen);
                    }
                    else if (dataType == typeof(SqlBoolean))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Bit);
                    }
                    else if (dataType == typeof(SqlByte))
                    {
                        smd = new SqlMetaData(name, SqlDbType.TinyInt);
                    }
                    else if (dataType == typeof(SqlDateTime))
                    {
                        smd = new SqlMetaData(name, SqlDbType.DateTime);
                    }
                    else if (dataType == typeof(SqlDouble))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Float);
                    }
                    else if (dataType == typeof(SqlGuid))
                    {
                        smd = new SqlMetaData(name, SqlDbType.UniqueIdentifier);
                    }
                    else if (dataType == typeof(SqlInt16))
                    {
                        smd = new SqlMetaData(name, SqlDbType.SmallInt);
                    }
                    else if (dataType == typeof(SqlInt32))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Int);
                    }
                    else if (dataType == typeof(SqlInt64))
                    {
                        smd = new SqlMetaData(name, SqlDbType.BigInt);
                    }
                    else if (dataType == typeof(SqlMoney))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Money);
                    }
                    else if (dataType == typeof(SqlDecimal))
                    {
                        byte bPrec;
                        byte scale;
                        SqlDecimal sd = (SqlDecimal)value;
                        if (!sd.IsNull)
                        {
                            bPrec = sd.Precision;
                            scale = sd.Scale;
                        }
                        else
                        {
                            bPrec = s_defaults[(int)SqlDbType.Decimal].Precision;
                            scale = s_defaults[(int)SqlDbType.Decimal].Scale;
                        }
                        smd = new SqlMetaData(name, SqlDbType.Decimal, bPrec, scale);
                    }
                    else if (dataType == typeof(SqlSingle))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Real);
                    }
                    else if (dataType == typeof(SqlString))
                    {
                        SqlString ss = (SqlString)value;
                        if (!ss.IsNull)
                        {
                            long maxLen = ss.Value.Length;
                            if (maxLen < 1)
                            {
                                maxLen = 1;
                            }
                            if (maxLen > MaxUnicodeLength)
                            {
                                maxLen = Max;
                            }
                            smd = new SqlMetaData(name, SqlDbType.NVarChar, maxLen, ss.LCID, ss.SqlCompareOptions);
                        }
                        else
                        {
                            smd = new SqlMetaData(name, SqlDbType.NVarChar, s_defaults[(int)SqlDbType.NVarChar].MaxLength);
                        }
                    }
                    else if (dataType == typeof(SqlChars))
                    {
                        long maxLen;
                        SqlChars sch = (SqlChars)value;
                        if (!sch.IsNull)
                        {
                            maxLen = sch.Length;
                            if (maxLen < 1)
                            {
                                maxLen = 1;
                            }
                            if (maxLen > MaxUnicodeLength)
                            {
                                maxLen = Max;
                            }
                        }
                        else
                        {
                            maxLen = s_defaults[(int)SqlDbType.NVarChar].MaxLength;
                        }
                        smd = new SqlMetaData(name, SqlDbType.NVarChar, maxLen);
                    }
                    else if (dataType == typeof(SqlBytes))
                    {
                        long maxLen;
                        SqlBytes sb = (SqlBytes)value;
                        if (!sb.IsNull)
                        {
                            maxLen = sb.Length;
                            if (maxLen < 1)
                            {
                                maxLen = 1;
                            }
                            else if (MaxBinaryLength < maxLen)
                            {
                                maxLen = Max;
                            }
                        }
                        else
                        {
                            maxLen = s_defaults[(int)SqlDbType.VarBinary].MaxLength;
                        }
                        smd = new SqlMetaData(name, SqlDbType.VarBinary, maxLen);
                    }
                    else if (dataType == typeof(SqlXml))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Xml);
                    }
                    else if (dataType == typeof(TimeSpan))
                    {
                        smd = new SqlMetaData(name, SqlDbType.Time, 0, InferScaleFromTimeTicks(((TimeSpan)value).Ticks));
                    }
                    else if (dataType == typeof(DateTimeOffset))
                    {
                        smd = new SqlMetaData(name, SqlDbType.DateTimeOffset, 0, InferScaleFromTimeTicks(((DateTimeOffset)value).Ticks));
                    }
                    else
                    {
                        throw ADP.UnknownDataType(dataType);
                    }
                    break;

                default:
                    throw ADP.UnknownDataTypeCode(dataType, Type.GetTypeCode(dataType));
            }

            return smd;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue1/*' />
        public bool Adjust(bool value)
        {
            if (SqlDbType.Bit != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue2/*' />
        public byte Adjust(byte value)
        {
            if (SqlDbType.TinyInt != SqlDbType)
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue3/*' />
        public byte[] Adjust(byte[] value)
        {
            if (SqlDbType.Binary == SqlDbType || SqlDbType.Timestamp == SqlDbType)
            {
                // Don't pad null values
                if (value != null)
                {
                    // Pad fixed-length types
                    if (value.Length < MaxLength)
                    {
                        byte[] rgbNewValue = new byte[MaxLength];
                        Buffer.BlockCopy(value, 0, rgbNewValue, 0, value.Length);
                        Array.Clear(rgbNewValue, value.Length, (int)rgbNewValue.Length - value.Length);
                        return rgbNewValue;
                    }
                }
            }
            else if (SqlDbType.VarBinary != SqlDbType && SqlDbType.Image != SqlDbType)
            {
                ThrowInvalidType();
            }

            // Handle null values after type check
            if (value == null)
            {
                return null;
            }

            // trim all types
            if (value.Length > MaxLength && Max != MaxLength)
            {
                byte[] rgbNewValue = new byte[MaxLength];
                Buffer.BlockCopy(value, 0, rgbNewValue, 0, (int)MaxLength);
                value = rgbNewValue;
            }

            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue4/*' />
        public char Adjust(char value)
        {
            if (SqlDbType.Char == SqlDbType || SqlDbType.NChar == SqlDbType)
            {
                if (1 != MaxLength)
                {
                    ThrowInvalidType();
                }
            }
            else if ((1 > MaxLength) ||  // char must have max length of at least 1
                    (SqlDbType.VarChar != SqlDbType && SqlDbType.NVarChar != SqlDbType &&
                    SqlDbType.Text != SqlDbType && SqlDbType.NText != SqlDbType)
                    )
            {
                ThrowInvalidType();
            }
            return value;
        }

        /// <include file='../../../../../../../doc/snippets/Microsoft.Data.SqlClient.Server/SqlMetaData.xml' path='docs/members[@name="SqlMetaData"]/AdjustValue5/*' />
        public char[] Adjust(char[] value)
        {
            if (SqlDbType.Char == SqlDbType || SqlDbType.NChar == SqlDbType)
            {
                // Don't pad null values
                if (value != null)
                {
                    // Pad fixed-length types
                    long oldLength = value.Length;
                    if (oldLength < MaxLength)
                    {
                        char[] rgchNew = new char[(int)MaxLength];
                        Array.Copy(value, rgchNew, (int)oldLength);

                        // pad extra space
                        for (long i = oldLength; i < rgchNew.Length; i++)
                        {
                            rgchNew[i] = ' ';
                        }
                        return rgchNew;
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
            if (value == null)
            {
                return null;
            }

            // trim all types
            if (value.Length > MaxLength && Max != MaxLength)
            {
                char[] rgchNewValue = new char[MaxLength];
                Array.Copy(value, rgchNewValue, (int)MaxLength);
                value = rgchNewValue;
            }

            return value;
        }

        private static void ThrowInvalidType()
        {
            throw ADP.InvalidMetaDataValue();
        }

        private void VerifyDateTimeRange(DateTime value)
        {
            if (SqlDbType.SmallDateTime == SqlDbType && (s_smallDateTimeMax < value || s_smallDateTimeMin > value))
            {
                ThrowInvalidType();
            }
        }

        private void VerifyMoneyRange(SqlMoney value)
        {
            if (SqlDbType.SmallMoney == SqlDbType && ((s_smallMoneyMax < value).Value || (s_smallMoneyMin > value).Value))
            {
                ThrowInvalidType();
            }
        }

        private SqlDecimal InternalAdjustSqlDecimal(SqlDecimal value)
        {
            if (!value.IsNull && (value.Precision != Precision || value.Scale != Scale))
            {
                // Force truncation if target scale is smaller than actual scale.
                if (value.Scale != Scale)
                {
                    value = SqlDecimal.AdjustScale(value, Scale - value.Scale, false /* Don't round, truncate. */);
                }
                return SqlDecimal.ConvertToPrecScale(value, Precision, Scale);
            }

            return value;
        }

        private void VerifyTimeRange(TimeSpan value)
        {
            if (SqlDbType.Time == SqlDbType && (s_timeMin > value || value > s_timeMax))
            {
                ThrowInvalidType();
            }
        }

        private long InternalAdjustTimeTicks(long ticks)
        {
            return (ticks / s_unitTicksFromScale[Scale] * s_unitTicksFromScale[Scale]);
        }

        private static byte InferScaleFromTimeTicks(long ticks)
        {
            for (byte scale = 0; scale < MaxTimeScale; ++scale)
            {
                if ((ticks / s_unitTicksFromScale[scale] * s_unitTicksFromScale[scale]) == ticks)
                {
                    return scale;
                }
            }
            return MaxTimeScale;
        }

        private void SetDefaultsForType(SqlDbType dbType)
        {
            if (SqlDbType.BigInt <= dbType && SqlDbType.DateTimeOffset >= dbType)
            {
                SqlMetaData smdDflt = s_defaults[(int)dbType];
                _sqlDbType = dbType;
                _maxLength = smdDflt.MaxLength;
                _precision = smdDflt.Precision;
                _scale = smdDflt.Scale;
                _locale = smdDflt.LocaleId;
                _compareOptions = smdDflt.CompareOptions;
            }
        }
    }
}
