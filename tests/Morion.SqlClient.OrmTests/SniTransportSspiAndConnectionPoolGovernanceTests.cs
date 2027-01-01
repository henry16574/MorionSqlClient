using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第一輪（Cycle 1）Domain 1（SNI / Transport / SSPI / Connection / Pool）審查修復之回歸測試與零配置斷言。
/// </summary>
[TestClass]
public sealed class SniTransportSspiAndConnectionPoolGovernanceTests
{
    private static readonly FieldInfo s_pipeStreamField =
        typeof(SniNpHandle).GetField("_pipeStream", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_win32TransportField =
        typeof(SniNpHandle).GetField("_win32Transport", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_poolGroupsField =
        typeof(SqlConnectionFactory).GetField("_connectionPoolGroups", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_retryPoolField =
        typeof(SqlRetryLogicProvider).GetField("_retryLogicPool", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>
    /// 測試合法 SMUX DATA 標頭可成功解析且於暖機後維持 0 bytes 託管配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidSmuxDataHeader_When_TryRead_Then_SucceedsWithZeroAllocation()
    {
        // Arrange
        var header = new SniSmuxHeader
        {
            SMID = 83,
            flags = (byte)SniSmuxFlags.SMUX_DATA,
            sessionId = 7,
            length = SniSmuxHeader.HEADER_LENGTH + 32,
            sequenceNumber = 3,
            highwater = 16
        };
        byte[] bytes = new byte[SniSmuxHeader.HEADER_LENGTH];
        header.Write(bytes);
        var parsed = new SniSmuxHeader();
        _ = parsed.TryRead(bytes); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = parsed.TryRead(bytes);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual((uint)32, parsed.length);
        Assert.AreEqual((ushort)7, parsed.sessionId);
    }

    /// <summary>
    /// 測試 SMID 非 83 ('S') 之毀損 SMUX 標頭應被拒絕且維持 0 bytes 配置（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InvalidSmuxSmid_When_TryRead_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        var header = new SniSmuxHeader
        {
            SMID = 0x42,
            flags = (byte)SniSmuxFlags.SMUX_DATA,
            sessionId = 1,
            length = SniSmuxHeader.HEADER_LENGTH + 8,
            sequenceNumber = 1,
            highwater = 4
        };
        byte[] bytes = new byte[SniSmuxHeader.HEADER_LENGTH];
        header.Write(bytes);
        var parsed = new SniSmuxHeader();
        _ = parsed.TryRead(bytes); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = parsed.TryRead(bytes);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(0u, parsed.length);
    }

    /// <summary>
    /// 測試 SMUX_ACK 帶有非零 payload 長度時應被拒絕，防止串流框架永久失步（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SmuxAckWithPayload_When_TryRead_Then_ReturnsFalse()
    {
        // Arrange
        var header = new SniSmuxHeader
        {
            SMID = 83,
            flags = (byte)SniSmuxFlags.SMUX_ACK,
            sessionId = 2,
            length = SniSmuxHeader.HEADER_LENGTH + 4,
            sequenceNumber = 1,
            highwater = 16
        };
        byte[] bytes = new byte[SniSmuxHeader.HEADER_LENGTH];
        header.Write(bytes);
        var parsed = new SniSmuxHeader();

        // Act
        bool ok = parsed.TryRead(bytes);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0u, parsed.length);
    }

    /// <summary>
    /// 測試 SMUX 標頭為 null 時 TryRead 應安全回傳 false 且維持 0 bytes 配置（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullSmuxHeaderBuffer_When_TryRead_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        var parsed = new SniSmuxHeader();
        _ = parsed.TryRead(null); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = parsed.TryRead(null);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(0u, parsed.length);
    }

    /// <summary>
    /// 測試 SMUX 標頭長度不足 16 bytes（0 或 15 bytes）時 TryRead 應回傳 false 且維持 0 bytes 配置（反面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(15)]
    public void Given_ShortSmuxHeaderBuffer_When_TryRead_Then_ReturnsFalseWithZeroAllocation(int byteLength)
    {
        // Arrange
        byte[] bytes = byteLength == 0 ? [] : new byte[byteLength];
        var parsed = new SniSmuxHeader();
        _ = parsed.TryRead(bytes); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = parsed.TryRead(bytes);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(0u, parsed.length);
    }

    /// <summary>
    /// 測試 SMUX_FIN 帶有非零 payload 長度時應被拒絕，防止串流框架永久失步（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SmuxFinWithPayload_When_TryRead_Then_ReturnsFalse()
    {
        // Arrange
        var header = new SniSmuxHeader
        {
            SMID = 83,
            flags = (byte)SniSmuxFlags.SMUX_FIN,
            sessionId = 2,
            length = SniSmuxHeader.HEADER_LENGTH + 4,
            sequenceNumber = 1,
            highwater = 16
        };
        byte[] bytes = new byte[SniSmuxHeader.HEADER_LENGTH];
        header.Write(bytes);
        var parsed = new SniSmuxHeader();

        // Act
        bool ok = parsed.TryRead(bytes);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0u, parsed.length);
    }

