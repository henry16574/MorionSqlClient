using System;
using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 SqlDataReader.GetBytesAsync、DisposeAsync/CloseAsync、TdsParser.TryRun 與 TdsParser.TransactionAsync 四項修復之回歸測試。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ReaderAsyncAndParserFixTests
{
    private const int TimeoutStateExpiredSync = 3;

    private static readonly FieldInfo s_metaDataField = typeof(SqlDataReader).GetField("_metaData", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_stateObjField = typeof(SqlDataReader).GetField("_stateObj", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserField = typeof(SqlDataReader).GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_isClosedField = typeof(SqlDataReader).GetField("_isClosed", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_lastColumnWithDataChunkReadField = typeof(SqlDataReader).GetField("_lastColumnWithDataChunkRead", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_currentTaskField = typeof(SqlDataReader).GetField("_currentTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_snapshotField = typeof(SqlDataReader).GetField("_snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cancelAsyncOnCloseField = typeof(SqlDataReader).GetField("_cancelAsyncOnCloseRequested", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_syncNextResultPendingField = typeof(SqlDataReader).GetField("s_syncNextResultPending", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserStateField = typeof(TdsParser).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_connHandlerField = typeof(TdsParser).GetField("_connHandler", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_timeoutStateField = typeof(TdsParserStateObject).GetField("_timeoutState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserLockField = typeof(SqlConnectionInternal).GetField("_parserLock", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_threadIdOwningParserLockField = typeof(SqlConnectionInternal).GetField("_threadIdOwningParserLock", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_owningObjectField = typeof(DbConnectionInternal).GetField("_owningObject", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_getBytesAsyncReadDataStageMethod = typeof(SqlDataReader).GetMethod("GetBytesAsyncReadDataStage", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly Type s_getBytesAsyncCallContextType = typeof(SqlDataReader).GetNestedType("GetBytesAsyncCallContext", BindingFlags.NonPublic)!;
    private static readonly Type s_getBytesAsyncOperationModeType = s_getBytesAsyncCallContextType.GetNestedType("OperationMode", BindingFlags.NonPublic)!;
    private static readonly ConstructorInfo s_getBytesAsyncCallContextCtor = s_getBytesAsyncCallContextType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(SqlDataReader) }, null)!;
    private static readonly FieldInfo s_ctxModeField = s_getBytesAsyncCallContextType.GetField("_mode", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_ctxColumnIndexField = s_getBytesAsyncCallContextType.GetField("_columnIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_ctxBufferField = s_getBytesAsyncCallContextType.GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_ctxIndexField = s_getBytesAsyncCallContextType.GetField("_index", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_ctxLengthField = s_getBytesAsyncCallContextType.GetField("_length", BindingFlags.Instance | BindingFlags.NonPublic)!;

    #region 測試輔助型別與建構函式

    private sealed class ProbeSqlDataReader : SqlDataReader
    {
        public ProbeSqlDataReader(CommandBehavior behavior = CommandBehavior.Default)
            : base(command: null, behavior)
        {
            _sharedState = new SharedState();
        }

        public int CloseCallCount;

        public override void Close()
        {
            Interlocked.Increment(ref CloseCallCount);
            s_isClosedField.SetValue(this, true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Close();
            }
        }
    }

    private sealed class DummySniHandle : SniHandle
    {
        private readonly Guid _connectionId = Guid.NewGuid();
        public override Guid ConnectionId => _connectionId;
        public override uint Status => TdsEnums.SNI_SUCCESS;
        public override SslProtocols ProtocolVersion => SslProtocols.None;
        public override void Dispose() { }
        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback) { }
        public override void SetBufferSize(int bufferSize) { }
        public override void DisableSsl() { }
        public override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        public override uint ReceiveAsync(ref SniPacket packet) => TdsEnums.SNI_SUCCESS_IO_PENDING;
        public override uint EnableSsl(uint options, EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken) => TdsEnums.SNI_SUCCESS;
        public override uint Receive(out SniPacket packet, int timeoutInMilliseconds) { packet = null!; return TdsEnums.SNI_ERROR; }
        public override uint Send(SniPacket packet) => TdsEnums.SNI_SUCCESS;
        public override uint SendAsync(SniPacket packet) => TdsEnums.SNI_SUCCESS;
        public override SniPacket RentPacket(int headerSize, int dataSize) => new(this, 0);
        public override void ReturnPacket(SniPacket packet) { }
#if DEBUG
        public override void KillConnection() { }
#endif
    }

    private sealed class ProbeStateObject : TdsParserStateObject
    {
        private readonly DummySniHandle _dummyHandle = new();
        private readonly SniPacket _dummyPacket;

        public ProbeStateObject(TdsParser parser) : base(parser)
        {
            _dummyPacket = new SniPacket(_dummyHandle, 0);
            SniContext = SniContext.Snix_Read;
            _outBuff = new byte[4096];
            _outBytesUsed = TdsEnums.HEADER_LEN;
            _outputPacketNumber = 1;
        }

        public Exception? ReadAsyncException { get; set; }
        public TaskCompletionSource<object>? PendingTcs { get; set; }
        public ManualResetEventSlim? ReadAsyncEntered { get; set; }
        public bool ReadAsyncCalled { get; private set; }
        public bool ReadSyncOverAsyncCalled { get; private set; }

        internal override uint Status => TdsEnums.SNI_SUCCESS;
        internal override Guid? SessionId => Guid.Empty;
        internal override SessionHandle SessionHandle => SessionHandle.FromManagedSession(_dummyHandle);
        protected override PacketHandle EmptyReadPacket => default;
        protected override void CreateSessionHandle(TdsParserStateObject physicalConnection, bool async) { }
        internal override void AssignPendingDNSInfo(string userProtocol, string DNSCacheKey, ref SQLDNSInfo pendingDNSInfo) { }
        internal override uint EnableSsl(ref uint info, bool tlsFirst, string serverCertificateFilename, EncryptionInfoAccumulator encryptionInfo) => TdsEnums.SNI_SUCCESS;
        internal override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle GetResetWritePacket(int dataSize) => PacketHandle.FromManagedPacket(_dummyPacket);
        internal override PacketHandle CreateAndSetAttentionPacket() => PacketHandle.FromManagedPacket(_dummyPacket);
        protected override uint SniPacketGetData(PacketHandle packet, byte[] _inBuff, ref uint dataSize) { dataSize = 0; return TdsEnums.SNI_SUCCESS; }
        internal override void SetPacketData(PacketHandle packet, byte[] buffer, int bytesUsed) { }
        protected override bool CheckPacket(PacketHandle packet, TaskCompletionSource<object> source) => true;
        internal override void Dispose() { }
        internal override bool IsFailedHandle() => false;
        internal override bool IsPacketEmpty(PacketHandle readPacket) => true;
        internal override void ReleasePacket(PacketHandle syncReadPacket) { }
        internal override uint WritePacket(PacketHandle packet, bool sync) => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle AddPacketToPendingList(PacketHandle packet) => packet;
        internal override void ClearAllWritePackets() { }
        internal override bool IsValidPacket(PacketHandle packetPointer) => packetPointer.Type == PacketHandle.ManagedPacketType && packetPointer.ManagedPacket != null;
        internal override uint SniGetConnectionId(ref Guid clientConnectionId) => TdsEnums.SNI_SUCCESS;
        internal override uint WaitForSSLHandShakeToComplete(out SslProtocols protocolVersion) { protocolVersion = SslProtocols.None; return TdsEnums.SNI_SUCCESS; }
        internal override uint DisableSsl() => TdsEnums.SNI_SUCCESS;
        internal override SspiContextProvider CreateSspiContextProvider() => null!;
        internal override uint EnableMars(ref uint info) => TdsEnums.SNI_SUCCESS;
        internal override uint PostReadAsyncForMars(TdsParserStateObject physicalStateObject) => TdsEnums.SNI_SUCCESS;
        internal override uint SetConnectionBufferSize(ref uint unsignedPacketSize) => TdsEnums.SNI_SUCCESS;
        internal override void DisposePacketCache() { }
        internal override SniErrorDetails GetErrorDetails() => throw new InvalidOperationException("probe-error");

        internal override PacketHandle ReadSyncOverAsync(int timeoutRemaining, out uint error)
        {
            ReadSyncOverAsyncCalled = true;
            error = TdsEnums.SNI_ERROR;
            return default;
        }

        internal override PacketHandle ReadAsync(SessionHandle handle, out uint error)
        {
            ReadAsyncCalled = true;
            ReadAsyncEntered?.Set();
            if (ReadAsyncException != null)
            {
                throw ReadAsyncException;
            }
            if (PendingTcs != null)
            {
                _networkPacketTaskSource = PendingTcs;
            }
            error = TdsEnums.SNI_SUCCESS_IO_PENDING;
            return default;
        }

        internal override void CreatePhysicalSNIHandle(string serverName, TimeoutTimer timeout, out byte[] instanceName, out ResolvedServerSpn resolvedSpn, bool flushCache, bool async, bool fParallel, TransparentNetworkResolutionState transparentNetworkResolutionState, int totalTimeout, SqlConnectionIPAddressPreference iPAddressPreference, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo, string serverSPN, bool isIntegratedSecurity, bool tlsFirst, string hostNameInCertificate, string serverCertificateFilename)
        {
            instanceName = Array.Empty<byte>();
            resolvedSpn = default;
        }

        protected override void FreeGcHandle(int remaining, bool release) { }
        protected override void RemovePacketFromPendingList(PacketHandle pointer) { }
    }

    private static (TdsParser Parser, SqlConnectionInternal ConnHandler, ProbeStateObject StateObj) CreateParserWithConnHandler()
    {
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var connHandler = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        s_parserLockField.SetValue(connHandler, new SqlConnectionInternal.SyncAsyncLock());
        s_threadIdOwningParserLockField.SetValue(connHandler, -1);
        s_owningObjectField.SetValue(connHandler, new WeakReference<DbConnection>(null!));
        s_connHandlerField.SetValue(parser, connHandler);
        var stateObj = new ProbeStateObject(parser);
        return (parser, connHandler, stateObj);
    }

    private static TdsColumnMetadataToken CreateVarBinaryMetadata()
    {
        var metadata = new TdsColumnMetadataToken(1);
        metadata[0].MetaType = MetaType.GetMetaTypeFromSqlDbType(SqlDbType.VarBinary, isMultiValued: false);
        return metadata;
    }

    private static object CreateGetBytesReadContext(SqlDataReader reader, byte[] buffer)
    {
        object context = s_getBytesAsyncCallContextCtor.Invoke(new object[] { reader });
        s_ctxModeField.SetValue(context, Enum.ToObject(s_getBytesAsyncOperationModeType, 1)); // OperationMode.Read
        s_ctxColumnIndexField.SetValue(context, 0);
        s_ctxBufferField.SetValue(context, buffer);
        s_ctxIndexField.SetValue(context, 0);
        s_ctxLengthField.SetValue(context, buffer.Length);
        return context;
    }

    private static byte[] CreateDoneToken(ushort status = 0, ushort curCmd = 0, long rowCount = 0)
    {
        byte[] bytes = new byte[13];
        bytes[0] = TdsEnums.SQLDONE;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(1, 2), status);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(3, 2), curCmd);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(5, 8), rowCount);
        return bytes;
    }

    private static byte[] CreateSqlErrorToken(int number, byte state, byte errorClass, string message)
    {
        byte[] msgBytes = Encoding.Unicode.GetBytes(message);
        int payloadLen = 4 + 1 + 1 + 2 + msgBytes.Length + 1 + 1 + 4;
        byte[] bytes = new byte[1 + 2 + payloadLen];
        int offset = 0;
        bytes[offset++] = TdsEnums.SQLERROR;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), (ushort)payloadLen);
        offset += 2;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), number);
        offset += 4;
        bytes[offset++] = state;
        bytes[offset++] = errorClass;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), (ushort)message.Length);
        offset += 2;
        msgBytes.CopyTo(bytes.AsSpan(offset));
        offset += msgBytes.Length;
        bytes[offset++] = 0; // server length
        bytes[offset++] = 0; // procedure length
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), 1);
        return bytes;
    }

    #endregion

    #region 缺陷 #2：GetBytesAsync 原子預留 _currentTask 與取消時等待網路讀取並清理

    /// <summary>驗證循序欄位資料已完全在緩衝區時，GetBytesAsync 會同步完成讀取並清除 s_syncNextResultPending 哨兵與 _asyncReadWithoutSnapshot。</summary>
    [TestMethod]
    public void Given_SequentialBufferedColumnReady_When_GetBytesAsyncCalled_Then_ReadsSynchronouslyAndClearsSentinel()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        var stateObj = new ProbeStateObject(parser);
        byte[] source = { 0x10, 0x20, 0x30, 0x40 };
        stateObj.SetBuffer(source, 0, source.Length);
        stateObj._inBytesPacket = source.Length;
        var reader = new ProbeSqlDataReader(CommandBehavior.SequentialAccess);
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = source.Length;
        s_metaDataField.SetValue(reader, CreateVarBinaryMetadata());
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, 0);
        byte[] dest = new byte[source.Length];

        // Act
        Task<int>? task;
        int bytesRead;
        try
        {
            task = reader.GetBytesAsync(0, dest, 0, dest.Length, 0, CancellationToken.None, out bytesRead);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNull(task);
        Assert.AreEqual(source.Length, bytesRead);
        CollectionAssert.AreEqual(source, dest);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
        Assert.IsFalse(stateObj._asyncReadWithoutSnapshot);
        Assert.IsTrue(stateObj._syncOverAsync);
    }

    /// <summary>驗證 _currentTask 已被占用時呼叫 GetBytesAsync，會立即回傳 AsyncOperationPending 失敗工作且不設定 _asyncReadWithoutSnapshot。</summary>
    [TestMethod]
    public void Given_CurrentTaskAlreadyHeld_When_GetBytesAsyncCalledOnCurrentColumn_Then_ReturnsPendingExceptionWithoutPreparingAsyncState()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        var stateObj = new ProbeStateObject(parser);
        var sentinel = (Task)s_syncNextResultPendingField.GetValue(null)!;
        var reader = new ProbeSqlDataReader(CommandBehavior.SequentialAccess);
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = 4;
        s_metaDataField.SetValue(reader, CreateVarBinaryMetadata());
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, 0);
        s_currentTaskField.SetValue(reader, sentinel);

        // Act
        Task<int>? task;
        try
        {
            task = reader.GetBytesAsync(0, new byte[4], 0, 4, 0, CancellationToken.None, out _);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(task);
        Assert.IsTrue(task.IsFaulted);
        Assert.IsInstanceOfType<InvalidOperationException>(task.Exception!.InnerException);
        Assert.IsFalse(stateObj._asyncReadWithoutSnapshot);
        Assert.AreSame(sentinel, s_currentTaskField.GetValue(reader));
    }

    /// <summary>驗證 _cancelAsyncOnCloseRequested 為 true 時進入 GetBytesAsync 目前欄位分支，應回傳已取消工作並歸還 _currentTask 哨兵而不進入 PrepareAsyncInvocation。</summary>
    [TestMethod]
    public void Given_CancelAsyncOnCloseRequested_When_GetBytesAsyncCalledOnCurrentColumn_Then_ReturnsCanceledAndReleasesSentinel()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        var stateObj = new ProbeStateObject(parser);
        var reader = new ProbeSqlDataReader(CommandBehavior.SequentialAccess);
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = 4;
        s_metaDataField.SetValue(reader, CreateVarBinaryMetadata());
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, 0);
        s_cancelAsyncOnCloseField.SetValue(reader, true);

        // Act
        Task<int>? task;
        try
        {
            task = reader.GetBytesAsync(0, new byte[4], 0, 4, 0, CancellationToken.None, out _);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(task);
        Assert.IsTrue(task.IsCanceled);
        Assert.IsFalse(stateObj._asyncReadWithoutSnapshot);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
    }

    /// <summary>驗證 GetBytesAsyncReadDataStage 遇到 _cancelAsyncOnCloseRequested 且仍有未完成 SNI 讀取時，會維持 _currentTask 直到網路讀取完成後才清理 _asyncReadWithoutSnapshot 並取消工作。</summary>
    [TestMethod]
    public async Task Given_CancelAsyncOnCloseWithPendingNetworkRead_When_GetBytesAsyncReadDataStageCalled_Then_WaitsForNetworkBeforeCleanup()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var networkTcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateObj = new ProbeStateObject(parser)
        {
            PendingTcs = networkTcs,
            _asyncReadWithoutSnapshot = true,
            _syncOverAsync = false,
        };
        stateObj.SetBuffer(Array.Empty<byte>(), 0, 0);
        var sentinel = (Task)s_syncNextResultPendingField.GetValue(null)!;
        var reader = new ProbeSqlDataReader(CommandBehavior.SequentialAccess);
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = 8;
        s_metaDataField.SetValue(reader, CreateVarBinaryMetadata());
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, 0);
        s_currentTaskField.SetValue(reader, sentinel);
        s_cancelAsyncOnCloseField.SetValue(reader, true);
        object context = CreateGetBytesReadContext(reader, new byte[8]);

        // Act
        Task<int> stageTask;
        bool completedBeforeNetwork;
        bool asyncFlagBeforeNetwork;
        Task? currentTaskBeforeNetwork;
        try
        {
            stageTask = (Task<int>)s_getBytesAsyncReadDataStageMethod.Invoke(reader, new object?[] { context, false, 0 })!;
            completedBeforeNetwork = stageTask.IsCompleted;
            asyncFlagBeforeNetwork = stateObj._asyncReadWithoutSnapshot;
            currentTaskBeforeNetwork = (Task?)s_currentTaskField.GetValue(reader);
            networkTcs.TrySetResult(null!);
            try
            {
                _ = await stageTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(completedBeforeNetwork);
        Assert.IsTrue(asyncFlagBeforeNetwork);
        Assert.AreSame(stageTask, currentTaskBeforeNetwork);
        Assert.IsTrue(stageTask.IsCanceled);
        Assert.IsFalse(stateObj._asyncReadWithoutSnapshot);
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
    }

    /// <summary>驗證 GetBytesAsyncReadDataStage 遇到 _cancelAsyncOnCloseRequested 且無進行中 SNI 讀取時，會立即清理 _asyncReadWithoutSnapshot、清除 _currentTask 並取消工作。</summary>
    [TestMethod]
    public void Given_CancelAsyncOnCloseWithoutPendingNetworkRead_When_GetBytesAsyncReadDataStageCalled_Then_CleansUpImmediatelyAndCancelsTask()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var completedTcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        completedTcs.SetResult(null!);
        var stateObj = new ProbeStateObject(parser)
        {
            PendingTcs = completedTcs,
            _asyncReadWithoutSnapshot = true,
            _syncOverAsync = false,
        };
        stateObj.SetBuffer(Array.Empty<byte>(), 0, 0);
        var sentinel = (Task)s_syncNextResultPendingField.GetValue(null)!;
        var reader = new ProbeSqlDataReader(CommandBehavior.SequentialAccess);
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = 8;
        s_metaDataField.SetValue(reader, CreateVarBinaryMetadata());
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, 0);
        s_currentTaskField.SetValue(reader, sentinel);
        s_cancelAsyncOnCloseField.SetValue(reader, true);
        object context = CreateGetBytesReadContext(reader, new byte[8]);

        // Act
        Task<int> stageTask;
        try
        {
            stageTask = (Task<int>)s_getBytesAsyncReadDataStageMethod.Invoke(reader, new object?[] { context, false, 0 })!;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(stageTask.IsCanceled);
        Assert.IsFalse(stateObj._asyncReadWithoutSnapshot);
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
    }

    #endregion

    #region 缺陷 #5：TryDrainBufferedBeforeClose 非 SqlException 一律執行 FinishDrainAndClose

    /// <summary>驗證 DisposeAsync 緩衝快速路徑拋出非 SqlException 時，仍會呼叫 FinishDrainAndClose 關閉讀取器、清除 _currentTask 並保留原始例外。</summary>
    [TestMethod]
    public void Given_NonSqlExceptionDuringDisposeAsyncBufferedDrain_When_DisposeAsyncCalled_Then_PropagatesExceptionAndClosesReader()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var expectedException = new InvalidOperationException("drain-non-sql-failure");
        var stateObj = new ProbeStateObject(parser)
        {
            HasPendingData = true,
            ReadAsyncException = expectedException,
        };
        stateObj.SetBuffer(Array.Empty<byte>(), 0, 0);
        var reader = new ProbeSqlDataReader();
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);

        // Act
        Action act = () => _ = reader.DisposeAsync();
        InvalidOperationException? thrown = null;
        try
        {
            act();
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.AreSame(expectedException, thrown);
        Assert.AreEqual(1, reader.CloseCallCount);
        Assert.IsTrue(reader.IsClosed);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
        Assert.IsNull(s_snapshotField.GetValue(reader));
        Assert.IsTrue(stateObj._syncOverAsync);
    }

    /// <summary>驗證 CloseAsync 緩衝快速路徑拋出非 SqlException 時，會回傳失敗工作並完成 FinishDrainAndClose 關閉讀取器。</summary>
    [TestMethod]
    public void Given_NonSqlExceptionDuringCloseAsyncBufferedDrain_When_CloseAsyncCalled_Then_ReturnsFaultedTaskAndClosesReader()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var expectedException = new InvalidOperationException("close-drain-failure");
        var stateObj = new ProbeStateObject(parser)
        {
            HasPendingData = true,
            ReadAsyncException = expectedException,
        };
        stateObj.SetBuffer(Array.Empty<byte>(), 0, 0);
        var reader = new ProbeSqlDataReader();
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);

        // Act
        Task closeTask;
        try
        {
            closeTask = reader.CloseAsync();
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(closeTask.IsFaulted);
        Assert.AreSame(expectedException, closeTask.Exception!.InnerException);
        Assert.AreEqual(1, reader.CloseCallCount);
        Assert.IsTrue(reader.IsClosed);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
        Assert.IsNull(s_snapshotField.GetValue(reader));
        Assert.IsTrue(stateObj._syncOverAsync);
    }

    /// <summary>驗證緩衝區內含完整 DONE token 時，DisposeAsync 緩衝快速路徑應同步排空並關閉讀取器而不擲出例外。</summary>
    [TestMethod]
    public void Given_BufferedDoneToken_When_DisposeAsyncCalled_Then_CompletesSynchronouslyAndClosesReader()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        byte[] donePacket = CreateDoneToken();
        var stateObj = new ProbeStateObject(parser)
        {
            HasPendingData = true,
            _messageStatus = TdsEnums.ST_EOM,
        };
        stateObj.SetBuffer(donePacket, 0, donePacket.Length);
        stateObj._inBytesPacket = donePacket.Length;
        var reader = new ProbeSqlDataReader();
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);

        // Act
        ValueTask disposeTask;
        try
        {
            disposeTask = reader.DisposeAsync();
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(disposeTask.IsCompletedSuccessfully);
        Assert.AreEqual(1, reader.CloseCallCount);
        Assert.IsTrue(reader.IsClosed);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
    }

    #endregion

    #region 缺陷 #6：RunBehavior.Clean 遇到致命 SQLERROR 時維持非同步排空

    /// <summary>驗證非同步且未逾時之 Clean | ReturnImmediately 排空遇到致命 SQLERROR 時，會維持 _syncOverAsync 為 false 並保留 ReturnImmediately 不阻塞於尾端封包，最後由 ThrowExceptionAndWarning 擲出 SqlException。</summary>
    [TestMethod]
    public void Given_FatalSqlErrorDuringAsyncCleanDrain_When_TryRunCalled_Then_PreservesAsyncModeAndReturnsImmediately()
    {
        // Arrange
        var (parser, _, stateObj) = CreateParserWithConnHandler();
        byte[] errorPacket = CreateSqlErrorToken(50000, 1, TdsEnums.FATAL_ERROR_CLASS, "fatal");
        stateObj.HasPendingData = true;
        stateObj._syncOverAsync = false;
        stateObj._messageStatus = 0;
        stateObj.SetBuffer(errorPacket, 0, errorPacket.Length);
        stateObj._inBytesPacket = errorPacket.Length;

        // Act
        SqlException? thrown = null;
        try
        {
            _ = parser.TryRun(RunBehavior.Clean | RunBehavior.ReturnImmediately, null, null, null, stateObj, out _);
        }
        catch (SqlException ex)
        {
            thrown = ex;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(thrown);
        Assert.AreEqual(50000, thrown.Number);
        Assert.AreEqual(TdsEnums.FATAL_ERROR_CLASS, thrown.Class);
        Assert.IsFalse(stateObj._syncOverAsync);
        Assert.IsFalse(stateObj.ReadAsyncCalled);
        Assert.IsFalse(stateObj.ReadSyncOverAsyncCalled);
    }

    /// <summary>驗證同步模式（_syncOverAsync 為 true）之 Clean | ReturnImmediately 排空遇到致命 SQLERROR 時，仍會清除 ReturnImmediately 並於同次呼叫繼續消費尾端 DONE 後擲出 SqlException。</summary>
    [TestMethod]
    public void Given_FatalSqlErrorDuringSyncCleanDrain_When_TryRunCalled_Then_ClearsReturnImmediatelyAndConsumesTrailingDone()
    {
        // Arrange
        var (parser, _, stateObj) = CreateParserWithConnHandler();
        byte[] errorBytes = CreateSqlErrorToken(50000, 1, TdsEnums.FATAL_ERROR_CLASS, "fatal");
        byte[] doneBytes = CreateDoneToken();
        byte[] combined = new byte[errorBytes.Length + doneBytes.Length];
        errorBytes.CopyTo(combined, 0);
        doneBytes.CopyTo(combined, errorBytes.Length);
        stateObj.HasPendingData = true;
        stateObj._syncOverAsync = true;
        stateObj._messageStatus = TdsEnums.ST_EOM;
        stateObj.SetBuffer(combined, 0, combined.Length);
        stateObj._inBytesPacket = combined.Length;

        // Act
        SqlException? thrown = null;
        try
        {
            _ = parser.TryRun(RunBehavior.Clean | RunBehavior.ReturnImmediately, null, null, null, stateObj, out _);
        }
        catch (SqlException ex)
        {
            thrown = ex;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(thrown);
        Assert.AreEqual(50000, thrown.Number);
        Assert.AreEqual(TdsEnums.FATAL_ERROR_CLASS, thrown.Class);
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.AreEqual(0, stateObj._inBytesPacket);
        Assert.IsFalse(stateObj.HasPendingData);
    }

    /// <summary>驗證已逾時（IsTimeoutStateExpired 為 true）之 Clean | ReturnImmediately 排空遇到致命 SQLERROR 時，會轉為非 ReturnImmediately 消費尾端 DONE、保持 _syncOverAsync 為 true 並擲出 SqlException。</summary>
    [TestMethod]
    public void Given_FatalSqlErrorDuringTimedOutCleanDrain_When_TryRunCalled_Then_ClearsReturnImmediatelyAndKeepsSyncOverAsync()
    {
        // Arrange
        var (parser, _, stateObj) = CreateParserWithConnHandler();
        byte[] errorBytes = CreateSqlErrorToken(50000, 1, TdsEnums.FATAL_ERROR_CLASS, "fatal");
        byte[] doneBytes = CreateDoneToken();
        byte[] combined = new byte[errorBytes.Length + doneBytes.Length];
        errorBytes.CopyTo(combined, 0);
        doneBytes.CopyTo(combined, errorBytes.Length);
        stateObj.HasPendingData = true;
        stateObj._syncOverAsync = false;
        stateObj._messageStatus = TdsEnums.ST_EOM;
        s_timeoutStateField.SetValue(stateObj, TimeoutStateExpiredSync);
        stateObj.SetBuffer(combined, 0, combined.Length);
        stateObj._inBytesPacket = combined.Length;

        // Act
        SqlException? thrown = null;
        try
        {
            _ = parser.TryRun(RunBehavior.Clean | RunBehavior.ReturnImmediately, null, null, null, stateObj, out _);
        }
        catch (SqlException ex)
        {
            thrown = ex;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(thrown);
        Assert.AreEqual(50000, thrown.Number);
        Assert.AreEqual(TdsEnums.FATAL_ERROR_CLASS, thrown.Class);
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.AreEqual(0, stateObj._inBytesPacket);
    }

    #endregion

    #region 缺陷 #7：TdsExecuteTransactionManagerRequestAsync 例外與取消後保留 _syncOverAsync = true

    /// <summary>驗證 TdsExecuteTransactionManagerRequestAsync 遭遇非取消例外時，finally 不會將 _syncOverAsync 還原回進入前的 false。</summary>
    [TestMethod]
    public async Task Given_NonCancelExceptionInTransactionRequestAsync_When_RequestFails_Then_KeepsSyncOverAsyncTrue()
    {
        // Arrange
        var (parser, connHandler, stateObj) = CreateParserWithConnHandler();
        stateObj._syncOverAsync = false;
        string invalidSavepointName = new('x', 200);

        // Act
        ArgumentOutOfRangeException? thrown = null;
        try
        {
            await parser.TdsExecuteTransactionManagerRequestAsync(
                TdsEnums.TransactionManagerRequestType.Save,
                invalidSavepointName,
                TdsEnums.TransactionManagerIsolationLevel.Unspecified,
                timeout: 30,
                transaction: null,
                stateObj,
                isDelegateControlRequest: true,
                CancellationToken.None);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            thrown = ex;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(thrown);
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.IsFalse(connHandler.ThreadHasParserLockForClose);
        Assert.IsFalse(connHandler._parserLock.ThreadMayHaveLock);
    }

    /// <summary>驗證 TdsExecuteTransactionManagerRequestAsync 遭 Attention 取消（SqlException 分支）時，會拋出 OperationCanceledException 且保留 _syncOverAsync 為 true。</summary>
    [TestMethod]
    public async Task Given_AttentionCanceledSqlException_When_TransactionRequestAsyncCanceled_Then_ThrowsOperationCanceledAndKeepsSyncOverAsyncTrue()
    {
        // Arrange
        var (parser, connHandler, stateObj) = CreateParserWithConnHandler();
        var pendingTcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readEntered = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        stateObj._syncOverAsync = false;
        stateObj.PendingTcs = pendingTcs;
        stateObj.ReadAsyncEntered = readEntered;
        stateObj.SetBuffer(Array.Empty<byte>(), 0, 0);
        var errors = new SqlErrorCollection();
        errors.Add(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, "srv", SQLMessage.OperationCancelled(), "", 0));
        SqlException attentionCancelEx = SqlException.CreateException(errors, "16.0");

        // Act
        Task requestTask = parser.TdsExecuteTransactionManagerRequestAsync(
            TdsEnums.TransactionManagerRequestType.Save,
            "sp1",
            TdsEnums.TransactionManagerIsolationLevel.Unspecified,
            timeout: 30,
            transaction: null,
            stateObj,
            isDelegateControlRequest: true,
            cts.Token).AsTask();
        bool entered = readEntered.Wait(TimeSpan.FromSeconds(5));
        cts.Cancel();
        pendingTcs.TrySetException(attentionCancelEx);
        OperationCanceledException? thrown = null;
        try
        {
            await requestTask;
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(entered);
        Assert.IsNotNull(thrown);
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.IsFalse(connHandler.ThreadHasParserLockForClose);
        Assert.IsFalse(connHandler._parserLock.ThreadMayHaveLock);
    }

    /// <summary>驗證 TdsExecuteTransactionManagerRequestAsync 正常收到 DONE token 時，會成功完成並將 _syncOverAsync 還原回進入前的 false。</summary>
    [TestMethod]
    public async Task Given_HealthyDoneResponse_When_TransactionRequestAsyncSucceeds_Then_RestoresHadSyncOverAsyncFalse()
    {
        // Arrange
        var (parser, connHandler, stateObj) = CreateParserWithConnHandler();
        byte[] donePacket = CreateDoneToken();
        stateObj._syncOverAsync = false;
        stateObj._messageStatus = TdsEnums.ST_EOM;
        stateObj.SetBuffer(donePacket, 0, donePacket.Length);
        stateObj._inBytesPacket = donePacket.Length;

        // Act
        try
        {
            await parser.TdsExecuteTransactionManagerRequestAsync(
                TdsEnums.TransactionManagerRequestType.Save,
                "sp1",
                TdsEnums.TransactionManagerIsolationLevel.Unspecified,
                timeout: 30,
                transaction: null,
                stateObj,
                isDelegateControlRequest: true,
                CancellationToken.None);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(stateObj._syncOverAsync);
        Assert.IsFalse(connHandler.ThreadHasParserLockForClose);
        Assert.IsFalse(connHandler._parserLock.ThreadMayHaveLock);
    }

    #endregion
}
