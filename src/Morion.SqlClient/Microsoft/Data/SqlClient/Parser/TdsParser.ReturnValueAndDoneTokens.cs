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

        internal TdsOperationStatus TryProcessReturnValue(int length,
            TdsParserStateObject stateObj,
            out TdsReturnValueToken returnValueToken)
        {
            returnValueToken = null;
            TdsReturnValueToken rec = new TdsReturnValueToken();
            rec.length = length;        // RETURNVALUE has no token length; the sentinel is -1.
            TdsOperationStatus result = stateObj.TryReadUInt16(out _);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            byte len;
            result = stateObj.TryReadByte(out len);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            rec.parameter = null;
            if (len > 0)
            {
                result = stateObj.TryReadString(len, out rec.parameter);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // read status
            result = stateObj.TryReadByte(out _);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            uint userType;

            // Read the four-byte user type identifier.
            result = stateObj.TryReadUInt32(out userType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // Read off the flags.
            // The first byte is ignored since it doesn't contain any interesting information.
            byte flags;
            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TryReadByte(out flags);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // read the type
            byte tdsType;
            result = stateObj.TryReadByte(out tdsType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // read the MaxLen
            // For xml datatypes, there is no tokenLength
            int tdsLen;

            if (tdsType == TdsEnums.SQLXMLTYPE)
            {
                tdsLen = TdsEnums.SQL_USHORTVARMAXLEN;
            }
            else if (IsVarTimeTds(tdsType))
            {
                tdsLen = 0;  // placeholder until we read the scale, just make sure it's not SQL_USHORTVARMAXLEN
            }
            else if (tdsType == TdsEnums.SQLDATE)
            {
                tdsLen = 3;
            }
            else
            {
                result = TryGetTokenLength(tdsType, stateObj, out tdsLen);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            rec.MetaType = MetaType.GetSqlDataType(tdsType, userType, tdsLen);
            rec.DbType = rec.MetaType.SqlDbType;

            // Use the nullable wire type for return parameters.
            rec.TdsType = rec.MetaType.NullableType;
            rec.IsNullable = true;
            if (tdsLen == TdsEnums.SQL_USHORTVARMAXLEN)
            {
                rec.MetaType = MetaType.GetMaxMetaTypeFromMetaType(rec.MetaType);
            }

            if (rec.DbType == SqlDbType.Decimal)
            {
                result = stateObj.TryReadByte(out rec.precision);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                result = stateObj.TryReadByte(out rec.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (rec.MetaType.IsVarTime)
            {
                result = stateObj.TryReadByte(out rec.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (tdsType == TdsEnums.SQLUDT)
            {
                result = TryProcessUDTMetaData((TdsTypeInfo)rec, stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (tdsType == TdsEnums.SQLVECTOR)
            {
                result = stateObj.TryReadByte(out rec.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (rec.DbType == SqlDbType.Xml)
            {
                // Read schema info
                byte schemapresent;
                result = stateObj.TryReadByte(out schemapresent);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if ((schemapresent & 1) != 0)
                {
                    result = stateObj.TryReadByte(out len);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    if (rec.XmlTypeInfo is null)
                    {
                        rec.XmlTypeInfo = new TdsXmlTypeInfo();
                    }
                    if (len != 0)
                    {
                        result = stateObj.TryReadString(len, out rec.XmlTypeInfo.Database);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }

                    result = stateObj.TryReadByte(out len);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    if (len != 0)
                    {
                        result = stateObj.TryReadString(len, out rec.XmlTypeInfo.OwningSchema);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }

                    ushort slen;
                    result = stateObj.TryReadUInt16(out slen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    if (slen != 0)
                    {
                        result = stateObj.TryReadString(slen, out rec.XmlTypeInfo.Name);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                }
            }
            else if (rec.MetaType.IsCharType && rec.MetaType.SqlDbType != SqlDbTypeExtensions.Json)
            {
                // read the collation for 8.x servers
                result = TryProcessCollation(stateObj, out rec.collation);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (rec.collation.IsUTF8)
                { // UTF8 collation
                    rec.Encoding = s_utf8EncodingWithoutBom;
                }
                else
                {
                    int codePage = GetCodePage(rec.collation, stateObj);

                    // If the column lcid is the same as the default, use the default encoder
                    if (codePage == _defaultCodePage)
                    {
                        rec.CodePage = _defaultCodePage;
                        rec.Encoding = _defaultEncoding;
                    }
                    else
                    {
                        rec.CodePage = codePage;
                        rec.Encoding = System.Text.Encoding.GetEncoding(rec.CodePage);
                    }
                }
            }
            else if (rec.MetaType.SqlDbType == SqlDbTypeExtensions.Json)
            {
                rec.CodePage = Encoding.UTF8.CodePage;
                rec.Encoding = s_utf8EncodingWithoutBom;
            }

            // for now we coerce return values into a SQLVariant, not good...
            bool isNull = false;
            ulong valLen;
            result = TryProcessColumnHeaderNoNBC(rec, stateObj, out isNull, out valLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // always read as sql types
            int intlen;

            if (rec.MetaType.IsPlp)
            {
                intlen = int.MaxValue;    // If plp data, read it all
            }
            else if (valLen > (ulong)int.MaxValue)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, unchecked((int)valLen));
            }
            else
            {
                intlen = (int)valLen;
            }

            if (rec.DbType == SqlDbTypeExtensions.Vector)
            {
                rec.length = tdsLen;
            }

            if (isNull)
            {
                GetNullSqlValue(rec.Value, rec);
            }
            else
            {
                result = TryReadSqlValue(rec.Value, rec, intlen, stateObj, columnName: null /*Not used*/);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            returnValueToken = rec;
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessCollation(TdsParserStateObject stateObj, out SqlCollation collation)
        {
            TdsOperationStatus result = stateObj.TryReadUInt32(out uint info);
            if (result != TdsOperationStatus.Done)
            {
                collation = null;
                return result;
            }
            result = stateObj.TryReadByte(out byte sortId);
            if (result != TdsOperationStatus.Done)
            {
                collation = null;
                return result;
            }

            if (SqlCollation.Equals(_cachedCollation, info, sortId))
            {
                collation = _cachedCollation;
            }
            else
            {
                collation = new SqlCollation(info, sortId);
                _cachedCollation = collation;
            }

            return TdsOperationStatus.Done;
        }

        private void WriteCollation(SqlCollation collation, TdsParserStateObject stateObj)
        {
            if (collation == null)
            {
                _physicalStateObj.WriteByte(0);
            }
            else
            {
                _physicalStateObj.WriteByte(sizeof(uint) + sizeof(byte));
                WriteUnsignedInt(collation._info, _physicalStateObj);
                _physicalStateObj.WriteByte(collation._sortId);
            }
        }

        internal int GetCodePage(SqlCollation collation, TdsParserStateObject stateObj)
        {
            bool success = LocalesHelper.TryGetCodePage(collation.LCID, collation._sortId, out int codePage);

            if (!success)
            {
                ThrowUnsupportedCollationEncountered(stateObj);
            }

            Debug.Assert(codePage != 0, $"Invalid code page. codePage: {codePage}. cultureId: {collation.LCID}");

            return codePage;
        }


        internal void DrainData(TdsParserStateObject stateObj)
        {
            try
            {
                SqlDataReader.SharedState sharedState = stateObj._readerState;
                if (sharedState != null && sharedState._dataReady)
                {
                    TdsColumnMetadataToken metadata = stateObj._cleanupMetaData;
                    TdsOperationStatus result;
                    if (stateObj._partialHeaderBytesRead > 0)
                    {
                        result = stateObj.TryProcessHeader();
                        if (result != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                    if (0 == sharedState._nextColumnHeaderToRead)
                    {
                        // i. user called read but didn't fetch anything
                        result = stateObj.Parser.TrySkipRow(stateObj._cleanupMetaData, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                    else
                    {
                        // iia.  if we still have bytes left from a partially read column, skip
                        if (sharedState._nextColumnDataToRead < sharedState._nextColumnHeaderToRead)
                        {
                            if ((sharedState._nextColumnHeaderToRead > 0) && (metadata[sharedState._nextColumnHeaderToRead - 1].MetaType.IsPlp))
                            {
                                if (stateObj._longlen != 0)
                                {
                                    result = TrySkipPlpValue(ulong.MaxValue, stateObj, out _);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        throw SQL.SynchronousCallMayNotPend();
                                    }
                                }
                            }

                            else if (0 < sharedState._columnDataBytesRemaining)
                            {
                                result = stateObj.TrySkipLongBytes(sharedState._columnDataBytesRemaining);
                                if (result != TdsOperationStatus.Done)
                                {
                                    throw SQL.SynchronousCallMayNotPend();
                                }
                            }
                        }


                        // Read the remaining values off the wire for this row
                        result = stateObj.Parser.TrySkipRow(metadata, sharedState._nextColumnHeaderToRead, stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                }
                Run(RunBehavior.Clean, null, null, null, stateObj);
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            catch
            {
                _connHandler.DoomThisConnection();
                throw;
            }
        }


        internal void ThrowUnsupportedCollationEncountered(TdsParserStateObject stateObj)
        {
            stateObj.AddError(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, _server, SQLMessage.CultureIdError(), "", 0));

            if (stateObj != null)
            {
                DrainData(stateObj);

                stateObj.HasPendingData = false;
            }

            ThrowExceptionAndWarning(stateObj);
        }

        internal TdsOperationStatus TryProcessAltMetaData(int cColumns, TdsParserStateObject stateObj, out TdsColumnMetadataToken metaData)
        {
            Debug.Assert(cColumns > 0, "should have at least 1 column in altMetaData!");

            metaData = null;

            TdsColumnMetadataToken altMetaDataSet = new TdsColumnMetadataToken(cColumns);

            TdsOperationStatus result = stateObj.TryReadUInt16(out altMetaDataSet.id);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            byte byCols;
            result = stateObj.TryReadByte(out byCols);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            while (byCols > 0)
            {
                result = stateObj.TrySkipBytes(2);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                byCols--;
            }

            // pass 1, read the meta data off the wire
            for (int i = 0; i < cColumns; i++)
            {
                // internal meta data class
                TdsColumnMetadata col = altMetaDataSet[i];

                result = stateObj.TryReadByte(out col.op);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                result = stateObj.TryReadUInt16(out _);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // TCE is not applicable to AltMetadata.
                result = TryCommonProcessMetaData(stateObj, col);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (string.IsNullOrEmpty(col.column))
                {
                    // create column name from op
                    col.column = col.op switch
                    {
                        TdsEnums.AOPAVG => "avg",
                        TdsEnums.AOPCNT => "cnt",
                        TdsEnums.AOPCNTB => "cntb",
                        TdsEnums.AOPMAX => "max",
                        TdsEnums.AOPMIN => "min",
                        TdsEnums.AOPSUM => "sum",
                        TdsEnums.AOPANY => "any",
                        TdsEnums.AOPNOOP => "noop",
                        TdsEnums.AOPSTDEV => "stdev",
                        TdsEnums.AOPSTDEVP => "stdevp",
                        TdsEnums.AOPVAR => "var",
                        TdsEnums.AOPVARP => "varp",
                        _ => col.column,
                    };
                }
            }

            metaData = altMetaDataSet;
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessMetaData(int cColumns, TdsParserStateObject stateObj, out TdsColumnMetadataToken metaData) =>
            TryProcessMetaData(cColumns, stateObj, allowCache: false, out metaData);

        private TdsOperationStatus TryProcessMetaData(int cColumns, TdsParserStateObject stateObj, bool allowCache, out TdsColumnMetadataToken metaData)
        {
            Debug.Assert(cColumns > 0, "should have at least 1 column in metadata!");

            if (allowCache)
            {
                ReadOnlySpan<byte> available = stateObj.GetAvailableMetadataSpan(out int startEpoch);
                if (_columnMetadataCache.TryLookup(cColumns, _defaultCodePage, _defaultLCID, available, out TdsColumnMetadataToken cached, out int consumedBytes))
                {
                    stateObj.ConsumeContiguousMetadataBytes(consumedBytes);
                    stateObj.HasReceivedColumnMetadata = true;
                    metaData = cached;
                    return TdsOperationStatus.Done;
                }

                int startUsed = stateObj._inBytesUsed;
                byte[] startBuff = stateObj.CurrentInBuffer;

                TdsColumnMetadataToken cachedCandidate = new TdsColumnMetadataToken(cColumns);
                for (int i = 0; i < cColumns; i++)
                {
                    TdsOperationStatus result = TryCommonProcessMetaData(stateObj, cachedCandidate[i]);
                    if (result != TdsOperationStatus.Done)
                    {
                        metaData = null;
                        return result;
                    }
                }

                if (stateObj.CurrentBufferEpoch == startEpoch &&
                    ReferenceEquals(stateObj.CurrentInBuffer, startBuff))
                {
                    int wireLength = stateObj._inBytesUsed - startUsed;
                    if (wireLength > 0 && wireLength <= TdsColumnMetadataCache.MaxWireBytes)
                    {
                        bool hasBrowseToken = stateObj._inBytesPacket > 0 &&
                                              stateObj._inBytesUsed < stateObj._inBytesRead &&
                                              (startBuff[stateObj._inBytesUsed] == TdsEnums.SQLTABNAME ||
                                               startBuff[stateObj._inBytesUsed] == TdsEnums.SQLCOLINFO);
                        if (!hasBrowseToken)
                        {
                            _columnMetadataCache.Store(
                                cColumns,
                                _defaultCodePage,
                                _defaultLCID,
                                new ReadOnlySpan<byte>(startBuff, startUsed, wireLength),
                                cachedCandidate);
                        }
                    }
                }

                metaData = cachedCandidate;
                return TdsOperationStatus.Done;
            }

            // Read the ColumnData fields
            TdsColumnMetadataToken newMetaData = new TdsColumnMetadataToken(cColumns);
            for (int i = 0; i < cColumns; i++)
            {
                TdsOperationStatus result = TryCommonProcessMetaData(stateObj, newMetaData[i]);
                if (result != TdsOperationStatus.Done)
                {
                    metaData = null;
                    return result;
                }
            }

            metaData = newMetaData;
            return TdsOperationStatus.Done;
        }

        private bool IsVarTimeTds(byte tdsType) => tdsType == TdsEnums.SQLTIME || tdsType == TdsEnums.SQLDATETIME2 || tdsType == TdsEnums.SQLDATETIMEOFFSET;

        private TdsOperationStatus TryProcessTypeInfo(TdsParserStateObject stateObj, TdsTypeInfo col, UInt32 userType)
        {
            byte byteLen;
            byte tdsType;
            TdsOperationStatus result = stateObj.TryReadByte(out tdsType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            if (tdsType == TdsEnums.SQLXMLTYPE)
            {
                col.length = TdsEnums.SQL_USHORTVARMAXLEN;  //Use the same length as other plp datatypes
            }
            else if (IsVarTimeTds(tdsType))
            {
                col.length = 0;  // placeholder until we read the scale, just make sure it's not SQL_USHORTVARMAXLEN
            }
            else if (tdsType == TdsEnums.SQLDATE)
            {
                col.length = 3;
            }
            else
            {
                result = TryGetTokenLength(tdsType, stateObj, out col.length);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            col.MetaType = MetaType.GetSqlDataType(tdsType, userType, col.length);
            col.DbType = col.MetaType.SqlDbType;
            col.TdsType = (col.IsNullable ? col.MetaType.NullableType : col.MetaType.TDSType);

            if (TdsEnums.SQLUDT == tdsType)
            {
                result = TryProcessUDTMetaData(col, stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (col.length == TdsEnums.SQL_USHORTVARMAXLEN)
            {
                Debug.Assert(tdsType == TdsEnums.SQLXMLTYPE ||
                             tdsType == TdsEnums.SQLBIGVARCHAR ||
                             tdsType == TdsEnums.SQLBIGVARBINARY ||
                             tdsType == TdsEnums.SQLNVARCHAR ||
                             tdsType == TdsEnums.SQLUDT,
                             "Invalid streaming datatype");
                col.MetaType = MetaType.GetMaxMetaTypeFromMetaType(col.MetaType);
                Debug.Assert(col.MetaType.IsLong, "Max datatype not IsLong");
                col.length = int.MaxValue;
                if (tdsType == TdsEnums.SQLXMLTYPE)
                {
                    byte schemapresent;
                    result = stateObj.TryReadByte(out schemapresent);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    if ((schemapresent & 1) != 0)
                    {
                        result = stateObj.TryReadByte(out byteLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (col.XmlTypeInfo is null)
                        {
                            col.XmlTypeInfo = new TdsXmlTypeInfo();
                        }
                        if (byteLen != 0)
                        {
                            result = stateObj.TryReadString(byteLen, out col.XmlTypeInfo.Database);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        result = stateObj.TryReadByte(out byteLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (byteLen != 0)
                        {
                            result = stateObj.TryReadString(byteLen, out col.XmlTypeInfo.OwningSchema);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }

                        ushort shortLen;
                        result = stateObj.TryReadUInt16(out shortLen);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (shortLen != 0)
                        {
                            result = stateObj.TryReadString(shortLen, out col.XmlTypeInfo.Name);
                            if (result != TdsOperationStatus.Done)
                            {
                                return result;
                            }
                        }
                    }
                }
            }

            if (col.DbType == SqlDbType.Decimal)
            {
                result = stateObj.TryReadByte(out col.precision);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                result = stateObj.TryReadByte(out col.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            if (col.MetaType.IsVarTime)
            {
                result = stateObj.TryReadByte(out col.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                Debug.Assert(0 <= col.scale && col.scale <= 7);

                // calculate actual column length here
                // TODO: variable-length calculation needs to be encapsulated better
                switch (col.MetaType.SqlDbType)
                {
                    case SqlDbType.Time:
                        col.length = MetaType.GetTimeSizeFromScale(col.scale);
                        break;
                    case SqlDbType.DateTime2:
                        // Date in number of days (3 bytes) + time
                        col.length = 3 + MetaType.GetTimeSizeFromScale(col.scale);
                        break;
                    case SqlDbType.DateTimeOffset:
                        // Date in days (3 bytes) + offset in minutes (2 bytes) + time
                        col.length = 5 + MetaType.GetTimeSizeFromScale(col.scale);
                        break;

                    default:
                        Debug.Fail("Unknown VariableTime type!");
                        break;
                }
            }

            // read the collation for 7.x servers
            if (col.MetaType.IsCharType && (tdsType != TdsEnums.SQLXMLTYPE) && (tdsType != TdsEnums.SQLJSON))
            {
                result = TryProcessCollation(stateObj, out col.collation);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                if (col.collation.IsUTF8)
                { // UTF8 collation
                    col.Encoding = s_utf8EncodingWithoutBom;
                }
                else
                {
                    int codePage = GetCodePage(col.collation, stateObj);

                    if (codePage == _defaultCodePage)
                    {
                        col.CodePage = _defaultCodePage;
                        col.Encoding = _defaultEncoding;
                    }
                    else
                    {
                        col.CodePage = codePage;
                        col.Encoding = System.Text.Encoding.GetEncoding(col.CodePage);
                    }
                }
            }
            else if (tdsType == TdsEnums.SQLJSON)
            {
                col.CodePage = Encoding.UTF8.CodePage;
                col.Encoding = s_utf8EncodingWithoutBom;
            }

            if (col.DbType == SqlDbTypeExtensions.Vector)
            {
                result = stateObj.TryReadByte(out col.scale);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            return TdsOperationStatus.Done;
        }
    }
}
