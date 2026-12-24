using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>表示用於驗證 OPT-5 結構描述權杖與欄位順序快取安全性的對應模型。</summary>
[SqlMap]
public sealed class OrmSchemaOrderDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public double Score { get; set; }
}

/// <summary>表示用於驗證非緩衝串流結束後回讀輸出參數之強型別參數模型。</summary>
public sealed class OrmUnbufOutParam
{
    public int Seed { get; set; }

    [SqlParam("TotalOut", Direction = ParameterDirection.Output)]
    public int TotalOut { get; set; }
}

/// <summary>
/// 驗證 OPT-5/OPT-6 非緩衝串流 (<see cref="SqlOrmUnbufferedQuery{T, TParam, TOrd, TMat}"/>)、取消、資源歸還、輸出回讀及結構描述權杖快取安全性。
/// </summary>
[TestClass]
public sealed class OrmFastPathAndUnbufferedTests
{
    private static Task<List<OrmSchemaOrderDto>> QuerySchemaDtosAsync(SqlConnection conn, string sql)
        => conn.QueryAsync<OrmSchemaOrderDto>(sql);

    /// <summary>驗證未預先開啟的連線於 QueryUnbufferedAsync 提前 break 時應正常停止並關閉連線。</summary>
    [TestMethod]
    public async Task Given_ClosedConnection_When_QueryUnbufferedAsyncBreaksEarly_Then_YieldsFirstAndClosesConnection()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        int first = 0;

        // Act
        await foreach (int v in conn.QueryUnbufferedAsync<int>("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3"))
        {
            first = v;
            break;
        }

