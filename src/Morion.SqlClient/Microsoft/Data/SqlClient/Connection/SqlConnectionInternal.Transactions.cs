// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;
using IsolationLevel = System.Data.IsolationLevel;

namespace Microsoft.Data.SqlClient.Connection
{
    internal sealed partial class SqlConnectionInternal
    {
        #region Properties

        // SQLBU 415870
        //  Get the internal transaction that should be hooked to a new outer transaction
        //  during a BeginTransaction API call.  In some cases (i.e. connection is going to
        //  be reset), CurrentTransaction should not be hooked up this way.
        // TODO: (mdaigle) need to understand this property better
        private SqlInternalTransaction AvailableInternalTransaction
        {
            get => _parser._fResetConnection ? null : CurrentTransaction;
        }

        internal TimeoutTimer Timeout => _timeout;

        #endregion

        #region Public and Internal Methods

        public override DbTransaction BeginTransaction(IsolationLevel iso) =>
            BeginSqlTransaction(iso, transactionName: null, shouldReconnect: false);

        public override void ChangeDatabase(string database)
        {
            if (string.IsNullOrEmpty(database))
            {
                throw ADP.EmptyDatabaseName();
            }

            if (IsLockedForBulkCopy)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            ValidateConnectionForExecute(null);

            // MDAC 73598 - add brackets around database
            database = SqlConnection.FixupDatabaseTransactionName(database); // @TODO: Should go to a utility method
            Task executeTask = _parser.TdsExecuteSQLBatch(
                $@"USE {database}",
                ConnectionOptions.ConnectTimeout,
                _parser._physicalStateObj,
                sync: true);

            Debug.Assert(executeTask == null, "Shouldn't get a task when doing sync writes");

            _parser.Run(
                RunBehavior.UntilDone,
                cmdHandler: null,
                dataStream: null,
                bulkCopyHandler: null,
                _parser._physicalStateObj);
        }

        public override void EnlistTransaction(Transaction transaction)
        {
            ValidateConnectionForExecute(null);

            if (transaction is not null)
            {
                throw new NotSupportedException("System.Transactions enlistment is not supported in Morion.SqlClient.");
            }
        }

        internal SqlTransaction BeginSqlTransaction(
            IsolationLevel iso,
            string transactionName,
            bool shouldReconnect)
        {
            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Connection.Statistics);


                if (IsLockedForBulkCopy)
                {
                    throw SQL.ConnectionLockedForBcpEvent();
                }

                ValidateConnectionForExecute(null);

                if (HasLocalTransactionFromAPI)
                {
                    throw ADP.ParallelTransactionsNotSupported(Connection);
                }

                if (iso == IsolationLevel.Unspecified)
                {
                    // Default to ReadCommitted if unspecified.
                    iso = IsolationLevel.ReadCommitted;
                }

                SqlInternalTransaction existingInternalTx = AvailableInternalTransaction;
                SqlTransaction transaction = new(this, Connection, iso, existingInternalTx);
                SqlInternalTransaction internalTransaction = transaction.InternalTransaction;
                internalTransaction.RestoreBrokenConnection = shouldReconnect;
                try
                {
                    ExecuteTransaction(TransactionRequest.Begin, transactionName, iso, internalTransaction, false);
                }
                catch
                {
                    if (existingInternalTx is not null && ReferenceEquals(CurrentTransaction, existingInternalTx))
                    {
                        existingInternalTx.DetachParentIfMatching(transaction);
                    }
                    throw;
                }
                finally
                {
                    internalTransaction.RestoreBrokenConnection = false;
                }
                return transaction;
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        internal void BreakConnection()
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlInternalConnectionTds.BreakConnection | RES | CPOOL " +
                "Object ID {0}, " +
                "Breaking connection.",
                ObjectID);

