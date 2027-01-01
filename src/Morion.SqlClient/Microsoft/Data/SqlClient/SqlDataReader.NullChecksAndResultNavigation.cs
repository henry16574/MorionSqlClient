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

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/IsDBNull/*' />
        public override bool IsDBNull(int i)
        {
            CheckHeaderIsReady(columnIndex: i);

            SetTimeout(_defaultTimeoutMilliseconds);

            ReadColumnHeader(i);    // header data only

            return _data[i].IsNull;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/IsCommandBehavior/*' />
        protected internal bool IsCommandBehavior(CommandBehavior condition)
        {
            return (condition == (condition & _commandBehavior));
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/NextResult/*' />
        public override bool NextResult()
        {
            if (_currentTask != null)
            {
                throw SQL.PendingBeginXXXExists();
            }

            bool more;

            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryNextResult(out more);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return more;
        }

        // recordset is automatically positioned on the first result set
        private TdsOperationStatus TryNextResult(out bool more)
        {
            TdsOperationStatus result;
            SqlStatistics statistics = null;
            using (SqlClientEventScope.Create("SqlDataReader.NextResult | API | Object Id {0}", ObjectID))
            {
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    SetTimeout(_defaultTimeoutMilliseconds);

                    if (IsClosed)
                    {
                        throw ADP.DataReaderClosed(nameof(NextResult));
                    }
                    _fastReadPendingRowBuffer = false;
                    _fieldNameLookup = null;

                    bool success = false; // WebData 100390
                    _hasRows = false; // reset HasRows

                    // if we are specifically only processing a single result, then read all the results off the wire and detach
                    if (IsCommandBehavior(CommandBehavior.SingleResult))
                    {
                        result = TryCloseInternal(closeReader: false);
                        if (result != TdsOperationStatus.Done)
                        {
                            more = false;
                            return result;
                        }

                        // In the case of not closing the reader, null out the metadata AFTER
                        // CloseInternal finishes - since CloseInternal may go to the wire
                        // and use the metadata.
                        ClearMetaData();
                        more = success;
                        return TdsOperationStatus.Done;
                    }

                    if (_parser != null)
                    {
                        // if there are more rows, then skip them, the user wants the next result
                        bool moreRows = true;
                        while (moreRows)
                        {
                            result = TryReadInternal(false, out moreRows);
                            if (result != TdsOperationStatus.Done)
                            {
                                // don't reset set the timeout value
                                more = false;
                                return result;
                            }

                            if (moreRows && _snapshot != null && _stateObj != null && !_stateObj._syncOverAsync && _stateObj.CanAdvanceSnapshot())
                            {
                                if (Connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                                {
                                    sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(_snapshot);
                                }
                                _snapshot = null;
                                PrepareAsyncInvocation(useSnapshot: true);
                            }
                        }
                    }

                    // we may be done, so continue only if we have not detached ourselves from the parser
                    if (_parser != null)
                    {
                        bool moreResults;
                        result = TryHasMoreResults(out moreResults);
                        if (result != TdsOperationStatus.Done)
                        {
                            more = false;
                            return result;
                        }
                        if (moreResults)
                        {
                            _metaDataConsumed = false;
                            _browseModeInfoConsumed = false;

                            switch (_altRowStatus)
                            {
                                case ALTROWSTATUS.AltRow:
                                    if (_altMetaDataSetCollection == null)
                                    {
                                        _parser.ThrowCorruptedTdsStream();
                                    }

                                    int altRowId;
                                    result = _parser.TryGetAltRowId(_stateObj, out altRowId);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        more = false;
                                        return result;
                                    }
                                    TdsColumnMetadataToken altMetaDataSet = _altMetaDataSetCollection.GetAltMetadata(altRowId);
                                    if (altMetaDataSet == null)
                                    {
                                        _parser.ThrowCorruptedTdsStream();
                                    }
                                    _metaData = altMetaDataSet;
                                    break;
                                case ALTROWSTATUS.Done:
                                    // restore the row-metaData
                                    _metaData = _altMetaDataSetCollection.MetadataSet;
                                    Debug.Assert(_altRowStatus == ALTROWSTATUS.Done, "invalid AltRowStatus");
                                    _altRowStatus = ALTROWSTATUS.Null;
                                    break;
                                default:
                                    result = TryConsumeMetaData();
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        more = false;
                                        return result;
                                    }
                                    if (_metaData == null)
                                    {
                                        more = false;
                                        return TdsOperationStatus.Done;
                                    }
                                    break;
                            }

                            success = true;
                        }
                        else
                        {
                            // detach the parser from this reader now
                            result = TryCloseInternal(closeReader: false);
                            if (result != TdsOperationStatus.Done)
                            {
                                more = false;
                                return result;
                            }

                            // In the case of not closing the reader, null out the metadata AFTER
                            // CloseInternal finishes - since CloseInternal may go to the wire
                            // and use the metadata.
                            result = TrySetMetaData(null, false);
                            if (result != TdsOperationStatus.Done)
                            {
                                more = false;
                                return result;
                            }
                        }
                    }
                    else
                    {
                        // Clear state in case of Read calling CloseInternal() then user calls NextResult()
                        // and the case where the Read() above will do essentially the same thing.
                        ClearMetaData();
                    }

                    more = success;
                    return TdsOperationStatus.Done;
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/Read/*' />
        // user must call Read() to position on the first row
        public override bool Read()
        {
            if (_currentTask != null)
            {
                throw SQL.PendingBeginXXXExists();
            }

            if (_fastReadPendingRowBuffer)
            {
                _fastReadPendingRowBuffer = false;
                if (!_isClosed && _metaData != null && _sharedState != null && _sharedState._dataReady)
                {
                    if (!IsCommandBehavior(CommandBehavior.SequentialAccess))
                    {
                        SetTimeout(_defaultTimeoutMilliseconds);
                        if (TryReadColumn(_metaData.Length - 1, setTimeout: false) != TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                    return true;
                }
            }

            bool more;

            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadInternal(true, out more);

            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return more;
        }

        // user must call Read() to position on the first row
        private TdsOperationStatus TryReadInternal(bool setTimeout, out bool more)
        {
            SqlStatistics statistics = null;
            using (SqlClientEventScope.Create("SqlDataReader.TryReadInternal | API | Object Id {0}", ObjectID))
            {
                try
                {
                    TdsOperationStatus result;
                    statistics = SqlStatistics.StartTimer(Statistics);

                    if (_parser != null)
                    {
                        if (setTimeout)
                        {
                            SetTimeout(_defaultTimeoutMilliseconds);
                        }
                        if (_sharedState._dataReady)
                        {
                            result = TryCleanPartialRead();
                            if (result != TdsOperationStatus.Done)
                            {
                                more = false;
                                return result;
                            }
                        }

                        // clear out our buffers
                        SqlBuffer.Clear(_data);

                        _sharedState._nextColumnHeaderToRead = 0;
                        _sharedState._nextColumnDataToRead = 0;
                        _sharedState._columnDataBytesRemaining = -1; // unknown
                        _lastColumnWithDataChunkRead = -1;
                        _stateObj?.ResetPlpDecoderState();

                        if (!_haltRead)
                        {
                            bool moreRows;
                            result = TryHasMoreRows(out moreRows);
                            if (result != TdsOperationStatus.Done)
                            {
                                more = false;
                                return result;
                            }
                            if (moreRows)
                            {
                                // read the row from the backend (unless it's an altrow were the marker is already inside the altrow ...)
                                while (_stateObj.HasPendingData)
                                {
                                    if (_altRowStatus != ALTROWSTATUS.AltRow)
                                    {
                                        // if this is an ordinary row we let the run method consume the ROW token
                                        result = _parser.TryRun(RunBehavior.ReturnImmediately, _command, this, null, _stateObj, out _sharedState._dataReady);
                                        if (result != TdsOperationStatus.Done)
                                        {
                                            more = false;
                                            return result;
                                        }
                                        if (_sharedState._dataReady)
                                        {
                                            break;
                                        }
                                    }
                                    else
                                    {
                                        // ALTROW token and AltrowId are already consumed ...
                                        Debug.Assert(_altRowStatus == ALTROWSTATUS.AltRow, "invalid AltRowStatus");
                                        _altRowStatus = ALTROWSTATUS.Done;
                                        _sharedState._dataReady = true;
                                        break;
                                    }
                                }
                                if (_sharedState._dataReady)
                                {
                                    _haltRead = IsCommandBehavior(CommandBehavior.SingleRow);
                                    more = true;
                                    return TdsOperationStatus.Done;
                                }
                            }

                            if (!_stateObj.HasPendingData)
                            {
                                result = TryCloseInternal(closeReader: false);
                                if (result != TdsOperationStatus.Done)
                                {
                                    more = false;
                                    return result;
                                }
                            }
                        }
                        else
                        {
                            // if we did not get a row and halt is true, clean off rows of result
                            // success must be false - or else we could have just read off row and set
                            // halt to true
                            bool moreRows;
                            result = TryHasMoreRows(out moreRows);
                            if (result != TdsOperationStatus.Done)
                            {
                                more = false;
                                return result;
                            }
                            while (moreRows)
                            {
                                // if we are in SingleRow mode, and we've read the first row,
                                // read the rest of the rows, if any
                                while (_stateObj.HasPendingData && !_sharedState._dataReady)
                                {
                                    result = _parser.TryRun(RunBehavior.ReturnImmediately, _command, this, null, _stateObj, out _sharedState._dataReady);
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        more = false;
                                        return result;
                                    }
                                }

                                if (_sharedState._dataReady)
                                {
                                    result = TryCleanPartialRead();
                                    if (result != TdsOperationStatus.Done)
                                    {
                                        more = false;
                                        return result;
                                    }
                                }

                                // clear out our buffers
                                SqlBuffer.Clear(_data);

                                _sharedState._nextColumnHeaderToRead = 0;

                                result = TryHasMoreRows(out moreRows);
                                if (result != TdsOperationStatus.Done)
                                {
                                    more = false;
                                    return result;
                                }
                            }

                            // reset haltRead
                            _haltRead = false;
                        }
                    }
                    else if (IsClosed)
                    {
                        throw ADP.DataReaderClosed(nameof(Read));
                    }
                    more = false;

#if DEBUG
                    if ((!_sharedState._dataReady) && (_stateObj.HasPendingData))
                    {
                        byte token;
                        result = _stateObj.TryPeekByte(out token);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        Debug.Assert(TdsParser.IsValidTdsToken(token), $"DataReady is false, but next token is invalid: {token,-2:X2}");
                    }
#endif

                    return TdsOperationStatus.Done;
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        private void ReadColumn(int i, bool setTimeout = true, bool allowPartiallyReadColumn = false)
        {
            if (_currentTask != null)
            {
                throw ADP.AsyncOperationPending();
            }

            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadColumn(i, setTimeout, allowPartiallyReadColumn);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
        }

        private TdsOperationStatus TryReadColumn(int i, bool setTimeout, bool allowPartiallyReadColumn = false, bool forStreaming = false)
        {
            CheckDataIsReady(columnIndex: i, permitAsync: true, allowPartiallyReadColumn: allowPartiallyReadColumn, methodName: null);

            Debug.Assert(_sharedState._nextColumnHeaderToRead <= _metaData.Length, "_sharedState._nextColumnHeaderToRead too large");
            Debug.Assert(_sharedState._nextColumnDataToRead <= _metaData.Length, "_sharedState._nextColumnDataToRead too large");

            if (setTimeout)
            {
                SetTimeout(_defaultTimeoutMilliseconds);
            }

            TdsOperationStatus result = TryReadColumnInternal(i, readHeaderOnly: false, forStreaming: forStreaming);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            Debug.Assert(_data[i] != null, " data buffer is null?");
            // @TODO: CER Exception Handling was removed here (see GH#3581)

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadColumnData()
        {
            // If we've already read the value (because it was NULL) we don't
            // bother to read here.
            if (!_data[_sharedState._nextColumnDataToRead].IsNull)
            {
                TdsColumnMetadata columnMetaData = _metaData[_sharedState._nextColumnDataToRead];

                TdsOperationStatus result = _parser.TryReadSqlValue(_data[_sharedState._nextColumnDataToRead], columnMetaData, (int)_sharedState._columnDataBytesRemaining, _stateObj,
                    columnMetaData.column, _command, reader: this, columnOrdinal: _sharedState._nextColumnDataToRead);
                if (result != TdsOperationStatus.Done)
                {
                    // will read UDTs as VARBINARY.
                    return result;
                }
                _sharedState._columnDataBytesRemaining = 0;
            }
            _sharedState._nextColumnDataToRead++;
            return TdsOperationStatus.Done;
        }

        private void ReadColumnHeader(int i)
        {
            Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadColumnHeader(i);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
        }

        private TdsOperationStatus TryReadColumnHeader(int i)
        {
            if (!_sharedState._dataReady)
            {
                throw SQL.InvalidRead();
            }

            return TryReadColumnInternal(i, readHeaderOnly: true);
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        internal TdsOperationStatus TryReadColumnInternal(int i, bool readHeaderOnly = false, bool forStreaming = false)
        {
            AssertReaderState(requireData: true, permitAsync: true, columnIndex: i);

            // Check if we've already read the header already
            if (i < _sharedState._nextColumnHeaderToRead)
            {
                // The column header has been read (e.g. by IsDBNull) but data hasn't
                // been consumed yet.  Consume it now unless:
                //  - readHeaderOnly: caller only wants the header (e.g. IsDBNull itself).
                //  - forStreaming + SequentialAccess: a streaming type (Stream, TextReader,
                //    XmlReader) was requested in sequential mode.  The data must stay on the
                //    wire so that SqlSequentialStream / SqlSequentialTextReader can read it
                //    incrementally.  In non-sequential mode we still need to materialize the
                //    data into _data[i] for the MemoryStream / StringReader path.
                if ((i == _sharedState._nextColumnDataToRead) && (!readHeaderOnly) &&
                    !(forStreaming && IsCommandBehavior(CommandBehavior.SequentialAccess)))
                {
                    return TryReadColumnData();
                }
                // Else we've already read the data, or we're reading the header only
                else
                {
                    // Ensure that, if we've read past the column, then we did store its data
                    Debug.Assert(i == _sharedState._nextColumnDataToRead ||                                                          // Either we haven't read the column yet
                        ((i + 1 < _sharedState._nextColumnDataToRead) && (IsCommandBehavior(CommandBehavior.SequentialAccess))) ||   // Or we're in sequential mode and we've read way past the column (i.e. it was not the last column we read)
                        (!_data[i].IsEmpty || _data[i].IsNull) ||                                                       // Or we should have data stored for the column (unless the column was null)
                        (_metaData[i].DbType == SqlDbType.Timestamp),                                                     // Or Dev11 Bug #336820, Dev10 Bug #479607 (SqlClient: IsDBNull always returns false for timestamp datatype)
                                                                                                                        //    Due to a bug in TdsParser.GetNullSqlValue, Timestamps' IsNull is not correctly set - so we need to bypass the check
                        "Gone past column, be we have no data stored for it");
                    return TdsOperationStatus.Done;
                }
            }

            Debug.Assert(_data[i].IsEmpty || _data[i].IsNull, "re-reading column value?");

            // If we're in sequential access mode, we can safely clear out any
            // data from the previous column.
            TdsOperationStatus result;
            bool isSequentialAccess = IsCommandBehavior(CommandBehavior.SequentialAccess);
            if (isSequentialAccess)
            {
                if (0 < _sharedState._nextColumnDataToRead)
                {
                    _data[_sharedState._nextColumnDataToRead - 1].Clear();
                }

                // Only wipe out the blob objects if they aren't for a 'future' column (i.e. we haven't read up to them yet)
                if ((_lastColumnWithDataChunkRead > -1) && (i > _lastColumnWithDataChunkRead))
                {
                    CloseActiveSequentialStreamAndTextReader();
                }
            }
            else if (_sharedState._nextColumnDataToRead < _sharedState._nextColumnHeaderToRead)
            {
                // We read the header but not the column for the previous column
                result = TryReadColumnData();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                Debug.Assert(_sharedState._nextColumnDataToRead == _sharedState._nextColumnHeaderToRead);
                if (_snapshot != null && _stateObj != null && !_stateObj._syncOverAsync &&
                    (!_stateObj.IsSnapshotActive ? (_stateObj._bTmpRead == 0 && _stateObj._partialHeaderBytesRead == 0) : _stateObj.CanAdvanceSnapshot()))
                {
                    if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                    {
                        sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(_snapshot);
                    }
                    _snapshot = null;
                    PrepareAsyncInvocation(useSnapshot: true);
                }
            }

            // if we still have bytes left from the previous blob read, clear the wire and reset
            result = TryResetBlobState();
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            do
            {
                TdsColumnMetadata columnMetaData = _metaData[_sharedState._nextColumnHeaderToRead];

                if (isSequentialAccess)
                {
                    if (_sharedState._nextColumnHeaderToRead < i)
                    {
                        // SkipValue is no-op if the column appears in NBC bitmask
                        // if not, it skips regular and PLP types
                        result = _parser.TrySkipValue(columnMetaData, _sharedState._nextColumnHeaderToRead, _stateObj);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        _sharedState._nextColumnDataToRead = _sharedState._nextColumnHeaderToRead;
                        _sharedState._nextColumnHeaderToRead++;
                    }
                    else if (_sharedState._nextColumnHeaderToRead == i)
                    {
                        bool isNull;
                        ulong dataLength;
                        result = _parser.TryProcessColumnHeader(columnMetaData, _stateObj, _sharedState._nextColumnHeaderToRead, out isNull, out dataLength);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }

                        _sharedState._nextColumnDataToRead = _sharedState._nextColumnHeaderToRead;
                        _sharedState._nextColumnHeaderToRead++;  // We read this one
                        _sharedState._columnDataBytesRemaining = (long)dataLength;

                        if (isNull)
                        {
                            if (columnMetaData.DbType != SqlDbType.Timestamp)
                            {
                                TdsParser.GetNullSqlValue(_data[_sharedState._nextColumnDataToRead],
                                    columnMetaData);
                            }
                        }
                        else
                        {
                            if (!readHeaderOnly && !forStreaming)
                            {
                                // If we're in sequential mode try to read the data and then if it succeeds update shared
                                // state so there are no remaining bytes and advance the next column to read
                                result = _parser.TryReadSqlValue(_data[_sharedState._nextColumnDataToRead], columnMetaData, (int)dataLength, _stateObj,
                                    columnMetaData.column);
                                if (result != TdsOperationStatus.Done)
                                {
                                    // will read UDTs as VARBINARY.
                                    return result;
                                }
                                _sharedState._columnDataBytesRemaining = 0;
                                _sharedState._nextColumnDataToRead++;
                            }
                            else
                            {
                                _sharedState._columnDataBytesRemaining = (long)dataLength;
                            }
                        }
                    }
                    else
                    {
                        Debug.Assert(false, "We have read past the column somehow, this is an error");
                    }
                }
                else
                {
                    bool isNull;
                    ulong dataLength;
                    result = _parser.TryProcessColumnHeader(columnMetaData, _stateObj, _sharedState._nextColumnHeaderToRead, out isNull, out dataLength);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    _sharedState._nextColumnDataToRead = _sharedState._nextColumnHeaderToRead;
                    _sharedState._nextColumnHeaderToRead++;  // We read this one

                    // Trigger new behavior for RowVersion to send DBNull.Value by allowing entry for Timestamp or discard entry for Timestamp for legacy support.
                    // if LegacyRowVersionNullBehavior is enabled, Timestamp type must enter "else" block.
                    if (isNull && (!LocalAppContextSwitches.LegacyRowVersionNullBehavior || columnMetaData.DbType != SqlDbType.Timestamp))
                    {
                        TdsParser.GetNullSqlValue(_data[_sharedState._nextColumnDataToRead],
                                columnMetaData);

                        if (!readHeaderOnly)
                        {
                            _sharedState._nextColumnDataToRead++;
                        }
                    }
                    else
                    {
                        if ((i > _sharedState._nextColumnDataToRead) || (!readHeaderOnly))
                        {
                            // If we're not in sequential access mode, we have to
                            // save the data we skip over so that the consumer
                            // can read it out of order
                            result = _parser.TryReadSqlValue(_data[_sharedState._nextColumnDataToRead], columnMetaData, (int)dataLength, _stateObj,
                                columnMetaData.column, _command, reader: this, columnOrdinal: _sharedState._nextColumnDataToRead);
                            if (result != TdsOperationStatus.Done)
                            {
                                // will read UDTs as VARBINARY.
                                return result;
                            }
                            _sharedState._nextColumnDataToRead++;
                        }
                        else
                        {
                            _sharedState._columnDataBytesRemaining = (long)dataLength;
                        }
                    }
                }

                if (_snapshot != null)
                {
                    // reset snapshot to save memory use.  We can safely do that here because all SqlDataReader values are stable.
                    // The retry logic can use the current values to get back to the right state.
                    if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
                    {
                        sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(_snapshot);
                    }

                    _snapshot = null;
                    PrepareAsyncInvocation(useSnapshot: true);
                }
            } while (_sharedState._nextColumnHeaderToRead <= i);

            return TdsOperationStatus.Done;
        }

        // Estimates if there is enough data available to read the number of columns requested
        private bool WillHaveEnoughData(int targetColumn, bool headerOnly = false)
        {
            AssertReaderState(requireData: true, permitAsync: true, columnIndex: targetColumn);

            if ((_lastColumnWithDataChunkRead == _sharedState._nextColumnDataToRead)
                && (_metaData[_lastColumnWithDataChunkRead].MetaType.IsPlp)
                && (_sharedState._columnDataBytesRemaining != 0 || _stateObj._longlen != 0 || _stateObj._longlenleft != 0))
            {
                // In the middle of reading a Plp - no idea how much is left
                return false;
            }

            int initialBytesRemaining = Math.Min(checked(_stateObj._inBytesRead - _stateObj._inBytesUsed), _stateObj._inBytesPacket) - 1;

            // There are some parts of our code that peeks at the next token after doing its read
            // So we will make sure that there is always a spare byte for it to look at
            int bytesRemaining = initialBytesRemaining;

            if ((targetColumn >= _sharedState._nextColumnDataToRead) && (_sharedState._nextColumnDataToRead < _sharedState._nextColumnHeaderToRead))
            {
                if (_sharedState._columnDataBytesRemaining < 0 ||
                    (_metaData[_sharedState._nextColumnDataToRead].MetaType.IsPlp &&
                     (_sharedState._columnDataBytesRemaining != 0 || _stateObj._longlen != 0 || _stateObj._longlenleft != 0)))
                {
                    return false;
                }
                if (_sharedState._columnDataBytesRemaining > bytesRemaining)
                {
                    // The current column needs more data than we currently have
                    // NOTE: Since the Long data types (TEXT, IMAGE, NTEXT) can have a size of Int32.MaxValue we cannot simply subtract
                    // _columnDataBytesRemaining from bytesRemaining and then compare it to zero as this may lead to an overflow
                    return false;
                }
                else
                {
                    // Already read the header, so subtract actual data size
                    bytesRemaining = checked(bytesRemaining - (int)_sharedState._columnDataBytesRemaining);
                }
            }

            // For each column that we need to read, subtract the size of its header and the size of its data
            int currentColumn = _sharedState._nextColumnHeaderToRead;
            while ((bytesRemaining >= 0) && (currentColumn <= targetColumn))
            {
                // Check NBC first
                if (!_stateObj.IsNullCompressionBitSet(currentColumn))
                {
                    // NOTE: This is mostly duplicated from TryProcessColumnHeaderNoNBC and TryGetTokenLength
                    var metaType = _metaData[currentColumn].MetaType;
                    if ((metaType.IsLong) || (metaType.IsPlp) || (metaType.SqlDbType == SqlDbType.Udt) || (metaType.SqlDbType == SqlDbType.Structured))
                    {
                        // Plp, Udt and TVP types have an unknowable max size - fall back to exact wire-length pre-scan
                        return TryPreScanColumnsInCurrentBuffer(targetColumn, headerOnly, initialBytesRemaining);
                    }
                    int maxHeaderSize;
                    byte typeAndMask = (byte)(_metaData[currentColumn].TdsType & TdsEnums.SQLLenMask);
                    if ((typeAndMask == TdsEnums.SQLVarLen) || (typeAndMask == TdsEnums.SQLVarCnt))
                    {
                        if (0 != (_metaData[currentColumn].TdsType & 0x80))
                        {
                            // UInt16 represents size
                            maxHeaderSize = 2;
                        }
                        else if (0 == (_metaData[currentColumn].TdsType & 0x0c))
                        {
                            // UInt32 represents size
                            maxHeaderSize = 4;
                        }
                        else
                        {
                            // Byte represents size
                            maxHeaderSize = 1;
                        }
                    }
                    else
                    {
                        maxHeaderSize = 0;
                    }

                    bytesRemaining = checked(bytesRemaining - maxHeaderSize);
                    if ((currentColumn < targetColumn) || (!headerOnly))
                    {
                        bytesRemaining = checked(bytesRemaining - _metaData[currentColumn].length);
                    }
                }

                currentColumn++;
            }

            return (bytesRemaining >= 0) || TryPreScanColumnsInCurrentBuffer(targetColumn, headerOnly, initialBytesRemaining);
        }
    }
}
