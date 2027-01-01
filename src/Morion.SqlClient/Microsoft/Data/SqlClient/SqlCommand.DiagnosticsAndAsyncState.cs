// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;


namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlCommand
    {
        #region Private Methods

        /// <summary>
        /// Writes and end execute event in Event Source.
        /// </summary>
        /// <param name="success">True if SQL command finished successfully, otherwise false.</param>
        /// <param name="sqlExceptionNumber">Number that identifies the type of error.</param>
        /// <param name="isSynchronous">
        /// True if SQL command was executed synchronously, otherwise false.
        /// </param>
        private void WriteEndExecuteEvent(bool success, int? sqlExceptionNumber, bool isSynchronous)
        {
            if (!SqlClientEventSource.Log.IsExecutionTraceEnabled())
            {
                return;
            }

            // SqlEventSource.WriteEvent(int, int, int, int) is faster than provided overload
            // SqlEventSource.WriteEvent(int, object[]). That's why we're trying to fit several
            // booleans in one integer value.

            // Success state is stored the first bit in compositeState 0x01
            int successFlag = success ? 1 : 0;

            // isSqlException is stored in the 2nd bit in compositeState 0x100
            int isSqlExceptionFlag = sqlExceptionNumber.HasValue ? 2 : 0;

            // Synchronous state is stored in the second bit in compositeState 0x10
            int synchronousFlag = isSynchronous ? 4 : 0;

            int compositeState = successFlag | isSqlExceptionFlag | synchronousFlag;

            SqlClientEventSource.Log.TryEndExecuteEvent(
                ObjectID,
                compositeState,
                sqlExceptionNumber.GetValueOrDefault(),
                _activeConnection?.ClientConnectionId);
        }

        #endregion

        internal sealed class AsyncState
        {
            // @TODO: Autoproperties
            private int _cachedAsyncCloseCount = -1;    // value of the connection's CloseCount property when the asyncResult was set; tracks when connections are closed after an async operation
            private TaskCompletionSource<object> _cachedAsyncResult = null;
            private SqlConnection _cachedAsyncConnection = null;  // Used to validate that the connection hasn't changed when end the connection;
            private SqlDataReader _cachedAsyncReader = null;
            private RunBehavior _cachedRunBehavior = RunBehavior.ReturnImmediately;
            private string _cachedSetOptions = null;
            private string _cachedEndMethod = null;
            private bool _asyncCountDecremented;

            internal AsyncState()
            {
            }

            internal SqlConnection CachedAsyncConnection => _cachedAsyncConnection;

            internal void MarkAsyncCountDecremented() => _asyncCountDecremented = true;

            internal bool TryClaimAsyncCountDecrement()
            {
                if (_asyncCountDecremented)
                {
                    return false;
                }
                _asyncCountDecremented = true;
                return true;
            }

            internal SqlDataReader CachedAsyncReader
            {
                get { return _cachedAsyncReader; }
            }
            internal RunBehavior CachedRunBehavior
            {
                get { return _cachedRunBehavior; }
            }
            internal string CachedSetOptions
            {
                get { return _cachedSetOptions; }
            }
            internal bool PendingAsyncOperation
            {
                get { return _cachedAsyncResult != null || _cachedAsyncConnection != null; }
            }
            internal string EndMethodName
            {
                get { return _cachedEndMethod; }
            }

            internal bool IsActiveConnectionValid(SqlConnection activeConnection)
            {
                return (_cachedAsyncConnection == activeConnection && _cachedAsyncCloseCount == activeConnection.CloseCount);
            }

            internal void ResetAsyncState()
            {
                if (SqlClientEventSource.Log.IsTraceEnabled())
                {
                    SqlClientEventSource.Log.TryTraceEvent("CachedAsyncState.ResetAsyncState | API | ObjectId {0}, Client Connection Id {1}, AsyncCommandInProgress={2}",
                                                           _cachedAsyncConnection?.ObjectID, _cachedAsyncConnection?.ClientConnectionId, _cachedAsyncConnection?.AsyncCommandInProgress);
                }
                _cachedAsyncCloseCount = -1;
                _cachedAsyncResult = null;
                if (_cachedAsyncConnection != null)
                {
                    _cachedAsyncConnection.AsyncCommandInProgress = false;
                    _cachedAsyncConnection = null;
                }
                _cachedAsyncReader = null;
                _cachedRunBehavior = RunBehavior.ReturnImmediately;
                _cachedSetOptions = null;
                _cachedEndMethod = null;
                _asyncCountDecremented = false;
            }

            internal void SetActiveConnectionAndResult(TaskCompletionSource<object> completion, string endMethod, SqlConnection activeConnection)
            {
                Debug.Assert(activeConnection != null,
                    "Unexpected null connection argument on SetActiveConnectionAndResult!");

                TdsParser parser = activeConnection?.Parser;

                if (SqlClientEventSource.Log.IsTraceEnabled())
                {
                    SqlClientEventSource.Log.TryTraceEvent(
                        "SqlCommand.SetActiveConnectionAndResult | API | " +
                        "Object ID {0}, " +
                        "Client Connection ID {1}, " +
                        "MARS={2}",
                        activeConnection.ObjectID,
                        activeConnection.ClientConnectionId,
                        parser?.MARSOn);
                }

                if (parser == null || parser.State == TdsParserState.Closed || parser.State == TdsParserState.Broken)
                {
                    throw ADP.ClosedConnectionError();
                }

                _cachedAsyncCloseCount = activeConnection.CloseCount;
                _cachedAsyncResult = completion;
                _asyncCountDecremented = false;

                if (!parser.MARSOn && activeConnection.AsyncCommandInProgress)
                {
                    throw SQL.MARSUnsupportedOnConnection();
                }

                _cachedAsyncConnection = activeConnection;

                // Should only be needed for non-MARS, but set anyway.
                _cachedAsyncConnection.AsyncCommandInProgress = true;
                _cachedEndMethod = endMethod;
            }

            internal void SetAsyncReaderState(SqlDataReader ds, RunBehavior runBehavior, string optionSettings)
            {
                _cachedAsyncReader = ds;
                _cachedRunBehavior = runBehavior;
                _cachedSetOptions = optionSettings;
            }
        }
    }
}
