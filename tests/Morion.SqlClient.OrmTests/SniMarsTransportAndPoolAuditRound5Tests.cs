// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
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

/// <summary>驗證第五輪審查修復之 ManagedSNI / Named Pipes / MARS / SSRP / ConnectionPool 七大缺陷回歸測試。</summary>
[TestClass]
public sealed class SniMarsTransportAndPoolAuditRound5Tests
{
    private static readonly FieldInfo s_marsSeqNumField = typeof(SniMarsHandle).GetField("_sequenceNumber", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsSendHighwaterField = typeof(SniMarsHandle).GetField("_sendHighwater", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsReceiveHighwaterField = typeof(SniMarsHandle).GetField("_receiveHighwater", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsReceiveHighwaterLastAckField = typeof(SniMarsHandle).GetField("_receiveHighwaterLastAck", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsSessionsField = typeof(SniMarsConnection).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_poolCreatingCountField = typeof(WaitHandleDbConnectionPool).GetField("_creatingCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_poolPendingOpensField = typeof(WaitHandleDbConnectionPool).GetField("_pendingOpens", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_poolGetFromGeneralPoolMethod = typeof(WaitHandleDbConnectionPool).GetMethod("GetFromGeneralPool", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_poolHandOffOrReturnPoppedMethod = typeof(WaitHandleDbConnectionPool).GetMethod("HandOffOrReturnPoppedConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_poolTryHandoffMethod = typeof(WaitHandleDbConnectionPool).GetMethod("TryHandoffToPendingOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;

    #region 測試輔助型別

    private sealed class ConfigurableLowerSniHandle : SniHandle
    {
        private readonly Lock _lock = new();
        private readonly Guid _connectionId = Guid.NewGuid();
        private int _nextPacketId;
        private int _returnedCount;

        public SslProtocols SimulatedProtocol { get; set; } = SslProtocols.None;
        public uint SyncSendResult { get; set; } = TdsEnums.SNI_SUCCESS;
        public uint AsyncSendResult { get; set; } = TdsEnums.SNI_SUCCESS;
        public SniError? ErrorToSetOnSendFailure { get; set; }
        public SniPacket? LastPendingAsyncPacket { get; private set; }
        public List<SniSmuxFlags> SentSmuxFlags { get; } = new();
        public int ReturnedPacketCount => Volatile.Read(ref _returnedCount);
        public override Guid ConnectionId => _connectionId;
        public override uint Status => TdsEnums.SNI_SUCCESS;
        public override SslProtocols ProtocolVersion => SimulatedProtocol;

        public override void Dispose() { }
        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback) { }
        public override void SetBufferSize(int bufferSize) { }
        public override void DisableSsl() { }
        public override uint CheckConnection() => TdsEnums.SNI_SUCCESS;
        public override uint ReceiveAsync(ref SniPacket packet) => TdsEnums.SNI_SUCCESS_IO_PENDING;
        public override uint EnableSsl(uint options, EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken) => TdsEnums.SNI_SUCCESS;
        public override uint Receive(out SniPacket packet, int timeoutInMilliseconds) { packet = null!; return TdsEnums.SNI_ERROR; }

        public override uint Send(SniPacket packet)
        {
            RecordSmuxFrame(packet);
            if (SyncSendResult != TdsEnums.SNI_SUCCESS && ErrorToSetOnSendFailure is not null) { SniLoadHandle.LastError = ErrorToSetOnSendFailure; }
            return SyncSendResult;
        }
        public override uint SendAsync(SniPacket packet)
        {
            RecordSmuxFrame(packet);
            if (AsyncSendResult == TdsEnums.SNI_SUCCESS_IO_PENDING) { LastPendingAsyncPacket = packet; return TdsEnums.SNI_SUCCESS_IO_PENDING; }
            if (AsyncSendResult != TdsEnums.SNI_SUCCESS && ErrorToSetOnSendFailure is not null) { SniLoadHandle.LastError = ErrorToSetOnSendFailure; }
            return AsyncSendResult;
        }
        public override SniPacket RentPacket(int headerSize, int dataSize)
        {
            var packet = new SniPacket(this, Interlocked.Increment(ref _nextPacketId));
            packet.Allocate(headerSize, dataSize);
            return packet;
        }
        public override void ReturnPacket(SniPacket packet) { Interlocked.Increment(ref _returnedCount); packet.Release(); }
#if DEBUG
        public override void KillConnection() { }
#endif
        private void RecordSmuxFrame(SniPacket packet) { lock (_lock) { SentSmuxFlags.Add((SniSmuxFlags)packet.RawBuffer[1]); } }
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

        public List<SniError?> ReadCapturedErrors { get; } = new();
        public List<SniError?> WriteCapturedErrors { get; } = new();
        public void ArmQueuedWrites(int count) => Interlocked.Add(ref _asyncWriteCount, count);

        internal override uint Status => TdsEnums.SNI_SUCCESS;
        internal override Guid? SessionId => Guid.Empty;
        internal override SessionHandle SessionHandle => default;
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
        internal override PacketHandle ReadSyncOverAsync(int timeoutRemaining, out uint error) { error = TdsEnums.SNI_ERROR; return default; }
        internal override uint WritePacket(PacketHandle packet, bool sync) => TdsEnums.SNI_SUCCESS;
        internal override PacketHandle AddPacketToPendingList(PacketHandle packet) => packet;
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

        internal override void CreatePhysicalSNIHandle(string serverName, TimeoutTimer timeout, out byte[] instanceName, out ResolvedServerSpn resolvedSpn, bool flushCache, bool async, bool fParallel, TransparentNetworkResolutionState transparentNetworkResolutionState, int totalTimeout, SqlConnectionIPAddressPreference iPAddressPreference, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo, string serverSPN, bool isIntegratedSecurity, bool tlsFirst, string hostNameInCertificate, string serverCertificateFilename)
        {
            instanceName = Array.Empty<byte>();
            resolvedSpn = default;
        }
        protected override void FreeGcHandle(int remaining, bool release)
        {
            lock (_captureLock) { ReadCapturedErrors.Add(SniLoadHandle.LastError); }
            _networkPacketTaskSource = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        protected override void RemovePacketFromPendingList(PacketHandle pointer) { lock (_captureLock) { WriteCapturedErrors.Add(SniLoadHandle.LastError); } }
    }

    private sealed class SilentTcpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentBag<Socket> _accepted = new();
        private readonly CancellationTokenSource _cts = new();
        private int _disposed;
        public SilentTcpServer() { _listener.Start(); Port = ((IPEndPoint)_listener.LocalEndpoint).Port; _ = AcceptLoopAsync(_cts.Token); }
        public int Port { get; }
        private async Task AcceptLoopAsync(CancellationToken ct) { try { while (!ct.IsCancellationRequested) { _accepted.Add(await _listener.AcceptSocketAsync(ct).ConfigureAwait(false)); } } catch { } }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            while (_accepted.TryTake(out Socket? s)) { try { s.Dispose(); } catch { } }
            _cts.Dispose();
        }
    }

    private sealed class GatedTcpProxy : IAsyncDisposable
    {
        private readonly IAsyncDisposable? _upstreamBridge;
        private readonly string _upstreamHost;
        private readonly int _upstreamPort;
        private readonly Func<int, Task> _onConnectionGate;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentBag<TcpClient> _clients = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _acceptedIndex;
        private int _disposed;

        public GatedTcpProxy(IAsyncDisposable? upstreamBridge, string upstreamHost, int upstreamPort, Func<int, Task> onConnectionGate)
        {
            (_upstreamBridge, _upstreamHost, _upstreamPort, _onConnectionGate) = (upstreamBridge, upstreamHost, upstreamPort, onConnectionGate);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        public int Port { get; }
        public void AbortAllAcceptedClients() { foreach (TcpClient client in _clients) { try { client.Client.Close(0); } catch { } try { client.Dispose(); } catch { } } }
        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try { while (!ct.IsCancellationRequested) { TcpClient c = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); _clients.Add(c); int idx = Interlocked.Increment(ref _acceptedIndex); _ = Task.Run(() => ForwardClientAsync(c, idx, ct), ct); } } catch { }
        }
        private async Task ForwardClientAsync(TcpClient client, int index, CancellationToken ct)
        {
            using (client)
            {
                try { client.NoDelay = true; await _onConnectionGate(index).WaitAsync(ct).ConfigureAwait(false); using var upstream = new TcpClient { NoDelay = true }; await upstream.ConnectAsync(_upstreamHost, _upstreamPort, ct).ConfigureAwait(false); await Task.WhenAny(client.GetStream().CopyToAsync(upstream.GetStream(), 65536, ct), upstream.GetStream().CopyToAsync(client.GetStream(), 65536, ct)).ConfigureAwait(false); } catch { }
            }
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            AbortAllAcceptedClients();
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            if (_upstreamBridge is not null) { await _upstreamBridge.DisposeAsync().ConfigureAwait(false); }
            _cts.Dispose();
        }
    }

    private static WaitHandleDbConnectionPool GetPool(SqlConnection conn) =>
        (WaitHandleDbConnectionPool)SqlConnectionFactory.Instance.GetConnectionPoolGroup(conn).GetConnectionPool(SqlConnectionFactory.Instance);

    private static void WaitUntilOrThrow(Func<bool> predicate, string failureMessage, int timeoutMs = 3000)
    {
        for (long deadline = Environment.TickCount64 + timeoutMs; Environment.TickCount64 < deadline; Thread.Sleep(5))
        {
            if (predicate()) { return; }
        }
        if (!predicate()) { throw new TimeoutException(failureMessage); }
    }

    private static int GetPendingOpensCount(WaitHandleDbConnectionPool pool) =>
        ((ConcurrentQueue<WaitHandleDbConnectionPool.PendingGetConnection>)s_poolPendingOpensField.GetValue(pool)!).Count;

    private static string BuildPooledCs(string baseConnectionString, int maxPoolSize, int connectTimeout, string appPrefix, int? idleTimeout = null)
    {
        var csb = new SqlConnectionStringBuilder(baseConnectionString) { Pooling = true, MaxPoolSize = maxPoolSize, MinPoolSize = 0, ConnectTimeout = connectTimeout, PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock, ApplicationName = appPrefix + "_" + Guid.NewGuid().ToString("N") };
        if (idleTimeout.HasValue) { csb["Connection Idle Timeout"] = idleTimeout.Value; }
        return csb.ConnectionString;
    }

    private static (NamedPipeServerStream Server, SniNpHandle Client) CreateConnectedNamedPipePair()
    {
        string pipeName = "MorionSniR5_" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task acceptTask = server.WaitForConnectionAsync();
        var client = new SniNpHandle(".", pipeName, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), false, string.Empty, string.Empty);
        acceptTask.GetAwaiter().GetResult();
        return (server, client);
    }

    private static byte[] BuildSsrpServerResponse(string respDataAscii)
    {
        byte[] payload = Encoding.ASCII.GetBytes(respDataAscii);
        byte[] packet = new byte[3 + payload.Length];
        packet[0] = 0x05;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1, 2), checked((ushort)payload.Length));
        Buffer.BlockCopy(payload, 0, packet, 3, payload.Length);
        return packet;
    }

