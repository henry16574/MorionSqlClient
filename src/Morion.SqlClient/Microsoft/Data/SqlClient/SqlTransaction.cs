// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/SqlTransaction/*' />
    public sealed partial class SqlTransaction : DbTransaction
    {
        private static int s_objectTypeCount; // EventSource Counter

        private readonly SqlConnection _connection;
        private readonly IsolationLevel _isolationLevel;
        private volatile bool _isFromApi;

        internal SqlTransaction(
            SqlConnectionInternal internalConnection,
            SqlConnection con,
            IsolationLevel iso,
            SqlInternalTransaction internalTransaction)
        {
            #if NETFRAMEWORK
            SqlConnection.VerifyExecutePermission();
            #endif
            _isolationLevel = iso;
            _connection = con;

            if (internalTransaction == null)
            {
                InternalTransaction = new SqlInternalTransaction(
                    internalConnection,
                    TransactionType.LocalFromAPI,
                    this);
            }
            else
            {
                Debug.Assert(internalConnection.CurrentTransaction == internalTransaction,
                    "Unexpected Parser.CurrentTransaction state!");
                InternalTransaction = internalTransaction;
                InternalTransaction.InitParent(this);
            }
        }

        #region Properties

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Connection/*' />
        public new SqlConnection Connection => IsZombied ? null : _connection;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/IsolationLevel/*' />
        public override IsolationLevel IsolationLevel
        {
            get
            {
                ZombieCheck();
                return _isolationLevel;
            }
        }

        internal SqlInternalTransaction InternalTransaction { get; private set; }

        internal bool IsZombied => InternalTransaction == null || InternalTransaction.IsCompleted || InternalTransaction.IsZombied;

        internal int ObjectId { get; } = Interlocked.Increment(ref s_objectTypeCount);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/DbConnection/*' />
        protected override DbConnection DbConnection => Connection;

        private bool IsPartialZombie => InternalTransaction != null && (InternalTransaction.IsCompleted || InternalTransaction.IsZombied);

        private SqlStatistics Statistics => _connection?.StatisticsEnabled == true ? _connection.Statistics : null;

        #endregion

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Commit/*' />
        public override void Commit()
        {
            ZombieCheck();

            using (SqlClientEventScope.Create("SqlTransaction.Commit | API | Object Id {0}", ObjectId))
            {
                SqlStatistics statistics = null;

                if (SqlClientEventSource.Log.IsCorrelationEnabled())
                {
                    SqlClientEventSource.Log.TryCorrelationTraceEvent(
                        "SqlTransaction.Commit | API | Correlation | Object Id {0}, Activity Id {1}, Client Connection Id {2}",
                        ObjectId,
                        ActivityCorrelator.Current,
                        Connection?.ClientConnectionId);
                }

                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    _isFromApi = true;

                    InternalTransaction.Commit();
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                catch (SqlException ex)
                {
                    // GitHub Issue #130 - When a timeout exception has occurred on transaction completion request,
                    // this connection may not be in reusable state.
                    // We will abort this connection and make sure it does not go back to the pool.
                    if (ex.InnerException is Win32Exception innerException && innerException.NativeErrorCode == TdsEnums.SNI_WAIT_TIMEOUT)
                    {
                        _connection.Abort(ex);
                    }
                    throw;
                }
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/DisposeDisposing/*' />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (!IsZombied && !IsPartialZombie)
                {
                    InternalTransaction.Dispose();
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
            }

            base.Dispose(disposing);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Rollback2/*' />
        public override void Rollback()
        {
            if (IsPartialZombie)
            {
                // Put something in the trace in case a customer has an issue
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlTransaction.Rollback | ADV | Object Id {0}, partial zombie no rollback required",
                    ObjectId);

                InternalTransaction = null; // Complete the deferred zombification.
            }
            else
            {
                ZombieCheck();

                SqlStatistics statistics = null;
                using (SqlClientEventScope.Create("SqlTransaction.Rollback | API | Object Id {0}", ObjectId))
                {
                    if (SqlClientEventSource.Log.IsCorrelationEnabled())
                    {
                        SqlClientEventSource.Log.TryCorrelationTraceEvent(
                            "SqlTransaction.Rollback | API | Correlation | Object Id {0}, ActivityID {1}, Client Connection Id {2}",
                            ObjectId,
                            ActivityCorrelator.Current,
                            Connection?.ClientConnectionId);
                    }

                    try
                    {

                        statistics = SqlStatistics.StartTimer(Statistics);

                        _isFromApi = true;
                        InternalTransaction.Rollback();
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                    finally
                    {
                        SqlStatistics.StopTimer(statistics);
                        _isFromApi = false;
                    }
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/RollbackTransactionName/*' />
        #if NET
        public override void Rollback(string transactionName)
        #else
        public void Rollback(string transactionName)
        #endif
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand(); // MDAC 81476
            #endif

            ZombieCheck();

            var eventScopeEnter = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create(SqlClientEventSource.Log.TryScopeEnterEvent(
                    "SqlTransaction.Rollback | API | Object Id {0}, Transaction Name='{1}', ActivityID {2}, Client Connection Id {3}",
                    ObjectId,
                    transactionName,
                    ActivityCorrelator.Current,
                    Connection?.ClientConnectionId))
                : default;
            using (eventScopeEnter)
            {
                SqlStatistics statistics = null;
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    _isFromApi = true;
                    InternalTransaction.Rollback(transactionName);
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                    _isFromApi = false;
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlTransaction.xml' path='docs/members[@name="SqlTransaction"]/Save/*' />
        #if NET
        public override void Save(string savePointName)
        #else
        public void Save(string savePointName)
        #endif
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand(); // MDAC 81476
            #endif

            ZombieCheck();

            SqlStatistics statistics = null;
            using (SqlClientEventScope.Create("SqlTransaction.Save | API | Object Id {0} | Save Point Name '{1}'", ObjectId, savePointName))
            {
                try
                {
                    statistics = SqlStatistics.StartTimer(Statistics);

                    InternalTransaction.Save(savePointName);
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
                finally
                {
                    SqlStatistics.StopTimer(statistics);
                }
            }
        }

        internal void Zombie()
        {
            // When completion occurs outside the transaction API, retain the completed internal
            // transaction so the next parameterless Rollback can succeed without another request.
            // API-initiated completion or a closed connection can clear the reference immediately.
            if (_connection.InnerConnection is SqlConnectionInternal && !_isFromApi)
            {
                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                    "SqlTransaction.Zombie | ADV | Object Id {0} yukon deferred zombie",
                    ObjectId);
            }
            else
            {
                // Complete zombification immediately.
                InternalTransaction = null;
            }
        }

        private void ZombieCheck()
        {
            // If this transaction has been completed, throw exception since it is unusable.
            if (IsZombied)
            {
                if (IsPartialZombie)
                {
                    // Clear the completed transaction before reporting that it is unusable.
                    InternalTransaction = null;
                }

                throw ADP.TransactionZombied(this);
            }
        }
    }
}
