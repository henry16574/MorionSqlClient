// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlBulkCopy
    {

        // Matches associated columns with metadata from initial query.
        // Builds and executes the update bulk command.
        // metaDataSet is passed in by the caller so that when CacheMetadata is enabled, the
        // caller can supply a clone, allowing this method to null-prune unmatched/rejected
        // columns freely without mutating the shared cache.
        private string AnalyzeTargetAndCreateUpdateBulkCommand(BulkCopySimpleResultSet internalResults, TdsColumnMetadataToken metaDataSet)
        {
            Debug.Assert(internalResults != null, "Where are the results from the initial query?");
            Debug.Assert(metaDataSet != null, "metaDataSet must not be null");

            StringBuilder updateBulkCommandText = new StringBuilder();

            if (0 == internalResults[CollationResultId].Count)
            {
                throw SQL.BulkLoadNoCollation();
            }

            string[] parts = MultipartIdentifier.ParseMultipartIdentifier(DestinationTableName, Strings.SQL_BulkCopyDestinationTableName, true);
            updateBulkCommandText.AppendFormat("insert bulk {0} (", ADP.BuildMultiPartName(parts));

            // Throw if there is a transaction but no flag is set
            if (_connection.HasLocalTransaction
                && _externalTransaction == null
                && _internalTransaction == null
                && _connection.Parser != null
                && _connection.Parser.CurrentTransaction != null
                && _connection.Parser.CurrentTransaction.IsLocal)
            {
                throw SQL.BulkLoadExistingTransaction();
            }

            HashSet<string> destColumnNames = new HashSet<string>();

            // Keep track of any result columns that we don't have a local
            // mapping for.
            #if NETFRAMEWORK
            HashSet<string> unmatchedColumns = new(StringComparer.OrdinalIgnoreCase);
            #else
            HashSet<string> unmatchedColumns = new(_localColumnMappings.Count, StringComparer.OrdinalIgnoreCase);
            #endif

            // Start by assuming all locally mapped Destination columns will be
            // unmatched.
            for (int i = 0; i < _localColumnMappings.Count; ++i)
            {
                unmatchedColumns.Add(_localColumnMappings[i].DestinationColumn);
            }

            // Apply any necessary column aliases. If an aliased name exists in the
            // local column mappings but the canonical name does not, update them.
            // The aliases result set is only returned when alias resolution was requested.
            Result columnAliasResults = internalResults.Count > ColumnAliasesResultId
                ? internalResults[ColumnAliasesResultId]
                : null;
            int columnAliasCount = columnAliasResults?.Count ?? 0;
            for (int i = 0; i < columnAliasCount; i++)
            {
                Row aliasRow = columnAliasResults[i];
                SqlString canonicalName = (SqlString)aliasRow[ColumnCanonicalNameColumnId];
                SqlString aliasedName = (SqlString)aliasRow[ColumnAliasColumnId];

                if (canonicalName.IsNull || aliasedName.IsNull)
                {
                    continue;
                }

                string canonical = canonicalName.Value;
                bool canonicalNameExists = unmatchedColumns.Contains(canonical)
                    // The destination columns might be escaped. If so, search for those instead
                    || unmatchedColumns.Contains(SqlServerEscapeHelper.EscapeIdentifier(canonical));

                if (canonicalNameExists)
                {
                    continue;
                }

                // The canonical name does not exist. Look for a local column mapping which matches
                // the alias (or its escaped variant) and replace its name with its canonical name.
                string alias = aliasedName.Value;
                string escapedAlias = SqlServerEscapeHelper.EscapeIdentifier(alias);

                for (int j = 0; j < _localColumnMappings.Count; j++)
                {
                    if (unmatchedColumns.Comparer.Equals(_localColumnMappings[j].DestinationColumn, alias)
                        || unmatchedColumns.Comparer.Equals(_localColumnMappings[j].DestinationColumn, escapedAlias))
                    {
                        unmatchedColumns.Remove(_localColumnMappings[j].DestinationColumn);

                        unmatchedColumns.Add(canonical);
                        _localColumnMappings[j].MappedDestinationColumn = canonical;

                        break;
                    }
                }
            }

            // Flag to remember whether or not we need to append a comma before
            // the next column in the command text.
            bool appendComma = false;

            // Loop over the metadata for each result column, null-pruning unmatched/rejected
            // columns. metaDataSet is safe to mutate here — see the call site for clone logic.
            _operationMetaData = metaDataSet;
            _sortedColumnMappings = new List<_ColumnMapping>(metaDataSet.Length);
            Result collations = internalResults[CollationResultId];
            int collationIndex = 0;
            for (int i = 0; i < metaDataSet.Length; i++)
            {
                TdsColumnMetadata metadata = metaDataSet[i];

                bool matched = false;
                bool rejected = false;

                // Look for a local match for the remote column.
                for (int j = 0; j < _localColumnMappings.Count; ++j)
                {
                    var localColumn = _localColumnMappings[j];

                    // Are we missing a mapping between the result column and
                    // this local column (by ordinal or name)?
                    if (localColumn._destinationColumnOrdinal != metadata.Ordinal
                        && UnquotedName(localColumn.MappedDestinationColumn) != metadata.column)
                    {
                        // Yes, so move on to the next local column.
                        continue;
                    }

                    // Ok, we found a matching local column.
                    matched = true;

                    // Remove it from our unmatched set.
                    unmatchedColumns.Remove(localColumn.MappedDestinationColumn);

                    // Check for column types that we refuse to bulk load, even
                    // though we found a match.
                    //
                    // We will not process timestamp or identity columns.
                    //
                    if (metadata.DbType == SqlDbType.Timestamp
                        || (metadata.IsIdentity && !IsCopyOption(SqlBulkCopyOptions.KeepIdentity)))
                    {
                        rejected = true;
                        break;
                    }

                    TdsColumnMetadata incoming = GetVectorBulkMetadata(
                        metadata, localColumn._internalSourceColumnOrdinal);
                    bool isVectorTextSource =
                        metadata.DbType == SqlDbTypeExtensions.Vector
                        && incoming.DbType == SqlDbType.VarChar;
                    if (!ReferenceEquals(incoming, metadata))
                    {
                        // Keep the operation-owned column shared by mappings and TDS metadata;
                        // only its incoming wire representation changes.
                        metadata.DbType = incoming.DbType;
                        metadata.TdsType = incoming.TdsType;
                        metadata.MetaType = incoming.MetaType;
                        metadata.length = incoming.length;
                        metadata.scale = incoming.scale;
                        metadata.collation = incoming.collation;
                        metadata.CodePage = incoming.CodePage;
                        metadata.Encoding = incoming.Encoding;
                    }
                    _sortedColumnMappings.Add(new _ColumnMapping(localColumn._internalSourceColumnOrdinal, metadata));
                    destColumnNames.Add(metadata.column);

                    // Append a comma for each subsequent column.
                    if (appendComma)
                    {
                        updateBulkCommandText.Append(", ");
                    }
                    else
                    {
                        appendComma = true;
                    }

                    // Some datatypes need special handling ...
                    if (metadata.DbType == SqlDbType.Variant)
                    {
                        AppendColumnNameAndTypeName(updateBulkCommandText, metadata.column, "sql_variant");
                    }
                    else if (metadata.DbType == SqlDbType.Udt)
                    {
                        AppendColumnNameAndTypeName(updateBulkCommandText, metadata.column, "varbinary");
                    }
                    else if (metadata.DbType == SqlDbTypeExtensions.Json)
                    {
                        AppendColumnNameAndTypeName(updateBulkCommandText, metadata.column, "json");
                    }
                    else if (metadata.DbType == SqlDbTypeExtensions.Vector)
                    {
                        AppendColumnNameAndTypeName(updateBulkCommandText, metadata.column, "vector");
                    }
                    else
                    {
                        AppendColumnNameAndTypeName(updateBulkCommandText, metadata.column, metadata.DbType.ToString());
                    }

                    switch (metadata.MetaType.NullableType)
                    {
                        case TdsEnums.SQLNUMERICN:
                        case TdsEnums.SQLDECIMALN:
                            // Decimal and numeric need to include precision and scale
                            updateBulkCommandText.AppendFormat((IFormatProvider)null, "({0},{1})", metadata.precision, metadata.scale);
                            break;
                        case TdsEnums.SQLUDT:
                            {
                                if (metadata.IsLargeUdt)
                                {
                                    updateBulkCommandText.Append("(max)");
                                }
                                else
                                {
                                    int size = metadata.length;
                                    updateBulkCommandText.AppendFormat((IFormatProvider)null, "({0})", size);
                                }
                                break;
                            }
                        case TdsEnums.SQLTIME:
                        case TdsEnums.SQLDATETIME2:
                        case TdsEnums.SQLDATETIMEOFFSET:
                            // date, dateime2, and datetimeoffset need to include scale
                            updateBulkCommandText.AppendFormat((IFormatProvider)null, "({0})", metadata.scale);
                            break;
                        default:
                            {
                                // For non-long non-fixed types we need to add the Size
                                if (!metadata.MetaType.IsFixed && !metadata.MetaType.IsLong)
                                {
                                    int size = metadata.length;
                                    switch (metadata.MetaType.NullableType)
                                    {
                                        case TdsEnums.SQLNCHAR:
                                        case TdsEnums.SQLNVARCHAR:
                                        case TdsEnums.SQLNTEXT:
                                            size /= 2;
                                            break;
                                        case TdsEnums.SQLVECTOR:
                                            // A vector's dimension count is derived from the payload
                                            // size, and its scale carries the base type.
                                            size = MetaType.GetVectorElementCount(metadata.length, metadata.scale);
                                            break;
                                        default:
                                            break;
                                    }

                                    if (metadata.DbType == SqlDbTypeExtensions.Vector)
                                    {
                                        MetaType.AppendVectorTypeArguments(
                                            updateBulkCommandText, size, metadata.scale);
                                    }
                                    else
                                    {
                                        updateBulkCommandText.AppendFormat((IFormatProvider)null, "({0})", size);
                                    }
                                }
                                else if (metadata.MetaType.IsPlp && !(metadata.MetaType.SqlDbType is SqlDbType.Xml or SqlDbTypeExtensions.Json or SqlDbTypeExtensions.Vector))
                                {
                                    // Partial length column prefix (max)
                                    updateBulkCommandText.Append("(max)");
                                }
                                break;
                            }
                    }

                    object rowvalue = collations.Count == metaDataSet.Length
                        ? collations[i][CollationId]
                        : GetColumnCollation(collations, metadata.column, ref collationIndex);

                    bool shouldSendCollation;
                    switch (metadata.DbType)
                    {
                        case SqlDbType.Char:
                        case SqlDbType.NChar:
                        case SqlDbType.VarChar:
                        case SqlDbType.NVarChar:
                        case SqlDbType.Text:
                        case SqlDbType.NText:
                            shouldSendCollation = true;
                            break;

                        default:
                            shouldSendCollation = false;
                            break;
                    }

                    if (isVectorTextSource)
                    {
                        // This synthetic text representation is re-encoded as UTF8; it does
                        // not inherit either the source's or the destination database's LCID.
                        updateBulkCommandText.Append(" COLLATE ").Append(VectorTextCollationName);
                    }
                    else if (rowvalue != null && shouldSendCollation)
                    {
                        Debug.Assert(rowvalue is SqlString);

                        SqlString collation_name = (SqlString)rowvalue;
                        if (!collation_name.IsNull)
                        {
                            updateBulkCommandText.Append(" COLLATE " + collation_name.Value);
                            // Compare collations only if the collation value was set on the metadata
                            if (_sqlDataReaderRowSource != null && metadata.collation != null)
                            {
                                // On SqlDataReader we can verify the sourcecolumn collation!
                                int sourceColumnId = localColumn._internalSourceColumnOrdinal;
                                int destinationLcid = metadata.collation.LCID;
                                int sourceLcid = _sqlDataReaderRowSource.GetLocaleId(sourceColumnId);
                                if (sourceLcid != destinationLcid)
                                {
                                    throw SQL.BulkLoadLcidMismatch(sourceLcid, _sqlDataReaderRowSource.GetName(sourceColumnId), destinationLcid, metadata.column);
                                }
                            }
                        }
                    }

                    // We found a match, so no need to keep looking.
                    break;
                }

                // Remove metadata for unmatched and rejected columns.
                if (! matched || rejected)
                {
                    metaDataSet[i] = null;
                }
            }

            // Do we have any unmatched columns?
            if (unmatchedColumns.Count > 0)
            {
                throw SQL.BulkLoadNonMatchingColumnNames(unmatchedColumns);
            }

            updateBulkCommandText.Append(")");

            if (((_copyOptions & (
                    SqlBulkCopyOptions.KeepNulls
                    | SqlBulkCopyOptions.TableLock
                    | SqlBulkCopyOptions.CheckConstraints
                    | SqlBulkCopyOptions.FireTriggers)) != SqlBulkCopyOptions.Default)
                    || ColumnOrderHints.Count > 0)
            {
                bool addSeparator = false; // Insert a comma character if multiple options in list
                updateBulkCommandText.Append(" with (");
                if (IsCopyOption(SqlBulkCopyOptions.KeepNulls))
                {
                    updateBulkCommandText.Append("KEEP_NULLS");
                    addSeparator = true;
                }
                if (IsCopyOption(SqlBulkCopyOptions.TableLock))
                {
                    updateBulkCommandText.Append((addSeparator ? ", " : "") + "TABLOCK");
                    addSeparator = true;
                }
                if (IsCopyOption(SqlBulkCopyOptions.CheckConstraints))
                {
                    updateBulkCommandText.Append((addSeparator ? ", " : "") + "CHECK_CONSTRAINTS");
                    addSeparator = true;
                }
                if (IsCopyOption(SqlBulkCopyOptions.FireTriggers))
                {
                    updateBulkCommandText.Append((addSeparator ? ", " : "") + "FIRE_TRIGGERS");
                    addSeparator = true;
                }
                if (ColumnOrderHints.Count > 0)
                {
                    updateBulkCommandText.Append((addSeparator ? ", " : "") + TryGetOrderHintText(destColumnNames));
                }
                updateBulkCommandText.Append(")");
            }
            return (updateBulkCommandText.ToString());
        }

        private string TryGetOrderHintText(HashSet<string> destColumnNames)
        {
            StringBuilder orderHintText = new StringBuilder("ORDER(");
            bool appendedAny = false;

            foreach (SqlBulkCopyColumnOrderHint orderHint in ColumnOrderHints)
            {
                string columnNameArg = orderHint.Column;
                if (!destColumnNames.Contains(columnNameArg))
                {
                    // column is not valid in the destination table
                    throw SQL.BulkLoadOrderHintInvalidColumn(columnNameArg);
                }
                if (!string.IsNullOrEmpty(columnNameArg))
                {
                    string columnNameEscaped = SqlServerEscapeHelper.EscapeIdentifier(columnNameArg);
                    string sortOrderText = orderHint.SortOrder == SortOrder.Descending ? "DESC" : "ASC";
                    orderHintText.Append($"{columnNameEscaped} {sortOrderText}, ");
                    appendedAny = true;
                }
            }

            if (appendedAny)
            {
                orderHintText.Length -= 2;
            }
            orderHintText.Append(")");
            return orderHintText.ToString();
        }

        private Task SubmitUpdateBulkCommand(string TDSCommand)
        {
            SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlBulkCopy.SubmitUpdateBulkCommand | Info | Correlation | Object Id {0}, Activity Id {1}", ObjectID, ActivityCorrelator.Current);
            Task executeTask = _parser.TdsExecuteSQLBatch(TDSCommand, BulkCopyTimeout, _stateObj, sync: !_isAsyncBulkCopy, callerHasConnectionLock: true);

            if (executeTask == null)
            {
                RunParser();
                return null;
            }
            else
            {
                Debug.Assert(_isAsyncBulkCopy, "Execution pended when not doing async bulk copy");
                return executeTask.ContinueWith(t =>
                {
                    Debug.Assert(!t.IsCanceled, "Execution task was canceled");
                    if (t.IsFaulted)
                    {
                        throw t.Exception.InnerException;
                    }
                    else
                    {
                        RunParserReliably();
                    }
                }, TaskScheduler.Default);
            }
        }

        // Starts writing the Bulkcopy data stream
        private void WriteMetaData(BulkCopySimpleResultSet internalResults)
        {
            _stateObj.SetTimeoutSeconds(BulkCopyTimeout);

            TdsColumnMetadataToken metadataCollection = _operationMetaData ?? internalResults[MetaDataResultId].MetaData;
            _stateObj._outputMessageType = TdsEnums.MT_BULK;
            _parser.WriteBulkCopyMetaData(metadataCollection, _sortedColumnMappings.Count, _stateObj);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ClearCachedMetadata/*'/>
        public void ClearCachedMetadata()
        {
            CachedMetadata = null;
            _cachedMetadataResolveAliases = false;
            SqlClientEventSource.Log.TryTraceEvent("SqlBulkCopy.ClearCachedMetadata | Info | Metadata cache cleared");
        }

        // Terminates the bulk copy operation.
        // Must be called at the end of the bulk copy session.
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/Close/*'/>
        public void Close()
        {
            if (_insideRowsCopiedEvent)
            {
                throw SQL.InvalidOperationInsideEvent();
            }
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Clear references to dependent objects (except the parser lock - if this runs in
                // parallel with an async bulk copy, we want to make certain that the bulk copy's
                // cleanup is able to release it in an orderly manner.)
                _columnMappings = null;
                _parser = null;
                CachedMetadata = null;
                _cachedMetadataResolveAliases = false;
                _operationMetaData = null;
                try
                {
                    // Just in case there is a lingering transaction (which there shouldn't be)
                    try
                    {
                        Debug.Assert(_internalTransaction == null, "Internal transaction exists during dispose");
                        if (_internalTransaction != null)
                        {
                            _internalTransaction.Rollback();
                            _internalTransaction.Dispose();
                            _internalTransaction = null;
                        }
                    }
                    catch (Exception e) when (ADP.IsCatchableExceptionType(e))
                    {
                        ADP.TraceExceptionWithoutRethrow(e);
                    }
                }
                finally
                {
                    if (_connection != null)
                    {
                        if (_ownConnection)
                        {
                            _connection.Dispose();
                        }
                        _connection = null;
                    }
                }
            }
        }

        // Unified method to read a value from the current row
        private object GetValueFromSourceRow(int destRowIndex, out bool isSqlType, out bool isDataFeed, out bool isNull)
        {
            TdsColumnMetadata metadata = _sortedColumnMappings[destRowIndex]._metadata;
            int sourceOrdinal = _sortedColumnMappings[destRowIndex]._sourceColumnOrdinal;

            switch (_rowSourceType)
            {
                case ValueSourceType.IDataReader:
                case ValueSourceType.DbDataReader:
                    // Handle data feeds (common for both DbDataReader and SqlDataReader)
                    if (_currentRowMetadata[destRowIndex].IsDataFeed)
                    {
                        if (_dbDataReaderRowSource.IsDBNull(sourceOrdinal))
                        {
                            isSqlType = false;
                            isDataFeed = false;
                            isNull = true;
                            return DBNull.Value;
                        }
                        else
                        {
                            isSqlType = false;
                            isDataFeed = true;
                            isNull = false;
                            switch (_currentRowMetadata[destRowIndex].Method)
                            {
                                case ValueMethod.DataFeedStream:
                                    return new StreamDataFeed(_dbDataReaderRowSource.GetStream(sourceOrdinal));
                                case ValueMethod.DataFeedText:
                                    return new TextDataFeed(_dbDataReaderRowSource.GetTextReader(sourceOrdinal));
                                case ValueMethod.DataFeedXml:
                                    // Only SqlDataReader supports an XmlReader
                                    // There is no GetXmlReader on DbDataReader, however if GetValue returns XmlReader we will read it as stream if it is assigned to XML field
                                    Debug.Assert(_sqlDataReaderRowSource != null, "Should not be reading row as an XmlReader if bulk copy source is not a SqlDataReader");
                                    return new XmlDataFeed(_sqlDataReaderRowSource.GetXmlReader(sourceOrdinal));
                                default:
                                    Debug.Fail($"Current column is marked as being a DataFeed, but no DataFeed compatible method was provided. Method: {_currentRowMetadata[destRowIndex].Method}");
                                    isDataFeed = false;
                                    object columnValue = _dbDataReaderRowSource.GetValue(sourceOrdinal);
                                    ADP.IsNullOrSqlType(columnValue, out isNull, out isSqlType);
                                    return columnValue;
                            }
                        }
                    }
                    // SqlDataReader-specific logic
                    else if (_sqlDataReaderRowSource != null)
                    {
                        if (_currentRowMetadata[destRowIndex].IsSqlType)
                        {
                            INullable value;
                            isSqlType = true;
                            isDataFeed = false;
                            switch (_currentRowMetadata[destRowIndex].Method)
                            {
                                case ValueMethod.SqlTypeSqlDecimal:
                                    value = _sqlDataReaderRowSource.GetSqlDecimal(sourceOrdinal);
                                    break;
                                case ValueMethod.SqlTypeSqlDouble:
                                    // use cast to handle IsNull correctly because no public constructor allows it
                                    value = (SqlDecimal)_sqlDataReaderRowSource.GetSqlDouble(sourceOrdinal);
                                    break;
                                case ValueMethod.SqlTypeSqlSingle:
                                    // use cast to handle IsNull correctly because no public constructor allows it
                                    value = (SqlDecimal)_sqlDataReaderRowSource.GetSqlSingle(sourceOrdinal);
                                    break;
                                default:
                                    Debug.Fail($"Current column is marked as being a SqlType, but no SqlType compatible method was provided. Method: {_currentRowMetadata[destRowIndex].Method}");
                                    value = (INullable)_sqlDataReaderRowSource.GetSqlValue(sourceOrdinal);
                                    break;
                            }

                            isNull = value.IsNull;
                            return value;
                        }
                        else
                        {
                            isSqlType = false;
                            isDataFeed = false;

                            if (_currentRowMetadata[destRowIndex].Method == ValueMethod.VectorPayload)
                            {
                                // Transfer the vector as its raw payload, so that no value is
                                // lost to an intermediate representation and no larger textual
                                // form is sent. The incoming metadata describes this payload;
                                // SQL Server handles conversion to the destination column.
                                SqlBinary payload = _sqlDataReaderRowSource.GetSqlBinary(sourceOrdinal);
                                isNull = payload.IsNull;

                                return isNull ? (object)DBNull.Value : payload.Value;
                            }

                            object value = _sqlDataReaderRowSource.GetValue(sourceOrdinal);
                            isNull = ((value == null) || (value == DBNull.Value));
                            if ((!isNull) && (metadata.DbType == SqlDbType.Udt))
                            {
                                var columnAsINullable = value as INullable;
                                isNull = (columnAsINullable != null) && columnAsINullable.IsNull;
                            }
#if DEBUG
                            else if (!isNull)
                            {
                                Debug.Assert(!(value is INullable) || !((INullable)value).IsNull, "IsDBNull returned false, but GetValue returned a null INullable");
                            }
#endif
                            return value;
                        }
                    }
                    else
                    {
                        isDataFeed = false;

                        IDataReader rowSourceAsIDataReader = (IDataReader)_rowSource;

                        // Only use IsDbNull when streaming is enabled and only for non-SqlDataReader
                        if (_enableStreaming
                            && _currentRowMetadata[destRowIndex].Method != ValueMethod.VectorValue
                            && rowSourceAsIDataReader.IsDBNull(sourceOrdinal))
                        {
                            isSqlType = false;
                            isNull = true;
                            return DBNull.Value;
                        }
                        else
                        {
                            object columnValue = rowSourceAsIDataReader.GetValue(sourceOrdinal);
                            ADP.IsNullOrSqlType(columnValue, out isNull, out isSqlType);
                            return columnValue;
                        }
                    }

                default:
                    {
                        Debug.Fail("ValueSourcType unspecified");
                        throw ADP.NotSupported();
                    }
            }
        }

        // Unified method to read a row from the current rowsource.
        // When _isAsyncBulkCopy == true (i.e. async copy): returns Task<bool> when IDataReader is a DbDataReader, Null for others.
        // When _isAsyncBulkCopy == false (i.e. sync copy): returns null. Uses ReadFromRowSource to get the boolean value.
        // "more" -- should be used by the caller only when the return value is null.
        private Task ReadFromRowSourceAsync(CancellationToken cts)
        {
            if (_isAsyncBulkCopy && _dbDataReaderRowSource != null)
            {
                // This will call ReadAsync for DbDataReader (for SqlDataReader it will be truly async read; for non-SqlDataReader it may block.)
                return _dbDataReaderRowSource.ReadAsync(cts).ContinueWith(
                    static (Task<bool> task, object state) =>
                    {
                        if (task.Status == TaskStatus.RanToCompletion)
                        {
                            ((SqlBulkCopy)state)._hasMoreRowToCopy = task.Result;
                        }
                        return task;
                    },
                    state: this,
                    scheduler: TaskScheduler.Default
                ).Unwrap();
            }
            else
            { // This will call Read for IDataReader (this includes all IDataReader except DbDataReader)
                // Release lock to prevent possible deadlocks
                SqlConnectionInternal internalConnection = _connection.GetOpenTdsConnection();
                bool semaphoreLock = internalConnection._parserLock.CanBeReleasedFromAnyThread;
                internalConnection._parserLock.Release();

                _hasMoreRowToCopy = false;
                try
                {
                    _hasMoreRowToCopy = ReadFromRowSource(); // For IDataReader, it may block.
                }
                catch (Exception ex) when (_isAsyncBulkCopy && ADP.IsCatchableExceptionType(ex))
                {
                    return Task.FromException<bool>(ex);
                }
                finally
                {
                    internalConnection._parserLock.Wait(canReleaseFromAnyThread: semaphoreLock);
                }
                return null;
            }
        }

        private bool ReadFromRowSource()
        {
            switch (_rowSourceType)
            {
                case ValueSourceType.DbDataReader:
                case ValueSourceType.IDataReader:
                    return ((IDataReader)_rowSource).Read();

                default:
                    Debug.Fail("ValueSourceType unspecified");
                    throw ADP.NotSupported();
            }
        }

        /// <summary>
        /// Gets an optional CLR type hint for a native vector destination without reading values.
        /// </summary>
        private Type GetSourceColumnType(int sourceOrdinal)
        {
            switch (_rowSourceType)
            {
                case ValueSourceType.DbDataReader:
                case ValueSourceType.IDataReader:
                    try
                    {
                        return ((IDataReader)_rowSource).GetFieldType(sourceOrdinal);
                    }
                    catch (Exception exception) when (
                        exception is NotImplementedException or NotSupportedException)
                    {
                        // Metadata was not required from generic readers before vector support.
                        SqlClientEventSource.Log.TryTraceEvent(
                            "<sc.SqlBulkCopy.GetSourceColumnType|INFO> " +
                            "Source CLR type is unavailable for column {0}: {1}.",
                            sourceOrdinal, exception.GetType().Name);
                        return null;
                    }

                default:
                    return null;
            }
        }

        /// <summary>
        /// Describes the incoming vector representation without changing cached destination
        /// metadata or consuming reader values. SQL Server converts to the destination column.
        /// </summary>
        private TdsColumnMetadata GetVectorBulkMetadata(
            TdsColumnMetadata destination, int sourceOrdinal)
        {
            if (destination.DbType != SqlDbTypeExtensions.Vector)
            {
                return destination;
            }

            TdsColumnMetadata source = _sqlDataReaderRowSource?.MetaData?[sourceOrdinal];
            if (source?.DbType == SqlDbTypeExtensions.Vector)
            {
                TdsColumnMetadata incoming = (TdsColumnMetadata)destination.Clone();
                incoming.DbType = source.DbType;
                incoming.TdsType = source.TdsType;
                incoming.MetaType = source.MetaType;
                incoming.length = source.length;
                incoming.scale = source.scale;
                incoming.collation = null;
                return incoming;
            }

            Type sourceType = GetSourceColumnType(sourceOrdinal);
            bool isVector = MetaType.TryGetVectorElementType(sourceType, out byte elementType);

            if (isVector)
            {
                int dimensions = MetaType.GetVectorElementCount(destination.length, destination.scale);

                TdsColumnMetadata incoming = (TdsColumnMetadata)destination.Clone();
                incoming.DbType = SqlDbTypeExtensions.Vector;
                incoming.MetaType = MetaType.GetMetaTypeFromSqlDbType(incoming.DbType, false);
                incoming.TdsType = incoming.MetaType.TDSType;
                incoming.scale = elementType;
                incoming.length = TdsEnums.VECTOR_HEADER_SIZE +
                    dimensions * MetaType.GetVectorElementSize(elementType);
                incoming.collation = null;
                return incoming;
            }

            if (destination.scale == (byte)MetaType.SqlVectorElementType.Float16)
            {
                // Preserve the established float32 JSON coercion. Float16 text is sent
                // unchanged so its parsing and rounding are performed by SQL Server.
                return GetVectorTextBulkMetadata(destination);
            }

            return destination;
        }

        /// <summary>
        /// Describes vector JSON as explicit UTF-8 text for server-side conversion.
        /// </summary>
        private static TdsColumnMetadata GetVectorTextBulkMetadata(TdsColumnMetadata destination)
        {
            TdsColumnMetadata incoming = (TdsColumnMetadata)destination.Clone();
            incoming.DbType = SqlDbType.VarChar;
            incoming.MetaType = MetaType.MetaMaxVarChar;
            incoming.TdsType = incoming.MetaType.TDSType;
            incoming.length = MAX_LENGTH;
            incoming.scale = incoming.MetaType.Scale;
            incoming.collation = s_vectorTextCollation;
            incoming.Encoding = Encoding.UTF8;
            incoming.CodePage = incoming.Encoding.CodePage;
            return incoming;
        }
    }
}
