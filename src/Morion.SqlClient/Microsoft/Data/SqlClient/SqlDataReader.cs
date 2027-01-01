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
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/SqlDataReader/*' />
    public partial class SqlDataReader : DbDataReader, IDataReader, IDbColumnSchemaGenerator
    {
        internal enum ALTROWSTATUS
        {
            Null = 0,           // default and after Done
            AltRow,             // after calling NextResult and the first AltRow is available for read
            Done,               // after consuming the value (GetValue -> GetValueInternal)
        }

        internal sealed class SharedState
        { // parameters needed to execute cleanup from parser
            internal int _nextColumnHeaderToRead;
            internal int _nextColumnDataToRead;
            internal long _columnDataBytesRemaining;
            internal bool _dataReady; // ready to ProcessRow

            internal void Reset()
            {
                _nextColumnHeaderToRead = 0;
                _nextColumnDataToRead = 0;
                _columnDataBytesRemaining = 0;
                _dataReady = false;
            }
        }

        internal SharedState _sharedState;

        private TdsParser _parser;
        private TdsParserStateObject _stateObj;
        private SqlCommand _command;
        private SqlConnection _connection;
        private int _defaultLCID;
        private bool _haltRead;               // bool to denote whether we have read first row for single row behavior
        private bool _metaDataConsumed;
        private bool _browseModeInfoConsumed;
        private bool _isClosed;
        private bool _isInitialized;          // Webdata 104560
        private bool _hasRows;
        private ALTROWSTATUS _altRowStatus;
        private int _recordsAffected = -1;
        private long _defaultTimeoutMilliseconds;

        // SQLStatistics support
        private SqlStatistics _statistics;
        private SqlBuffer[] _data;         // row buffer, filled in by ReadColumnData()
        private byte[][] _columnScratch;   // lazily-rented per-column ArrayPool scratch for zero-alloc JSON/Vector reads
        private SqlStreamingXml _streamingXml; // Used by Getchars on an Xml column for sequential access

        // buffers and metadata
        private TdsColumnMetadataToken _metaData;                 // current metaData for the stream, it is lazily loaded
        private TdsAltMetadataCollection _altMetaDataSetCollection;
        private FieldNameLookup _fieldNameLookup;
        private CommandBehavior _commandBehavior;

        private static int s_objectTypeCount; // EventSource counter
        private static readonly ReadOnlyCollection<DbColumn> s_emptySchema = new ReadOnlyCollection<DbColumn>(Array.Empty<DbColumn>());
        internal readonly int ObjectID = Interlocked.Increment(ref s_objectTypeCount);

        // metadata (no explicit table, use 'Table')
        private TdsTableName[] _tableNames = null;
        private string _resetOptionsString;

        private int _lastColumnWithDataChunkRead = -1;
        private long _columnDataBytesRead;       // last byte read by user
        private long _columnDataCharsRead;       // last char read by user
        private char[] _columnDataChars;
        private int _columnDataCharsIndex;      // Column index that is currently loaded in _columnDataChars

        private Task _currentTask;
        private Snapshot _snapshot;
        private volatile bool _cancelAsyncOnCloseRequested;
        private bool _fastReadPendingRowBuffer;
        private static readonly Task<bool> s_canceledBoolTask = Task.FromCanceled<bool>(new CancellationToken(canceled: true));

        internal bool _isInternalPooled;

        private SqlSequentialStream _currentStream;
        private SqlSequentialTextReader _currentTextReader;

        internal void ResetForInternalReuse(SqlCommand command, CommandBehavior behavior)
        {
            ReturnBufferArray(canPool: true);
            _command = command;
            _commandBehavior = behavior;
            if (command != null)
            {
                _defaultTimeoutMilliseconds = (long)command.CommandTimeout * 1000L;
                _connection = command.Connection;
                _statistics = _connection?.Statistics;
            }
            else
            {
                _defaultTimeoutMilliseconds = 0;
                _connection = null;
                _statistics = null;
            }

            _parser = null;
            _stateObj = null;
            _sharedState = null;
            _defaultLCID = 0;
            _haltRead = false;
            _metaDataConsumed = false;
            _browseModeInfoConsumed = false;
            _isClosed = false;
            _isInitialized = false;
            _hasRows = false;
            _altRowStatus = ALTROWSTATUS.Null;
            _recordsAffected = -1;
            _streamingXml = null;
            _metaData = null;
            _altMetaDataSetCollection = null;
            _fieldNameLookup = null;
            _tableNames = null;
            _resetOptionsString = null;
            _lastColumnWithDataChunkRead = -1;
            _columnDataBytesRead = 0;
            _columnDataCharsRead = 0;
            _columnDataChars = null;
            _columnDataCharsIndex = -1;
            _currentTask = null;
            _snapshot = null;
            _cancelAsyncOnCloseRequested = false;
            _fastReadPendingRowBuffer = false;
            _currentStream = null;
            _currentTextReader = null;
            SensitivityClassification = null;
        }

        internal SqlDataReader(SqlCommand command, CommandBehavior behavior)
        {

            _command = command;
            _commandBehavior = behavior;
            if (_command != null)
            {
                _defaultTimeoutMilliseconds = (long)command.CommandTimeout * 1000L;
                _connection = command.Connection;
                if (_connection != null)
                {
                    _statistics = _connection.Statistics;
                }
            }
            _metaDataConsumed = false;
            _hasRows = false;
            _browseModeInfoConsumed = false;
            _currentStream = null;
            _currentTextReader = null;
            _columnDataCharsIndex = -1;
        }

        internal bool BrowseModeInfoConsumed
        {
            set
            {
                _browseModeInfoConsumed = value;
            }
        }

        internal SqlCommand Command
        {
            get
            {
                return _command;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/Connection/*' />
        protected SqlConnection Connection
        {
            get
            {
                return _connection;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/SensitivityClassification/*' />
        public SensitivityClassification SensitivityClassification { get; internal set; }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/Depth/*' />
        public override int Depth
        {
            get
            {
                if (this.IsClosed)
                {
                    throw ADP.DataReaderClosed();
                }

                return 0;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/FieldCount/*' />
        // fields/attributes collection
        public override int FieldCount
        {
            get
            {
                if (this.IsClosed)
                {
                    throw ADP.DataReaderClosed();
                }
                if (_currentTask != null)
                {
                    throw ADP.AsyncOperationPending();
                }

                if (MetaData == null)
                {
                    return 0;
                }

                return _metaData.Length;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/HasRows/*' />
        public override bool HasRows
        {
            get
            {
                if (this.IsClosed)
                {
                    throw ADP.DataReaderClosed();
                }
                if (_currentTask != null)
                {
                    throw ADP.AsyncOperationPending();
                }

                return _hasRows;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/IsClosed/*' />
        public override bool IsClosed
        {
            get
            {
                return _isClosed;
            }
        }

        internal bool IsInitialized
        {
            get
            {
                return _isInitialized;
            }
            set
            {
                Debug.Assert(value, "attempting to uninitialize a data reader?");
                _isInitialized = value;
            }
        }

        // NOTE: For PLP values this indicates the amount of data left in the current chunk (or 0 if there are no more chunks left)
        internal long ColumnDataBytesRemaining()
        {
            // If there are an unknown (-1) number of bytes left for a PLP, read its size
            if (-1 == _sharedState._columnDataBytesRemaining)
            {
                _sharedState._columnDataBytesRemaining = (long)_parser.PlpBytesLeft(_stateObj);
            }

            return _sharedState._columnDataBytesRemaining;
        }

        internal TdsColumnMetadataToken MetaData
        {
            get
            {
                if (IsClosed)
                {
                    throw ADP.DataReaderClosed();
                }
                // metaData comes in pieces: colmetadata, tabname, colinfo, etc
                // if we have any metaData, return it.  If we have none,
                // then fetch it
                if (_metaData == null && !_metaDataConsumed)
                {
                    if (_currentTask != null)
                    {
                        throw SQL.PendingBeginXXXExists();
                    }

                    Debug.Assert(_stateObj == null || _stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                    if (TryConsumeMetaData() != TdsOperationStatus.Done)
                    {
                        throw SQL.SynchronousCallMayNotPend();
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                }

                return _metaData;
            }
        }

        internal virtual SmiExtendedMetaData[] GetInternalSmiMetaData()
        {
            SmiExtendedMetaData[] metaDataReturn = null;
            TdsColumnMetadataToken metaData = this.MetaData;

            if (metaData != null && 0 < metaData.Length)
            {
                metaDataReturn = new SmiExtendedMetaData[metaData.VisibleColumnCount];
                int returnIndex = 0;
                for (int index = 0; index < metaData.Length; index++)
                {
                    TdsColumnMetadata colMetaData = metaData[index];

                    if (!colMetaData.IsHidden)
                    {
                        SqlCollation collation = colMetaData.collation;

                        string typeSpecificNamePart1 = null;
                        string typeSpecificNamePart2 = null;
                        string typeSpecificNamePart3 = null;

                        if (SqlDbType.Xml == colMetaData.DbType)
                        {
                            typeSpecificNamePart1 = colMetaData.XmlTypeInfo?.Database;
                            typeSpecificNamePart2 = colMetaData.XmlTypeInfo?.OwningSchema;
                            typeSpecificNamePart3 = colMetaData.XmlTypeInfo?.Name;
                        }
                        else if (SqlDbType.Udt == colMetaData.DbType)
                        {
                            Connection.CheckGetExtendedUDTInfo(colMetaData, true); // Ensure that colMetaData.udtType is set

                            typeSpecificNamePart1 = colMetaData.UdtTypeInfo?.DatabaseName;
                            typeSpecificNamePart2 = colMetaData.UdtTypeInfo?.SchemaName;
                            typeSpecificNamePart3 = colMetaData.UdtTypeInfo?.TypeName;
                        }

                        int length = colMetaData.length;
                        if (length > TdsEnums.MAXSIZE)
                        {
                            length = (int)SmiMetaData.UnlimitedMaxLengthIndicator;
                        }
                        else if (SqlDbType.NChar == colMetaData.DbType
                                || SqlDbType.NVarChar == colMetaData.DbType)
                        {
                            length /= ADP.CharSize;
                        }

                        metaDataReturn[returnIndex] =
                            new SmiQueryMetaData(
                                colMetaData.DbType,
                                length,
                                colMetaData.precision,
                                colMetaData.scale,
                                collation != null ? collation.LCID : _defaultLCID,
                                collation != null ? collation.SqlCompareOptions : SqlCompareOptions.None,
                                colMetaData.UdtTypeInfo?.Type,
                                isMultiValued: false,
                                fieldMetaData: null,
                                extendedProperties: null,
                                colMetaData.column,
                                typeSpecificNamePart1,
                                typeSpecificNamePart2,
                                typeSpecificNamePart3,
                                colMetaData.IsNullable,
                                colMetaData.ServerName,
                                colMetaData.CatalogName,
                                colMetaData.SchemaName,
                                colMetaData.TableName,
                                colMetaData.baseColumn,
                                colMetaData.IsKey,
                                colMetaData.IsIdentity,
                                colMetaData.IsReadOnly,
                                colMetaData.IsExpression,
                                colMetaData.IsDifferentName,
                                colMetaData.IsHidden);

                        returnIndex += 1;
                    }
                }
            }

            return metaDataReturn;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/RecordsAffected/*' />
        public override int RecordsAffected
        {
            get
            {
                if (_command != null)
                {
                    return _command.InternalRecordsAffected;
                }

                // cached locally for after Close() when command is nulled out
                return _recordsAffected;
            }
        }

        internal string ResetOptionsString
        {
            set
            {
                _resetOptionsString = value;
            }
        }

        private SqlStatistics Statistics
        {
            get
            {
                return _statistics;
            }
        }

        internal TdsTableName[] TableNames
        {
            get
            {
                return _tableNames;
            }
            set
            {
                _tableNames = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/VisibleFieldCount/*' />
        public override int VisibleFieldCount
        {
            get
            {
                if (this.IsClosed)
                {
                    throw ADP.DataReaderClosed();
                }
                TdsColumnMetadataToken md = this.MetaData;
                if (md == null)
                {
                    return 0;
                }
                return md.VisibleColumnCount;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/ItemI/*' />
        // this operator
        public override object this[int i]
        {
            get
            {
                return GetValue(i);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/ItemName/*' />
        public override object this[string name]
        {
            get
            {
                return GetValue(GetOrdinal(name));
            }
        }

        internal void Bind(TdsParserStateObject stateObj)
        {
            Debug.Assert(stateObj != null, "null stateobject");

            Debug.Assert(_snapshot == null, "Should not change during execution of asynchronous command");

            SharedState shared = stateObj._ownedReaderState;
            if (shared == null)
            {
                shared = new SharedState();
                stateObj._ownedReaderState = shared;
            }
            else
            {
                shared.Reset();
            }
            _sharedState = shared;

            stateObj.Owner = this;
            _stateObj = stateObj;
            _parser = stateObj.Parser;
            _defaultLCID = _parser.DefaultLCID;
        }

        internal DataTable BuildSchemaTable()
        {
            TdsColumnMetadataToken md = this.MetaData;
            Debug.Assert(md != null, "BuildSchemaTable - unexpected null metadata information");

            DataTable schemaTable = new DataTable("SchemaTable");
            schemaTable.Locale = CultureInfo.InvariantCulture;
            schemaTable.MinimumCapacity = md.Length;

            DataColumn columnName = new DataColumn(SchemaTableColumn.ColumnName, typeof(string));
            DataColumn ordinal = new DataColumn(SchemaTableColumn.ColumnOrdinal, typeof(int));
            DataColumn size = new DataColumn(SchemaTableColumn.ColumnSize, typeof(int));
            DataColumn precision = new DataColumn(SchemaTableColumn.NumericPrecision, typeof(short));
            DataColumn scale = new DataColumn(SchemaTableColumn.NumericScale, typeof(short));

            DataColumn dataType = new DataColumn(SchemaTableColumn.DataType, typeof(object));
            DataColumn providerSpecificDataType = new DataColumn(SchemaTableOptionalColumn.ProviderSpecificDataType, typeof(object));
            DataColumn nonVersionedProviderType = new DataColumn(SchemaTableColumn.NonVersionedProviderType, typeof(int));
            DataColumn providerType = new DataColumn(SchemaTableColumn.ProviderType, typeof(int));

            DataColumn isLong = new DataColumn(SchemaTableColumn.IsLong, typeof(bool));
            DataColumn allowDBNull = new DataColumn(SchemaTableColumn.AllowDBNull, typeof(bool));
            DataColumn isReadOnly = new DataColumn(SchemaTableOptionalColumn.IsReadOnly, typeof(bool));
            DataColumn isRowVersion = new DataColumn(SchemaTableOptionalColumn.IsRowVersion, typeof(bool));

            DataColumn isUnique = new DataColumn(SchemaTableColumn.IsUnique, typeof(bool));
            DataColumn isKey = new DataColumn(SchemaTableColumn.IsKey, typeof(bool));
            DataColumn isAutoIncrement = new DataColumn(SchemaTableOptionalColumn.IsAutoIncrement, typeof(bool));
            DataColumn isHidden = new DataColumn(SchemaTableOptionalColumn.IsHidden, typeof(bool));

            DataColumn baseCatalogName = new DataColumn(SchemaTableOptionalColumn.BaseCatalogName, typeof(string));
            DataColumn baseSchemaName = new DataColumn(SchemaTableColumn.BaseSchemaName, typeof(string));
            DataColumn baseTableName = new DataColumn(SchemaTableColumn.BaseTableName, typeof(string));
            DataColumn baseColumnName = new DataColumn(SchemaTableColumn.BaseColumnName, typeof(string));

            // unique to SqlClient
            DataColumn baseServerName = new DataColumn(SchemaTableOptionalColumn.BaseServerName, typeof(string));
            DataColumn isAliased = new DataColumn(SchemaTableColumn.IsAliased, typeof(bool));
            DataColumn isExpression = new DataColumn(SchemaTableColumn.IsExpression, typeof(bool));
            DataColumn isIdentity = new DataColumn("IsIdentity", typeof(bool));
            DataColumn dataTypeName = new DataColumn("DataTypeName", typeof(string));
            DataColumn udtAssemblyQualifiedName = new DataColumn("UdtAssemblyQualifiedName", typeof(string));
            // Xml metadata specific
            DataColumn xmlSchemaCollectionDatabase = new DataColumn("XmlSchemaCollectionDatabase", typeof(string));
            DataColumn xmlSchemaCollectionOwningSchema = new DataColumn("XmlSchemaCollectionOwningSchema", typeof(string));
            DataColumn xmlSchemaCollectionName = new DataColumn("XmlSchemaCollectionName", typeof(string));
            // SparseColumnSet
            DataColumn isColumnSet = new DataColumn("IsColumnSet", typeof(bool));

            ordinal.DefaultValue = 0;
            isLong.DefaultValue = false;

            DataColumnCollection columns = schemaTable.Columns;

            // must maintain order for backward compatibility
            columns.Add(columnName);
            columns.Add(ordinal);
            columns.Add(size);
            columns.Add(precision);
            columns.Add(scale);
            columns.Add(isUnique);
            columns.Add(isKey);
            columns.Add(baseServerName);
            columns.Add(baseCatalogName);
            columns.Add(baseColumnName);
            columns.Add(baseSchemaName);
            columns.Add(baseTableName);
            columns.Add(dataType);
            columns.Add(allowDBNull);
            columns.Add(providerType);
            columns.Add(isAliased);
            columns.Add(isExpression);
            columns.Add(isIdentity);
            columns.Add(isAutoIncrement);
            columns.Add(isRowVersion);
            columns.Add(isHidden);
            columns.Add(isLong);
            columns.Add(isReadOnly);
            columns.Add(providerSpecificDataType);
            columns.Add(dataTypeName);
            columns.Add(xmlSchemaCollectionDatabase);
            columns.Add(xmlSchemaCollectionOwningSchema);
            columns.Add(xmlSchemaCollectionName);
            columns.Add(udtAssemblyQualifiedName);
            columns.Add(nonVersionedProviderType);
            columns.Add(isColumnSet);

            for (int i = 0; i < md.Length; i++)
            {
                TdsColumnMetadata col = md[i];
                DataRow schemaRow = schemaTable.NewRow();

                schemaRow[columnName] = col.column;
                schemaRow[ordinal] = col.Ordinal;
                //
                // be sure to return character count for string types, byte count otherwise
                // col.length is always byte count so for unicode types, half the length
                //
                // For MAX and XML datatypes, we get 0x7fffffff from the server. Do not divide this.
                schemaRow[size] = (col.MetaType.IsSizeInCharacters && (col.length != 0x7fffffff)) ? (col.length / 2) : col.length;

                schemaRow[dataType] = GetFieldTypeInternal(col);
                schemaRow[providerSpecificDataType] = GetProviderSpecificFieldTypeInternal(col);
                schemaRow[nonVersionedProviderType] = (int)col.DbType; // SqlDbType enum value - does not change with TypeSystem.
                schemaRow[dataTypeName] = GetDataTypeNameInternal(col);

                // SqlDbType enum value
                schemaRow[providerType] = (int)col.DbType;

                if (col.DbType == SqlDbType.Udt)
                { // Additional metadata for UDTs.
                    schemaRow[udtAssemblyQualifiedName] = col.UdtTypeInfo?.AssemblyQualifiedName;
                }
                else if (col.DbType == SqlDbType.Xml)
                { // Additional metadata for Xml.
                    schemaRow[xmlSchemaCollectionDatabase] = col.XmlTypeInfo?.Database;
                    schemaRow[xmlSchemaCollectionOwningSchema] = col.XmlTypeInfo?.OwningSchema;
                    schemaRow[xmlSchemaCollectionName] = col.XmlTypeInfo?.Name;
                }

                if (TdsEnums.UNKNOWN_PRECISION_SCALE != col.precision)
                {
                    schemaRow[precision] = col.precision;
                }
                else
                {
                    schemaRow[precision] = col.MetaType.Precision;
                }

                if (TdsEnums.UNKNOWN_PRECISION_SCALE != col.scale)
                {
                    schemaRow[scale] = col.scale;
                }
                else
                {
                    schemaRow[scale] = col.MetaType.Scale;
                }

                schemaRow[allowDBNull] = col.IsNullable;

                // If no ColInfo token received, do not set value, leave as null.
                if (_browseModeInfoConsumed)
                {
                    schemaRow[isAliased] = col.IsDifferentName;
                    schemaRow[isKey] = col.IsKey;
                    schemaRow[isHidden] = col.IsHidden;
                    schemaRow[isExpression] = col.IsExpression;
                }

                schemaRow[isIdentity] = col.IsIdentity;
                schemaRow[isAutoIncrement] = col.IsIdentity;

                schemaRow[isLong] = col.MetaType.IsLong;

                // mark unique for timestamp columns
                if (SqlDbType.Timestamp == col.DbType)
                {
                    schemaRow[isUnique] = true;
                    schemaRow[isRowVersion] = true;
                }
                else
                {
                    schemaRow[isUnique] = false;
                    schemaRow[isRowVersion] = false;
                }

                schemaRow[isReadOnly] = col.IsReadOnly;
                schemaRow[isColumnSet] = col.IsColumnSet;

                if (!string.IsNullOrEmpty(col.ServerName))
                {
                    schemaRow[baseServerName] = col.ServerName;
                }
                if (!string.IsNullOrEmpty(col.CatalogName))
                {
                    schemaRow[baseCatalogName] = col.CatalogName;
                }
                if (!string.IsNullOrEmpty(col.SchemaName))
                {
                    schemaRow[baseSchemaName] = col.SchemaName;
                }
                if (!string.IsNullOrEmpty(col.TableName))
                {
                    schemaRow[baseTableName] = col.TableName;
                }
                if (!string.IsNullOrEmpty(col.baseColumn))
                {
                    schemaRow[baseColumnName] = col.baseColumn;
                }
                else if (!string.IsNullOrEmpty(col.column))
                {
                    schemaRow[baseColumnName] = col.column;
                }

                schemaTable.Rows.Add(schemaRow);
                schemaRow.AcceptChanges();
            }

            // mark all columns as readonly
            foreach (DataColumn column in columns)
            {
                column.ReadOnly = true; // MDAC 70943
            }

            return schemaTable;
        }

        internal void Cancel(SqlCommand command)
        {
            Debug.Assert(command == _command, "Calling command from an object that isn't this reader's command");
            TdsParserStateObject stateObj = _stateObj;
            if (stateObj != null)
            {
                stateObj.Cancel(command);
            }
        }

        // wipe any data off the wire from a partial read
        // and reset all pointers for sequential access
        private TdsOperationStatus TryCleanPartialRead()
        {
            AssertReaderState(requireData: true, permitAsync: true);

            // VSTS DEVDIV2 380446: It is possible that read attempt we are cleaning after ended with partially
            // processed header (if it falls between network packets). In this case the first thing to do is to
            // finish reading the header, otherwise code will start treating unread header as TDS payload.
            TdsOperationStatus result;
            if (_stateObj._partialHeaderBytesRead > 0)
            {
                result = _stateObj.TryProcessHeader();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // following cases for sequential read
            // i. user called read but didn't fetch anything
            // iia. user called read and fetched a subset of the columns
            // iib. user called read and fetched a subset of the column data

            // Wipe out any Streams or TextReaders
            if (-1 != _lastColumnWithDataChunkRead)
            {
                CloseActiveSequentialStreamAndTextReader();
            }

            // i. user called read but didn't fetch anything
            if (0 == _sharedState._nextColumnHeaderToRead)
            {
                result = _stateObj.Parser.TrySkipRow(_metaData, _stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }
            else
            {
                // iia.  if we still have bytes left from a partially read column, skip
                result = TryResetBlobState();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                // iib.
                // now read the remaining values off the wire for this row
                result = _stateObj.Parser.TrySkipRow(_metaData, _sharedState._nextColumnHeaderToRead, _stateObj);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

#if DEBUG
            if (_stateObj.HasPendingData)
            {
                byte token;
                result = _stateObj.TryPeekByte(out token);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }

                Debug.Assert(TdsParser.IsValidTdsToken(token), $"Invalid token after performing CleanPartialRead: {token,-2:X2}");
            }
#endif
            _sharedState._dataReady = false;

            return TdsOperationStatus.Done;
        }
    }
}
