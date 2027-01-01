using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 Always Encrypted 關鍵字拒絕行為、跨平台執行期路徑，以及測試夾具目標解析分支。
/// </summary>
[TestClass]
public sealed class CrossPlatformAndAlwaysEncryptedTests
{
    #region Always Encrypted 關鍵字拒絕與 TLS 正常路徑

    /// <summary>
    /// 驗證連線字串指定 Column Encryption Setting=Enabled 時會拋出 NotSupportedException。
    /// </summary>
    [TestMethod]
    public void Given_ColumnEncryptionEnabledKeyword_When_BuildingConnectionString_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=localhost;Column Encryption Setting=Enabled;";

        // Act
        Action act = () => _ = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>
    /// 驗證連線字串即使指定 Column Encryption Setting=Disabled 仍會拋出 NotSupportedException。
    /// </summary>
    [TestMethod]
    public void Given_ColumnEncryptionDisabledKeyword_When_BuildingConnectionString_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=localhost;Column Encryption Setting=Disabled;";

        // Act
        Action act = () => _ = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>
    /// 驗證連線字串使用 columnEncryption 同義詞時會拋出 NotSupportedException。
    /// </summary>
    [TestMethod]
    public void Given_ColumnEncryptionSynonymKeyword_When_BuildingConnectionString_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=localhost;columnEncryption=Enabled;";

        // Act
        Action act = () => _ = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>
    /// 驗證連線字串指定 Enclave Attestation Url 時會拋出 NotSupportedException。
    /// </summary>
    [TestMethod]
    public void Given_EnclaveAttestationUrlKeyword_When_BuildingConnectionString_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=localhost;Enclave Attestation Url=https://attest.invalid;";

        // Act
        Action act = () => _ = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>
    /// 驗證連線字串指定 Attestation Protocol 時會拋出 NotSupportedException。
    /// </summary>
    [TestMethod]
    public void Given_AttestationProtocolKeyword_When_BuildingConnectionString_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=localhost;Attestation Protocol=AAS;";

