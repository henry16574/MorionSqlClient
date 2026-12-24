// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供融合非同步預存程序輸出參數回讀測試使用之強型別參數模型。</summary>
public sealed class FusedProcOutputParam
{
    public int RowCount { get; set; }

    [SqlParam("OutTotal", Direction = ParameterDirection.Output)]
    public int OutTotal { get; set; }

    [SqlParam("RetVal", Direction = ParameterDirection.ReturnValue)]
    public int RetVal { get; set; }
}

/// <summary>供融合非同步預存程序輸出參數回讀測試使用之結果列模型。</summary>
[SqlMap]
public struct FusedProcRow
{
    public int Id { get; set; }
    public int Value { get; set; }
}

/// <summary>
/// 驗證已開啟連線之融合非同步查詢（Fused Async）於回傳結果集後正確讀回 <c>OUTPUT</c> 與 <c>ReturnValue</c> 參數，
/// 以及緩衝區過短例外與串流中途取消後同一連線之狀態復原能力。
/// </summary>
[TestClass]
public sealed class FusedAsyncOutputAndRecoveryTests
{
    private static async Task<string> CreateRowsAndOutputProcAsync(SqlConnection conn)
    {
        string procName = "dbo." + OrmTestFixture.UniqueName("usp_FusedRowsOut");
        await conn.ExecuteAsync($@"
            CREATE PROCEDURE {procName}
                @RowCount INT,
                @OutTotal INT OUTPUT
            AS
            BEGIN
                SET NOCOUNT ON;
                WAITFOR DELAY '00:00:00.005';
                SET @OutTotal = @RowCount * 100 + 7;
                IF @RowCount > 0
                BEGIN
                    SELECT TOP (@RowCount)
                        CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS Id,
                        CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) * 10 AS INT) AS Value
                    FROM sys.all_objects;
                END
                ELSE
                BEGIN
                    SELECT CAST(0 AS INT) AS Id, CAST(0 AS INT) AS Value WHERE 1 = 0;
                END
                RETURN 42;
            END;");
        return procName;
    }

    #region 融合非同步 OUTPUT 與 ReturnValue 回讀測試

    /// <summary>驗證已開啟連線以 SqlDynamicParameters 執行 QueryAsync 時，須於 Reader 釋放後正確回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningRowsAndOutput_When_QueryAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 3)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);

        // Act
        List<FusedProcRow> rows = await conn.QueryAsync<FusedProcRow>(proc, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(3, rows.Count);
        Assert.AreEqual(30, rows[2].Value);
        Assert.AreEqual(307, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證已開啟連線以強型別 [SqlParam] 模型執行 QueryAsync 時，須正確回寫 Output 與 ReturnValue 屬性。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndTypedParamModel_When_QueryAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var param = new FusedProcOutputParam { RowCount = 2 };

        // Act
        List<FusedProcRow> rows = await conn.QueryAsync<FusedProcRow>(proc, param, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual(207, param.OutTotal);
        Assert.AreEqual(42, param.RetVal);
    }

    /// <summary>驗證已開啟連線執行 QueryFirstOrDefaultAsync 取得單列結果時，須正確回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningRowsAndOutput_When_QueryFirstOrDefaultAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 2)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);

        // Act
        FusedProcRow row = await conn.QueryFirstOrDefaultAsync<FusedProcRow>(proc, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(1, row.Id);
        Assert.AreEqual(10, row.Value);
        Assert.AreEqual(207, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證已開啟連線執行 QueryFirstOrDefaultAsync 遇空結果集時，仍須正確回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningEmptyRowsAndOutput_When_QueryFirstOrDefaultAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 0)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);

        // Act
        FusedProcRow row = await conn.QueryFirstOrDefaultAsync<FusedProcRow>(proc, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(0, row.Id);
        Assert.AreEqual(7, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證已開啟連線執行 QueryIntoAsync(Memory) 時，須於寫入緩衝並釋放 Reader 後正確回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningRowsAndOutput_When_QueryIntoMemoryAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 4)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);
        var destination = new FusedProcRow[8];

        // Act
        int count = await conn.QueryIntoAsync(proc, destination.AsMemory(), dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(4, count);
        Assert.AreEqual(40, destination[3].Value);
        Assert.AreEqual(407, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證已開啟連線執行 QueryIntoAsync(List) 時，須正確附加列資料並回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningRowsAndOutput_When_QueryIntoListAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 3)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);
        var destination = new List<FusedProcRow>(4);

        // Act
        int count = await conn.QueryIntoAsync(proc, destination, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(3, count);
        Assert.AreEqual(3, destination.Count);
        Assert.AreEqual(307, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證已開啟連線執行 QueryEachAsync 時，須逐列回呼並於完成後正確回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningRowsAndOutput_When_QueryEachAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 3)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);
        int sum = 0;

        // Act
        int count = await conn.QueryEachAsync<FusedProcRow>(proc, r => sum += r.Value, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(3, count);
        Assert.AreEqual(60, sum);
        Assert.AreEqual(307, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證已開啟連線執行 QueryAggregateAsync 時，須正確彙總並回讀 OUTPUT 與 ReturnValue。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndProcReturningRowsAndOutput_When_QueryAggregateAsyncCalled_Then_ReadsBackOutputAndReturnValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string proc = await CreateRowsAndOutputProcAsync(conn);
        var dp = new SqlDynamicParameters(3)
            .Add("RowCount", 4)
            .Add("OutTotal", 0, SqlDbType.Int, ParameterDirection.Output)
            .Add("RetVal", 0, SqlDbType.Int, ParameterDirection.ReturnValue);

        // Act
        int total = await conn.QueryAggregateAsync<FusedProcRow, int>(proc, 0, static (acc, r) => acc + r.Value, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(100, total);
        Assert.AreEqual(407, dp.Get<int>("OutTotal"));
        Assert.AreEqual(42, dp.Get<int>("RetVal"));
    }

    #endregion

    #region 緩衝區溢位與中途取消之連線復原測試

    /// <summary>驗證同步 QueryInto(Span) 因目標緩衝區過短拋出 ArgumentException 後，同一連線仍可乾淨執行後續查詢。</summary>
    [TestMethod]
    public void Given_TooShortSpanDestination_When_QueryIntoThrowsArgumentException_Then_SameConnectionRemainsUsable()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        var smallBuffer = new FusedProcRow[2];
        ArgumentException? overflowException = null;

        // Act
        try
        {
            _ = conn.QueryInto<FusedProcRow>(
                "SELECT TOP (50) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS Id, 1 AS Value FROM sys.all_objects;",
                smallBuffer);
        }
        catch (ArgumentException ex)
        {
            overflowException = ex;
        }
        int followUp = conn.QuerySingle<int>("SELECT 99;");

        // Assert
        Assert.IsNotNull(overflowException);
        Assert.AreEqual(99, followUp);
    }

    /// <summary>驗證非同步 QueryIntoAsync(Memory) 因目標緩衝區過短拋出 ArgumentException 後，同一連線仍可乾淨執行後續查詢。</summary>
    [TestMethod]
    public async Task Given_TooShortMemoryDestination_When_QueryIntoAsyncThrowsArgumentException_Then_SameConnectionRemainsUsable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var smallBuffer = new FusedProcRow[2];
        ArgumentException? overflowException = null;

        // Act
        try
        {
            _ = await conn.QueryIntoAsync<FusedProcRow>(
                "SELECT TOP (50) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS INT) AS Id, 1 AS Value FROM sys.all_objects;",
                smallBuffer.AsMemory());
        }
        catch (ArgumentException ex)
        {
            overflowException = ex;
        }
        int followUp = await conn.QuerySingleAsync<int>("SELECT 123;");

        // Assert
        Assert.IsNotNull(overflowException);
        Assert.AreEqual(123, followUp);
    }

    /// <summary>驗證長時間查詢於執行期間經 CancellationToken 取消後，會拋出取消例外且後續連線查詢仍正常運作。</summary>
    [TestMethod]
    public async Task Given_SlowQuery_When_CancelledViaCancellationToken_Then_ThrowsAndSubsequentQuerySucceeds()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        Exception? cancelException = null;

        // Act
        try
        {
            _ = await conn.QueryAsync<FusedProcRow>(
                "WAITFOR DELAY '00:00:05'; SELECT 1 AS Id, 2 AS Value;",
                cancellationToken: cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SqlException)
        {
            cancelException = ex;
        }
        int followUp = await conn.QuerySingleAsync<int>("SELECT 77;");

        // Assert
        Assert.IsNotNull(cancelException);
        Assert.AreEqual(77, followUp);
    }

    #endregion
}
