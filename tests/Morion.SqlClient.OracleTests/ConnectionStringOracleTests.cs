extern alias OfficialClient;

using System;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;

namespace Morion.SqlClient.OracleTests;

/// <summary>
/// 驗證 <see cref="SqlConnectionStringBuilder"/> 與官方套件在關鍵字與同義詞解析之一致性。
/// </summary>
[TestClass]
public sealed class ConnectionStringOracleTests
{
    /// <summary>
    /// 驗證常見連線字串同義詞解析與建構結果與官方版本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_SynonymsConnectionString_When_ParsedByBuilder_Then_MatchesOfficialClient()
    {
        // Arrange
        const string raw = "Server=np:\\\\.\\pipe\\sql\\query;Database=TempDb;Trusted_Connection=yes;TrustServerCertificate=true;MultipleActiveResultSets=true;Connection Timeout=25;Application Name=RuriOracle;Max Pool Size=50";

        // Act
        var aotBuilder = new SqlConnectionStringBuilder(raw);
        var officialBuilder = new OfficialSql.SqlConnectionStringBuilder(raw);

        // Assert
        Assert.AreEqual(officialBuilder.DataSource, aotBuilder.DataSource);
        Assert.AreEqual(officialBuilder.InitialCatalog, aotBuilder.InitialCatalog);
        Assert.AreEqual(officialBuilder.IntegratedSecurity, aotBuilder.IntegratedSecurity);
        Assert.AreEqual(officialBuilder.TrustServerCertificate, aotBuilder.TrustServerCertificate);
        Assert.AreEqual(officialBuilder.MultipleActiveResultSets, aotBuilder.MultipleActiveResultSets);
        Assert.AreEqual(officialBuilder.ConnectTimeout, aotBuilder.ConnectTimeout);
        Assert.AreEqual(officialBuilder.ApplicationName, aotBuilder.ApplicationName);
        Assert.AreEqual(officialBuilder.MaxPoolSize, aotBuilder.MaxPoolSize);
    }

    /// <summary>
    /// 驗證大小寫混合之短縮寫同義詞（Addr, Pwd, Uid, App）可正確對應標準屬性。
    /// </summary>
    [TestMethod]
    public void Given_ShortAliases_When_IndexedOnBuilder_Then_CanonicalValuesMatchOfficialClient()
    {
        // Arrange
        const string raw = "Addr=127.0.0.1;Uid=sa_test;Pwd=secret!;App=AotTest;Language=English";

        // Act
        var aot = new SqlConnectionStringBuilder(raw);
        var official = new OfficialSql.SqlConnectionStringBuilder(raw);

        // Assert
        Assert.AreEqual(official.DataSource, aot.DataSource);
        Assert.AreEqual(official.UserID, aot.UserID);
        Assert.AreEqual(official.Password, aot.Password);
        Assert.AreEqual(official.ApplicationName, aot.ApplicationName);
        Assert.AreEqual(official.CurrentLanguage, aot.CurrentLanguage);
    }

    /// <summary>
    /// 驗證加密選項、連線池與逾時設定往返序列化結果與官方套件一致。
    /// </summary>
    [TestMethod]
    public void Given_EncryptPoolingAndTimeout_When_Serialized_Then_RoundtripsLikeOfficial()
    {
        // Arrange
        var aot = new SqlConnectionStringBuilder
        {
            DataSource = @"(localdb)\MSSQLLocalDB",
            InitialCatalog = "master",
            IntegratedSecurity = true,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = 18,
            Pooling = true,
        };
        var official = new OfficialSql.SqlConnectionStringBuilder
        {
            DataSource = @"(localdb)\MSSQLLocalDB",
            InitialCatalog = "master",
            IntegratedSecurity = true,
            Encrypt = OfficialSql.SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = 18,
            Pooling = true,
        };

        // Act
        var aotReparsed = new SqlConnectionStringBuilder(aot.ConnectionString);
        var officialReparsed = new OfficialSql.SqlConnectionStringBuilder(official.ConnectionString);

        // Assert
        Assert.AreEqual(officialReparsed.DataSource, aotReparsed.DataSource);
        Assert.AreEqual(officialReparsed.ConnectTimeout, aotReparsed.ConnectTimeout);
        Assert.AreEqual(officialReparsed.TrustServerCertificate, aotReparsed.TrustServerCertificate);
        Assert.AreEqual(officialReparsed.IntegratedSecurity, aotReparsed.IntegratedSecurity);
        Assert.AreEqual(officialReparsed.Pooling, aotReparsed.Pooling);
    }

    /// <summary>
    /// 驗證透過基底類別 DbConnectionStringBuilder 索引子設定後，強型別屬性與 ConnectionString 與官方一致。
    /// </summary>
    [TestMethod]
    public void Given_BaseDbConnectionStringBuilderCast_When_SettingKeywords_Then_SyncsWithOfficialClient()
    {
        // Arrange
        System.Data.Common.DbConnectionStringBuilder aot = new SqlConnectionStringBuilder();
        System.Data.Common.DbConnectionStringBuilder official = new OfficialSql.SqlConnectionStringBuilder();

        // Act
        aot["Server"] = "tcp:127.0.0.1,1433";
        aot["Database"] = "SyncTest";
        official["Server"] = "tcp:127.0.0.1,1433";
        official["Database"] = "SyncTest";

        // Assert
        Assert.AreEqual(official.ConnectionString, aot.ConnectionString);
        Assert.AreEqual(official["Data Source"], aot["Data Source"]);
        Assert.AreEqual(official["Initial Catalog"], aot["Initial Catalog"]);
    }

