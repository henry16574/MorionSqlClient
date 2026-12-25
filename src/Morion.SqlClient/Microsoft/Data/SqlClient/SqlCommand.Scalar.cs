// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    /// <content>
    /// This partial contains the methods related to ExecuteScalar public API.
    /// </content>
    public sealed partial class SqlCommand
    {
        #region Public/Internal Methods

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteScalar/*'/>
        public override object ExecuteScalar()
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand();
            #endif

            // Reset _pendingCancel upon entry into any Execute - used to synchronize state
            // between entry into Execute* API and the thread obtaining the stateObject.
            _pendingCancel = false;

            using var eventScope = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlCommand.ExecuteScalar | API | Object Id {0}", ObjectID)
                : default;
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.ExecuteScalar | API | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            SqlStatistics statistics = null;
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                WriteBeginExecuteEvent();

                // @TODO: Rename ds to reader
                SqlDataReader ds = IsProviderRetriable
                    ? RunExecuteReaderWithRetry(CommandBehavior.Default, RunBehavior.ReturnImmediately, returnStream: true)
                    : RunExecuteReader(CommandBehavior.Default, RunBehavior.ReturnImmediately, returnStream: true);

                object result = CompleteExecuteScalar(ds, _batchRPCMode);
                success = true;

                return result;
            }
            catch (Exception ex)
            {
                if (ex is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: true);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteScalarAsync[@name="CancellationToken"]/*'/>
        public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            // Do not use retry logic here as ExecuteReaderAsyncInternal handles retry logic
            return ExecuteScalarAsyncInternal(cancellationToken);
        }

        internal async Task<object> ExecuteScalarBatchAsync(CancellationToken cancellationToken)
        {
            SqlDataReader reader = await ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                object result = null;
                do
                {
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0)
                    {
                        // no async untyped value getter, this will work ok as long as the value is in
                        // the current packet
                        result = reader.GetValue(0);
                    }

                    if (!_batchRPCMode)
                    {
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                } while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

                return result;
            }
            finally
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }

        #endregion

        #region Private Methods

        private static object CompleteExecuteScalar(SqlDataReader reader, bool returnLastResult)
        {
            object result = null;
            try
            {
                do
                {
                    if (reader.Read() && reader.FieldCount > 0)
                    {
                        result = reader.GetValue(0);
                    }
                } while (returnLastResult && reader.NextResult());

                // Drain remaining results to ensure all error tokens are processed
                // before returning the result (fix for GH issue #3736).
                while (reader.NextResult())
                { }
            }
            finally
            {
                // Clean off the wire
                reader.Close();
            }

            return result;
        }

        private Task<object> ExecuteScalarAsyncInternal(CancellationToken cancellationToken)
        {
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.InternalExecuteScalarAsync | API | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }
            if (SqlClientEventSource.Log.IsTraceEnabled())
            {
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.ExecuteScalarAsyncInternal | API " +
                    "Object Id {0}, " +
                    "Client Connection Id {1}, " +
                    "Command Text '{2}'",
                    ObjectID,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<object>(cancellationToken);
            }

            if (!IsProviderRetriable && !_batchRPCMode)
            {
                return ExecuteScalarFastAsync(cancellationToken);
            }

            return ExecuteScalarAsyncInternalCoreAsync(cancellationToken);
        }

        private async Task<object> ExecuteScalarAsyncInternalCoreAsync(CancellationToken cancellationToken)
        {
            SqlDataReader reader = await ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                object result = null;
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0)
                {
                    result = reader.GetValue(0);
                }

                // Drain remaining results to ensure all error tokens are processed
                // before returning the result (fix for GH issue #3736).
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                }

                return result;
            }
            finally
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }

        #endregion
    }
}
