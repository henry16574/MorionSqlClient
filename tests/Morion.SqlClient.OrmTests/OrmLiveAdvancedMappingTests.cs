using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>表示含基底欄位之對應父類別。</summary>
public abstract class OrmAuditBase
{
    public int Id { get; set; }
}

/// <summary>表示具備 [SqlConstructor]、[SqlColumn]、[SqlColumnIgnore] 與 required init 屬性之進階對應模型。</summary>
[SqlMap]
public sealed class OrmAdvancedOrder : OrmAuditBase
{
    [SqlConstructor]
    public OrmAdvancedOrder(int id, string code, string ignoredTag = "default-tag")
    {
        Id = id;
        Code = code;
        IgnoredTag = ignoredTag;
    }

    [SqlColumn("OrderCode")]
    public string Code { get; }

    [SqlColumnIgnore]
    public string IgnoredTag { get; }

    public required string Channel { get; init; }
    public OrmOrderStatus Status { get; set; }
}

/// <summary>表示 [SqlMap] record 型別對應模型。</summary>
[SqlMap]
public sealed record OrmOrderRecord(int Id, [property: SqlColumn("Title")] string OrderTitle, decimal Amount);

/// <summary>表示 [SqlMap] struct 值型別對應模型。</summary>
[SqlMap]
public struct OrmMetricStruct
{
    public int Id { get; set; }
    public double Score { get; set; }
}

/// <summary>表示涵蓋現代 .NET 時間與二進位純量型別之對應模型。</summary>
[SqlMap]
public sealed class OrmModernScalarsRow
{
    public Guid KeyId { get; set; }
    public DateOnly BirthDate { get; set; }
    public TimeOnly OpenTime { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public TimeSpan Duration { get; set; }
    public char Grade { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();
    public SqlXml? XmlDoc { get; set; }
}

/// <summary>表示供 TVP 傳入與結果查詢共用的 [SqlRowSource] 模型。</summary>
[SqlRowSource]
public sealed class OrmTvpBatchRow
{
    public int ItemId { get; set; }
    public string Label { get; set; } = string.Empty;
    public decimal Qty { get; set; }
}

/// <summary>表示包含強型別 TVP 集合之參數模型。</summary>
public sealed class OrmTvpCallParam
{
    [SqlParam(TypeName = "dbo.OrmBatchTvpType")]
    public IEnumerable<OrmTvpBatchRow> Rows { get; set; } = Array.Empty<OrmTvpBatchRow>();
}

/// <summary>表示 SQL Server 2025 原生 JSON 與 VECTOR(3) 對應結果模型。</summary>
[SqlMap]
public sealed class OrmAiDocumentRow
{
    public int Id { get; set; }
    public SqlJson DocJson { get; set; } = SqlJson.Null;
    public SqlVector<float> Emb { get; set; }
}

/// <summary>表示 SQL Server 2025 原生 JSON 與 VECTOR(3) 寫入參數模型。</summary>
public sealed class OrmAiInsertParam
{
    public SqlJson DocJson { get; set; } = SqlJson.Null;
    public SqlVector<float> Emb { get; set; }
}

/// <summary>表示具備明確 DbType、Size、Precision 與 Scale 之參數模型。</summary>
public sealed class OrmTypedSqlParam
{
    [SqlParam(DbType = SqlDbType.VarChar, Size = 32)]
    public string Code { get; set; } = string.Empty;

    [SqlParam(Size = 64)]
    public string Label { get; set; } = string.Empty;

    [SqlParam(Precision = 18, Scale = 4)]
    public decimal Amount { get; set; }
}

/// <summary>
/// 驗證即時 SQL Server 下進階型別對應（[SqlConstructor]、繼承、record、struct、文字轉列舉、現代純量、TVP 與 SQL 2025 JSON/VECTOR）。
/// </summary>
[TestClass]
public sealed class OrmLiveAdvancedMappingTests
{
    /// <summary>驗證 [SqlConstructor]、[SqlColumn]、[SqlColumnIgnore]、繼承與 required init 混合具體化。</summary>
    [TestMethod]
    public async Task Given_ConstructorAndRequiredInit_When_QueryFirstAsyncCalled_Then_HydratesAllMembers()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        const string sql = "SELECT 77 AS Id, N'ORD-77' AS OrderCode, N'web' AS Channel, N'SHOULD_IGNORE' AS IgnoredTag, 2 AS Status";

        // Act
        OrmAdvancedOrder order = await conn.QueryFirstAsync<OrmAdvancedOrder>(sql);

        // Assert
        Assert.AreEqual(77, order.Id);
        Assert.AreEqual("ORD-77", order.Code);
        Assert.AreEqual("web", order.Channel);
        Assert.AreEqual("default-tag", order.IgnoredTag);
        Assert.AreEqual(OrmOrderStatus.Paid, order.Status);
    }

    /// <summary>驗證 [SqlMap] record 搭配主建構函式與 [SqlColumn] 重新命名可正確具體化。</summary>
    [TestMethod]
    public async Task Given_SqlMapRecord_When_QueryFirstAsyncCalled_Then_BindsPrimaryConstructor()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);

