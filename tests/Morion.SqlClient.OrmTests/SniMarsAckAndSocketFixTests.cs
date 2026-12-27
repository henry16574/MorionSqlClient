// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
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
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>驗證 SNI MARS SMUX_ACK 封包歸還、TLS 非阻塞傳送、錯誤保存與 SocketDirectTransport 邊界檢查（#9、#10、#14、#15）之回歸測試。</summary>
[TestClass]
public sealed class SniMarsAckAndSocketFixTests
{
    private static readonly FieldInfo s_marsAsyncReceivesField = typeof(SniMarsHandle).GetField("_asyncReceives", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsReceiveHighwaterField = typeof(SniMarsHandle).GetField("_receiveHighwater", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsReceiveHighwaterLastAckField = typeof(SniMarsHandle).GetField("_receiveHighwaterLastAck", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsSendHighwaterField = typeof(SniMarsHandle).GetField("_sendHighwater", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsSequenceNumberField = typeof(SniMarsHandle).GetField("_sequenceNumber", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_marsConnectionErrorField = typeof(SniMarsHandle).GetField("_connectionError", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_sdtRefCountField = typeof(SocketDirectTransport).GetField("_refCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_sdtReadDestField = typeof(SocketDirectTransport).GetField("_readDest", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_sdtReadCallbackField = typeof(SocketDirectTransport).GetField("_readCallback", BindingFlags.Instance | BindingFlags.NonPublic)!;

    #region 測試輔助型別

    private sealed class ConfigurableLowerSniHandle : SniHandle
    {
        private readonly Lock _lock = new();
        private readonly Guid _connectionId = Guid.NewGuid();
        private readonly HashSet<SniPacket> _activePackets = new();
        private int _nextPacketId;
        private int _rentedCount;
        private int _returnedCount;

        public SslProtocols SimulatedProtocol { get; set; } = SslProtocols.None;
        public uint SendAsyncResult { get; set; } = TdsEnums.SNI_SUCCESS;
        public bool ThrowOnSmuxAckSendAsync { get; set; }
        public bool ThrowOnSyncSend { get; set; }
        public SniPacket? LastAsyncPacket { get; private set; }
        public List<SniSmuxFlags> SyncSentFlags { get; } = new();
        public List<SniSmuxFlags> AsyncSentFlags { get; } = new();
        public int RentedPacketCount => Volatile.Read(ref _rentedCount);
        public int ReturnedPacketCount => Volatile.Read(ref _returnedCount);

        public int ActivePacketCount
        {
            get
            {
                lock (_lock)
                {
                    return _activePackets.Count;
                }
            }
        }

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
            if (ThrowOnSyncSend)
            {
                throw new InvalidOperationException("simulated-sync-send-failure");
            }

            lock (_lock)
            {
                SyncSentFlags.Add((SniSmuxFlags)packet.RawBuffer[1]);
            }

            return TdsEnums.SNI_SUCCESS;
        }

        public override uint SendAsync(SniPacket packet)
        {
            var flags = (SniSmuxFlags)packet.RawBuffer[1];
            lock (_lock)
            {
                AsyncSentFlags.Add(flags);
                LastAsyncPacket = packet;
            }

            if (ThrowOnSmuxAckSendAsync && flags == SniSmuxFlags.SMUX_ACK)
            {
                throw new InvalidOperationException("simulated-ack-sendasync-failure");
            }

            return SendAsyncResult;
        }

        public override SniPacket RentPacket(int headerSize, int dataSize)
        {
            var packet = new SniPacket(this, Interlocked.Increment(ref _nextPacketId));
            packet.Allocate(headerSize, dataSize);
            Interlocked.Increment(ref _rentedCount);
            lock (_lock)
            {
                _activePackets.Add(packet);
            }

            return packet;
        }

        public override void ReturnPacket(SniPacket packet)
        {
            Interlocked.Increment(ref _returnedCount);
            lock (_lock)
            {
                _activePackets.Remove(packet);
            }

            packet.Release();
        }

#if DEBUG
        public override void KillConnection() { }
#endif
    }

    private sealed class ProbeStateObject : TdsParserStateObject
    {
        private readonly Lock _captureLock = new();

        public ProbeStateObject(TdsParser parser) : base(parser)
        {
            _inBuff = new byte[4];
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
            lock (_captureLock)
            {
                ReadCapturedErrors.Add(SniLoadHandle.LastError);
            }

            _networkPacketTaskSource = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override void RemovePacketFromPendingList(PacketHandle pointer)
        {
            lock (_captureLock)
            {
                WriteCapturedErrors.Add(SniLoadHandle.LastError);
            }
        }
    }

    private sealed class RecordingDirectCallback : ISniDirectCallback
    {
        private readonly TaskCompletionSource<(int BytesRead, uint Error)> _readTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<(int BytesRead, uint Error)> ReadCompleted => _readTcs.Task;
        public void OnDirectReadComplete(byte[] buffer, int bytesRead, uint error) => _readTcs.TrySetResult((bytesRead, error));
        public void OnDirectWriteComplete(byte[] buffer, uint error) { }
    }

    private static (SniMarsHandle Handle, ConfigurableLowerSniHandle Lower, ProbeStateObject StateObj) CreateMarsSession(SslProtocols protocol = SslProtocols.None)
    {
        var lower = new ConfigurableLowerSniHandle { SimulatedProtocol = protocol };
        var marsConn = new SniMarsConnection(lower);
        var stateObj = new ProbeStateObject(new TdsParser(MARS: true, fAsynchronous: true));
        SniMarsHandle handle = marsConn.CreateMarsSession(stateObj, async: true);
        return (handle, lower, stateObj);
    }

    private static void ArmAckThresholdExceeded(SniMarsHandle handle)
    {
        s_marsAsyncReceivesField.SetValue(handle, 1);
        s_marsReceiveHighwaterLastAckField.SetValue(handle, 0u);
        s_marsReceiveHighwaterField.SetValue(handle, 8u);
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

    #endregion

    #region Defect #9: SendAckIfNecessary 例外與完成路徑不洩漏 ACK 封包

    /// <summary>驗證 SendAckIfNecessary 呼叫 SendAsync 拋出例外時，finally 仍在鎖外歸還 ACK 封包而不洩漏。</summary>
    [TestMethod]
    public void Given_SendAsyncThrows_When_SendAckIfNecessary_Then_ReturnsAckPacketToPoolWithoutLeak()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, _) = CreateMarsSession();
        try
        {
            ArmAckThresholdExceeded(handle);
            lower.ThrowOnSmuxAckSendAsync = true;
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);

            // Act
            Action act = () => handle.HandleReceiveComplete(inbound, highwater: 4u);

            // Assert
            Assert.ThrowsException<InvalidOperationException>(act);
            Assert.AreEqual(0, lower.ActivePacketCount, "ACK 封包必須於 finally 歸還至封包池。");
            Assert.AreEqual(lower.RentedPacketCount, lower.ReturnedPacketCount);
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>驗證 SendAckIfNecessary 的 SendAsync 同步成功時，會立即歸還 ACK 封包且不設定連線錯誤。</summary>
    [TestMethod]
    public void Given_SendAsyncSucceedsSynchronously_When_SendAckIfNecessary_Then_ReturnsAckPacketAndKeepsConnectionHealthy()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, _) = CreateMarsSession();
        try
        {
            ArmAckThresholdExceeded(handle);
            lower.SendAsyncResult = TdsEnums.SNI_SUCCESS;
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);

            // Act
            handle.HandleReceiveComplete(inbound, highwater: 4u);

            // Assert
            Assert.AreEqual(0, lower.ActivePacketCount);
            Assert.AreEqual(lower.RentedPacketCount, lower.ReturnedPacketCount);
            Assert.IsNull(s_marsConnectionErrorField.GetValue(handle));
            CollectionAssert.Contains(lower.AsyncSentFlags, SniSmuxFlags.SMUX_ACK);
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>驗證 SendAckIfNecessary 的 SendAsync 回傳 IO_PENDING 時，ACK 封包維持借出直到非同步回呼歸還。</summary>
    [TestMethod]
    public void Given_SendAsyncReturnsIoPending_When_SendAckIfNecessary_Then_KeepsAckPacketUntilCallbackReturnsIt()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, _) = CreateMarsSession();
        try
        {
            ArmAckThresholdExceeded(handle);
            lower.SendAsyncResult = TdsEnums.SNI_SUCCESS_IO_PENDING;
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);

            // Act
            handle.HandleReceiveComplete(inbound, highwater: 4u);
            int activeWhilePending = lower.ActivePacketCount;
            SniPacket? pendingAck = lower.LastAsyncPacket;
            pendingAck?.InvokeAsyncIOCompletionCallback(TdsEnums.SNI_SUCCESS);

            // Assert
            Assert.AreEqual(1, activeWhilePending);
            Assert.IsNotNull(pendingAck);
            Assert.AreEqual(0, lower.ActivePacketCount);
            Assert.AreEqual(lower.RentedPacketCount, lower.ReturnedPacketCount);
            CollectionAssert.Contains(lower.AsyncSentFlags, SniSmuxFlags.SMUX_ACK);
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>驗證 SendAckIfNecessary 遇 SendAsync 同步失敗且 LastError 為 Success 時，會歸還封包並記錄非 Success 錯誤。</summary>
    [TestMethod]
    public void Given_SendAsyncReturnsErrorWithSuccessLastError_When_SendAckIfNecessary_Then_ReturnsAckPacketAndRecordsNonSuccessError()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, _) = CreateMarsSession();
        try
        {
            ArmAckThresholdExceeded(handle);
            lower.SendAsyncResult = TdsEnums.SNI_ERROR;
            SniLoadHandle.LastError = SniError.Success;
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);

            // Act
            handle.HandleReceiveComplete(inbound, highwater: 4u);
            var recorded = (SniError?)s_marsConnectionErrorField.GetValue(handle);

            // Assert
            Assert.AreEqual(0, lower.ActivePacketCount);
            Assert.IsNotNull(recorded);
            Assert.AreNotSame(SniError.Success, recorded);
            Assert.AreEqual((uint)SniCommon.ConnNotUsableError, recorded.sniError);
        }
        finally
        {
            handle.Dispose();
        }
    }

    #endregion

    #region Defect #10: TLS 與非 TLS 之 SMUX_ACK 皆採非阻塞 SendAsync

    /// <summary>驗證 TLS MARS 工作階段下即使同步 Send 會拋出例外，SendAckIfNecessary 仍經由非阻塞 SendAsync 成功送出 SMUX_ACK。</summary>
    [TestMethod]
    public void Given_TlsMarsSessionWithSyncSendThrow_When_SendAckIfNecessary_Then_SucceedsViaNonBlockingSendAsync()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, _) = CreateMarsSession(SslProtocols.Tls12);
        try
        {
            ArmAckThresholdExceeded(handle);
            lower.ThrowOnSyncSend = true;
            lower.SyncSentFlags.Clear();
            lower.AsyncSentFlags.Clear();
            SniPacket inbound = lower.RentPacket(headerSize: 0, dataSize: 4);
            inbound.AppendData(new byte[] { 1, 2, 3, 4 }, 4);

            // Act
            handle.HandleReceiveComplete(inbound, highwater: 4u);

            // Assert
            CollectionAssert.Contains(lower.AsyncSentFlags, SniSmuxFlags.SMUX_ACK);
            CollectionAssert.DoesNotContain(lower.SyncSentFlags, SniSmuxFlags.SMUX_ACK);
            Assert.AreEqual(0, lower.ActivePacketCount);
        }
        finally
        {
            lower.ThrowOnSyncSend = false;
            handle.Dispose();
        }
    }

