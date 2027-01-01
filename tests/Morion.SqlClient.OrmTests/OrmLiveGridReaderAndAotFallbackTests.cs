using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 撽??單? SQL Server 銝?<see cref="SqlGridReader"/> 憭?蝯??? <c>[MorionSqlAot(false)]</c> ?瑁???楝敺?/// </summary>
[TestClass]
public sealed class OrmLiveGridReaderAndAotFallbackTests
{
    private sealed class UnregisteredFallbackRow
    {
        public int Id { get; set; }
    }

    /// <summary>撽? QueryMultipleAsync 靘?霈??????嚗ist?nbuffered?irst?ingleOrDefault嚗?/summary>
    [TestMethod]
    public async Task Given_MultiResultBatch_When_ReadSequentiallyViaGridReader_Then_ReadsAllResultSets()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        const string sql = @"
            SELECT 1 AS Id, N'A' AS Title, 10.00 AS Amount UNION ALL SELECT 2, N'B', 20.00;
            SELECT 100 UNION ALL SELECT 200;
            SELECT N'OnlyOne';
            SELECT CAST(NULL AS INT) WHERE 1=0;";

        // Act
        await using SqlGridReader grid = await conn.QueryMultipleAsync(sql);
        List<OrmOrderRecord> first = await grid.ReadAsync<OrmOrderRecord>();
        var streamed = new List<int>();
        await foreach (int n in grid.ReadUnbufferedAsync<int>())
        {
            streamed.Add(n);
        }
        string third = await grid.ReadFirstAsync<string>();
        int? fourth = await grid.ReadSingleOrDefaultAsync<int?>();

        // Assert
        Assert.AreEqual(2, first.Count);
        CollectionAssert.AreEqual(new[] { 100, 200 }, streamed);
        Assert.AreEqual("OnlyOne", third);
        Assert.IsNull(fourth);
    }

    /// <summary>撽??郊 QueryMultiple 霈????????ReadFirst/ReadSingle??/summary>
    [TestMethod]
    public async Task Given_MultiResultBatch_When_ReadSynchronouslyViaGridReader_Then_ReadsAllResultSets()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT 1 AS Id, 5.5E0 AS Score; SELECT 42; SELECT N'Single';";

        // Act
        using SqlGridReader grid = conn.QueryMultiple(sql);
        List<OrmMetricStruct> metrics = grid.Read<OrmMetricStruct>();
        int second = grid.ReadFirst<int>();
        string third = grid.ReadSingle<string>();

        // Assert
        Assert.AreEqual(1, metrics.Count);
        Assert.AreEqual(5.5d, metrics[0].Score, 1e-9);
        Assert.AreEqual(42, second);
        Assert.AreEqual("Single", third);
    }

    /// <summary>撽? SqlGridReader ??????敺??ReadAsync ???喟征皜??/summary>
    [TestMethod]
    public async Task Given_ExhaustedGridReader_When_ReadAsyncCalled_Then_ReturnsEmptyList()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 1");
        _ = await grid.ReadAsync<int>();

        // Act
        List<int> extra = await grid.ReadAsync<int>();

        // Assert
        Assert.AreEqual(0, extra.Count);
    }

    /// <summary>撽? SqlGridReader ??????敺??ReadFirstAsync ????InvalidOperationException??/summary>
    [TestMethod]
    public async Task Given_ExhaustedGridReader_When_ReadFirstAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 1");
        _ = await grid.ReadAsync<int>();

        // Act
        Func<Task> act = async () => await grid.ReadFirstAsync<int>();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>撽? SqlGridReader ?剝? SqlDynamicParameters ??DisposeAsync ???霈 Output ???/summary>
    [TestMethod]
    public async Task Given_GridReaderWithOutputParam_When_DisposedAsync_Then_ReadsBackOutputParameter()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string proc = "dbo." + OrmTestFixture.UniqueName("GridProc");
        await conn.ExecuteAsync($"CREATE PROCEDURE {proc} @OutSum INT OUTPUT AS BEGIN SELECT 10; SET @OutSum = 777; END;");
        var dp = new SqlDynamicParameters().Add("OutSum", 0, SqlDbType.Int, ParameterDirection.Output);
        int rowVal;

        // Act
        await using (SqlGridReader grid = await conn.QueryMultipleAsync(proc, dp, commandType: CommandType.StoredProcedure))
        {
            rowVal = await grid.ReadSingleAsync<int>();
        }

        // Assert
        Assert.AreEqual(10, rowVal);
        Assert.AreEqual(777, dp.Get<int>("OutSum"));
    }

    /// <summary>撽?璅? [MorionSqlAot(false)] ??? SqlRowMapperRegistry ??SqlDynamicParameters ?瑁???楝敺?/summary>
    [TestMethod]
    [MorionSqlAot(false)]
    public async Task Given_MorionSqlAotFalseAndRegisteredMapper_When_QueryAsyncCalled_Then_FallsBackToRegistry()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        var dp = new SqlDynamicParameters().Add("Id", 5).Add("Title", "Fallback").Add("Amt", 88.50m);

        // Act
        OrmOrderRecord row = await conn.QueryFirstAsync<OrmOrderRecord>(
            "SELECT @Id AS Id, @Title AS Title, @Amt AS Amount",
            dp);

        // Assert
        Assert.AreEqual(5, row.Id);
        Assert.AreEqual("Fallback", row.OrderTitle);
        Assert.AreEqual(88.50m, row.Amount);
    }

    /// <summary>撽? [MorionSqlAot(false)] 銝??芾酉???亙??QueryAsync ??? InvalidOperationException??/summary>
    [TestMethod]
    [MorionSqlAot(false)]
    public async Task Given_MorionSqlAotFalseAndUnregisteredType_When_QueryAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);

        // Act
        Func<Task> act = async () => await conn.QueryAsync<UnregisteredFallbackRow>("SELECT 1 AS Id");

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>撽? [MorionSqlAot(false)] 銝?亙???亙??詨銵?ExecuteAsync ??? NotSupportedException??/summary>
    [TestMethod]
    [MorionSqlAot(false)]
    public async Task Given_MorionSqlAotFalseAndAnonymousParam_When_ExecuteAsyncCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);

        // Act
        Func<Task> act = async () => await conn.ExecuteAsync("SELECT @X", new { X = 1 });

        // Assert
        await Assert.ThrowsExceptionAsync<NotSupportedException>(act);
    }
}