        // Act
        OrmOrderRecord rec = await conn.QueryFirstAsync<OrmOrderRecord>("SELECT 9 AS Id, N'RecTitle' AS Title, 199.95 AS Amount");

        // Assert
        Assert.AreEqual(9, rec.Id);
        Assert.AreEqual("RecTitle", rec.OrderTitle);
        Assert.AreEqual(199.95m, rec.Amount);
    }

    /// <summary>驗證 [SqlMap] struct 值型別可零反射正確具體化。</summary>
    [TestMethod]
    public async Task Given_SqlMapStruct_When_QueryFirstAsyncCalled_Then_HydratesStructValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);

        // Act
        OrmMetricStruct metric = await conn.QueryFirstAsync<OrmMetricStruct>("SELECT 12 AS Id, CAST(98.5 AS float) AS Score");

        // Assert
        Assert.AreEqual(12, metric.Id);
        Assert.AreEqual(98.5d, metric.Score, 1e-9);
    }

    /// <summary>驗證字串欄位不分大小寫與數字字串皆可正確轉換為列舉。</summary>
    [TestMethod]
    public async Task Given_StringAndNumericEnumColumns_When_QueryAsyncCalled_Then_HydratesEnumValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        const string sql = "SELECT N'shipped' AS Status UNION ALL SELECT N'2' AS Status";

        // Act
        List<OrmOrderStatus> statuses = await conn.QueryAsync<OrmOrderStatus>(sql);

        // Assert
        CollectionAssert.AreEqual(new[] { OrmOrderStatus.Shipped, OrmOrderStatus.Paid }, statuses);
    }

    /// <summary>驗證 Guid、DateOnly、TimeOnly、DateTimeOffset、TimeSpan、char、byte[] 與 SqlXml 往返對應。</summary>
    [TestMethod]
    public async Task Given_ModernClrAndSqlTypes_When_RoundtrippedViaOrm_Then_AllValuesMatch()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        var key = Guid.NewGuid();
        var dOnly = new DateOnly(2026, 11, 20);
        var tOnly = new TimeOnly(9, 30, 45);
        var dt = new DateTime(2026, 11, 20, 9, 30, 45, DateTimeKind.Unspecified);
        var dto = new DateTimeOffset(2026, 11, 20, 9, 30, 45, TimeSpan.FromHours(8));
        var dur = new TimeSpan(1, 2, 3);
        byte[] bytes = { 1, 2, 254, 255 };
        using var xr = XmlReader.Create(new StringReader("<doc><v>ok</v></doc>"));
        var xml = new SqlXml(xr);
        var param = new { KeyId = key, BirthDate = dOnly, OpenTime = tOnly, CreatedAt = dt, ModifiedAt = dto, Duration = dur, Grade = 'A', Payload = bytes, XmlDoc = xml };

        // Act
        OrmModernScalarsRow row = await conn.QueryFirstAsync<OrmModernScalarsRow>(
            "SELECT @KeyId AS KeyId, @BirthDate AS BirthDate, @OpenTime AS OpenTime, @CreatedAt AS CreatedAt, @ModifiedAt AS ModifiedAt, @Duration AS Duration, @Grade AS Grade, @Payload AS Payload, @XmlDoc AS XmlDoc",
            param);

        // Assert
        Assert.AreEqual(key, row.KeyId);
        Assert.AreEqual(dOnly, row.BirthDate);
        Assert.AreEqual(tOnly, row.OpenTime);
        Assert.AreEqual(dt, row.CreatedAt);
        Assert.AreEqual(dto, row.ModifiedAt);
        Assert.AreEqual(dur, row.Duration);
        Assert.AreEqual('A', row.Grade);
        CollectionAssert.AreEqual(bytes, row.Payload);
        Assert.IsNotNull(row.XmlDoc);
        StringAssert.Contains(row.XmlDoc.Value, "<v>ok</v>");
    }

    /// <summary>驗證 [SqlRowSource] 作為強型別 TVP 參數傳入並查詢回原模型。</summary>
    [TestMethod]
    public async Task Given_SqlRowSourceTvpParam_When_QueryAsyncCalled_Then_RoundtripsRowsViaTvp()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.ExecuteAsync(@"
            IF TYPE_ID(N'dbo.OrmBatchTvpType') IS NULL
                CREATE TYPE dbo.OrmBatchTvpType AS TABLE (ItemId INT NOT NULL, Label NVARCHAR(50) NOT NULL, Qty DECIMAL(18,2) NOT NULL);");
        var tvpParam = new OrmTvpCallParam
        {
            Rows = new[]
            {
                new OrmTvpBatchRow { ItemId = 1, Label = "Pen", Qty = 2.50m },
                new OrmTvpBatchRow { ItemId = 2, Label = "Book", Qty = 4.00m }
            }
        };

        // Act
        List<OrmTvpBatchRow> back = await conn.QueryAsync<OrmTvpBatchRow>(
            "SELECT ItemId, Label, Qty FROM @Rows ORDER BY ItemId",
            tvpParam);

        // Assert
        Assert.AreEqual(2, back.Count);
        Assert.AreEqual("Pen", back[0].Label);
        Assert.AreEqual(4.00m, back[1].Qty);
    }

    /// <summary>驗證 SQL 2025 LocalDB 原生 JSON 與 VECTOR(3) 透過編譯期攔截器往返存取。</summary>
    [TestMethod]
    public async Task Given_Sql2025JsonAndVector_When_InsertedAndQueriedViaOrm_Then_RoundtripsNativeTypes()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        string table = "dbo." + OrmTestFixture.UniqueName("OrmAi");
        await conn.ExecuteAsync($"CREATE TABLE {table} (Id INT IDENTITY(1,1) PRIMARY KEY, DocJson JSON NOT NULL, Emb VECTOR(3) NOT NULL);");
        var param = new OrmAiInsertParam
        {
            DocJson = new SqlJson("{\"model\":\"orm-aot\",\"ok\":true}"),
            Emb = new SqlVector<float>(new float[] { 1.25f, -2.5f, 3.75f })
        };

        // Act
        await conn.ExecuteAsync($"INSERT INTO {table} (DocJson, Emb) VALUES (@DocJson, @Emb);", param);
        OrmAiDocumentRow row = await conn.QueryFirstAsync<OrmAiDocumentRow>($"SELECT Id, DocJson, Emb FROM {table}");

        // Assert
        Assert.AreEqual(1, row.Id);
        StringAssert.Contains(row.DocJson.Value, "\"orm-aot\"");
        Assert.AreEqual(3, row.Emb.Length);
        Assert.AreEqual(1.25f, row.Emb.Memory.Span[0], 1e-5f);
    }

    /// <summary>驗證 SqlDynamicParameters.AddJson 與 AddVector 於 SQL 2025 LocalDB 可正確寫入與回讀。</summary>
    [TestMethod]
    public async Task Given_SqlDynamicParametersJsonAndVector_When_QueriedOnLocalDb_Then_MatchesInputValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        string table = "dbo." + OrmTestFixture.UniqueName("OrmAiDyn");
        await conn.ExecuteAsync($"CREATE TABLE {table} (Id INT IDENTITY(1,1) PRIMARY KEY, DocJson JSON NOT NULL, Emb VECTOR(3) NOT NULL);");
        var dp = new SqlDynamicParameters()
            .AddJson("J", "{\"dyn\":1}")
            .AddVector("V", new float[] { 0.5f, 1.5f, 2.5f });

        // Act
        await conn.ExecuteAsync($"INSERT INTO {table} (DocJson, Emb) VALUES (@J, @V);", dp);
        OrmAiDocumentRow row = await conn.QueryFirstAsync<OrmAiDocumentRow>($"SELECT Id, DocJson, Emb FROM {table}");

        // Assert
        StringAssert.Contains(row.DocJson.Value, "\"dyn\"");
        Assert.AreEqual(2.5f, row.Emb.Memory.Span[2], 1e-5f);
    }

    /// <summary>驗證 [SqlParam] 明確指定 DbType、Size、Precision 與 Scale 時可正確執行並回傳結果。</summary>
    [TestMethod]
    public async Task Given_TypedSqlParamWithDbTypeSizePrecisionScale_When_QueriedViaOrm_Then_BindsExactValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        var param = new OrmTypedSqlParam { Code = "ASCII-01", Label = "測試標籤", Amount = 1234.5678m };

        // Act
        (string Code, string Label, decimal Amount) result = await conn.QueryFirstAsync<(string Code, string Label, decimal Amount)>(
            "SELECT @Code AS Code, @Label AS Label, @Amount AS Amount",
            param);

        // Assert
        Assert.AreEqual("ASCII-01", result.Code);
        Assert.AreEqual("測試標籤", result.Label);
        Assert.AreEqual(1234.5678m, result.Amount);
    }
}
