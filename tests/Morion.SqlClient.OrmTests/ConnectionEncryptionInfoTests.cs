// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="SqlConnectionEncryptionInfo"/>、累加器與憑證驗證判決之單元與整合測試。
/// </summary>
[TestClass]
public sealed class ConnectionEncryptionInfoTests
{
    private static X509Certificate2 CreateSelfSignedCert(string subjectName)
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={subjectName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    /// <summary>
    /// 測試 <see cref="SqlConnectionEncryptionInfo.Empty"/> 所有欄位皆應為 null 且 IsEmpty 為 true。
    /// </summary>
    [TestMethod]
    public void Given_EmptySnapshot_When_InspectingProperties_Then_AllPropertiesAreNullAndIsEmptyIsTrue()
    {
        // Arrange
        SqlConnectionEncryptionInfo sut = SqlConnectionEncryptionInfo.Empty;

        // Act
        bool isEmpty = sut.IsEmpty;

        // Assert
        Assert.IsTrue(isEmpty);
        Assert.IsNull(sut.NegotiatedEncryptionMode);
        Assert.IsNull(sut.NegotiatedEncryptionProtocol);
        Assert.IsNull(sut.NegotiatedCipherSuite);
        Assert.IsNull(sut.NegotiatedCipherSuiteId);
        Assert.IsNull(sut.ValidationErrors);
        Assert.IsNull(sut.ChainStatus);
        Assert.IsNull(sut.GetServerCertificate());
    }

    /// <summary>
    /// 測試已填入之快照應正確回傳模式、協定、加密套件、驗證錯誤、憑證鏈狀態與可解析之憑證。
    /// </summary>
    [TestMethod]
    public void Given_PopulatedSnapshotWithValidDer_When_GetServerCertificate_Then_ReturnsMatchingCertificateAndFields()
    {
        // Arrange
        using X509Certificate2 sourceCert = CreateSelfSignedCert("morion-enc-test");
        byte[] derBytes = sourceCert.RawData;
        var sut = new SqlConnectionEncryptionInfo(
            SqlConnectionEncryptionMode.Full,
            SslProtocols.Tls13,
            new ReadOnlyMemory<byte>(derBytes),
            SqlServerCertificateValidationErrors.None,
            X509ChainStatusFlags.NoError,
            TlsCipherSuite.TLS_AES_256_GCM_SHA384);

        // Act
        using X509Certificate2? parsed = sut.GetServerCertificate();

        // Assert
        Assert.IsFalse(sut.IsEmpty);
        Assert.AreEqual(SqlConnectionEncryptionMode.Full, sut.NegotiatedEncryptionMode);
        Assert.AreEqual(SslProtocols.Tls13, sut.NegotiatedEncryptionProtocol);
        Assert.AreEqual(TlsCipherSuite.TLS_AES_256_GCM_SHA384, sut.NegotiatedCipherSuite);
        Assert.AreEqual((int)TlsCipherSuite.TLS_AES_256_GCM_SHA384, sut.NegotiatedCipherSuiteId);
        Assert.AreEqual(SqlServerCertificateValidationErrors.None, sut.ValidationErrors);
        Assert.AreEqual(X509ChainStatusFlags.NoError, sut.ChainStatus);
        Assert.IsNotNull(parsed);
        Assert.AreEqual(sourceCert.Thumbprint, parsed.Thumbprint);
    }

    /// <summary>
    /// 測試損毀之 DER 位元組呼叫 GetServerCertificate 時應安全回傳 null 而不拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_CorruptCertificateDer_When_GetServerCertificate_Then_ReturnsNull()
    {
        // Arrange
        var sut = new SqlConnectionEncryptionInfo(
            SqlConnectionEncryptionMode.Full,
            SslProtocols.Tls12,
            new ReadOnlyMemory<byte>(new byte[] { 0x01, 0x02, 0x03 }),
            null,
            null,
            null);

        // Act
        X509Certificate2? parsed = sut.GetServerCertificate();

        // Assert
        Assert.IsNull(parsed);
    }

    /// <summary>
    /// 測試空 DER 記憶體建立之快照應視同未捕獲憑證並回傳 null。
    /// </summary>
    [TestMethod]
    public void Given_EmptyCertificateDer_When_GetServerCertificate_Then_ReturnsNullAndIsEmptyWhenNoOtherFields()
    {
        // Arrange
        var sut = new SqlConnectionEncryptionInfo(null, null, ReadOnlyMemory<byte>.Empty, null, null, null);

        // Act
        X509Certificate2? parsed = sut.GetServerCertificate();

        // Assert
        Assert.IsNull(parsed);
        Assert.IsTrue(sut.IsEmpty);
    }

    /// <summary>
    /// 測試累加器設定 SslProtocols.None 時應正規化為 null。
    /// </summary>
    [TestMethod]
    public void Given_AccumulatorWithNoneProtocol_When_SettingProtocol_Then_NormalizesToNull()
    {
        // Arrange
        var sut = new EncryptionInfoAccumulator();

        // Act
        sut.Protocol = SslProtocols.None;

        // Assert
        Assert.IsNull(sut.Protocol);
        Assert.IsFalse(sut.HasValues);
    }

    /// <summary>
    /// 測試累加器設定 TLS_NULL_WITH_NULL_NULL 時應正規化為 null。
    /// </summary>
    [TestMethod]
    public void Given_AccumulatorWithNullCipherSuite_When_SettingCipherSuite_Then_NormalizesToNull()
    {
        // Arrange
        var sut = new EncryptionInfoAccumulator();

        // Act
        sut.CipherSuite = TlsCipherSuite.TLS_NULL_WITH_NULL_NULL;

        // Assert
        Assert.IsNull(sut.CipherSuite);
        Assert.IsFalse(sut.HasValues);
    }

    /// <summary>
    /// 測試累加器應拒絕超過 64 KiB 上限之憑證 DER 資料。
    /// </summary>
    [TestMethod]
    public void Given_OversizedCertificateDer_When_SettingOnAccumulator_Then_StoresNull()
    {
        // Arrange
        var sut = new EncryptionInfoAccumulator();
        byte[] oversized = new byte[EncryptionInfoAccumulator.MaxServerCertificateDerBytesSize + 1];

        // Act
        sut.ServerCertificateDerBytes = oversized;

        // Assert
        Assert.IsNull(sut.ServerCertificateDerBytes);
    }

    /// <summary>
    /// 測試累加器應接受恰好 64 KiB 之憑證 DER 資料並建立防禦性複製。
    /// </summary>
    [TestMethod]
    public void Given_MaxSizeCertificateDer_When_MutatingCallerBufferAfterAssignment_Then_SnapshotRetainsOriginalBytes()
    {
        // Arrange
        var sut = new EncryptionInfoAccumulator();
        byte[] callerBytes = new byte[EncryptionInfoAccumulator.MaxServerCertificateDerBytesSize];
        callerBytes[0] = 0x30;
        sut.ServerCertificateDerBytes = callerBytes;

        // Act
        callerBytes[0] = 0xFF;

        // Assert
        Assert.IsNotNull(sut.ServerCertificateDerBytes);
        Assert.AreEqual((byte)0x30, sut.ServerCertificateDerBytes.Value.Span[0]);
    }

    /// <summary>
    /// 測試累加器呼叫 Reset 後應清空所有欄位並讓 ToSnapshot 回傳 Empty。
    /// </summary>
    [TestMethod]
    public void Given_PopulatedAccumulator_When_ResetCalled_Then_AllValuesClearedAndSnapshotIsEmpty()
    {
        // Arrange
        var sut = new EncryptionInfoAccumulator
        {
            Mode = SqlConnectionEncryptionMode.Strict,
            Protocol = SslProtocols.Tls13,
            CipherSuite = TlsCipherSuite.TLS_AES_128_GCM_SHA256,
            ValidationErrors = SqlServerCertificateValidationErrors.ChainError,
            ChainStatus = X509ChainStatusFlags.UntrustedRoot,
            ServerCertificateDerBytes = new byte[] { 0x30, 0x03 },
        };

        // Act
        sut.Reset();

        // Assert
        Assert.IsFalse(sut.HasValues);
        Assert.AreSame(SqlConnectionEncryptionInfo.Empty, sut.ToSnapshot());
    }

    /// <summary>
    /// 測試 <see cref="SqlException.EncryptionInfo"/> 在 InternalClone 後應保留原快照。
    /// </summary>
    [TestMethod]
    public void Given_SqlExceptionWithEncryptionInfo_When_InternalClone_Then_ClonedExceptionPreservesSnapshot()
    {
        // Arrange
        var snapshot = new SqlConnectionEncryptionInfo(
            SqlConnectionEncryptionMode.Full,
            SslProtocols.Tls12,
            null,
            SqlServerCertificateValidationErrors.ChainError,
            null,
            null);
        SqlException original = SqlException.CreateException(new SqlErrorCollection(), "15.0");
        original.EncryptionInfo = snapshot;

        // Act
        SqlException cloned = original.InternalClone();

        // Assert
        Assert.AreSame(snapshot, cloned.EncryptionInfo);
    }

    #region TdsParser.GetEncryptionMode Switch 分支獨立覆蓋

    /// <summary>
    /// 測試 EncryptionOptions.LOGIN 應對應至 SqlConnectionEncryptionMode.LoginOnly。
    /// </summary>
    [TestMethod]
    public void Given_LoginEncryptionOption_When_GetEncryptionMode_Then_ReturnsLoginOnly()
    {
        // Arrange
        EncryptionOptions option = EncryptionOptions.LOGIN;

        // Act
        SqlConnectionEncryptionMode result = TdsParser.GetEncryptionMode(option);

        // Assert
        Assert.AreEqual(SqlConnectionEncryptionMode.LoginOnly, result);
    }

    /// <summary>
    /// 測試 EncryptionOptions.ON 應對應至 SqlConnectionEncryptionMode.Full。
    /// </summary>
    [TestMethod]
    public void Given_OnEncryptionOption_When_GetEncryptionMode_Then_ReturnsFull()
    {
        // Arrange
        EncryptionOptions option = EncryptionOptions.ON;

        // Act
        SqlConnectionEncryptionMode result = TdsParser.GetEncryptionMode(option);

        // Assert
        Assert.AreEqual(SqlConnectionEncryptionMode.Full, result);
    }

    /// <summary>
    /// 測試 EncryptionOptions.OFF 應對應至 SqlConnectionEncryptionMode.None。
    /// </summary>
    [TestMethod]
    public void Given_OffEncryptionOption_When_GetEncryptionMode_Then_ReturnsNone()
    {
        // Arrange
        EncryptionOptions option = EncryptionOptions.OFF;

        // Act
        SqlConnectionEncryptionMode result = TdsParser.GetEncryptionMode(option);

        // Assert
        Assert.AreEqual(SqlConnectionEncryptionMode.None, result);
    }

    /// <summary>
    /// 測試 EncryptionOptions.NOT_SUP 應對應至 SqlConnectionEncryptionMode.None。
    /// </summary>
    [TestMethod]
    public void Given_NotSupportedEncryptionOption_When_GetEncryptionMode_Then_ReturnsNone()
    {
        // Arrange
        EncryptionOptions option = EncryptionOptions.NOT_SUP;

        // Act
        SqlConnectionEncryptionMode result = TdsParser.GetEncryptionMode(option);

        // Assert
        Assert.AreEqual(SqlConnectionEncryptionMode.None, result);
    }

    #endregion

    #region SniCommon.GetChainStatus 與 ValidateSslServerCertificate 判決覆蓋

    /// <summary>
    /// 測試乾淨憑證鏈狀態陣列應回傳 X509ChainStatusFlags.NoError。
    /// </summary>
    [TestMethod]
    public void Given_EmptyStatusesWithoutChainErrors_When_GetChainStatus_Then_ReturnsNoError()
    {
        // Arrange
        X509ChainStatus[] statuses = Array.Empty<X509ChainStatus>();

        // Act
        X509ChainStatusFlags? result = SniCommon.GetChainStatus(statuses, SslPolicyErrors.None);

        // Assert
        Assert.AreEqual(X509ChainStatusFlags.NoError, result);
    }

    /// <summary>
    /// 測試有多筆憑證鏈狀態時應以位元 OR 合併所有旗標。
    /// </summary>
    [TestMethod]
    public void Given_MultipleChainStatuses_When_GetChainStatus_Then_ReturnsBitwiseOrFlags()
    {
        // Arrange
        var statuses = new[]
        {
            new X509ChainStatus { Status = X509ChainStatusFlags.UntrustedRoot },
            new X509ChainStatus { Status = X509ChainStatusFlags.NotTimeValid },
        };

        // Act
        X509ChainStatusFlags? result = SniCommon.GetChainStatus(statuses, SslPolicyErrors.RemoteCertificateChainErrors);

        // Assert
        Assert.AreEqual(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.NotTimeValid, result);
    }

    /// <summary>
    /// 測試回報憑證鏈錯誤但狀態陣列無旗標時應回傳 null。
    /// </summary>
    [TestMethod]
    public void Given_ChainErrorPolicyWithEmptyStatuses_When_GetChainStatus_Then_ReturnsNull()
    {
        // Arrange
        X509ChainStatus[] statuses = Array.Empty<X509ChainStatus>();

        // Act
        X509ChainStatusFlags? result = SniCommon.GetChainStatus(statuses, SslPolicyErrors.RemoteCertificateChainErrors);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>
    /// 測試憑證驗證無錯誤且無 pin 時應通過並記錄 None 判決。
    /// </summary>
    [TestMethod]
    public void Given_NoPolicyErrorsAndNoPin_When_ValidateSslServerCertificate_Then_ReturnsTrueWithNoneVerdict()
    {
        // Arrange
        using X509Certificate2 cert = CreateSelfSignedCert("localhost");
        ServerCertificateVerdict verdict = default;

        // Act
        bool valid = SniCommon.ValidateSslServerCertificate(Guid.NewGuid(), "localhost", null, cert, null, SslPolicyErrors.None, null, ref verdict);

        // Assert
        Assert.IsTrue(valid);
        Assert.AreEqual(SqlServerCertificateValidationErrors.None, verdict.ValidationErrors);
    }

    /// <summary>
    /// 測試未提供憑證時應拋出 AuthenticationException 並記錄 ServerCertificateMissing 判決。
    /// </summary>
    [TestMethod]
    public void Given_MissingServerCertificate_When_ValidateSslServerCertificate_Then_ThrowsAndRecordsMissingVerdict()
    {
        // Arrange
        ServerCertificateVerdict verdict = default;

        // Act
        Action act = () => SniCommon.ValidateSslServerCertificate(
            Guid.NewGuid(), "localhost", null, null, null, SslPolicyErrors.RemoteCertificateNotAvailable, null, ref verdict);

        // Assert
        Assert.ThrowsException<AuthenticationException>(act);
        Assert.AreEqual(SqlServerCertificateValidationErrors.ServerCertificateMissing, verdict.ValidationErrors);
    }

    /// <summary>
    /// 測試固定憑證比對相符時應通過驗證且 ChainStatus 為 null。
    /// </summary>
    [TestMethod]
    public void Given_MatchingPinnedCertificateFile_When_ValidateSslServerCertificate_Then_ReturnsTrueWithNullChainStatus()
    {
        // Arrange
        using X509Certificate2 cert = CreateSelfSignedCert("pinned-match");
        string tempFile = Path.Combine(Path.GetTempPath(), $"morion_cert_{Guid.NewGuid():N}.cer");
        File.WriteAllBytes(tempFile, cert.RawData);
        try
        {
            ServerCertificateVerdict verdict = default;

            // Act
            bool valid = SniCommon.ValidateSslServerCertificate(
                Guid.NewGuid(), "localhost", null, cert, tempFile, SslPolicyErrors.RemoteCertificateChainErrors, null, ref verdict);

            // Assert
            Assert.IsTrue(valid);
            Assert.AreEqual(SqlServerCertificateValidationErrors.None, verdict.ValidationErrors);
            Assert.IsNull(verdict.ChainStatus);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    /// <summary>
    /// 測試固定憑證比對不符時應拋出 AuthenticationException 並記錄 PinnedCertificateMismatch 判決。
    /// </summary>
    [TestMethod]
    public void Given_MismatchedPinnedCertificateFile_When_ValidateSslServerCertificate_Then_ThrowsAndRecordsMismatchVerdict()
    {
        // Arrange
        using X509Certificate2 serverCert = CreateSelfSignedCert("server-cert");
        using X509Certificate2 pinnedCert = CreateSelfSignedCert("pinned-cert");
        string tempFile = Path.Combine(Path.GetTempPath(), $"morion_cert_{Guid.NewGuid():N}.cer");
        File.WriteAllBytes(tempFile, pinnedCert.RawData);
        try
        {
            ServerCertificateVerdict verdict = default;

            // Act
            Action act = () => SniCommon.ValidateSslServerCertificate(
                Guid.NewGuid(), "localhost", null, serverCert, tempFile, SslPolicyErrors.RemoteCertificateChainErrors, null, ref verdict);

            // Assert
            Assert.ThrowsException<AuthenticationException>(act);
            Assert.AreEqual(SqlServerCertificateValidationErrors.PinnedCertificateMismatch, verdict.ValidationErrors);
            Assert.IsNull(verdict.ChainStatus);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    #endregion

    #region 連線整合測試

    /// <summary>
    /// 測試尚未開啟之 SqlConnection 其 EncryptionInfo 應為 Empty。
    /// </summary>
    [TestMethod]
    public void Given_ClosedSqlConnection_When_ReadingEncryptionInfo_Then_ReturnsEmpty()
    {
        // Arrange
        using var conn = new SqlConnection("Server=tcp:127.0.0.1,1433;Database=master;");

        // Act
        SqlConnectionEncryptionInfo info = conn.EncryptionInfo;

        // Assert
        Assert.IsTrue(info.IsEmpty);
    }

    /// <summary>
    /// 測試成功開啟之 TLS 連線（SQL Server Express）應在 SqlConnection.EncryptionInfo 填入模式、協定、加密套件與憑證。
    /// </summary>
    [TestMethod]
    public void Given_OpenEncryptedExpressConnection_When_ReadingEncryptionInfo_Then_PopulatesNegotiatedModeAndProtocol()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();

        // Act
        SqlConnectionEncryptionInfo info = conn.EncryptionInfo;

        // Assert
        Assert.IsFalse(info.IsEmpty);
        Assert.AreEqual(SqlConnectionEncryptionMode.Full, info.NegotiatedEncryptionMode);
        Assert.IsNotNull(info.NegotiatedEncryptionProtocol);
        Assert.IsNotNull(info.NegotiatedCipherSuiteId);
        using X509Certificate2? cert = info.GetServerCertificate();
        Assert.IsNotNull(cert);
    }

    /// <summary>
    /// 測試 LocalDB 強制停用加密時，SqlConnection.EncryptionInfo 應準確回報 NegotiatedEncryptionMode.None。
    /// </summary>
    [TestMethod]
    public void Given_OpenLocalDbConnection_When_ReadingEncryptionInfo_Then_ReportsNoneMode()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.NonTlsLocalDbConnectionString)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();

        // Act
        SqlConnectionEncryptionInfo info = conn.EncryptionInfo;

        // Assert
        Assert.IsFalse(info.IsEmpty);
        Assert.AreEqual(SqlConnectionEncryptionMode.None, info.NegotiatedEncryptionMode);
    }

    /// <summary>
    /// 測試自簽憑證（SQL Server Express）於 TrustServerCertificate=False 下失敗時，拋出之 SqlException 應帶有非空 EncryptionInfo 與驗證錯誤。
    /// </summary>
    [TestMethod]
    public void Given_UntrustedSelfSignedExpress_When_OpenWithMandatoryAndNoTrust_Then_SqlExceptionCarriesEncryptionInfo()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);

        // Act
        SqlException ex = Assert.ThrowsException<SqlException>(() => conn.Open());

        // Assert
        Assert.IsFalse(ex.EncryptionInfo.IsEmpty);
        Assert.AreEqual(SqlConnectionEncryptionMode.Full, ex.EncryptionInfo.NegotiatedEncryptionMode);
        Assert.IsNotNull(ex.EncryptionInfo.ValidationErrors);
        Assert.AreNotEqual(SqlServerCertificateValidationErrors.None, ex.EncryptionInfo.ValidationErrors.Value);
        using X509Certificate2? cert = ex.EncryptionInfo.GetServerCertificate();
        Assert.IsNotNull(cert);
    }

    /// <summary>
    /// 測試在尚未完成驗證之 SslStream 上呼叫 RecordTlsHandshake（模擬 Android JavaProxy 回呼狀態）時，
    /// 不得拋出 InvalidOperationException 且須保留憑證驗證判決與鏈狀態。
    /// </summary>
    [TestMethod]
    public void Given_UnauthenticatedSslStream_When_RecordingTlsHandshake_Then_CapturesVerdictWithoutThrowing()
    {
        // Arrange
        var accumulator = new EncryptionInfoAccumulator();
        using var sslStream = new SslStream(new MemoryStream(), leaveInnerStreamOpen: false);
        var verdict = new ServerCertificateVerdict(
            SqlServerCertificateValidationErrors.ChainError,
            X509ChainStatusFlags.UntrustedRoot);

        // Act
        SniCommon.RecordTlsHandshake(accumulator, sslStream, serverCert: null, in verdict);

        // Assert
        Assert.AreEqual(SqlServerCertificateValidationErrors.ChainError, accumulator.ValidationErrors);
        Assert.AreEqual(X509ChainStatusFlags.UntrustedRoot, accumulator.ChainStatus);
        Assert.IsNull(accumulator.CipherSuite);
        Assert.IsNull(accumulator.Protocol);
    }

    #endregion
}
