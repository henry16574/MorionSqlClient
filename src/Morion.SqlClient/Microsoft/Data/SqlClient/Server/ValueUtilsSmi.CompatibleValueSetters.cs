// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

#if NET
using SmiContext = System.Object;
#endif

namespace Microsoft.Data.SqlClient.Server
{
    internal static partial class ValueUtilsSmi
    {

        //  Implements SqlClient 2.0-compatible SetValue() semantics
        //      Assumes caller already validated type against the metadata, other than trimming lengths
        internal static void SetCompatibleValue(
            ITypedSettersV3 setters,
            int ordinal,
            SmiMetaData metaData,       // metadata for target setter column
            object value,
            ExtendedClrTypeCode typeCode,
            int offset
        )
        {
            // Ensure either an invalid type, or caller validated compatibility
            // SqlDbType.Variant and have special handling
            Debug.Assert(
                typeCode == ExtendedClrTypeCode.Invalid ||
                typeCode == ExtendedClrTypeCode.SByte ||
                typeCode == ExtendedClrTypeCode.UInt16 ||
                typeCode == ExtendedClrTypeCode.UInt32 ||
                typeCode == ExtendedClrTypeCode.UInt64 ||
                typeCode == ExtendedClrTypeCode.DBNull ||
                typeCode == ExtendedClrTypeCode.Empty ||
                CanAccessSetterDirectly(metaData, typeCode) ||
                value is DataFeed
            );

            switch (typeCode)
            {
                case ExtendedClrTypeCode.Invalid:
                    throw ADP.UnknownDataType(value.GetType());
                case ExtendedClrTypeCode.Boolean:
                    SetBoolean_Unchecked(setters, ordinal, (bool)value);
                    break;
                case ExtendedClrTypeCode.Byte:
                    SetByte_Unchecked(setters, ordinal, (byte)value);
                    break;
                case ExtendedClrTypeCode.Char:
                    {
                        char[] charsValue = new char[] { (char)value };
                        // recur with array type
                        SetCompatibleValue(setters, ordinal, metaData, charsValue, ExtendedClrTypeCode.CharArray, 0);
                        break;
                    }
#if NET
                case ExtendedClrTypeCode.DateOnly:
                    SetDate_Checked(setters, ordinal, metaData, ((DateOnly)value).ToDateTime(new TimeOnly(0, 0)));
                    break;
                case ExtendedClrTypeCode.TimeOnly:
                    SetTimeSpan_Checked(setters, ordinal, metaData, ((TimeOnly)value).ToTimeSpan());
                    break;
#endif
                case ExtendedClrTypeCode.DateTime:
                    SetDateTime_Checked(setters, ordinal, metaData, (DateTime)value);
                    break;
                case ExtendedClrTypeCode.DBNull:
                    SetDBNull_Unchecked(setters, ordinal);
                    break;
                case ExtendedClrTypeCode.Decimal:
                    SetDecimal_PossiblyMoney(setters, ordinal, metaData, (decimal)value);
                    break;
                case ExtendedClrTypeCode.Double:
                    SetDouble_Unchecked(setters, ordinal, (double)value);
                    break;
                case ExtendedClrTypeCode.Empty:
                    SetDBNull_Unchecked(setters, ordinal);
                    break;
                case ExtendedClrTypeCode.Int16:
                    SetInt16_Unchecked(setters, ordinal, (short)value);
                    break;
                case ExtendedClrTypeCode.Int32:
                    SetInt32_Unchecked(setters, ordinal, (int)value);
                    break;
                case ExtendedClrTypeCode.Int64:
                    SetInt64_Unchecked(setters, ordinal, (long)value);
                    break;
                case ExtendedClrTypeCode.SByte:
                    throw ADP.InvalidCast();
                case ExtendedClrTypeCode.Single:
                    SetSingle_Unchecked(setters, ordinal, (float)value);
                    break;
                case ExtendedClrTypeCode.String:
                    SetString_LengthChecked(setters, ordinal, metaData, (string)value, offset);
                    break;
                case ExtendedClrTypeCode.UInt16:
                    throw ADP.InvalidCast();
                case ExtendedClrTypeCode.UInt32:
                    throw ADP.InvalidCast();
                case ExtendedClrTypeCode.UInt64:
                    throw ADP.InvalidCast();
                case ExtendedClrTypeCode.Object:
                    SetUdt_LengthChecked(setters, ordinal, metaData, value);
                    break;
                case ExtendedClrTypeCode.ByteArray:
                    SetByteArray_LengthChecked(setters, ordinal, metaData, (byte[])value, offset);
                    break;
                case ExtendedClrTypeCode.CharArray:
                    SetCharArray_LengthChecked(setters, ordinal, metaData, (char[])value, offset);
                    break;
                case ExtendedClrTypeCode.Guid:
                    SetGuid_Unchecked(setters, ordinal, (Guid)value);
                    break;
                case ExtendedClrTypeCode.SqlBinary:
                    SetSqlBinary_LengthChecked(setters, ordinal, metaData, (SqlBinary)value, offset);
                    break;
                case ExtendedClrTypeCode.SqlBoolean:
                    SetSqlBoolean_Unchecked(setters, ordinal, (SqlBoolean)value);
                    break;
                case ExtendedClrTypeCode.SqlByte:
                    SetSqlByte_Unchecked(setters, ordinal, (SqlByte)value);
                    break;
                case ExtendedClrTypeCode.SqlDateTime:
                    SetSqlDateTime_Checked(setters, ordinal, metaData, (SqlDateTime)value);
                    break;
                case ExtendedClrTypeCode.SqlDouble:
                    SetSqlDouble_Unchecked(setters, ordinal, (SqlDouble)value);
                    break;
                case ExtendedClrTypeCode.SqlGuid:
                    SetSqlGuid_Unchecked(setters, ordinal, (SqlGuid)value);
                    break;
                case ExtendedClrTypeCode.SqlInt16:
                    SetSqlInt16_Unchecked(setters, ordinal, (SqlInt16)value);
                    break;
                case ExtendedClrTypeCode.SqlInt32:
                    SetSqlInt32_Unchecked(setters, ordinal, (SqlInt32)value);
                    break;
                case ExtendedClrTypeCode.SqlInt64:
                    SetSqlInt64_Unchecked(setters, ordinal, (SqlInt64)value);
                    break;
                case ExtendedClrTypeCode.SqlMoney:
                    SetSqlMoney_Checked(setters, ordinal, metaData, (SqlMoney)value);
                    break;
                case ExtendedClrTypeCode.SqlDecimal:
                    SetSqlDecimal_Unchecked(setters, ordinal, (SqlDecimal)value);
                    break;
                case ExtendedClrTypeCode.SqlSingle:
                    SetSqlSingle_Unchecked(setters, ordinal, (SqlSingle)value);
                    break;
                case ExtendedClrTypeCode.SqlString:
                    SetSqlString_LengthChecked(setters, ordinal, metaData, (SqlString)value, offset);
                    break;
                case ExtendedClrTypeCode.SqlChars:
                    SetSqlChars_LengthChecked(setters, ordinal, metaData, (SqlChars)value, offset);
                    break;
                case ExtendedClrTypeCode.SqlBytes:
                    SetSqlBytes_LengthChecked(setters, ordinal, metaData, (SqlBytes)value, offset);
                    break;
                case ExtendedClrTypeCode.SqlXml:
                    SetSqlXml_Unchecked(setters, ordinal, (SqlXml)value);
                    break;
                case ExtendedClrTypeCode.Stream:
                    SetStream_Unchecked(setters, ordinal, metaData, (StreamDataFeed)value);
                    break;
                case ExtendedClrTypeCode.TextReader:
                    SetTextReader_Unchecked(setters, ordinal, metaData, (TextDataFeed)value);
                    break;
                case ExtendedClrTypeCode.XmlReader:
                    SetXmlReader_Unchecked(setters, ordinal, ((XmlDataFeed)value)._source);
                    break;
                default:
                    Debug.Fail("Unvalidated extendedtypecode: " + typeCode);
                    break;
            }
        }