        // Act
        Action act = () => _ = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>
    /// 驗證建立 SqlConnection 時若連線字串包含 Always Encrypted 關鍵字會拋出 ArgumentException。
    /// </summary>
    [TestMethod]
    public void Given_AlwaysEncryptedConnectionString_When_ConstructingSqlConnection_Then_ThrowsArgumentException()
    {
        // Arrange
        const string cs = "Server=localhost;Column Encryption Setting=Enabled;";

        // Act
        Action act = () => { using var _ = new SqlConnection(cs); };

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>
    /// 驗證未包含 Always Encrypted 關鍵字之 TLS Mandatory 連線字串可正常解析並保留加密設定。
    /// </summary>
    [TestMethod]
    public void Given_TlsMandatoryConnectionStringWithoutAlwaysEncrypted_When_Building_Then_Succeeds()
    {
        // Arrange
        const string cs = "Server=tcp:127.0.0.1,1433;Database=master;Encrypt=Mandatory;TrustServerCertificate=true;";

        // Act
        var builder = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.AreEqual(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
        Assert.IsTrue(builder.TrustServerCertificate);
    }

    #endregion

    #region 跨平台執行期路徑驗證

    /// <summary>
    /// 驗證 UserAgent.Value 回報正確作業系統識別、驅動識別與 9 段以直線符號分隔之格式。
    /// </summary>
    [TestMethod]
    public void Given_CurrentPlatform_When_ReadingUserAgentValue_Then_ContainsExpectedOsAndNineSegments()
    {
        // Arrange
        string expectedOs = OperatingSystem.IsWindows()
            ? "Windows"
            : OperatingSystem.IsAndroid()
                ? "Android"
                : OperatingSystem.IsLinux()
                    ? "Linux"
                    : string.Empty;

        // Act
        string value = UserAgent.Value;
        string[] parts = value.Split('|');

        // Assert
        Assert.AreEqual(9, parts.Length);
        Assert.AreEqual("MS-MDS", parts[1]);
        if (expectedOs.Length > 0)
        {
            Assert.AreEqual(expectedOs, parts[4]);
        }
    }

    /// <summary>
    /// 驗證 DbConnectionPoolIdentity.GetCurrent() 在目前平台回傳非空且相等一致之身分識別。
    /// </summary>
    [TestMethod]
    public void Given_CurrentPlatform_When_GettingPoolIdentityTwice_Then_ReturnsConsistentNonNullIdentity()
    {
        // Arrange
        // (無額外前置資料)

        // Act
        DbConnectionPoolIdentity first = DbConnectionPoolIdentity.GetCurrent();
        DbConnectionPoolIdentity second = DbConnectionPoolIdentity.GetCurrent();

        // Assert
        Assert.IsNotNull(first);
        Assert.AreEqual(first, second);
    }

    /// <summary>
    /// 驗證 TDS LOGIN7 專用之網路實體位址產生函式回傳長度為 6 位元組。
    /// </summary>
    [TestMethod]
    public void Given_CurrentPlatform_When_GettingTdsNetworkPhysicalAddress_Then_ReturnsSixBytes()
    {
        // Arrange
        const int expectedLength = 6;

        // Act
        byte[] address = TdsParserStaticMethods.GetNetworkPhysicalAddressForTdsLoginOnly();

        // Assert
        Assert.IsNotNull(address);
        Assert.AreEqual(expectedLength, address.Length);
    }

    /// <summary>
    /// 驗證查詢不存在之本機登錄機碼路徑時，ADP.LocalMachineRegistryValue 在所有平台皆安全回傳 null。
    /// </summary>
    [TestMethod]
    public void Given_NonExistentRegistryKey_When_ReadingLocalMachineRegistryValue_Then_ReturnsNull()
    {
        // Arrange
        const string missingSubKey = @"SOFTWARE\MorionSqlClient\NonExistentSubKey_00000000";

        // Act
        object? value = ADP.LocalMachineRegistryValue(missingSubKey, "MissingValue");

        // Assert
        Assert.IsNull(value);
    }

    /// <summary>
    /// 驗證 LocalDB.GetLocalDbInstanceNameFromServerName 依目前作業系統回傳執行個體名稱或 null。
    /// </summary>
    [TestMethod]
    public void Given_LocalDbServerName_When_ParsingInstanceName_Then_MatchesCurrentPlatformContract()
    {
        // Arrange
        const string serverName = @"(localdb)\MSSQLLocalDB";

        // Act
        string? instanceName = LocalDB.GetLocalDbInstanceNameFromServerName(serverName);

        // Assert
        if (OperatingSystem.IsWindows())
        {
            Assert.AreEqual("MSSQLLocalDB", instanceName);
        }
        else
        {
            Assert.IsNull(instanceName);
        }
    }

    /// <summary>
    /// 驗證 LocalDB.GetLocalDBConnectionString 在 Windows 回傳具名管線字串，在非 Windows 拋出 PlatformNotSupportedException。
    /// </summary>
    [TestMethod]
    public void Given_LocalDbInstanceName_When_ResolvingConnectionString_Then_MatchesCurrentPlatformContract()
    {
        // Arrange
        const string instanceName = "MSSQLLocalDB";

        // Act
        string? result = null;
        Exception? caught = null;
        try
        {
            result = LocalDB.GetLocalDBConnectionString(instanceName);
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        // Assert
        if (OperatingSystem.IsWindows())
        {
            Assert.IsNull(caught);
            Assert.IsNotNull(result);
            Assert.IsTrue(result.StartsWith(@"np:\\.\pipe\", StringComparison.OrdinalIgnoreCase), $"Unexpected LocalDB pipe: {result}");
        }
        else
        {
            Assert.IsInstanceOfType(caught, typeof(PlatformNotSupportedException));
        }
    }

    /// <summary>
    /// 驗證連線至已關閉之本機 TCP 連接埠時，SqlConnection.Open() 會正常拋出 SqlException。
    /// </summary>
    [TestMethod]
    public void Given_ClosedLocalTcpPort_When_OpeningSqlConnection_Then_ThrowsSqlException()
    {
        // Arrange
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int closedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        string cs = $"Server=tcp:127.0.0.1,{closedPort};Database=master;User ID=sa;Password=x;Encrypt=Optional;TrustServerCertificate=true;Connect Timeout=1;Pooling=false;";
        using var conn = new SqlConnection(cs);

        // Act
        Action act = () => conn.Open();

        // Assert
        Assert.ThrowsException<SqlException>(act);
    }

    #endregion

    #region OrmTestFixture.ResolveServerTarget 分支覆蓋

    /// <summary>
    /// 驗證 Windows 環境未設定覆寫值時回傳預設伺服器名稱。
    /// </summary>
    [TestMethod]
    public void Given_WindowsWithoutConfiguredServer_When_ResolvingTarget_Then_ReturnsWindowsDefault()
    {
        // Arrange
        const string windowsDefault = @"np:\\.\pipe\sql\query";

        // Act
        string? target = OrmTestFixture.ResolveServerTarget(
            isWindows: true,
            configuredServer: null,
            windowsDefaultServer: windowsDefault);

        // Assert
        Assert.AreEqual(windowsDefault, target);
    }

    /// <summary>
    /// 驗證 Windows 環境有設定覆寫值時回傳去除前後空白之覆寫伺服器名稱。
    /// </summary>
    [TestMethod]
    public void Given_WindowsWithConfiguredServer_When_ResolvingTarget_Then_ReturnsTrimmedOverride()
    {
        // Arrange
        const string configured = "  tcp:127.0.0.1,1433  ";

        // Act
        string? target = OrmTestFixture.ResolveServerTarget(
            isWindows: true,
            configuredServer: configured,
            windowsDefaultServer: @"np:\\.\pipe\sql\query");

        // Assert
        Assert.AreEqual("tcp:127.0.0.1,1433", target);
    }

    /// <summary>
    /// 驗證非 Windows 環境未設定覆寫值且無後備伺服器時回傳 null。
    /// </summary>
    [TestMethod]
    public void Given_NonWindowsWithoutConfigOrFallback_When_ResolvingTarget_Then_ReturnsNull()
    {
        // Arrange
        const string windowsDefault = @"np:\\.\pipe\sql\query";

        // Act
        string? target = OrmTestFixture.ResolveServerTarget(
            isWindows: false,
            configuredServer: "   ",
            windowsDefaultServer: windowsDefault,
            nonWindowsFallbackServer: null);

        // Assert
        Assert.IsNull(target);
    }

    /// <summary>
    /// 驗證非 Windows 環境未設定覆寫值但有後備伺服器時回傳去除前後空白之後備伺服器名稱。
    /// </summary>
    [TestMethod]
    public void Given_NonWindowsWithFallbackServer_When_ResolvingTarget_Then_ReturnsTrimmedFallback()
    {
        // Arrange
        const string fallback = "  tcp:sql.internal,1433  ";

        // Act
        string? target = OrmTestFixture.ResolveServerTarget(
            isWindows: false,
            configuredServer: null,
            windowsDefaultServer: @"(localdb)\MSSQLLocalDB",
            nonWindowsFallbackServer: fallback);

        // Assert
        Assert.AreEqual("tcp:sql.internal,1433", target);
    }

    /// <summary>
    /// 驗證非 Windows 環境有設定覆寫值時優先回傳去除前後空白之覆寫伺服器名稱。
    /// </summary>
    [TestMethod]
    public void Given_NonWindowsWithConfiguredServer_When_ResolvingTarget_Then_ReturnsTrimmedOverride()
    {
        // Arrange
        const string configured = "  tcp:override.internal,1433  ";

        // Act
        string? target = OrmTestFixture.ResolveServerTarget(
            isWindows: false,
            configuredServer: configured,
            windowsDefaultServer: @"(localdb)\MSSQLLocalDB",
            nonWindowsFallbackServer: "tcp:fallback.internal,1433");

        // Assert
        Assert.AreEqual("tcp:override.internal,1433", target);
    }

    #endregion
}