        // Assert
        Assert.AreEqual(1, first);
        Assert.AreEqual(ConnectionState.Closed, conn.State);
    }

    /// <summary>驗證已開啟的連線於 QueryUnbufferedAsync 提前 break 後應維持開啟且能乾淨重用集區化命令。</summary>
    [TestMethod]
    public async Task Given_OpenConnection_When_QueryUnbufferedAsyncBreaksEarly_Then_ConnectionOpenAndNextQuerySucceeds()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await foreach (int _ in conn.QueryUnbufferedAsync<int>("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3"))
        {
            break;
        }

        // Act
        int next = await conn.ExecuteScalarAsync<int>("SELECT @V", new { V = 99 });

        // Assert
        Assert.AreEqual(ConnectionState.Open, conn.State);
        Assert.AreEqual(99, next);
    }

    /// <summary>驗證傳入已取消的 CancellationToken 至 QueryUnbufferedAsync 時應立即拋出 OperationCanceledException。</summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_QueryUnbufferedAsyncEnumerated_Then_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Func<Task> act = async () =>
        {
            await foreach (int _ in conn.QueryUnbufferedAsync<int>("SELECT 1", cancellationToken: cts.Token))
            {
            }
        };

        // Assert
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(act);
    }

    /// <summary>驗證透過 WithCancellation 串接不同權杖並於串流中途取消時應拋出 OperationCanceledException 且釋放資源。</summary>
    [TestMethod]
    public async Task Given_LinkedCancellation_When_CanceledMidStream_Then_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        using var ctorCts = new CancellationTokenSource();
        using var enumCts = new CancellationTokenSource();
        int count = 0;

        // Act
        Func<Task> act = async () =>
        {
            await foreach (int _ in conn.QueryUnbufferedAsync<int>("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3", cancellationToken: ctorCts.Token)
                .WithCancellation(enumCts.Token))
            {
                count++;
                enumCts.Cancel();
            }
        };

        // Assert
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(act);
        Assert.AreEqual(1, count);
    }

    /// <summary>驗證 QueryUnbufferedAsync 完整列舉後應觸發強型別 Output 參數回寫。</summary>
    [TestMethod]
    public async Task Given_TypedOutputParam_When_QueryUnbufferedAsyncCompletes_Then_ReadsBackOutputParam()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        var param = new OrmUnbufOutParam { Seed = 7 };
        var rows = new List<int>();

        // Act
        await foreach (int v in conn.QueryUnbufferedAsync<int>("SELECT 10 UNION ALL SELECT 20; SET @TotalOut = @Seed * 3;", param))
        {
            rows.Add(v);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { 10, 20 }, rows);
        Assert.AreEqual(21, param.TotalOut);
    }

    /// <summary>驗證 QueryUnbufferedAsync 搭配 SqlDynamicParameters 完整列舉後應回寫 Output 字串。</summary>
    [TestMethod]
    public async Task Given_DynamicOutputParam_When_QueryUnbufferedAsyncCompletes_Then_ReadsBackOutputString()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        var dp = new SqlDynamicParameters().Add("Msg", null, SqlDbType.NVarChar, ParameterDirection.Output, size: 20);
        var rows = new List<int>();

        // Act
        await foreach (int v in conn.QueryUnbufferedAsync<int>("SELECT 1 UNION ALL SELECT 2; SET @Msg = N'done';", dp))
        {
            rows.Add(v);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { 1, 2 }, rows);
        Assert.AreEqual("done", dp.Get<string>("Msg"));
    }

    /// <summary>驗證 QueryUnbufferedAsync 面對 0 筆結果集時應回傳空串流並正確完成。</summary>
    [TestMethod]
    public async Task Given_ZeroRowQuery_When_QueryUnbufferedAsyncEnumerated_Then_YieldsEmptySequence()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        var rows = new List<int>();

        // Act
        await foreach (int v in conn.QueryUnbufferedAsync<int>("SELECT 1 WHERE 1=0"))
        {
            rows.Add(v);
        }

        // Assert
        Assert.AreEqual(0, rows.Count);
    }

    /// <summary>驗證對同一 QueryUnbufferedAsync 回傳物件二次列舉時應建立獨立列舉器並完整輸出所有資料。</summary>
    [TestMethod]
    public async Task Given_UnbufferedEnumerable_When_EnumeratedTwice_Then_SecondPassYieldsAllRows()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        IAsyncEnumerable<int> stream = conn.QueryUnbufferedAsync<int>("SELECT 5 UNION ALL SELECT 6");
        var firstPass = new List<int>();
        await foreach (int v in stream)
        {
            firstPass.Add(v);
        }
        var secondPass = new List<int>();

        // Act
        await foreach (int v in stream)
        {
            secondPass.Add(v);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { 5, 6 }, firstPass);
        CollectionAssert.AreEqual(new[] { 5, 6 }, secondPass);
    }

    /// <summary>驗證 SqlGridReader.ReadUnbufferedAsync 跨多個結果集串流讀取各別型別資料。</summary>
    [TestMethod]
    public async Task Given_MultiResultBatch_When_ReadUnbufferedAsyncCalledAcrossSets_Then_StreamsEachResultSet()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 10 UNION ALL SELECT 20; SELECT N'A' UNION ALL SELECT N'B';");
        var ints = new List<int>();
        var strings = new List<string>();

        // Act
        await foreach (int n in grid.ReadUnbufferedAsync<int>())
        {
            ints.Add(n);
        }
        await foreach (string s in grid.ReadUnbufferedAsync<string>())
        {
            strings.Add(s);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { 10, 20 }, ints);
        CollectionAssert.AreEqual(new[] { "A", "B" }, strings);
    }

    /// <summary>驗證同一查詢連續執行兩次命中 SchemaToken 快取時應精準對應各欄位。</summary>
    [TestMethod]
    public async Task Given_IdenticalQueryRepeated_When_SchemaTokenCached_Then_MapsSecondRunAccurately()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT 1 AS Id, N'Alpha' AS Name, CAST(1.5 AS float) AS Score";
        _ = await QuerySchemaDtosAsync(conn, sql);

        // Act
        List<OrmSchemaOrderDto> rows = await QuerySchemaDtosAsync(conn, sql);

        // Assert
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(1, rows[0].Id);
        Assert.AreEqual("Alpha", rows[0].Name);
        Assert.AreEqual(1.5d, rows[0].Score, 1e-9);
    }

    /// <summary>驗證同一呼叫點先執行全欄位查詢再改以不同欄位順序與子集合查詢時不應發生殘留欄位索引錯位。</summary>
    [TestMethod]
    public async Task Given_ReorderedSubsetColumnsOnSameCallSite_When_QueriedAfterFullQuery_Then_ZeroStaleOrdinalBleed()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        _ = await QuerySchemaDtosAsync(conn, "SELECT 1 AS Id, N'First' AS Name, CAST(9.5 AS float) AS Score");

        // Act
        List<OrmSchemaOrderDto> rows = await QuerySchemaDtosAsync(conn, "SELECT CAST(4.25 AS float) AS Score, 2 AS Id");

        // Assert
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(2, rows[0].Id);
        Assert.AreEqual(4.25d, rows[0].Score, 1e-9);
        Assert.AreEqual(string.Empty, rows[0].Name);
    }
}