        // VSTFDevDiv#479681 - Preserve the Date or DateTime2 storage subtype when sending
        // DateTime values through sql_variant and table-valued parameters.
        internal static void SetCompatibleValueV200(
            SmiTypedGetterSetter setters,
            int ordinal,
            SmiMetaData metaData,
            object value,
            ExtendedClrTypeCode typeCode,
            int offset,
            ParameterPeekAheadValue peekAhead,
            SqlBuffer.StorageType storageType
        )
        {
            // Ensure caller validated compatibility for types handled directly in this method
            Debug.Assert(
                (
                    typeCode != ExtendedClrTypeCode.DbDataReader &&
                    typeCode != ExtendedClrTypeCode.IEnumerableOfSqlDataRecord
                ) ||
                CanAccessSetterDirectly(metaData, typeCode),
                "Un-validated type '" + typeCode + "' for metaData: " + metaData.SqlDbType
            );

            if (typeCode == ExtendedClrTypeCode.DateTime)
            {
                if (storageType == SqlBuffer.StorageType.DateTime2)
                {
                    SetDateTime2_Checked(setters, ordinal, metaData, (DateTime)value);
                }
                else if (storageType == SqlBuffer.StorageType.Date)
                {
                    SetDate_Checked(setters, ordinal, metaData, (DateTime)value);
                }
                else
                {
                    SetDateTime_Checked(setters, ordinal, metaData, (DateTime)value);
                }
            }
            else
            {
                SetCompatibleValueV200(setters, ordinal, metaData, value, typeCode, offset, peekAhead);
            }
        }

