// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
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

/// <summary>驗證 SNI、MARS、傳輸層與連線池八項修復（#5、#13、#14、#21、#22、#23、#24、#25）之回歸測試。</summary>
[TestClass]
public sealed class SniMarsTransportAndPoolFixTests
{
    private static readonly FieldInfo s_marsAsyncReceivesField = typeof(SniMarsHandle).GetField("_asyncReceives", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsReceiveHighwaterField = typeof(SniMarsHandle).GetField("_receiveHighwater", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsReceiveHighwaterLastAckField = typeof(SniMarsHandle).GetField("_receiveHighwaterLastAck", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_tcpStreamField = typeof(SniTcpHandle).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_tcpTlsBaseStreamField = typeof(SniTcpHandle).GetField("_tlsBaseStream", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_npStreamField = typeof(SniNpHandle).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_npWin32TransportField = typeof(SniNpHandle).GetField("_win32Transport", BindingFlags.Instance | BindingFlags.NonPublic)!;

    #region 測試輔助型別

    private sealed class TrackingLowerSniHandle : SniHandle
    {
        private readonly Lock _lock = new();
        private readonly Guid _connectionId = Guid.NewGuid();
        private readonly HashSet<SniPacket> _activePackets = new();
        private int _nextPacketId;
        private int _rentedCount;
        private int _returnedCount;

        public SslProtocols SimulatedProtocol { get; set; } = SslProtocols.None;
        public List<SniSmuxFlags> SyncSentFlags { get; } = new();
        public List<SniSmuxFlags> AsyncSentFlags { get; } = new();
        public int RentedPacketCount => Volatile.Read(ref _rentedCount);
        public int ReturnedPacketCount => Volatile.Read(ref _returnedCount);
        public override Guid ConnectionId => _connectionId;
        public override uint Status => TdsEnums.SNI_SUCCESS;
        public override SslProtocols ProtocolVersion => SimulatedProtocol;

        public SniPacket[] SnapshotActivePackets()
        {
            lock (_lock)
            {
                var result = new SniPacket[_activePackets.Count];
                _activePackets.CopyTo(result);
                return result;
            }
        }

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
            lock (_lock) { SyncSentFlags.Add((SniSmuxFlags)packet.RawBuffer[1]); }
            return TdsEnums.SNI_SUCCESS;
        }

        public override uint SendAsync(SniPacket packet)
        {
            lock (_lock) { AsyncSentFlags.Add((SniSmuxFlags)packet.RawBuffer[1]); }
            return TdsEnums.SNI_SUCCESS;
        }

        public override SniPacket RentPacket(int headerSize, int dataSize)
        {
            var packet = new SniPacket(this, Interlocked.Increment(ref _nextPacketId));
            packet.Allocate(headerSize, dataSize);
            Interlocked.Increment(ref _rentedCount);
            lock (_lock) { _activePackets.Add(packet); }
            return packet;
        }

        public override void ReturnPacket(SniPacket packet)
        {
            Interlocked.Increment(ref _returnedCount);
            lock (_lock) { _activePackets.Remove(packet); }
            packet.Release();
        }

#if DEBUG
        public override void KillConnection() { }
#endif
    }

    private sealed class ProbeStateObject : TdsParserStateObject
    {
        private readonly Lock _captureLock = new();
        private readonly TrackingLowerSniHandle _lower;
        private readonly SniPacket? _excludedPacket;

        public ProbeStateObject(TdsParser parser, TrackingLowerSniHandle lower, SniPacket? excludedPacket = null) : base(parser)
        {
            _lower = lower;
            _excludedPacket = excludedPacket;
            _inBuff = new byte[4];
            SniContext = SniContext.Snix_Read;
            _networkPacketTaskSource = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            IncrementPendingCallbacks();
        }

        public bool ThrowOnGetData { get; set; }
        public List<SniPacket[]> ActivePacketsPerNotification { get; } = new();
        public List<SniError?> CapturedErrors { get; } = new();

        public void ArmAdditionalPendingCallbacks(int extraCount)
        {
            for (int i = 0; i < extraCount; i++)
            {
                IncrementPendingCallbacks();
            }
        }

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
        internal override void SetPacketData(PacketHandle packet, byte[] buffer, int bytesUsed) { }
        protected override bool CheckPacket(PacketHandle packet, TaskCompletionSource<object> source) => true;
        internal override void Dispose() { }
        internal override bool IsFailedHandle() => false;
        internal override bool IsPacketEmpty(PacketHandle readPacket) => false;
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

        protected override uint SniPacketGetData(PacketHandle packet, byte[] _inBuff, ref uint dataSize)
        {
            if (ThrowOnGetData)
            {
                throw new InvalidOperationException("simulated-callback-failure");
            }
            dataSize = 0;
            return TdsEnums.SNI_SUCCESS;
        }

        internal override void CreatePhysicalSNIHandle(string serverName, TimeoutTimer timeout, out byte[] instanceName, out ResolvedServerSpn resolvedSpn, bool flushCache, bool async, bool fParallel, TransparentNetworkResolutionState transparentNetworkResolutionState, int totalTimeout, SqlConnectionIPAddressPreference iPAddressPreference, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo, string serverSPN, bool isIntegratedSecurity, bool tlsFirst, string hostNameInCertificate, string serverCertificateFilename)
        {
            instanceName = Array.Empty<byte>();
            resolvedSpn = default;
        }

        protected override void FreeGcHandle(int remaining, bool release)
        {
            SniPacket[] active = _lower.SnapshotActivePackets();
            var filtered = new List<SniPacket>(active.Length);
            for (int i = 0; i < active.Length; i++)
            {
                if (!ReferenceEquals(active[i], _excludedPacket))
                {
                    filtered.Add(active[i]);
                }
            }

            lock (_captureLock)
            {
                ActivePacketsPerNotification.Add(filtered.ToArray());
                CapturedErrors.Add(SniLoadHandle.LastError);
            }
            _networkPacketTaskSource = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override void RemovePacketFromPendingList(PacketHandle pointer) { }
    }

    private sealed class EofStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingDirectCallback : ISniDirectCallback
    {
        private readonly TaskCompletionSource<(int BytesRead, uint Error)> _readTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<(int BytesRead, uint Error)> ReadCompleted => _readTcs.Task;
        public void OnDirectReadComplete(byte[] buffer, int bytesRead, uint error) => _readTcs.TrySetResult((bytesRead, error));
        public void OnDirectWriteComplete(byte[] buffer, uint error) { }
    }

    private sealed class InspectableTimer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private long _remainingMs;
        private int _fireCount;

        public InspectableTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            DueTime = dueTime;
            Period = period;
            _remainingMs = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : (long)dueTime.TotalMilliseconds;
        }

        public TimeSpan DueTime { get; }
        public TimeSpan Period { get; }
        public bool IsDisposed { get; private set; }
        public int FireCount => Volatile.Read(ref _fireCount);

        public void AdvanceBy(TimeSpan delta)
        {
            if (IsDisposed || _remainingMs == long.MaxValue)
            {
                return;
            }

            long remaining = _remainingMs - (long)delta.TotalMilliseconds;
            if (Period == Timeout.InfiniteTimeSpan)
            {
                if (remaining <= 0)
                {
                    _remainingMs = long.MaxValue;
                    Interlocked.Increment(ref _fireCount);
                    _callback(_state);
                }
                else
                {
                    _remainingMs = remaining;
                }
                return;
            }

            long periodMs = Math.Max(1L, (long)Period.TotalMilliseconds);
            while (!IsDisposed && remaining <= 0)
            {
                Interlocked.Increment(ref _fireCount);
                _callback(_state);
                remaining += periodMs;
            }
            _remainingMs = remaining;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => !IsDisposed;
        public void Dispose() => IsDisposed = true;
        public ValueTask DisposeAsync() { IsDisposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class InspectableTimeProvider : TimeProvider
    {
        public List<InspectableTimer> CreatedTimers { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new InspectableTimer(callback, state, dueTime, period);
            CreatedTimers.Add(timer);
            return timer;
        }

        public void AdvanceAll(TimeSpan step, int steps)
        {
            for (int s = 0; s < steps; s++)
            {
                InspectableTimer[] snapshot = CreatedTimers.ToArray();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    snapshot[i].AdvanceBy(step);
                }
            }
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

    private static (SniTcpHandle Client, Socket Server) CreateLoopbackTcpHandlePair()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            SQLDNSInfo dnsInfo = null!;
            var client = new SniTcpHandle(
                "127.0.0.1",
                port,
                TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)),
                parallel: false,
                SqlConnectionIPAddressPreference.IPv4First,
                string.Empty,
                ref dnsInfo,
                tlsFirst: false,
                hostNameInCertificate: string.Empty,
                serverCertificateFilename: string.Empty);
            Socket server = acceptTask.GetAwaiter().GetResult();
            server.NoDelay = true;
            return (client, server);
        }
        finally
        {
            listener.Stop();
        }
    }

    [SupportedOSPlatform("windows")]
    private static (NamedPipeServerStream Server, Win32OverlappedPipeTransport Client) CreateLoopbackWin32PipePair()
    {
        string pipeName = "MorionSniFix_" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task acceptTask = server.WaitForConnectionAsync();
        bool connected = Win32OverlappedPipeTransport.TryConnect(".", pipeName, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), Guid.NewGuid(), out Win32OverlappedPipeTransport? client, out Exception? ex);
        Assert.IsTrue(connected, ex?.Message ?? "Win32OverlappedPipeTransport.TryConnect failed.");
        Assert.IsNotNull(client);
        acceptTask.GetAwaiter().GetResult();
        return (server, client);
    }

    [SupportedOSPlatform("windows")]
    private static (NamedPipeServerStream Server, SniNpHandle Client) CreateLoopbackNpHandlePair()
    {
        string pipeName = "MorionSniNpFix_" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task acceptTask = server.WaitForConnectionAsync();
        var client = new SniNpHandle(".", pipeName, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), tlsFirst: false, string.Empty, string.Empty);
        acceptTask.GetAwaiter().GetResult();
        return (server, client);
    }