    private static UdpClient TryBindLocalSsrpResponderOrInconclusive(byte[] responsePacket)
    {
        UdpClient responder;
        try { responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 1434)); }
        catch (SocketException se) when (se.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            Assert.Inconclusive($"UDP loopback port 1434 is unavailable ({se.SocketErrorCode}); skipping local SSRP responder test.");
            return null!;
        }
        _ = Task.Run(async () => { try { UdpReceiveResult req = await responder.ReceiveAsync().ConfigureAwait(false); await responder.SendAsync(responsePacket, responsePacket.Length, req.RemoteEndPoint).ConfigureAwait(false); } catch { } });
        return responder;
    }

    private static GatedTcpProxy StartLiveExpressGatedProxy(Func<int, Task> onConnectionGate, out string baseConnectionString)
    {
        (IAsyncDisposable? upstreamBridge, string tcpExpressCs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Optional);
        var csb = new SqlConnectionStringBuilder(tcpExpressCs);
        DataSource? details = DataSource.ParseServerName(csb.DataSource);
        if (details is null || details.IsSsrpRequired)
        {
            upstreamBridge?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.Inconclusive("Gated TCP proxy requires fixed-port TCP target.");
            baseConnectionString = string.Empty;
            return null!;
        }
        var proxy = new GatedTcpProxy(upstreamBridge, details.ServerName, details.Port > 0 ? details.Port : 1433, onConnectionGate);
        csb.DataSource = $"tcp:127.0.0.1,{proxy.Port}";
        csb.InitialCatalog = OrmTestFixture.ExpressDbName;
        csb.TrustServerCertificate = true;
        baseConnectionString = csb.ConnectionString;
        return proxy;
    }

    private static string ResolveLiveNamedPipeConnectionStringOrInconclusive()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows Named Pipes / LocalDB integration test requires Windows."); }
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString) { Pooling = false, ConnectTimeout = 10, TrustServerCertificate = true, Encrypt = SqlConnectionEncryptOption.Mandatory };
        DataSource? details = DataSource.ParseServerName(csb.DataSource);
        if (details is null || details.ResolvedProtocol != DataSource.Protocol.NP) { Assert.Inconclusive($"Configured Express server '{csb.DataSource}' does not use Named Pipes."); }
        return csb.ConnectionString;
    }

    #endregion

    #region 1. SniNpHandle 與 Win32OverlappedPipeTransport 同步讀取逾時（Defect #1）

    /// <summary>驗證 SniNpHandle.ReceiveDirect 於 timeoutInMilliseconds 為 0 時立即回傳 SNI_WAIT_TIMEOUT 並設定 ConnTimeoutError。</summary>
    [TestMethod]
    public void Given_OpenNamedPipeHandle_When_ReceiveDirectCalledWithZeroTimeout_Then_ReturnsWaitTimeoutAndReportsConnTimeoutError()
    {
        // Arrange
        (NamedPipeServerStream server, SniNpHandle client) = CreateConnectedNamedPipePair();
        using NamedPipeServerStream srv = server;
        byte[] buffer = new byte[64];
        try
        {
            // Act
            uint status = client.ReceiveDirect(buffer, timeoutInMilliseconds: 0, out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_WAIT_TIMEOUT, (int)status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTimeoutError, SniLoadHandle.LastError.sniError);
        }
        finally { client.Dispose(); }
    }

    /// <summary>驗證 SniNpHandle.ReceiveDirect 於 timeoutInMilliseconds 小於 Timeout.Infinite（如 -2）時立即回傳 SNI_WAIT_TIMEOUT。</summary>
    [TestMethod]
    public void Given_OpenNamedPipeHandle_When_ReceiveDirectCalledWithBelowInfiniteTimeout_Then_ReturnsWaitTimeoutImmediately()
    {
        // Arrange
        (NamedPipeServerStream server, SniNpHandle client) = CreateConnectedNamedPipePair();
        using NamedPipeServerStream srv = server;
        byte[] buffer = new byte[64];
        try
        {
            // Act
            uint status = client.ReceiveDirect(buffer, timeoutInMilliseconds: -2, out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_WAIT_TIMEOUT, (int)status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTimeoutError, SniLoadHandle.LastError.sniError);
        }
        finally { client.Dispose(); }
    }

    /// <summary>驗證 SniNpHandle.Receive 於 timeout 小於 -1 時立即回傳 SNI_WAIT_TIMEOUT 且不洩漏封包。</summary>
    [TestMethod]
    public void Given_OpenNamedPipeHandle_When_ReceiveCalledWithBelowInfiniteTimeout_Then_ReturnsWaitTimeoutWithNullPacket()
    {
        // Arrange
        (NamedPipeServerStream server, SniNpHandle client) = CreateConnectedNamedPipePair();
        using NamedPipeServerStream srv = server;
        try
        {
            // Act
            uint status = client.Receive(out SniPacket? packet, timeout: -5);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_WAIT_TIMEOUT, (int)status);
            Assert.IsNull(packet);
            Assert.AreEqual((uint)SniCommon.ConnTimeoutError, SniLoadHandle.LastError.sniError);
        }
        finally { client.Dispose(); }
    }

    /// <summary>驗證 SniNpHandle.Receive 對停滯中的具名管道設定有限正數逾時時，會於期限內回傳 SNI_WAIT_TIMEOUT 而非永久阻塞。</summary>
    [TestMethod]
    public void Given_StalledNamedPipeServer_When_ReceiveCalledWithFinitePositiveTimeout_Then_ReturnsWaitTimeoutWithinBudget()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32 overlapped Named Pipe sync read timeout requires Windows."); return; }
        (NamedPipeServerStream server, SniNpHandle client) = CreateConnectedNamedPipePair();
        using NamedPipeServerStream srv = server;
        try
        {
            var sw = Stopwatch.StartNew();

            // Act
            uint status = client.Receive(out SniPacket? packet, timeout: 70);
            sw.Stop();

            // Assert
            Assert.AreEqual(TdsEnums.SNI_WAIT_TIMEOUT, (int)status);
            Assert.IsNull(packet);
            Assert.IsTrue(sw.ElapsedMilliseconds < 3000, $"預期約 70ms 逾時，實際耗時 {sw.ElapsedMilliseconds}ms。");
        }
        finally { client.Dispose(); }
    }

    /// <summary>驗證 Win32OverlappedPipeTransport.SetSyncReadTimeout 於多次 Stream.Read 呼叫間共享單一剩餘截止時間，耗盡後拋出 TimeoutException。</summary>
    [TestMethod]
    public void Given_Win32PipeTransportWithSyncReadDeadline_When_SecondStreamReadExceedsRemainingBudget_Then_ThrowsTimeoutException()
    {
        // Arrange
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32OverlappedPipeTransport requires Windows."); return; }
        string pipeName = "MorionWin32Deadline_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task acceptTask = server.WaitForConnectionAsync();
        if (!Win32OverlappedPipeTransport.TryConnect(".", pipeName, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), Guid.NewGuid(), out Win32OverlappedPipeTransport? transport, out Exception? connectError))
        {
            throw new InvalidOperationException("Failed to connect Win32OverlappedPipeTransport.", connectError);
        }
        acceptTask.GetAwaiter().GetResult();
        using Win32OverlappedPipeTransport ownedTransport = transport!;
        _ = Task.Run(async () => { await Task.Delay(30).ConfigureAwait(false); try { await server.WriteAsync(new byte[] { 0xAA, 0xBB }).ConfigureAwait(false); } catch { } });
        ownedTransport.SetSyncReadTimeout(120);
        byte[] firstChunk = new byte[2];
        byte[] secondChunk = new byte[4];
        int firstBytesRead = 0;

        // Act
        Action act = () =>
        {
            if (!OperatingSystem.IsWindows()) { return; }
            firstBytesRead = ownedTransport.Stream.Read(firstChunk, 0, firstChunk.Length);
            _ = ownedTransport.Stream.Read(secondChunk, 0, secondChunk.Length);
        };

        // Assert
        Assert.ThrowsException<TimeoutException>(act);
        Assert.AreEqual(2, firstBytesRead);
    }

    /// <summary>驗證啟用 TLS 加密之實體 Named Pipe 同步連線於查詢超過 CommandTimeout 時，能準時拋出逾時 SqlException 並透過 Attention 恢復後續同連線查詢。</summary>
    [TestMethod]
    public void Given_EncryptedLiveNamedPipeConnectionAfterSyncCommandTimeout_When_SubsequentQueryRuns_Then_RecoversViaAttentionAndSucceeds()
    {
        // Arrange
        string cs = ResolveLiveNamedPipeConnectionStringOrInconclusive();
        using var conn = new SqlConnection(cs);
        conn.Open();
        bool timedOutAsExpected = false;
        using (var slowCmd = new SqlCommand("WAITFOR DELAY '00:00:10';", conn) { CommandTimeout = 1 })
        {
            try { slowCmd.ExecuteNonQuery(); } catch (SqlException) { timedOutAsExpected = true; }
        }
        using var recoveryCmd = new SqlCommand("SELECT 73;", conn) { CommandTimeout = 5 };

        // Act
        int recoveredScalar = (int)recoveryCmd.ExecuteScalar()!;

        // Assert
        Assert.IsTrue(timedOutAsExpected, "前置慢查詢應於 CommandTimeout=1 秒觸發同步逾時。");
        Assert.AreEqual(73, recoveredScalar);
    }

    #endregion

    #region 2. SniMarsHandle 32 位元 SEQNUM / HIGHWATER 溢位迴繞（Defect #2）

    /// <summary>驗證 SniMarsHandle 之 _sequenceNumber 接近 uint.MaxValue 且伺服器 highwater 跨越 0 迴繞時，Send 與 SendAsync 可正常發送而不誤判 SNI_QUEUE_FULL。</summary>
    [TestMethod]
    public void Given_MarsHandleNearUint32MaxSequence_When_HighwaterWrapsPastZero_Then_SendAndSendAsyncSucceedAcrossWraparound()
    {
        // Arrange
        var lower = new ConfigurableLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsSeqNumField.SetValue(handle, 0xFFFF_FFFCu);
            s_marsSendHighwaterField.SetValue(handle, 0xFFFF_FFFEu);
            handle.HandleAck(0x0000_0004u);
            byte[] payload = { 0x01, 0x02 };
            var results = new uint[9];

            // Act
            for (int i = 0; i < 4; i++)
            {
                SniPacket syncPkt = handle.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: payload.Length);
                syncPkt.AppendData(payload, payload.Length);
                results[i] = handle.Send(syncPkt);
                handle.ReturnPacket(syncPkt);
            }
            for (int i = 4; i < 8; i++)
            {
                SniPacket asyncPkt = handle.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: payload.Length);
                asyncPkt.AppendData(payload, payload.Length);
                results[i] = handle.SendAsync(asyncPkt);
                handle.ReturnPacket(asyncPkt);
            }
            stateObj.ArmQueuedWrites(1);
            SniPacket ninthPacket = handle.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: payload.Length);
            ninthPacket.AppendData(payload, payload.Length);
            results[8] = handle.SendAsync(ninthPacket);

            // Assert
            for (int i = 0; i < 8; i++) { Assert.AreEqual(TdsEnums.SNI_SUCCESS, results[i], $"第 {i} 筆視窗內封包應傳送成功。"); }
            Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, results[8]);
            Assert.AreEqual(0x0000_0004u, (uint)s_marsSeqNumField.GetValue(handle)!);
        }
        finally { handle.Dispose(); }
    }

    /// <summary>驗證 SniMarsHandle._sendHighwater 已跨越 0 迴繞後，收到過期或重複之 highwater 訊框不得使 _sendHighwater 倒退。</summary>
    [TestMethod]
    public void Given_MarsHandleWithWrappedSendHighwater_When_StaleOrDuplicateHighwaterArrives_Then_SendHighwaterRemainsMonotonic()
    {
        // Arrange
        var lower = new ConfigurableLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsSeqNumField.SetValue(handle, 0xFFFF_FFFCu);
            s_marsSendHighwaterField.SetValue(handle, 0x0000_0004u);
            SniPacket dataPacket = lower.RentPacket(headerSize: 0, dataSize: 4);
            dataPacket.AppendData(new byte[] { 1, 2, 3, 4 }, 4);
            byte[] slice = { 5, 6, 7, 8 };

            // Act
            handle.HandleAck(0xFFFF_FFFEu);
            handle.HandleReceiveComplete(dataPacket, 0xFFFF_FFFFu);
            handle.HandleReceiveDirectSlice(slice, 0, slice.Length, 0x0000_0004u);
            uint finalHighwater = (uint)s_marsSendHighwaterField.GetValue(handle)!;

            // Assert
            Assert.AreEqual(0x0000_0004u, finalHighwater);
        }
        finally { handle.Dispose(); }
    }

    /// <summary>驗證 SniMarsHandle._receiveHighwater 跨越 uint.MaxValue 迴繞且超過 ACK_THRESHOLD 時，能正確觸發 SMUX_ACK 並推進 _receiveHighwaterLastAck。</summary>
    [TestMethod]
    public void Given_MarsHandleWithWrappedReceiveHighwater_When_ConsumptionExceedsAckThreshold_Then_SendsSmuxAck()
    {
        // Arrange
        var lower = new ConfigurableLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 9, 9, 9, 9 }, 4);
            handle.HandleReceiveComplete(inbound, 4u);
            s_marsReceiveHighwaterLastAckField.SetValue(handle, 0xFFFF_FFFDu);
            s_marsReceiveHighwaterField.SetValue(handle, 0x0000_0005u);
            lower.SentSmuxFlags.Clear();
            SniPacket? dequeued = null;

            // Act
            uint status = handle.ReceiveAsync(ref dequeued);
            SniPacket? toRelease = dequeued;
            if (toRelease is not null) { lower.ReturnPacket(toRelease); }

            // Assert
            Assert.AreEqual(TdsEnums.SNI_SUCCESS, status);
            Assert.IsNotNull(toRelease);
            CollectionAssert.Contains(lower.SentSmuxFlags, SniSmuxFlags.SMUX_ACK);
            Assert.AreEqual(0x0000_0006u, (uint)s_marsReceiveHighwaterLastAckField.GetValue(handle)!);
        }
        finally { handle.Dispose(); }
    }

    #endregion

    #region 3. WaitHandleDbConnectionPool 非同步 PendingOpen 監視執行緒與 ClearPool（Defect #3 & #67）

    /// <summary>驗證當所有建立中背景工作執行緒皆阻塞於實體連線建立且達 MaxPoolSize 飽和時，獨立監視執行緒仍能準時讓後續短逾時 OpenAsync 逾時失敗。</summary>
    [TestMethod]
    public async Task Given_PoolSaturatedByBlockedAsyncCreator_When_ShortTimeoutRequestQueued_Then_WatcherEnforcesDueTimeWithoutWaitingForCreator()
    {
        // Arrange
        using var silentServer = new SilentTcpServer();
        string rawBase = $"Data Source=tcp:127.0.0.1,{silentServer.Port};Initial Catalog=master;Integrated Security=false;User ID=sa;Password=placeholder;Encrypt=Optional";
        string cs = BuildPooledCs(rawBase, maxPoolSize: 1, connectTimeout: 10, appPrefix: "R5WatcherShortTimeout");
        using var conn1 = new SqlConnection(cs);
        using var conn2 = new SqlConnection(cs);
        WaitHandleDbConnectionPool pool = GetPool(conn1);
        var slowTcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastTcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            _ = pool.TryGetConnection(conn1, slowTcs, TimeoutTimer.StartNew(TimeSpan.FromSeconds(6)), out _);
            WaitUntilOrThrow(() => (int)s_poolCreatingCountField.GetValue(pool)! == 1, "Worker 1 should enter CreateObject.");
            _ = pool.TryGetConnection(conn2, fastTcs, TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(180)), out _);

            // Act
            Func<Task> act = async () => await fastTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Assert
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
            Assert.IsFalse(slowTcs.Task.IsCompleted, "慢速建立工作執行緒仍處於阻塞中，證明短逾時由獨立監視執行緒強制執行。");
        }
        finally
        {
            silentServer.Dispose();
            try { await slowTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
    }

    /// <summary>驗證當監視執行緒因舊連線銷毀而轉為第 2 條忙碌建立執行緒時，系統會補齊第 3 條監視執行緒使佇列中剩餘短逾時請求準時逾時（#67）。</summary>
    [TestMethod]
    public async Task Given_WatcherTransitionsToBusyCreatorWithRemainingWaiter_When_SlotFreedByDestroyObject_Then_SpawnsReplacementWatcherForRemainingShortTimeout()
    {
        // Arrange
        var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondBlockedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using GatedTcpProxy proxy = StartLiveExpressGatedProxy(
            async index => { if (index >= 2) { if (index == 3) { secondBlockedEntered.TrySetResult(); } await holdGate.Task.ConfigureAwait(false); } },
            out string baseCs);
        string cs = BuildPooledCs(baseCs, maxPoolSize: 2, connectTimeout: 8, appPrefix: "R5WatcherTransition");
        using var holder = new SqlConnection(cs);
        holder.Open();
        WaitHandleDbConnectionPool pool = GetPool(holder);
        using var conn2 = new SqlConnection(cs);
        using var conn3 = new SqlConnection(cs);
        using var conn4 = new SqlConnection(cs);
        var tcs2 = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs3 = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs4 = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            _ = pool.TryGetConnection(conn2, tcs2, TimeoutTimer.StartNew(TimeSpan.FromSeconds(6)), out _);
            WaitUntilOrThrow(() => (int)s_poolCreatingCountField.GetValue(pool)! == 1, "Worker 1 should enter CreateObject.");
            _ = pool.TryGetConnection(conn3, tcs3, TimeoutTimer.StartNew(TimeSpan.FromSeconds(6)), out _);
            _ = pool.TryGetConnection(conn4, tcs4, TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(220)), out _);

            // Act
            holder.InnerConnection.DoomThisConnection();
            holder.Close();
            await secondBlockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Func<Task> act = async () => await tcs4.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Assert
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
            Assert.IsFalse(tcs2.Task.IsCompleted);
            Assert.IsFalse(tcs3.Task.IsCompleted);
        }
        finally
        {
            holdGate.TrySetResult();
            try { pool.ReturnInternalConnection(await tcs2.Task.WaitAsync(TimeSpan.FromSeconds(5)), conn2); } catch { }
            try { pool.ReturnInternalConnection(await tcs3.Task.WaitAsync(TimeSpan.FromSeconds(5)), conn3); } catch { }
        }
    }

    /// <summary>驗證連線池飽和且 Worker 1 阻塞於慢速建立期間執行 ClearPool 並關閉使用中連線時，已入列之 OpenAsync 能立即取得釋出的名額建立連線。</summary>
    [TestMethod]
    public async Task Given_RetiredSaturatedPoolWithBlockedCreatorAndQueuedOpenAsync_When_ActiveConnectionClosedAfterClearPool_Then_QueuedOpenAsyncClaimsFreedSlotPromptly()
    {
        // Arrange
        var slowSecondConnGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnAtGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using GatedTcpProxy proxy = StartLiveExpressGatedProxy(
            async index => { if (index == 2) { secondConnAtGate.TrySetResult(); await slowSecondConnGate.Task.ConfigureAwait(false); } },
            out string baseCs);
        string cs = BuildPooledCs(baseCs, maxPoolSize: 2, connectTimeout: 8, appPrefix: "R5RetiredPoolFreedSlot");
        using var conn1 = new SqlConnection(cs);
        conn1.Open();
        WaitHandleDbConnectionPool pool = GetPool(conn1);
        using var conn2 = new SqlConnection(cs);
        Task open2Task = conn2.OpenAsync();
        await secondConnAtGate.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var conn3 = new SqlConnection(cs);
        Task open3Task = conn3.OpenAsync();
        WaitUntilOrThrow(() => GetPendingOpensCount(pool) == 1, "Third request should be queued in _pendingOpens.");

        try
        {
            // Act
            SqlConnection.ClearPool(conn1);
            conn1.Close();
            await open3Task.WaitAsync(TimeSpan.FromSeconds(4));
            using var cmd3 = new SqlCommand("SELECT 53;", conn3);
            int scalar = (int)(await cmd3.ExecuteScalarAsync())!;
            bool open2StillBlocked = !open2Task.IsCompleted;

            // Assert
            Assert.AreEqual(53, scalar);
            Assert.IsTrue(open2StillBlocked, "第 2 條連線仍阻塞於閘門時，第 3 條已入列請求應已透過釋出名額完成開啟。");
        }
        finally
        {
            slowSecondConnGate.TrySetResult();
            try { await open2Task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    #endregion

    #region 4. PutNewObject / TryHandoffToPendingOpen / HandOffOrReturnPoppedConnection（Defect #4）

    /// <summary>驗證連線在外借執行查詢時間超過 Connection Idle Timeout 且有排隊 OpenAsync 時，Close 歸還應先更新 ReturnedTime 並直接交接同一實體連線。</summary>
    [TestMethod]
    public async Task Given_CheckedOutConnectionActiveLongerThanIdleTimeoutWithQueuedOpenAsync_When_Closed_Then_DirectlyHandsOffSameInternalConnection()
    {
        // Arrange
        string cs = BuildPooledCs(OrmTestFixture.ExpressConnectionString, maxPoolSize: 1, connectTimeout: 10, appPrefix: "R5ActiveNotIdleHandoff", idleTimeout: 1);
        using var conn1 = new SqlConnection(cs);
        conn1.Open();
        conn1.Close();
        conn1.Open();
        DbConnectionInternal expectedInner = conn1.InnerConnection;
        WaitHandleDbConnectionPool pool = GetPool(conn1);

        await Task.Delay(1250);
        using var conn2 = new SqlConnection(cs);
        Task open2Task = conn2.OpenAsync();
        WaitUntilOrThrow(() => GetPendingOpensCount(pool) == 1, "Second OpenAsync should queue in _pendingOpens.");

        // Act
        conn1.Close();
        await open2Task.WaitAsync(TimeSpan.FromSeconds(5));
        DbConnectionInternal handedOffInner = conn2.InnerConnection;

        // Assert
        Assert.AreSame(expectedInner, handedOffInner);
    }

    /// <summary>驗證當斷線或閒置過期之無效連線進入 TryHandoffToPendingOpen 時，應立即銷毀該連線並回傳 true，絕不推入 _stackNew。</summary>
    [TestMethod]
    public async Task Given_DeadConnectionEnteringTryHandoffToPendingOpen_When_Evaluated_Then_DestroysDeadConnectionAndLeavesZeroIdleEntries()
    {
        // Arrange
        await using GatedTcpProxy proxy = StartLiveExpressGatedProxy(_ => Task.CompletedTask, out string baseCs);
        string cs = BuildPooledCs(baseCs, maxPoolSize: 2, connectTimeout: 8, appPrefix: "R5DeadHandoffDestroy");
        using var conn = new SqlConnection(cs);
        conn.Open();
        WaitHandleDbConnectionPool pool = GetPool(conn);
        conn.Close();
        var popped = (DbConnectionInternal)s_poolGetFromGeneralPoolMethod.Invoke(pool, null)!;
        popped.ReturnedTime = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        proxy.AbortAllAcceptedClients();
        await Task.Delay(40);

        // Act
        bool handled = (bool)s_poolTryHandoffMethod.Invoke(pool, new object[] { popped })!;

        // Assert
        Assert.IsTrue(handled, "TryHandoffToPendingOpen 應接手銷毀死連線並回傳 true。");
        Assert.AreEqual(0, pool.IdleCount);
        Assert.AreEqual(0, pool.Count);
    }

    /// <summary>驗證 HandOffOrReturnPoppedConnection 因無有效排隊請求而未消費閒置連線時，推回 _stackNew 不得覆寫其原始 ReturnedTime。</summary>
    [TestMethod]
    public void Given_UnconsumedPoppedConnection_When_HandOffOrReturnPoppedConnectionRuns_Then_PreservesOriginalReturnedTime()
    {
        // Arrange
        string cs = BuildPooledCs(OrmTestFixture.ExpressConnectionString, maxPoolSize: 2, connectTimeout: 10, appPrefix: "R5PreserveReturnedTime", idleTimeout: 120);
        using (var seed = new SqlConnection(cs)) { seed.Open(); }
        using var probe = new SqlConnection(cs);
        WaitHandleDbConnectionPool pool = GetPool(probe);
        try
        {
            var popped = (DbConnectionInternal)s_poolGetFromGeneralPoolMethod.Invoke(pool, null)!;
            DateTime historicalReturnedTime = DateTime.UtcNow - TimeSpan.FromSeconds(30);
            popped.ReturnedTime = historicalReturnedTime;

            // Act
            s_poolHandOffOrReturnPoppedMethod.Invoke(pool, new object[] { popped });
            var repopped = (DbConnectionInternal)s_poolGetFromGeneralPoolMethod.Invoke(pool, null)!;
            DateTime observedReturnedTime = repopped.ReturnedTime;

            // Assert
            Assert.AreSame(popped, repopped);
            Assert.AreEqual(historicalReturnedTime, observedReturnedTime);
        }
        finally
        {
            SqlConnection.ClearPool(probe);
        }
    }

    #endregion

    #region 5. SniMarsConnection.CreateMarsSession / SendSynPacket 失敗清理（Defect #5）

    /// <summary>驗證 TLS 模式下 SMUX_SYN 同步傳送失敗回傳 SNI_ERROR 時，CreateMarsSession 會移除 _sessions 項目並將 Handle.Status 標記為 SNI_ERROR。</summary>
    [TestMethod]
    public void Given_TlsLowerHandleFailingSyncSend_When_CreateMarsSessionCalled_Then_MarksStatusErrorAndRemovesSessionId()
    {
        // Arrange
        var expectedErr = new SniError(SniProviders.TCP_PROV, 10054, SniCommon.ConnTerminatedError, "syn-sync-failed");
        var lower = new ConfigurableLowerSniHandle { SimulatedProtocol = SslProtocols.Tls13, SyncSendResult = TdsEnums.SNI_ERROR, ErrorToSetOnSendFailure = expectedErr };
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        var sessions = (Dictionary<int, SniMarsHandle>)s_marsSessionsField.GetValue(marsConn)!;

        // Act
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);

        // Assert
        Assert.AreEqual(TdsEnums.SNI_ERROR, handle.Status);
        Assert.AreEqual(0, sessions.Count);
        Assert.AreSame(expectedErr, SniLoadHandle.LastError);
        Assert.AreEqual(1, lower.ReturnedPacketCount);
    }

    /// <summary>驗證非 TLS 模式下 SMUX_SYN 非同步傳送立即失敗回傳 SNI_ERROR 時，CreateMarsSession 會移除 _sessions 項目並歸還封包。</summary>
    [TestMethod]
    public void Given_PlainLowerHandleFailingImmediateSendAsync_When_CreateMarsSessionCalled_Then_MarksStatusErrorAndRemovesSessionId()
    {
        // Arrange
        var expectedErr = new SniError(SniProviders.NP_PROV, 109, SniCommon.ConnTerminatedError, "syn-async-immediate-failed");
        var lower = new ConfigurableLowerSniHandle { SimulatedProtocol = SslProtocols.None, AsyncSendResult = TdsEnums.SNI_ERROR, ErrorToSetOnSendFailure = expectedErr };
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        var sessions = (Dictionary<int, SniMarsHandle>)s_marsSessionsField.GetValue(marsConn)!;

        // Act
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);

        // Assert
        Assert.AreEqual(TdsEnums.SNI_ERROR, handle.Status);
        Assert.AreEqual(0, sessions.Count);
        Assert.AreSame(expectedErr, SniLoadHandle.LastError);
        Assert.AreEqual(1, lower.ReturnedPacketCount);
    }

    /// <summary>驗證擱置中之非同步 SMUX_SYN 控制封包於完成回呼回報 SNI_ERROR 時，會移除工作階段並將待完成接收與後續傳送標記失敗。</summary>
    [TestMethod]
    public void Given_PendingAsyncSynControlPacket_When_CompletionCallbackFails_Then_RemovesSessionAndFailsPendingReceive()
    {
        // Arrange
        var asyncSendErr = new SniError(SniProviders.TCP_PROV, 10053, SniCommon.ConnTerminatedError, "syn-async-callback-failed");
        var lower = new ConfigurableLowerSniHandle { SimulatedProtocol = SslProtocols.None, AsyncSendResult = TdsEnums.SNI_SUCCESS_IO_PENDING };
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeMarsStateObject(new TdsParser(MARS: false, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        SniPacket pendingSyn = lower.LastPendingAsyncPacket!;
        SniPacket? rxPkt = null;
        _ = handle.ReceiveAsync(ref rxPkt);
        var sessions = (Dictionary<int, SniMarsHandle>)s_marsSessionsField.GetValue(marsConn)!;
        SniPacket followUpSend = handle.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 2);
        followUpSend.AppendData(new byte[] { 1, 2 }, 2);

        try
        {
            // Act
            SniLoadHandle.LastError = asyncSendErr;
            marsConn.HandleSendComplete(pendingSyn, TdsEnums.SNI_ERROR);
            uint subsequentSendStatus = handle.SendAsync(followUpSend);

            // Assert
            Assert.AreEqual(0, sessions.Count);
            Assert.AreEqual(1, stateObj.ReadCapturedErrors.Count);
            Assert.AreSame(asyncSendErr, stateObj.ReadCapturedErrors[0]);
            Assert.AreEqual(TdsEnums.SNI_ERROR, subsequentSendStatus);
            Assert.AreSame(asyncSendErr, SniLoadHandle.LastError);
        }
        finally
        {
            handle.ReturnPacket(followUpSend);
        }
    }

    #endregion

    #region 6. SniProxy.DataSource.InferNamedPipesInformation (local) 正規化（Defect #6）

    /// <summary>驗證 np:(local) 會將 PipeHostName 正規化為 "." 並將 ServerName 設為 "localhost"。</summary>
    [TestMethod]
    public void Given_NamedPipeLocalAlias_When_ParseServerNameCalled_Then_NormalizesPipeHostNameToDot()
    {
        // Arrange
        const string dataSource = "np:(local)";

        // Act
        DataSource? details = DataSource.ParseServerName(dataSource);

        // Assert
        Assert.IsNotNull(details);
        Assert.AreEqual(DataSource.Protocol.NP, details.ResolvedProtocol);
        Assert.AreEqual(".", details.PipeHostName);
        Assert.AreEqual(@"sql\query", details.PipeName);
        Assert.AreEqual("localhost", details.ServerName);
    }

    /// <summary>驗證含前後空白與大寫之 np: (LOCAL) \ SQLEXPRESS 會修剪權杖、正規化 PipeHostName 為 "." 並組合正確具名執行個體管道。</summary>
    [TestMethod]
    public void Given_NamedPipeLocalAliasWithNamedInstanceAndSpaces_When_ParseServerNameCalled_Then_TrimsAndNormalizesPipeHostName()
    {
        // Arrange
        const string dataSource = @"np: (LOCAL) \ SQLEXPRESS ";

        // Act
        DataSource? details = DataSource.ParseServerName(dataSource);

        // Assert
        Assert.IsNotNull(details);
        Assert.AreEqual(DataSource.Protocol.NP, details.ResolvedProtocol);
        Assert.AreEqual(".", details.PipeHostName);
        Assert.AreEqual("sqlexpress", details.InstanceName);
        Assert.AreEqual(@"MSSQL$sqlexpress\sql\query", details.PipeName);
    }

    /// <summary>驗證 UNC 格式 \\(local)\pipe\sql\query 會將 PipeHostName 正規化為 "."。</summary>
    [TestMethod]
    public void Given_UncPipePathWithLocalAlias_When_ParseServerNameCalled_Then_NormalizesPipeHostNameToDot()
    {
        // Arrange
        const string dataSource = @"\\(local)\pipe\sql\query";

        // Act
        DataSource? details = DataSource.ParseServerName(dataSource);

        // Assert
        Assert.IsNotNull(details);
        Assert.AreEqual(DataSource.Protocol.NP, details.ResolvedProtocol);
        Assert.AreEqual(".", details.PipeHostName);
        Assert.AreEqual(@"sql\query", details.PipeName);
    }

    /// <summary>驗證具名執行個體名稱為空白（如 np:(local)\   ）時，ParseServerName 回傳 null 並設定 InvalidConnStringError。</summary>
    [TestMethod]
    public void Given_NamedPipeWithEmptyInstanceName_When_ParseServerNameCalled_Then_ReturnsNullWithInvalidConnStringError()
    {
        // Arrange
        const string invalidDataSource = @"np:(local)\   ";

        // Act
        DataSource? details = DataSource.ParseServerName(invalidDataSource);

        // Assert
        Assert.IsNull(details);
        Assert.AreEqual((uint)SniCommon.InvalidConnStringError, SniLoadHandle.LastError.sniError);
    }

    #endregion

    #region 7. SsrpClient.GetPortByInstanceName 鍵值對解析與通訊埠驗證（Defect #7）

    /// <summary>驗證當 [MC-SQLR] 回應中奇數值欄位（如 ServerName=tcp）為 "tcp" 時，GetPortByInstanceName 僅比對偶數索引鍵名（不區分大小寫）並回傳正確埠號。</summary>
    [TestMethod]
    public void Given_SsrpResponseWithTcpAsServerNameValue_When_GetPortByInstanceNameCalled_Then_MatchesEvenKeyAndReturnsValidPort()
    {
        // Arrange
        byte[] packet = BuildSsrpServerResponse("ServerName;tcp;InstanceName;SQLEXPRESS;IsClustered;No;Version;16.0.1000.6;TCP;51433;np;\\\\tcp\\pipe\\sql\\query;;");
        using UdpClient responder = TryBindLocalSsrpResponderOrInconclusive(packet);

        // Act
        int port = SsrpClient.GetPortByInstanceName("127.0.0.1", "SQLEXPRESS", TimeoutTimer.StartNew(TimeSpan.FromSeconds(3)), false, SqlConnectionIPAddressPreference.UsePlatformDefault);

        // Assert
        Assert.AreEqual(51433, port);
    }

    /// <summary>驗證當 [MC-SQLR] 回應中 tcp 埠號超出 65535 或格式無效時，GetPortByInstanceName 拋出 SocketException 而非 OverflowException 或 FormatException。</summary>
    [TestMethod]
    public void Given_SsrpResponseWithOutOfRangeTcpPort_When_GetPortByInstanceNameCalled_Then_ThrowsSocketException()
    {
        // Arrange
        byte[] packet = BuildSsrpServerResponse("ServerName;HOST1;InstanceName;SQLEXPRESS;IsClustered;No;Version;16.0.1000.6;tcp;70000;;");
        using UdpClient responder = TryBindLocalSsrpResponderOrInconclusive(packet);

        // Act
        Action act = () => SsrpClient.GetPortByInstanceName("127.0.0.1", "SQLEXPRESS", TimeoutTimer.StartNew(TimeSpan.FromSeconds(3)), false, SqlConnectionIPAddressPreference.UsePlatformDefault);

        // Assert
        Assert.ThrowsException<SocketException>(act);
    }

    /// <summary>驗證當 [MC-SQLR] 回應中 tcp 埠號為 0 時，GetPortByInstanceName 拋出 SocketException 而非接受無效埠號 0。</summary>
    [TestMethod]
    public void Given_SsrpResponseWithZeroTcpPort_When_GetPortByInstanceNameCalled_Then_ThrowsSocketException()
    {
        // Arrange
        byte[] packet = BuildSsrpServerResponse("ServerName;HOST1;InstanceName;SQLEXPRESS;IsClustered;No;Version;16.0.1000.6;tcp;0;;");
        using UdpClient responder = TryBindLocalSsrpResponderOrInconclusive(packet);

        // Act
        Action act = () => SsrpClient.GetPortByInstanceName("127.0.0.1", "SQLEXPRESS", TimeoutTimer.StartNew(TimeSpan.FromSeconds(3)), false, SqlConnectionIPAddressPreference.UsePlatformDefault);

        // Assert
        Assert.ThrowsException<SocketException>(act);
    }

    #endregion
}
