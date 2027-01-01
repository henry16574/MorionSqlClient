// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 OPT-10 低延遲引擎最佳化（黏性逾時計時器、非 MARS 單槽追蹤、非 async 快速命令入口與直接非同步讀取）。
/// </summary>
[TestClass]
public sealed class LowLatencyEngineTests
{
    #region OPT-10A 黏性逾時計時器測試

    /// <summary>
    /// 測試較長逾時 (30s) 後緊接著執行較短逾時 (1s) 之查詢時，黏性計時器應正確縮短並觸發逾時。
    /// </summary>
    [TestMethod]
    public async Task Given_LongTimeoutThenShortTimeout_When_QueryExceedsShortTimeout_Then_ThrowsTimeoutSqlException()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var warmup = new SqlCommand("SELECT 1;", conn) { CommandTimeout = 30 };
        _ = await warmup.ExecuteScalarAsync();
        using var slow = new SqlCommand("WAITFOR DELAY '00:00:04'; SELECT 1;", conn) { CommandTimeout = 1 };
        var sw = Stopwatch.StartNew();

        // Act
        Func<Task> act = async () => await slow.ExecuteScalarAsync();

        // Assert
        SqlException ex = await Assert.ThrowsExceptionAsync<SqlException>(act);
        sw.Stop();
        Assert.AreEqual(-2, ex.Number);
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(3.5), $"Expected timeout < 3.5s, got {sw.Elapsed}");
    }

    /// <summary>
    /// 測試先前設定 1s 逾時後切換為 CommandTimeout=0（無限等待），執行 2s 查詢不得被舊黏性計時器誤殺。
    /// </summary>
    [TestMethod]
    public async Task Given_ShortTimeoutThenInfiniteTimeout_When_QueryRunsLongerThanOldTimeout_Then_SucceedsWithoutFalseTimeout()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString) { Pooling = false }.ConnectionString;
        using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        using var shortCmd = new SqlCommand("WAITFOR DELAY '00:00:00.050'; SELECT 1;", conn) { CommandTimeout = 1 };
        _ = await shortCmd.ExecuteScalarAsync();
        using var infiniteCmd = new SqlCommand("WAITFOR DELAY '00:00:01.600'; SELECT 42;", conn) { CommandTimeout = 0 };

        // Act
        object? result = await infiniteCmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(42, result);
    }

    /// <summary>
    /// 測試在同一連線上連續執行多次非同步查詢後，計時器狀態保持健康且回傳正確結果。
    /// </summary>
    [TestMethod]
    public async Task Given_OpenConnection_When_ExecutingRepeatedAsyncQueries_Then_AllSucceedWithStickyTimer()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("SELECT 99;", conn) { CommandTimeout = 15 };
        int sum = 0;

        // Act
        for (int i = 0; i < 20; i++)
        {
            sum += (int)(await cmd.ExecuteScalarAsync())!;
        }

        // Assert
        Assert.AreEqual(20 * 99, sum);
    }

    #endregion

    #region OPT-10B 非 MARS 單槽追蹤測試

    /// <summary>
    /// 測試非 MARS 連線執行一般查詢與讀取時，不應配置 ReferenceCollection 物件。
    /// </summary>
    [TestMethod]
    public async Task Given_NonMarsConnection_When_ExecutingScalarAndReader_Then_ReferenceCollectionRemainsNull()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = false,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("SELECT 7;", conn);

        // Act
        object? scalar = await cmd.ExecuteScalarAsync();
        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
        {
            Assert.IsTrue(await reader.ReadAsync());
        }

        // Assert
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        Assert.AreEqual(7, scalar);
        Assert.IsNull(internalConn.ReferenceCollection);
    }

    /// <summary>
    /// 測試非 MARS 連線在單槽 DataReader 尚未關閉時，再次執行命令應拋出 InvalidOperationException。
    /// </summary>
    [TestMethod]
    public async Task Given_NonMarsOpenFastSlotReader_When_ExecutingSecondCommand_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = false,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        using var cmd1 = new SqlCommand("SELECT 1;", conn);
        using var cmd2 = new SqlCommand("SELECT 2;", conn);
        using SqlDataReader reader = await cmd1.ExecuteReaderAsync();

        // Act
        Func<Task> act = async () => await cmd2.ExecuteScalarAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>
    /// 測試關閉非 MARS 連線時，停留在單槽追蹤中之 DataReader 應被自動關閉。
    /// </summary>
    [TestMethod]
    public async Task Given_NonMarsOpenFastSlotReader_When_ClosingConnection_Then_ReaderIsClosed()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = false,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("SELECT 1 UNION ALL SELECT 2;", conn);
        SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        conn.Close();

        // Assert
        Assert.IsTrue(reader.IsClosed);
    }

    /// <summary>
    /// 測試開啟 MARS 之連線應正確退回 SqlReferenceCollection 並支援雙 Reader 交錯讀取。
    /// </summary>
    [TestMethod]
    public async Task Given_MarsConnection_When_OpeningTwoConcurrentReaders_Then_BothReadCorrectly()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = true,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        using var cmd1 = new SqlCommand("SELECT 10;", conn);
        using var cmd2 = new SqlCommand("SELECT 20;", conn);

        // Act
        using SqlDataReader r1 = await cmd1.ExecuteReaderAsync();
        using SqlDataReader r2 = await cmd2.ExecuteReaderAsync();
        bool ok1 = await r1.ReadAsync();
        bool ok2 = await r2.ReadAsync();

        // Assert
        Assert.IsTrue(ok1 && ok2);
        Assert.AreEqual(10, r1.GetInt32(0));
        Assert.AreEqual(20, r2.GetInt32(0));
    }

    #endregion

    #region OPT-10C 非 async 快速命令入口測試

    /// <summary>
    /// 測試 ExecuteNonQueryAsync 在 SELECT 批次（影響列數為 -1）時應回傳快取之 -1 Task。
    /// </summary>
    [TestMethod]
    public async Task Given_SelectBatch_When_ExecuteNonQueryAsync_Then_ReturnsMinusOne()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("DECLARE @x int = 1; SELECT @x;", conn);

        // Act
        int affected = await cmd.ExecuteNonQueryAsync();

        // Assert
        Assert.AreEqual(-1, affected);
    }

    /// <summary>
    /// 測試 ExecuteNonQueryAsync 在 DML 影響 1 列時應正確回傳 1。
    /// </summary>
    [TestMethod]
    public async Task Given_TempTableInsert_When_ExecuteNonQueryAsync_Then_ReturnsOne()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var setup = new SqlCommand("CREATE TABLE #t_nq(id int);", conn);
        await setup.ExecuteNonQueryAsync();
        using var insert = new SqlCommand("INSERT INTO #t_nq VALUES (1);", conn);

        // Act
        int affected = await insert.ExecuteNonQueryAsync();

        // Assert
        Assert.AreEqual(1, affected);
    }

    /// <summary>
    /// 測試 ExecuteScalarAsync 在空結果集時應回傳 null。
    /// </summary>
    [TestMethod]
    public async Task Given_EmptyResultSet_When_ExecuteScalarAsync_Then_ReturnsNull()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("SELECT 1 WHERE 1 = 0;", conn);

        // Act
        object? value = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.IsNull(value);
    }

    /// <summary>
    /// 測試 ExecuteScalarAsync 在 SQL NULL 欄位時應回傳 DBNull.Value。
    /// </summary>
    [TestMethod]
    public async Task Given_NullColumnValue_When_ExecuteScalarAsync_Then_ReturnsDbNull()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("SELECT CAST(NULL AS int);", conn);

        // Act
        object? value = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreSame(DBNull.Value, value);
    }

    /// <summary>
    /// 測試 ExecuteReaderAsync 遇到 SQL 例外時應回傳 faulted Task 而非同步拋出，且連線後續查詢可正常執行。
    /// </summary>
    [TestMethod]
    public async Task Given_FailingSqlBatch_When_ExecuteReaderAsync_Then_ReturnsFaultedTaskAndRecoversConnection()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var badCmd = new SqlCommand("RAISERROR(N'boom', 16, 1);", conn);
        using var okCmd = new SqlCommand("SELECT 123;", conn);

        // Act
        Task<SqlDataReader> task = badCmd.ExecuteReaderAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<SqlException>(() => task);
        Assert.AreEqual(123, await okCmd.ExecuteScalarAsync());
    }

    /// <summary>
    /// 測試 ExecuteNonQueryAsync 傳入已取消之 CancellationToken 時應回傳 canceled Task。
    /// </summary>
    [TestMethod]
    public async Task Given_CanceledToken_When_ExecuteNonQueryAsync_Then_ReturnsCanceledTask()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cmd = new SqlCommand("SELECT 1;", conn);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Task<int> task = cmd.ExecuteNonQueryAsync(cts.Token);

        // Assert
        Assert.IsTrue(task.IsCanceled);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => task);
    }

    #endregion

    #region OPT-10D NextResultAsync 與 IsDBNullAsync 直接非同步測試

    /// <summary>
    /// 測試含延遲之多結果集在 SequentialAccess 下透過 NextResultAsync 與 IsDBNullAsync 讀取應回傳正確結果並回收上下文。
    /// </summary>
    [TestMethod]
    public async Task Given_DelayedMultiResultSetWithSequentialAccess_When_NextResultAndIsDBNullAsync_Then_ReturnsExpectedValues()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cmd = new SqlCommand(
            "SELECT 1; WAITFOR DELAY '00:00:00.050'; SELECT CAST(NULL AS nvarchar(10)), N'ok'; WAITFOR DELAY '00:00:00.050'; SELECT 3;",
            conn);
        using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);

        // Act
        Assert.IsTrue(await reader.ReadAsync());
        int first = reader.GetInt32(0);
        Assert.IsTrue(await reader.NextResultAsync());
        Assert.IsTrue(await reader.ReadAsync());
        bool col0Null = await reader.IsDBNullAsync(0);
        bool col1Null = await reader.IsDBNullAsync(1);
        string col1Text = reader.GetString(1);
        Assert.IsTrue(await reader.NextResultAsync());
        Assert.IsTrue(await reader.ReadAsync());
        int third = reader.GetInt32(0);
        bool hasFourth = await reader.NextResultAsync();

        // Assert
        Assert.AreEqual(1, first);
        Assert.IsTrue(col0Null);
        Assert.IsFalse(col1Null);
        Assert.AreEqual("ok", col1Text);
        Assert.AreEqual(3, third);
        Assert.IsFalse(hasFourth);
    }

    #endregion
}