    #endregion

    #region Defect #5: MARS SendAckIfNecessary 於回呼例外時仍須執行

    /// <summary>驗證 HandleReceiveComplete 的 ReadAsyncCallback 拋出例外時，finally 仍會歸還封包並呼叫 SendAckIfNecessary 送出 SMUX_ACK。</summary>
    [TestMethod]
    public void Given_CallbackThrowsInHandleReceiveComplete_When_DeliveringAsyncPacket_Then_ReturnsPacketAndSendsSmuxAck()
    {
        // Arrange
        var lower = new TrackingLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeStateObject(new TdsParser(MARS: true, fAsynchronous: true), lower) { ThrowOnGetData = true };
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsAsyncReceivesField.SetValue(handle, 1);
            s_marsReceiveHighwaterLastAckField.SetValue(handle, 0u);
            s_marsReceiveHighwaterField.SetValue(handle, 8u);
            lower.AsyncSentFlags.Clear();
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);
            int returnedBefore = lower.ReturnedPacketCount;

            // Act
            Action act = () => handle.HandleReceiveComplete(inbound, highwater: 4u);

            // Assert
            Assert.ThrowsException<InvalidOperationException>(act);
            Assert.IsTrue(inbound.IsInvalid, "封包必須於 finally 歸還。");
            Assert.IsTrue(lower.ReturnedPacketCount > returnedBefore);
            CollectionAssert.Contains(lower.AsyncSentFlags, SniSmuxFlags.SMUX_ACK);
            Assert.AreEqual(9u, (uint)s_marsReceiveHighwaterLastAckField.GetValue(handle)!);
        }
        finally { handle.Dispose(); }
    }

    /// <summary>驗證 HandleReceiveDirectSlice 的 ReadAsyncSliceCallback 拋出例外時，finally 仍會呼叫 SendAckIfNecessary 送出 SMUX_ACK。</summary>
    [TestMethod]
    public void Given_CallbackThrowsInHandleReceiveDirectSlice_When_SliceExceedsBuffer_Then_StillSendsSmuxAck()
    {
        // Arrange
        var lower = new TrackingLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeStateObject(new TdsParser(MARS: true, fAsynchronous: true), lower);
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsAsyncReceivesField.SetValue(handle, 1);
            s_marsReceiveHighwaterLastAckField.SetValue(handle, 0u);
            s_marsReceiveHighwaterField.SetValue(handle, 8u);
            lower.AsyncSentFlags.Clear();
            byte[] oversizedSlice = new byte[16];

            // Act
            Action act = () => handle.HandleReceiveDirectSlice(oversizedSlice, 0, oversizedSlice.Length, highwater: 4u);

            // Assert
            Assert.ThrowsException<ArgumentOutOfRangeException>(act);
            CollectionAssert.Contains(lower.AsyncSentFlags, SniSmuxFlags.SMUX_ACK);
            Assert.AreEqual(9u, (uint)s_marsReceiveHighwaterLastAckField.GetValue(handle)!);
        }
        finally { handle.Dispose(); }
    }

    #endregion

    #region Defect #13: HandleReceiveError 改採 FailPendingAsyncReceives 配置獨立零位元組封包

    /// <summary>驗證 HandleReceiveError 通知多筆等待中的非同步讀取時，每筆回呼皆配置獨立零位元組封包並歸還，且不釋放共用 demuxer 封包。</summary>
    [TestMethod]
    public void Given_TwoPendingAsyncReceives_When_HandleReceiveError_Then_RentsAndReturnsDistinctEmptyPacketsWithoutReleasingSharedPacket()
    {
        // Arrange
        var lower = new TrackingLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        SniPacket sharedPacket = lower.RentPacket(headerSize: 0, dataSize: 4);
        var stateObj = new ProbeStateObject(new TdsParser(MARS: true, fAsynchronous: true), lower, excludedPacket: sharedPacket);
        stateObj.ArmAdditionalPendingCallbacks(1);
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsAsyncReceivesField.SetValue(handle, 2);
            int rentedBefore = lower.RentedPacketCount;
            int returnedBefore = lower.ReturnedPacketCount;
            SniLoadHandle.LastError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);

            // Act
            handle.HandleReceiveError(sharedPacket);

            // Assert
            Assert.IsFalse(sharedPacket.IsInvalid, "共用 demuxer 封包必須保留給呼叫端歸還。");
            Assert.AreEqual(2, stateObj.ActivePacketsPerNotification.Count);
            Assert.AreEqual(1, stateObj.ActivePacketsPerNotification[0].Length);
            Assert.AreEqual(1, stateObj.ActivePacketsPerNotification[1].Length);
            Assert.AreNotSame(sharedPacket, stateObj.ActivePacketsPerNotification[0][0]);
            Assert.AreNotSame(sharedPacket, stateObj.ActivePacketsPerNotification[1][0]);
            Assert.AreNotSame(stateObj.ActivePacketsPerNotification[0][0], stateObj.ActivePacketsPerNotification[1][0]);
            Assert.AreEqual(rentedBefore + 2, lower.RentedPacketCount);
            Assert.AreEqual(returnedBefore + 2, lower.ReturnedPacketCount);
        }
        finally
        {
            handle.Dispose();
            lower.ReturnPacket(sharedPacket);
        }
    }

    /// <summary>驗證無等待中的非同步讀取時，HandleReceiveError 不額外租借封包且不釋放共用 demuxer 封包。</summary>
    [TestMethod]
    public void Given_ZeroPendingAsyncReceives_When_HandleReceiveError_Then_RentsNoErrorPacketsAndPreservesSharedPacket()
    {
        // Arrange
        var lower = new TrackingLowerSniHandle();
        var marsConn = new SniMarsConnection(lower);
        SniPacket sharedPacket = lower.RentPacket(headerSize: 0, dataSize: 4);
        var stateObj = new ProbeStateObject(new TdsParser(MARS: true, fAsynchronous: true), lower, excludedPacket: sharedPacket);
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsAsyncReceivesField.SetValue(handle, 0);
            int rentedBefore = lower.RentedPacketCount;
            int returnedBefore = lower.ReturnedPacketCount;

            // Act
            handle.HandleReceiveError(sharedPacket);

            // Assert
            Assert.IsFalse(sharedPacket.IsInvalid);
            Assert.AreEqual(rentedBefore, lower.RentedPacketCount);
            Assert.AreEqual(returnedBefore, lower.ReturnedPacketCount);
        }
        finally
        {
            handle.Dispose();
            lower.ReturnPacket(sharedPacket);
        }
    }

    #endregion

    #region Defect #22 (已改採非阻塞 SendAsync): SendAckIfNecessary 於 TLS 連線仍使用 SendAsync

    /// <summary>驗證 TLS 連線下 SendAckIfNecessary 使用非阻塞 SendAsync 送出 SMUX_ACK，避免阻塞 MARS demuxer 讀取執行緒。</summary>
    [TestMethod]
    public void Given_TlsMarsSession_When_AckThresholdExceeded_Then_UsesNonBlockingSendAsyncForSmuxAck()
    {
        // Arrange
        var lower = new TrackingLowerSniHandle { SimulatedProtocol = SslProtocols.Tls12 };
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeStateObject(new TdsParser(MARS: true, fAsynchronous: true), lower);
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        try
        {
            s_marsAsyncReceivesField.SetValue(handle, 1);
            s_marsReceiveHighwaterLastAckField.SetValue(handle, 0u);
            s_marsReceiveHighwaterField.SetValue(handle, 8u);
            lower.SyncSentFlags.Clear();
            lower.AsyncSentFlags.Clear();
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);

            // Act
            handle.HandleReceiveComplete(inbound, highwater: 4u);

            // Assert
            CollectionAssert.Contains(lower.AsyncSentFlags, SniSmuxFlags.SMUX_ACK);
            CollectionAssert.DoesNotContain(lower.SyncSentFlags, SniSmuxFlags.SMUX_ACK);
        }
        finally { handle.Dispose(); }
    }

    #endregion

    #region Defect #14: 同步 EOF 不得回報陳舊 Win32Exception

    /// <summary>驗證 SocketDirectTransport.ReceiveDirect 遇到對端乾淨關閉（EOF）時回報 TCP_PROV ConnTerminatedError 與 SNI_ERROR_2。</summary>
    [TestMethod]
    public void Given_ClosedPeerSocket_When_SocketDirectTransportReceiveDirect_Then_ReportsConnTerminatedError()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using var _ = server;
        using var transport = new SocketDirectTransport(client);
        server.Shutdown(SocketShutdown.Send);
        byte[] buffer = new byte[16];

        // Act
        uint status = transport.ReceiveDirect(buffer, buffer.Length, timeoutInMilliseconds: 2000, out int bytesRead);
        SniError error = SniLoadHandle.LastError;
        client.Dispose();

        // Assert
        Assert.AreEqual(TdsEnums.SNI_ERROR, status);
        Assert.AreEqual(0, bytesRead);
        Assert.AreEqual(SniProviders.TCP_PROV, error.provider);
        Assert.AreEqual((uint)SniCommon.ConnTerminatedError, error.sniError);
        Assert.AreEqual(Strings.SNI_ERROR_2, error.errorMessage);
    }

    /// <summary>驗證 SocketDirectTransport.ReceiveDirect 收到資料時回傳 SNI_SUCCESS 與正確位元組數（正面測試）。</summary>
    [TestMethod]
    public void Given_PeerSendsData_When_SocketDirectTransportReceiveDirect_Then_ReturnsSuccessAndPayload()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using var _ = server;
        using var transport = new SocketDirectTransport(client);
        byte[] payload = { 0x10, 0x20, 0x30, 0x40 };
        server.Send(payload);
        byte[] buffer = new byte[16];

        // Act
        uint status = transport.ReceiveDirect(buffer, buffer.Length, timeoutInMilliseconds: 2000, out int bytesRead);
        client.Dispose();

        // Assert
        Assert.AreEqual(TdsEnums.SNI_SUCCESS, status);
        Assert.AreEqual(payload.Length, bytesRead);
        CollectionAssert.AreEqual(payload, buffer[..bytesRead]);
    }

    /// <summary>驗證 SniTcpHandle.ReceiveDirect 於非 Direct 串流路徑遭遇 EOF 時回報 TCP_PROV ConnTerminatedError。</summary>
    [TestMethod]
    public void Given_ClosedPeerStream_When_SniTcpHandleReceiveDirect_Then_ReportsConnTerminatedError()
    {
        // Arrange
        (SniTcpHandle client, Socket server) = CreateLoopbackTcpHandlePair();
        using (server)
        try
        {
            s_tcpStreamField.SetValue(client, s_tcpTlsBaseStreamField.GetValue(client));
            server.Shutdown(SocketShutdown.Send);
            byte[] buffer = new byte[16];

            // Act
            uint status = client.ReceiveDirect(buffer, timeoutInMilliseconds: 2000, out int bytesRead);
            SniError error = SniLoadHandle.LastError;

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual(SniProviders.TCP_PROV, error.provider);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, error.sniError);
            Assert.AreEqual(Strings.SNI_ERROR_2, error.errorMessage);
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>驗證 SniTcpHandle.Receive 遭遇 EOF 時回報 TCP_PROV ConnTerminatedError 並歸還封包。</summary>
    [TestMethod]
    public void Given_ClosedPeerSocket_When_SniTcpHandleReceive_Then_ReportsConnTerminatedError()
    {
        // Arrange
        (SniTcpHandle client, Socket server) = CreateLoopbackTcpHandlePair();
        using (server)
        try
        {
            server.Shutdown(SocketShutdown.Send);

            // Act
            uint status = client.Receive(out SniPacket? packet, timeoutInMilliseconds: 2000);
            SniError error = SniLoadHandle.LastError;

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.IsNull(packet);
            Assert.AreEqual(SniProviders.TCP_PROV, error.provider);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, error.sniError);
            Assert.AreEqual(Strings.SNI_ERROR_2, error.errorMessage);
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>驗證 SniNpHandle.ReceiveDirect 與 Receive 於串流 EOF 時回報 NP_PROV ConnTerminatedError。</summary>
    [TestMethod]
    public void Given_EofNamedPipeStream_When_SniNpHandleReceiveDirect_Then_ReportsConnTerminatedError()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Named pipe test requires Windows."); return; }

        // Arrange
        (NamedPipeServerStream server, SniNpHandle client) = CreateLoopbackNpHandlePair();
        using (server)
        using (var eofStream = new EofStream())
        try
        {
            using var originalTransport = (Win32OverlappedPipeTransport?)s_npWin32TransportField.GetValue(client);
            s_npWin32TransportField.SetValue(client, null);
            s_npStreamField.SetValue(client, eofStream);
            byte[] buffer = new byte[16];

            // Act
            uint status = client.ReceiveDirect(buffer, timeoutInMilliseconds: 2000, out int bytesRead);
            SniError error = SniLoadHandle.LastError;

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual(SniProviders.NP_PROV, error.provider);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, error.sniError);
            Assert.AreEqual(Strings.SNI_ERROR_2, error.errorMessage);
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>驗證 SniNpHandle.Receive 於管道對端關閉（EOF）時回報 NP_PROV ConnTerminatedError。</summary>
    [TestMethod]
    public void Given_DisconnectedPipeServer_When_SniNpHandleReceive_Then_ReportsConnTerminatedError()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Named pipe test requires Windows."); return; }

        // Arrange
        (NamedPipeServerStream server, SniNpHandle client) = CreateLoopbackNpHandlePair();
        try
        {
            server.Dispose();

            // Act
            uint status = client.Receive(out SniPacket? packet, timeout: 2000);
            SniError error = SniLoadHandle.LastError;

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.IsNull(packet);
            Assert.AreEqual(SniProviders.NP_PROV, error.provider);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, error.sniError);
            Assert.AreEqual(Strings.SNI_ERROR_2, error.errorMessage);
        }
        finally
        {
            client.Dispose();
        }
    }

    #endregion

    #region Defect #21 & #23: Win32OverlappedPipeTransport 緩衝區邊界與 TryConnect 診斷

    /// <summary>驗證 Win32OverlappedPipeTransport.ReceiveAsyncDirect 拒絕 destination.Length 小於 maxRead 之呼叫。</summary>
    [TestMethod]
    public void Given_DestinationShorterThanMaxRead_When_ReceiveAsyncDirect_Then_ReturnsSniError()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32 pipe test requires Windows."); return; }

        // Arrange
        (NamedPipeServerStream server, Win32OverlappedPipeTransport client) = CreateLoopbackWin32PipePair();
        using (server)
        using (client)
        {
            byte[] smallBuffer = new byte[4];
            var callback = new RecordingDirectCallback();

            // Act
            uint status = client.ReceiveAsyncDirect(smallBuffer, maxRead: 8, callback, Guid.NewGuid(), out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, SniLoadHandle.LastError.sniError);
        }
    }

    /// <summary>驗證 Win32OverlappedPipeTransport.ReceiveAsyncDirect 拒絕 maxRead 小於等於 0 之呼叫。</summary>
    [TestMethod]
    public void Given_NonPositiveMaxRead_When_ReceiveAsyncDirect_Then_ReturnsSniError()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32 pipe test requires Windows."); return; }

        // Arrange
        (NamedPipeServerStream server, Win32OverlappedPipeTransport client) = CreateLoopbackWin32PipePair();
        using (server)
        using (client)
        {
            byte[] buffer = new byte[8];
            var callback = new RecordingDirectCallback();

            // Act
            uint status = client.ReceiveAsyncDirect(buffer, maxRead: 0, callback, Guid.NewGuid(), out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, SniLoadHandle.LastError.sniError);
        }
    }

    /// <summary>驗證 Win32OverlappedPipeTransport.ReceiveAsyncDirect 拒絕 null 目標緩衝區。</summary>
    [TestMethod]
    public void Given_NullDestination_When_ReceiveAsyncDirect_Then_ReturnsSniError()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32 pipe test requires Windows."); return; }

        // Arrange
        (NamedPipeServerStream server, Win32OverlappedPipeTransport client) = CreateLoopbackWin32PipePair();
        using (server)
        using (client)
        {
            var callback = new RecordingDirectCallback();

            // Act
            uint status = client.ReceiveAsyncDirect(null!, maxRead: 4, callback, Guid.NewGuid(), out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, SniLoadHandle.LastError.sniError);
        }
    }

    /// <summary>驗證 Win32OverlappedPipeTransport.ReceiveAsyncDirect 於緩衝區充足且伺服器寫入資料時可成功接收（正面測試）。</summary>
    [TestMethod]
    public async Task Given_ValidBufferAndServerPayload_When_ReceiveAsyncDirect_Then_ReceivesExpectedBytes()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32 pipe test requires Windows."); return; }

        // Arrange
        (NamedPipeServerStream server, Win32OverlappedPipeTransport client) = CreateLoopbackWin32PipePair();
        using (server)
        using (client)
        {
            byte[] payload = { 0xA1, 0xB2, 0xC3, 0xD4 };
            byte[] buffer = new byte[8];
            var callback = new RecordingDirectCallback();

            // Act
            uint status = client.ReceiveAsyncDirect(buffer, maxRead: payload.Length, callback, Guid.NewGuid(), out int syncBytesRead);
            await server.WriteAsync(payload);
            int actualBytes = status == TdsEnums.SNI_SUCCESS
                ? syncBytesRead
                : (await callback.ReadCompleted.WaitAsync(TimeSpan.FromSeconds(5))).BytesRead;

            // Assert
            Assert.AreEqual(payload.Length, actualBytes);
            CollectionAssert.AreEqual(payload, buffer[..actualBytes]);
        }
    }

    /// <summary>驗證 Win32OverlappedPipeTransport.TryConnect 連接不存在之管道時回傳 false 且提供例外資訊。</summary>
    [TestMethod]
    public void Given_NonExistentPipeName_When_TryConnect_Then_ReturnsFalseWithException()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Win32 pipe test requires Windows."); return; }

        // Arrange
        string missingPipe = "MorionMissingPipe_" + Guid.NewGuid().ToString("N");

        // Act
        bool connected = Win32OverlappedPipeTransport.TryConnect(".", missingPipe, TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(150)), Guid.NewGuid(), out Win32OverlappedPipeTransport? transport, out Exception? connectException);

        // Assert
        Assert.IsFalse(connected);
        Assert.IsNull(transport);
        Assert.IsNotNull(connectException);
    }

    #endregion

    #region Defect #24: LocalDB INVALID_CONFIG 錯誤碼與執行個體名稱解析

    /// <summary>驗證 LocalDB 對應 INVALID_CONFIG 錯誤狀態回傳正確之錯誤碼與錯誤訊息。</summary>
    [TestMethod]
    public void Given_InvalidConfigState_When_MappingLocalDbError_Then_ReturnsInvalidConfigCodeAndMessage()
    {
        // Arrange
        LocalDB.LocalDBErrorState state = LocalDB.LocalDBErrorState.INVALID_CONFIG;

        // Act
        uint code = LocalDB.MapLocalDBErrorStateToCode(state);
        string message = LocalDB.MapLocalDBErrorStateToErrorMessage(state);

        // Assert
        Assert.AreEqual((uint)SniCommon.LocalDBInvalidConfig, code);
        Assert.AreEqual(Strings.SNI_ERROR_53, message);
    }

    /// <summary>驗證 LocalDB.GetLocalDbInstanceNameFromServerName 對空執行個體名稱回傳 null（反面邊界）。</summary>
    [TestMethod]
    public void Given_EmptyLocalDbServerName_When_GetLocalDbInstanceNameFromServerName_Then_ReturnsNull()
    {
        // Arrange
        string serverName = @"(localdb)\";

        // Act
        string? instanceName = LocalDB.GetLocalDbInstanceNameFromServerName(serverName);

        // Assert
        Assert.IsNull(instanceName);
    }

    #endregion

    #region Defect #25: BlockingPeriodErrorState 單次計時器（Period = Timeout.InfiniteTimeSpan）

    /// <summary>驗證 BlockingPeriodErrorState 建立之退出計時器週期為 Timeout.InfiniteTimeSpan，前進 10 倍退避時間僅觸發一次。</summary>
    [TestMethod]
    public void Given_BlockingPeriodEntered_When_TimeProviderAdvancesTenFold_Then_TimerPeriodIsInfiniteAndFiresOnce()
    {
        // Arrange
        using var errorEvent = new ManualResetEvent(false);
        var timeProvider = new InspectableTimeProvider();
        using var state = new BlockingPeriodErrorState(ownerPoolId: 10, errorEvent, timeProvider);
        state.Enter(new InvalidOperationException("transient-failure"));
        InspectableTimer timer = timeProvider.CreatedTimers[0];

        // Act
        timeProvider.AdvanceAll(TimeSpan.FromSeconds(5), steps: 10);

        // Assert
        Assert.AreEqual(TimeSpan.FromSeconds(5), timer.DueTime);
        Assert.AreEqual(Timeout.InfiniteTimeSpan, timer.Period);
        Assert.AreEqual(1, timer.FireCount);
        Assert.IsFalse(state.HasError);
        Assert.IsTrue(timer.IsDisposed);
    }

    /// <summary>驗證連續進入阻斷期時退避延遲倍增，但計時器週期仍維持 Timeout.InfiniteTimeSpan。</summary>
    [TestMethod]
    public void Given_ConsecutiveEnterCalls_When_SecondTimerCreated_Then_DueTimeDoublesAndPeriodRemainsInfinite()
    {
        // Arrange
        using var errorEvent = new ManualResetEvent(false);
        var timeProvider = new InspectableTimeProvider();
        using var state = new BlockingPeriodErrorState(ownerPoolId: 11, errorEvent, timeProvider);
        state.Enter(new InvalidOperationException("failure-1"));

        // Act
        state.Enter(new InvalidOperationException("failure-2"));
        InspectableTimer secondTimer = timeProvider.CreatedTimers[1];

        // Assert
        Assert.AreEqual(TimeSpan.FromSeconds(10), secondTimer.DueTime);
        Assert.AreEqual(Timeout.InfiniteTimeSpan, secondTimer.Period);
    }

    #endregion
}
