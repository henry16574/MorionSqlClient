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

        private TdsOperationStatus TryGetBytesInternal(int i, long dataIndex, byte[] buffer, int bufferIndex, int length, out long remaining)
        {
            remaining = 0;
            TdsOperationStatus result;

            int cbytes = 0;
            AssertReaderState(requireData: true, permitAsync: true, columnIndex: i, enforceSequentialAccess: true);

            // sequential reading
            if (IsCommandBehavior(CommandBehavior.SequentialAccess))
            {
                Debug.Assert(!HasActiveStreamOrTextReaderOnColumn(i), "Column has an active Stream or TextReader");

                if (_sharedState._nextColumnHeaderToRead <= i)
                {
                    result = TryReadColumnHeader(i);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                // If data is null, ReadColumnHeader sets the data.IsNull bit.
                if (_data[i] != null && _data[i].IsNull)
                {
                    throw new SqlNullValueException();
                }

                // If there are an unknown (-1) number of bytes left for a PLP, read its size
                if ((-1 == _sharedState._columnDataBytesRemaining) && (_metaData[i].MetaType.IsPlp))
                {
                    ulong left;
                    result = _parser.TryPlpBytesLeft(_stateObj, out left);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    _sharedState._columnDataBytesRemaining = (long)left;
                }

                if (0 == _sharedState._columnDataBytesRemaining)
                {
                    return TdsOperationStatus.Done; // We've read this column to the end
                }

                // if no buffer is passed in, return the number total of bytes, or -1
                if (buffer == null)
                {
                    if (_metaData[i].MetaType.IsPlp)
                    {
                        remaining = (long)_parser.PlpBytesTotalLength(_stateObj);
                        return TdsOperationStatus.Done;
                    }
                    remaining = _sharedState._columnDataBytesRemaining;
                    return TdsOperationStatus.Done;
                }

                if (dataIndex < 0)
                {
                    throw ADP.NegativeParameter(nameof(dataIndex));
                }

                if (dataIndex < _columnDataBytesRead)
                {
                    throw ADP.NonSeqByteAccess(dataIndex, _columnDataBytesRead, nameof(GetBytes));
                }

                // if the dataIndex is not equal to bytes read, then we have to skip bytes
                long cb = dataIndex - _columnDataBytesRead;

                // if dataIndex is outside of the data range, return 0
                if ((cb > _sharedState._columnDataBytesRemaining) && !_metaData[i].MetaType.IsPlp)
                {
                    return TdsOperationStatus.Done;
                }

                // if bad buffer index, throw
                if (bufferIndex < 0 || bufferIndex >= buffer.Length)
                {
                    throw ADP.InvalidDestinationBufferIndex(buffer.Length, bufferIndex, nameof(bufferIndex));
                }

                // if there is not enough room in the buffer for data
                if (length + bufferIndex > buffer.Length)
                {
                    throw ADP.InvalidBufferSizeOrIndex(length, bufferIndex);
                }

                if (length < 0)
                {
                    throw ADP.InvalidDataLength(length);
                }

                // Skip if needed
                if (cb > 0)
                {
                    if (_metaData[i].MetaType.IsPlp)
                    {
                        ulong skipped;
                        result = _parser.TrySkipPlpValue((ulong)cb, _stateObj, out skipped);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        _columnDataBytesRead += (long)skipped;
                    }
                    else
                    {
                        result = _stateObj.TrySkipLongBytes(cb);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        _columnDataBytesRead += cb;
                        _sharedState._columnDataBytesRemaining -= cb;
                    }
                }

                int bytesRead;
                result = TryGetBytesInternalSequential(i, buffer, bufferIndex, length, out bytesRead);
                remaining = (int)bytesRead;
                return result;
            }

            // random access now!
            // note that since we are caching in an array, and arrays aren't 64 bit ready yet,
            // we need can cast to int if the dataIndex is in range
            if (dataIndex < 0)
            {
                throw ADP.NegativeParameter(nameof(dataIndex));
            }

            if (dataIndex > int.MaxValue)
            {
                throw ADP.InvalidSourceBufferIndex(cbytes, dataIndex, nameof(dataIndex));
            }

            int ndataIndex = (int)dataIndex;
            ReadOnlySpan<byte> dataSpan;

            result = TryReadColumn(i, setTimeout: false, allowPartiallyReadColumn: true);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (_data[i].IsNull)
            {
                throw new SqlNullValueException();
            }

            // WebData 99342 - in the non-sequential case, we need to support
            //                 the use of GetBytes on string data columns, but
            //                 GetSqlBinary isn't supposed to.
            MetaType metaType = _metaData[i].MetaType;
            if (metaType.IsBinType)
            {
                dataSpan = _data[i].ByteArrayInternal;
            }
            else
            {
                Debug.Assert(metaType.IsLong, "non long type?");
                Debug.Assert(metaType.IsCharType, "non-char type?");

                if (metaType.SqlDbType == SqlDbTypeExtensions.Json)
                {
                    if (!_data[i].TryGetJsonUtf8Span(out dataSpan))
                    {
                        dataSpan = _data[i].GetJsonBytes();
                    }
                }
                else if (metaType.IsNCharType)
                {
                    dataSpan = Encoding.Unicode.GetBytes(_data[i].String);
                }
                else
                {
                    Encoding encoding = _metaData[i].Encoding ?? _parser?._defaultEncoding ?? Encoding.UTF8;
                    dataSpan = encoding.GetBytes(_data[i].String);
                }
            }

            int totalBytes = dataSpan.Length;
            cbytes = totalBytes;

            // if no buffer is passed in, return the number of bytes we have
            if (buffer == null)
            {
                remaining = cbytes;
                return TdsOperationStatus.Done;
            }

            // if dataIndex is outside of data range, return 0
            if (ndataIndex < 0 || ndataIndex >= cbytes)
            {
                return TdsOperationStatus.Done;
            }
            try
            {
                if (ndataIndex < cbytes)
                {
                    // help the user out in the case where there's less data than requested
                    if (((long)ndataIndex + length) > cbytes)
                    {
                        cbytes = cbytes - ndataIndex;
                    }
                    else
                    {
                        cbytes = length;
                    }
                }

                dataSpan.Slice(ndataIndex, cbytes).CopyTo(buffer.AsSpan(bufferIndex, cbytes));
            }
            catch (Exception e) when (ADP.IsCatchableExceptionType(e))
            {
                cbytes = totalBytes;

                if (length < 0)
                {
                    throw ADP.InvalidDataLength(length);
                }

                // if bad buffer index, throw
                if (bufferIndex < 0 || bufferIndex >= buffer.Length)
                {
                    throw ADP.InvalidDestinationBufferIndex(buffer.Length, bufferIndex, nameof(bufferIndex));
                }

                // if there is not enough room in the buffer for data
                if (cbytes + bufferIndex > buffer.Length)
                {
                    throw ADP.InvalidBufferSizeOrIndex(cbytes, bufferIndex);
                }

                throw;
            }

            remaining = cbytes;
            return TdsOperationStatus.Done;
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        internal int GetBytesInternalSequential(int i, byte[] buffer, int index, int length, long? timeoutMilliseconds = null)
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            int value;
            SqlStatistics statistics = null;
            Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                SetTimeout(timeoutMilliseconds ?? _defaultTimeoutMilliseconds);

                TdsOperationStatus result = TryReadColumnHeader(i);
                if (result != TdsOperationStatus.Done)
                {
                    throw SQL.SynchronousCallMayNotPend();
                }

                result = TryGetBytesInternalSequential(i, buffer, index, length, out value);
                if (result != TdsOperationStatus.Done)
                {
                    throw SQL.SynchronousCallMayNotPend();
                }
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }

            return value;
        }

        // This is meant to be called from other internal methods once we are at the column to read
        // NOTE: This method must be retriable WITHOUT replaying a snapshot
        // Every time you call this method increment the index and decrease length by the value of bytesRead
        internal TdsOperationStatus TryGetBytesInternalSequential(int i, byte[] buffer, int index, int length, out int bytesRead)
        {
            AssertReaderState(requireData: true, permitAsync: true, columnIndex: i, enforceSequentialAccess: true);
            Debug.Assert(_sharedState._nextColumnHeaderToRead == i + 1 && _sharedState._nextColumnDataToRead == i, "Non sequential access");
            Debug.Assert(buffer != null, "Null buffer");
            Debug.Assert(index >= 0, "Invalid index");
            Debug.Assert(length >= 0, "Invalid length");
            Debug.Assert(index + length <= buffer.Length, "Buffer too small");

            bytesRead = 0;
            TdsOperationStatus result;

            if ((_sharedState._columnDataBytesRemaining == 0) || (length == 0))
            {
                // No data left or nothing requested, return 0
                bytesRead = 0;
                return TdsOperationStatus.Done;
            }
            else
            {
                // if plp columns, do partial reads. Don't read the entire value in one shot.
                if (_metaData[i].MetaType.IsPlp)
                {
                    // Read in data
                    result = _stateObj.TryReadPlpBytes(ref buffer, index, length, out bytesRead);
                    _columnDataBytesRead += bytesRead;
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    // Query for number of bytes left
                    ulong left;
                    result = _parser.TryPlpBytesLeft(_stateObj, out left);
                    if (result != TdsOperationStatus.Done)
                    {
                        _sharedState._columnDataBytesRemaining = -1;
                        return result;
                    }
                    _sharedState._columnDataBytesRemaining = (long)left;
                    return TdsOperationStatus.Done;
                }
                else
                {
                    // Read data (not exceeding the total amount of data available)
                    int bytesToRead = (int)Math.Min((long)length, _sharedState._columnDataBytesRemaining);
                    result = _stateObj.TryReadByteArray(buffer.AsSpan(index), bytesToRead, out bytesRead);
                    _columnDataBytesRead += bytesRead;
                    _sharedState._columnDataBytesRemaining -= bytesRead;
                    return result;
                }
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetTextReader/*' />
        public override TextReader GetTextReader(int i)
        {
            CheckDataIsReady(columnIndex: i);

            // Xml type is not supported
            MetaType mt = _metaData[i].MetaType;

            Debug.Assert(mt != null, @"mt should not be null.");

            if (((!mt.IsCharType) && (mt.SqlDbType != SqlDbType.Variant)) || (mt.SqlDbType == SqlDbType.Xml))
            {
                throw SQL.TextReaderNotSupportOnColumnType(_metaData[i].column);
            }

            // For non-variant types with sequential access, we support proper streaming
            if ((mt.SqlDbType != SqlDbType.Variant) && (IsCommandBehavior(CommandBehavior.SequentialAccess)))
            {
                System.Text.Encoding encoding;
                if (mt.SqlDbType == SqlDbTypeExtensions.Json)
                {
                    encoding = _metaData[i].Encoding ?? System.Text.Encoding.UTF8;
                }
                else if (mt.IsNCharType)
                {
                    // NChar types always use unicode
                    encoding = SqlUnicodeEncoding.SqlUnicodeEncodingInstance;
                }
                else
                {
                    encoding = _metaData[i].Encoding;
                }
                _currentTextReader = new SqlSequentialTextReader(this, i, encoding);
                _lastColumnWithDataChunkRead = i;
                return _currentTextReader;
            }
            else
            {
                // Need to call ReadColumn, since we want to access the internal data structures (i.e. SqlString) rather than calling anther Get*() method
                ReadColumn(i);

                string data;
                if (_data[i].IsNull)
                {
                    // A 'null' stream
                    data = string.Empty;
                }
                else
                {
                    // Grab already read data
                    data = _data[i].SqlString.Value;
                }

                // We've already read the data, so just wrap it in a StringReader
                return new StringReader(data);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetChar/*' />
        [EditorBrowsable(EditorBrowsableState.Never)]
        public override char GetChar(int i)
        {
            throw ADP.NotSupported();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetChars/*' />
        public override long GetChars(int i, long dataIndex, char[] buffer, int bufferIndex, int length)
        {
            SqlStatistics statistics = null;

            CheckMetaDataIsReady(columnIndex: i);

            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            MetaType mt = _metaData[i].MetaType;

            Debug.Assert(mt != null, "mt should not be null.");

            SqlDbType sqlDbType = _metaData[i].DbType;

            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                SetTimeout(_defaultTimeoutMilliseconds);
                if ((mt.IsPlp) &&
                    (IsCommandBehavior(CommandBehavior.SequentialAccess)))
                {
                    if (length < 0)
                    {
                        throw ADP.InvalidDataLength(length);
                    }

                    // if bad buffer index, throw
                    if ((bufferIndex < 0) || (buffer != null && bufferIndex >= buffer.Length))
                    {
                        throw ADP.InvalidDestinationBufferIndex(buffer?.Length ?? 0, bufferIndex, nameof(bufferIndex));
                    }

                    // if there is not enough room in the buffer for data
                    if (buffer != null && (length + bufferIndex > buffer.Length))
                    {
                        throw ADP.InvalidBufferSizeOrIndex(length, bufferIndex);
                    }
                    long charsRead = 0;
                    if (sqlDbType == SqlDbType.Xml)
                    {
                        try
                        {
                            CheckDataIsReady(columnIndex: i, allowPartiallyReadColumn: true);
                        }
                        catch (Exception ex) when (ADP.IsCatchableExceptionType(ex))
                        {
                            // We need to wrap all exceptions inside a TargetInvocationException to simulate calling CreateSqlReader via MethodInfo.Invoke
                            throw new TargetInvocationException(ex);
                        }
                        charsRead = GetStreamingXmlChars(i, dataIndex, buffer, bufferIndex, length);
                    }
                    else
                    {
                        CheckDataIsReady(columnIndex: i, allowPartiallyReadColumn: true);
                        charsRead = GetCharsFromPlpData(i, dataIndex, buffer, bufferIndex, length);
                    }
                    _lastColumnWithDataChunkRead = i;
                    return charsRead;
                }

                // Did we start reading this value yet?
                if ((_sharedState._nextColumnDataToRead == (i + 1)) && (_sharedState._nextColumnHeaderToRead == (i + 1)) && (_columnDataChars != null) && (IsCommandBehavior(CommandBehavior.SequentialAccess)) && (dataIndex < _columnDataCharsRead))
                {
                    // Don't allow re-read of same chars in sequential access mode
                    throw ADP.NonSeqByteAccess(dataIndex, _columnDataCharsRead, nameof(GetChars));
                }

                if (_columnDataCharsIndex != i)
                {
                    // if the object doesn't contain a char[] then the user will get an exception
                    string s = GetSqlString(i).Value;

                    _columnDataChars = s.ToCharArray();
                    _columnDataCharsRead = 0;
                    _columnDataCharsIndex = i;
                }

                int cchars = _columnDataChars.Length;

                // note that since we are caching in an array, and arrays aren't 64 bit ready yet,
                // we need can cast to int if the dataIndex is in range
                if (dataIndex > int.MaxValue)
                {
                    throw ADP.InvalidSourceBufferIndex(cchars, dataIndex, nameof(dataIndex));
                }
                int ndataIndex = (int)dataIndex;

                // if no buffer is passed in, return the number of characters we have
                if (buffer == null)
                {
                    return cchars;
                }

                // if dataIndex outside of data range, return 0
                if (ndataIndex < 0 || ndataIndex >= cchars)
                {
                    return 0;
                }

                try
                {
                    if (ndataIndex < cchars)
                    {
                        // help the user out in the case where there's less data than requested
                        if ((ndataIndex + length) > cchars)
                        {
                            cchars = cchars - ndataIndex;
                        }
                        else
                        {
                            cchars = length;
                        }
                    }

                    Array.Copy(_columnDataChars, ndataIndex, buffer, bufferIndex, cchars);
                    _columnDataCharsRead += cchars;
                }
                catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                {
                    cchars = _columnDataChars.Length;

                    if (length < 0)
                    {
                        throw ADP.InvalidDataLength(length);
                    }

                    // if bad buffer index, throw
                    if (bufferIndex < 0 || bufferIndex >= buffer.Length)
                    {
                        throw ADP.InvalidDestinationBufferIndex(buffer.Length, bufferIndex, nameof(bufferIndex));
                    }

                    // if there is not enough room in the buffer for data
                    if (cchars + bufferIndex > buffer.Length)
                    {
                        throw ADP.InvalidBufferSizeOrIndex(cchars, bufferIndex);
                    }

                    throw;
                }

                return cchars;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        private long GetCharsFromPlpData(int i, long dataIndex, char[] buffer, int bufferIndex, int length)
        {
            long cch;

            AssertReaderState(requireData: true, permitAsync: false, columnIndex: i, enforceSequentialAccess: true);
            Debug.Assert(!HasActiveStreamOrTextReaderOnColumn(i), "Column has active Stream or TextReader");
            // don't allow get bytes on non-long or non-binary columns
            Debug.Assert(_metaData[i].MetaType.IsPlp, "GetCharsFromPlpData called on a non-plp column!");
            // Must be sequential reading
            Debug.Assert(IsCommandBehavior(CommandBehavior.SequentialAccess), "GetCharsFromPlpData called for non-Sequential access");

            if (!_metaData[i].MetaType.IsCharType)
            {
                throw SQL.NonCharColumn(_metaData[i].column);
            }

            if (_sharedState._nextColumnHeaderToRead <= i)
            {
                ReadColumnHeader(i);
            }

            // If data is null, ReadColumnHeader sets the data.IsNull bit.
            if (_data[i] != null && _data[i].IsNull)
            {
                throw new SqlNullValueException();
            }

            if (dataIndex < _columnDataCharsRead)
            {
                // Don't allow re-read of same chars in sequential access mode
                throw ADP.NonSeqByteAccess(dataIndex, _columnDataCharsRead, nameof(GetChars));
            }

            // If we start reading the new column, either dataIndex is 0 or
            // _columnDataCharsRead is 0 and dataIndex > _columnDataCharsRead is true below.
            // In both cases we will clean decoder
            if (dataIndex == 0)
            {
                _stateObj.ResetPlpDecoderState();
            }

            bool isUnicode = _metaData[i].MetaType.IsNCharType;

            // If there are an unknown (-1) number of bytes left for a PLP, read its size
            if (-1 == _sharedState._columnDataBytesRemaining)
            {
                _sharedState._columnDataBytesRemaining = (long)_parser.PlpBytesLeft(_stateObj);
            }

            if (0 == _sharedState._columnDataBytesRemaining && (isUnicode || !_stateObj.HasPlpPendingCharsOrBytes))
            {
                _stateObj.ResetPlpDecoderState();
                return 0; // We've read this column to the end
            }

            // if no buffer is passed in, return the total number of characters or -1
            if (buffer == null)
            {
                cch = (long)_parser.PlpBytesTotalLength(_stateObj);
                return (isUnicode && (cch > 0)) ? cch >> 1 : cch;
            }
            if (dataIndex > _columnDataCharsRead)
            {
                // Skip chars
                if (!isUnicode && _stateObj._plpPendingChar >= 0)
                {
                    _stateObj._plpPendingChar = -1;
                    _columnDataCharsRead++;
                }

                if (dataIndex > _columnDataCharsRead)
                {
                    // Clean decoder state: we do not reset it, but destroy to ensure
                    // that we do not start decoding the column with decoder from the old one
                    _stateObj.ResetPlpDecoderState();
                    cch = dataIndex - _columnDataCharsRead;
                    cch = isUnicode ? (cch << 1) : cch;
                    cch = (long)_parser.SkipPlpValue((ulong)(cch), _stateObj);
                    _columnDataBytesRead += cch;
                    _columnDataCharsRead += (isUnicode && (cch > 0)) ? cch >> 1 : cch;
                }
            }
            cch = length;

            if (isUnicode)
            {
                cch = (long)_parser.ReadPlpUnicodeChars(ref buffer, bufferIndex, length, _stateObj);
                _columnDataBytesRead += (cch << 1);
            }
            else
            {
                cch = (long)_parser.ReadPlpAnsiChars(ref buffer, bufferIndex, length, _metaData[i], _stateObj);
                _columnDataBytesRead += cch << 1;
            }
            _columnDataCharsRead += cch;
            _sharedState._columnDataBytesRemaining = (long)_parser.PlpBytesLeft(_stateObj);
            return cch;
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        internal long GetStreamingXmlChars(int i, long dataIndex, char[] buffer, int bufferIndex, int length)
        {
            SqlStreamingXml localSXml = null;
            if ((_streamingXml != null) && (_streamingXml.ColumnOrdinal != i))
            {
                _streamingXml.Close();
                _streamingXml = null;
            }
            if (_streamingXml == null)
            {
                localSXml = new SqlStreamingXml(i, this);
            }
            else
            {
                localSXml = _streamingXml;
            }
            long cnt = localSXml.GetChars(dataIndex, buffer, bufferIndex, length);
            if (_streamingXml == null)
            {
                // Data is read through GetBytesInternal which may dispose _streamingXml if it has to advance the column ordinal.
                // Therefore save the new SqlStreamingXml class after the read succeeds.
                _streamingXml = localSXml;
            }
            return cnt;
        }


        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetDateTime/*' />
        public override DateTime GetDateTime(int i)
        {
            ReadColumn(i);
            return _data[i].DateTime;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetDecimal/*' />
        public override decimal GetDecimal(int i)
        {
            ReadColumn(i);
            return _data[i].Decimal;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetDouble/*' />
        public override double GetDouble(int i)
        {
            ReadColumn(i);
            return _data[i].Double;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetFloat/*' />
        public override float GetFloat(int i)
        {
            ReadColumn(i);
            return _data[i].Single;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetGuid/*' />
        public override Guid GetGuid(int i)
        {
            ReadColumn(i);
            return _data[i].Guid;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetInt16/*' />
        public override short GetInt16(int i)
        {
            ReadColumn(i);
            return _data[i].Int16;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetInt32/*' />
        public override int GetInt32(int i)
        {
            ReadColumn(i);
            return _data[i].Int32;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetInt64/*' />
        public override long GetInt64(int i)
        {
            ReadColumn(i);
            return _data[i].Int64;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlBoolean/*' />
        public virtual SqlBoolean GetSqlBoolean(int i)
        {
            ReadColumn(i);
            return _data[i].SqlBoolean;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlBinary/*' />
        public virtual SqlBinary GetSqlBinary(int i)
        {
            ReadColumn(i, setTimeout: true, allowPartiallyReadColumn: true);
            return _data[i].SqlBinary;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlByte/*' />
        public virtual SqlByte GetSqlByte(int i)
        {
            ReadColumn(i);
            return _data[i].SqlByte;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlBytes/*' />
        public virtual SqlBytes GetSqlBytes(int i)
        {
            ReadColumn(i);
            SqlBinary data = _data[i].SqlBinary;
            return new SqlBytes(data);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlChars/*' />
        public virtual SqlChars GetSqlChars(int i)
        {
            ReadColumn(i);
            return new SqlChars(_data[i].SqlString);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlDateTime/*' />
        public virtual SqlDateTime GetSqlDateTime(int i)
        {
            ReadColumn(i);
            return _data[i].SqlDateTime;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlDecimal/*' />
        public virtual SqlDecimal GetSqlDecimal(int i)
        {
            ReadColumn(i);
            return _data[i].SqlDecimal;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlGuid/*' />
        public virtual SqlGuid GetSqlGuid(int i)
        {
            ReadColumn(i);
            return _data[i].SqlGuid;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlDouble/*' />
        public virtual SqlDouble GetSqlDouble(int i)
        {
            ReadColumn(i);
            return _data[i].SqlDouble;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlInt16/*' />
        public virtual SqlInt16 GetSqlInt16(int i)
        {
            ReadColumn(i);
            return _data[i].SqlInt16;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetSqlInt32/*' />
        public virtual SqlInt32 GetSqlInt32(int i)
        {
            ReadColumn(i);
            return _data[i].SqlInt32;
        }
    }
}
