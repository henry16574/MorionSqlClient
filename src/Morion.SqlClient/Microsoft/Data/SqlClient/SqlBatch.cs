// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;

namespace Microsoft.Data.SqlClient
{
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/SqlBatch/*'/>
    public class SqlBatch : DbBatch
    {
        private SqlCommand _batchCommand;
        private bool _isPooledBatchCommand;
        private List<SqlBatchCommand> _commands;
        private SqlBatchCommandCollection _providerCommands;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ctor1/*'/>
        public SqlBatch()
        {
            _batchCommand = new SqlCommand();
        }
        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ctor2/*'/>
        public SqlBatch(SqlConnection connection = null, SqlTransaction transaction = null)
        {
            if (connection?.InnerConnection is Microsoft.Data.SqlClient.Connection.SqlConnectionInternal internalConn)
            {
                _batchCommand = internalConn.CachedContexts.TakeBatchCommand() ?? new SqlCommand();
                _isPooledBatchCommand = true;
            }
            else
            {
                _batchCommand = new SqlCommand();
            }
            Connection = connection;
            Transaction = transaction;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/DbBatchCommands/*'/>
        protected override DbBatchCommandCollection DbBatchCommands => BatchCommands;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/CreateDbBatchCommand/*'/>
        protected override DbBatchCommand CreateDbBatchCommand() => new SqlBatchCommand();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Timeout/*'/>
        public override int Timeout
        {
            get
            {
                CheckDisposed();
                return _batchCommand.CommandTimeout;
            }
            set
            {
                CheckDisposed();
                _batchCommand.CommandTimeout = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/BatchCommands/*'/>
        public new SqlBatchCommandCollection BatchCommands => _providerCommands != null ? _providerCommands : _providerCommands = new SqlBatchCommandCollection(Commands); // Commands call will check disposed

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/DbConnection/*'/>
        protected override DbConnection DbConnection
        {
            get
            {
                CheckDisposed();
                return Connection;
            }
            set
            {
                CheckDisposed();
                Connection = (SqlConnection)value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/DbTransaction/*'/>
        protected override DbTransaction DbTransaction
        {
            get
            {
                CheckDisposed();
                return Transaction;
            }
            set
            {
                CheckDisposed();
                Transaction = (SqlTransaction)value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Cancel/*'/>
        public override void Cancel()
        {
            CheckDisposed();
            _batchCommand.Cancel();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteNonQuery/*'/>
        public override int ExecuteNonQuery()
        {
            CheckDisposed();
            SetupBatchCommandExecute();
            return _batchCommand.ExecuteNonQuery();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteNonQueryAsync/*'/>
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            SetupBatchCommandExecute();
            return _batchCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteScalar/*'/>
        public override object ExecuteScalar()
        {
            CheckDisposed();
            SetupBatchCommandExecute();
            return _batchCommand.ExecuteScalar();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteScalarAsync/*'/>
        public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            SetupBatchCommandExecute();
            return _batchCommand.ExecuteScalarBatchAsync(cancellationToken);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Prepare/*'/>
        public override void Prepare()
        {
            CheckDisposed();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/PrepareAsync/*'/>
        public override Task PrepareAsync(CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            return Task.CompletedTask;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Dispose/*'/>
        public override void Dispose()
        {
            SqlCommand cmd = _batchCommand;
            if (cmd is not null)
            {
                if (cmd.CanSafelyPoolAfterBatchDispose())
                {
                    cmd.ClearBatchCommand();
                    if (_isPooledBatchCommand && cmd.Connection?.InnerConnection is Microsoft.Data.SqlClient.Connection.SqlConnectionInternal internalConn)
                    {
                        cmd.ReturnCachedAsyncState(cmd.Connection);
                        cmd.SetBatchRPCMode(false);
                        cmd.CommandText = string.Empty;
                        cmd.CommandTimeout = ADP.DefaultCommandTimeout;
                        cmd.Transaction = null;
                        cmd.Connection = null;
                        internalConn.CachedContexts.ReturnBatchCommand(cmd);
                    }
                    else
                    {
                        cmd.Dispose();
                    }
                }
                _batchCommand = null;
            }
            _providerCommands = null;
            _commands?.Clear();
            _commands = null;
            base.Dispose();
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Commands/*'/>
        public List<SqlBatchCommand> Commands
        {
            get
            {
                CheckDisposed();
                return _commands ??= new List<SqlBatchCommand>(8);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Connection/*'/>
        public new SqlConnection Connection
        {
            get
            {
                CheckDisposed();
                return _batchCommand.Connection;
            }
            set
            {
                CheckDisposed();
                _batchCommand.Connection = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/Transaction/*'/>
        public new SqlTransaction Transaction
        {
            get
            {
                CheckDisposed();
                return _batchCommand.Transaction;
            }
            set
            {
                CheckDisposed();
                _batchCommand.Transaction = value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteReader[@name="NoParameter"]/*'/>
        public SqlDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteReader[@name="BehaviorParameter"]/*'/>
        public new SqlDataReader ExecuteReader(CommandBehavior behavior)
        {
            ValidateExecuteCommandBehavior(nameof(ExecuteReader), behavior);

            CheckDisposed();
            SetupBatchCommandExecute();
            return _batchCommand.ExecuteReader(behavior);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteReaderAsync[@name="NoParameter"]/*'/>
        public new Task<SqlDataReader> ExecuteReaderAsync(CancellationToken cancellationToken = default) => ExecuteReaderAsync(CommandBehavior.Default, cancellationToken);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteReaderAsync[@name="BehaviorParameter"]/*'/>
        public new Task<SqlDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken = default)
        {
            ValidateExecuteCommandBehavior(nameof(ExecuteReaderAsync), behavior);

            CheckDisposed();
            SetupBatchCommandExecute();
            return _batchCommand.ExecuteReaderAsync(behavior, cancellationToken);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteDbDataReader/*'/>
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlBatch.xml' path='docs/members[@name="SqlBatch"]/ExecuteDbDataReaderAsync/*'/>
        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
            await ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);

        private void CheckDisposed()
        {
            if (_batchCommand is null)
            {
                throw ADP.ObjectDisposed(this);
            }
        }

        private void SetupBatchCommandExecute()
        {
            SqlConnection connection = Connection;
            if (connection is null)
            {
                throw ADP.ConnectionRequired(nameof(SetupBatchCommandExecute));
            }
            if (_commands is null) 
            {
                throw ADP.InvalidOperation(StringsHelper.GetString(Strings.ADP_NoSqlBatchCommandList));
            }
            _batchCommand.Connection = Connection;
            _batchCommand.Transaction = Transaction;
            _batchCommand.SetBatchRPCMode(true, _commands.Count);
            if (_batchCommand.HasParameters)
            {
                _batchCommand.Parameters.Clear();
            }
            _batchCommand.AddBatchCommands(_commands);
            _batchCommand.SetBatchRPCModeReadyToExecute();
        }

        /// <summary>
        /// Validates that the provided <see cref="CommandBehavior"/> is compatible with <see cref="SqlBatch"/>.
        /// </summary>
        /// <param name="method">The name of the calling method for error reporting.</param>
        /// <param name="behavior">The behavior flags to validate.</param>
        /// <remarks>
        /// <para>
        /// Supported values at the batch level are <see cref="CommandBehavior.Default"/>,
        /// <see cref="CommandBehavior.SequentialAccess"/>, <see cref="CommandBehavior.CloseConnection"/>,
        /// or a bitwise combination of <see cref="CommandBehavior.SequentialAccess"/> and <see cref="CommandBehavior.CloseConnection"/>.
        /// </para>
        /// <para>
        /// To apply other behaviors (such as <see cref="CommandBehavior.SingleRow"/> or <see cref="CommandBehavior.SchemaOnly"/>), 
        /// they must be set on individual <see cref="SqlBatchCommand"/> instances within the batch.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when the behavior value is invalid or unsupported at the batch level.</exception>
        internal static void ValidateExecuteCommandBehavior(string method, CommandBehavior behavior)
        {
            if (0 != (behavior & ~(CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection)))
            {
                ADP.ValidateCommandBehavior(behavior);
                throw ADP.NotSupportedCommandBehavior(behavior & ~(CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection), method);
            }
        }
    }
}