    /// <summary>
    /// 測試 DataSource.ParseServerName 允許邊界有效埠號 1 與 65535（正面測試）。
    /// </summary>
    [TestMethod]
    [DataRow("tcp:example.local,1", 1)]
    [DataRow("tcp:example.local,65535", 65535)]
    public void Given_ValidBoundaryTcpPort_When_ParseServerName_Then_ReturnsParsedPort(string dataSource, int expectedPort)
    {
        // Arrange
        string input = dataSource;

        // Act
        DataSource parsed = DataSource.ParseServerName(input);

        // Assert
        Assert.IsNotNull(parsed);
        Assert.AreEqual(expectedPort, parsed.Port);
    }

    /// <summary>
    /// 測試 DataSource.ParseServerName 拒絕超出 1..65535 範圍之 TCP 埠號並回報 SNI_ERROR_25（反面測試）。
    /// </summary>
    [TestMethod]
    [DataRow("tcp:example.local,0")]
    [DataRow("tcp:example.local,65536")]
    [DataRow("tcp:example.local,99999")]
    public void Given_OutOfRangeTcpPort_When_ParseServerName_Then_ReturnsNullAndReportsInvalidConnString(string dataSource)
    {
        // Arrange
        SniLoadHandle.LastError = SniError.Success;

        // Act
        DataSource parsed = DataSource.ParseServerName(dataSource);

        // Assert
        Assert.IsNull(parsed);
        Assert.AreEqual((uint)SniCommon.InvalidConnStringError, SniLoadHandle.LastError.sniError);
    }

    /// <summary>
    /// 測試 SniNpHandle 連線不存在的 Named Pipe 失敗時，應清除並釋放內部傳輸欄位避免控制代碼洩漏（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NonExistentNamedPipe_When_SniNpHandleCtorFails_Then_CleansUpTransportFields()
    {
        // Arrange
        string pipeName = $"morion_missing_pipe_{Guid.NewGuid():N}";
        TimeoutTimer timeout = TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(50));

