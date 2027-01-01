// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 Domain 1（ManagedSni / ConnectionPool / Connection / Reliability / SqlConnection）
/// Cycle 2 稽核項目（#1–#10、#12）之非連線回歸與零配置測試。
/// </summary>
[TestClass]
public sealed class SniMultiplexerReliabilityAndPoolOfflineTests
{
    private static readonly MethodInfo s_notifyReceiveErrorUnlockedMethod =
        typeof(SniMarsConnection).GetMethod("NotifyReceiveErrorUnlocked", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsHandleConnectionErrorField =
        typeof(SniMarsHandle).GetField("_connectionError", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsHandleDisposedField =
        typeof(SniMarsHandle).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsHandleRecvQueueField =
        typeof(SniMarsHandle).GetField("_receivedPacketQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_sqlConnInnerField =
        typeof(SqlConnection).GetField("_innerConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>
    /// 測試當 NotifyReceiveErrorUnlocked 收到 null 封包時，不應拋出 NullReferenceException，
    /// 並應通知所有快照中的 MARS Session 且保留傳輸錯誤。
    /// </summary>
    [TestMethod]
    public void Given_NullPacket_When_NotifyReceiveErrorUnlocked_Then_NotifiesAllSessionsWithoutNre()
    {
        // Arrange
        var lower = new FakeSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var session1 = new SniMarsHandle(marsConn, 1, callbackObject: null, async: true);
        var session2 = new SniMarsHandle(marsConn, 2, callbackObject: null, async: true);
        var expectedError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTerminatedError, "transport dropped");
        SniLoadHandle.LastError = expectedError;

        // Act
        s_notifyReceiveErrorUnlockedMethod.Invoke(marsConn, new object?[] { null, new[] { session1, session2 } });

        // Assert
        Assert.AreSame(expectedError, s_marsHandleConnectionErrorField.GetValue(session1));
        Assert.AreSame(expectedError, s_marsHandleConnectionErrorField.GetValue(session2));
        Assert.AreEqual(0, lower.ReturnCount);
    }

    /// <summary>
    /// 測試當 NotifyReceiveErrorUnlocked 收到具有完成回呼之封包時，會通知 Session 並恰好歸還封包一次。
    /// </summary>
    [TestMethod]
    public void Given_PacketWithCallback_When_NotifyReceiveErrorUnlocked_Then_NotifiesSessionAndReturnsPacketOnce()
    {
        // Arrange
        var lower = new FakeSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var session = new SniMarsHandle(marsConn, 1, callbackObject: null, async: true);
        SniPacket packet = marsConn.RentPacket(headerSize: 0, dataSize: 16);
        packet.SetAsyncIOCompletionCallback(static (_, _) => { });
        var expectedError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTerminatedError, "dropped");
        SniLoadHandle.LastError = expectedError;

        // Act
        s_notifyReceiveErrorUnlockedMethod.Invoke(marsConn, new object?[] { packet, new[] { session } });

        // Assert
        Assert.AreSame(expectedError, s_marsHandleConnectionErrorField.GetValue(session));
        Assert.AreEqual(1, lower.ReturnCount);
    }

    /// <summary>
    /// 測試當 NotifyReceiveErrorUnlocked 收到無完成回呼之封包時，不應通知 Session 但仍須歸還封包。
    /// </summary>
    [TestMethod]
    public void Given_PacketWithoutCallback_When_NotifyReceiveErrorUnlocked_Then_SkipsNotifyAndReturnsPacket()
    {
        // Arrange
        var lower = new FakeSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var session = new SniMarsHandle(marsConn, 1, callbackObject: null, async: true);
        SniPacket packet = marsConn.RentPacket(headerSize: 0, dataSize: 16);
        SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTerminatedError, "dropped");

        // Act
        s_notifyReceiveErrorUnlockedMethod.Invoke(marsConn, new object?[] { packet, new[] { session } });

        // Assert
        Assert.IsNull(s_marsHandleConnectionErrorField.GetValue(session));
        Assert.AreEqual(1, lower.ReturnCount);
    }

    /// <summary>
    /// 測試當 Named Pipes 連線因 MultiSubnetFailover 失敗且啟用整合式驗證時，
    /// CreateConnectionHandle 不應執行 SPN 查詢而覆蓋原始錯誤碼。
    /// </summary>
    [TestMethod]
    public void Given_FailedNpConnectWithIntegratedSecurity_When_CreateConnectionHandle_Then_PreservesOriginalSniError()
    {
        // Arrange
        SniLoadHandle.LastError = SniError.Success;
        var timeout = TimeoutTimer.StartNew(TimeSpan.FromSeconds(5));
        SQLDNSInfo pendingDns = null!;

        // Act
        SniHandle handle = SniProxy.CreateConnectionHandle(
            fullServerName: @"np:\\.\pipe\sql\query",
            timeout: timeout,
            instanceName: out _,
            resolvedSpn: out ResolvedServerSpn resolvedSpn,
            serverSPN: null,
            flushCache: false,
            async: false,
            parallel: true,
            isIntegratedSecurity: true,
            ipPreference: SqlConnectionIPAddressPreference.UsePlatformDefault,
            cachedFQDN: null,
            pendingDNSInfo: ref pendingDns,
            tlsFirst: false,
            hostNameInCertificate: null,
            serverCertificateFilename: null);

        // Assert
        Assert.IsNull(handle);
        Assert.AreEqual((uint)SniCommon.MultiSubnetFailoverWithNonTcpProtocol, SniLoadHandle.LastError.sniError);
        Assert.IsNull(resolvedSpn.Primary);
    }

    /// <summary>
    /// 測試當 LocalDB 無法取得格式化錯誤訊息時，回退訊息應包含原始 hrCode 而非內部 formatMessage 的 hResult。
    /// </summary>
    [TestMethod]
    public void Given_SyntheticNegativeHrCode_When_GetLocalDBMessage_Then_ContainsOriginalHrCodeHex()
    {
        if (!OsConstants.IsWindows)
        {
            Assert.Inconclusive("LocalDB 僅支援 Windows。");
            return;
        }

        // Arrange
        int hrCode = unchecked((int)0x89C50199);

        // Act
        string message = LocalDB.GetLocalDbMessage(hrCode);

        // Assert
        StringAssert.Contains(message, "89C50199");
    }

    /// <summary>
    /// 測試當 SniPacket 保留 Header 空間時，TryReadFromStreamAsync 應從 _headerLength 偏移寫入而不覆蓋 Header 位元組。
    /// </summary>
    [TestMethod]
    public void Given_PacketWithReservedHeader_When_TryReadFromStreamAsync_Then_PreservesHeaderAndWritesPayloadAtOffset()
    {
        // Arrange
        var owner = new FakeSniHandle();
        SniPacket packet = owner.RentPacket(headerSize: 8, dataSize: 16);
        byte[] raw = packet.RawBuffer;
        for (int i = 0; i < 8; i++)
        {
            raw[i] = (byte)(0xA0 + i);
        }
        using var stream = new MemoryStream(new byte[] { 10, 20, 30, 40, 50 });

        // Act
        bool completedSync = packet.TryReadFromStreamAsync(stream, SniProviders.TCP_PROV, allowSyncCompletion: true, out uint status);

        // Assert
        Assert.IsTrue(completedSync);
        Assert.AreEqual(TdsEnums.SNI_SUCCESS, status);
        Assert.AreEqual(5, packet.Length);
        Assert.AreEqual(0xA0, raw[0]);
        Assert.AreEqual(0xA7, raw[7]);
        Assert.AreEqual(10, raw[8]);
        Assert.AreEqual(50, raw[12]);
    }

    /// <summary>
    /// 測試當 SocketDirectTransport.ReceiveDirect 收到無效 maxRead（0 或負值或超界）時，
    /// 應回傳 SNI_ERROR 而非拋出 ArgumentOutOfRangeException。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(65)]
    public void Given_InvalidMaxRead_When_SocketDirectReceiveDirect_Then_ReturnsSniError(int maxRead)
    {
        // Arrange
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var transport = new SocketDirectTransport(socket);
        Span<byte> dest = stackalloc byte[16];

        // Act
        uint status = transport.ReceiveDirect(dest, maxRead, timeoutInMilliseconds: 1000, out int bytesRead);

        // Assert
        Assert.AreEqual(TdsEnums.SNI_ERROR, status);
        Assert.AreEqual(0, bytesRead);
        Assert.AreEqual((uint)SniCommon.InvalidParameterError, SniLoadHandle.LastError.sniError);
    }

    /// <summary>
    /// 測試當 SniMarsHandle 已處置時，HandleReceiveComplete 應立即歸還封包而不洩漏。
    /// </summary>
    [TestMethod]
    public void Given_DisposedMarsHandle_When_HandleReceiveComplete_Then_ReturnsPacketImmediately()
    {
        // Arrange
        var lower = new FakeSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var session = new SniMarsHandle(marsConn, 1, callbackObject: null, async: true);
        s_marsHandleDisposedField.SetValue(session, 1);
        SniPacket packet = marsConn.RentPacket(headerSize: 0, dataSize: 16);

        // Act
        session.HandleReceiveComplete(packet, highwater: 4);

        // Assert
        Assert.AreEqual(1, lower.ReturnCount);
    }

    /// <summary>
    /// 測試當 SniMarsHandle 處於作用中且無待處理非同步接收時，HandleReceiveComplete 應將封包排入佇列並於 Dispose 時歸還。
    /// </summary>
    [TestMethod]
    public void Given_ActiveMarsHandleWithoutAsyncWaiter_When_HandleReceiveComplete_Then_EnqueuesPacketAndDisposeReturnsIt()
    {
        // Arrange
        var lower = new FakeSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var session = new SniMarsHandle(marsConn, 1, callbackObject: null, async: true);
        SniPacket packet = marsConn.RentPacket(headerSize: 0, dataSize: 16);

        // Act
        session.HandleReceiveComplete(packet, highwater: 4);
        var queue = (System.Collections.Generic.Queue<SniPacket>)s_marsHandleRecvQueueField.GetValue(session)!;
        int queuedCount = queue.Count;
        session.Dispose();

        // Assert
        Assert.AreEqual(1, queuedCount);
        Assert.AreEqual(2, lower.ReturnCount); // 1 for queued packet + 1 for SMUX_FIN control packet
    }

    /// <summary>
    /// 測試當 DbConnectionPoolGroup 尚未修剪時，IsDisabled 應為 false；
    /// 連續兩次 Prune 後轉為 Disabled，IsDisabled 應立即反映為 true。
    /// </summary>
    [TestMethod]
    public void Given_EmptyPoolGroup_When_PrunedTwice_Then_IsDisabledTransitionsToTrue()
    {
        // Arrange
        var options = new SqlConnectionOptions("Server=localhost;Database=master;Pooling=true");
        var key = new ConnectionPoolKey("Server=localhost;Database=master;Pooling=true", null, null, null, null);
        var group = new DbConnectionPoolGroup(options, key, null);
        bool initialDisabled = group.IsDisabled;

        // Act
        bool firstPrune = group.Prune();
        bool secondPrune = group.Prune();

        // Assert
        Assert.IsFalse(initialDisabled);
        Assert.IsFalse(firstPrune);
        Assert.IsTrue(secondPrune);
        Assert.IsTrue(group.IsDisabled);
    }

    /// <summary>
    /// 測試當 RegisterForConnectionCloseNotification 收到已完成 Task 且 AsyncState 不等於連線時，
    /// 應直接回傳同一 Task 執行個體並達成 0L 位元組配置。
    /// </summary>
    [TestMethod]
    public void Given_CompletedOuterTaskWithDifferentAsyncState_When_RegisterForConnectionCloseNotification_Then_ReturnsSameTaskWithZeroAlloc()
    {
        // Arrange
        var conn = new SqlConnection();
        var tracker = new TrackingConnectionInternal();
        s_sqlConnInnerField.SetValue(conn, tracker);
        Task<int> completed = Task.FromResult(42);
        object token = new();

        // Warm-up
        _ = conn.RegisterForConnectionCloseNotification(completed, token, 1);
        tracker.RemovedCount = 0;

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        Task<int> returned = conn.RegisterForConnectionCloseNotification(completed, token, 1);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreSame(completed, returned);
        Assert.AreEqual(1, tracker.RemovedCount);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試當 RegisterForConnectionCloseNotification 收到未完成且會失敗之 Task 時，
    /// 應於 Task 失敗前移除弱參考並原樣傳遞例外。
    /// </summary>
    [TestMethod]
    public async Task Given_IncompleteFaultingTask_When_RegisterForConnectionCloseNotification_Then_RemovesWeakRefAndPropagatesException()
    {
        // Arrange
        var conn = new SqlConnection();
        var tracker = new TrackingConnectionInternal();
        s_sqlConnInnerField.SetValue(conn, tracker);
        var tcs = new TaskCompletionSource<int>();
        object token = new();
        Task<int> wrapped = conn.RegisterForConnectionCloseNotification(tcs.Task, token, 1);

        // Act
        tcs.SetException(new InvalidOperationException("boom"));
        Func<Task> act = async () => await wrapped;

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(1, tracker.RemovedCount);
        Assert.AreSame(token, tracker.LastRemoved);
    }

    /// <summary>
    /// 測試當 RegisterForConnectionCloseNotification 收到未完成且會成功之 Task（AsyncState 不等於連線）時，
    /// 應於完成時移除弱參考並回傳原始結果。
    /// </summary>
    [TestMethod]
    public async Task Given_IncompleteSucceedingTask_When_RegisterForConnectionCloseNotification_Then_RemovesWeakRefAndReturnsResult()
    {
        // Arrange
        var conn = new SqlConnection();
        var tracker = new TrackingConnectionInternal();
        s_sqlConnInnerField.SetValue(conn, tracker);
        var tcs = new TaskCompletionSource<int>();
        object token = new();
        Task<int> wrapped = conn.RegisterForConnectionCloseNotification(tcs.Task, token, 1);

        // Act
        tcs.SetResult(99);
        int result = await wrapped;

        // Assert
        Assert.AreEqual(99, result);
        Assert.AreEqual(1, tracker.RemovedCount);
        Assert.AreSame(token, tracker.LastRemoved);
    }

    /// <summary>
    /// 測試當 SqlRetryLogicProvider.ExecuteAsync 遭遇可重試例外並耗盡次數時，
    /// 應惰性建立例外清單並拋出包含所有例外之 AggregateException。
    /// </summary>
    [TestMethod]
    public async Task Given_TransientFailuresExhaustingRetries_When_SqlRetryLogicProviderExecuteAsync_Then_ThrowsAggregateException()
    {
        // Arrange
        var logic = new SqlRetryLogic(
            numberOfTries: 2,
            enumerator: new SqlFixedIntervalEnumerator(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5), TimeSpan.Zero),
            transientPredicate: static ex => ex is InvalidOperationException);
        var provider = new SqlRetryLogicProvider(logic);
        int attempts = 0;

        // Act
        Func<Task> act = () => provider.ExecuteAsync(sender: null, () =>
        {
            attempts++;
            return Task.FromException(new InvalidOperationException($"async-fail-{attempts}"));
        });

        // Assert
        AggregateException agg = await Assert.ThrowsExceptionAsync<AggregateException>(act);
        Assert.AreEqual(2, attempts);
        Assert.AreEqual(2, agg.InnerExceptions.Count);
    }

    /// <summary>
    /// 測試當 SqlRetryLogicProvider.Execute 首次即成功時，暖機後應為 0L 配置（不再預先配置 List&lt;Exception&gt;）。
    /// </summary>
    [TestMethod]
    public void Given_HealthyOperation_When_SqlRetryLogicProviderExecute_Then_AllocatesZeroBytesAfterWarmup()
    {
        // Arrange
        var provider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlRetryLogicOption
        {
            NumberOfTries = 3,
            DeltaTime = TimeSpan.FromMilliseconds(1),
            MaxTimeInterval = TimeSpan.FromMilliseconds(10),
            TransientErrors = new[] { 1 }
        });
        static int Work() => 7;

        // Warm-up
        _ = provider.Execute(sender: null, Work);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        int result = provider.Execute(sender: null, Work);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(7, result);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試當 SqlRetryLogicProvider.Execute 遭遇可重試例外並耗盡次數時，
    /// 應惰性建立例外清單並拋出包含所有例外之 AggregateException。
    /// </summary>
    [TestMethod]
    public void Given_TransientFailuresExhaustingRetries_When_SqlRetryLogicProviderExecute_Then_ThrowsAggregateExceptionWithAllFailures()
    {
        // Arrange
        var logic = new SqlRetryLogic(
            numberOfTries: 3,
            enumerator: new SqlFixedIntervalEnumerator(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5), TimeSpan.Zero),
            transientPredicate: static ex => ex is InvalidOperationException);
        var provider = new SqlRetryLogicProvider(logic);
        int attempts = 0;

        // Act
        Action act = () => provider.Execute<int>(sender: null, () =>
        {
            attempts++;
            throw new InvalidOperationException($"fail-{attempts}");
        });

        // Assert
        AggregateException agg = Assert.ThrowsException<AggregateException>(act);
        Assert.AreEqual(3, attempts);
        Assert.AreEqual(3, agg.InnerExceptions.Count);
    }

