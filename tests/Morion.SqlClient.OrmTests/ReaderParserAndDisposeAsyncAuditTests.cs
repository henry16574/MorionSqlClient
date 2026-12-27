using System;
using System.Buffers.Binary;
using System.Data;
using System.Data.SqlTypes;
using System.Reflection;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 SqlDataReader、TdsParserStateObject.Multiplexer、DisposeAsync/CloseAsync 與 SqlBuffer 向量讀取七項審查修復之回歸測試。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ReaderParserAndDisposeAsyncAuditTests
{
    private static readonly FieldInfo s_metaDataField = typeof(SqlDataReader).GetField("_metaData", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_stateObjField = typeof(SqlDataReader).GetField("_stateObj", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserField = typeof(SqlDataReader).GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_isClosedField = typeof(SqlDataReader).GetField("_isClosed", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_lastColumnWithDataChunkReadField = typeof(SqlDataReader).GetField("_lastColumnWithDataChunkRead", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_currentTaskField = typeof(SqlDataReader).GetField("_currentTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_snapshotField = typeof(SqlDataReader).GetField("_snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_syncNextResultPendingField = typeof(SqlDataReader).GetField("s_syncNextResultPending", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_partialPacketField = typeof(TdsParserStateObject).GetField("_partialPacket", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserStateField = typeof(TdsParser).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_timeoutStateField = typeof(TdsParserStateObject).GetField("_timeoutState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_willHaveEnoughDataMethod = typeof(SqlDataReader).GetMethod("WillHaveEnoughData", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_finishDrainAndCloseMethod = typeof(SqlDataReader).GetMethod("FinishDrainAndClose", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_advanceDrainSnapshotMethod = typeof(SqlDataReader).GetMethod("AdvanceDrainSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_tryDrainStepLockedMethod = typeof(SqlDataReader).GetMethod("TryDrainStepLocked", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cleanupAfterAsyncMethod = typeof(SqlDataReader).GetMethod("CleanupAfterAsyncInvocationInternal", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private const int TimeoutStateExpiredSync = 3;

    #region 測試輔助型別

    private sealed class ProbeSqlDataReader : SqlDataReader
    {
        public ProbeSqlDataReader() : base(command: null, CommandBehavior.Default)
        {
            _sharedState = new SharedState();
        }

        public int CloseCallCount;
        public ManualResetEventSlim? CloseEntered { get; set; }
        public ManualResetEventSlim? AllowCloseExit { get; set; }

        public override void Close()
        {
            Interlocked.Increment(ref CloseCallCount);
            CloseEntered?.Set();
            AllowCloseExit?.Wait(TimeSpan.FromSeconds(5));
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

    private sealed class ProbeDrainStateObject : TdsParserStateObject
    {
        private readonly DummySniHandle _dummyHandle = new();

        public ProbeDrainStateObject(TdsParser parser) : base(parser)
        {
            SniContext = SniContext.Snix_Read;
        }

        public bool ReadAsyncCalled { get; private set; }
        public bool ReadSyncOverAsyncCalled { get; private set; }
        public bool CapturedSyncOverAsyncInReadAsync { get; private set; }

        internal override uint Status => TdsEnums.SNI_SUCCESS;
        internal override Guid? SessionId => Guid.Empty;
        internal override SessionHandle SessionHandle => SessionHandle.FromManagedSession(_dummyHandle);
        protected override PacketHandle EmptyReadPacket => default;
        protected override void CreateSessionHandle(TdsParserStateObject physicalConnection, bool async) { }
        internal override void AssignPendingDNSInfo(string userProtocol, string DNSCacheKey, ref SQLDNSInfo pendingDNSInfo) { }
        internal override uint EnableSsl(ref uint info, bool tlsFirst, string serverCertificateFilename, EncryptionInfoAccumulator encryptionInfo) => TdsEnums.SNI_SUCCESS;
        internal override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle GetResetWritePacket(int dataSize) => default;
        internal override PacketHandle CreateAndSetAttentionPacket() => default;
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
        internal override bool IsValidPacket(PacketHandle packetPointer) => false;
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
            CapturedSyncOverAsyncInReadAsync = _syncOverAsync;
            _networkPacketTaskSource ??= new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private static byte[] CreateTdsPacket(byte type, byte status, ushort packetId, ReadOnlySpan<byte> payload)
    {
        int totalLength = TdsEnums.HEADER_LEN + payload.Length;
        byte[] packet = new byte[totalLength];
        packet[0] = type;
        packet[1] = status;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)totalLength);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 0);
        packet[6] = (byte)packetId;
        packet[7] = 0;
        payload.CopyTo(packet.AsSpan(TdsEnums.HEADER_LEN));
        return packet;
    }

    #endregion

    #region 缺陷 #1：WillHaveEnoughData 處理未知長度與進行中 PLP 欄位

    /// <summary>驗證當進行中的 PLP 欄位具有未知長度（_columnDataBytesRemaining = -2）且 _lastColumnWithDataChunkRead 為 -1 時，WillHaveEnoughData 回傳 false。</summary>
    [TestMethod]
    public void Given_PlpColumnWithUnknownRemainingLength_When_WillHaveEnoughDataCalled_Then_ReturnsFalse()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] buffer = new byte[64];
        stateObj.SetBuffer(buffer, 0, buffer.Length);
        stateObj._inBytesPacket = buffer.Length;
        var metadata = new TdsColumnMetadataToken(1);
        metadata[0].MetaType = MetaType.MetaMaxVarChar;
        var reader = new ProbeSqlDataReader();
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = -2L;
        s_metaDataField.SetValue(reader, metadata);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, -1);

        // Act
        bool hasEnough;
        try
        {
            hasEnough = (bool)s_willHaveEnoughDataMethod.Invoke(reader, new object[] { 0, false })!;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(hasEnough);
    }

    /// <summary>驗證非 PLP 固定長度欄位在緩衝區具備足夠剩餘位元組時，WillHaveEnoughData 回傳 true。</summary>
    [TestMethod]
    public void Given_NonPlpColumnWithSufficientBufferedBytes_When_WillHaveEnoughDataCalled_Then_ReturnsTrue()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] buffer = new byte[16];
        stateObj.SetBuffer(buffer, 0, buffer.Length);
        stateObj._inBytesPacket = buffer.Length;
        var metadata = new TdsColumnMetadataToken(1);
        metadata[0].MetaType = MetaType.GetMetaTypeFromSqlDbType(SqlDbType.Int, isMultiValued: false);
        var reader = new ProbeSqlDataReader();
        reader._sharedState._dataReady = true;
        reader._sharedState._nextColumnHeaderToRead = 1;
        reader._sharedState._nextColumnDataToRead = 0;
        reader._sharedState._columnDataBytesRemaining = 4L;
        s_metaDataField.SetValue(reader, metadata);
        s_stateObjField.SetValue(reader, stateObj);
        s_lastColumnWithDataChunkReadField.SetValue(reader, -1);

        // Act
        bool hasEnough;
        try
        {
            hasEnough = (bool)s_willHaveEnoughDataMethod.Invoke(reader, new object[] { 0, false })!;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(hasEnough);
    }

    #endregion

    #region 缺陷 #6：ProcessSniSlice 在 PartialPacket 已含完整封包時保留新切片並安全擴容

    /// <summary>驗證當 _partialPacket 已包含一個完整 TDS 封包時，ProcessSniSlice 不會丟棄傳入的 slice 且不會直接借用 sliceBuffer。</summary>
    [TestMethod]
    public void Given_CompletePartialPacket_When_ProcessSniSliceReceivesTrailingSlice_Then_ConsumesPartialAndPreservesSliceCopy()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] completePacket = CreateTdsPacket(0x04, 0x01, 1, new byte[] { 0x11, 0x22, 0x33, 0x44 });
        var partial = new Packet
        {
            Buffer = completePacket,
            CurrentLength = completePacket.Length,
            DataLength = 4,
        };
        s_partialPacketField.SetValue(stateObj, partial);
        byte[] sliceSource = new byte[] { 0xFF, 0x04, 0x01, 0x00, 0x0E, 0x00 };
        var savedProcessSni = LocalAppContextSwitches.s_useCompatibilityProcessSni;

        // Act
        Packet? remaining;
        byte[]? copiedBytes = null;
        bool aliasedSource = false;
        try
        {
            LocalAppContextSwitches.s_useCompatibilityProcessSni = LocalAppContextSwitches.SwitchValue.False;
            stateObj.ProcessSniSlice(sliceSource, 1, 5);
            remaining = stateObj.PartialPacket;
            if (remaining != null)
            {
                aliasedSource = ReferenceEquals(remaining.Buffer, sliceSource);
                copiedBytes = remaining.Buffer.AsSpan(0, remaining.CurrentLength).ToArray();
            }
        }
        finally
        {
            LocalAppContextSwitches.s_useCompatibilityProcessSni = savedProcessSni;
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(remaining);
        Assert.IsFalse(aliasedSource);
        Assert.AreEqual(12, stateObj._inBytesRead);
        CollectionAssert.AreEqual(new byte[] { 0x04, 0x01, 0x00, 0x0E, 0x00 }, copiedBytes);
    }

    /// <summary>驗證當 _partialPacket 內含完整封包加尾端殘留資料時，ProcessSniSlice 會擴容 _partialPacket.Buffer 並依序拼接新切片。</summary>
    [TestMethod]
    public void Given_PartialPacketWithCompletePacketAndRemainder_When_ProcessSniSliceReceivesLargeSlice_Then_GrowsBufferAndAppendsSlice()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] first = CreateTdsPacket(0x04, 0x00, 1, new byte[] { 0x01, 0x02, 0x03, 0x04 });
        byte[] tailHeader = new byte[] { 0x04, 0x01, 0x00, 0x18 };
        byte[] combined = new byte[first.Length + tailHeader.Length];
        first.CopyTo(combined, 0);
        tailHeader.CopyTo(combined, first.Length);
        var partial = new Packet
        {
            Buffer = combined,
            CurrentLength = combined.Length,
            DataLength = 4,
        };
        s_partialPacketField.SetValue(stateObj, partial);
        byte[] newSlice = new byte[20];
        newSlice.AsSpan().Fill(0xAB);
        var savedProcessSni = LocalAppContextSwitches.s_useCompatibilityProcessSni;

        // Act
        Packet? remaining;
        int remainingLen = 0;
        byte[]? remainingBytes = null;
        try
        {
            LocalAppContextSwitches.s_useCompatibilityProcessSni = LocalAppContextSwitches.SwitchValue.False;
            stateObj.ProcessSniSlice(newSlice, 0, newSlice.Length);
            remaining = stateObj.PartialPacket;
            if (remaining != null)
            {
                remainingLen = remaining.CurrentLength;
                remainingBytes = remaining.Buffer.AsSpan(0, remainingLen).ToArray();
            }
        }
        finally
        {
            LocalAppContextSwitches.s_useCompatibilityProcessSni = savedProcessSni;
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsNotNull(remaining);
        Assert.AreEqual(tailHeader.Length + newSlice.Length, remainingLen);
        CollectionAssert.AreEqual(tailHeader, remainingBytes.AsSpan(0, tailHeader.Length).ToArray());
        CollectionAssert.AreEqual(newSlice, remainingBytes.AsSpan(tailHeader.Length, newSlice.Length).ToArray());
    }

    #endregion

    #region 缺陷 #7：FinishDrainAndClose 持有 _currentTask 避免競態且無自我死鎖

    /// <summary>驗證 FinishDrainAndClose 期間同一執行緒重入 Close() 不會自我死鎖，且併發 Close() 會等待至 Close() 完成後才返回。</summary>
    [TestMethod]
    public void Given_FinishDrainAndCloseInProgress_When_ConcurrentCloseCalled_Then_WaitsForOwnedCloseWithoutSelfDeadlock()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        using var closeEntered = new ManualResetEventSlim(false);
        using var allowCloseExit = new ManualResetEventSlim(false);
        var reader = new ProbeSqlDataReader
        {
            CloseEntered = closeEntered,
            AllowCloseExit = allowCloseExit,
        };
        var drainTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s_currentTaskField.SetValue(reader, drainTcs.Task);
        s_stateObjField.SetValue(reader, stateObj);

        // Act
        Task ownerTask = Task.Run(() =>
            s_finishDrainAndCloseMethod.Invoke(reader, new object?[] { drainTcs.Task, drainTcs, false }));
        bool entered = closeEntered.Wait(TimeSpan.FromSeconds(5));
        Task concurrentCloseTask = Task.Run(() => ((SqlDataReader)reader).Close());
        bool concurrentFinishedEarly = concurrentCloseTask.Wait(TimeSpan.FromMilliseconds(150));
        allowCloseExit.Set();
        bool bothFinished;
        try
        {
            bothFinished = Task.WaitAll(new[] { ownerTask, concurrentCloseTask }, TimeSpan.FromSeconds(5));
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(entered);
        Assert.IsFalse(concurrentFinishedEarly);
        Assert.IsTrue(bothFinished);
        Assert.IsTrue(drainTcs.Task.IsCompleted);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
    }

    /// <summary>驗證以 s_syncNextResultPending 執行緩衝快速路徑收尾時，擁有執行緒呼叫 Close() 不會自我死鎖且正確釋放 _currentTask。</summary>
    [TestMethod]
    public void Given_SyncSentinelOwnedByCurrentThread_When_FinishDrainAndCloseRuns_Then_CompletesWithoutDeadlockAndClearsCurrentTask()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        var sentinel = (Task)s_syncNextResultPendingField.GetValue(null)!;
        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        s_currentTaskField.SetValue(reader, sentinel);
        s_stateObjField.SetValue(reader, stateObj);
        s_parserField.SetValue(reader, parser);

        // Act
        try
        {
            _ = s_finishDrainAndCloseMethod.Invoke(reader, new object?[] { sentinel, null, false });
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(reader.IsClosed);
        Assert.IsNull(s_currentTaskField.GetValue(reader));
    }

    #endregion

    #region 缺陷 #8：Attention 未確認時 DisposeAsync / CloseAsync 不走同步快速路徑

    /// <summary>驗證當 _attentionSent 為 true 且 HasReceivedAttention 為 false（即使 HasPendingData 為 false），CloseAsync 不會跳過排空直接同步返回。</summary>
    [TestMethod]
    public async Task Given_UnacknowledgedAttentionWithoutPendingData_When_CloseAsyncCalled_Then_DoesNotTakeSyncFastPath()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var stateObj = new ProbeDrainStateObject(parser)
        {
            HasPendingData = false,
            HasReceivedAttention = false,
            _attentionSent = true,
        };
        var reader = new ProbeSqlDataReader();
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);

        // Act
        Task closeTask = reader.CloseAsync();
        bool completedSynchronously = closeTask.IsCompleted;
        stateObj.HasReceivedAttention = true;
        stateObj._networkPacketTaskSource?.TrySetResult(null!);
        try
        {
            await closeTask;
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(completedSynchronously);
        Assert.IsTrue(stateObj.ReadAsyncCalled);
        Assert.IsTrue(reader.IsClosed);
    }

    /// <summary>驗證當 Attention 已被確認（HasReceivedAttention 為 true）且無待處理資料時，DisposeAsync 直接走同步快速路徑完成。</summary>
    [TestMethod]
    public void Given_AcknowledgedAttentionWithoutPendingData_When_DisposeAsyncCalled_Then_CompletesSynchronously()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var stateObj = new ProbeDrainStateObject(parser)
        {
            HasPendingData = false,
            HasReceivedAttention = true,
            _attentionSent = true,
        };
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
        Assert.IsFalse(stateObj.ReadAsyncCalled);
        Assert.AreEqual(1, reader.CloseCallCount);
    }

    #endregion

    #region 缺陷 #9：HasErrorOrWarning 為 true 時排空仍推進快照與維持非同步模式

    /// <summary>驗證當 stateObj 含有警告（HasErrorOrWarning = true）且未逾時時，AdvanceDrainSnapshot 仍推進快照並維持 _syncOverAsync = false。</summary>
    [TestMethod]
    public void Given_StateObjectWithWarningAndNotTimedOut_When_AdvanceDrainSnapshotCalled_Then_AdvancesSnapshotAndClearsSyncOverAsync()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] packet = CreateTdsPacket(0x04, 0x01, 1, new byte[] { 0xFD, 0x00, 0x00, 0x00 });
        stateObj.SetBuffer(packet, 0, packet.Length);
        stateObj.SetSnapshot();
        stateObj.AddWarning(new SqlError(50000, 0, 10, "srv", "warn", "proc", 1));
        stateObj._syncOverAsync = true;
        var reader = new ProbeSqlDataReader();
        var snapshot = new SqlDataReader.Snapshot();
        reader._sharedState._nextColumnHeaderToRead = 3;
        s_snapshotField.SetValue(reader, snapshot);

        // Act
        try
        {
            _ = s_advanceDrainSnapshotMethod.Invoke(reader, new object[] { stateObj });
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(stateObj.HasErrorOrWarning);
        Assert.AreEqual(3, snapshot._nextColumnHeaderToRead);
        Assert.IsFalse(stateObj._syncOverAsync);
    }

    /// <summary>驗證當 stateObj 已逾時（IsTimeoutStateExpired = true）時，AdvanceDrainSnapshot 會提前返回而不更新快照或 _syncOverAsync。</summary>
    [TestMethod]
    public void Given_TimedOutStateObject_When_AdvanceDrainSnapshotCalled_Then_DoesNotAdvanceSnapshot()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] packet = CreateTdsPacket(0x04, 0x01, 1, new byte[] { 0xFD, 0x00, 0x00, 0x00 });
        stateObj.SetBuffer(packet, 0, packet.Length);
        stateObj.SetSnapshot();
        s_timeoutStateField.SetValue(stateObj, TimeoutStateExpiredSync);
        stateObj._syncOverAsync = true;
        var reader = new ProbeSqlDataReader();
        var snapshot = new SqlDataReader.Snapshot { _nextColumnHeaderToRead = 1 };
        reader._sharedState._nextColumnHeaderToRead = 7;
        s_snapshotField.SetValue(reader, snapshot);

        // Act
        try
        {
            _ = s_advanceDrainSnapshotMethod.Invoke(reader, new object[] { stateObj });
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(stateObj.IsTimeoutStateExpired);
        Assert.AreEqual(1, snapshot._nextColumnHeaderToRead);
        Assert.IsTrue(stateObj._syncOverAsync);
    }

    /// <summary>驗證續行 TryDrainStepLocked 時若 HasErrorOrWarning 為 true 但未逾時，仍將 _syncOverAsync 設為 false 並走 ReadAsync。</summary>
    [TestMethod]
    public void Given_ContinuationWithWarningAndNotTimedOut_When_TryDrainStepLockedCalled_Then_SetsSyncOverAsyncFalseAndReadsAsync()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.OpenLoggedIn);
        var stateObj = new ProbeDrainStateObject(parser)
        {
            HasPendingData = true,
            _syncOverAsync = true,
        };
        stateObj.SetTimeoutSeconds(30);
        stateObj.SetSnapshot();
        stateObj.AddWarning(new SqlError(50000, 0, 10, "srv", "warn", "proc", 1));
        var reader = new ProbeSqlDataReader();
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_snapshotField.SetValue(reader, new SqlDataReader.Snapshot());
        object?[] args = new object?[] { stateObj, true, null };

        // Act
        bool completed;
        try
        {
            completed = (bool)s_tryDrainStepLockedMethod.Invoke(reader, args)!;
        }
        finally
        {
            stateObj.SetTimeoutStateStopped();
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(completed);
        Assert.IsTrue(stateObj.ReadAsyncCalled);
        Assert.IsFalse(stateObj.CapturedSyncOverAsyncInReadAsync);
    }

    #endregion

    #region 缺陷 #10：Snapshot 原子分離與斷線 CloseReaderFromConnection 加鎖同步

    /// <summary>驗證斷線路徑 CloseReaderFromConnection 會立即以非阻塞方式讓 pending Task 失敗，但將 Snapshot 清理與 RemoveOwner 延遲至取得 stateObj.SyncLock 後執行。</summary>
    [TestMethod]
    public void Given_BrokenParserAndLockedStateObject_When_CloseReaderFromConnectionCalled_Then_FaultsPendingTaskImmediatelyAndSynchronizesCleanup()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        s_parserStateField.SetValue(parser, TdsParserState.Broken);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        var networkTcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        stateObj._networkPacketTaskSource = networkTcs;
        stateObj._syncOverAsync = false;
        var reader = new ProbeSqlDataReader();
        stateObj.Owner = reader;
        s_parserField.SetValue(reader, parser);
        s_stateObjField.SetValue(reader, stateObj);
        s_snapshotField.SetValue(reader, new SqlDataReader.Snapshot());

        // Act
        bool waitSignaled;
        bool faultedWhileLocked;
        bool snapshotStillPresentWhileLocked;
        bool ownerStillPresentWhileLocked;
        Task closeTask;
        lock (stateObj.SyncLock)
        {
            closeTask = Task.Run(() => reader.CloseReaderFromConnection());
            waitSignaled = SpinWait.SpinUntil(() => networkTcs.Task.IsFaulted, TimeSpan.FromSeconds(2));
            faultedWhileLocked = networkTcs.Task.IsFaulted;
            snapshotStillPresentWhileLocked = s_snapshotField.GetValue(reader) != null;
            ownerStillPresentWhileLocked = stateObj.HasOwner;
        }
        bool closeCompleted;
        try
        {
            closeCompleted = closeTask.Wait(TimeSpan.FromSeconds(2));
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(waitSignaled);
        Assert.IsTrue(faultedWhileLocked);
        Assert.IsTrue(snapshotStillPresentWhileLocked);
        Assert.IsTrue(ownerStillPresentWhileLocked);
        Assert.IsTrue(closeCompleted);
        Assert.IsNull(s_snapshotField.GetValue(reader));
        Assert.IsTrue(stateObj._syncOverAsync);
        Assert.IsFalse(stateObj.HasOwner);
    }

    /// <summary>驗證併發呼叫 CleanupAfterAsyncInvocationInternal 時可原子清除 _snapshot 而不擲出例外。</summary>
    [TestMethod]
    public void Given_ReaderWithActiveSnapshot_When_CleanupAfterAsyncInvocationInternalCalledConcurrently_Then_ClearsSnapshotAtomically()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        stateObj.SetSnapshot();
        var reader = new ProbeSqlDataReader();
        s_snapshotField.SetValue(reader, new SqlDataReader.Snapshot());
        using var start = new ManualResetEventSlim(false);

        // Act
        Task t1 = Task.Run(() =>
        {
            start.Wait();
            _ = s_cleanupAfterAsyncMethod.Invoke(reader, new object[] { stateObj, false });
        });
        Task t2 = Task.Run(() =>
        {
            start.Wait();
            _ = s_cleanupAfterAsyncMethod.Invoke(reader, new object[] { stateObj, false });
        });
        start.Set();
        bool allFinished;
        try
        {
            allFinished = Task.WaitAll(new[] { t1, t2 }, TimeSpan.FromSeconds(5));
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(allFinished);
        Assert.IsNull(s_snapshotField.GetValue(reader));
    }

    #endregion

    #region 缺陷 #16：SqlBuffer.GetSqlVector 預先驗證標頭與長度避免巨量配置

    /// <summary>驗證當切片模式 SQLVECTOR 標頭宣告 65535 個元素但實際長度遭截斷時，GetSqlVector 會先擲出 ArgumentException 而不會配置 262 KB 陣列。</summary>
    [TestMethod]
    public void Given_TruncatedSlicedVectorHeaderDeclaringMaxElements_When_GetSqlVectorCalled_Then_ThrowsBeforeLargeArrayAllocation()
    {
        // Arrange
        byte[] truncatedPayload = new byte[12];
        truncatedPayload[0] = 0xA9;
        truncatedPayload[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(truncatedPayload.AsSpan(2, 2), ushort.MaxValue);
        truncatedPayload[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET] = (byte)MetaType.SqlVectorElementType.Float32;
        var sqlBuffer = new SqlBuffer();
        sqlBuffer.SetToVectorSlice(truncatedPayload, truncatedPayload.Length, ushort.MaxValue, (byte)MetaType.SqlVectorElementType.Float32);

        // Act
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        ArgumentException? thrown = null;
        try
        {
            _ = sqlBuffer.GetSqlVector<float>();
        }
        catch (ArgumentException ex)
        {
            thrown = ex;
        }
        long allocatedDelta = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        // Assert
        Assert.IsNotNull(thrown);
        Assert.IsTrue(allocatedDelta < 16_384, $"Expected small allocation before header rejection, got {allocatedDelta} bytes.");
    }

    /// <summary>驗證當切片模式 SQLVECTOR 標頭元素型別無法轉換為目標型別（例如 Float32 讀為 Half）時，GetSqlVector 立即擲出 NotSupportedException。</summary>
    [TestMethod]
    public void Given_Float32SlicedVectorHeader_When_GetSqlVectorAsHalfCalled_Then_ThrowsVectorTypeNotSupported()
    {
        // Arrange
        byte[] payload = new byte[12];
        payload[0] = 0xA9;
        payload[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), 1);
        payload[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET] = (byte)MetaType.SqlVectorElementType.Float32;
        var sqlBuffer = new SqlBuffer();
        sqlBuffer.SetToVectorSlice(payload, payload.Length, 1, (byte)MetaType.SqlVectorElementType.Float32);

        // Act
        Action act = () => _ = sqlBuffer.GetSqlVector<Half>();

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證有效的切片模式 Float32 SQLVECTOR 可正常由 GetSqlVector&lt;float&gt;() 讀取並還原精確數值。</summary>
    [TestMethod]
    public void Given_ValidFloat32SlicedVectorPayload_When_GetSqlVectorCalled_Then_ReturnsExactVectorValues()
    {
        // Arrange
        byte[] payload = new byte[TdsEnums.VECTOR_HEADER_SIZE + (2 * sizeof(float))];
        payload[0] = 0xA9;
        payload[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), 2);
        payload[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET] = (byte)MetaType.SqlVectorElementType.Float32;
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(TdsEnums.VECTOR_HEADER_SIZE, 4), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(TdsEnums.VECTOR_HEADER_SIZE + 4, 4), -2.25f);
        var sqlBuffer = new SqlBuffer();
        sqlBuffer.SetToVectorSlice(payload, payload.Length, 2, (byte)MetaType.SqlVectorElementType.Float32);

        // Act
        SqlVector<float> vector = sqlBuffer.GetSqlVector<float>();

        // Assert
        Assert.IsFalse(vector.IsNull);
        Assert.AreEqual(2, vector.Length);
        Assert.AreEqual(1.5f, vector.Memory.Span[0]);
        Assert.AreEqual(-2.25f, vector.Memory.Span[1]);
    }

    #endregion
}
