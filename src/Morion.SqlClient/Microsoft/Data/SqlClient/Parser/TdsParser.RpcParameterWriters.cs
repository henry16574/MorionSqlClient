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

        private Task TDSExecuteRPCAddParameter(TdsParserStateObject stateObj, SqlParameter param, MetaType mt, byte options, SqlCommand command, bool isAnonymous)
        {
            int tempLen;
            object value = null;
            bool isNull = true;
            bool isSqlVal = false;
            bool isDataFeed = false;
            // if we have an output param, set the value to null so we do not send it across to the server
            bool unboxedFast = param.HasUnboxedPrimitive && param.Direction != ParameterDirection.Output && param.CanWriteUnboxed(mt);
            if (param.Direction == ParameterDirection.Output)
            {
                isSqlVal = param.ParameterIsSqlType;  // We have to forward the TYPE info, we need to know what type we are returning.  Once we null the parameter we will no longer be able to distinguish what type were seeing.

                // Output parameter of SqlDbType vector are defined through SqlParameter.Value.
                // This check ensures that we do not discard the parameter value when SqlDbType is vector.
                if (mt.SqlDbType != SqlDbTypeExtensions.Vector)
                {
                    param.Value = null;
                }
                param.ParameterIsSqlType = isSqlVal;
            }
            else if (unboxedFast)
            {
                isNull = false;
                isSqlVal = false;
                isDataFeed = false;
            }
            else
            {
                value = param.GetCoercedValue();
                isNull = param.IsNull;
                if (!isNull)
                {
                    isSqlVal = param.CoercedValueIsSqlType;
                    isDataFeed = param.CoercedValueIsDataFeed;
                }
            }

            WriteParameterName(param.ParameterName, stateObj, isAnonymous);

            // Write parameter status
            stateObj.WriteByte(options);

            // MaxLen field is only written out for non-fixed length data types
            // use the greater of the two sizes for maxLen
            int actualSize;
            int size = (unboxedFast && (mt.IsFixed || mt.IsVarTime || mt.SqlDbType == SqlDbType.Date))
                ? 0
                : (mt.IsSizeInCharacters ? param.GetParameterSize() * 2 : param.GetParameterSize());

            if (unboxedFast)
            {
                param.TryGetUnboxedActualSize(mt, out actualSize);
            }
            else if (mt.TDSType != TdsEnums.SQLUDT)
            {
                // getting the actualSize is expensive, cache here and use below
                actualSize = param.GetActualSize();
            }
            else
            {
                actualSize = 0; //get this later
            }

            byte precision = 0;
            byte scale = 0;

            // scale and precision are only relevant for numeric and decimal types
            // adjust the actual value scale and precision to match the user specified
            bool hasAdjustedDecimal = false;
            SqlDecimal adjustedDecimal = default;
            ISqlVector vectorParam = null;
            if (mt.SqlDbType == SqlDbTypeExtensions.Vector && !isNull)
            {
                vectorParam = param.Value as ISqlVector;
            }
            if (mt.SqlDbType == SqlDbType.Decimal)
            {
                precision = param.GetActualPrecision();
                scale = param.GetActualScale();

                if (precision > TdsEnums.MAX_NUMERIC_PRECISION)
                {
                    throw SQL.PrecisionValueOutOfRange(precision);
                }

                // bug 49512, make sure the value matches the scale the user enters
                if (!isNull)
                {
                    SqlDecimal adjustedValue;

                    if (isSqlVal)
                    {
                        adjustedValue = AdjustSqlDecimalScale((SqlDecimal)value, scale);
                    }
                    else if (param.TryGetUnboxedDecimal(out decimal unboxedDec))
                    {
                        adjustedValue = AdjustDecimalScale(unboxedDec, scale);
                        isSqlVal = true;
                    }
                    else
                    {
                        // If we encounter a System.Decimal at this point, we always convert it to
                        // a SqlDecimal. It's necessary in order to adjust the scale and to be able
                        // to transport the full range of numeric(38,X) values without overflowing.
                        adjustedValue = AdjustDecimalScale((decimal)value, scale);
                        isSqlVal = true;
                    }

                    // If Precision is specified, verify value precision vs param precision
                    if (precision != 0)
                    {
                        // Precision metadata can overstate zero's required digits.
                        // Compare magnitudes to recognize negative zero as well.
                        if (precision < adjustedValue.Precision &&
                            (SqlDecimal.Abs(adjustedValue) != new SqlDecimal(0)).IsTrue)
                        {
                            throw ADP.ParameterValueOutOfRange(adjustedValue);
                        }
                    }

                    adjustedDecimal = adjustedValue;
                    hasAdjustedDecimal = true;
                }
            }

            // fixup the types by using the NullableType property of the MetaType class
            //
            // following rules should be followed based on feedback from the M-SQL team
            // 1) always use the BIG* types (ex: instead of SQLCHAR use SQLBIGCHAR)
            // 2) always use nullable types (ex: instead of SQLINT use SQLINTN)
            // 3) DECIMALN should always be sent as NUMERICN
            //
            stateObj.WriteByte(mt.NullableType);

            // handle variants here: the SQLVariant writing routine will write the maxlen and actual len columns
            if (mt.TDSType == TdsEnums.SQLVARIANT)
            {
                // devnote: Do we ever hit this codepath? Yes, when a null value is being written out via a sql variant
                // param.GetActualSize is not used
                WriteSqlVariantValue(isSqlVal ? MetaType.GetComValueFromSqlVariant(value) : value, param.GetActualSize(), param.Offset, stateObj);
                return null;
            }

            int codePageByteSize = 0;
            int maxsize = 0;

            if (mt.IsAnsiType)
            {
                // Avoid the following code block if ANSI but unfilled LazyMat blob
                if ((!isNull) && (!isDataFeed))
                {
                    string s;

                    if (isSqlVal)
                    {
                        if (value is SqlString sqlString)
                        {
                            s = sqlString.Value;
                        }
                        else
                        {
                            Debug.Assert(value is SqlChars, "Unknown value for Ansi datatype");
                            s = new string(((SqlChars)value).Value);
                        }
                    }
                    else
                    {
                        s = (string)value;
                    }

                    codePageByteSize = GetEncodingCharLength(s, actualSize, param.Offset, _defaultEncoding);
                }

                if (mt.IsPlp)
                {
                    WriteShort(TdsEnums.SQL_USHORTVARMAXLEN, stateObj);
                }
                else
                {
                    maxsize = (size > codePageByteSize) ? size : codePageByteSize;
                    if (maxsize == 0)
                    {
                        // Avoid zero maximum lengths; Unicode types need at least two bytes (SQL9 - 682322).
                        if (mt.IsNCharType)
                        {
                            maxsize = 2;
                        }
                        else
                        {
                            maxsize = 1;
                        }
                    }

                    WriteParameterVarLen(mt, maxsize, isNull: false, stateObj);
                }
            }
            else
            {
                // If type timestamp - treat as fixed type and always send over timestamp length, which is 8.
                // For fixed types, we either send null or fixed length for type length.  We want to match that
                // behavior for timestamps.  However, in the case of null, we still must send 8 because if we
                // send null we will not receive a output val.  You can send null for fixed types and still
                // receive a output value, but not for variable types.  So, always send 8 for timestamp because
                // while the user sees it as a fixed type, we are actually representing it as a bigbinary which
                // is variable.
                if (mt.SqlDbType == SqlDbType.Timestamp)
                {
                    WriteParameterVarLen(mt, TdsEnums.TEXT_TIME_STAMP_LEN, false, stateObj);
                }
                else if (mt.SqlDbType == SqlDbType.Udt)
                {
                    int maxSupportedSize = int.MaxValue;
                    byte[] udtVal = null;

                    if (string.IsNullOrEmpty(param.UdtTypeName))
                    {
                        throw SQL.MustSetUdtTypeNameForUdtParams();
                    }

                    if (!isNull)
                    {
                        // When writing UDT parameter values to the TDS stream, allow sending byte[] or SqlBytes
                        // directly to the server and not reject them as invalid. This allows users to handle
                        // serialization and deserialization logic without having to have SqlClient be aware of
                        // the types and without using inefficient text representations.
                        if (value is byte[] rawBytes)
                        {
                            udtVal = rawBytes;
                        }
                        else if (value is SqlBytes sqlBytes)
                        {
                            switch (sqlBytes.Storage)
                            {
                                case StorageState.Buffer:
                                    // use the buffer directly, the only way to create it is with the correctly sized byte array
                                    udtVal = sqlBytes.Buffer;
                                    break;
                                case StorageState.Stream:
                                case StorageState.UnmanagedBuffer:
                                    // allocate a new byte array to store the data
                                    udtVal = sqlBytes.Value;
                                    break;
                            }
                        }
                        else
                        {
                            udtVal = _connHandler.Connection.GetBytes(value, out maxsize);
                        }

                        Debug.Assert(udtVal != null, "GetBytes returned null instance. Make sure that it always returns non-null value");
                        size = udtVal.Length;

                        if (size >= maxSupportedSize && maxsize != -1)
                        {
                            throw SQL.UDTInvalidSize(maxsize, maxSupportedSize);
                        }
                    }

                    // Split the input name. TypeName is returned as single 3 part name during DeriveParameters.
                    // NOTE: ParseUdtTypeName throws if format is incorrect
                    string[] names = SqlParameter.ParseTypeName(param.UdtTypeName, isUdtTypeName: true);
                    if (!string.IsNullOrEmpty(names[0]) && TdsEnums.MAX_SERVERNAME < names[0].Length)
                    {
                        throw ADP.ArgumentOutOfRange(nameof(names));
                    }
                    if (!string.IsNullOrEmpty(names[1]) && TdsEnums.MAX_SERVERNAME < names[names.Length - 2].Length)
                    {
                        throw ADP.ArgumentOutOfRange(nameof(names));
                    }
                    if (TdsEnums.MAX_SERVERNAME < names[2].Length)
                    {
                        throw ADP.ArgumentOutOfRange(nameof(names));
                    }

                    WriteUDTMetaData(value, names[0], names[1], names[2], stateObj);

                    // UNDONE - re-org to use code below to write value!
                    if (!isNull)
                    {
                        WriteUnsignedLong((ulong)udtVal.Length, stateObj); // PLP length
                        if (udtVal.Length > 0)
                        { // Only write chunk length if its value is greater than 0
                            WriteInt(udtVal.Length, stateObj); // Chunk length
                            stateObj.WriteByteArray(udtVal, udtVal.Length, 0); // Value
                        }
                        WriteInt(0, stateObj); // Terminator
                    }
                    else
                    {
                        WriteUnsignedLong(TdsEnums.SQL_PLP_NULL, stateObj); // PLP Null.
                    }
                    return null; // End of UDT - continue to next parameter.
                                 // UNDONE - need to re-org not to continue at a later point in time.
                }
                else if (mt.IsPlp)
                {
                    if (mt.SqlDbType != SqlDbType.Xml && mt.SqlDbType != SqlDbTypeExtensions.Json)
                    {
                        WriteShort(TdsEnums.SQL_USHORTVARMAXLEN, stateObj);
                    }
                }
                else if ((!mt.IsVarTime) && (mt.SqlDbType != SqlDbType.Date))
                {   // Time, Date, DateTime2, DateTimeoffset do not have the size written out
                    maxsize = (size > actualSize) ? size : actualSize;
                    if (maxsize == 0)
                    {
                        // Avoid zero maximum lengths; Unicode types need at least two bytes (SQL9 - 682322).
                        if (mt.IsNCharType)
                        {
                            maxsize = 2;
                        }
                        else
                        {
                            maxsize = 1;
                        }
                    }

                    if (mt.SqlDbType == SqlDbTypeExtensions.Vector)
                    {
                        // For vector type we need to write the size in bytes required to represent
                        // vector value when communicating with SQL Server.
                        vectorParam ??= (ISqlVector)param.Value;
                        maxsize = vectorParam.Size;
                    }

                    WriteParameterVarLen(mt, maxsize, isNull: false, stateObj);
                }
            }

            // scale and precision are only relevant for numeric and decimal types
            if (mt.SqlDbType == SqlDbType.Decimal)
            {
                if (0 == precision)
                {
                    stateObj.WriteByte(TdsEnums.DEFAULT_NUMERIC_PRECISION);
                }
                else
                {
                    stateObj.WriteByte(precision);
                }

                stateObj.WriteByte(scale);
            }
            else if (mt.IsVarTime)
            {
                stateObj.WriteByte(param.GetActualScale());
            }
            else if (mt.SqlDbType == SqlDbTypeExtensions.Vector)
            {
                // For vector type we need to write scale as the element type of the vector.
                vectorParam ??= (ISqlVector)param.Value;
                stateObj.WriteByte(vectorParam.ElementType);
            }

            // write out collation or xml metadata

            if ((mt.SqlDbType == SqlDbType.Xml || mt.SqlDbType == SqlDbTypeExtensions.Json))
            {
                if (mt.SqlDbType == SqlDbType.Xml)
                {
                    if (!string.IsNullOrEmpty(param.XmlSchemaCollectionDatabase) ||
                        !string.IsNullOrEmpty(param.XmlSchemaCollectionOwningSchema) ||
                        !string.IsNullOrEmpty(param.XmlSchemaCollectionName))
                    {
                        stateObj.WriteByte(1);   //Schema present flag

                        if (!string.IsNullOrEmpty(param.XmlSchemaCollectionDatabase))
                        {
                            tempLen = (param.XmlSchemaCollectionDatabase).Length;
                            stateObj.WriteByte((byte)(tempLen));
                            WriteString(param.XmlSchemaCollectionDatabase, tempLen, 0, stateObj);
                        }
                        else
                        {
                            stateObj.WriteByte(0);       // No dbname
                        }

                        if (!string.IsNullOrEmpty(param.XmlSchemaCollectionOwningSchema))
                        {
                            tempLen = (param.XmlSchemaCollectionOwningSchema).Length;
                            stateObj.WriteByte((byte)(tempLen));
                            WriteString(param.XmlSchemaCollectionOwningSchema, tempLen, 0, stateObj);
                        }
                        else
                        {
                            stateObj.WriteByte(0);      // no xml schema name
                        }
                        if (!string.IsNullOrEmpty(param.XmlSchemaCollectionName))
                        {
                            tempLen = (param.XmlSchemaCollectionName).Length;
                            WriteShort((short)(tempLen), stateObj);
                            WriteString(param.XmlSchemaCollectionName, tempLen, 0, stateObj);
                        }
                        else
                        {
                            WriteShort(0, stateObj);       // No xml schema collection name
                        }

                    }
                    else
                    {
                        stateObj.WriteByte(0);       // No schema
                    }
                }
            }
            else if (mt.IsCharType && mt.SqlDbType != SqlDbTypeExtensions.Json)
            {
                // if it is not supplied, simply write out our default collation, otherwise, write out the one attached to the parameter
                SqlCollation outCollation = (param.Collation != null) ? param.Collation : _defaultCollation;
                Debug.Assert(_defaultCollation != null, "_defaultCollation is null!");

                WriteUnsignedInt(outCollation._info, stateObj);
                stateObj.WriteByte(outCollation._sortId);
            }

            if (0 == codePageByteSize)
            {
                WriteParameterVarLen(mt, actualSize, isNull, stateObj, isDataFeed);
            }
            else
            {
                WriteParameterVarLen(mt, codePageByteSize, isNull, stateObj, isDataFeed);
            }

            Task writeParamTask = null;
            // write the value now
            if (!isNull)
            {
                if (hasAdjustedDecimal)
                {
                    WriteSqlDecimal(adjustedDecimal, stateObj);
                }
                else if (unboxedFast && param.TryWriteUnboxedValue(this, mt, actualSize, stateObj))
                {
                }
                else if (mt.SqlDbType == SqlDbTypeExtensions.Vector && value is ISqlVector sqlVec)
                {
                    writeParamTask = sqlVec.WriteTdsPayload(stateObj);
                }
                else if (isSqlVal)
                {
                    writeParamTask = WriteSqlValue(value, mt, actualSize, codePageByteSize, param.Offset, stateObj);
                }
                else
                {
                    // for codePageEncoded types, WriteValue simply expects the number of characters
                    // For plp types, we also need the encoded byte size
                    // For vector type we need to write scale as the element type of the vector.
                    byte writeScale = mt.SqlDbType == SqlDbTypeExtensions.Vector ? (vectorParam ?? (ISqlVector)param.Value).ElementType : param.GetActualScale();
                    writeParamTask = WriteValue(value, mt, writeScale, actualSize, codePageByteSize, param.Offset, stateObj, param.Size, isDataFeed);
                }
            }

            return writeParamTask;
        }

        // This is in its own method to avoid always allocating the lambda in TDSExecuteRPCParameter
        private void TDSExecuteRPCParameterSetupWriteCompletion(SqlCommand cmd, IList<_SqlRPC> rpcArray, int timeout, bool inSchema, TdsParserStateObject stateObj, bool isCommandProc, bool sync, TaskCompletionSource<object> completion, int startRpc, int startParam, Task writeParamTask)
        {
            AsyncHelper.ContinueTask(
                writeParamTask,
                completion,
                onSuccess: () => TdsExecuteRPC(
                    cmd,
                    rpcArray,
                    timeout,
                    inSchema,
                    stateObj,
                    isCommandProc,
                    sync,
                    completion,
                    startRpc,
                    startParam
                ),
                onFailure: exc => TdsExecuteRPC_OnFailure(exc, stateObj));
        }

        // This is in its own method to avoid always allocating the lambda in TDSExecuteRPCParameter
        private void TDSExecuteRPCParameterSetupFlushCompletion(TdsParserStateObject stateObj, TaskCompletionSource<object> completion, Task execFlushTask, bool taskReleaseConnectionLock)
        {
            execFlushTask.ContinueWith(tsk => ExecuteFlushTaskCallback(tsk, stateObj, completion, taskReleaseConnectionLock), TaskScheduler.Default);
        }

        private void FinalizeExecuteRPC(TdsParserStateObject stateObj)
        {
            stateObj.SniContext = SniContext.Snix_Read;
            _asyncWrite = false;
        }

        private void TdsExecuteRPC_OnFailure(Exception exc, TdsParserStateObject stateObj)
        {
            FailureCleanup(stateObj, exc);
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        private void ExecuteFlushTaskCallback(Task tsk, TdsParserStateObject stateObj, TaskCompletionSource<object> completion, bool releaseConnectionLock)
        {
            try
            {
                FinalizeExecuteRPC(stateObj);
                if (tsk.Exception != null)
                {
                    Exception exc = tsk.Exception.InnerException;

                    try
                    {
                        FailureCleanup(stateObj, tsk.Exception);
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                    catch (Exception e)
                    {
                        exc = e;
                    }
                    completion.SetException(exc);
                }
                else
                {
                    completion.SetResult(null);
                }
            }
            finally
            {
                if (releaseConnectionLock)
                {
                    _connHandler._parserLock.Release();
                }
            }
        }

        /// <summary>
        /// Will check the parameter name for the required @ prefix and then write the correct prefixed
        /// form and correct character length to the output buffer
        /// </summary>
        private void WriteParameterName(string rawParameterName, TdsParserStateObject stateObj, bool isAnonymous)
        {
            // paramLen
            // paramName
            if (!isAnonymous && !string.IsNullOrEmpty(rawParameterName))
            {
                int nameLength = rawParameterName.Length;
                int totalLength = nameLength;
                bool writePrefix = false;
                if (nameLength > 0)
                {
                    if (rawParameterName[0] != '@')
                    {
                        writePrefix = true;
                        totalLength += 1;
                    }
                }
                Debug.Assert(totalLength <= 0xff, "parameter name can only be 255 bytes, shouldn't get to TdsParser!");
                stateObj.WriteByte((byte)(totalLength & 0xFF));
                if (writePrefix)
                {
                    WriteString("@", 1, 0, stateObj);
                }
                WriteString(rawParameterName, nameLength, 0, stateObj);
            }
            else
            {
                stateObj.WriteByte(0);
            }
        }

        private void WriteSmiParameter(SqlParameter param, int paramIndex, bool sendDefault, TdsParserStateObject stateObj, bool isAnonymous, bool advancedTraceIsOn)
        {
            //
            // Determine Metadata
            //
            ParameterPeekAheadValue peekAhead;
            SmiParameterMetaData metaData = param.MetaDataForSmi(out peekAhead);

            //
            //  Determine value to send
            //
            object value;
            ExtendedClrTypeCode typeCode;

            // if we have an output or default param, set the value to null so we do not send it across to the server
            if (sendDefault)
            {
                // Value for TVP default is empty list, not NULL
                if (SqlDbType.Structured == metaData.SqlDbType && metaData.IsMultiValued)
                {
                    value = Array.Empty<Server.SqlDataRecord>();
                    typeCode = ExtendedClrTypeCode.IEnumerableOfSqlDataRecord;
                }
                else
                {
                    // Need to send null value for default
                    value = null;
                    typeCode = ExtendedClrTypeCode.DBNull;
                }
            }
            else if (param.Direction == ParameterDirection.Output)
            {
                bool isCLRType = param.ParameterIsSqlType;  // We have to forward the TYPE info, we need to know what type we are returning.  Once we null the parameter we will no longer be able to distinguish what type were seeing.
                param.Value = null;
                value = null;
                typeCode = ExtendedClrTypeCode.DBNull;
                param.ParameterIsSqlType = isCLRType;
            }
            else
            {
                value = param.GetCoercedValue();
                typeCode = MetaDataUtilsSmi.DetermineExtendedTypeCodeForUseWithSqlDbType(
                    metaData.SqlDbType,
                    metaData.IsMultiValued,
                    value,
                    udtType: null);
            }

            if (advancedTraceIsOn)
            {
                int sendDefaultValue = sendDefault ? 1 : 0;
                SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.WriteSmiParameter|ADV> {0}, Sending parameter '{1}', default flag={2}, metadata:{3}", ObjectID, param.ParameterName, sendDefaultValue, metaData.TraceString(3));
            }

            //
            // Write parameter metadata
            //
            WriteSmiParameterMetaData(metaData, sendDefault, isAnonymous, stateObj);

            //
            // Now write the value
            //
            TdsParameterSetter paramSetter = new TdsParameterSetter(stateObj, metaData);
            ValueUtilsSmi.SetCompatibleValueV200(
                                        paramSetter,
                                        0,          // ordinal.  TdsParameterSetter only handles one parameter at a time
                                        metaData,
                                        value,
                                        typeCode,
                                        param.Offset,
                                        peekAhead);
        }

        // Writes metadata portion of parameter stream from an SmiParameterMetaData object.
        private void WriteSmiParameterMetaData(SmiParameterMetaData metaData, bool sendDefault, bool isAnonymous, TdsParserStateObject stateObj)
        {
            // Determine status
            byte status = 0;
            if (ParameterDirection.Output == metaData.Direction || ParameterDirection.InputOutput == metaData.Direction)
            {
                status |= TdsEnums.RPC_PARAM_BYREF;
            }

            if (sendDefault)
            {
                status |= TdsEnums.RPC_PARAM_DEFAULT;
            }

            // Write everything out
            WriteParameterName(metaData.Name, stateObj, isAnonymous);
            stateObj.WriteByte(status);
            WriteSmiTypeInfo(metaData, stateObj);
        }
    }
}