    /// <summary>
    /// 測試 SqlConnectionInternal.ProviderApiViolationException 已標記為 sealed（CA1852）。
    /// </summary>
    [TestMethod]
    public void Given_ProviderApiViolationExceptionType_When_InspectingModifiers_Then_IsSealed()
    {
        // Arrange
        Type? nestedType = typeof(SqlConnectionInternal).GetNestedType("ProviderApiViolationException", BindingFlags.NonPublic);

        // Act
        bool isSealed = nestedType?.IsSealed ?? false;

        // Assert
        Assert.IsNotNull(nestedType);
        Assert.IsTrue(isSealed);
    }

    private sealed class FakeSniHandle : SniHandle
    {
        private readonly Guid _id = Guid.NewGuid();
        public int ReturnCount { get; private set; }
        public override Guid ConnectionId => _id;
        public override uint Status => TdsEnums.SNI_SUCCESS;
        public override SslProtocols ProtocolVersion => SslProtocols.None;
        public override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        public override void DisableSsl() { }
        public override void Dispose() { }
        public override uint EnableSsl(uint options, EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken) => TdsEnums.SNI_SUCCESS;
        public override uint Receive(out SniPacket packet, int timeoutInMilliseconds) { packet = null!; return TdsEnums.SNI_ERROR; }
        public override uint ReceiveAsync(ref SniPacket packet) => TdsEnums.SNI_SUCCESS_IO_PENDING;
        private int _nextPacketId = 1;
        public override SniPacket RentPacket(int headerSize, int dataSize)
        {
            var packet = new SniPacket(this, _nextPacketId++);
            packet.Allocate(headerSize, dataSize);
            return packet;
        }
        public override void ReturnPacket(SniPacket packet) => ReturnCount++;
        public override uint Send(SniPacket packet) => TdsEnums.SNI_SUCCESS;
        public override uint SendAsync(SniPacket packet) => TdsEnums.SNI_SUCCESS;
        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback) { }
        public override void SetBufferSize(int bufferSize) { }
#if DEBUG
        public override void KillConnection() { }
#endif
    }

    private sealed class TrackingConnectionInternal : DbConnectionInternal
    {
        public int RemovedCount { get; set; }
        public object? LastRemoved { get; private set; }
        public TrackingConnectionInternal() : base(System.Data.ConnectionState.Open, hidePassword: true, allowSetConnectionString: false) { }
        public override string ServerVersion => "16.0";
        public override ConnectionCapabilities Capabilities => null!;
        protected override void Activate(System.Transactions.Transaction transaction, TimeoutTimer timeout) { }
        public override System.Data.Common.DbTransaction BeginTransaction(System.Data.IsolationLevel il) => throw new NotSupportedException();
        public override void ChangeDatabase(string database) => throw new NotSupportedException();
        protected override DbReferenceCollection CreateReferenceCollection() => throw new NotSupportedException();
        protected override void Deactivate() { }
        public override void EnlistTransaction(System.Transactions.Transaction transaction) { }
        protected internal override System.Data.DataTable GetSchema(SqlConnectionFactory factory, DbConnectionPoolGroup poolGroup, System.Data.Common.DbConnection outerConnection, string collectionName, string[] restrictions) => throw new NotSupportedException();
        protected internal override Task<System.Data.DataTable> GetSchemaAsync(SqlConnectionFactory factory, DbConnectionPoolGroup poolGroup, System.Data.Common.DbConnection outerConnection, string collectionName, string[] restrictions, CancellationToken cancellationToken) => throw new NotSupportedException();
        internal override void RemoveWeakReference(object value) { RemovedCount++; LastRemoved = value; }
        internal override void ResetConnection() { }
        internal override bool TryOpenConnection(System.Data.Common.DbConnection outerConnection, SqlConnectionFactory connectionFactory, TaskCompletionSource<DbConnectionInternal> retry, TimeoutTimer timeout) => false;
        internal override bool TryReplaceConnection(System.Data.Common.DbConnection outerConnection, SqlConnectionFactory connectionFactory, TaskCompletionSource<DbConnectionInternal> retry, TimeoutTimer timeout) => false;
    }
}
