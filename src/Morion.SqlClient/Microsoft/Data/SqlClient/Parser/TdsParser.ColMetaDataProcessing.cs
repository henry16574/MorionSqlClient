// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Interop.Common.Sni;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;


namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {

        private TdsOperationStatus TryCommonProcessMetaData(TdsParserStateObject stateObj, TdsColumnMetadata col)
        {
            byte byteLen;
            uint userType;

            // Read the four-byte user type identifier.
            TdsOperationStatus result = stateObj.TryReadUInt32(out userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // read flags and set appropriate flags in structure
            byte flags;
            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            col.Updatability = (byte)((flags & TdsEnums.Updatability) >> 2);
            col.IsNullable = (TdsEnums.Nullable == (flags & TdsEnums.Nullable));
            col.IsIdentity = (TdsEnums.Identity == (flags & TdsEnums.Identity));

            // read second byte of column metadata flags
            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            col.IsColumnSet = (TdsEnums.IsColumnSet == (flags & TdsEnums.IsColumnSet));

            // Read TypeInfo
            result = TryProcessTypeInfo(stateObj, col, userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read tablename if present
            if (col.MetaType.IsLong && !col.MetaType.IsPlp)
            {
                int unusedLen = 0xFFFF;      //We ignore this value
                result = TryProcessOneTable(stateObj, ref unusedLen, out col.tableName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // Read the column name
            result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadString(byteLen, out col.column);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // We get too many DONE COUNTs from the server, causing too many StatementCompleted event firings.
            // We only need to fire this event when we actually have a meta data stream with 0 or more rows.
            stateObj.HasReceivedColumnMetadata = true;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessUDTMetaData(TdsTypeInfo metaData, TdsParserStateObject stateObj)
        {
            ushort shortLength;
            byte byteLength;

            // max byte size
            TdsOperationStatus result = stateObj.TryReadUInt16(out shortLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            metaData.length = shortLength;

            // database name
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (metaData.UdtTypeInfo is null)
            {
                metaData.UdtTypeInfo = new TdsUdtTypeInfo();
            }
            if (byteLength != 0)
            {
                result = stateObj.TryReadString(byteLength, out metaData.UdtTypeInfo.DatabaseName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // schema name
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (byteLength != 0)
            {
                result = stateObj.TryReadString(byteLength, out metaData.UdtTypeInfo.SchemaName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // type name
            result = stateObj.TryReadByte(out byteLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (byteLength != 0)
            {
                result = stateObj.TryReadString(byteLength, out metaData.UdtTypeInfo.TypeName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            result = stateObj.TryReadUInt16(out shortLength);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (shortLength != 0)
            {
                result = stateObj.TryReadString(shortLength, out metaData.UdtTypeInfo.AssemblyQualifiedName);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            return TdsOperationStatus.Done;
        }

        private void WriteUDTMetaData(object value, string database, string schema, string type,
            TdsParserStateObject stateObj)
        {
            // database
            if (string.IsNullOrEmpty(database))
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte((byte)database.Length);
                WriteString(database, stateObj);
            }

            // schema
            if (string.IsNullOrEmpty(schema))
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte((byte)schema.Length);
                WriteString(schema, stateObj);
            }

            // type
            if (string.IsNullOrEmpty(type))
            {
                stateObj.WriteByte(0);
            }
            else
            {
                stateObj.WriteByte((byte)type.Length);
                WriteString(type, stateObj);
            }
        }

        internal TdsOperationStatus TryProcessTableName(int length, TdsParserStateObject stateObj, out TdsTableName[] multiPartTableNames)
        {
            int tablesAdded = 0;

            TdsTableName[] tables = new TdsTableName[1];
            TdsTableName mpt;
            while (length > 0)
            {
                // UNDONE: BUG(?) SQL 8.003 returns two tables sometimes
                // (select orderid from orders where orderid < ?)
                // need to investigate
                TdsOperationStatus result = TryProcessOneTable(stateObj, ref length, out mpt);
                if (result != TdsOperationStatus.Done)
                {
                    multiPartTableNames = null;
                    return result;
                }
                if (tablesAdded == 0)
                {
                    tables[tablesAdded] = mpt;
                }
                else
                {
                    TdsTableName[] newTables = new TdsTableName[tables.Length + 1];
                    Array.Copy(tables, 0, newTables, 0, tables.Length);
                    newTables[tables.Length] = mpt;
                    tables = newTables;
                }

                tablesAdded++;
            }

            multiPartTableNames = tables;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessOneTable(TdsParserStateObject stateObj, ref int length, out TdsTableName tdsTableName)
        {
            ushort tableLen;
            TdsTableName mpt;
            string value;

            tdsTableName = default(TdsTableName);

            mpt = new TdsTableName();
            byte nParts;

            // Find out how many parts in the TDS stream
            TdsOperationStatus result = stateObj.TryReadByte(out nParts);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            length--;
            if (nParts == 4)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.ServerName = value;
                nParts--;
                length -= (tableLen * 2); // wide bytes
            }
            if (nParts == 3)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.CatalogName = value;
                length -= (tableLen * 2); // wide bytes
                nParts--;
            }
            if (nParts == 2)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.SchemaName = value;
                length -= (tableLen * 2); // wide bytes
                nParts--;
            }
            if (nParts == 1)
            {
                result = stateObj.TryReadUInt16(out tableLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                length -= 2;
                result = stateObj.TryReadString(tableLen, out value);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                mpt.TableName = value;
                length -= (tableLen * 2); // wide bytes
                nParts--;
            }
            Debug.Assert(nParts == 0, "ProcessTableName:Unidentified parts in the table name token stream!");

            tdsTableName = mpt;
            return TdsOperationStatus.Done;
        }

        // augments current metadata with table and key information
        private TdsOperationStatus TryProcessColInfo(TdsColumnMetadataToken columns, SqlDataReader reader, TdsParserStateObject stateObj, out TdsColumnMetadataToken metaData)
        {
            Debug.Assert(columns != null && columns.Length > 0, "no metadata available!");

            if (columns.IsCachedImmutable)
            {
                columns = columns.Clone();
                columns.ResetVisibleColumns();
            }

            metaData = null;

            for (int i = 0; i < columns.Length; i++)
            {
                TdsColumnMetadata col = columns[i];

                TdsOperationStatus result = stateObj.TryReadByte(out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                result = stateObj.TryReadByte(out col.tableNum);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // interpret status
                byte status;
                result = stateObj.TryReadByte(out status);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                col.IsDifferentName = (TdsEnums.SQLDifferentName == (status & TdsEnums.SQLDifferentName));
                col.IsExpression = (TdsEnums.SQLExpression == (status & TdsEnums.SQLExpression));
                col.IsKey = (TdsEnums.SQLKey == (status & TdsEnums.SQLKey));
                col.IsHidden = (TdsEnums.SQLHidden == (status & TdsEnums.SQLHidden));

                // read off the base table name if it is different than the select list column name
                if (col.IsDifferentName)
                {
                    byte len;
                    result = stateObj.TryReadByte(out len);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TryReadString(len, out col.baseColumn);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                // Fixup column name - only if result of a table - that is if it was not the result of
                // an expression.
                if ((reader.TableNames != null) && (col.tableNum > 0))
                {
                    if (col.tableNum > reader.TableNames.Length)
                    {
                        throw SQL.ParsingErrorValue(ParsingErrorState.CorruptedTdsStream, col.tableNum);
                    }
                    col.tableName = reader.TableNames[col.tableNum - 1];
                }

                // MDAC 60109: expressions are readonly
                if (col.IsExpression)
                {
                    col.Updatability = 0;
                }
            }

            // set the metadata so that the stream knows some metadata info has changed
            metaData = columns;
            return TdsOperationStatus.Done;
        }

        // takes care of any per data header information:
        // for long columns, reads off textptrs, reads length, check nullability
        // for other columns, reads length, checks nullability
        // returns length and nullability
        internal TdsOperationStatus TryProcessColumnHeader(TdsTypeInfo col, TdsParserStateObject stateObj, int columnOrdinal, out bool isNull, out ulong length)
        {
            // query NBC row information first
            if (stateObj.IsNullCompressionBitSet(columnOrdinal))
            {
                isNull = true;
                // column information is not present in TDS if null compression bit is set, return now
                length = 0;
                return TdsOperationStatus.Done;
            }

            return TryProcessColumnHeaderNoNBC(col, stateObj, out isNull, out length);
        }

        private TdsOperationStatus TryProcessColumnHeaderNoNBC(TdsTypeInfo col, TdsParserStateObject stateObj, out bool isNull, out ulong length)
        {
            if (col.MetaType.IsLong && !col.MetaType.IsPlp)
            {
                if (stateObj.IsSnapshotContinuing())
                {
                    length = (ulong)stateObj.GetSnapshotStorageLength<byte>();
                    isNull = length == 0;
                    return TdsOperationStatus.Done;
                }
                //
                // we don't care about TextPtrs, simply go after the data after it
                //
                byte textPtrLen;
                TdsOperationStatus result = stateObj.TryReadByte(out textPtrLen);
                if (result != TdsOperationStatus.Done)
                {
                    isNull = false;
                    length = 0;
                    return result;
                }

                if (0 != textPtrLen)
                {
                    // read past text pointer
                    result = stateObj.TrySkipBytes(textPtrLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        isNull = false;
                        length = 0;
                        return result;
                    }

                    // read past timestamp
                    result = stateObj.TrySkipBytes(TdsEnums.TEXT_TIME_STAMP_LEN);
                    if (result != TdsOperationStatus.Done)
                    {
                        isNull = false;
                        length = 0;
                        return result;
                    }

                    isNull = false;
                    return TryGetDataLength(col, stateObj, out length);
                }
                else
                {
                    isNull = true;
                    length = 0;
                    return TdsOperationStatus.Done;
                }
            }
            else
            {
                // non-blob columns
                ulong longlen;
                TdsOperationStatus result = TryGetDataLength(col, stateObj, out longlen);
                if (result != TdsOperationStatus.Done)
                {
                    isNull = false;
                    length = 0;
                    return result;
                }

                isNull = IsNull(col.MetaType, longlen);
                length = (isNull ? 0 : longlen);
                return TdsOperationStatus.Done;
            }
        }

        // assumes that the current position is at the start of an altrow!
        internal TdsOperationStatus TryGetAltRowId(TdsParserStateObject stateObj, out int id)
        {
            // skip over ALTROW token
            byte token;
            TdsOperationStatus result = stateObj.TryReadByte(out token);
            if (result != TdsOperationStatus.Done)
            {
                id = 0;
                return result;
            }

            Debug.Assert((token == TdsEnums.SQLALTROW), "");

            // Start a fresh row - disable NBC since Alt Rows are never compressed
            result = stateObj.TryStartNewRow(isNullCompressed: false);
            if (result != TdsOperationStatus.Done)
            {
                id = 0;
                return result;
            }

            ushort shortId;
            result = stateObj.TryReadUInt16(out shortId);
            if (result != TdsOperationStatus.Done)
            {
                id = 0;
                return result;
            }

            id = shortId;
            return TdsOperationStatus.Done;
        }

        // Used internally by BulkCopy only
        private TdsOperationStatus TryProcessRow(TdsColumnMetadataToken columns, object[] buffer, int[] map, TdsParserStateObject stateObj)
        {
            SqlBuffer data = new SqlBuffer();

            for (int i = 0; i < columns.Length; i++)
            {
                TdsColumnMetadata md = columns[i];
                Debug.Assert(md != null, "_SqlMetaData should not be null for column " + i.ToString(CultureInfo.InvariantCulture));

                bool isNull;
                ulong len;

                TdsOperationStatus result = TryProcessColumnHeader(md, stateObj, i, out isNull, out len);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (isNull)
                {
                    GetNullSqlValue(data, md);
                    buffer[map[i]] = data.SqlValue;
                }
                else
                {
                    // We only read up to 2Gb. Throw if data is larger. Very large data
                    // should be read in chunks in sequential read mode
                    // For Plp columns, we may have gotten only the length of the first chunk
                    result = TryReadSqlValue(data, md, md.MetaType.IsPlp ? (int.MaxValue) : (int)len, stateObj,
                        md.column);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    buffer[map[i]] = data.SqlValue;
                    if (stateObj._longlen != 0)
                    {
                        throw new SqlTruncateException(StringsHelper.GetString(Strings.SqlMisc_TruncationMaxDataMessage));
                    }
                }
                data.Clear();
            }

            return TdsOperationStatus.Done;
        }

        internal static object GetNullSqlValue(SqlBuffer nullVal, TdsTypeInfo md)
        {
            SqlDbType type = md.DbType;

            switch (type)
            {
                case SqlDbType.Real:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Single);
                    break;

                case SqlDbType.Float:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Double);
                    break;

                case SqlDbType.Udt:
                case SqlDbType.Binary:
                case SqlDbType.VarBinary:
                case SqlDbType.Image:
                    nullVal.SqlBinary = SqlBinary.Null;
                    break;

                case SqlDbType.UniqueIdentifier:
                    nullVal.SqlGuid = SqlGuid.Null;
                    break;

                case SqlDbType.Bit:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Boolean);
                    break;

                case SqlDbType.TinyInt:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Byte);
                    break;

                case SqlDbType.SmallInt:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Int16);
                    break;

                case SqlDbType.Int:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Int32);
                    break;

                case SqlDbType.BigInt:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Int64);
                    break;

                case SqlDbType.Char:
                case SqlDbType.VarChar:
                case SqlDbType.NChar:
                case SqlDbType.NVarChar:
                case SqlDbType.Text:
                case SqlDbType.NText:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.String);
                    break;

                case SqlDbType.Decimal:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Decimal);
                    break;

                case SqlDbType.DateTime:
                case SqlDbType.SmallDateTime:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.DateTime);
                    break;

                case SqlDbType.Money:
                case SqlDbType.SmallMoney:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Money);
                    break;

                case SqlDbType.Variant:
                    // DBNull.Value will have to work here
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Empty);
                    break;

                case SqlDbType.Xml:
                    nullVal.SqlCachedBuffer = SqlCachedBuffer.Null;
                    break;

                case SqlDbType.Date:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Date);
                    break;

                case SqlDbType.Time:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Time);
                    break;

                case SqlDbType.DateTime2:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.DateTime2);
                    break;

                case SqlDbType.DateTimeOffset:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.DateTimeOffset);
                    break;

                case SqlDbType.Timestamp:
                    if (!LocalAppContextSwitches.LegacyRowVersionNullBehavior)
                    {
                        nullVal.SetToNullOfType(SqlBuffer.StorageType.SqlBinary);
                    }
                    break;

                case SqlDbTypeExtensions.Json:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Json);
                    break;

                case SqlDbTypeExtensions.Vector:
                    nullVal.SetToNullOfType(SqlBuffer.StorageType.Vector);
                    nullVal.SetVectorInfo(MetaType.GetVectorElementCount(md.length, md.scale), md.scale, true);
                    break;

                default:
                    Debug.Fail("unknown null sqlType!" + md.DbType.ToString());
                    break;
            }

            return nullVal;
        }

        internal TdsOperationStatus TrySkipRow(TdsColumnMetadataToken columns, TdsParserStateObject stateObj)
        {
            return TrySkipRow(columns, 0, stateObj);
        }

        internal TdsOperationStatus TrySkipRow(TdsColumnMetadataToken columns, int startCol, TdsParserStateObject stateObj)
        {
            for (int i = startCol; i < columns.Length; i++)
            {
                TdsColumnMetadata md = columns[i];

                TdsOperationStatus result = TrySkipValue(md, i, stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }
            return TdsOperationStatus.Done;
        }

        /// <summary>
        /// This method skips bytes of a single column value from the media. It supports NBCROW and handles all types of values, including PLP and long
        /// </summary>
        internal TdsOperationStatus TrySkipValue(TdsTypeInfo md, int columnOrdinal, TdsParserStateObject stateObj)
        {
            if (stateObj.IsNullCompressionBitSet(columnOrdinal))
            {
                return TdsOperationStatus.Done;
            }

            TdsOperationStatus result;
            if (md.MetaType.IsPlp)
            {
                result = TrySkipPlpValue(ulong.MaxValue, stateObj, out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }
            else if (md.MetaType.IsLong)
            {
                Debug.Assert(!md.MetaType.IsPlp, "Plp types must be handled using SkipPlpValue");

                byte textPtrLen;
                result = stateObj.TryReadByte(out textPtrLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (0 != textPtrLen)
                {
                    result = stateObj.TrySkipBytes(textPtrLen + TdsEnums.TEXT_TIME_STAMP_LEN);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    int length;
                    result = TryGetTokenLength(md.TdsType, stateObj, out length);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    result = stateObj.TrySkipBytes(length);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }
            else
            {
                int length;
                result = TryGetTokenLength(md.TdsType, stateObj, out length);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // if false, no value to skip - it's null
                if (!IsNull(md.MetaType, (ulong)length))
                {
                    result = stateObj.TrySkipBytes(length);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }

            return TdsOperationStatus.Done;
        }

        private bool IsNull(MetaType mt, ulong length)
        {
            // null bin and char types have a length of -1 to represent null
            if (mt.IsPlp)
            {
                return (TdsEnums.SQL_PLP_NULL == length);
            }

            // HOTFIX #50000415: for image/text, 0xFFFF is the length, not representing null
            if ((TdsEnums.VARNULL == length) && !mt.IsLong)
            {
                return true;
            }

            // other types have a length of 0 to represent null
            // long and non-PLP types will always return false because these types are either char or binary
            // this is expected since for long and non-plp types isnull is checked based on textptr field and not the length
            return ((TdsEnums.FIXEDNULL == length) && !mt.IsCharType && !mt.IsBinType);
        }
    }
}
