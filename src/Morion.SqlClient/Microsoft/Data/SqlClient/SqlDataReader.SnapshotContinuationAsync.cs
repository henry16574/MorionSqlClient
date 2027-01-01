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

        private void SwitchToAsyncWithoutSnapshot()
        {
            Debug.Assert(_snapshot != null, "Should currently have a snapshot");
            Debug.Assert(_stateObj != null && !_stateObj._asyncReadWithoutSnapshot, "Already in async without snapshot");

            if (_connection?.InnerConnection is SqlConnectionInternal sqlInternalConnection)
            {
                sqlInternalConnection.CachedContexts.TrySetDataReaderSnapshot(_snapshot);
            }

            _snapshot = null;
            _stateObj.ResetSnapshot();
            _stateObj._asyncReadWithoutSnapshot = true;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlDataReader.xml' path='docs/members[@name="SqlDataReader"]/GetColumnSchema/*' />
        public ReadOnlyCollection<DbColumn> GetColumnSchema()
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                if (_metaData == null || _metaData.DbColumnSchema == null)
                {
                    if (this.MetaData != null)
                    {
                        if (_metaData.IsCachedImmutable)
                        {
                            _metaData = _metaData.Clone();
                            if (_stateObj != null)
                            {
                                _stateObj._cleanupMetaData = _metaData;
                            }
                        }

                        _metaData.DbColumnSchema = BuildColumnSchema();
                        Debug.Assert(_metaData.DbColumnSchema != null, "No schema information yet!");
                        // filter table?
                    }
                }
                if (_metaData != null)
                {
                    return _metaData.DbColumnSchema;
                }
                return s_emptySchema;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        // Skips ORDER and INFO tokens after metadata, in any order, so the next token can be checked for a row.
        private TdsOperationStatus TryConsumeOrderAndInfoTokens(SqlCommand command, SqlDataReader orderDataStream, ref byte token)
        {
            // VSTFDEVDIV713926: defer informational events until the next parser run
            // to preserve existing message-delivery timing. This also covers ORDER runs
            // so INFO buffered before ORDER is not fired early.
            try
            {
                _stateObj._accumulateInfoEvents = true;
                while (true)
                {
                    // TryRun cannot advance buffered tokens when the parser is unavailable.
                    // Preserve the existing HasRows=false behavior without consuming input.
                    if (_parser.State == TdsParserState.Broken || _parser.State == TdsParserState.Closed)
                    {
                        break;
                    }

                    TdsOperationStatus result;
                    if (token == TdsEnums.SQLORDER)
                    {
                        result = _parser.TryRun(RunBehavior.ReturnImmediately, command, orderDataStream, bulkCopyHandler: null, _stateObj, out _);
                    }
                    else if (token == TdsEnums.SQLINFO)
                    {
                        result = _parser.TryRun(RunBehavior.ReturnImmediately, command, dataStream: null, bulkCopyHandler: null, _stateObj, out _);
                    }
                    else
                    {
                        break;
                    }

                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    result = _stateObj.TryPeekByte(out token);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
            }
            finally
            {
                _stateObj._accumulateInfoEvents = false;
            }
            return TdsOperationStatus.Done;
        }

        private ReadOnlyCollection<DbColumn> BuildColumnSchema()
        {
            TdsColumnMetadataToken md = MetaData;
            DbColumn[] columnSchema = new DbColumn[md.Length];
            for (int i = 0; i < md.Length; i++)
            {
                TdsColumnMetadata col = md[i];
                SqlDbColumn dbColumn = new SqlDbColumn(md[i]);

                dbColumn.SqlNumericScale = col.scale == TdsEnums.UNKNOWN_PRECISION_SCALE
                    ? col.MetaType.Scale
                    : col.scale;

                if (_browseModeInfoConsumed)
                {
                    dbColumn.SqlIsAliased = col.IsDifferentName;
                    dbColumn.SqlIsKey = col.IsKey;
                    dbColumn.SqlIsHidden = col.IsHidden;
                    dbColumn.SqlIsExpression = col.IsExpression;
                }

                dbColumn.SqlDataType = GetFieldTypeInternal(col);

                dbColumn.SqlDataTypeName = GetDataTypeNameInternal(col);

                columnSchema[i] = dbColumn;
            }

            return new ReadOnlyCollection<DbColumn>(columnSchema);
        }
    }
}
