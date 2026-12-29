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
    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/SqlCommand/*'/>
    /// <content>
    /// This partial contains the general-purpose public API methods and shared components of the
    /// SqlCommand class: constants, member variables, properties, and helper methods that are used
    /// across the other partials.
    /// The class is split into multiple partials to separate related functionality such that the
    /// files are small enough to be digestible by engineers.
    /// </content>
    [DefaultEvent("RecordsAffected")]
    [DesignerCategory("")]
    [ToolboxItem(true)]
    public sealed partial class SqlCommand : DbCommand, ICloneable
    {
        #region Constants

        // @TODO: Rename to match naming conventions
        private const int MaxRPCNameLength = 1046;

        // @TODO: Make property (externally visible fields are bad)
        internal static readonly Action<object> s_cancelIgnoreFailure = CancelIgnoreFailureCallback;

        /// <summary>
        /// Pre-boxed invalid prepare handle - used to optimize boxing behavior.
        /// </summary>
        private static readonly object s_cachedInvalidPrepareHandle = (object)-1;

        /// <summary>
        /// Provides compile-time constants for the names of the columns for use by
        /// DeriveParameters.
        /// </summary>
        private static class ProcParamsColumns
        {
            public const string ParameterName = "PARAMETER_NAME";
            public const string ParameterType = "PARAMETER_TYPE";
            public const string ManagedDataType = "MANAGED_DATA_TYPE";
            public const string CharacterMaximumLength = "CHARACTER_MAXIMUM_LENGTH";
            public const string NumericPrecision = "NUMERIC_PRECISION";
            public const string NumericScale = "NUMERIC_SCALE";
            public const string TypeCatalogName = "TYPE_CATALOG_NAME";
            public const string TypeSchemaName = "TYPE_SCHEMA_NAME";
            public const string TypeName = "TYPE_NAME";
            public const string XmlSchemaCollectionCatalogName = "XML_CATALOGNAME";
            public const string XmlSchemaCollectionSchemaName = "XML_SCHEMANAME";
            public const string XmlSchemaCollectionName = "XML_SCHEMACOLLECTIONNAME";
            public const string DateTimeScale = "SS_DATETIME_PRECISION";
        }

        #endregion

        #region Fields

        // @TODO: Rename _batchRpcMode to follow pattern
        private bool _batchRPCMode;

        /// <summary>
        /// Cached information for asynchronous execution.
        /// </summary>
        private AsyncState _cachedAsyncState = null;

        private int _currentlyExecutingBatch;

        /// <summary>
        /// Number of instances of SqlCommand that have been created. Used to generate ObjectId
        /// </summary>
        private static int _objectTypeCount = 0;

        /// <summary>
        /// Connection that will be used to process the current instance.
        /// </summary>
        private SqlConnection _activeConnection;

        /// <summary>
        /// Cut down on object creation and cache all the cached metadata
        /// </summary>
        private TdsColumnMetadataToken _cachedMetaData;

        /// <summary>
        /// Text to execute when executing the command.
        /// </summary>
        private string _commandText;

        /// <summary>
        /// Maximum amount of time, in seconds, the command will execute before timing out.
        /// </summary>
        private int? _commandTimeout;

        /// <summary>
        /// Type of the command to execute.
        /// </summary>
        private CommandType _commandType;

        /// <summary>
        /// By default, the cmd object is visible on the design surface (i.e. VS7 Server Tray) to
        /// limit the number of components that clutter the design surface, when the DataAdapter
        /// design wizard generates the insert/update/delete commands it will set the
        /// DesignTimeVisible property to false so that cmds won't appear as individual objects
        /// </summary>
        // @TODO: Make auto-property
        private bool _designTimeInvisible;

        /// <summary>
        /// True if the user changes the command text or number of parameters after the command has
        /// already prepared.
        /// </summary>
        // @TODO: Consider renaming "_IsUserDirty"
        private bool _dirty = false;

        /// <summary>
        /// Current state of preparation of the command.
        /// By default, assume the user is not sharing a connection so the command has not been prepared.
        /// </summary>
        private EXECTYPE _execType = EXECTYPE.UNPREPARED;

        /// <summary>
        /// On 8.0 and above the Prepared state cannot be left. Once a command is prepared it will
        /// always be prepared. A change in parameters, command text, etc (IsDirty) automatically
        /// causes a hidden prepare.
        /// </summary>
        private bool _hiddenPrepare = false;

        /// <summary>
        /// _inPrepare will be set immediately before the actual prepare is done. The OnReturnValue
        /// function will test this flag to determine whether the returned value is a
        /// _prepareHandle or something else.
        /// </summary>
        // @TODO: Make auto-property
        private bool _inPrepare = false;


        /// <summary>
        /// Parameters that have been added to the current instance.
        /// </summary>
        private SqlParameterCollection _parameters;

        /// <summary>
        /// Volatile bool used to synchronize with cancel thread the state change of an executing
        /// command going from pre-processing to obtaining a stateObject. The cancel
        /// synchronization we require in the command is only from entering an Execute* API to
        /// obtaining a stateObj. Once a stateObj is successfully obtained, cancel synchronization
        /// is handled by the stateObject.
        /// </summary>
        private volatile bool _pendingCancel;

        // Covers asynchronous setup/write completion before the read stage publishes its result.
        private bool _asyncReadStagePending;

        /// <summary>
        /// Number of times the connection was closed when the command was prepared. Used to
        /// determine if the connection has closed between prepare and execute.
        /// </summary>
        private int _preparedConnectionCloseCount = -1;

        /// <summary>
        /// Number of times the connection was reconnected when the command was prepared. Used to
        /// determine if the connection has reconnected between prepare and execute.
        /// </summary>
        private int _preparedConnectionReconnectCount = -1;

        /// <summary>
        /// the handle of a prepared command. Apparently there can be multiple prepared commands at
        /// a time - a feature that we do not support yet. This is an int which is used in the
        /// object typed SqlParameter.Value field, avoid repeated boxing by storing in a box.
        /// </summary>
        private object _prepareHandle = s_cachedInvalidPrepareHandle;

        /// <summary>
        /// Coordinates atomic ownership of reconnect completion between execution continuation,
        /// cancellation, and timeout handlers.
        /// </summary>
        private sealed class ReconnectGate
        {
            // 0 = Pending, 1 = ClaimedForExecution, 2 = Terminated
            private int _state;
            internal readonly TaskCompletionSource<object> Completion;

            internal ReconnectGate(TaskCompletionSource<object> completion) =>
                Completion = completion;

            internal bool TryClaimExecution() =>
                Interlocked.CompareExchange(ref _state, 1, 0) == 0;

            internal bool TryCancel() =>
                Interlocked.CompareExchange(ref _state, 2, 0) == 0 && Completion.TrySetCanceled();

            internal bool TrySetTimeout(Exception ex) =>
                Interlocked.CompareExchange(ref _state, 2, 0) == 0 && Completion.TrySetException(ex);

            internal void MarkTerminated() =>
                Interlocked.CompareExchange(ref _state, 2, 0);
        }

        /// <summary>
        /// Last TaskCompletionSource for reconnect task - use for cancellation only.
        /// </summary>
        // @TODO: Ideally we should have this as a Task.
        private TaskCompletionSource<object> _reconnectionCompletionSource = null;

        /// <summary>
        /// Atomic gate paired with <see cref="_reconnectionCompletionSource"/> to prevent
        /// concurrent execution after cancel or timeout wins.
        /// </summary>
        private ReconnectGate _reconnectionGate = null;

        /// <summary>
        /// Retry logic provider to use for execution of the current instance.
        /// </summary>
        private SqlRetryLogicBaseProvider _retryLogicProvider;

        /// <summary>
        /// Sql reader will pull this value out for each NextResult call. It is not cumulative.
        /// _rowsAffected is cumulative for ExecuteNonQuery across all rpc batches
        /// </summary>
        // @TODO: Use int? and replace -1 usage with null
        private int _rowsAffected = -1;

        /// <summary>
        /// Used for RPC executes.
        /// </summary>
        // @TODO: This is very unclear why it needs to be an array
        private _SqlRPC[] _rpcArrayOf1 = null;

        internal bool HasParameters => _parameters is { Count: > 0 };

        // @TODO: Rename to match naming conventions
        // @TODO: This could probably be an array
        private List<_SqlRPC> _RPCList;

        /// <summary>
        /// TDS session the current instance is using.
        /// </summary>
        private TdsParserStateObject _stateObj;

        /// <summary>
        /// Event to call when a statement completes.
        /// </summary>
        // @TODO: Make auto-event?
        private StatementCompletedEventHandler _statementCompletedEventHandler;

        /// <summary>
        /// Current transaction the command is participating in.
        /// </summary>
        private SqlTransaction _transaction;

        /// <summary>
        /// How command results are applied to a DataRow when used by the update method of
        /// DbDataAdapter.
        /// </summary>
        private UpdateRowSource _updatedRowSource = UpdateRowSource.Both;

        #endregion

        #region Constructors

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ctor[@name="default"]/*'/>
        public SqlCommand()
        {
            GC.SuppressFinalize(this);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ctor[@name="cmdTextString"]/*'/>
        public SqlCommand(string cmdText)
            : this()
        {
            // CodeQL [SM03934] Executing user-supplied SQL commands is a core feature of a SQL driver.
            CommandText = cmdText;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ctor[@name="cmdTextStringAndSqlConnection"]/*'/>
        public SqlCommand(string cmdText, SqlConnection connection)
            : this()
        {
            // CodeQL [SM03934] Executing user-supplied SQL commands is a core feature of a SQL driver.
            CommandText = cmdText;
            Connection = connection;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ctor[@name="cmdTextStringAndSqlConnectionAndSqlTransaction"]/*'/>
        public SqlCommand(string cmdText, SqlConnection connection, SqlTransaction transaction)
            : this()
        {
            // CodeQL [SM03934] Executing user-supplied SQL commands is a core feature of a SQL driver.
            CommandText = cmdText;
            Connection = connection;
            Transaction = transaction;
        }

        private SqlCommand(SqlCommand from)
        {
            // CodeQL [SM03934] Executing user-supplied SQL commands is a core feature of a SQL driver.
            CommandText = from.CommandText;
            CommandTimeout = from.CommandTimeout;
            CommandType = from.CommandType;
            Connection = from.Connection;
            DesignTimeVisible = from.DesignTimeVisible;
            Transaction = from.Transaction;
            UpdatedRowSource = from.UpdatedRowSource;

            SqlParameterCollection parameters = Parameters;
            foreach (object parameter in from.Parameters)
            {
                object parameterToAdd = parameter is ICloneable cloneableParameter
                    ? cloneableParameter.Clone()
                    : parameter;
                parameters.Add(parameterToAdd);
            }
        }

        #endregion

        #region Events

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/StatementCompleted/*'/>
        [ResCategory(nameof(Strings.DataCategory_StatementCompleted))]
        [ResDescription(nameof(Strings.DbCommand_StatementCompleted))]
        public event StatementCompletedEventHandler StatementCompleted
        {
            add
            {
                _statementCompletedEventHandler += value;
            }
            remove
            {
                _statementCompletedEventHandler -= value;
            }
        }

        #endregion

        #region Enums

        // @TODO: Rename to match naming conventions
        private enum EXECTYPE
        {
            /// <summary>
            /// Execute unprepared commands, all server versions (results in sp_execsql call)
            /// </summary>
            UNPREPARED,

            /// <summary>
            /// Prepare and execute command, 8.0 and above only  (results in sp_prepexec call)
            /// </summary>
            PREPAREPENDING,

            /// <summary>
            /// execute prepared commands, all server versions   (results in sp_exec call)
            /// </summary>
            PREPARED,
        }

        #endregion

        #region Public Properties

        internal void ResetCommandTimeoutForPool() => _commandTimeout = null;

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CommandTimeout/*'/>
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.DbCommand_CommandTimeout))]
        public override int CommandTimeout
        {
            get => _commandTimeout ?? DefaultCommandTimeout;
            set
            {
                if (value < 0)
                {
                    throw ADP.InvalidCommandTimeout(value);
                }

                if (value != _commandTimeout)
                {
                    PropertyChanging();
                    _commandTimeout = value;
                }

                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.Set_CommandTimeout | API | " +
                    "Object Id {0}, " +
                    "Command Timeout value {1}, " +
                    "Client Connection Id {2}",
                    ObjectID,
                    value,
                    Connection?.ClientConnectionId);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CommandText/*'/>
        [DefaultValue("")]
        [RefreshProperties(RefreshProperties.All)]
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.DbCommand_CommandText))]
        public override string CommandText
        {
            get => _commandText ?? string.Empty;
            set
            {
                if (_commandText != value)
                {
                    PropertyChanging();
                    _commandText = value;
                }

                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.Set_CommandText | API | " +
                    "Object Id {0}, " +
                    "String Value = '{1}', " +
                    "Client Connection Id {2}",
                    ObjectID,
                    value,
                    Connection?.ClientConnectionId);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CommandType/*'/>
        [DefaultValue(CommandType.Text)]
        [RefreshProperties(RefreshProperties.All)]
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.DbCommand_CommandType))]
        public override CommandType CommandType
        {
            get => _commandType != 0 ? _commandType : CommandType.Text;
            set
            {
                if (_commandType != value)
                {
                    switch (value)
                    {
                        case CommandType.Text:
                        case CommandType.StoredProcedure:
                            PropertyChanging();
                            _commandType = value;
                            break;
                        case CommandType.TableDirect:
                            throw SQL.NotSupportedCommandType(value);
                        default:
                            throw ADP.InvalidCommandType(value);
                    }

                    // @TODO: Either move this outside the if block or move all the other instances inside the if block.
                    SqlClientEventSource.Log.TryTraceEvent(
                        "SqlCommand.Set_CommandType | API | " +
                        "Object Id {0}, " +
                        "Command Type value {1}, " +
                        "Client Connection Id {2}",
                        ObjectID,
                        (int)value,
                        Connection?.ClientConnectionId);
                }
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Connection/*'/>
        [DefaultValue(null)]
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.DbCommand_Connection))]
        public new SqlConnection Connection
        {
            get => _activeConnection;
            set
            {
                // Don't allow the connection to be changed while in an async operation
                // @TODO: Factor out
                if (_activeConnection != value && _activeConnection != null)
                {
                    // If new value...
                    if (_asyncReadStagePending || (_cachedAsyncState != null && _cachedAsyncState.PendingAsyncOperation))
                    {
                        // If in pending async state, throw.
                        throw SQL.CannotModifyPropertyAsyncOperationInProgress();
                    }
                }

                // Check to see if the currently set transaction has completed. If so, null out
                // our local reference.
                if (_transaction?.Connection is null)
                {
                    _transaction = null;
                }

                if (IsPrepared)
                {
                    if (_activeConnection != value && _activeConnection != null)
                    {
                        try
                        {
                            Unprepare();
                        }
                        // @TODO: CER Exception Handling was removed here (see GH#3581)
                        catch (Exception)
                        {
                            // We do not really care about errors in unprepare (maybe the old
                            // connection went bad?)
                        }
                        finally
                        {
                            // Clean prepare status (even successful unprepare does not do that)
                            // @TODO: ... but it does?
                            _prepareHandle = s_cachedInvalidPrepareHandle;
                            _execType = EXECTYPE.UNPREPARED;
                        }
                    }
                }

                _activeConnection = value;

                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.Set_Connection | API | " +
                    "Object Id {0}, " +
                    "Client Connection Id {1}",
                    ObjectID,
                    value?.ClientConnectionId);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/DesignTimeVisible/*'/>
        [DefaultValue(true)]
        [DesignOnly(true)]
        [Browsable(false)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public override bool DesignTimeVisible
        {
            get => !_designTimeInvisible;
            set
            {
                _designTimeInvisible = !value;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/EnableOptimizedParameterBinding/*'/>
        public bool EnableOptimizedParameterBinding { get; set; }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Parameters/*'/>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
        [ResCategory(nameof(Strings.DataCategory_Data))]
        [ResDescription(nameof(Strings.DbCommand_Parameters))]
        public new SqlParameterCollection Parameters
        {
            get
            {
                // Delay the creation of the SqlParameterCollection until user actually uses the
                // Parameters property.
                _parameters ??= new SqlParameterCollection();
                return _parameters;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/RetryLogicProvider/*' />
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public SqlRetryLogicBaseProvider RetryLogicProvider
        {
            get
            {
                _retryLogicProvider ??= SqlConfigurableRetryFactory.NoneRetryProvider;
                return _retryLogicProvider;
            }
            set => _retryLogicProvider = value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Transaction/*'/>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        [ResDescription(nameof(Strings.DbCommand_Transaction))]
        public new SqlTransaction Transaction
        {
            get
            {
                // If the transaction object has been zombied, just return null
                if (_transaction is not null && _transaction.Connection is null)
                {
                    _transaction = null;
                }

                return _transaction;
            }
            set
            {
                // Don't allow the transaction to be changed while in an async operation
                if (_transaction != value && _activeConnection is not null)
                {
                    // If new value...
                    if (_asyncReadStagePending || (_cachedAsyncState != null && _cachedAsyncState.PendingAsyncOperation))
                    {
                        // If in pending async state, throw.
                        throw SQL.CannotModifyPropertyAsyncOperationInProgress();
                    }
                }

                _transaction = value;

                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.Set_Transaction | API | " +
                    "Object Id {0}, " +
                    "Internal Transaction Id {1}, " +
                    "Client Connection Id {2}",
                    ObjectID,
                    value?.InternalTransaction?.TransactionId,
                    Connection?.ClientConnectionId);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/UpdatedRowSource/*'/>
        [DefaultValue(UpdateRowSource.Both)]
        [ResCategory(nameof(Strings.DataCategory_Update))]
        [ResDescription(nameof(Strings.DbCommand_UpdatedRowSource))]
        public override UpdateRowSource UpdatedRowSource
        {
            get => _updatedRowSource;
            set
            {
                switch (value)
                {
                    case UpdateRowSource.None:
                    case UpdateRowSource.OutputParameters:
                    case UpdateRowSource.FirstReturnedRecord:
                    case UpdateRowSource.Both:
                        _updatedRowSource = value;
                        break;
                    default:
                        throw ADP.InvalidUpdateRowSource(value);
                }

                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.UpdatedRowSource | API | " +
                    "Object Id {0}, " +
                    "Updated Row Source value {1}, " +
                    "Client Connection Id {2}",
                    ObjectID,
                    (int)value,
                    Connection?.ClientConnectionId);
            }
        }

        #endregion

        #region Internal/Protected/Private Properties

        #if DEBUG
        // @TODO: 1) This is never set, 2) This is only used in TdsParserStateObject
        internal static int DebugForceAsyncWriteDelay { get; set; }
        #endif

        /// <summary>
        internal bool InPrepare => _inPrepare;

        // @TODO: Rename RowsAffectedInternal or
        // @TODO: Make `int?`
        internal int InternalRecordsAffected
        {
            get => _rowsAffected;
            set
            {
                if (_rowsAffected == -1)
                {
                    _rowsAffected = value;
                }
                else if (value > 0)
                {
                    _rowsAffected += value;
                }
            }
        }

        // @TODO: Autoproperty
        // @TODO: MetaData or Metadata?
        internal TdsColumnMetadataToken MetaData => _cachedMetaData;

        // @TODO: Rename to match conventions.
        internal int ObjectID { get; } = Interlocked.Increment(ref _objectTypeCount);

        internal SqlStatistics Statistics
        {
            get
            {
                if (_activeConnection is not null && _activeConnection.StatisticsEnabled)
                {
                    return _activeConnection.Statistics;
                }

                return null;
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/DbConnection/*'/>
        protected override DbConnection DbConnection
        {
            get => Connection;
            // @TODO: Does set need a trace event like DbTransaction?
            set => Connection = (SqlConnection)value;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/DbParameterCollection/*'/>
        protected override DbParameterCollection DbParameterCollection
        {
            get => Parameters;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/DbTransaction/*'/>
        protected override DbTransaction DbTransaction
        {
            get => Transaction;
            set
            {
                // @TODO: Does this need a trace event, we have one in Transaction?
                Transaction = (SqlTransaction)value;
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.Set_DbTransaction | API | " +
                    "Object Id {0}, " +
                    "Client Connection Id {1}",
                    ObjectID,
                    Connection?.ClientConnectionId);
            }
        }

        // @TODO: This is never null, so we can remove the null checks from usages of it.
        // @TODO: Since we never want it to be null, we could make this a lazy and get rid of the property.
        private AsyncState CachedAsyncState
        {
            get
            {
                AsyncState state = _cachedAsyncState;
                if (state is null)
                {
                    state = (_activeConnection?.InnerConnection as Microsoft.Data.SqlClient.Connection.SqlConnectionInternal)?.CachedContexts.TakeCommandAsyncState()
                        ?? new AsyncState();
                    _cachedAsyncState = state;
                }
                return state;
            }
        }

        internal void ReturnCachedAsyncState(SqlConnection connection = null)
        {
            AsyncState state = _cachedAsyncState;
            if (state is null)
            {
                return;
            }

            _cachedAsyncState = null;
            state.ResetAsyncState();
            if ((connection ?? _activeConnection)?.InnerConnection is Microsoft.Data.SqlClient.Connection.SqlConnectionInternal internalConn)
            {
                internalConn.CachedContexts.ReturnCommandAsyncState(state);
            }
        }

        private int DefaultCommandTimeout
        {
            // @TODO: Should use connection? Should DefaultCommandTimeout be defined *in the command object*?
            get => _activeConnection?.CommandTimeout ?? ADP.DefaultCommandTimeout;
        }

        // @TODO: Should be used in more than one place to justify its existence
        private SqlConnectionInternal InternalTdsConnection
        {
            // @TODO: Should check for null? Should use Connection?
            get => (SqlConnectionInternal)_activeConnection.InnerConnection;
        }

        private bool IsDirty
        {
            get
            {
                // @TODO: Factor out closeCount/reconnectCount checks to properties and clean up.
                // To wit: closeCount checks whether the connection has been closed after preparation,
                //    reconnectCount, the same only with reconnections.

                // only dirty if prepared
                // @TODO: we probably do not need to store this as a temp variable.
                var activeConnection = _activeConnection;
                return IsPrepared &&
                       (_dirty ||
                        (_parameters != null && _parameters.IsDirty) ||
                        (activeConnection != null && (activeConnection.CloseCount != _preparedConnectionCloseCount || activeConnection.ReconnectCount != _preparedConnectionReconnectCount)));
            }
            set
            {
                // @TODO: Consider reworking to do this in a helper method, since setting, sets to the
                // _dirty, but that's not the only consideration when determining dirtiness.

                // only mark the command as dirty if it is already prepared
                // but always clear the value if we are clearing the dirty flag
                _dirty = value ? IsPrepared : false;
                if (_parameters != null)
                {
                    _parameters.IsDirty = _dirty;
                }

                _cachedMetaData = null;
            }
        }

        private bool IsPrepared => _execType is not EXECTYPE.UNPREPARED;

        private bool IsProviderRetriable => SqlConfigurableRetryFactory.IsRetriable(RetryLogicProvider);

        private bool IsStoredProcedure => CommandType is CommandType.StoredProcedure;

        private bool IsSimpleTextQuery => CommandType is CommandType.Text &&
                                          (_parameters is null || _parameters.Count == 0);

        // @TODO: IsPrepared is part of IsDirty - this is confusing.
        private bool IsUserPrepared => IsPrepared && !_hiddenPrepare && !IsDirty;

        #endregion

        #region Public Methods

        object ICloneable.Clone() =>
            Clone();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Cancel/*'/>
        public override void Cancel()
        {
            // Cancel is supposed to be multi-thread safe.
            // It doesn't make sense to verify the connection exists or that it is open during
            // cancel because immediately after checking the connection can be closed or removed
            // via another thread.

            using var eventScope = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlCommand.Cancel | API | Object Id {0}", ObjectID)
                : default;
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.Cancel | API | Correlation | " +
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
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                // If we are in reconnect phase simply cancel the waiting task
                ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
                if (reconnectGate is not null)
                {
                    if (reconnectGate.TryCancel())
                    {
                        Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
                        return;
                    }
                }
                else
                {
                    var reconnectCompletionSource = Volatile.Read(ref _reconnectionCompletionSource);
                    if (reconnectCompletionSource is not null && reconnectCompletionSource.TrySetCanceled())
                    {
                        return;
                    }
                }

                // The pending data flag means that we are awaiting a response or are in the middle
                // of processing a response.
                // * If we have no pending data, then there is nothing to cancel.
                // * If we have pending data, but it is not a result of this command, then we don't
                //   cancel either.
                // Note that this model is implementable because we only allow one active command
                // at any one time. This code will have to change we allow multiple outstanding
                // batches.
                if (_activeConnection?.InnerConnection is not SqlConnectionInternal connection)
                {
                    // @TODO: Really this case only applies if the connection is null.
                    // Fail without locking
                    return;
                }

                // The lock here is to protect against the command.cancel / connection.close race
                // condition. The SqlInternalConnectionTds is set to OpenBusy during close, once
                // this happens the cast below will fail and the command will no longer be
                // cancelable. It might be desirable to be able to cancel the close operation, but
                // this is outside the scope of Whidbey RTM. See (SqlConnection::Close) for other lock.
                lock (connection.SyncLock)
                {
                    // Make sure the connection did not get changed getting the connection and
                    // taking the lock. If it has, the connection has been closed.
                    if (connection != _activeConnection?.InnerConnection as SqlConnectionInternal)
                    {
                        return;
                    }

                    TdsParser parser = connection.Parser;
                    if (parser is null)
                    {
                        return;
                    }

                    if (!_pendingCancel)
                    {
                        // Do nothing if already pending.
                        // Before attempting actual cancel, set the _pendingCancel flag to false.
                        // This denotes to other thread before obtaining stateObject from the
                        // session pool that there is another thread wishing to cancel.
                        // The period in question is between entering the ExecuteAPI and obtaining
                        // a stateObject.
                        _pendingCancel = true;

                        TdsParserStateObject stateObj = _stateObj;
                        if (stateObj is not null)
                        {
                            stateObj.Cancel(this);
                        }
                        else
                        {
                            SqlDataReader reader = connection.FindLiveReader(this);
                            if (reader is not null)
                            {
                                reader.Cancel(this);
                            }
                        }
                    }
                }
                // @TODO: CER Exception Handling was removed here (see GH#3581)
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Clone/*'/>
        public SqlCommand Clone()
        {
            SqlCommand clone = new SqlCommand(this);
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.Clone | API | " +
                "Object Id {0}, " +
                "Clone Object Id {1}, " +
                "Client Connection Id {2}",
                ObjectID,
                clone.ObjectID,
                _activeConnection?.ClientConnectionId);

            return clone;
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CreateParameter/*'/>
        public new SqlParameter CreateParameter() =>
            new SqlParameter();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Prepare/*'/>
        public override void Prepare()
        {

            using var eventScope = SqlClientEventSource.Log.IsScopeEnabled()
                ? SqlClientEventScope.Create("SqlCommand.Prepare | API | Object Id {0}", ObjectID)
                : default;
            if (SqlClientEventSource.Log.IsCorrelationEnabled())
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.Prepare | API | Correlation | " +
                    "Object Id {0}, " +
                    "ActivityID {1}, " +
                    "Client Connection Id {2}",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId);
            }

            // Reset _pendingCancel upon entry into any Execute - used to synchronize state
            // between entry into Execute* API and the thread obtaining the stateObject.
            _pendingCancel = false;

            SqlStatistics statistics = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                // Only prepare batch that has parameters
                // @TODO: IsPrepared is part of IsDirty - this is confusing.
                if ((IsPrepared && !IsDirty) || IsStoredProcedure || IsSimpleTextQuery)
                {
                    // @TODO: Make a simpler SafeIncrementPrepares
                    Statistics?.SafeIncrement(ref Statistics._prepares);
                    _hiddenPrepare = false;
                }
                else
                {
                    // @TODO: Makethis whole else block "Prepare Internal"

                    // Validate the command outside the try\catch to avoid putting the _stateObj on error
                    ValidateCommand(isAsync: false);

                    bool processFinallyBlock = true;
                    try
                    {
                        // NOTE: The state object isn't actually needed for this, but it is still here for back-compat (since it does a bunch of checks)
                        GetStateObject();

                        // Loop through parameters ensuring that we do not have unspecified types, sizes, scales, or precisions
                        if (_parameters != null)
                        {
                            int count = _parameters.Count;
                            for (int i = 0; i < count; ++i)
                            {
                                _parameters[i].Prepare(this);
                            }
                        }

                        InternalPrepare();
                    }
                    // @TODO: CER Exception Handling was removed here (see GH#3581)
                    catch (Exception e)
                    {
                        processFinallyBlock = ADP.IsCatchableExceptionType(e);
                        throw;
                    }
                    finally
                    {
                        if (processFinallyBlock)
                        {
                            // The command is now officially prepared
                            _hiddenPrepare = false;
                            ReliablePutStateObject();
                        }
                    }
                }
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ResetCommandTimeout/*'/>
        public void ResetCommandTimeout()
        {
            if (CommandTimeout != ADP.DefaultCommandTimeout)
            {
                PropertyChanging();
                _commandTimeout = DefaultCommandTimeout;
            }
        }

        #endregion

        #region Internal Methods

        /// <summary>
        /// We're being notified that the underlying connection was closed.
        /// </summary>
        internal void OnConnectionClosed() =>
            _stateObj?.OnConnectionClosed();

        internal void OnDoneProc(TdsParserStateObject stateObject)
        {
            // @TODO: Is this not the same stateObj as the currently stored one?

            // Called on RPC batch complete
            if (_batchRPCMode)
            {
                OnDone(stateObject, _currentlyExecutingBatch, _RPCList, _rowsAffected);
                _currentlyExecutingBatch++; // @TODO: Should be interlocked?

                Debug.Assert(_RPCList.Count >= _currentlyExecutingBatch, "OnDoneProc: Too many DONEPROC events");
            }
        }

        internal void OnReturnStatus(int status)
        {
            if (_inPrepare)
            {
                return;
            }

            // @TODO: Replace with call to GetCurrentParameterCollection
            SqlParameterCollection parameters = _parameters;
            if (_batchRPCMode)
            {
                if (_RPCList.Count > _currentlyExecutingBatch)
                {
                    parameters = _RPCList[_currentlyExecutingBatch].userParams;
                }
                else
                {
                    Debug.Fail("OnReturnStatus: SqlCommand got too many DONEPROC events");
                }
            }

            // See if a return value is bound
            int count = GetParameterCount(parameters);
            for (int i = 0; i < count; i++)
            {
                SqlParameter parameter = parameters[i];

                // @TODO: Invert to reduce nesting :)
                if (parameter.Direction is ParameterDirection.ReturnValue)
                {
                    object value = parameter.Value;

                    // if the user bound a SqlInt32 (the only valid one for status) use it
                    // @TODO: Not sure if this can be converted to a ternary since that forces implicit conversion of status to SqlInt32
                    if (value is SqlInt32)
                    {
                        parameter.Value = new SqlInt32(status);
                    }
                    else
                    {
                        parameter.Value = status;
                    }
                }
            }
        }

        internal void OnReturnValue(TdsReturnValueToken returnValue, TdsParserStateObject stateObj)
        {
            // Move the return value to the corresponding output parameter.
            // Return parameters are sent in the order in which they were defined in the procedure.
            // If named, match the parameter name, otherwise fill in based on ordinal position. If
            // the parameter is not bound, then ignore the return value.

            // @TODO: Is stateObj supposed to be different than the currently stored state object?

            if (_inPrepare)
            {
                // Store the returned prepare handle if we are returning from sp_prepare
                if (!returnValue.Value.IsNull)
                {
                    _prepareHandle = returnValue.Value.Int32;
                }

                _inPrepare = false;
                return;
            }

            SqlParameterCollection parameters = GetCurrentParameterCollection();
            int count = GetParameterCount(parameters);

            // @TODO: Rename to "ReturnParam"
            SqlParameter thisParam = GetParameterForOutputValueExtraction(parameters, returnValue.parameter, count);
            if (thisParam is not null)
            {
                {
                    // @TODO: This should be a separate method, too
                    // Copy over the data

                    // If the value user has supplied a SqlType class, then just copy over the
                    // SqlType, otherwise convert to the com type.
                    if (thisParam.SqlDbType is SqlDbType.Udt)
                    {
                        try
                        {
                            _activeConnection.CheckGetExtendedUDTInfo(returnValue, fThrow: true);

                            // Extract the byte array from the param value
                            object data = returnValue.Value.IsNull
                                ? DBNull.Value
                                : returnValue.Value.ByteArray;

                            // Call the connection to instantiate the UDT object
                            thisParam.Value = _activeConnection.GetUdtValue(data, returnValue, returnDBNull: false);
                        }
                        catch (Exception e) when (e is FileNotFoundException or FileLoadException)
                        {
                            // Assign Assembly.Load failure in case where assembly not on client.
                            // This allows execution to complete and failure on SqlParameter.Value.
                            thisParam.SetUdtLoadError(e);
                        }

                        return;
                    }
                    else
                    {
                        thisParam.SetSqlBuffer(returnValue.Value);
                    }

                    // @TODO: This seems fishy to me, it seems like it should be part of the TdsReturnValueToken class
                    MetaType mt = MetaType.GetMetaTypeFromSqlDbType(returnValue.DbType, isMultiValued: false);

                    if (returnValue.DbType is SqlDbType.Decimal)
                    {
                        thisParam.ScaleInternal = returnValue.scale;
                        thisParam.PrecisionInternal = returnValue.precision;
                    }
                    else if (mt.IsVarTime)
                    {
                        thisParam.ScaleInternal = returnValue.scale;
                    }
                    else if (returnValue.DbType is SqlDbType.Xml)
                    {
                        if (thisParam.Value is SqlCachedBuffer cachedBuffer)
                        {
                            thisParam.Value = cachedBuffer.ToString();
                        }
                    }

                    if (returnValue.collation is not null)
                    {
                        Debug.Assert(mt.IsCharType, "Invalid collation structure for non-char type");
                        thisParam.Collation = returnValue.collation;
                    }
                }
            }
        }

        internal void OnStatementCompleted(int recordCount)
        {
            if (recordCount >= 0)
            {
                StatementCompletedEventHandler handler = _statementCompletedEventHandler;
                if (handler is not null)
                {
                    try
                    {
                        SqlClientEventSource.Log.TryTraceEvent(
                            "SqlCommand.OnStatementCompleted | Info | " +
                            "Object Id {0}, " +
                            "Record Count {1}, " +
                            "Client Connection Id {2}",
                            ObjectID,
                            recordCount,
                            _activeConnection?.ClientConnectionId);

                        handler(this, new StatementCompletedEventArgs(recordCount));
                    }
                    catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
                    {
                    }
                }
            }
        }

        #endregion

        #region Protected Methods

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/CreateDbParameter/*'/>
        protected override DbParameter CreateDbParameter() =>
            CreateParameter();

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/Dispose/*'/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Release managed objects
                _cachedMetaData = null;

                if (_RPCList is not null && _RPCList.Count > 0)
                {
                    ClearBatchCommand();
                }

                // Reset and return async cache information to the connection pool slot
                ReturnCachedAsyncState();
            }

            // Release unmanaged objects
            base.Dispose(disposing);
        }

        #endregion

        #region Private Methods

        private static void CancelIgnoreFailureCallback(object state) =>
            ((SqlCommand)state).CancelIgnoreFailure();

        // @TODO: Assess if a parameterized version of this method is necessary or if a property on SqlParameterCollection can suffice.
        private static int CountSendableParameters(SqlParameterCollection parameters)
        {
            if (parameters is null)
            {
                return 0;
            }

            int sendableParameters = 0;
            int count = parameters.Count;
            for (int i = 0; i < count; i++)
            {
                if (ShouldSendParameter(parameters[i]))
                {
                    sendableParameters++;
                }
            }

            return sendableParameters;
        }

        /// <summary>
        /// Returns SET option text to turn off format only and key info on and off. When we are
        /// executing as a text command, then we never need to turn off the options since the
        /// command text is executed in the scope of sp_executesql. For a sproc command, however,
        /// we must send over batch sql and then turn off the SET options after we read the data.
        /// </summary>
        private static string GetOptionsSetString(CommandBehavior behavior)
        {
            string s = null;

            bool hasKeyInfo = (behavior & CommandBehavior.KeyInfo) == CommandBehavior.KeyInfo;
            bool hasSchemaOnly = (behavior & CommandBehavior.SchemaOnly) == CommandBehavior.SchemaOnly;
            if (hasKeyInfo || hasSchemaOnly)
            {
                // SET FMTONLY ON will cause the server to ignore other SET OPTIONS, so turn if off
                // before we ask for browse mode metadata
                s = TdsEnums.FMTONLY_OFF;

                if (hasKeyInfo)
                {
                    s += TdsEnums.BROWSE_ON;
                }

                if (hasSchemaOnly)
                {
                    s += TdsEnums.FMTONLY_ON;
                }
            }

            return s;
        }

        private static string GetOptionsResetString(CommandBehavior behavior)
        {
            string s = null;

            if ((behavior & CommandBehavior.SchemaOnly) == CommandBehavior.SchemaOnly)
            {
                s += TdsEnums.FMTONLY_OFF;
            }

            if ((behavior & CommandBehavior.KeyInfo) == CommandBehavior.KeyInfo)
            {
                s += TdsEnums.BROWSE_OFF;
            }

            return s;
        }

        // @TODO: Assess if a parameterized version of this method is necessary or if a property can suffice.
        private static int GetParameterCount(SqlParameterCollection parameters) =>
            parameters?.Count ?? 0;

        private static SqlParameter GetParameterForOutputValueExtraction(
            SqlParameterCollection parameters, // @TODO: Is this ever not Parameters?
            string paramName,
            int paramCount) // @TODO: Is this ever not Parameters.Count?
        {
            SqlParameter thisParam;
            if (paramName is null)
            {
                // rec.parameter should only be null for a return value from a function
                for (int i = 0; i < paramCount; i++)
                {
                    thisParam = parameters[i];
                    if (thisParam.Direction is ParameterDirection.ReturnValue)
                    {
                        return thisParam;
                    }
                }
            }
            else
            {
                for (int i = 0; i < paramCount; i++)
                {
                    thisParam = parameters[i];
                    if (thisParam.Direction is not (ParameterDirection.Input or ParameterDirection.ReturnValue) &&
                        SqlParameter.ParameterNamesEqual(paramName, thisParam.ParameterName, StringComparison.Ordinal))
                    {
                        return thisParam;
                    }
                }
            }

            return null;
        }

        private static bool ShouldSendParameter(SqlParameter p, bool includeReturnValue = false)
        {
            switch (p.Direction)
            {
                case ParameterDirection.ReturnValue:
                    // Return value parameters are not sent, except for the parameter list of
                    // sp_describe_parameter_encryption
                    return includeReturnValue;
                case ParameterDirection.Input:
                case ParameterDirection.Output:
                case ParameterDirection.InputOutput:
                    return true;
                default:
                    Debug.Fail("Invalid ParameterDirection!");
                    return false;
            }
        }

        private static void OnDone(TdsParserStateObject stateObj, int index, IList<_SqlRPC> rpcList, int rowsAffected)
        {
            // @TODO: Is the state object not the same as the currently stored one?

            _SqlRPC current = rpcList[index];
            _SqlRPC previous = index > 0 ? rpcList[index - 1] : null;

            // Track the records affected for the just-completed RPC batch.
            // _rowsAffected is cumulative for ExecuteNonQuery across all RPC batches
            current.cumulativeRecordsAffected = rowsAffected;
            current.recordsAffected = previous is not null && rowsAffected >= 0
                ? rowsAffected - Math.Max(previous.cumulativeRecordsAffected, 0)
                : rowsAffected;

            current.batchCommand?.SetRecordAffected(current.recordsAffected.GetValueOrDefault());

            // Track the error collection (not available from TdsParser after ExecuteNonQuery)
            // and which errors are associated with the just-completed RPC batch.
            current.errorsIndexStart = previous?.errorsIndexEnd ?? 0;
            current.errorsIndexEnd = stateObj.ErrorCount;
            current.errors = stateObj._errors;

            // Track the warning collection (not available from TdsParser after ExecuteNonQuery)
            // and which warnings are associated with the just-completed RPC batch.
            current.warningsIndexStart = previous?.warningsIndexEnd ?? 0;
            current.warningsIndexEnd = stateObj.WarningCount;
            current.warnings = stateObj._warnings;
        }

        /// <summary>
        /// Adds quotes to each part of a SQL identifier that may be multi-part, while leaving the
        /// result as a single composite name.
        /// </summary>
        // @TODO: This little utility is either likely duplicated in other places, and likely belongs in some other class.
        private static string ParseAndQuoteIdentifier(string identifier, bool isUdtTypeName) =>
            QuoteIdentifier(SqlParameter.ParseTypeName(identifier, isUdtTypeName));

        // @TODO: This little utility is either likely duplicated in other places, and likely belongs in some other class.
        private static string QuoteIdentifier(ReadOnlySpan<string> strings)
        {
            // Stitching back together is a little tricky. Assume we want to build a full
            // multipart name with all parts except trimming separators for leading empty names
            // (null or empty strings, but not whitespace). Separators in the middle should be
            // added, even if the name part is null/empty, to maintain proper location of the parts
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < strings.Length; i++)
            {
                if (builder.Length > 0)
                {
                    builder.Append('.');
                }

                string str = strings[i];
                if (!string.IsNullOrEmpty(str))
                {
                    ADP.AppendQuotedString(builder, "[", "]", str);
                }
            }

            return builder.ToString();
        }


        /// <summary>
        /// User value in this format: [server].[database].[schema].[sp_foo];1 This function should
        /// only be passed "[sp_foo];1". This function uses a pretty simple parser that doesn't do
        /// any validation. Ideally, we would have support from the server rather than us having to
        /// do this.
        /// </summary>
        // @TODO: Verify that this method needs to exist, and needs to exist in this class.
        private static string UnquoteProcedureName(string name, out object groupNumber)
        {
            groupNumber = null; // Out param - initialize value to no value.
            string sproc = name;

            if (!string.IsNullOrEmpty(sproc))
            {
                if (char.IsDigit(sproc[sproc.Length - 1]))
                {
                    // If last char is a digit, parse.
                    int semicolon = sproc.LastIndexOf(';');
                    if (semicolon != -1)
                    {
                        // If we found a semicolon, obtain the integer.
                        string part = sproc.Substring(semicolon + 1);
                        int number = 0;
                        if (int.TryParse(part, out number))
                        {
                            // No checking, just fail if this doesn't work.
                            groupNumber = number;
                            sproc = sproc.Substring(0, semicolon);
                        }
                    }
                }
                sproc = UnquoteProcedurePart(sproc);
            }

            return sproc;
        }

        //
        /// <summary>
        /// If the user part is quoted, remove first and last brackets and then unquote any right
        /// square brackets in the procedure.  This is a very simple parser that performs no
        /// validation. As with the function below, ideally we should have support from the server
        /// for this.
        /// </summary>
        // @TODO: Verify that this method needs to exist, and needs to exist in this class.
        private static string UnquoteProcedurePart(string part)
        {
            // @TODO: Combine if statements if this method should exist
            if (part is not null && part.Length >= 2)
            {
                if (part[0] == '[' && part[part.Length - 1] == ']')
                {
                    // strip outer '[' & ']'
                    part = part.Substring(1, part.Length - 2);

                    // undo quoted "]" from "]]" to "]"
                    part = part.Replace("]]", "]");
                }
            }

            return part;
        }

        /// <summary>
        /// Generates a parameter list string for use with sp_executesql, sp_prepare, and sp_prepexec.
        /// </summary>
        // @TODO: How does this compare with BuildStoredProcedureStatementForColumnEncryption
        private string BuildParamList(TdsParser parser, SqlParameterCollection parameters, bool includeReturnValue)
        {
            if (TryGetCachedParamList(parameters, includeReturnValue, out string cachedParamList))
            {
                return cachedParamList;
            }

            SqlParameter singleFixedParam = null;
            bool canCacheSingleFixed = CommandType == CommandType.Text &&
                IsSingleFixedParamCacheEligible(parameters, includeReturnValue, out singleFixedParam);
            if (canCacheSingleFixed &&
                s_singleFixedParamListCache.TryGetValue((singleFixedParam.ParameterName, singleFixedParam.SqlDbType), out string sharedParamList))
            {
                singleFixedParam.Validate(0, isCommandProc: false);
                return sharedParamList;
            }

            string firstIndexedName = null;
            SqlDbType indexedDbType = default;
            bool canCacheIndexedFixed = !canCacheSingleFixed &&
                CommandType == CommandType.Text &&
                TryMatchHomogeneousIndexedFixedParams(parameters, includeReturnValue, out firstIndexedName, out indexedDbType);
            if (canCacheIndexedFixed &&
                s_homogeneousIndexedParamListCache.TryGetValue((firstIndexedName, indexedDbType, parameters.Count), out string sharedIndexedList))
            {
                for (int i = 0; i < parameters.Count; i++)
                {
                    parameters.InternalGet(i).Validate(i, isCommandProc: false);
                }
                return sharedIndexedList;
            }

            Span<char> stackBuf = stackalloc char[256];
            var paramList = new Microsoft.Data.Common.ValueStringBuilder(stackBuf);
            try
            {
                bool fAddSeparator = false; // @TODO: Drop f prefix
                bool ansiSizeExpanded = false;

                int count = parameters.Count;
                for (int i = 0; i < count; i++)
                {
                    SqlParameter sqlParam = parameters[i];
                    sqlParam.Validate(i, isCommandProc: CommandType is CommandType.StoredProcedure);

                    if (!ShouldSendParameter(sqlParam, includeReturnValue))
                    {
                        continue;
                    }

                    if (fAddSeparator)
                    {
                        paramList.Append(',');
                    }

                    SqlParameter.AppendPrefixedParameterName(ref paramList, sqlParam.ParameterName);

                    MetaType mt = sqlParam.InternalMetaType;

                    paramList.Append(' ');
                    if (mt.SqlDbType is SqlDbType.Udt)
                    {
                        string fullTypeName = sqlParam.UdtTypeName;
                        if (string.IsNullOrEmpty(fullTypeName))
                        {
                            throw SQL.MustSetUdtTypeNameForUdtParams();
                        }

                        paramList.Append(ParseAndQuoteIdentifier(fullTypeName, isUdtTypeName: true));
                    }
                    else if (mt.SqlDbType is SqlDbType.Structured)
                    {
                        string typeName = sqlParam.TypeName;
                        if (string.IsNullOrEmpty(typeName))
                        {
                            throw SQL.MustSetTypeNameForParam(mt.TypeName, sqlParam.GetPrefixedParameterName());
                        }

                        paramList.Append(ParseAndQuoteIdentifier(typeName, isUdtTypeName: false));
                        paramList.Append(" READONLY");
                    }
                    else
                    {
                        mt = sqlParam.ValidateTypeLengths();
                        if (!mt.IsPlp && sqlParam.Direction is not ParameterDirection.Output)
                        {
                            sqlParam.FixStreamDataForNonPLP();
                        }

                        paramList.Append(mt.TypeName);
                    }

                    fAddSeparator = true;

                    if (mt.SqlDbType is SqlDbType.Decimal)
                    {
                        byte precision = sqlParam.GetActualPrecision();
                        if (precision == 0)
                        {
                            precision = TdsEnums.DEFAULT_NUMERIC_PRECISION;
                        }

                        byte scale = sqlParam.GetActualScale();

                        paramList.Append('(');
                        paramList.AppendInt32(precision);
                        paramList.Append(',');
                        paramList.AppendInt32(scale);
                        paramList.Append(')');
                    }
                    else if (mt.IsVarTime)
                    {
                        byte scale = sqlParam.GetActualScale();
                        paramList.Append('(');
                        paramList.AppendInt32(scale);
                        paramList.Append(')');
                    }
                    else if (mt.SqlDbType is SqlDbTypeExtensions.Vector)
                    {
                        ISqlVector vectorProps = (ISqlVector)sqlParam.Value;
                        MetaType.AppendVectorTypeArguments(
                            ref paramList, vectorProps.Length, vectorProps.ElementType);
                    }
                    else if (!mt.IsFixed && !mt.IsLong && mt.SqlDbType is not  SqlDbType.Timestamp
                                                                       and not SqlDbType.Udt
                                                                       and not SqlDbType.Structured)
                    {
                        int size = sqlParam.Size;

                        if (mt.IsAnsiType)
                        {
                            object val = sqlParam.GetCoercedValue();
                            string s = null;

                            if (val is not null && val != DBNull.Value)
                            {
                                s = val as string;
                                if (s is null)
                                {
                                    SqlString sval = val is SqlString sqlVal ? sqlVal : SqlString.Null;
                                    if (!sval.IsNull)
                                    {
                                        s = sval.Value;
                                    }
                                }
                            }

                            if (s is not null)
                            {
                                int actualBytes = parser.GetEncodingCharLength(
                                    value: s,
                                    numChars: sqlParam.GetActualSize(),
                                    charOffset: sqlParam.Offset,
                                    encoding: null);
                                if (actualBytes > size)
                                {
                                    size = actualBytes;
                                    ansiSizeExpanded = true;
                                }
                            }
                        }

                        if (size == 0)
                        {
                            size = mt.IsSizeInCharacters
                                ? TdsEnums.MAXSIZE >> 1
                                : TdsEnums.MAXSIZE;
                        }

                        paramList.Append('(');
                        paramList.AppendInt32(size);
                        paramList.Append(')');
                    }
                    else if (mt.IsPlp && mt.SqlDbType is not  SqlDbType.Xml
                                                      and not SqlDbType.Udt
                                                      and not SqlDbTypeExtensions.Json)
                    {
                        paramList.Append("(max) ");
                    }

                    if (sqlParam.Direction is not ParameterDirection.Input)
                    {
                        paramList.Append(' ');
                        paramList.Append(TdsEnums.PARAM_OUTPUT);
                    }
                }

                string builtParamList = paramList.ToString();
                if (canCacheSingleFixed)
                {
                    TryCacheSingleFixedParamList((singleFixedParam.ParameterName, singleFixedParam.SqlDbType), builtParamList);
                }
                else if (canCacheIndexedFixed)
                {
                    TryCacheHomogeneousIndexedParamList((firstIndexedName, indexedDbType, parameters.Count), builtParamList);
                }
                CacheParamList(parameters, includeReturnValue, builtParamList, allowCache: !ansiSizeExpanded);
                return builtParamList;
            }
            finally
            {
                paramList.Dispose();
            }
        }

        /// <summary>
        /// This method is used to route CancellationTokens to the Cancel method. Cancellation is a
        /// suggestion, and exceptions should be ignored rather than allowed to be unhandled, as
        /// there is no way to route them to the caller. It would be expected that the error will
        /// be observed anyway from the regular method. An example is cancelling an operation on a
        /// closed connection.
        /// </summary>
        // @TODO: If this is only used in above callback, just combine them together.
        private void CancelIgnoreFailure()
        {
            try
            {
                Cancel();
            }
            catch
            {
                // We are ignoring failure here.
            }
        }

        // @TODO: Rename to match naming convention
        private void CheckThrowSNIException() =>
            _stateObj?.CheckThrowSNIException();

        // @TODO: The naming of this is a bit sketchy, it implies we're just returning CommandText, but we're adding the options string to it. I'd suggest either removing the method entirely or renaming to indicate the
        private string GetCommandText(CommandBehavior behavior)
        {
            // Build the batch string we send over, since we execute within a stored proc
            // (sp_executesql), the SET options never need to be turned off since they are scoped
            // to the sproc.
            Debug.Assert(CommandType is CommandType.Text,
                "invalid call to GetCommandText for stored proc!");
            return GetOptionsSetString(behavior) + CommandText;
        }

        private SqlParameterCollection GetCurrentParameterCollection()
        {
            if (!_batchRPCMode)
            {
                return _parameters;
            }

            if (_RPCList.Count > _currentlyExecutingBatch)
            {
                return _RPCList[_currentlyExecutingBatch].userParams;
            }

            // @TODO: Is there any point to us failing here?
            Debug.Fail("OnReturnValue: SqlCommand got too many DONEPROC events");
            return null;
        }

        // @TODO: Why not *return* it? (update: ok, this is because the intention is to reuse existing RPC objects, but the way it is doing it is confusing)
        // @TODO: Rename to match naming conventions GetRpcObject
        // @TODO: This method would be less confusing if the initialized rpc is always provided (ie, the caller knows which member to grab an existing rpc from), and this method just initializes it.
        private void GetRPCObject(
            int systemParamCount,
            int userParamCount,
            ref _SqlRPC rpc, // @TODO: When is this not null?
            bool forSpDescribeParameterEncryption)
        {
            // @TODO: This method seems like its overoptimizing for no good reason. It basically exists just to allow reuse of an _SqlRPC object.

            // Designed to minimize necessary allocations
            if (rpc is null)
            {
                if (_rpcArrayOf1 is null)
                {
                    _rpcArrayOf1 = new _SqlRPC[1];
                    _rpcArrayOf1[0] = new _SqlRPC();
                }

                rpc = _rpcArrayOf1[0];
            }

            // @TODO: This should be a "clear" or "reset" method on the _SqlRPC object. But reuse of an object like this is dangerous.
            rpc.ProcID = 0;
            rpc.rpcName = null;
            rpc.options = 0;
            rpc.useInlineExecSql = false;
            rpc.sysCommandText = null;
            rpc.sysParamList = null;
            rpc.systemParamCount = systemParamCount;
            rpc.needsFetchParameterEncryptionMetadata = false;

            // Make sure there is enough space in the parameters and param options arrays
            int currentSystemParamCount = rpc.systemParams?.Length ?? 0;
            if (currentSystemParamCount < systemParamCount)
            {
                // @TODO: It's especially dangerous because we'll be leaking parameters and data.
                Array.Resize(ref rpc.systemParams, systemParamCount);
                Array.Resize(ref rpc.systemParamOptions, systemParamCount);

                // Initialize new elements in the array
                for (int index = currentSystemParamCount; index < systemParamCount; index++)
                {
                    rpc.systemParams[index] = new SqlParameter();
                }
            }

            for (int i = 0; i < systemParamCount; i++)
            {
                rpc.systemParamOptions[i] = 0;
            }

            int currentUserParamCount = rpc.userParamMap?.Length ?? 0;
            if (currentUserParamCount < userParamCount)
            {
                Array.Resize(ref rpc.userParamMap, userParamCount);
            }
        }

        // @TODO: This method is smelly - it gets the parser state object from the parser and stores it, but also handles the cancelled exception throwing and connection closed exception throwing.
        private void GetStateObject(TdsParser parser = null) // @TODO: Is this ever not null?
        {
            Debug.Assert(_stateObj is null, "StateObject not null on GetStateObject");
            Debug.Assert(_activeConnection is not null, "no active connection?");

            if (_pendingCancel)
            {
                _pendingCancel = false; // Not really needed, but we'll reset anyway.

                // If a pendingCancel exists on the object, we must have had a Cancel() call
                // between the point that we entered an Execute* API and the point in Execute* that
                // we proceeded to call this function and obtain a stateObject. In that case, we
                // now throw a cancelled error.
                throw SQL.OperationCancelled();
            }

            if (parser == null)
            {
                parser = _activeConnection.Parser;
                if (parser == null || parser.State is TdsParserState.Broken or TdsParserState.Closed)
                {
                    // Connection's parser is null as well, therefore we must be closed
                    throw ADP.ClosedConnectionError();
                }
            }

            TdsParserStateObject stateObj = parser.GetSession(this);
            stateObj.StartSession(this);

            _stateObj = stateObj;

            if (_pendingCancel)
            {
                _pendingCancel = false; // Not really needed, but we'll reset anyway.

                // If a pendingCancel exists on the object, we must have had a Cancel() call
                // between the point that we entered this function and the point where we obtained
                // and actually assigned the stateObject to the local member. It is possible that
                // the flag is set as well as a call to stateObj.Cancel - though that would be a
                // no-op. So - throw.
                throw SQL.OperationCancelled();
            }
        }

        // @TODO: Rename PrepareInternal
        private void InternalPrepare()
        {
            if (IsDirty)
            {
                Debug.Assert(_cachedMetaData is null || !_dirty, "dirty query should not have cached metadata!");

                // Someone changed the command text or the parameter schema so we must unprepare the command
                Unprepare();
                IsDirty = false;
            }

            Debug.Assert(_execType is not EXECTYPE.PREPARED, "Invalid attempt to Prepare already Prepared command!");
            Debug.Assert(_activeConnection is not null, "must have an open connection to Prepare");
            Debug.Assert(_stateObj is not null, "TdsParserStateObject should not be null");
            Debug.Assert(_stateObj.Parser is not null, "TdsParser class should not be null in Command.Execute!");
            Debug.Assert(_stateObj.Parser == _activeConnection.Parser, "stateobject parser not same as connection parser");
            Debug.Assert(!_inPrepare, "Already in Prepare cycle, this.inPrepare should be false!");

            // Remember that the user wants to prepare but don't actually do an RPC
            _execType = EXECTYPE.PREPAREPENDING;

            // Note the current close count of the connection - this will tell us if the
            // connection has been closed between calls to Prepare() and Execute
            _preparedConnectionCloseCount = _activeConnection.CloseCount;
            _preparedConnectionReconnectCount = _activeConnection.ReconnectCount;

            Statistics?.SafeIncrement(ref Statistics._prepares);
        }

        private void PropertyChanging()
        {
            IsDirty = true;
        }

        private void PutStateObject()
        {
            TdsParserStateObject stateObject = _stateObj;
            _stateObj = null;

            stateObject?.CloseSession();
        }

        private Task<T> RegisterForConnectionCloseNotification<T>(Task<T> outerTask)
        {
            SqlConnection connection = _activeConnection;
            if (connection is null)
            {
                throw ADP.ClosedConnectionError();
            }

            return connection.RegisterForConnectionCloseNotification(
                outerTask,
                this,
                SqlReferenceCollection.CommandTag);
        }

        // @TODO: THERE IS NOTHING RELIABLE ABOUT THIS!!! REMOVE!!!
        private void ReliablePutStateObject() =>
            PutStateObject();

        // @TODO Rename to match naming conventions
        private void SetUpRPCParameters(_SqlRPC rpc, bool inSchema, SqlParameterCollection parameters)
        {
            int paramCount = GetParameterCount(parameters);
            int userParamCount = 0;

            for (int index = 0; index < paramCount; index++)
            {
                SqlParameter parameter = parameters[index];
                parameter.Validate(index, isCommandProc: CommandType is CommandType.StoredProcedure);

                // Func will change type to that with a 4 byte length if the type has a 2 byte
                // length and a parameter length > than that expressible in 2 bytes.
                if (!parameter.ValidateTypeLengths().IsPlp && parameter.Direction is not ParameterDirection.Output)
                {
                    parameter.FixStreamDataForNonPLP();
                }

                if (ShouldSendParameter(parameter))
                {
                    byte options = 0;

                    // Set output bit
                    if (parameter.Direction is ParameterDirection.InputOutput or ParameterDirection.Output)
                    {
                        options |= TdsEnums.RPC_PARAM_BYREF;
                    }

                    // Set default value bit
                    if (parameter.Direction is not ParameterDirection.Output)
                    {
                        // Remember that Convert.IsEmpty is null, DBNull.Value is a database null!

                        // Don't assume a default value exists for parameters in the case when the
                        // user is simply requesting schema. TVPs use DEFAULT and do not allow
                        // NULL, even for schema only.
                        if (parameter.Value is null && (!inSchema || parameter.SqlDbType is SqlDbType.Structured))
                        {
                            options |= TdsEnums.RPC_PARAM_DEFAULT;
                        }

                        // Detect incorrectly derived type names unchanged by the caller and fix
                        if (parameter.IsDerivedParameterTypeName)
                        {
                            string[] parts = MultipartIdentifier.ParseMultipartIdentifier(
                                parameter.TypeName,
                                property: Strings.SQL_TDSParserTableName,
                                throwOnEmptyMultipartIdentifier: false);
                            // @TODO: Combine this and inner if statement
                            if (parts?.Length == 4)
                            {
                                if (parts[3] is not null && // Name must not be null
                                    parts[2] is not null && // Schema must not be null
                                    parts[1] is not null)   // Server should not be null or we don't need to remove it
                                {
                                    parameter.TypeName = QuoteIdentifier(parts.AsSpan(2, 2));
                                }
                            }
                        }
                    }

                    rpc.userParamMap[userParamCount] = ((long)options << 32) | (long)index;
                    userParamCount++;

                    // Must set parameter option bit for LOB_COOKIE if unfilled LazyMat blob
                }
            }

            rpc.userParamCount = userParamCount;
            rpc.userParams = parameters;
        }

        private void ClearCompletedReconnectionState()
        {
            TaskCompletionSource<object> reconnectCompletionSource = Volatile.Read(ref _reconnectionCompletionSource);
            if (reconnectCompletionSource is not null && reconnectCompletionSource.Task.IsCompleted)
            {
                Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, reconnectCompletionSource);
            }

            ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
            if (reconnectGate is not null && reconnectGate.Completion.Task.IsCompleted)
            {
                Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
            }
        }

        private void ThrowIfReconnectionHasBeenCanceled()
        {
            if (_stateObj is not null)
            {
                return;
            }

            TaskCompletionSource<object> reconnectTcs = Volatile.Read(ref _reconnectionCompletionSource);
            if (reconnectTcs?.Task.IsCanceled ?? false)
            {
                Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, reconnectTcs);
                ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
                if (reconnectGate is not null && ReferenceEquals(reconnectGate.Completion, reconnectTcs))
                {
                    Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
                }
                throw SQL.CR_ReconnectionCancelled();
            }
        }

        private bool TriggerInternalEndAndRetryIfNecessary(
            CommandBehavior behavior,
            object stateObject,
            int timeout,
            bool usedCache,
            bool isRetry,
            bool asyncWrite,
            TaskCompletionSource<object> globalCompletion,
            TaskCompletionSource<object> localCompletion,
            Func<SqlCommand, IAsyncResult, bool, string, object> endFunc,
            Func<SqlCommand, CommandBehavior, AsyncCallback, object, int, bool, bool, IAsyncResult> retryFunc,
            string endMethod,
            CancellationToken cancellationToken = default)
        {
            // We shouldn't be using the cache if we are in retry.
            Debug.Assert(!usedCache || !isRetry);

            return false;
        }

        private void Unprepare()
        {
            Debug.Assert(IsPrepared, "Invalid attempt to Unprepare a non-prepared command!");
            Debug.Assert(_activeConnection is not null, "must have an open connection to UnPrepare");
            Debug.Assert(!_inPrepare, "_inPrepare should be false!");

            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.UnPrepare | Info | " +
                "Object Id {0}, " +
                "Current Prepared Handle {1}",
                ObjectID,
                _prepareHandle);

            _execType = EXECTYPE.PREPAREPENDING;

            // Don't zero out the handle because we'll pass it in to sp_prepexec on the next prepare
            // Unless the close count isn't the same as when we last prepared
            if (_activeConnection.CloseCount != _preparedConnectionCloseCount ||
                _activeConnection.ReconnectCount != _preparedConnectionReconnectCount)
            {
                // Reset our handle
                _prepareHandle = s_cachedInvalidPrepareHandle;
            }

            _cachedMetaData = null;

            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.UnPrepare | Info | " +
                "Object Id {0}, Command unprepared.",
                ObjectID);
        }

        private void ValidateAsyncCommand()
        {
            if (_asyncReadStagePending)
            {
                throw SQL.PendingBeginXXXExists();
            }

            if (_cachedAsyncState is not null && _cachedAsyncState.PendingAsyncOperation)
            {
                // Enforce only one pending async execute at a time.
                if (_cachedAsyncState.IsActiveConnectionValid(_activeConnection))
                {
                    throw SQL.PendingBeginXXXExists();
                }

                // @TODO: This is smelly - why are we mucking with parser state obj here?
                _stateObj = null; // Session was re-claimed by session pool upon connection close.
                _cachedAsyncState.ResetAsyncState();
            }
        }

        // @TODO: isAsync isn't used.
        private void ValidateCommand(bool isAsync, [CallerMemberName] string method = "")
        {
            if (_activeConnection is null)
            {
                throw ADP.ConnectionRequired(method);
            }

            // Ensure that the connection is open and that the parser is in the correct state
            SqlConnectionInternal tdsConnection = _activeConnection.InnerConnection as SqlConnectionInternal;

            if (tdsConnection is not null) // @TODO: Why would it ever be null??
            {
                // @TODO: We check state here and in GetStateObject ... one or the other seems fishy.
                TdsParser parser = tdsConnection.Parser;
                if (parser is null || parser.State is TdsParserState.Closed)
                {
                    throw ADP.OpenConnectionRequired(method, ConnectionState.Closed);
                }

                if (parser.State is not TdsParserState.OpenLoggedIn)
                {
                    throw ADP.OpenConnectionRequired(method, ConnectionState.Broken);
                }
            }
            else if (_activeConnection.State is ConnectionState.Closed)
            {
                throw ADP.OpenConnectionRequired(method, ConnectionState.Closed);
            }
            else if (_activeConnection.State is ConnectionState.Broken)
            {
                throw ADP.OpenConnectionRequired(method, ConnectionState.Broken);
            }

            // @TODO: Ok, so ... why do we have other places calling this method?
            ValidateAsyncCommand();

            // Close any dead, non-MARS readers, if applicable, and throw if still busy. Throw if
            // we have a live reader for this command.
            _activeConnection.ValidateConnectionForExecute(method, this);

            // Check to see if the currently set transaction has completed. If so, null out our
            // local reference.
            if (_transaction is not null && _transaction.Connection is null)
            {
                _transaction = null;
            }

            // Throw if the connection is in a transaction but there is no locally assigned
            // transaction object.
            if (_activeConnection.HasLocalTransactionFromAPI && _transaction is null)
            {
                throw ADP.TransactionRequired(method);
            }

            // If we have a transaction, check to ensure that the active connection associated with
            // the transaction.
            if (_transaction is not null && _activeConnection != _transaction.Connection)
            {
                throw ADP.TransactionConnectionMismatch();
            }

            if (string.IsNullOrEmpty(CommandText))
            {
                throw ADP.CommandTextRequired(method);
            }

            ClearCompletedReconnectionState();
        }

        private void VerifyEndExecuteState(
            Task completionTask,
            string endMethod,
            bool fullCheckForColumnEncryption = false)
        {
            Debug.Assert(completionTask is not null);

            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.VerifyEndExecuteState | API | " +
                "Object Id {0}, " +
                "Client Connection Id {1}, " +
                "MARS={2}, " +
                "AsyncCommandInProgress={3}",
                ObjectID,
                _activeConnection?.ClientConnectionId,
                _activeConnection?.Parser?.MARSOn,
                _activeConnection?.AsyncCommandInProgress);

            if (completionTask.IsCanceled)
            {
                TryDecrementPendingAsyncCount();
                if (_stateObj is not null)
                {
                    // We failed to respond to attention, we have to quit!
                    _stateObj.Parser.State = TdsParserState.Broken;
                    _stateObj.Parser.Connection.BreakConnection();
                    _stateObj.Parser.ThrowExceptionAndWarning(_stateObj, this);
                }
                else
                {
                    TaskCompletionSource<object> reconnectTcs = Volatile.Read(ref _reconnectionCompletionSource);
                    Debug.Assert(reconnectTcs is null || reconnectTcs.Task.IsCanceled,
                        "ReconnectCompletionSource should be null or cancelled");
                    if (reconnectTcs is not null && reconnectTcs.Task.IsCanceled)
                    {
                        Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, reconnectTcs);
                        ReconnectGate reconnectGate = Volatile.Read(ref _reconnectionGate);
                        if (reconnectGate is not null && ReferenceEquals(reconnectGate.Completion, reconnectTcs))
                        {
                            Interlocked.CompareExchange(ref _reconnectionGate, null, reconnectGate);
                        }
                    }
                    throw SQL.CR_ReconnectionCancelled();
                }
            }
            else if (completionTask.IsFaulted)
            {
                TryDecrementPendingAsyncCount();
                throw completionTask.Exception.InnerException;
            }

            if (CachedAsyncState.EndMethodName is null)
            {
                throw ADP.MethodCalledTwice(endMethod);
            }

            if (CachedAsyncState.EndMethodName != endMethod)
            {
                TryDecrementPendingAsyncCount();
                throw ADP.MismatchedAsyncResult(CachedAsyncState.EndMethodName, endMethod);
            }

            if (_activeConnection?.State is not ConnectionState.Open ||
                !CachedAsyncState.IsActiveConnectionValid(_activeConnection))
            {
                // @TODO: Why do we have multiple checks for an "invalid" connection?
                // If the connection is not 'valid' then it was closed while we were executing
                TryDecrementPendingAsyncCount();
                throw ADP.ClosedConnectionError();
            }
        }

        private void TryDecrementPendingAsyncCount()
        {
            if (_cachedAsyncState is { PendingAsyncOperation: true } asyncState &&
                asyncState.TryClaimAsyncCountDecrement())
            {
                SqlConnection connection = asyncState.CachedAsyncConnection;
                if (connection is not null)
                {
                    if (asyncState.IsActiveConnectionValid(connection))
                    {
                        TryDecrementAsyncCount(connection);
                    }
                }
                else
                {
                    TryDecrementAsyncCount(_activeConnection);
                }
            }
        }

        private void WaitForAsyncResults(IAsyncResult asyncResult, bool isInternal)
        {
            Task completionTask = (Task)asyncResult;
            if (!asyncResult.IsCompleted)
            {
                try
                {
                    completionTask.GetAwaiter().GetResult();
                }
                catch
                {
                    // Preserve wait-only contract: callers inspect completionTask afterwards without allocating a kernel WaitHandle.
                }
            }

            if (_stateObj is not null)
            {
                _stateObj._networkPacketTaskSource = null;
            }

            // If this is an internal command we will decrement the count when the End method is
            // actually called by the user. If we are using Column Encryption and the previous task
            // failed, the async count should have already been fixed up. There is a generic issue
            // in how we handle the async count because:
            // 1) BeginExecute might or might not clean it up on failure.
            // 2) In EndExecute, we check the task state before waiting and throw if it's failed, whereas if we wait we will always adjust the count.
            if (!isInternal)
            {
                _cachedAsyncState?.MarkAsyncCountDecremented();
                _activeConnection.GetOpenTdsConnection().DecrementAsyncCount();
            }
        }

        private void WriteBeginExecuteEvent()
        {
            if (!SqlClientEventSource.Log.IsExecutionTraceEnabled())
            {
                return;
            }

            SqlClientEventSource.Log.TryBeginExecuteEvent(
                ObjectID,
                _activeConnection?.DataSource,
                _activeConnection?.Database,
                CommandText,
                _activeConnection?.ClientConnectionId);
        }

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
