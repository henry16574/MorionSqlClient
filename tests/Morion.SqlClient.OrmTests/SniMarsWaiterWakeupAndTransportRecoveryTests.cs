// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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
/// 驗證第四輪審查修復之 ManagedSNI / MARS / Transport / ConnectionPool 七項回歸測試。
/// </summary>
[TestClass]
public sealed class SniMarsWaiterWakeupAndTransportRecoveryTests
{
    private static readonly FieldInfo s_writeIdleEventField =
        typeof(SocketDirectTransport).GetField("_writeIdleEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_kernelPoolWaitersField =
        typeof(WaitHandleDbConnectionPool).GetField("_kernelPoolWaiters", BindingFlags.Instance | BindingFlags.NonPublic)!;

    #region 測試輔助型別

    private sealed class DirectProbeCallback : ISniDirectCallback
    {
        public TaskCompletionSource<(int BytesRead, uint Error)> ReadDone { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<uint> WriteDone { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnDirectReadComplete(byte[] buffer, int bytesRead, uint error) =>
            ReadDone.TrySetResult((bytesRead, error));

        public void OnDirectWriteComplete(byte[] buffer, uint error) =>
            WriteDone.TrySetResult(error);
    }

    private sealed class FakeLowerSniHandle : SniHandle
    {
        private readonly Lock _lock = new();
        private readonly Guid _connectionId = Guid.NewGuid();
        private int _nextPacketId;
        private int _returnedCount;

        public List<SniSmuxFlags> SentSmuxFlags { get; } = new();

        public Action<SniSmuxFlags>? OnSendSmuxFrame { get; set; }

        public int ReturnedPacketCount => Volatile.Read(ref _returnedCount);

        public override Guid ConnectionId => _connectionId;

        public override uint Status => TdsEnums.SNI_SUCCESS;

        public override void Dispose() { }

        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback) { }

        public override void SetBufferSize(int bufferSize) { }

        public override uint Send(SniPacket packet)
        {
            RecordSmuxFrame(packet);
            return TdsEnums.SNI_SUCCESS;
        }

        public override uint SendAsync(SniPacket packet)
        {
            RecordSmuxFrame(packet);
            return TdsEnums.SNI_SUCCESS;
        }

        public override uint Receive(out SniPacket packet, int timeoutInMilliseconds)
        {
            packet = null!;
            return TdsEnums.SNI_ERROR;
        }

        public override uint ReceiveAsync(ref SniPacket packet) => TdsEnums.SNI_SUCCESS_IO_PENDING;

        public override uint EnableSsl(uint options, EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken) =>
            TdsEnums.SNI_SUCCESS;

        public override void DisableSsl() { }

        public override uint CheckConnection() => TdsEnums.SNI_SUCCESS;

        public override SniPacket RentPacket(int headerSize, int dataSize)
        {
            var packet = new SniPacket(this, Interlocked.Increment(ref _nextPacketId));
            packet.Allocate(headerSize, dataSize);
            return packet;
        }

        public override void ReturnPacket(SniPacket packet)
        {
            Interlocked.Increment(ref _returnedCount);
            packet.Release();
        }

#if DEBUG
        public override void KillConnection() { }
#endif

        private void RecordSmuxFrame(SniPacket packet)
        {
            SniSmuxFlags flags = (SniSmuxFlags)packet.RawBuffer[1];
            lock (_lock)
            {
                SentSmuxFlags.Add(flags);
            }
            OnSendSmuxFrame?.Invoke(flags);
        }
    }

    private sealed class ProbeMarsStateObject : TdsParserStateObject
    {
        private readonly Lock _captureLock = new();

        public ProbeMarsStateObject(TdsParser parser) : base(parser)
        {
            SniContext = SniContext.Snix_Read;
            _networkPacketTaskSource = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            IncrementPendingCallbacks();
        }

        public SniError? ClobberErrorOnCallback { get; set; }

        public List<SniError?> ReadCapturedErrors { get; } = new();

        public List<SniError?> WriteCapturedErrors { get; } = new();

        public void ArmQueuedWrites(int count) => Interlocked.Add(ref _asyncWriteCount, count);

        internal override uint Status => TdsEnums.SNI_SUCCESS;
        internal override Guid? SessionId => Guid.Empty;
        internal override SessionHandle SessionHandle => default;
        protected override PacketHandle EmptyReadPacket => default;
        protected override void CreateSessionHandle(TdsParserStateObject physicalConnection, bool async) { }
        internal override void AssignPendingDNSInfo(string userProtocol, string DNSCacheKey, ref SQLDNSInfo pendingDNSInfo) { }

        internal override void CreatePhysicalSNIHandle(
            string serverName,
            TimeoutTimer timeout,
            out byte[] instanceName,
            out ResolvedServerSpn resolvedSpn,
            bool flushCache,
            bool async,
            bool fParallel,
            TransparentNetworkResolutionState transparentNetworkResolutionState,
            int totalTimeout,
            SqlConnectionIPAddressPreference iPAddressPreference,
            string cachedFQDN,
            ref SQLDNSInfo pendingDNSInfo,
            string serverSPN,
            bool isIntegratedSecurity,
            bool tlsFirst,
            string hostNameInCertificate,
            string serverCertificateFilename)
        {
            instanceName = Array.Empty<byte>();
            resolvedSpn = default;
        }

        internal override uint EnableSsl(ref uint info, bool tlsFirst, string serverCertificateFilename, EncryptionInfoAccumulator encryptionInfo) => TdsEnums.SNI_SUCCESS;
        internal override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle GetResetWritePacket(int dataSize) => default;
        internal override PacketHandle CreateAndSetAttentionPacket() => default;
        protected override uint SniPacketGetData(PacketHandle packet, byte[] _inBuff, ref uint dataSize) { dataSize = 0; return TdsEnums.SNI_SUCCESS; }
        internal override void SetPacketData(PacketHandle packet, byte[] buffer, int bytesUsed) { }
        protected override bool CheckPacket(PacketHandle packet, TaskCompletionSource<object> source) => true;
        internal override void Dispose() { }

        protected override void FreeGcHandle(int remaining, bool release)
        {
            SniError? seen = SniLoadHandle.LastError;
            lock (_captureLock)
            {
                ReadCapturedErrors.Add(seen);
            }
            if (ClobberErrorOnCallback is not null)
            {
                SniLoadHandle.LastError = ClobberErrorOnCallback;
            }
            _networkPacketTaskSource = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal override bool IsFailedHandle() => false;
        internal override bool IsPacketEmpty(PacketHandle readPacket) => true;
        internal override void ReleasePacket(PacketHandle syncReadPacket) { }
        internal override PacketHandle ReadSyncOverAsync(int timeoutRemaining, out uint error) { error = TdsEnums.SNI_ERROR; return default; }
        internal override uint WritePacket(PacketHandle packet, bool sync) => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle AddPacketToPendingList(PacketHandle packet) => packet;

        protected override void RemovePacketFromPendingList(PacketHandle pointer)
        {
            SniError? seen = SniLoadHandle.LastError;
            lock (_captureLock)
            {
                WriteCapturedErrors.Add(seen);
            }
            if (ClobberErrorOnCallback is not null)
            {
                SniLoadHandle.LastError = ClobberErrorOnCallback;
            }
        }

        internal override void ClearAllWritePackets() { }
        internal override bool IsValidPacket(PacketHandle packetPointer) => false;
        internal override PacketHandle ReadAsync(SessionHandle handle, out uint error) { error = TdsEnums.SNI_ERROR; return default; }
        internal override uint SniGetConnectionId(ref Guid clientConnectionId) => TdsEnums.SNI_SUCCESS;
        internal override uint WaitForSSLHandShakeToComplete(out SslProtocols protocolVersion) { protocolVersion = SslProtocols.None; return TdsEnums.SNI_SUCCESS; }
        internal override uint DisableSsl() => TdsEnums.SNI_SUCCESS;
        internal override SspiContextProvider CreateSspiContextProvider() => null!;
        internal override uint EnableMars(ref uint info) => TdsEnums.SNI_SUCCESS;
        internal override uint PostReadAsyncForMars(TdsParserStateObject physicalStateObject) => TdsEnums.SNI_SUCCESS;
        internal override uint SetConnectionBufferSize(ref uint unsignedPacketSize) => TdsEnums.SNI_SUCCESS;
        internal override void DisposePacketCache() { }
        internal override SniErrorDetails GetErrorDetails() => throw new InvalidOperationException("probe-error");
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;

        public ManualTimer(TimerCallback callback, object? state)
        {
            _callback = callback;
            _state = state;
        }

        public bool IsDisposed { get; private set; }

        public void Fire() => _callback(_state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => !IsDisposed;

        public void Dispose() => IsDisposed = true;

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public List<ManualTimer> CreatedTimers { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            CreatedTimers.Add(timer);
            return timer;
        }
    }

    private static (Socket Client, Socket Server) CreateLoopbackSocketPair()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            client.Connect(IPAddress.Loopback, port);
            Socket server = acceptTask.GetAwaiter().GetResult();
            server.NoDelay = true;
            return (client, server);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void FillWindowAndEnqueueSends(SniMarsHandle handle, ProbeMarsStateObject stateObj, int queuedCount)
    {
        byte[] payload = { 1, 2, 3, 4 };
        // SMUX_SYN consumes seq 0; initial _sendHighwater is 4, so 3 SMUX_DATA frames fill the window.
        for (int i = 0; i < 3; i++)
        {
            SniPacket inWindow = handle.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: payload.Length);
            inWindow.AppendData(payload, payload.Length);
            uint status = handle.SendAsync(inWindow);
            Assert.AreEqual(TdsEnums.SNI_SUCCESS, status);
            handle.ReturnPacket(inWindow);
        }

        stateObj.ArmQueuedWrites(queuedCount);
        for (int i = 0; i < queuedCount; i++)
        {
            SniPacket queued = handle.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: payload.Length);
            queued.AppendData(payload, payload.Length);
            uint status = handle.SendAsync(queued);
            Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, status);
        }
    }

    private static WaitHandleDbConnectionPool GetPool(SqlConnection conn)
    {
        DbConnectionPoolGroup group = SqlConnectionFactory.Instance.GetConnectionPoolGroup(conn);
        return (WaitHandleDbConnectionPool)group.GetConnectionPool(SqlConnectionFactory.Instance);
    }

    private static bool WaitForKernelPoolWaiters(WaitHandleDbConnectionPool pool, int minWaiters, int timeoutMs = 2000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            int waiters = (int)s_kernelPoolWaitersField.GetValue(pool)!;
            if (waiters >= minWaiters)
            {
                return true;
            }
            Thread.Sleep(5);
        }
        return false;
    }