        //  Implements SqlClient 2.0-compatible SetValue() semantics with v200 SMI extensions.
        //      Assumes caller already validated basic type against the metadata, other than trimming lengths and
        //      checking individual field values (TVPs)
        internal static void SetCompatibleValueV200(
            SmiTypedGetterSetter setters,
            int ordinal,
            SmiMetaData metaData,
            object value,
            ExtendedClrTypeCode typeCode,
            int offset,
            ParameterPeekAheadValue peekAhead
        )
        {
            // Ensure caller validated compatibility for types handled directly in this method
            Debug.Assert(
                (
                    typeCode != ExtendedClrTypeCode.DbDataReader &&
                    typeCode != ExtendedClrTypeCode.IEnumerableOfSqlDataRecord
                ) ||
                CanAccessSetterDirectly(metaData, typeCode),
                "Un-validated type '" + typeCode + "' for metaData: " + metaData.SqlDbType
            );

            switch (typeCode)
            {
                case ExtendedClrTypeCode.DbDataReader:
                    SetDbDataReader_Unchecked(setters, ordinal, metaData, (DbDataReader)value);
                    break;
                case ExtendedClrTypeCode.IEnumerableOfSqlDataRecord:
                    SetIEnumerableOfSqlDataRecord_Unchecked(setters, ordinal, metaData, (IEnumerable<SqlDataRecord>)value, peekAhead);
                    break;
                case ExtendedClrTypeCode.TimeSpan:
                    SetTimeSpan_Checked(setters, ordinal, metaData, (TimeSpan)value);
                    break;
                case ExtendedClrTypeCode.DateTimeOffset:
                    SetDateTimeOffset_Unchecked(setters, ordinal, (DateTimeOffset)value);
                    break;
                default:
                    SetCompatibleValue(setters, ordinal, metaData, value, typeCode, offset);
                    break;
            }
        }