    /// <summary>驗證非 TLS MARS 工作階段下 SendAckIfNecessary 亦使用非阻塞 SendAsync 而非同步 Send。</summary>
    [TestMethod]
    public void Given_NonTlsMarsSession_When_SendAckIfNecessary_Then_UsesNonBlockingSendAsync()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, _) = CreateMarsSession(SslProtocols.None);
        try
        {
            ArmAckThresholdExceeded(handle);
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
        finally
        {
            handle.Dispose();
        }
    }

    #endregion

    #region Defect #14: HandleReceiveError 與 SendPendingPacketsLocked 禁止儲存 SniError.Success 並保留既有錯誤

    /// <summary>驗證 LastError 為 SniError.Success 時，HandleReceiveError 會儲存非 Success 後備錯誤而非 SniError.Success。</summary>
    [TestMethod]
    public void Given_LastErrorIsSuccess_When_HandleReceiveError_Then_StoresFallbackNonSuccessError()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, ProbeStateObject stateObj) = CreateMarsSession();
        SniPacket sharedPacket = lower.RentPacket(headerSize: 0, dataSize: 4);
        try
        {
            s_marsAsyncReceivesField.SetValue(handle, 1);
            SniLoadHandle.LastError = SniError.Success;

            // Act
            handle.HandleReceiveError(sharedPacket);
            var recorded = (SniError?)s_marsConnectionErrorField.GetValue(handle);

            // Assert
            Assert.IsNotNull(recorded);
            Assert.AreNotSame(SniError.Success, recorded);
            Assert.AreEqual((uint)SniCommon.ConnNotUsableError, recorded.sniError);
            Assert.AreEqual(1, stateObj.ReadCapturedErrors.Count);
            Assert.AreSame(recorded, stateObj.ReadCapturedErrors[0]);
        }
        finally
        {
            handle.Dispose();
            lower.ReturnPacket(sharedPacket);
        }
    }

    /// <summary>驗證已有 _connectionError 時，HandleReceiveError 保留既有錯誤並以該錯誤通知讀寫等待回呼。</summary>
    [TestMethod]
    public void Given_ExistingConnectionError_When_HandleReceiveError_Then_PreservesExistingErrorForConnectionAndCallbacks()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, ProbeStateObject stateObj) = CreateMarsSession();
        SniPacket sharedPacket = lower.RentPacket(headerSize: 0, dataSize: 4);
        try
        {
            s_marsSendHighwaterField.SetValue(handle, 0u);
            s_marsSequenceNumberField.SetValue(handle, 0u);
            stateObj.ArmQueuedWrites(1);
            SniPacket queuedWrite = lower.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 2);
            queuedWrite.AppendData(new byte[] { 0x01, 0x02 }, 2);
            _ = handle.SendAsync(queuedWrite);

            var priorError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
            var laterError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
            s_marsConnectionErrorField.SetValue(handle, priorError);
            s_marsAsyncReceivesField.SetValue(handle, 1);
            SniLoadHandle.LastError = laterError;

            // Act
            handle.HandleReceiveError(sharedPacket);
            var recorded = (SniError?)s_marsConnectionErrorField.GetValue(handle);

            // Assert
            Assert.AreSame(priorError, recorded);
            Assert.AreEqual(1, stateObj.ReadCapturedErrors.Count);
            Assert.AreSame(priorError, stateObj.ReadCapturedErrors[0]);
            Assert.AreEqual(1, stateObj.WriteCapturedErrors.Count);
            Assert.AreSame(priorError, stateObj.WriteCapturedErrors[0]);
        }
        finally
        {
            handle.Dispose();
            lower.ReturnPacket(sharedPacket);
        }
    }

    /// <summary>驗證不存在既有錯誤且 LastError 為具體錯誤時，HandleReceiveError 會儲存該 LastError（正面測試）。</summary>
    [TestMethod]
    public void Given_DistinctLastErrorWithoutPriorError_When_HandleReceiveError_Then_StoresLastError()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, ProbeStateObject stateObj) = CreateMarsSession();
        SniPacket sharedPacket = lower.RentPacket(headerSize: 0, dataSize: 4);
        try
        {
            var expectedError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
            s_marsAsyncReceivesField.SetValue(handle, 1);
            SniLoadHandle.LastError = expectedError;

            // Act
            handle.HandleReceiveError(sharedPacket);
            var recorded = (SniError?)s_marsConnectionErrorField.GetValue(handle);

            // Assert
            Assert.AreSame(expectedError, recorded);
            Assert.AreEqual(1, stateObj.ReadCapturedErrors.Count);
            Assert.AreSame(expectedError, stateObj.ReadCapturedErrors[0]);
        }
        finally
        {
            handle.Dispose();
            lower.ReturnPacket(sharedPacket);
        }
    }

    /// <summary>驗證 SendPendingPacketsLocked 遇 SendAsync 失敗且 LastError 為 Success 時，會儲存非 Success 後備錯誤。</summary>
    [TestMethod]
    public void Given_LastErrorIsSuccess_When_SendPendingPacketsLockedFails_Then_StoresFallbackNonSuccessError()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, ProbeStateObject stateObj) = CreateMarsSession();
        try
        {
            s_marsSendHighwaterField.SetValue(handle, 0u);
            s_marsSequenceNumberField.SetValue(handle, 0u);
            stateObj.ArmQueuedWrites(1);
            SniPacket queuedWrite = lower.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 2);
            queuedWrite.AppendData(new byte[] { 0x0A, 0x0B }, 2);
            _ = handle.SendAsync(queuedWrite);

            lower.SendAsyncResult = TdsEnums.SNI_ERROR;
            SniLoadHandle.LastError = SniError.Success;

            // Act
            handle.HandleAck(highwater: 4u);
            var recorded = (SniError?)s_marsConnectionErrorField.GetValue(handle);

            // Assert
            Assert.IsNotNull(recorded);
            Assert.AreNotSame(SniError.Success, recorded);
            Assert.AreEqual((uint)SniCommon.ConnNotUsableError, recorded.sniError);
            Assert.AreEqual(1, stateObj.WriteCapturedErrors.Count);
            Assert.AreSame(recorded, stateObj.WriteCapturedErrors[0]);
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>驗證已有 _connectionError 時，SendPendingPacketsLocked 失敗會保留既有錯誤不覆蓋。</summary>
    [TestMethod]
    public void Given_ExistingConnectionError_When_SendPendingPacketsLockedFails_Then_PreservesExistingConnectionError()
    {
        // Arrange
        (SniMarsHandle handle, ConfigurableLowerSniHandle lower, ProbeStateObject stateObj) = CreateMarsSession();
        try
        {
            s_marsSendHighwaterField.SetValue(handle, 0u);
            s_marsSequenceNumberField.SetValue(handle, 0u);
            stateObj.ArmQueuedWrites(1);
            SniPacket queuedWrite = lower.RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 2);
            queuedWrite.AppendData(new byte[] { 0x0C, 0x0D }, 2);
            _ = handle.SendAsync(queuedWrite);

            var priorError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
            var laterError = new SniError(SniProviders.TCP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
            s_marsConnectionErrorField.SetValue(handle, priorError);
            lower.SendAsyncResult = TdsEnums.SNI_ERROR;
            SniLoadHandle.LastError = laterError;

            // Act
            handle.HandleAck(highwater: 4u);
            var recorded = (SniError?)s_marsConnectionErrorField.GetValue(handle);

            // Assert
            Assert.AreSame(priorError, recorded);
            Assert.AreEqual(1, stateObj.WriteCapturedErrors.Count);
            Assert.AreSame(priorError, stateObj.WriteCapturedErrors[0]);
        }
        finally
        {
            handle.Dispose();
        }
    }

    #endregion

    #region Defect #15: SocketDirectTransport.ReceiveAsyncDirect 前置驗證防止引用計數與欄位洩漏

    /// <summary>驗證 SocketDirectTransport.ReceiveAsyncDirect 拒絕 destination.Length 小於 maxRead 之呼叫且不洩漏 _refCount 或讀取欄位。</summary>
    [TestMethod]
    public void Given_DestinationShorterThanMaxRead_When_SocketDirectReceiveAsyncDirect_Then_ReturnsSniErrorWithoutLeak()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using var _ = server;
        using var transport = new SocketDirectTransport(client);
        try
        {
            byte[] smallBuffer = new byte[4];
            var callback = new RecordingDirectCallback();

            // Act
            uint status = transport.ReceiveAsyncDirect(smallBuffer, maxRead: 8, callback, out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, SniLoadHandle.LastError.sniError);
            Assert.AreEqual(1, (int)s_sdtRefCountField.GetValue(transport)!);
            Assert.IsNull(s_sdtReadDestField.GetValue(transport));
            Assert.IsNull(s_sdtReadCallbackField.GetValue(transport));
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>驗證 SocketDirectTransport.ReceiveAsyncDirect 拒絕 null 緩衝區且不洩漏 _refCount 或讀取欄位。</summary>
    [TestMethod]
    public void Given_NullDestination_When_SocketDirectReceiveAsyncDirect_Then_ReturnsSniErrorWithoutLeak()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using var _ = server;
        using var transport = new SocketDirectTransport(client);
        try
        {
            var callback = new RecordingDirectCallback();

            // Act
            uint status = transport.ReceiveAsyncDirect(null!, maxRead: 4, callback, out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, SniLoadHandle.LastError.sniError);
            Assert.AreEqual(1, (int)s_sdtRefCountField.GetValue(transport)!);
            Assert.IsNull(s_sdtReadDestField.GetValue(transport));
            Assert.IsNull(s_sdtReadCallbackField.GetValue(transport));
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>驗證 SocketDirectTransport.ReceiveAsyncDirect 拒絕 maxRead 小於等於 0 且不洩漏 _refCount 或讀取欄位。</summary>
    [TestMethod]
    public void Given_NonPositiveMaxRead_When_SocketDirectReceiveAsyncDirect_Then_ReturnsSniErrorWithoutLeak()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using var _ = server;
        using var transport = new SocketDirectTransport(client);
        try
        {
            byte[] buffer = new byte[8];
            var callback = new RecordingDirectCallback();

            // Act
            uint status = transport.ReceiveAsyncDirect(buffer, maxRead: 0, callback, out int bytesRead);

            // Assert
            Assert.AreEqual(TdsEnums.SNI_ERROR, status);
            Assert.AreEqual(0, bytesRead);
            Assert.AreEqual((uint)SniCommon.ConnTerminatedError, SniLoadHandle.LastError.sniError);
            Assert.AreEqual(1, (int)s_sdtRefCountField.GetValue(transport)!);
            Assert.IsNull(s_sdtReadDestField.GetValue(transport));
            Assert.IsNull(s_sdtReadCallbackField.GetValue(transport));
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>驗證 SocketDirectTransport.ReceiveAsyncDirect 於緩衝區充足且對端送出資料時正確接收並歸還 _refCount（正面測試）。</summary>
    [TestMethod]
    public async Task Given_ValidBufferAndServerPayload_When_SocketDirectReceiveAsyncDirect_Then_ReceivesBytesAndReleasesRefCount()
    {
        // Arrange
        (Socket client, Socket server) = CreateLoopbackSocketPair();
        using var _ = server;
        using var transport = new SocketDirectTransport(client);
        try
        {
            byte[] payload = { 0x11, 0x22, 0x33, 0x44 };
            byte[] buffer = new byte[8];
            var callback = new RecordingDirectCallback();

            // Act
            uint status = transport.ReceiveAsyncDirect(buffer, maxRead: payload.Length, callback, out int syncBytesRead);
            await server.SendAsync(payload, SocketFlags.None);
            int actualBytes = status == TdsEnums.SNI_SUCCESS
                ? syncBytesRead
                : (await callback.ReadCompleted.WaitAsync(TimeSpan.FromSeconds(5))).BytesRead;

            // Assert
            Assert.AreEqual(payload.Length, actualBytes);
            CollectionAssert.AreEqual(payload, buffer[..actualBytes]);
            Assert.AreEqual(1, (int)s_sdtRefCountField.GetValue(transport)!);
            Assert.IsNull(s_sdtReadDestField.GetValue(transport));
            Assert.IsNull(s_sdtReadCallbackField.GetValue(transport));
        }
        finally
        {
            client.Dispose();
        }
    }

    #endregion
}