            DoomThisConnection();   // Mark connection as unusable, so it will be destroyed
            Connection?.Close();
        }

        /// <summary>
        /// Validate the enlisted transaction state, taking into consideration the ambient
        /// transaction and transaction unbinding mode. If there is no enlisted transaction, this
        /// method is a no-op.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This method must be called while holding a lock on the SqlInternalConnection instance,
        /// to ensure we don't accidentally execute after the transaction has completed on a
        /// different thread, causing us to unwittingly execute in auto-commit mode.
        /// </para>
        /// <para>
        /// When using Explicit transaction unbinding, verify that the enlisted transaction is
        /// active and equal to the current ambient transaction.
        /// </para>
        /// <para>
        /// When using Implicit transaction unbinding, verify that the enlisted transaction is
        /// active. If it is not active, and the transaction object has been disposed, unbind from
        /// the transaction. If it is not active and not disposed, throw an exception.
        /// </para>
        /// </remarks>
        internal void CheckEnlistedTransactionBinding()
        {
            // If we are enlisted in a transaction, check that transaction is active.
            // When using explicit transaction unbinding, also verify that the enlisted transaction
            // is the current transaction.
            Transaction enlistedTransaction = EnlistedTransaction;

            if (enlistedTransaction != null)
            {
                if (ConnectionOptions.TransactionBinding is SqlConnectionOptions.TransactionBindingEnum.ExplicitUnbind)
                {
                    Transaction currentTransaction = Transaction.Current;
                    if (enlistedTransaction.TransactionInformation.Status != TransactionStatus.Active || !enlistedTransaction.Equals(currentTransaction))
                    {
                        throw ADP.TransactionConnectionMismatch();
                    }
                }
                else
                {
                    // Implicit transaction unbind
                    if (enlistedTransaction.TransactionInformation.Status != TransactionStatus.Active)
                    {
                        if (EnlistedTransactionDisposed)
                        {
                            DetachTransaction(enlistedTransaction, isExplicitlyReleasing: true);
                        }
                        else
                        {
                            throw ADP.TransactionCompletedButNotDisposed();
                        }
                    }
                }
            }
        }

        internal void DecrementAsyncCount()
        {
            Debug.Assert(_asyncCommandCount > 0);
            Interlocked.Decrement(ref _asyncCommandCount);
        }

        internal void DisconnectTransaction(SqlInternalTransaction internalTransaction) =>
            _parser?.DisconnectTransaction(internalTransaction);

        // @TODO: Make internal by making the DbConnectionInternal implementation internal
        public override void Dispose()
        {
            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                "SqlInternalConnectionTds.Dispose | ADV | " +
                "Object ID {0} disposing",
                ObjectID);

            try
            {
                // Guard against multiple concurrent dispose calls -- Delegated Transactions might
                // cause this.
                TdsParser parser = Interlocked.Exchange(ref _parser, null);

                Debug.Assert(parser is not null && _fConnectionOpen || parser is null && !_fConnectionOpen,
                    "Unexpected state on dispose");

                parser?.Disconnect();
            }
            finally
            {
                // Close will always close, even if exception is thrown.

                // Mark internal connection as closed
                _fConnectionOpen = false;
            }

            base.Dispose();
        }

        internal void EnlistNull()
        {
            IsEnlistedInTransaction = false;
            EnlistedTransaction = null;
        }

        internal void ExecuteTransaction(
            TransactionRequest transactionRequest,
            string name,
            System.Data.IsolationLevel iso,
            SqlInternalTransaction internalTransaction,
            bool isDelegateControlRequest)
        {
            if (IsConnectionDoomed)
            {
                // Doomed means we can't do anything else...
                if (transactionRequest is TransactionRequest.Rollback or
                                          TransactionRequest.IfRollback)
                {
                    return;
                }

                throw SQL.ConnectionDoomed();
            }

            if (IsLockedForBulkCopy)
            {
                throw SQL.ConnectionLockedForBcpEvent();
            }

            string transactionName = name ?? string.Empty;

            ExecuteTransactionInternal(transactionRequest, transactionName, iso, internalTransaction, isDelegateControlRequest);
        }

        internal override void AddWeakReference(object value, int tag)
        {
            TdsParser parser = _parser;
            if (parser is not null && !parser.MARSOn)
            {
                if (tag == SqlReferenceCollection.CommandTag && value is SqlCommand cmd)
                {
                    if (Interlocked.CompareExchange(ref _activeFastCommand, cmd, null) is null)
                    {
                        return;
                    }
                }
                else if (tag == SqlReferenceCollection.DataReaderTag && value is SqlDataReader reader)
                {
                    if (Interlocked.CompareExchange(ref _fastReaderState, 1, 0) == 0)
                    {
                        _activeFastReader.SetTarget(reader);
                        Volatile.Write(ref _fastReaderState, 2);
                        return;
                    }
                    // Reclaim slot if a previously abandoned reader was garbage collected.
                    if (Volatile.Read(ref _fastReaderState) == 2 &&
                        !_activeFastReader.TryGetTarget(out _) &&
                        Interlocked.CompareExchange(ref _fastReaderState, 1, 2) == 2)
                    {
                        if (!_activeFastReader.TryGetTarget(out _))
                        {
                            _activeFastReader.SetTarget(reader);
                            Volatile.Write(ref _fastReaderState, 2);
                            return;
                        }
                        Volatile.Write(ref _fastReaderState, 2);
                    }
                }
            }

            base.AddWeakReference(value, tag);
        }

        internal override void RemoveWeakReference(object value)
        {
            if (value is SqlCommand cmd)
            {
                if (ReferenceEquals(Volatile.Read(ref _activeFastCommand), cmd) &&
                    Interlocked.CompareExchange(ref _activeFastCommand, null, cmd) == cmd)
                {
                    return;
                }
            }
            else if (value is SqlDataReader reader)
            {
                if (Volatile.Read(ref _fastReaderState) == 2 &&
                    _activeFastReader.TryGetTarget(out SqlDataReader current) &&
                    ReferenceEquals(current, reader) &&
                    Interlocked.CompareExchange(ref _fastReaderState, 1, 2) == 2)
                {
                    if (_activeFastReader.TryGetTarget(out current) && ReferenceEquals(current, reader))
                    {
                        _activeFastReader.SetTarget(null);
                        Volatile.Write(ref _fastReaderState, 0);
                        return;
                    }
                    Volatile.Write(ref _fastReaderState, 2);
                }
            }

            if (ReferenceCollection is not null)
            {
                base.RemoveWeakReference(value);
            }
        }

        internal SqlDataReader FindLiveReader(SqlCommand command)
        {
            if (Volatile.Read(ref _fastReaderState) == 2 &&
                _activeFastReader.TryGetTarget(out SqlDataReader fastReader))
            {
                if (!fastReader.IsClosed && (command is null || ReferenceEquals(command, fastReader.Command)))
                {
                    return fastReader;
                }
            }

            SqlReferenceCollection referenceCollection = (SqlReferenceCollection)ReferenceCollection;
            return referenceCollection?.FindLiveReader(command);
        }

        /// <summary>
        /// Called by SqlConnection.RepairConnection which is a relatively expensive way of repair
        /// inner connection prior to execution of request, used from EnlistTransaction,
        /// EnlistDistributedTransaction and ChangeDatabase.
        /// </summary>
        internal bool GetSessionAndReconnectIfNeeded(SqlConnection parent, int timeout = 0) // @TODO: Return value is never used
        {
            Debug.Assert(!ThreadHasParserLockForClose, "Cannot call this method if caller has parser lock");

            if (ThreadHasParserLockForClose)
            {
                // We cannot restore if we cannot release lock
                return false;
            }

            _parserLock.Wait(canReleaseFromAnyThread: false);

            // In case of error, let the connection know that we already own the parser lock
            ThreadHasParserLockForClose = true;
            bool releaseConnectionLock = true;

            try
            {
                Task reconnectTask = parent.ValidateAndReconnect(
                    () =>
                    {
                        ThreadHasParserLockForClose = false;
                        _parserLock.Release();
                        releaseConnectionLock = false;
                    },
                    timeout);

                if (reconnectTask != null)
                {
                    AsyncHelper.WaitForCompletion(reconnectTask, timeout);
                    return true;
                }

                return false;
                // @TODO: CER Exception Handling was removed here (see GH#3581)
            }
            finally
            {
                if (releaseConnectionLock)
                {
                    ThreadHasParserLockForClose = false;
                    _parserLock.Release();
                }
            }
        }

        internal void IncrementAsyncCount()
        {
            Interlocked.Increment(ref _asyncCommandCount);
        }

        internal override bool IsConnectionAlive(bool throwOnException) =>
            _parser._physicalStateObj.IsConnectionAlive(throwOnException);

        // @TODO: It seems fishy to have an entire environment change processor in here. Maybe either have specialized callbacks for specific scenarios, or maybe have the connection register with the parser what env changes it can handle? Idk, just seems a bit weird to do low-level stuff up here.
        internal void OnEnvChange(SqlEnvChange rec)
        {
            Debug.Assert(!IgnoreEnvChange, "This function should not be called if IgnoreEnvChange is set!");

            switch (rec._type)
            {
                case TdsEnums.ENV_DATABASE:
                    // If connection is not open and recovery is not in progress, store the server
                    // value as the original.
                    if (!_fConnectionOpen && _recoverySessionData == null)
                    {
                        _originalDatabase = rec._newValue;
                    }

                    CurrentDatabase = rec._newValue;
                    _databaseEnvChangeReceived = true;
                    break;

                case TdsEnums.ENV_LANG:
                    // If connection is not open and recovery is not in progress, store the server
                    // value as the original.
                    if (!_fConnectionOpen && _recoverySessionData == null)
                    {
                        _originalLanguage = rec._newValue;
                    }

                    _currentLanguage = rec._newValue;
                    break;

                case TdsEnums.ENV_PACKETSIZE:
                    PacketSize = int.Parse(rec._newValue, CultureInfo.InvariantCulture);
                    break;

                case TdsEnums.ENV_COLLATION:
                    if (_currentSessionData != null)
                    {
                        _currentSessionData._collation = rec._newCollation;
                    }
                    break;

                case TdsEnums.ENV_CHARSET:
                case TdsEnums.ENV_LOCALEID:
                case TdsEnums.ENV_COMPFLAGS:
                case TdsEnums.ENV_BEGINTRAN:
                case TdsEnums.ENV_COMMITTRAN:
                case TdsEnums.ENV_ROLLBACKTRAN:
                case TdsEnums.ENV_ENLISTDTC:
                case TdsEnums.ENV_DEFECTDTC:
                    // Only used on parser
                    // @TODO: Well ... why do they have cases here? Why are they in the middle of everything? Why aren't other skipped cases handled here??
                    break;

                case TdsEnums.ENV_LOGSHIPNODE:
                    #if NET
                    if (ConnectionOptions.ApplicationIntent == ApplicationIntent.ReadOnly)
                    {
                        throw SQL.ROR_FailoverNotSupportedServer(this);
                    }
                    #endif

                    ServerProvidedFailoverPartner = rec._newValue;
                    break;

                case TdsEnums.ENV_PROMOTETRANSACTION:
                    byte[] dtcToken;
                    if (rec._newBinRented)
                    {
                        dtcToken = new byte[rec._newLength];
                        Buffer.BlockCopy(rec._newBinValue, 0, dtcToken, 0, dtcToken.Length);
                    }
                    else
                    {
                        dtcToken = rec._newBinValue;
                        rec._newBinValue = null;
                    }
                    PromotedDtcToken = dtcToken;
                    break;

                case TdsEnums.ENV_TRANSACTIONENDED:
                    break;

                case TdsEnums.ENV_TRANSACTIONMANAGERADDRESS:
                    // Ignore transaction manager address notifications.
                    break;

                case TdsEnums.ENV_SPRESETCONNECTIONACK:
                    // Connection is being reset
                    _currentSessionData?.Reset();
                    break;

                case TdsEnums.ENV_USERINSTANCE:
                    _instanceName = rec._newValue;
                    break;

                case TdsEnums.ENV_ROUTING:
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnEnvChange | ADV | " +
                        "Object ID {0}, " +
                        "Received routing info",
                        ObjectID);

                    if (string.IsNullOrEmpty(rec._newRoutingInfo.ServerName) ||
                        rec._newRoutingInfo.Protocol != 0 ||
                        rec._newRoutingInfo.Port == 0)
                    {
                        throw SQL.ROR_InvalidRoutingInfo(this);
                    }

                    RoutingInfo = rec._newRoutingInfo;
                    break;

                case TdsEnums.ENV_ENHANCEDROUTING:
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "SqlInternalConnectionTds.OnEnvChange | ADV | " +
                        "Object ID {0}, " +
                        "Received enhanced routing info",
                        ObjectID);

                    if (string.IsNullOrEmpty(rec._newRoutingInfo.ServerName) ||
                        string.IsNullOrEmpty(rec._newRoutingInfo.DatabaseName) ||
                        rec._newRoutingInfo.Protocol != 0 ||
                        rec._newRoutingInfo.Port == 0)
                    {
                        throw SQL.ROR_InvalidEnhancedRoutingInfo(this);
                    }

                    RoutingInfo = rec._newRoutingInfo;
                    break;

                default:
                    Debug.Fail("Missed token in EnvChange!");
                    break;
            }
        }

        /// <summary>
        /// If wrapCloseInAction is defined, then the action it defines will be run with the
        /// connection close action passed in as a parameter. The close action also supports being
        /// run asynchronously.
        /// </summary>
        internal void OnError(SqlException exception, bool breakConnection, Action<Action> wrapCloseInAction = null)
        {
            if (breakConnection)
            {
                DoomThisConnection();
            }

            SqlConnection connection = Connection;
            if (connection != null)
            {
                connection.OnError(exception, breakConnection, wrapCloseInAction);
            }
            else if (exception.Class >= TdsEnums.MIN_ERROR_CLASS)
            {
                // It is an error, and should be thrown.  Class of TdsEnums.MIN_ERROR_CLASS
                // or above is an error, below TdsEnums.MIN_ERROR_CLASS denotes an info message.
                throw exception;
            }
        }
        #endregion
    }
}