        // Copy multiple fields from reader to SmiTypedGetterSetter
        //  Supports V200 code path, without damaging backward compat for V100 code.
        //  Main differences are supporting DbDataReader, and for binary, character, decimal and Udt types.
        //  Assumes caller enforces that reader and setter metadata are compatible
        internal static void FillCompatibleSettersFromReader(SmiTypedGetterSetter setters, IList<SmiExtendedMetaData> metaData, DbDataReader reader)
        {
            for (int i = 0; i < metaData.Count; i++)
            {
                if (reader.IsDBNull(i))
                {
                    ValueUtilsSmi.SetDBNull_Unchecked(setters, i);
                }
                else
                {
                    switch (metaData[i].SqlDbType)
                    {
                        case SqlDbType.BigInt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Int64));
                            SetInt64_Unchecked(setters, i, reader.GetInt64(i));
                            break;
                        case SqlDbType.Binary:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.ByteArray));
                            SetBytes_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.Bit:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Boolean));
                            SetBoolean_Unchecked(setters, i, reader.GetBoolean(i));
                            break;
                        case SqlDbType.Char:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.CharArray));
                            SetCharsOrString_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.DateTime:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTime));
                            SetDateTime_Checked(setters, i, metaData[i], reader.GetDateTime(i));
                            break;
                        case SqlDbType.Decimal:
                            { // block to scope sqlReader local to avoid conflicts
                                Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlDecimal));
                                // Support full fidelity for SqlDataReader
                                if (reader is SqlDataReader sqlReader)
                                {
                                    SetSqlDecimal_Unchecked(setters, i, sqlReader.GetSqlDecimal(i));
                                }
                                else
                                {
                                    SetSqlDecimal_Unchecked(setters, i, new SqlDecimal(reader.GetDecimal(i)));
                                }
                            }
                            break;
                        case SqlDbType.Float:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Double));
                            SetDouble_Unchecked(setters, i, reader.GetDouble(i));
                            break;
                        case SqlDbType.Image:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.ByteArray));
                            SetBytes_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.Int:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Int32));
                            SetInt32_Unchecked(setters, i, reader.GetInt32(i));
                            break;
                        case SqlDbType.Money:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlMoney));
                            SetSqlMoney_Checked(setters, i, metaData[i], new SqlMoney(reader.GetDecimal(i)));
                            break;
                        case SqlDbType.NChar:
                        case SqlDbType.NText:
                        case SqlDbType.NVarChar:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.CharArray));
                            SetCharsOrString_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.Real:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Single));
                            SetSingle_Unchecked(setters, i, reader.GetFloat(i));
                            break;
                        case SqlDbType.UniqueIdentifier:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Guid));
                            SetGuid_Unchecked(setters, i, reader.GetGuid(i));
                            break;
                        case SqlDbType.SmallDateTime:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTime));
                            SetDateTime_Checked(setters, i, metaData[i], reader.GetDateTime(i));
                            break;
                        case SqlDbType.SmallInt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Int16));
                            SetInt16_Unchecked(setters, i, reader.GetInt16(i));
                            break;
                        case SqlDbType.SmallMoney:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlMoney));
                            SetSqlMoney_Checked(setters, i, metaData[i], new SqlMoney(reader.GetDecimal(i)));
                            break;
                        case SqlDbType.Text:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.CharArray));
                            SetCharsOrString_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.Timestamp:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.ByteArray));
                            SetBytes_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.TinyInt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Byte));
                            SetByte_Unchecked(setters, i, reader.GetByte(i));
                            break;
                        case SqlDbType.VarBinary:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.ByteArray));
                            SetBytes_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.VarChar:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.String));
                            SetCharsOrString_FromReader(setters, i, metaData[i], reader, 0);
                            break;
                        case SqlDbType.Xml:
                            {
                                Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlXml));
                                if (reader is SqlDataReader sqlReader)
                                {
                                    SetSqlXml_Unchecked(setters, i, sqlReader.GetSqlXml(i));
                                }
                                else
                                {
                                    SetBytes_FromReader(setters, i, metaData[i], reader, 0);
                                }
                            }
                            break;
                        case SqlDbType.Variant:
                            {  // block to scope sqlReader local and avoid conflicts
                                // Support better options for SqlDataReader
                                SqlBuffer.StorageType storageType = SqlBuffer.StorageType.Empty;
                                object o;
                                if (reader is SqlDataReader sqlReader)
                                {
                                    o = sqlReader.GetSqlValue(i);
                                    storageType = sqlReader.GetVariantInternalStorageType(i);
                                }
                                else
                                {
                                    o = reader.GetValue(i);
                                }
                                ExtendedClrTypeCode typeCode = MetaDataUtilsSmi.DetermineExtendedTypeCodeForUseWithSqlDbType(
                                    metaData[i].SqlDbType,
                                    metaData[i].IsMultiValued,
                                    value: o,
                                    udtType: null);
                                if ((storageType == SqlBuffer.StorageType.DateTime2) || (storageType == SqlBuffer.StorageType.Date))
                                {
                                    SetCompatibleValueV200(setters, i, metaData[i], o, typeCode, 0, null, storageType);
                                }
                                else
                                {
                                    SetCompatibleValueV200(setters, i, metaData[i], o, typeCode, 0, null);
                                }
                            }
                            break;

                        case SqlDbType.Udt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.ByteArray));
                            // Skip serialization for Udt types.
                            SetBytes_FromReader(setters, i, metaData[i], reader, 0);
                            break;

                        // SqlDbType.Structured should have been caught before this point for TVPs.  SUDTs will still need to implement.

                        case SqlDbType.Date:
                        case SqlDbType.DateTime2:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTime));
                            SetDateTime_Checked(setters, i, metaData[i], reader.GetDateTime(i));
                            break;
                        case SqlDbType.Time:
                            {
                                Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.TimeSpan));
                                TimeSpan ts;
                                if (reader is SqlDataReader sqlReader)
                                {
                                    ts = sqlReader.GetTimeSpan(i);
                                }
                                else if (reader is Morion.SqlClient.ISqlTypedRowSource typedRowSource)
                                {
                                    ts = typedRowSource.GetTimeSpanDirect(i);
                                }
                                else
                                {
                                    object rawTime = reader.GetValue(i);
                                    ts = rawTime is TimeOnly timeOnly ? timeOnly.ToTimeSpan() : (TimeSpan)rawTime;
                                }
                                SetTimeSpan_Checked(setters, i, metaData[i], ts);
                            }
                            break;
                        case SqlDbType.DateTimeOffset:
                            {
                                Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTimeOffset));
                                DateTimeOffset dto;
                                if (reader is SqlDataReader sqlReader)
                                {
                                    dto = sqlReader.GetDateTimeOffset(i);
                                }
                                else
                                {
                                    dto = (DateTimeOffset)reader.GetValue(i);
                                }
                                SetDateTimeOffset_Unchecked(setters, i, dto);
                            }
                            break;

                        default:
                            // In order for us to get here we would have to have an
                            // invalid instance of SqlDbType, or one would have to add
                            // new member to SqlDbType without adding a case in this
                            // switch, hence the assert.
                            Debug.Fail("unsupported DbType:" + metaData[i].SqlDbType.ToString());
                            throw ADP.NotSupported();
                    }
                }
            }
        }

        internal static void FillCompatibleSettersFromRecord(SmiTypedGetterSetter setters, IList<SmiExtendedMetaData> metaData, SqlDataRecord record, SmiDefaultFieldsProperty useDefaultValues)
        {
            int count = metaData.Count;
            for (int i = 0; i < count; ++i)
            {
                if (useDefaultValues != null && useDefaultValues[i])
                {
                    continue;
                }
                if (record.IsDBNull(i))
                {
                    ValueUtilsSmi.SetDBNull_Unchecked(setters, i);
                }
                else
                {
                    switch (metaData[i].SqlDbType)
                    {
                        case SqlDbType.BigInt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Int64));
                            SetInt64_Unchecked(setters, i, record.GetInt64(i));
                            break;
                        case SqlDbType.Binary:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlBytes));
                            SetBytes_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.Bit:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Boolean));
                            SetBoolean_Unchecked(setters, i, record.GetBoolean(i));
                            break;
                        case SqlDbType.Char:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlChars));
                            SetChars_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.DateTime:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTime));
                            SetDateTime_Checked(setters, i, metaData[i], record.GetDateTime(i));
                            break;
                        case SqlDbType.Decimal:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlDecimal));
                            SetSqlDecimal_Unchecked(setters, i, record.GetSqlDecimal(i));
                            break;
                        case SqlDbType.Float:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Double));
                            SetDouble_Unchecked(setters, i, record.GetDouble(i));
                            break;
                        case SqlDbType.Image:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlBytes));
                            SetBytes_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.Int:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Int32));
                            SetInt32_Unchecked(setters, i, record.GetInt32(i));
                            break;
                        case SqlDbType.Money:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlMoney));
                            SetSqlMoney_Unchecked(setters, i, metaData[i], record.GetSqlMoney(i));
                            break;
                        case SqlDbType.NChar:
                        case SqlDbType.NText:
                        case SqlDbType.NVarChar:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlChars));
                            SetChars_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.Real:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Single));
                            SetSingle_Unchecked(setters, i, record.GetFloat(i));
                            break;
                        case SqlDbType.UniqueIdentifier:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Guid));
                            SetGuid_Unchecked(setters, i, record.GetGuid(i));
                            break;
                        case SqlDbType.SmallDateTime:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTime));
                            SetDateTime_Checked(setters, i, metaData[i], record.GetDateTime(i));
                            break;
                        case SqlDbType.SmallInt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Int16));
                            SetInt16_Unchecked(setters, i, record.GetInt16(i));
                            break;
                        case SqlDbType.SmallMoney:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlMoney));
                            SetSqlMoney_Checked(setters, i, metaData[i], record.GetSqlMoney(i));
                            break;
                        case SqlDbType.Text:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlChars));
                            SetChars_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.Timestamp:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlBytes));
                            SetBytes_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.TinyInt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.Byte));
                            SetByte_Unchecked(setters, i, record.GetByte(i));
                            break;
                        case SqlDbType.VarBinary:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlBytes));
                            SetBytes_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.VarChar:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.String));
                            SetChars_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.Xml:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlXml));
                            SetSqlXml_Unchecked(setters, i, record.GetSqlXml(i));    // perf improvement?
                            break;
                        case SqlDbType.Variant:
                            SmiMetaData variantMetadata = record.GetVariantInternalMetaData(i);
                            SqlBuffer.StorageType storageType;
                            object o;

                            // We cannot transport a DateOnly instance using the GetSqlValue method. This is because
                            // GetSqlValue will return a SqlDateTime, which has a much tighter range of expected
                            // values (so trying to send DateOnly.MinValue will overflow.) Instead, use GetValue (which
                            // will return a DateTime, with identical ranges of expected values.)
                            if (variantMetadata.SqlDbType is SqlDbType.Date)
                            {
                                storageType = SqlBuffer.StorageType.Date;
                                o = record.GetValue(i);
                            }
                            else
                            {
                                storageType = SqlBuffer.StorageType.Empty;
                                o = record.GetSqlValue(i);
                            }

                            ExtendedClrTypeCode typeCode = MetaDataUtilsSmi.DetermineExtendedTypeCode(o);

                            if (storageType is not SqlBuffer.StorageType.Empty)
                            {
                                SetCompatibleValueV200(setters, i, metaData[i], o, typeCode, 0, null /* no peekahead */, storageType);
                            }
                            else
                            {
                                SetCompatibleValueV200(setters, i, metaData[i], o, typeCode, 0, null /* no peekahead */);
                            }
                            break;
                        case SqlDbType.Udt:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.SqlBytes));
                            SetBytes_FromRecord(setters, i, metaData[i], record, 0);
                            break;
                        case SqlDbType.Date:
                        case SqlDbType.DateTime2:
                            Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTime));
                            SetDateTime_Checked(setters, i, metaData[i], record.GetDateTime(i));
                            break;
                        case SqlDbType.Time:
                            {
                                Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.TimeSpan));
                                TimeSpan ts;
                                if (record is SqlDataRecord sqlRecord)
                                {
                                    ts = sqlRecord.GetTimeSpan(i);
                                }
                                else
                                {
                                    ts = (TimeSpan)record.GetValue(i);
                                }
                                SetTimeSpan_Checked(setters, i, metaData[i], ts);
                            }
                            break;
                        case SqlDbType.DateTimeOffset:
                            {
                                Debug.Assert(CanAccessSetterDirectly(metaData[i], ExtendedClrTypeCode.DateTimeOffset));
                                DateTimeOffset dto;
                                if (record is SqlDataRecord sqlRecord)
                                {
                                    dto = sqlRecord.GetDateTimeOffset(i);
                                }
                                else
                                {
                                    dto = (DateTimeOffset)record.GetValue(i);
                                }
                                SetDateTimeOffset_Unchecked(setters, i, dto);
                            }
                            break;

                        default:
                            Debug.Fail("unsupported DbType:" + metaData[i].SqlDbType.ToString());
                            throw ADP.NotSupported();
                    }
                }
            }
        }

        //
        //  Common utility code to get lengths correct for trimming
        //
        private static object GetUdt_LengthChecked(ITypedGettersV3 getters, int ordinal, SmiMetaData metaData)
        {
            object result;
            if (IsDBNull_Unchecked(getters, ordinal))
            {
                Type type = metaData.Type;
                Debug.Assert(type != null, "Unexpected null of udtType on GetUdt_LengthChecked!");
                result = SqlUdtRegistry.GetRequired(type).GetNull();
                Debug.Assert(result != null);
            }
            else
            {
                // Note: do not need to copy getter stream, since it will not be used beyond
                //  deserialization (valid lifetime of getters is limited).
                Stream stream = new SmiGettersStream(getters, ordinal, metaData);
                result = SerializationHelperSql9.Deserialize(stream, metaData.Type);
            }
            return result;
        }

        private static decimal GetDecimal_PossiblyMoney(ITypedGettersV3 getters, int ordinal, SmiMetaData metaData)
        {
            if (metaData.SqlDbType == SqlDbType.Decimal)
            {
                return GetSqlDecimal_Unchecked(getters, ordinal).Value;
            }
            else
            {
                Debug.Assert(metaData.SqlDbType == SqlDbType.Money || metaData.SqlDbType == SqlDbType.SmallMoney, "Unexpected sqldbtype=" + metaData.SqlDbType);
                return GetSqlMoney_Unchecked(getters, ordinal).Value;
            }
        }

        private static void SetDecimal_PossiblyMoney(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, decimal value)
        {
            if (metaData.SqlDbType == SqlDbType.Decimal || metaData.SqlDbType == SqlDbType.Variant)
            {
                SetDecimal_Unchecked(setters, ordinal, value);
            }
            else
            {
                Debug.Assert(metaData.SqlDbType == SqlDbType.Money || metaData.SqlDbType == SqlDbType.SmallMoney, "Unexpected sqldbtype=" + metaData.SqlDbType);
                SetSqlMoney_Checked(setters, ordinal, metaData, new SqlMoney(value));
            }
        }

        // Hard coding smalldatetime limits...
        private static readonly DateTime s_smallDateTimeMax = new DateTime(2079, 06, 06, 23, 59, 29, 998);
        private static readonly DateTime s_smallDateTimeMin = new DateTime(1899, 12, 31, 23, 59, 29, 999);
        private static void VerifyDateTimeRange(SqlDbType dbType, DateTime value)
        {
            if (dbType == SqlDbType.SmallDateTime && (s_smallDateTimeMax < value || s_smallDateTimeMin > value))
            {
                throw ADP.InvalidMetaDataValue();
            }
        }

        private static readonly TimeSpan s_timeSpanMin = TimeSpan.Zero;
        private static readonly TimeSpan s_timeSpanMax = new TimeSpan(TimeSpan.TicksPerDay - 1);
        private static void VerifyTimeRange(SqlDbType dbType, TimeSpan value)
        {
            if (dbType == SqlDbType.Time && (s_timeSpanMin > value || value > s_timeSpanMax))
            {
                throw ADP.InvalidMetaDataValue();
            }
        }

        private static void SetDateTime_Checked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, DateTime value)
        {
            VerifyDateTimeRange(metaData.SqlDbType, value);
            SetDateTime_Unchecked(setters, ordinal, (metaData.SqlDbType == SqlDbType.Date) ? value.Date : value);
        }

        private static void SetTimeSpan_Checked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, TimeSpan value)
        {
            VerifyTimeRange(metaData.SqlDbType, value);
            SetTimeSpan_Unchecked(setters, ordinal, value);
        }

        private static void SetSqlDateTime_Checked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, SqlDateTime value)
        {
            if (!value.IsNull)
            {
                VerifyDateTimeRange(metaData.SqlDbType, value.Value);
            }
            SetSqlDateTime_Unchecked(setters, ordinal, value);
        }

        private static void SetDateTime2_Checked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, DateTime value)
        {
            VerifyDateTimeRange(metaData.SqlDbType, value);
            SetDateTime2_Unchecked(setters, ordinal, metaData, value);
        }

        private static void SetDate_Checked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, DateTime value)
        {
            VerifyDateTimeRange(metaData.SqlDbType, value);
            SetDate_Unchecked(setters, ordinal, metaData, value);
        }

        private static void SetSqlMoney_Checked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, SqlMoney value)
        {
            if (!value.IsNull && metaData.SqlDbType == SqlDbType.SmallMoney)
            {
                decimal decimalValue = value.Value;
                if (decimalValue < TdsEnums.SQL_SMALL_MONEY_MIN  || decimalValue > TdsEnums.SQL_SMALL_MONEY_MAX)
                {
                    throw SQL.MoneyOverflow(decimalValue.ToString(CultureInfo.InvariantCulture));
                }
            }
            SetSqlMoney_Unchecked(setters, ordinal, metaData, value);
        }

        private static void SetByteArray_LengthChecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, byte[] buffer, int offset)
        {
            int length = CheckXetParameters(metaData.SqlDbType, metaData.MaxLength, actualLength: NoLengthLimit, fieldOffset: 0, bufferLength: buffer.Length, bufferOffset: offset, length: buffer.Length - offset);
            Debug.Assert(length >= 0, "buffer.Length was invalid!");
            SetByteArray_Unchecked(setters, ordinal, buffer, offset, length);
        }

        private static void SetCharArray_LengthChecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, char[] buffer, int offset)
        {
            int length = CheckXetParameters(metaData.SqlDbType, metaData.MaxLength, actualLength: NoLengthLimit, fieldOffset: 0, bufferLength: buffer.Length, bufferOffset: offset, length: buffer.Length - offset);
            Debug.Assert(length >= 0, "buffer.Length was invalid!");
            SetCharArray_Unchecked(setters, ordinal, buffer, offset, length);
        }

        private static void SetSqlBinary_LengthChecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, SqlBinary value, int offset)
        {
            int length = 0;
            if (!value.IsNull)
            {
                length = CheckXetParameters(metaData.SqlDbType, metaData.MaxLength, actualLength: NoLengthLimit, fieldOffset: 0, bufferLength: value.Length, bufferOffset: offset, length: value.Length - offset);
                Debug.Assert(length >= 0, "value.Length was invalid!");
            }
            SetSqlBinary_Unchecked(setters, ordinal, value, offset, length);
        }
    }
}