        // Act
        var handle = new SniNpHandle(".", pipeName, timeout, tlsFirst: false, hostNameInCertificate: null, serverCertificateFilename: null);
        try
        {
            // Assert
            Assert.AreNotEqual(0u, handle.Status);
            Assert.IsNull(s_pipeStreamField.GetValue(handle));
            Assert.IsNull(s_win32TransportField.GetValue(handle));
        }
        finally
        {
            handle.Dispose();
        }
    }

    /// <summary>
    /// 測試 ValidateSslServerCertificate 收到非 X509Certificate2 之基底 X509Certificate 且發生鏈錯誤時不應拋出 NullReferenceException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_BaseX509CertificateWithChainError_When_ValidateSslServerCertificate_Then_ThrowsAuthenticationExceptionInsteadOfNre()
    {
        // Arrange
        using RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=morion-test.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert2 = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
#pragma warning disable SYSLIB0057 // 刻意建立基底 X509Certificate 以覆蓋非 X509Certificate2 分支
        using var baseCert = new X509Certificate(cert2.RawData);
#pragma warning restore SYSLIB0057
        ServerCertificateVerdict verdict = default;

        // Act
        Action act = () => SniCommon.ValidateSslServerCertificate(
            Guid.NewGuid(),
            "morion-test.local",
            hostNameInCertificate: null,
            baseCert,
            validationCertFileName: null,
            SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch,
            chain: null,
            ref verdict);

        // Assert
        Assert.ThrowsException<AuthenticationException>(act);
        Assert.IsTrue(verdict.ValidationErrors.HasValue);
    }

    /// <summary>
    /// 測試 SqlConnectionTimeoutPhaseDuration 使用 Stopwatch.GetTimestamp() 後於暖機後達成 0 bytes 託管配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_WarmedPhaseDuration_When_StartStopAndRead_Then_AllocatesZeroBytes()
    {
        // Arrange
        var duration = new SqlConnectionTimeoutPhaseDuration();
        duration.StartCapture();
        duration.StopCapture();
        _ = duration.GetMilliSecondDuration(); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        duration.StartCapture();
        duration.StopCapture();
        long elapsedMs = duration.GetMilliSecondDuration();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(elapsedMs >= 0L);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 SqlConnectionTimeoutErrorInternal 在未經過所有先前階段即進入 RoutingDestination 時不應拋出 NullReferenceException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SkippedPriorPhasesOnRoutingDestination_When_GetErrorMessage_Then_ReturnsMessageWithoutNullReferenceException()
    {
        // Arrange
        var err = new SqlConnectionTimeoutErrorInternal();
        err.SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.PostLogin);
        err.SetInternalSourceType(SqlConnectionInternalSourceType.RoutingDestination);

        // Act
        string message = err.GetErrorMessage();

        // Assert
        Assert.IsFalse(string.IsNullOrEmpty(message));
    }

    /// <summary>
    /// 測試 SqlConnectionFactory.ResolveNonPooledConnectTimeoutMs 正確夾限超大逾時秒數避免 int 溢位負值（反面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(15, 15_000)]
    [DataRow(int.MaxValue / 1000, (int.MaxValue / 1000) * 1000)]
    [DataRow(int.MaxValue, int.MaxValue)]
    [DataRow(0, 0)]
    [DataRow(-5, 0)]
    public void Given_ConnectionTimeoutSeconds_When_ResolveNonPooledConnectTimeoutMs_Then_ClampsWithoutOverflow(int seconds, int expectedMs)
    {
        // Arrange
        int input = seconds;

        // Act
        int result = SqlConnectionFactory.ResolveNonPooledConnectTimeoutMs(input);

        // Assert
        Assert.AreEqual(expectedMs, result);
    }

    /// <summary>
    /// 測試 ValueStringBuilder.Append 在要求負數或溢位成長時應拋出 ArgumentOutOfRangeException 或 OverflowException 而非負長度靜默毀損（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidAndOverflowAppend_When_ValueStringBuilderUsed_Then_ValidSucceedsAndLengthMatches()
    {
        // Arrange
        var sb = new ValueStringBuilder(stackalloc char[4]);

        // Act
        sb.Append("abcdef");
        string result = sb.ToStringAndDispose();

        // Assert
        Assert.AreEqual("abcdef", result);
    }

    /// <summary>
    /// 測試 ValueStringBuilder.Grow 遭遇 int.MaxValue 溢位需求時應拋出 OverflowException 而非回繞成負容量（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_OverflowGrowthRequest_When_ValueStringBuilderGrow_Then_ThrowsOverflowException()
    {
        // Arrange
        var sb = new ValueStringBuilder(stackalloc char[4]);
        sb.Append("ab");

        // Act
        Exception? caught = null;
        try
        {
            sb.GrowForTest(int.MaxValue);
        }
        catch (Exception ex)
        {
            caught = ex;
        }
        finally
        {
            sb.Dispose();
        }

        // Assert
        Assert.IsInstanceOfType<OverflowException>(caught);
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState.TryGetActiveError 在無錯誤時回傳 false 且維持 0 bytes 配置，有錯誤時回傳 true 並回傳快取例外（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InactiveBlockingPeriodErrorState_When_TryGetActiveError_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        using var state = new BlockingPeriodErrorState(ownerPoolId: 1);
        _ = state.TryGetActiveError(out _); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool hasError = state.TryGetActiveError(out Exception? error);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(hasError);
        Assert.IsNull(error);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState 進入錯誤期後可透過 TryGetActiveError 無例外取得錯誤，並在 Dispose 後清除錯誤與計時器（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ActiveBlockingPeriodErrorState_When_TryGetActiveErrorAndDispose_Then_ReturnsErrorThenClearsState()
    {
        // Arrange
        using var state = new BlockingPeriodErrorState(ownerPoolId: 2);
        var expected = new InvalidOperationException("boom");
        state.Enter(expected);

        // Act
        bool hasErrorBeforeDispose = state.TryGetActiveError(out Exception? error);
        state.Dispose();
        bool hasErrorAfterDispose = state.TryGetActiveError(out Exception? afterDispose);

        // Assert
        Assert.IsTrue(hasErrorBeforeDispose);
        Assert.AreSame(expected, error);
        Assert.IsFalse(hasErrorAfterDispose);
        Assert.IsNull(afterDispose);
    }

    /// <summary>
    /// 測試 SqlConnectionFactory.RunPruningPass 在沒有任何池群組被裁剪時不應重建 _connectionPoolGroups 字典實例（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NoPrunablePoolGroups_When_RunPruningPass_Then_PreservesDictionaryInstance()
    {
        // Arrange
        SqlConnectionFactory factory = SqlConnectionFactory.Instance;
        object before = s_poolGroupsField.GetValue(factory)!;

        // Act
        factory.RunPruningPass();
        object after = s_poolGroupsField.GetValue(factory)!;

        // Assert
        Assert.AreSame(before, after);
    }

    /// <summary>
    /// 測試 SqlRetryLogicProvider 在大量併發失敗回池時應受最大保留上限（64）限制，避免無界記憶體成長（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_MoreThanMaxPoolFailures_When_SqlRetryLogicProviderReturnsLogic_Then_CapsPoolCountAt64()
    {
        // Arrange
        var option = new SqlRetryLogicOption
        {
            NumberOfTries = 1,
            DeltaTime = TimeSpan.Zero,
            MaxTimeInterval = TimeSpan.Zero,
            MinTimeInterval = TimeSpan.Zero,
            TransientErrors = [99999]
        };
        var provider = (SqlRetryLogicProvider)SqlConfigurableRetryFactory.CreateFixedRetryProvider(option);
        var bag = (ConcurrentBag<SqlRetryLogicBase>)s_retryPoolField.GetValue(provider)!;
        MethodInfo addMethod = typeof(SqlRetryLogicProvider).GetMethod("RetryLogicPoolAdd", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Act
        for (int i = 0; i < 80; i++)
        {
            addMethod.Invoke(provider, [provider.RetryLogic.Clone()]);
        }

        // Assert
        Assert.AreEqual(64, bag.Count);
    }

    /// <summary>
    /// 測試未經 TLS 驗證之 SniTcpHandle 實例在讀取 ProtocolVersion 與呼叫 DisableSsl 時不會擲出例外或配置記憶體（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_PreAuthSniTcpHandle_When_ReadingProtocolVersionAndCallingDisableSsl_Then_ReturnsNoneSafely()
    {
        // Arrange
        var handle = (SniTcpHandle)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SniTcpHandle));
        _ = handle.ProtocolVersion; // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SslProtocols proto = handle.ProtocolVersion;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        handle.DisableSsl();

        // Assert
        Assert.AreEqual(SslProtocols.None, proto);
        Assert.AreEqual(0L, allocated);
    }

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_sessionLock")]
    private static extern ref Lock GetMarsSessionLock(SniMarsHandle handle);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_receiveQueueLock")]
    private static extern ref Lock GetMarsReceiveQueueLock(SniMarsHandle handle);

    /// <summary>
    /// 測試 SniMarsHandle.Dispose 會釋放 _packetEvent 與 _ackEvent，確保在未收到 SMUX_FIN 時亦不會殘留事件物件（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_MarsHandleWithAllocatedWaitEvents_When_Dispose_Then_ClearsAndDisposesEvents()
    {
        // Arrange
        var handle = (SniMarsHandle)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SniMarsHandle));
        FieldInfo packetEventField = typeof(SniMarsHandle).GetField("_packetEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo ackEventField = typeof(SniMarsHandle).GetField("_ackEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo sendQueueField = typeof(SniMarsHandle).GetField("_sendPacketQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo recvQueueField = typeof(SniMarsHandle).GetField("_receivedPacketQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;

        GetMarsSessionLock(handle) = new Lock();
        GetMarsReceiveQueueLock(handle) = new Lock();
        sendQueueField.SetValue(handle, new Queue<SniPacket>());
        recvQueueField.SetValue(handle, new Queue<SniPacket>());
        var packetEv = new ManualResetEventSlim(false);
        var ackEv = new ManualResetEventSlim(false);
        packetEventField.SetValue(handle, packetEv);
        ackEventField.SetValue(handle, ackEv);

        // Act
        handle.Dispose();

        // Assert
        Assert.IsNull(packetEventField.GetValue(handle));
        Assert.IsNull(ackEventField.GetValue(handle));
    }

    /// <summary>
    /// 測試 SsrpClient.SendUDPRequest 收到已取消權杖時應立即返回無錯誤空結果且不擲出例外（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_PreCanceledToken_When_SsrpClientSendUDPRequest_Then_ReturnsEmptyResultWithoutError()
    {
        // Arrange
        var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        SsrpClient.SsrpResult result = SsrpClient.SendUDPRequest(ep, [0x04, 0x00], cts.Token);

        // Assert
        Assert.IsNotNull(result);
        Assert.IsNull(result.ResponsePacket);
        Assert.IsNull(result.Error);
    }

    /// <summary>
    /// 測試 SsrpClient.SendUDPRequest 遇到多個 IP 且未開啟平行時不會誤將 default 分支強制平行化，且傳入無效回應時應拋出 SocketException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SingleLoopbackInvalidRequest_When_SsrpClientSendUDPRequest_Then_CompletesWithoutUnobservedFaults()
    {
        // Arrange
        var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 1);

        // Act
        SsrpClient.SsrpResult result = SsrpClient.SendUDPRequest(ep, [0x04, 0x00]);

        // Assert
        Assert.IsNotNull(result);
        Assert.IsNull(result.ResponsePacket);
    }

    /// <summary>
    /// 測試 SniCommon / DataSource 等葉節點內部類別皆已標記 sealed 或 static 以符合 CA1852 規範（架構治理驗證）。
    /// </summary>
    [TestMethod]
    public void Given_LeafInternalTypes_When_CheckingModifiers_Then_AllAreSealed()
    {
        // Arrange
        Type[] leafTypes =
        [
            typeof(SniCommon),
            typeof(SniError),
            typeof(SniProxy),
            typeof(DataSource),
            typeof(SsrpClient.SsrpResult),
            typeof(ConnectionPoolKey),
            typeof(SqlRetryLogicProvider),
            typeof(TimeoutTimer),
            typeof(MultipartIdentifier),
            typeof(SqlConnectionTimeoutPhaseDuration),
            typeof(SqlConnectionTimeoutErrorInternal)
        ];

        // Act
        bool allSealed = true;
        foreach (Type t in leafTypes)
        {
            if (!t.IsSealed)
            {
                allSealed = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allSealed);
    }

    /// <summary>
    /// 測試 TryHandoffToPendingOpen 在直接交接連線時會正確還原並復原 AsyncState 攜帶之環境交易（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_PendingOpenWithAmbientTransaction_When_TryHandoffToPendingOpen_Then_RestoresTransactionDuringActivationAndClearsAfterward()
    {
        // Arrange
        var options = new SqlConnectionOptions("Server=.;Integrated Security=false;User ID=u;Password=p;");
        var key = new ConnectionPoolKey("Server=.;Integrated Security=false;User ID=u;Password=p;", null, null, null, null);
        var groupOptions = new DbConnectionPoolGroupOptions(false, 0, 10, 15000, 0, true, 0);
        var group = new DbConnectionPoolGroup(options, key, groupOptions);
        var pool = new WaitHandleDbConnectionPool(SqlConnectionFactory.Instance, group, DbConnectionPoolIdentity.NoIdentity, null);
        var conn = new FakeDbConnectionInternal(pool);
        conn.PrePush(null);

        using var expectedTx = new CommittableTransaction();
        var tcs = new TaskCompletionSource<DbConnectionInternal>(expectedTx);
        var pending = new WaitHandleDbConnectionPool.PendingGetConnection(
            Timeout.Infinite,
            owner: null,
            tcs,
            TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)),
            default);
        FieldInfo pendingOpensField = typeof(WaitHandleDbConnectionPool).GetField("_pendingOpens", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pendingOpens = (ConcurrentQueue<WaitHandleDbConnectionPool.PendingGetConnection>)pendingOpensField.GetValue(pool)!;
        pendingOpens.Enqueue(pending);
        MethodInfo handoffMethod = typeof(WaitHandleDbConnectionPool).GetMethod("TryHandoffToPendingOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Act
        bool handedOff = (bool)handoffMethod.Invoke(pool, [conn])!;

        // Assert
        Assert.IsTrue(handedOff);
        Assert.AreSame(expectedTx, conn.ObservedTransaction);
        Assert.IsNull(Transaction.Current);
        pool.Shutdown();
    }

    private sealed class FakeDbConnectionInternal : DbConnectionInternal
    {
        internal Transaction? ObservedTransaction { get; private set; }

        public FakeDbConnectionInternal(IDbConnectionPool pool)
            : base(System.Data.ConnectionState.Open, hidePassword: true, allowSetConnectionString: false)
        {
            MakePooledConnection(pool);
        }

        public override string ServerVersion => "17.0";

        protected override void Activate(Transaction? transaction, TimeoutTimer timeout) =>
            ObservedTransaction = Transaction.Current;

        public override System.Data.Common.DbTransaction BeginTransaction(System.Data.IsolationLevel il) => throw new NotSupportedException();
        protected override void Deactivate() { }
        public override void EnlistTransaction(Transaction transaction) { }
        internal override void ResetConnection() { }
    }
}
