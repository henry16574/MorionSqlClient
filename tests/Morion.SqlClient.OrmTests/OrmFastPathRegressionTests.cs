// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供快速路徑回歸測試使用之 [SqlRowSource] 批次寫入模型。</summary>
[SqlRowSource]
public sealed class FastPathBulkRow
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsActive { get; set; }
    public string? Note { get; set; }
}

/// <summary>供快速路徑回歸測試使用之 [SqlMap] 查詢模型。</summary>
[SqlMap]
public sealed class FastPathOrderDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}

/// <summary>
/// 驗證零配置熱路徑快取與快速路徑回歸（BulkCopy 背壓、Metadata 快取保留、
/// AsyncState 池化、ORM 單狀態機融合、SqlBatch RPC 池歸還與混合 CommandType、
/// ConnStrBuilder 懶惰切片與 SQL 2025 UTF-8 JSON 雙模式直解）。
/// </summary>
[TestClass]
public sealed class OrmFastPathRegressionTests
{
    /// <summary>
    /// 測試 SqlBulkCopy 寫入 5,000 列並觸發列級背壓時，資料完整性與筆數須完全正確。
    /// </summary>
    [TestMethod]
    public async Task Given_5000TypedRows_When_BulkCopyingWithBackpressure_Then_AllRowsPersistedExactly()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("""
            CREATE TABLE #FastPathBulk (
                Id INT NOT NULL,
                Code NVARCHAR(40) NOT NULL,
                Amount DECIMAL(18, 2) NOT NULL,
                CreatedAt DATETIME2(7) NOT NULL,
                IsActive BIT NOT NULL,
                Note NVARCHAR(100) NULL
            );
            """, conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        var dt = new DateTime(2026, 1, 15, 8, 30, 0, DateTimeKind.Unspecified);
        var rows = new List<FastPathBulkRow>(5000);
        for (int i = 1; i <= 5000; i++)
        {
            rows.Add(new FastPathBulkRow
            {
                Id = i,
                Code = $"ORD-{i:D6}",
                Amount = i * 1.25m,
                CreatedAt = dt,
                IsActive = (i & 1) == 0,
                Note = i % 4 == 0 ? null : $"Note-{i:D5}",
            });
        }

        // Act
        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#FastPathBulk", BatchSize = 5000 })
        {
            await bulk.WriteToServerAsync(rows);
        }

        // Assert
        await using var chk = new SqlCommand("SELECT COUNT(*), SUM(Amount) FROM #FastPathBulk;", conn);
        await using SqlDataReader r = await chk.ExecuteReaderAsync();
        Assert.IsTrue(await r.ReadAsync());
        Assert.AreEqual(5000, r.GetInt32(0));
        Assert.AreEqual(5000m * 5001m / 2m * 1.25m, r.GetDecimal(1));
    }

    /// <summary>
    /// 測試連線池重複開啟執行純量與不同欄位結構查詢時，保留 Metadata 快取不應導致資料錯位。
    /// </summary>
    [TestMethod]
    public async Task Given_PooledConnection_When_RepeatingScalarAndVaryingSchemasAcrossResets_Then_ReturnsExactValues()
    {
        // Arrange
        string poolCs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString) { Pooling = true, MaxPoolSize = 4 }.ConnectionString;
        int sum = 0;

        // Act
        for (int i = 0; i < 20; i++)
        {
            await using var conn = new SqlConnection(poolCs);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(i % 2 == 0 ? "SELECT 1;" : "SELECT 2, N'abc';", conn);
            sum += Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        // Assert
        Assert.AreEqual(30, sum);
    }

    /// <summary>
    /// 測試單一 SqlBatch 同時包含 Text（含無參數與單參數）與 StoredProcedure 命令時，應正確執行且不互相覆寫 CommandType。
    /// </summary>
    [TestMethod]
    public async Task Given_SqlBatchWithMixedCommandTypes_When_Executed_Then_AllCommandsSucceed()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var batch = new SqlBatch(conn);
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 100;"));
        var paramCmd = new SqlBatchCommand("SELECT @v + 5;");
        paramCmd.Parameters.Add(new SqlParameter("@v", SqlDbType.Int) { Value = 20 });
        batch.BatchCommands.Add(paramCmd);
        var procCmd = new SqlBatchCommand("sys.sp_executesql") { CommandType = CommandType.StoredProcedure };
        procCmd.Parameters.Add(new SqlParameter("@stmt", SqlDbType.NVarChar, 64) { Value = "SELECT 7;" });
        batch.BatchCommands.Add(procCmd);
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 3;"));
        var results = new List<int>();

        // Act
        await using SqlDataReader r = await batch.ExecuteReaderAsync();
        do
        {
            if (await r.ReadAsync())
            {
                results.Add(r.GetInt32(0));
            }
        }
        while (await r.NextResultAsync());

