// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
#if NET
using System.Diagnostics.CodeAnalysis;
#endif
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlInt64/*' />
        public virtual SqlInt64 GetSqlInt64(int i)
        {
            ReadColumn(i);
            return _data[i].SqlInt64;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlMoney/*' />
        public virtual SqlMoney GetSqlMoney(int i)
        {
            ReadColumn(i);
            return _data[i].SqlMoney;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlSingle/*' />
        public virtual SqlSingle GetSqlSingle(int i)
        {
            ReadColumn(i);
            return _data[i].SqlSingle;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlString/*' />
        public virtual SqlString GetSqlString(int i)
        {
            ReadColumn(i);
            return _data[i].SqlString;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlXml/*' />
        public virtual SqlXml GetSqlXml(int i)
        {
            ReadColumn(i);
            SqlXml sx = null;

            sx = _data[i].IsNull ? SqlXml.Null : _data[i].SqlCachedBuffer.ToSqlXml();

            return sx;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlJson/*' />
        public virtual SqlJson GetSqlJson(int i)
        {
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj != null && _sharedState != null && _sharedState._nextColumnDataToRead <= i)
            {
                stateObj._preferJsonString = true;
                try
                {
                    ReadColumn(i);
                }
                finally
                {
                    stateObj._preferJsonString = false;
                }
            }
            else
            {
                ReadColumn(i);
            }
            SqlJson json = _data[i].IsNull ? SqlJson.Null : _data[i].SqlJson;
            return json;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlVector/*' />
        public virtual SqlVector<T> GetSqlVector<T>(int i) where T : unmanaged
        {
            if (typeof(T) != typeof(float)
                #if NET
                && typeof(T) != typeof(Half)
                #endif
                )
            {
                throw SQL.VectorTypeNotSupported(typeof(T).FullName);
            }

            ReadColumn(i);
            return _data[i].GetSqlVector<T>();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlValue/*' />
        public virtual object GetSqlValue(int i)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                SetTimeout(_defaultTimeoutMilliseconds);
                return GetSqlValueInternal(i);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        private object GetSqlValueInternal(int i)
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadColumn(i, setTimeout: false);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            return GetSqlValueFromSqlBufferInternal(_data[i], _metaData[i]);
        }

        // NOTE: This method is called by the fast-paths in Async methods and, therefore, should be resilient to the DataReader being closed
        //       Always make sure to take reference copies of anything set to null in TryCloseInternal()
        private object GetSqlValueFromSqlBufferInternal(SqlBuffer data, TdsColumnMetadata metaData)
        {
            Debug.Assert(!data.IsEmpty || data.IsNull || metaData.DbType == SqlDbType.Timestamp, "Data has been read, but the buffer is empty");

            // Materialize UDT values using their CLR type information.
            if (metaData.DbType == SqlDbType.Udt)
            {
                SqlConnection connection = _connection;
                if (connection != null)
                {
                    connection.CheckGetExtendedUDTInfo(metaData, true);
                    return connection.GetUdtValue(data.Value, metaData, false);
                }
                else
                {
                    throw ADP.DataReaderClosed();
                }
            }
            else
            {
                return data.SqlValue;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlValues/*' />
        public virtual int GetSqlValues(object[] values)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                CheckDataIsReady();
                if (values == null)
                {
                    throw ADP.ArgumentNull(nameof(values));
                }

                SetTimeout(_defaultTimeoutMilliseconds);

                int copyLen = (values.Length < _metaData.VisibleColumnCount) ? values.Length : _metaData.VisibleColumnCount;

                for (int i = 0; i < copyLen; i++)
                {
                    values[i] = GetSqlValueInternal(_metaData.GetVisibleColumnIndex(i));
                }
                return copyLen;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetString/*' />
        public override string GetString(int i)
        {
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj != null && _sharedState != null && _metaData != null && (uint)i < (uint)_metaData.Length
                && _metaData[i].MetaType.SqlDbType == SqlDbTypeExtensions.Json
                && _sharedState._nextColumnDataToRead <= i)
            {
                stateObj._preferJsonString = true;
                try
                {
                    ReadColumn(i);
                }
                finally
                {
                    stateObj._preferJsonString = false;
                }
            }
            else
            {
                ReadColumn(i);
            }
            return _data[i].String;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetFieldValue/*' />
        public override T GetFieldValue<T>(int i)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                SetTimeout(_defaultTimeoutMilliseconds);
                return GetFieldValueInternal<T>(i, isAsync: false);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetValue/*' />
        public override object GetValue(int i)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                SetTimeout(_defaultTimeoutMilliseconds);
                return GetValueInternal(i);
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetTimeSpan/*' />
        public virtual TimeSpan GetTimeSpan(int i)
        {
            ReadColumn(i);
            return _data[i].Time;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetDateTimeOffset/*' />
        public virtual DateTimeOffset GetDateTimeOffset(int i)
        {
            ReadColumn(i);
            return _data[i].DateTimeOffset;
        }

        private object GetValueInternal(int i)
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadColumn(i, setTimeout: false);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            return GetValueFromSqlBufferInternal(_data[i], _metaData[i]);
        }

        // NOTE: This method is called by the fast-paths in Async methods and, therefore, should be resilient to the DataReader being closed
        //       Always make sure to take reference copies of anything set to null in TryCloseInternal()
        private object GetValueFromSqlBufferInternal(SqlBuffer data, TdsColumnMetadata metaData)
        {
            Debug.Assert(!data.IsEmpty || data.IsNull || metaData.DbType == SqlDbType.Timestamp, "Data has been read, but the buffer is empty");

            if (metaData.DbType == SqlDbTypeExtensions.Vector)
            {
                if (data.IsNull)
                {
                    return DBNull.Value;
                }
                else
                {
                    // SqlBuffer selects the representation that best matches the vector's
                    // base type on the current framework.
                    return data.GetVectorValue();
                }
            }
            else if (metaData.DbType == SqlDbType.Udt)
            {
                SqlConnection connection = _connection;
                if (connection != null)
                {
                    connection.CheckGetExtendedUDTInfo(metaData, true);
                    return connection.GetUdtValue(data.Value, metaData, true);
                }
                else
                {
                    throw ADP.DataReaderClosed();
                }
            }
            else
            {
                return data.Value;
            }
        }

        private T GetFieldValueInternal<T>(int i, bool isAsync)
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            bool forStreaming = typeof(T) == typeof(XmlReader) || typeof(T) == typeof(TextReader) || typeof(T) == typeof(Stream);
            TdsOperationStatus result = TryReadColumn(i, setTimeout: false, forStreaming: forStreaming);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }

            return GetFieldValueFromSqlBufferInternal<T>(_data[i], _metaData[i], isAsync: isAsync);
        }

        private T GetFieldValueFromSqlBufferInternal<T>(SqlBuffer data, TdsColumnMetadata metaData, bool isAsync)
        {
            // this block of type specific shortcuts uses RyuJIT jit behaviors to achieve fast implementations of the primitive types
            // RyuJIT will be able to determine at compilation time that the typeof(T)==typeof(<primitive>) options are constant
            // and be able to remove all implementations which cannot be reached. this will eliminate non-specialized code for
            Type dataType = data.GetTypeFromStorageType(false);
            if (typeof(T) == typeof(int) && dataType == typeof(int))
            {
                return data.Int32As<T>();
            }
            else if (typeof(T) == typeof(byte) && dataType == typeof(byte))
            {
                return data.ByteAs<T>();
            }
            else if (typeof(T) == typeof(short) && dataType == typeof(short))
            {
                return data.Int16As<T>();
            }
            else if (typeof(T) == typeof(long) && dataType == typeof(long))
            {
                return data.Int64As<T>();
            }
            else if (typeof(T) == typeof(bool) && dataType == typeof(bool))
            {
                return data.BooleanAs<T>();
            }
            else if (typeof(T) == typeof(double) && dataType == typeof(double))
            {
                return data.DoubleAs<T>();
            }
            else if (typeof(T) == typeof(float) && dataType == typeof(float))
            {
                return data.SingleAs<T>();
            }
            else if (typeof(T) == typeof(Guid) && dataType == typeof(Guid))
            {
                return (T)(object)data.Guid;
            }
            else if (typeof(T) == typeof(decimal) && dataType == typeof(decimal))
            {
                return (T)(object)data.Decimal;
            }
            else if (typeof(T) == typeof(DateTimeOffset) && dataType == typeof(DateTimeOffset))
            {
                return (T)(object)data.DateTimeOffset;
            }
            else if (typeof(T) == typeof(DateTime) && dataType == typeof(DateTime))
            {
                return (T)(object)data.DateTime;
            }
            else if (typeof(T) == typeof(DateOnly) && dataType == typeof(DateTime))
            {
                return (T)(object)data.DateOnly;
            }
            else if (typeof(T) == typeof(TimeOnly) && dataType == typeof(TimeOnly))
            {
                return (T)(object)data.TimeOnly;
            }
            else if (typeof(T) == typeof(SqlVector<float>))
            {
                MetaType metaType = metaData.MetaType;
                if (metaType.SqlDbType != SqlDbTypeExtensions.Vector)
                {
                    throw SQL.VectorNotSupportedOnColumnType(metaData.column);
                }
                return (T)(object)data.GetSqlVector<float>();
            }
            #if NET
            else if (typeof(T) == typeof(SqlVector<Half>))
            {
                MetaType metaType = metaData.MetaType;
                if (metaType.SqlDbType != SqlDbTypeExtensions.Vector)
                {
                    throw SQL.VectorNotSupportedOnColumnType(metaData.column);
                }
                return (T)(object)data.GetSqlVector<Half>();
            }
            #endif
            else if (typeof(T) == typeof(XmlReader))
            {
                // XmlReader only allowed on XML types
                if (metaData.MetaType.SqlDbType != SqlDbType.Xml)
                {
                    throw SQL.XmlReaderNotSupportOnColumnType(metaData.column);
                }

                if (IsCommandBehavior(CommandBehavior.SequentialAccess))
                {
                    // Wrap the sequential stream in an XmlReader
                    _currentStream = new SqlSequentialStream(this, metaData.Ordinal);
                    _lastColumnWithDataChunkRead = metaData.Ordinal;
                    return (T)(object)SqlTypeWorkarounds.SqlXmlCreateSqlXmlReader(_currentStream, closeInput: true, async: isAsync);
                }
                else
                {
                    if (data.IsNull)
                    {
                        // A 'null' stream
                        return (T)(object)SqlTypeWorkarounds.SqlXmlCreateSqlXmlReader(new MemoryStream(Array.Empty<byte>(), writable: false), closeInput: true, async: isAsync);
                    }
                    else
                    {
                        // Grab already read data
                        return (T)(object)data.SqlXml.CreateReader();
                    }
                }
            }
            else if (typeof(T) == typeof(TextReader))
            {
                // Xml type is not supported
                MetaType metaType = metaData.MetaType;

                if (
                    (!metaType.IsCharType && metaType.SqlDbType != SqlDbType.Variant) ||
                    (metaType.SqlDbType == SqlDbType.Xml)
                )
                {
                    throw SQL.TextReaderNotSupportOnColumnType(metaData.column);
                }

                // For non-variant types with sequential access, we support proper streaming
                if ((metaType.SqlDbType != SqlDbType.Variant) && IsCommandBehavior(CommandBehavior.SequentialAccess))
                {
                    System.Text.Encoding encoding;
                    if (metaType.SqlDbType == SqlDbTypeExtensions.Json)
                    {
                        encoding = metaData.Encoding ?? System.Text.Encoding.UTF8;
                    }
                    else if (metaType.IsNCharType)
                    {
                        encoding = SqlUnicodeEncoding.SqlUnicodeEncodingInstance;
                    }
                    else
                    {
                        encoding = metaData.Encoding;
                    }

                    _currentTextReader = new SqlSequentialTextReader(this, metaData.Ordinal, encoding);
                    _lastColumnWithDataChunkRead = metaData.Ordinal;
                    return (T)(object)_currentTextReader;
                }
                else
                {
                    string value = data.IsNull ? string.Empty : data.SqlString.Value;
                    return (T)(object)new StringReader(value);
                }

            }
            else if (typeof(T) == typeof(Stream))
            {
                // Stream is only for Binary, Image, VarBinary, Udt, Xml and Timestamp(RowVersion) types
                MetaType metaType = metaData.MetaType;
                if (
                    (!metaType.IsBinType || metaType.SqlDbType == SqlDbType.Timestamp) &&
                    metaType.SqlDbType != SqlDbType.Variant
                )
                {
                    throw SQL.StreamNotSupportOnColumnType(metaData.column);
                }

                if ((metaType.SqlDbType != SqlDbType.Variant) && (IsCommandBehavior(CommandBehavior.SequentialAccess)))
                {
                    _currentStream = new SqlSequentialStream(this, metaData.Ordinal);
                    _lastColumnWithDataChunkRead = metaData.Ordinal;
                    return (T)(object)_currentStream;
                }
                else
                {
                    byte[] value = data.IsNull ? Array.Empty<byte>() : data.SqlBinary.Value;
                    return (T)(object)new MemoryStream(value, writable: false);
                }
            }
            else if (typeof(T) == typeof(byte[]) && metaData.MetaType.SqlDbType == SqlDbTypeExtensions.Json)
            {
                return (T)(object)data.GetJsonBytes();
            }
            else if (typeof(T) == typeof(JsonDocument))
            {
                MetaType metaType = metaData.MetaType;
                if (metaType.SqlDbType != SqlDbTypeExtensions.Json)
                {
                    throw SQL.JsonDocumentNotSupportedOnColumnType(metaData.column);
                }
                JsonDocument document = data.TryGetJsonUtf8Memory(out ReadOnlyMemory<byte> utf8Json)
                    ? JsonDocument.Parse(utf8Json)
                    : JsonDocument.Parse(data.String);
                return (T)(object)document;
            }
            else
            {
                if (typeof(INullable).IsAssignableFrom(typeof(T)))
                {
                    // If its a SQL Type or Nullable UDT
                    object rawValue = GetSqlValueFromSqlBufferInternal(data, metaData);
                    if (typeof(T) == typeof(SqlString))
                    {
                        // Special case: User wants SqlString, but we have a SqlXml
                        // SqlXml can not be typecast into a SqlString, but we need to support SqlString on XML Types - so do a manual conversion
                        SqlXml xmlValue = rawValue as SqlXml;
                        if (xmlValue != null)
                        {
                            if (xmlValue.IsNull)
                            {
                                rawValue = SqlString.Null;
                            }
                            else
                            {
                                rawValue = new SqlString(xmlValue.Value);
                            }
                        }
                    }
                    return (T)rawValue;
                }
                else
                {
                    if (typeof(T) == typeof(string) && metaData.MetaType.SqlDbType == SqlDbTypeExtensions.Vector)
                    {
                        return (T)(object)data.String;
                    }
                    // the requested type is likely to be one that isn't supported so try the cast and
                    // unless there is a null value conversion then feedback the cast exception with
                    // type named to the user so they know what went wrong. Supported types are listed
                    // in the documentation
                    try
                    {
                        return (T)GetValueFromSqlBufferInternal(data, metaData);
                    }
                    catch (InvalidCastException) when (data.IsNull)
                    {
                        // If the value was actually null, then we should throw a SqlNullValue instead
                        throw SQL.SqlNullValue();
                    }

                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetValues/*' />
        public override int GetValues(object[] values)
        {
            SqlStatistics statistics = null;
            bool sequentialAccess = IsCommandBehavior(CommandBehavior.SequentialAccess);

            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                if (values == null)
                {
                    throw ADP.ArgumentNull(nameof(values));
                }

                CheckMetaDataIsReady();
                CheckDataIsReady();

                int copyLen = (values.Length < _metaData.VisibleColumnCount) ? values.Length : _metaData.VisibleColumnCount;
                if (copyLen == 0)
                {
                    return 0;
                }

                int maximumColumn = copyLen - 1;
                int maximumPhysicalColumn = _metaData.GetVisibleColumnIndex(maximumColumn);

                SetTimeout(_defaultTimeoutMilliseconds);

                // Temporarily disable sequential access
                _commandBehavior &= ~CommandBehavior.SequentialAccess;

                // Read in all of the columns in one TryReadColumn call
                TdsOperationStatus result = TryReadColumn(maximumPhysicalColumn, setTimeout: false);
                if (result != TdsOperationStatus.Done)
                {
                    throw SQL.SynchronousCallMayNotPend();
                }

                int prevFieldIndex = -1;
                for (int i = 0; i < copyLen; i++)
                {
                    // Get the usable, TypeSystem-compatible value from the internal buffer
                    int fieldIndex = _metaData.GetVisibleColumnIndex(i);
                    if (sequentialAccess)
                    {
                        for (int hiddenIndex = prevFieldIndex + 1; hiddenIndex < fieldIndex; hiddenIndex++)
                        {
                            _data[hiddenIndex].Clear();
                        }
                    }

                    values[i] = GetValueFromSqlBufferInternal(_data[fieldIndex], _metaData[fieldIndex]);

                    // If this is sequential access, then we need to wipe the internal buffer
                    if ((sequentialAccess) && (i < maximumColumn))
                    {
                        _data[fieldIndex].Clear();
                    }

                    prevFieldIndex = fieldIndex;
                }

                return copyLen;
            }
            finally
            {
                // Restore sequential access
                if (sequentialAccess)
                {
                    _commandBehavior |= CommandBehavior.SequentialAccess;
                }

                SqlStatistics.StopTimer(statistics);
            }
        }


        private TdsOperationStatus TryHasMoreResults(out bool moreResults)
        {
            if (_parser != null)
            {
                bool moreRows;
                TdsOperationStatus result = TryHasMoreRows(out moreRows);
                if (result != TdsOperationStatus.Done)
                {
                    moreResults = false;
                    return result;
                }
                if (moreRows)
                {
                    // When does this happen?  This is only called from NextResult(), which loops until Read() false.
                    moreResults = false;
                    return TdsOperationStatus.Done;
                }

                Debug.Assert(_command != null, "unexpected null command from the data reader!");

                while (_stateObj.HasPendingData)
                {
                    byte token;
                    result = _stateObj.TryPeekByte(out token);
                    if (result != TdsOperationStatus.Done)
                    {
                        moreResults = false;
                        return result;
                    }

                    switch (token)
                    {
                        case TdsEnums.SQLROW:
                        case TdsEnums.SQLNBCROW:
                            // always happens if there is a row following an altrow
                            moreResults = true;
                            return TdsOperationStatus.Done;
                        case TdsEnums.SQLDONE:
                            Debug.Assert(_altRowStatus == ALTROWSTATUS.Done || _altRowStatus == ALTROWSTATUS.Null, "invalid AltRowStatus");
                            _altRowStatus = ALTROWSTATUS.Null;
                            _metaData = null;
                            _altMetaDataSetCollection = null;
                            moreResults = true;
                            return TdsOperationStatus.Done;
                        case TdsEnums.SQLCOLMETADATA:
                            moreResults = true;
                            return TdsOperationStatus.Done;

                        // deprecated
                        case TdsEnums.SQLALTROW:
                            if (_altMetaDataSetCollection == null)
                            {
                                _parser.ThrowCorruptedTdsStream();
                            }

                            if (_altRowStatus == ALTROWSTATUS.Null)
                            {
                                // cache the regular metadata
                                _altMetaDataSetCollection.MetadataSet = _metaData;
                                _metaData = null;
                            }
                            else
                            {
                                Debug.Assert(_altRowStatus == ALTROWSTATUS.Done, "invalid AltRowStatus");
                            }
                            _altRowStatus = ALTROWSTATUS.AltRow;
                            _hasRows = true;
                            moreResults = true;
                            return TdsOperationStatus.Done;
                    }

                    // TryRun() will immediately return if the TdsParser is closed/broken, causing us to enter an infinite loop
                    // Instead, we will throw a closed connection exception
                    if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
                    {
                        throw ADP.ClosedConnectionError();
                    }

                    result = _parser.TryRun(RunBehavior.ReturnImmediately, _command, this, null, _stateObj, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        moreResults = false;
                        return result;
                    }
                }
            }
            moreResults = false;
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryHasMoreRows(out bool moreRows)
        {
            if (_parser != null)
            {
                if (_sharedState._dataReady)
                {
                    moreRows = true;
                    return TdsOperationStatus.Done;
                }

                // NextResult: previous call to NextResult started to process the altrowpackage, can't peek anymore
                // Read: Read prepared for final processing of altrow package, No more Rows until NextResult ...
                // Done: Done processing the altrow, no more rows until NextResult ...
                switch (_altRowStatus)
                {
                    case ALTROWSTATUS.AltRow:
                        moreRows = true;
                        return TdsOperationStatus.Done;
                    case ALTROWSTATUS.Done:
                        moreRows = false;
                        return TdsOperationStatus.Done;
                }
                if (_stateObj.HasPendingData)
                {
                    // Consume error's, info's, done's on HasMoreRows, so user obtains error on Read.
                    byte b;
                    TdsOperationStatus result = _stateObj.TryPeekByte(out b);
                    if (result != TdsOperationStatus.Done)
                    {
                        moreRows = false;
                        return result;
                    }
                    bool ParsedDoneToken = false;

                    while (b == TdsEnums.SQLDONE ||
                            b == TdsEnums.SQLDONEPROC ||
                            b == TdsEnums.SQLDONEINPROC ||
                            !ParsedDoneToken && (
                                b == TdsEnums.SQLSESSIONSTATE ||
                                b == TdsEnums.SQLENVCHANGE ||
                                b == TdsEnums.SQLORDER ||
                                b == TdsEnums.SQLERROR ||
                                b == TdsEnums.SQLINFO))
                    {
                        if (b == TdsEnums.SQLDONE ||
                            b == TdsEnums.SQLDONEPROC ||
                            b == TdsEnums.SQLDONEINPROC)
                        {
                            ParsedDoneToken = true;
                        }

                        // TryRun() will immediately return if the TdsParser is closed/broken, causing us to enter an infinite loop
                        // Instead, we will throw a closed connection exception
                        if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
                        {
                            throw ADP.ClosedConnectionError();
                        }

                        result = _parser.TryRun(RunBehavior.ReturnImmediately, _command, this, null, _stateObj, out _);
                        if (result != TdsOperationStatus.Done)
                        {
                            moreRows = false;
                            return result;
                        }
                        if (_stateObj.HasPendingData)
                        {
                            result = _stateObj.TryPeekByte(out b);
                            if (result != TdsOperationStatus.Done)
                            {
                                moreRows = false;
                                return result;
                            }
                        }
                        else
                        {
                            break;
                        }
                    }

                    // Only return true when we are positioned on a row token.
                    if (IsRowToken(b))
                    {
                        moreRows = true;
                        return TdsOperationStatus.Done;
                    }
                }
            }
            moreRows = false;
            return TdsOperationStatus.Done;
        }

        private bool IsRowToken(byte token)
        {
            return TdsEnums.SQLROW == token || TdsEnums.SQLNBCROW == token;
        }
    }
}