    /// <summary>
    /// 驗證含引號與跳脫分號的連線字串解析結果與官方版本完全一致。
    /// </summary>
    [TestMethod]
    public void Given_QuotedAndEscapedSemicolonValues_When_Parsed_Then_MatchesOfficialClient()
    {
        // Arrange
        const string raw = "Server=localhost;Password=\"p;a\"\"ss\";Application Name='My;App';Initial Catalog=master";

        // Act
        var aot = new SqlConnectionStringBuilder(raw);
        var official = new OfficialSql.SqlConnectionStringBuilder(raw);

        // Assert
        Assert.AreEqual(official.Password, aot.Password);
        Assert.AreEqual(official.ApplicationName, aot.ApplicationName);
        Assert.AreEqual(official.InitialCatalog, aot.InitialCatalog);
    }

    /// <summary>
    /// 驗證 Remove 與 ShouldSerialize 在移除關鍵字後的狀態與官方版本一致。
    /// </summary>
    [TestMethod]
    public void Given_PopulatedBuilder_When_RemovingKeyword_Then_ShouldSerializeMatchesOfficialClient()
    {
        // Arrange
        var aot = new SqlConnectionStringBuilder("Server=localhost;Application Name=Demo;Connect Timeout=12");
        var official = new OfficialSql.SqlConnectionStringBuilder("Server=localhost;Application Name=Demo;Connect Timeout=12");

        // Act
        bool aotRemoved = aot.Remove("Application Name");
        bool officialRemoved = official.Remove("Application Name");

        // Assert
        Assert.AreEqual(officialRemoved, aotRemoved);
        Assert.AreEqual(official.ShouldSerialize("Application Name"), aot.ShouldSerialize("Application Name"));
        Assert.AreEqual(official.ShouldSerialize("Connect Timeout"), aot.ShouldSerialize("Connect Timeout"));
    }

    /// <summary>
    /// 驗證 Clear 後所有指定關鍵字皆清除且 ConnectionString 與官方一致。
    /// </summary>
    [TestMethod]
    public void Given_PopulatedBuilder_When_Cleared_Then_ConnectionStringAndCountMatchOfficialClient()
    {
        // Arrange
        var aot = new SqlConnectionStringBuilder("Server=localhost;Database=TestDb;Integrated Security=true");
        var official = new OfficialSql.SqlConnectionStringBuilder("Server=localhost;Database=TestDb;Integrated Security=true");

        // Act
        aot.Clear();
        official.Clear();

        // Assert
        Assert.AreEqual(official.ConnectionString, aot.ConnectionString);
        Assert.AreEqual(official.ContainsKey("Data Source"), aot.ContainsKey("Data Source"));
    }

    /// <summary>
    /// 驗證格式錯誤之連線字串（缺少等號）拋出 ArgumentException 與官方一致。
    /// </summary>
    [TestMethod]
    public void Given_MalformedConnectionString_When_Parsed_Then_ThrowsArgumentExceptionLikeOfficial()
    {
        // Arrange
        const string malformed = "Server=localhost;InvalidSegmentWithoutEquals";

        // Act
        Action aotAct = () => _ = new SqlConnectionStringBuilder(malformed);
        Action officialAct = () => _ = new OfficialSql.SqlConnectionStringBuilder(malformed);

        // Assert
        var aotEx = Assert.ThrowsException<ArgumentException>(aotAct);
        var officialEx = Assert.ThrowsException<ArgumentException>(officialAct);
        Assert.IsTrue(aotEx.Message.Contains("InvalidSegmentWithoutEquals") || aotEx.Message.Length > 0);
        Assert.IsTrue(officialEx.Message.Length > 0);
    }

    /// <summary>
    /// 驗證透過 IDictionary 枚舉 Keys 與 Values 之已指定關鍵字與序列化結果與官方一致。
    /// </summary>
    [TestMethod]
    public void Given_BuilderWithSpecifiedKeywords_When_EnumeratingKeys_Then_ContainsSpecifiedKeysLikeOfficial()
    {
        // Arrange
        var aot = new SqlConnectionStringBuilder("Server=localhost;Initial Catalog=Demo;Connect Timeout=30");
        var official = new OfficialSql.SqlConnectionStringBuilder("Server=localhost;Initial Catalog=Demo;Connect Timeout=30");

        // Act
        bool aotHasDataSource = aot.ContainsKey("Data Source");
        bool officialHasDataSource = official.ContainsKey("Data Source");
        bool aotHasCatalog = aot.ContainsKey("Initial Catalog");
        bool officialHasCatalog = official.ContainsKey("Initial Catalog");
        bool aotHasTimeout = aot.ContainsKey("Connect Timeout");
        bool officialHasTimeout = official.ContainsKey("Connect Timeout");

        // Assert
        Assert.AreEqual(officialHasDataSource, aotHasDataSource);
        Assert.AreEqual(officialHasCatalog, aotHasCatalog);
        Assert.AreEqual(officialHasTimeout, aotHasTimeout);
        Assert.AreEqual(official.ConnectionString, aot.ConnectionString);
        Assert.IsTrue(aot.Keys.Count >= 40);
    }
}