    private static string BuildPooledConnectionString(int maxPoolSize, int connectTimeout, string appName) =>
        new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = true,
            MaxPoolSize = maxPoolSize,
            MinPoolSize = 0,
            ConnectTimeout = connectTimeout,
            ApplicationName = appName,
        }.ConnectionString;

    #endregion

    #region 1. SocketDirectTransport 延後 ReleaseRef 與 _writeIdleEvent 併發釋放保護

    /// <summary>驗證 SocketDirectTransport 在已初始化 _writeIdleEvent 下與讀寫併發釋放時，不拋出 ObjectDisposedException 且非同步回呼全數完成。</summary>
    [TestMethod]
    public async Task Given_SocketDirectTransportWithWriteIdleEvent_When_DisposedDuringConcurrentReadAndWrite_Then_CallbacksCompleteWithoutObjectDisposedException()
    {
        // Arrange
        const int iterations = 20;
        byte[] readBuf = new byte[64];
        byte[] writeBuf = new byte[64];
        int completedIterations = 0;

        // Act
        for (int i = 0; i < iterations; i++)
        {
            (Socket client, Socket server) = CreateLoopbackSocketPair();
            using (client)
            using (server)
            {
                using var transport = new SocketDirectTransport(client);
                s_writeIdleEventField.SetValue(transport, new ManualResetEventSlim(false));

                var cb = new DirectProbeCallback();
                uint readStatus = transport.ReceiveAsyncDirect(readBuf, readBuf.Length, cb, out _);
                Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, readStatus);

                Task disposeTask = Task.Run(() =>
                {
                    transport.Dispose();
                    try { client.Dispose(); } catch { }
                    try { server.Dispose(); } catch { }
                });

                uint writeStatus;
                SniPacket? pkt = null;
                TaskCompletionSource<uint>? pktDone = null;
                if ((i & 1) == 0)
                {
                    writeStatus = transport.SendAsyncDirect(writeBuf, writeBuf.Length, cb);
                }
                else
                {
                    pkt = new SniPacket(owner: null, id: i + 1);
                    pkt.Allocate(headerLength: 0, dataLength: writeBuf.Length);
                    pkt.AppendData(writeBuf, writeBuf.Length);
                    pktDone = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
                    writeStatus = transport.SendPacketAsync(pkt, (_, status) => pktDone.TrySetResult(status));
                }

                await disposeTask;
                await cb.ReadDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (writeStatus == TdsEnums.SNI_SUCCESS_IO_PENDING)
                {
                    if (pktDone is not null)
                    {
                        await pktDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    else
                    {
                        await cb.WriteDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                pkt?.Release();
                completedIterations++;
            }
        }

        // Assert
        Assert.AreEqual(iterations, completedIterations);
    }

    /// <summary>驗證 SocketDirectTransport 在待完成非同步寫入與競爭 SendDirect 併發期間呼叫 Dispose 後，所有呼叫者皆能乾淨解除阻塞。</summary>
    [TestMethod]
    public async Task Given_SocketDirectTransportWithContendingSendDirectAndPendingAsyncWrite_When_Disposed_Then_AllCallersUnblockCleanly()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using (client)
        using (server)
        {
            client.SendBufferSize = 4096;
            server.ReceiveBufferSize = 4096;
            using var transport = new SocketDirectTransport(client);
            var cb = new DirectProbeCallback();
            byte[] readBuf = new byte[64];
            byte[] largeChunk = new byte[256 * 1024];
            byte[] smallPayload = { 0x10, 0x20, 0x30, 0x40 };
            uint readStatus = transport.ReceiveAsyncDirect(readBuf, readBuf.Length, cb, out _);
            Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, readStatus);

            bool hasPendingWrite = false;
            for (int i = 0; i < 64; i++)
            {
                uint status = transport.SendAsyncDirect(largeChunk, largeChunk.Length, cb);
                if (status == TdsEnums.SNI_SUCCESS_IO_PENDING)
                {
                    hasPendingWrite = true;
                    break;
                }
                if (status != TdsEnums.SNI_SUCCESS)
                {
                    break;
                }
            }

            // Act
            Task<uint> sendDirectTask = Task.Run(() => transport.SendDirect(smallPayload));
            await Task.Delay(20);
            transport.Dispose();
            client.Dispose();
            server.Dispose();

            uint sendDirectResult = await sendDirectTask.WaitAsync(TimeSpan.FromSeconds(5));
            (_, uint readResult) = await cb.ReadDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            uint writeResult = hasPendingWrite
                ? await cb.WriteDone.Task.WaitAsync(TimeSpan.FromSeconds(5))
                : TdsEnums.SNI_SUCCESS;

            // Assert
            Assert.IsTrue(sendDirectResult == TdsEnums.SNI_SUCCESS || sendDirectResult == TdsEnums.SNI_ERROR);
            Assert.AreEqual(TdsEnums.SNI_ERROR, readResult);
            Assert.IsTrue(writeResult == TdsEnums.SNI_SUCCESS || writeResult == TdsEnums.SNI_ERROR);
        }
    }

    #endregion

    #region 2. SniMarsHandle ReceiveAsync 釋放檢查與 _asyncReceives 排空

    /// <summary>驗證 SniMarsHandle 於 Dispose 後呼叫 ReceiveAsync 應立即回傳 SNI_ERROR 且 LastError 為 ConnNotUsableError。</summary>
    [TestMethod]
    public void Given_DisposedMarsHandle_When_ReceiveAsyncCalled_Then_ReturnsConnNotUsableErrorImmediately()
    {
        // Arrange
        var lower = new FakeLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        handle.Dispose();
        SniPacket packet = null!;

        // Act
        uint status = handle.ReceiveAsync(ref packet);

        // Assert
        Assert.AreEqual(TdsEnums.SNI_ERROR, status);
        Assert.IsNotNull(SniLoadHandle.LastError);
        Assert.AreEqual((uint)SniCommon.ConnNotUsableError, SniLoadHandle.LastError.sniError);
    }

    /// <summary>驗證 SniMarsHandle 存在待完成 ReceiveAsync 時執行 Dispose 再收到 OnFinReceived，僅會通知一次且不掛死或重複回呼。</summary>
    [TestMethod]
    public void Given_MarsHandleWithPendingAsyncReceive_When_DisposedThenOnFinReceived_Then_NotifiesWaiterExactlyOnce()
    {
        // Arrange
        var lower = new FakeLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        SniPacket packet = null!;
        uint receiveStatus = handle.ReceiveAsync(ref packet);
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, receiveStatus);

        // Act
        handle.Dispose();
        handle.OnFinReceived();

        // Assert
        Assert.AreEqual(1, stateObj.ReadCapturedErrors.Count);
        Assert.IsNotNull(stateObj.ReadCapturedErrors[0]);
        Assert.AreEqual((uint)SniCommon.ConnNotUsableError, stateObj.ReadCapturedErrors[0]!.sniError);
    }

    /// <summary>驗證 SniMarsHandle 存在多筆待完成 ReceiveAsync 時收到 OnFinReceived，應排空並全數以 ConnTerminatedError 通知。</summary>
    [TestMethod]
    public void Given_MarsHandleWithMultiplePendingAsyncReceives_When_OnFinReceivedCalled_Then_NotifiesAllWaitersWithConnTerminatedError()
    {
        // Arrange
        var lower = new FakeLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        SniPacket p1 = null!;
        SniPacket p2 = null!;
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, handle.ReceiveAsync(ref p1));
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, handle.ReceiveAsync(ref p2));

        // Act
        handle.OnFinReceived();

        // Assert
        Assert.AreEqual(2, stateObj.ReadCapturedErrors.Count);
        Assert.AreEqual((uint)SniCommon.ConnTerminatedError, stateObj.ReadCapturedErrors[0]!.sniError);
        Assert.AreEqual((uint)SniCommon.ConnTerminatedError, stateObj.ReadCapturedErrors[1]!.sniError);
    }

    #endregion

    #region 3. SniMarsHandle Dispose 排空佇列與 SMUX_FIN 順序保護

    /// <summary>驗證 SniMarsHandle 存在排隊傳送封包並與 HandleAck/HandleReceiveComplete/HandleReceiveDirectSlice 併發時，Dispose 後絕不於 SMUX_FIN 之後送出 SMUX_DATA。</summary>
    [TestMethod]
    public void Given_MarsHandleWithQueuedSendsAndInFlightAck_When_Disposed_Then_NeverEmitsSmuxDataAfterSmuxFin()
    {
        // Arrange
        var lower = new FakeLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        FillWindowAndEnqueueSends(handle, stateObj, queuedCount: 2);

        Task? concurrentAckTask = null;
        lower.OnSendSmuxFrame = flags =>
        {
            if (flags == SniSmuxFlags.SMUX_FIN)
            {
                concurrentAckTask = Task.Run(() => handle.HandleAck(100));
            }
        };

        SniPacket postDisposePacket = lower.RentPacket(headerSize: 0, dataSize: 8);
        byte[] postDisposeSlice = { 1, 2, 3, 4 };
        int returnedBefore = lower.ReturnedPacketCount;

        // Act
        handle.Dispose();
        concurrentAckTask?.GetAwaiter().GetResult();
        handle.HandleAck(200);
        handle.HandleReceiveComplete(postDisposePacket, 300);
        handle.HandleReceiveDirectSlice(postDisposeSlice, 0, postDisposeSlice.Length, 400);

        // Assert
        int finIndex = lower.SentSmuxFlags.IndexOf(SniSmuxFlags.SMUX_FIN);
        Assert.IsTrue(finIndex >= 0, "應送出 SMUX_FIN 控制訊框。");
        Assert.AreEqual(lower.SentSmuxFlags.Count - 1, finIndex, "SMUX_FIN 之後不得再送出任何 SMUX_DATA 或 SMUX_ACK 訊框。");
        Assert.AreEqual(2, stateObj.WriteCapturedErrors.Count);
        Assert.IsTrue(lower.ReturnedPacketCount > returnedBefore);
    }

    #endregion

    #region 4. WaitHandleDbConnectionPool DestroyObject 同步等待者喚醒

    /// <summary>驗證 MaxPoolSize=1 飽和連線池在 ClearPool 關閉後釋放使用中連線時，同步 Open() 等待者應立即喚醒並成功執行查詢。</summary>
    [TestMethod]
    public async Task Given_SaturatedPoolOfOneWithSyncWaiter_When_ClearedAndActiveConnectionClosed_Then_SyncWaiterWakesAndSucceeds()
    {
        // Arrange
        string cs = BuildPooledConnectionString(maxPoolSize: 1, connectTimeout: 10, appName: "SyncClearWaiterWakeup");
        using var holder = new SqlConnection(cs);
        holder.Open();
        WaitHandleDbConnectionPool pool = GetPool(holder);

        Task<int> syncWaiterTask = Task.Factory.StartNew(
            () =>
            {
                using var waiter = new SqlConnection(cs);
                waiter.Open();
                using var cmd = new SqlCommand("SELECT 17;", waiter);
                return (int)cmd.ExecuteScalar()!;
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        Assert.IsTrue(WaitForKernelPoolWaiters(pool, minWaiters: 1), "同步等待者應進入核心等待佇列。");

        // Act
        SqlConnection.ClearPool(holder);
        holder.Close();
        int value = await syncWaiterTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.AreEqual(17, value);
    }

    /// <summary>驗證 MaxPoolSize=1 執行中連線池將持有連線標記 Doom 並關閉時，DestroyObject 應喚醒同步 Open() 等待者而不發生飢餓。</summary>
    [TestMethod]
    public async Task Given_SaturatedRunningPoolOfOneWithSyncWaiter_When_ActiveConnectionDoomedAndClosed_Then_SyncWaiterWakesPromptly()
    {
        // Arrange
        string cs = BuildPooledConnectionString(maxPoolSize: 1, connectTimeout: 10, appName: "SyncDoomWaiterWakeup");
        using var holder = new SqlConnection(cs);
        holder.Open();
        WaitHandleDbConnectionPool pool = GetPool(holder);

        Task<int> syncWaiterTask = Task.Factory.StartNew(
            () =>
            {
                using var waiter = new SqlConnection(cs);
                waiter.Open();
                using var cmd = new SqlCommand("SELECT 23;", waiter);
                return (int)cmd.ExecuteScalar()!;
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        Assert.IsTrue(WaitForKernelPoolWaiters(pool, minWaiters: 1), "同步等待者應進入核心等待佇列。");

        // Act
        holder.InnerConnection.DoomThisConnection();
        holder.Close();
        int value = await syncWaiterTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.AreEqual(23, value);
        Assert.IsTrue(pool.IsRunning);
    }

    /// <summary>驗證 MaxPoolSize=1 飽和連線池同時存在已取消非同步等待者與同步等待者時，歸還或銷毀連線後剩餘等待者仍能順利完成。</summary>
    [TestMethod]
    public async Task Given_SaturatedPoolWithMixedSyncAndCanceledAsyncWaiters_When_ActiveConnectionClosed_Then_RemainingWaitersSucceedWithoutStarvation()
    {
        // Arrange
        string cs = BuildPooledConnectionString(maxPoolSize: 1, connectTimeout: 10, appName: "MixedWaiterHandoffWakeup");
        using var holder = new SqlConnection(cs);
        holder.Open();
        WaitHandleDbConnectionPool pool = GetPool(holder);

        Task<int> syncWaiterTask = Task.Factory.StartNew(
            () =>
            {
                using var waiter = new SqlConnection(cs);
                waiter.Open();
                using var cmd = new SqlCommand("SELECT 31;", waiter);
                return (int)cmd.ExecuteScalar()!;
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        Assert.IsTrue(WaitForKernelPoolWaiters(pool, minWaiters: 1), "同步等待者應進入核心等待佇列。");

        using var cts = new CancellationTokenSource();
        using var canceledAsyncConn = new SqlConnection(cs);
        Task canceledAsyncOpen = canceledAsyncConn.OpenAsync(cts.Token);
        await Task.Delay(30);

        // Act
        cts.Cancel();
        try { await canceledAsyncOpen; } catch (OperationCanceledException) { }
        holder.InnerConnection.DoomThisConnection();
        holder.Close();
        int value = await syncWaiterTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.AreEqual(31, value);
    }

    #endregion

    #region 5. SniMarsConnection / SniMarsHandle 錯誤回呼保留 LastError 與排空 _asyncReceives

    /// <summary>驗證多 MARS 工作階段遇傳輸接收錯誤且回呼覆寫 SniLoadHandle.LastError 時，所有工作階段、排隊傳送與多筆待完成非同步接收皆收到原始傳輸錯誤。</summary>
    [TestMethod]
    public void Given_MultipleMarsSessionsWithClobberingCallback_When_TransportReceiveErrorOccurs_Then_PreservesOriginalLastErrorAndDrainsAllAsyncReceives()
    {
        // Arrange
        var lower = new FakeLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var clobberError = new SniError(SniProviders.SMUX_PROV, 999, SniCommon.InternalExceptionError, "clobbered-error");

        var stateObj0 = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true))
        {
            ClobberErrorOnCallback = clobberError,
        };
        var stateObj1 = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true))
        {
            ClobberErrorOnCallback = clobberError,
        };

        SniMarsHandle session0 = marsConn.CreateMarsSession(stateObj0, async: true);
        SniMarsHandle session1 = marsConn.CreateMarsSession(stateObj1, async: true);

        FillWindowAndEnqueueSends(session0, stateObj0, queuedCount: 2);
        FillWindowAndEnqueueSends(session1, stateObj1, queuedCount: 1);

        SniPacket r0a = null!;
        SniPacket r0b = null!;
        SniPacket r1a = null!;
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, session0.ReceiveAsync(ref r0a));
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, session0.ReceiveAsync(ref r0b));
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, session1.ReceiveAsync(ref r1a));

        SniPacket errorPacket = lower.RentPacket(headerSize: 0, dataSize: 16);
        errorPacket.SetAsyncIOCompletionCallback(static (_, _) => { });
        var transportError = new SniError(SniProviders.TCP_PROV, 10054, SniCommon.ConnTerminatedError, "transport-reset-E1");
        SniLoadHandle.LastError = transportError;

        // Act
        marsConn.HandleReceiveError(errorPacket);

        // Assert
        Assert.AreEqual(2, stateObj0.WriteCapturedErrors.Count);
        Assert.AreSame(transportError, stateObj0.WriteCapturedErrors[0]);
        Assert.AreSame(transportError, stateObj0.WriteCapturedErrors[1]);

        Assert.AreEqual(2, stateObj0.ReadCapturedErrors.Count);
        Assert.AreSame(transportError, stateObj0.ReadCapturedErrors[0]);
        Assert.AreSame(transportError, stateObj0.ReadCapturedErrors[1]);

        Assert.AreEqual(1, stateObj1.WriteCapturedErrors.Count);
        Assert.AreSame(transportError, stateObj1.WriteCapturedErrors[0]);

        Assert.AreEqual(1, stateObj1.ReadCapturedErrors.Count);
        Assert.AreSame(transportError, stateObj1.ReadCapturedErrors[0]);

        Assert.AreSame(transportError, SniLoadHandle.LastError);
    }

    #endregion

    #region 6. BlockingPeriodErrorState 過期計時器世代保護

    /// <summary>驗證 BlockingPeriodErrorState 連續重新進入阻斷期後，先前已派發之舊計時器回呼不得清除新例外、重設事件或釋放新計時器。</summary>
    [TestMethod]
    public void Given_BlockingPeriodReEnteredBeforeOldTimerRuns_When_StaleTimerFires_Then_NewerBlockingPeriodRemainsActive()
    {
        // Arrange
        using var errorEvent = new ManualResetEvent(false);
        var timeProvider = new ManualTimeProvider();
        using var state = new BlockingPeriodErrorState(ownerPoolId: 1, errorEvent, timeProvider);
        var ex1 = new InvalidOperationException("failure-1");
        var ex2 = new InvalidOperationException("failure-2");
        state.Enter(ex1);
        ManualTimer timer1 = timeProvider.CreatedTimers[0];
        state.Enter(ex2);
        ManualTimer timer2 = timeProvider.CreatedTimers[1];

        // Act
        timer1.Fire();

        // Assert
        Assert.IsTrue(state.HasError);
        Assert.IsTrue(errorEvent.WaitOne(0));
        Assert.IsTrue(timer1.IsDisposed);
        Assert.IsFalse(timer2.IsDisposed);
        InvalidOperationException thrown = Assert.ThrowsException<InvalidOperationException>(() => state.ThrowIfActive());
        Assert.AreSame(ex2, thrown);
    }

    /// <summary>驗證 BlockingPeriodErrorState 當前有效世代之計時器觸發時，應正常退出阻斷期、重設錯誤事件並釋放計時器。</summary>
    [TestMethod]
    public void Given_ActiveBlockingPeriod_When_CurrentGenerationTimerFires_Then_ExitsBlockingPeriodAndResetsErrorEvent()
    {
        // Arrange
        using var errorEvent = new ManualResetEvent(false);
        var timeProvider = new ManualTimeProvider();
        using var state = new BlockingPeriodErrorState(ownerPoolId: 2, errorEvent, timeProvider);
        state.Enter(new InvalidOperationException("failure-current"));
        ManualTimer currentTimer = timeProvider.CreatedTimers[0];

        // Act
        currentTimer.Fire();

        // Assert
        Assert.IsFalse(state.HasError);
        Assert.IsFalse(errorEvent.WaitOne(0));
        Assert.IsTrue(currentTimer.IsDisposed);
    }

    /// <summary>驗證 BlockingPeriodErrorState 經 Clear 後再重新 Enter，舊世代計時器回呼觸發時不應影響新的阻斷期狀態。</summary>
    [TestMethod]
    public void Given_BlockingPeriodClearedAndReEntered_When_OldTimerFires_Then_NewBlockingPeriodRemainsActive()
    {
        // Arrange
        using var errorEvent = new ManualResetEvent(false);
        var timeProvider = new ManualTimeProvider();
        using var state = new BlockingPeriodErrorState(ownerPoolId: 3, errorEvent, timeProvider);
        var ex2 = new InvalidOperationException("failure-after-clear");
        state.Enter(new InvalidOperationException("failure-before-clear"));
        ManualTimer oldTimer = timeProvider.CreatedTimers[0];
        state.Clear();
        state.Enter(ex2);
        ManualTimer newTimer = timeProvider.CreatedTimers[1];

        // Act
        oldTimer.Fire();

        // Assert
        Assert.IsTrue(state.HasError);
        Assert.IsTrue(errorEvent.WaitOne(0));
        Assert.IsFalse(newTimer.IsDisposed);
        InvalidOperationException thrown = Assert.ThrowsException<InvalidOperationException>(() => state.ThrowIfActive());
        Assert.AreSame(ex2, thrown);
    }

    #endregion

    #region 7. DbConnectionPoolAuthenticationContextKey 不區分大小寫雜湊與相等契約

    /// <summary>驗證僅大小寫不同之 DbConnectionPoolAuthenticationContextKey 具備相同雜湊碼、Equals 為真且於 ConcurrentDictionary 命中同一項目。</summary>
    [TestMethod]
    public void Given_AuthContextKeysDifferingOnlyInCasing_When_LookedUpInConcurrentDictionary_Then_HashCodesMatchAndLookupHits()
    {
        // Arrange
        var keyLower = new DbConnectionPoolAuthenticationContextKey(
            "https://login.microsoftonline.com/tenant",
            "https://database.windows.net/");
        var keyMixed = new DbConnectionPoolAuthenticationContextKey(
            "HTTPS://Login.MicrosoftOnline.Com/TENANT",
            "HTTPS://Database.Windows.Net/");
        var dictionary = new ConcurrentDictionary<DbConnectionPoolAuthenticationContextKey, string>();
        dictionary[keyLower] = "cached-auth-context";

        // Act
        bool found = dictionary.TryGetValue(keyMixed, out string? value);

        // Assert
        Assert.IsTrue(keyLower.Equals(keyMixed));
        Assert.AreEqual(keyLower.GetHashCode(), keyMixed.GetHashCode());
        Assert.IsTrue(found);
        Assert.AreEqual("cached-auth-context", value);
    }

    /// <summary>驗證 SPN 不同之 DbConnectionPoolAuthenticationContextKey 不應相等，且於 ConcurrentDictionary 查詢應為未命中。</summary>
    [TestMethod]
    public void Given_AuthContextKeysWithDifferentSpn_When_Compared_Then_AreNotEqualAndDictionaryLookupMisses()
    {
        // Arrange
        var key1 = new DbConnectionPoolAuthenticationContextKey(
            "https://login.microsoftonline.com/tenant",
            "https://database.windows.net/");
        var key2 = new DbConnectionPoolAuthenticationContextKey(
            "https://login.microsoftonline.com/tenant",
            "https://database.usgovcloudapi.net/");
        var dictionary = new ConcurrentDictionary<DbConnectionPoolAuthenticationContextKey, string>();
        dictionary[key1] = "ctx-1";

        // Act
        bool found = dictionary.TryGetValue(key2, out _);

        // Assert
        Assert.IsFalse(key1.Equals(key2));
        Assert.IsFalse(found);
    }

    #endregion
}
