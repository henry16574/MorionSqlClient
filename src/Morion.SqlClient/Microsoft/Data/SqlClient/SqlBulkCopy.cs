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
    // This internal class helps us to associate the metadata from the target.
    // with ColumnOrdinals from the source.
    internal sealed class _ColumnMapping
    {
        internal readonly int _sourceColumnOrdinal;
        internal readonly TdsColumnMetadata _metadata;

        internal _ColumnMapping(int columnId, TdsColumnMetadata metadata)
        {
            _sourceColumnOrdinal = columnId;
            _metadata = metadata;
        }
    }

    internal sealed class Row
    {
        private readonly object[] _dataFields;

        internal Row(int rowCount)
        {
            _dataFields = new object[rowCount];
        }

        internal object[] DataFields => _dataFields;

        internal object this[int index] => _dataFields[index];
    }

    // The controlling class for one result (metadata + rows)
    internal sealed class Result
    {
        private readonly TdsColumnMetadataToken _metadata;
        private readonly List<Row> _rowset;

        internal Result(TdsColumnMetadataToken metadata)
        {
            _metadata = metadata;
            _rowset = new List<Row>();
        }

        internal int Count => _rowset.Count;

        internal TdsColumnMetadataToken MetaData => _metadata;

        internal Row this[int index] => _rowset[index];

        internal void AddRow(Row row) => _rowset.Add(row);
    }

    // A wrapper object for metadata and rowsets returned by our initial queries
    internal sealed class BulkCopySimpleResultSet
    {
        private readonly List<Result> _results;        // The list of results
        private Result _resultSet;                     // The current result
        private int[] _indexmap;                       // Associates columnids with indexes in the rowarray

        internal BulkCopySimpleResultSet()
        {
            _results = new List<Result>();
        }

        internal int Count => _results.Count;

        internal bool UsesCatalogMetadata { get; set; }

        internal Result this[int idx] => _results[idx];

        // Callback function for the tdsparser
        // (note that setting the metadata adds a resultset)
        internal void SetMetaData(TdsColumnMetadataToken metadata)
        {
            _resultSet = new Result(metadata);
            _results.Add(_resultSet);

            _indexmap = new int[_resultSet.MetaData.Length];
            for (int i = 0; i < _indexmap.Length; i++)
            {
                _indexmap[i] = i;
            }
        }

        // Callback function for the tdsparser.
        // This will create an indexmap for the active resultset.
        internal int[] CreateIndexMap() => _indexmap;

        // Callback function for the tdsparser.
        // This will return an array of rows to store the rowdata.
        internal object[] CreateRowBuffer()
        {
            Row row = new Row(_resultSet.MetaData.Length);
            _resultSet.AddRow(row);
            return row.DataFields;
        }
    }

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/SqlBulkCopy/*'/>
    public sealed partial class SqlBulkCopy : IDisposable
    {
        private enum ValueSourceType
        {
            Unspecified = 0,
            IDataReader,
            DbDataReader
        }

        // Specifies how a source column value is read.
        private enum ValueMethod : byte
        {
            GetValue,
            SqlTypeSqlDecimal,
            SqlTypeSqlDouble,
            SqlTypeSqlSingle,
            DataFeedStream,
            DataFeedText,
            DataFeedXml,
            VectorPayload,
            VectorValue
        }

        // Used to hold column metadata for SqlDataReader case
        private readonly struct SourceColumnMetadata
        {
            public SourceColumnMetadata(ValueMethod method, bool isSqlType, bool isDataFeed)
            {
                Method = method;
                IsSqlType = isSqlType;
                IsDataFeed = isDataFeed;
            }

            public readonly ValueMethod Method;
            public readonly bool IsSqlType;
            public readonly bool IsDataFeed;
        }

        // The initial query returns three result sets, plus a fourth column aliases result set
        // only when the column mappings reference SQL Graph pseudo-columns.
        // Transaction count has only one value in one column and one row
        // MetaData has n columns but no rows
        // Collation has 4 columns and n rows
        // Column aliases has 2 columns and n rows

        private const int MetaDataResultId = 1;

        private const int CollationResultId = 2;
        private const int CollationId = 3;

        private const int ColumnAliasesResultId = 3;
        private const int ColumnCanonicalNameColumnId = 0;
        private const int ColumnAliasColumnId = 1;

        private const int MAX_LENGTH = 0x7FFFFFFF;
        private const string VectorTextCollationName = "Latin1_General_100_BIN2_UTF8";

        // LCID 1033, version 2, BIN2 and UTF8: the descriptor for VectorTextCollationName.
        private static readonly SqlCollation s_vectorTextCollation = new(0x26000409u, 0);

        private const int DefaultCommandTimeout = 30;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/SqlRowsCopied/*'/>
        public event SqlRowsCopiedEventHandler SqlRowsCopied;

        private bool _enableStreaming = false;
        private int _batchSize;
        private readonly bool _ownConnection;
        private readonly SqlBulkCopyOptions _copyOptions;
        private int _timeout = DefaultCommandTimeout;
        private string _destinationTableName;
        private long _rowsCopied;
        private int _notifyAfter;
        private int _rowsUntilNotification;
        private bool _insideRowsCopiedEvent;
        private bool _batchDoneSent;

        private object _rowSource;
        private SqlDataReader _sqlDataReaderRowSource;
        private DbDataReader _dbDataReaderRowSource;

        private SqlBulkCopyColumnMappingCollection _columnMappings;
        private SqlBulkCopyColumnMappingCollection _localColumnMappings;
        private bool _localColumnMappingsResolveAliases;

        private SqlConnection _connection;
        private SqlTransaction _internalTransaction;
        private SqlTransaction _externalTransaction;

        private ValueSourceType _rowSourceType = ValueSourceType.Unspecified;

        private int RowNumber => -1;

        private TdsParser _parser;
        private TdsParserStateObject _stateObj;
        private List<_ColumnMapping> _sortedColumnMappings;

        private static int s_objectTypeCount; // EventSource Counter
        internal readonly int _objectID = Interlocked.Increment(ref s_objectTypeCount);

        // Newly added member variables for Async modification, m = member variable to bcp.
        private int _savedBatchSize = 0; // Save the batchsize so that changes are not affected unexpectedly.
        private bool _hasMoreRowToCopy = false;
        private bool _isAsyncBulkCopy = false;
        private bool _isBulkCopyingInProgress = false;
        private SqlConnectionInternal.SyncAsyncLock _parserLock = null;

        private SourceColumnMetadata[] _currentRowMetadata;

        // Metadata caching fields for CacheMetadata option
        internal BulkCopySimpleResultSet CachedMetadata { get; private set; }
        private bool _cachedMetadataResolveAliases;
        // Per-operation clone of the destination table metadata, used when CacheMetadata is
        // enabled so that column-pruning in AnalyzeTargetAndCreateUpdateBulkCommand does not
        // mutate the cached BulkCopySimpleResultSet.
        private TdsColumnMetadataToken _operationMetaData;

#if DEBUG
        internal static bool s_setAlwaysTaskOnWrite; //when set and in DEBUG mode, TdsParser::WriteBulkCopyValue will always return a task
        internal static bool SetAlwaysTaskOnWrite
        {
            set => s_setAlwaysTaskOnWrite = value;
            get => s_setAlwaysTaskOnWrite;
        }
#endif

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ctor[@name="SqlConnectionParameter"]/*'/>
        public SqlBulkCopy(SqlConnection connection)
        {
            if (connection == null)
            {
                throw ADP.ArgumentNull(nameof(connection));
            }
            _connection = connection;
            _columnMappings = new SqlBulkCopyColumnMappingCollection();
            ColumnOrderHints = new SqlBulkCopyColumnOrderHintCollection();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ctor[@name="SqlConnectionAndSqlBulkCopyOptionAndSqlTransactionParameters"]/*'/>
        public SqlBulkCopy(SqlConnection connection, SqlBulkCopyOptions copyOptions, SqlTransaction externalTransaction)
            : this(connection)
        {
            _copyOptions = copyOptions;
            if (externalTransaction != null && IsCopyOption(SqlBulkCopyOptions.UseInternalTransaction))
            {
                throw SQL.BulkLoadConflictingTransactionOption();
            }

            if (!IsCopyOption(SqlBulkCopyOptions.UseInternalTransaction))
            {
                _externalTransaction = externalTransaction;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ctor[@name="ConnectionStringParameter"]/*'/>
        public SqlBulkCopy(string connectionString)
        {
            if (connectionString == null)
            {
                throw ADP.ArgumentNull(nameof(connectionString));
            }
            _connection = new SqlConnection(connectionString);
            _columnMappings = new SqlBulkCopyColumnMappingCollection();
            ColumnOrderHints = new SqlBulkCopyColumnOrderHintCollection();
            _ownConnection = true;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ctor[@name="ConnectionStringAndSqlBulkCopyOptionsParameters"]/*'/>
        public SqlBulkCopy(string connectionString, SqlBulkCopyOptions copyOptions)
            : this(connectionString)
        {
            _copyOptions = copyOptions;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/BatchSize/*'/>
        public int BatchSize
        {
            get => _batchSize;
            set
            {
                if (value >= 0)
                {
                    _batchSize = value;
                }
                else
                {
                    throw ADP.ArgumentOutOfRange(nameof(BatchSize));
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/BulkCopyTimeout/*'/>
        public int BulkCopyTimeout
        {
            get => _timeout;
            set
            {
                if (value < 0)
                {
                    throw SQL.BulkLoadInvalidTimeout(value);
                }
                _timeout = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/EnableStreaming/*'/>
        public bool EnableStreaming
        {
            get => _enableStreaming;
            set => _enableStreaming = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ColumnMappings/*'/>
        public SqlBulkCopyColumnMappingCollection ColumnMappings => _columnMappings;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/ColumnOrderHints/*'/>
        public SqlBulkCopyColumnOrderHintCollection ColumnOrderHints
        {
            get;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/DestinationTableName/*'/>
        public string DestinationTableName
        {
            get => _destinationTableName;
            set
            {
                if (value == null)
                {
                    throw ADP.ArgumentNull(nameof(DestinationTableName));
                }
                else if (value.Length == 0)
                {
                    throw ADP.ArgumentOutOfRange(nameof(DestinationTableName));
                }
                else if (string.Equals(_destinationTableName, value, StringComparison.Ordinal))
                {
                    return;
                }

                CachedMetadata = null;
                _cachedMetadataResolveAliases = false;
                _destinationTableName = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/NotifyAfter/*'/>
        public int NotifyAfter
        {
            get => _notifyAfter;
            set
            {
                if (value >= 0)
                {
                    _notifyAfter = value;
                }
                else
                {
                    throw ADP.ArgumentOutOfRange(nameof(NotifyAfter));
                }
            }
        }

        internal int ObjectID => _objectID;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/RowsCopied/*'/>
        public int RowsCopied => unchecked((int)_rowsCopied);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBulkCopy.xml' path='docs/members[@name="SqlBulkCopy"]/RowsCopied64/*'/>
        public long RowsCopied64 => _rowsCopied;

        internal SqlStatistics Statistics
        {
            get
            {
                if (_connection != null)
                {
                    if (_connection.StatisticsEnabled)
                    {
                        return _connection.Statistics;
                    }
                }
                return null;
            }
        }

        void IDisposable.Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private bool IsCopyOption(SqlBulkCopyOptions copyOption) => ((_copyOptions & copyOption) == copyOption);

        //Creates the initial query string, but does not execute it.
        internal string CreateInitialQuery(bool? useCatalog = null)
        {
            string[] parts;
            try
            {
                parts = MultipartIdentifier.ParseMultipartIdentifier(DestinationTableName, Strings.SQL_BulkCopyDestinationTableName, true);
            }
            catch (Exception e)
            {
                throw SQL.BulkLoadInvalidDestinationTable(DestinationTableName, e);
            }
            if (string.IsNullOrEmpty(parts[MultipartIdentifier.TableIndex]))
            {
                throw SQL.BulkLoadInvalidDestinationTable(DestinationTableName, null);
            }

            string TableCollationsStoredProc = "sp_tablecollations_100";

            string TableName = parts[MultipartIdentifier.TableIndex];
            bool isTempTable = TableName.Length > 0 && '#' == TableName[0];
            if (!string.IsNullOrEmpty(TableName))
            {
                // Escape table name to be put inside TSQL literal block (within N'').
                TableName = SqlServerEscapeHelper.EscapeStringAsLiteral(TableName);
                // Escape the table name
                TableName = SqlServerEscapeHelper.EscapeIdentifier(TableName);
            }

            string SchemaName = parts[MultipartIdentifier.SchemaIndex];
            if (!string.IsNullOrEmpty(SchemaName))
            {
                // Escape schema name to be put inside TSQL literal block (within N'').
                SchemaName = SqlServerEscapeHelper.EscapeStringAsLiteral(SchemaName);
                // Escape the schema name
                SchemaName = SqlServerEscapeHelper.EscapeIdentifier(SchemaName);
            }

            string CatalogName = parts[MultipartIdentifier.CatalogIndex];
            if (isTempTable && string.IsNullOrEmpty(CatalogName))
            {
                CatalogName = "tempdb";
            }
            else if (!string.IsNullOrEmpty(CatalogName))
            {
                CatalogName = SqlServerEscapeHelper.EscapeIdentifier(CatalogName);
            }

            string objectName = ADP.BuildMultiPartName(parts);

            useCatalog ??= UseCatalogMetadataForMappings();
            if (!useCatalog.Value)
            {
                // Return only the visible columns without querying catalog views. Hidden columns
                // and SQL Graph aliases are not discoverable.
                return $"""
SELECT @@TRANCOUNT;
SET FMTONLY ON;
SELECT * FROM {objectName};
SET FMTONLY OFF;
EXEC {CatalogName}..{TableCollationsStoredProc} N'{SchemaName}.{TableName}';
""";
            }

            string escapedObjectName = SqlServerEscapeHelper.EscapeStringAsLiteral(objectName);
            string catalogNameStringLiteral = CatalogName is null ? null : SqlServerEscapeHelper.EscapeStringAsLiteral(CatalogName);

            // The column aliases temp table is only needed when mappings reference SQL Graph
            // aliases. Skipping it otherwise avoids tempdb DDL and recompiles on every call.
            string createColumnAliasesTableQuery = _localColumnMappingsResolveAliases
                ? """

CREATE TABLE #Column_Aliases
(
    [Canonical_Column_Name] SYSNAME,
    [Canonical_Column_Id] INT,
    [Aliased_Column_Name] SYSNAME
)
"""
                : string.Empty;
            string populateColumnAliasesQuery = _localColumnMappingsResolveAliases
                ? $"""

        EXEC sp_executesql N'
        INSERT INTO #Column_Aliases ([Canonical_Column_Name], [Canonical_Column_Id], [Aliased_Column_Name])
            SELECT [name], [column_id], ''$to_id'' FROM {catalogNameStringLiteral}.[sys].[all_columns] WHERE [object_id] = @Object_ID AND COALESCE([graph_type], 0) = 8
        UNION ALL
            SELECT [name], [column_id], ''$from_id'' FROM {catalogNameStringLiteral}.[sys].[all_columns] WHERE [object_id] = @Object_ID AND COALESCE([graph_type], 0) = 5
        UNION ALL
            SELECT [name], [column_id], ''$edge_id'' FROM {catalogNameStringLiteral}.[sys].[all_columns] WHERE [object_id] = @Object_ID AND COALESCE([graph_type], 0) = 2 AND [name] LIKE ''$edge[_]id[_]%''
        UNION ALL
            SELECT [name], [column_id], ''$node_id'' FROM {catalogNameStringLiteral}.[sys].[all_columns] WHERE [object_id] = @Object_ID AND COALESCE([graph_type], 0) = 2 AND [name] LIKE ''$node[_]id[_]%''',
        N'@Object_ID INT', @Object_ID = @Object_ID
"""
                : string.Empty;
            string removeShadowedColumnAliasesQuery = _localColumnMappingsResolveAliases
                ? $"""

    DELETE FROM #Column_Aliases
    WHERE [Aliased_Column_Name] IN (SELECT [name] FROM {CatalogName}.[sys].[all_columns] WHERE [object_id] = @Object_ID)
"""
                : string.Empty;
            string selectColumnAliasesQuery = _localColumnMappingsResolveAliases
                ? """

SELECT [Canonical_Column_Name], [Aliased_Column_Name]
FROM #Column_Aliases
ORDER BY [Canonical_Column_Id] ASC

DROP TABLE #Column_Aliases
"""
                : string.Empty;
            // Specify the column names explicitly. This is to ensure that we can map to hidden
            // columns (e.g. columns in temporal tables.) If the target table doesn't exist,
            // OBJECT_ID will return NULL and @Column_Names will remain non-null. The subsequent
            // SELECT * query will then continue to fail with "Invalid object name" rather than with
            // an unusual error because the query being executed is NULL.
            //
            // Some hidden columns (e.g. SQL Graph columns) cannot be selected, so we need to
            // exclude them explicitly.  The graph_type values excluded below are internal graph
            // columns that cannot be selected directly:
            //
            //   1 = GRAPH_ID
            //   3 = GRAPH_FROM_ID
            //   4 = GRAPH_FROM_OBJ_ID
            //   6 = GRAPH_TO_ID
            //   7 = GRAPH_TO_OBJ_ID
            //
            // See: https://learn.microsoft.com/sql/relational-databases/graphs/sql-graph-architecture#syscolumns
            //
            // Other columns have aliases assigned to them. The SQL Graph columns $node_id, $edge_id,
            // $to_id and $from_id are actually aliases for columns with different canonical names.
            // SqlBulkCopy generates these mappings by searching for columns with the below graph_type
            // values.
            //
            //   2 = GRAPH_ID_COMPUTED = $node_id, $edge_id
            //   5 = GRAPH_FROM_ID_COMPUTED = $from_id
            //   8 = GRAPH_TO_ID_COMPUTED = $to_id
            //
            // The column-name query is built as dynamic SQL and executed via sp_executesql so
            // that it is not compiled (and rejected) on SQL Server versions that lack the
            // graph_type column (e.g. SQL 2016).  CatalogName and escapedObjectName are
            // interpolated directly into the SQL string because SQL Server does not allow
            // identifiers (database/schema/table names) to be passed as parameters.  Both
            // values are escaped via SqlServerEscapeHelper before interpolation.
            //
            // SqlBulkCopy must remain compatible with Azure Synapse Analytics dedicated SQL pools
            // and with SQL Server 2016. Azure Synapse Analytics does not allow variables assigned
            // in the SELECT statement to appear in an expression, which prevents the consistent use of
            //   SELECT @Column_Names = COALESCE(@Column_Names + ', ', '') + QUOTENAME([name])
            // The alternative is to use STRING_AGG, but this was only introduced in SQL Server
            // 2017. To meet both criteria, we review the EngineEdition server property. A value
            // of 6 indicates that the bulk copy is going to run against Azure Synapse Analytics;
            // we use STRING_AGG in that case and the COALESCE method otherwise.
            //
            // See: https://learn.microsoft.com/en-us/sql/t-sql/functions/serverproperty-transact-sql
            //
            // All of this is wrapped in an test against HAS_PERMS_BY_NAME. This test verifies that
            // the user possesses the necessary permissions to access sys.all_columns. If they do not
            // @Column_Names will remain NULL (and be coalesced to *) and SqlBulkCopy will degrade
            // gracefully, silently dropping support for hidden columns and column aliases.
            return $"""
SELECT @@TRANCOUNT;

DECLARE @Object_ID INT = OBJECT_ID('{escapedObjectName}');
DECLARE @Column_Name_Query_SELECT NVARCHAR(MAX);
DECLARE @Column_Name_Query_FILTER NVARCHAR(MAX);
DECLARE @Column_Name_Query_SORT NVARCHAR(MAX);
DECLARE @Column_Name_Query NVARCHAR(MAX);
DECLARE @Column_Names NVARCHAR(MAX) = NULL;
DECLARE @Has_Sys_All_Columns_Permissions INT = HAS_PERMS_BY_NAME('{catalogNameStringLiteral}.[sys].[all_columns]', 'OBJECT', 'SELECT');
{createColumnAliasesTableQuery}

IF CAST(SERVERPROPERTY('EngineEdition') AS INT) = 6
BEGIN
    SET @Column_Name_Query_SELECT = N'SELECT @Column_Names = STRING_AGG(CAST(QUOTENAME([name]) AS NVARCHAR(MAX)), '', '') WITHIN GROUP (ORDER BY [column_id] ASC)';
    SET @Column_Name_Query_SORT = N'';
END
ELSE
BEGIN
    SET @Column_Name_Query_SELECT = 'SELECT @Column_Names = COALESCE(@Column_Names + '', '', '''') + QUOTENAME([name])';
    SET @Column_Name_Query_SORT = N'ORDER BY [column_id] ASC';
END

IF @Has_Sys_All_Columns_Permissions = 1
BEGIN
    IF EXISTS (SELECT TOP 1 * FROM {CatalogName}.[sys].[all_columns] WHERE [object_id] = OBJECT_ID('{catalogNameStringLiteral}.[sys].[all_columns]') AND [name] = 'graph_type')
    BEGIN
        SET @Column_Name_Query_FILTER = N'WHERE [object_id] = @Object_ID AND COALESCE([graph_type], 0) NOT IN (1, 3, 4, 6, 7)';
{populateColumnAliasesQuery}
    END
    ELSE
    BEGIN
        SET @Column_Name_Query_FILTER = N'WHERE [object_id] = @Object_ID';
    END
    SET @Column_Name_Query = @Column_Name_Query_SELECT + ' FROM {catalogNameStringLiteral}.[sys].[all_columns] ' + @Column_Name_Query_FILTER + ' ' + @Column_Name_Query_SORT + ';'

    EXEC sp_executesql @Column_Name_Query, N'@Object_ID INT, @Column_Names NVARCHAR(MAX) OUTPUT', @Object_ID = @Object_ID, @Column_Names = @Column_Names OUTPUT;
{removeShadowedColumnAliasesQuery}
END

SELECT @Column_Names = COALESCE(@Column_Names, '*');

SET FMTONLY ON;
EXEC(N'SELECT ' + @Column_Names + N' FROM {escapedObjectName}');
SET FMTONLY OFF;

EXEC {CatalogName}..{TableCollationsStoredProc} N'{SchemaName}.{TableName}';
{selectColumnAliasesQuery}
""";
        }

        // Creates and then executes initial query to get information about the target table
        private async Task<BulkCopySimpleResultSet> CreateAndExecuteInitialQueryAsync()
        {
            BulkCopySimpleResultSet result;
            if (IsCachedMetadataValid())
            {
                SqlClientEventSource.Log.TryTraceEvent("SqlBulkCopy.CreateAndExecuteInitialQueryAsync | Info | Using cached metadata for table '{0}'", _destinationTableName);
                result = CachedMetadata;
            }
            else
            {
                bool useCatalog = UseCatalogMetadataForMappings();
                result = await ExecuteInitialQueryAsync(useCatalog).ConfigureAwait(false);
            }

            if (!result.UsesCatalogMetadata
                && ShouldUseCatalogMetadataFallback(result[MetaDataResultId].MetaData))
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlBulkCopy.CreateAndExecuteInitialQueryAsync | Info | " +
                    "Retrying metadata discovery with catalog views for table '{0}' " +
                    "because a destination column name was not found.", _destinationTableName);
                result = await ExecuteInitialQueryAsync(useCatalog: true).ConfigureAwait(false);
            }

            CacheMetadataIfEnabled(result);
            return result;
        }

        private async Task<BulkCopySimpleResultSet> ExecuteInitialQueryAsync(bool useCatalog)
        {
            string TDSCommand = CreateInitialQuery(useCatalog);
            SqlClientEventSource.Log.TryTraceEvent("SqlBulkCopy.CreateAndExecuteInitialQueryAsync | Info | Initial Query: '{0}'", TDSCommand);
            SqlClientEventSource.Log.TryCorrelationTraceEvent("SqlBulkCopy.CreateAndExecuteInitialQueryAsync | Info | Correlation | Object Id {0}, Activity Id {1}", ObjectID, ActivityCorrelator.Current);
            Task executeTask = _parser.TdsExecuteSQLBatch(TDSCommand, BulkCopyTimeout, _stateObj, sync: !_isAsyncBulkCopy, callerHasConnectionLock: true);

            if (executeTask != null)
            {
                Debug.Assert(_isAsyncBulkCopy, "Execution pended when not doing async bulk copy");
                await executeTask.ConfigureAwait(false);
            }

            BulkCopySimpleResultSet result = new() { UsesCatalogMetadata = useCatalog };
            RunParser(result);
            return result;
        }

        internal bool ShouldUseCatalogMetadataFallback(TdsColumnMetadataToken metadata)
        {
            if (LocalAppContextSwitches.UseBulkCopyCatalogMetadataDiscovery.HasValue
                || UseCatalogMetadataForMappings())
            {
                return false;
            }

            for (int i = 0; i < _localColumnMappings.Count; i++)
            {
                SqlBulkCopyColumnMapping mapping = _localColumnMappings[i];
                if (mapping._destinationColumnOrdinal >= 0)
                {
                    continue;
                }

                string destination = UnquotedName(mapping.DestinationColumn);
                bool found = false;
                for (int j = 0; j < metadata.Length; j++)
                {
                    if (metadata[j].column == destination)
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return true;
                }
            }

            return false;
        }

        internal bool IsCachedMetadataValid()
        {
            bool? mode = LocalAppContextSwitches.UseBulkCopyCatalogMetadataDiscovery;
            return CachedMetadata != null
                && (!mode.HasValue || CachedMetadata.UsesCatalogMetadata == mode.Value)
                && (!UseCatalogMetadataForMappings() || CachedMetadata.UsesCatalogMetadata)
                && (!_localColumnMappingsResolveAliases || _cachedMetadataResolveAliases);
        }

        private bool UseCatalogMetadataForMappings()
        {
            if (LocalAppContextSwitches.UseBulkCopyCatalogMetadataDiscovery is bool useCatalog)
            {
                return useCatalog;
            }

            SqlBulkCopyColumnMappingCollection mappings = _localColumnMappings ?? ColumnMappings;
            if (_localColumnMappingsResolveAliases || mappings.Count == 0)
            {
                return true;
            }

            // SELECT * omits hidden columns, so its positions cannot preserve catalog ordinals.
            for (int i = 0; i < mappings.Count; i++)
            {
                if (mappings[i]._destinationColumnOrdinal >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private void CacheMetadataIfEnabled(BulkCopySimpleResultSet result)
        {
            if (IsCopyOption(SqlBulkCopyOptions.CacheMetadata)
                && !ReferenceEquals(CachedMetadata, result))
            {
                CachedMetadata = result;
                _cachedMetadataResolveAliases = _localColumnMappingsResolveAliases;
                SqlClientEventSource.Log.TryTraceEvent("SqlBulkCopy.CacheMetadataIfEnabled | Info | Cached metadata for table '{0}'", _destinationTableName);
            }
        }

        internal static object GetColumnCollation(
            Result collations, string columnName, ref int collationIndex)
        {
            // Both results follow column order, but SELECT * omits hidden columns.
            while (collationIndex < collations.Count)
            {
                Row row = collations[collationIndex++];
                if (((SqlString)row[1]).Value == columnName)
                {
                    return row[CollationId];
                }
            }

            throw SQL.BulkLoadNoCollation();
        }
    }
}