        // Assert
        CollectionAssert.AreEqual(new[] { 100, 25, 7, 3 }, results);
    }

    /// <summary>
    /// 測試重複建立與 Dispose 多個 SqlBatch 時，池化 _batchCommand 與 _SqlRPC 歸還後應可正常復用。
    /// </summary>
    [TestMethod]
    public async Task Given_RepeatedSqlBatchDisposal_When_ExecutingSubsequentBatches_Then_ProducesCorrectSums()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        long total = 0;

        // Act
        for (int iter = 0; iter < 15; iter++)
        {
            await using var batch = new SqlBatch(conn);
            int cmdCount = (iter % 3 == 0) ? 10 : 3;
            for (int k = 0; k < cmdCount; k++)
            {
                var bc = new SqlBatchCommand("SELECT @v + 1;");
                bc.Parameters.Add(new SqlParameter("@v", SqlDbType.Int) { Value = iter + k });
                batch.BatchCommands.Add(bc);
            }
            await using SqlDataReader r = await batch.ExecuteReaderAsync();
            do
            {
                if (await r.ReadAsync()) total += r.GetInt32(0);
            }
            while (await r.NextResultAsync());
        }

        // Assert
        Assert.IsTrue(total > 0);
        Assert.AreEqual(860L, total);
    }

    /// <summary>
    /// 測試 SqlConnectionStringBuilder 懶惰切片於讀取、覆寫、重設及重建連線字串時行為須完全一致。
    /// </summary>
    [TestMethod]
    public void Given_ConnectionStringWithLazySlices_When_ReadingOverwritingAndRebuilding_Then_PreservesExactValues()
    {
        // Arrange
        const string raw = "Server=tcp:127.0.0.1,1433;Database=AppDb;User ID=sa;Workstation ID=WS01;Application Name=MorionApp;TrustServerCertificate=True";
        var builder = new SqlConnectionStringBuilder(raw);

        // Act
        string ds = builder.DataSource;
        string db = builder.InitialCatalog;
        string uid = builder.UserID;
        string ws = builder.WorkstationID;
        string app = builder.ApplicationName;
        builder.InitialCatalog = "NewDb";
        string rebuilt = builder.ConnectionString;
        builder.Remove("Application Name");
        string afterRemove = builder.ApplicationName;

        // Assert
        Assert.AreEqual("tcp:127.0.0.1,1433", ds);
        Assert.AreEqual("AppDb", db);
        Assert.AreEqual("sa", uid);
        Assert.AreEqual("WS01", ws);
        Assert.AreEqual("MorionApp", app);
        StringAssert.Contains(rebuilt, "Initial Catalog=NewDb");
        StringAssert.Contains(rebuilt, "Data Source=tcp:127.0.0.1,1433");
        Assert.AreEqual("Core Microsoft SqlClient Data Provider", afterRemove);
    }

    /// <summary>
    /// 測試融合單狀態機 ORM 管線之 QueryFirstOrDefaultAsync、QueryAsync、QuerySingleAsync 與取消權杖可正常運作。
    /// </summary>
    [TestMethod]
    public async Task Given_OpenConnection_When_CallingFusedOrmQueriesWithAndWithoutCancel_Then_ReturnsExpectedResults()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        const string singleSql = "SELECT 7 AS Id, N'A1' AS Code, CAST(12.50 AS DECIMAL(10, 2)) AS Amount;";
        const string listSql = "SELECT 1 AS Id, N'X' AS Code, CAST(1.00 AS DECIMAL(10, 2)) AS Amount UNION ALL SELECT 2, N'Y', CAST(2.50 AS DECIMAL(10, 2));";

        // Act
        FastPathOrderDto? first = await conn.QueryFirstOrDefaultAsync<FastPathOrderDto>(singleSql);
        FastPathOrderDto single = await conn.QuerySingleAsync<FastPathOrderDto>(singleSql, cancellationToken: cts.Token);
        List<FastPathOrderDto> list = await conn.QueryAsync<FastPathOrderDto>(listSql, cancellationToken: cts.Token);

        // Assert
        Assert.IsNotNull(first);
        Assert.AreEqual(7, first.Id);
        Assert.AreEqual("A1", first.Code);
        Assert.AreEqual(12.50m, single.Amount);
        Assert.AreEqual(2, list.Count);
        Assert.AreEqual("Y", list[1].Code);
    }

    /// <summary>
    /// 測試 SQL Server 2025 json 欄位透過 GetSqlJson / GetString（直解字串）與 TryGetJsonUtf8Span（原始 UTF-8）雙模式皆回傳正確內容。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbJsonRow_When_ReadingViaDirectStringAndZeroCopyUtf8Modes_Then_BothSucceedAccurately()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT CAST(N'{\"a\":1}' AS json), CAST(N'{\"b\":2}' AS json), CAST(N'{\"c\":3}' AS json);",
            conn);
        await using SqlDataReader r = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await r.ReadAsync());

        // Act
        SqlJson j0 = r.GetSqlJson(0);
        string s1 = r.GetString(1);
        bool ok2 = r.TryGetJsonUtf8Span(2, out ReadOnlySpan<byte> utf8Span);
        using JsonDocument doc2 = JsonDocument.Parse(utf8Span.ToArray());

        // Assert
        Assert.AreEqual("{\"a\":1}", j0.Value);
        Assert.AreEqual("{\"b\":2}", s1);
        Assert.IsTrue(ok2);
        Assert.AreEqual(3, doc2.RootElement.GetProperty("c").GetInt32());
    }
}
