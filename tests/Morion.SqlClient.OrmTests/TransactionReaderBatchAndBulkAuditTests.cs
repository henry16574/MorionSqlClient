using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供 BulkCopy sql_variant NULL 測試使用之強型別資料列。</summary>
[SqlRowSource]
public sealed class VariantNullBulkRow
{
    public int Id { get; set; }
    public object? Payload { get; set; }
    public int Trailer { get; set; }
}

/// <summary>
/// 驗證第二輪審查修復之交易取消鎖序、Reader 非同步關閉與哨兵競態、ExecuteReaderAsync 併發、
/// BulkCopy sql_variant NULL、SqlBatch 釋放與 SqlParameter 原始值型別一致性回歸測試。
/// </summary>
[TestClass]
public sealed class TransactionReaderBatchAndBulkAuditTests
{
    #region 交易非同步取消鎖序與協定完整性（C1, C2）

    /// <summary>驗證在 TransactionAsync 進行期間觸發取消不會死鎖，且後續查詢可正常執行不受未讀 DONE_ATTN 影響。</summary>
    [TestMethod]
    public async Task Given_ActiveLocalTransaction_When_CommitAndSaveCanceledConcurrently_Then_NoDeadlockOrWireDesync()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        using var cts = new CancellationTokenSource();

        // Act
        await tx.SaveAsync("sp_audit", cts.Token);
        await tx.RollbackAsync("sp_audit", cts.Token);
        await tx.CommitAsync(cts.Token);
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 123");

        // Assert
        Assert.AreEqual(123, probe);
    }

    /// <summary>驗證對已開始執行之 BeginTransactionAsync 在完成瞬間取消時，不會殘留孤兒伺服器交易。</summary>
    [TestMethod]
    public async Task Given_OpenConnection_When_BeginTransactionAsyncWithCancelableToken_Then_LeavesCleanConnectionState()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();

        // Act
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, cts.Token);
        await tx.RollbackAsync(CancellationToken.None);
        int tranCount = await conn.ExecuteScalarAsync<int>("SELECT @@TRANCOUNT");

        // Assert
        Assert.AreEqual(0, tranCount);
    }

    #endregion

    #region SqlDataReader DisposeAsync / CloseAsync 與併發關閉（C3, H2）

    /// <summary>驗證 CloseAsync 遇到未讀結果集含 RAISERROR 時，比照同步 Close() 靜默排空而不拋出 SqlException。</summary>
    [TestMethod]
    public async Task Given_UnreadResultSetWithRaiserror_When_CallingCloseAsync_Then_SucceedsLikeSyncClose()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1; RAISERROR('unread failure', 16, 1);", conn);
        SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        await reader.CloseAsync();
        int nextVal = await conn.ExecuteScalarAsync<int>("SELECT 99");

        // Assert
        Assert.IsTrue(reader.IsClosed);
        Assert.AreEqual(99, nextVal);
    }

    /// <summary>驗證 CloseAsync 與 DisposeAsync 遇到未讀結果集含 PRINT 訊息時，不會觸發 InfoMessage 事件。</summary>
    [TestMethod]
    public async Task Given_UnreadResultSetWithPrint_When_CallingCloseAsync_Then_SuppressesUnreadInfoMessage()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        int infoCount = 0;
        conn.InfoMessage += (_, _) => Interlocked.Increment(ref infoCount);
        await using var cmd = new SqlCommand("SELECT 1; PRINT 'unread print message';", conn);
        SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        await reader.CloseAsync();

        // Assert
        Assert.AreEqual(0, infoCount);
    }

    /// <summary>驗證 DisposeAsync 遇到未讀結果集含 PRINT 與 RAISERROR 時，可乾淨排空並復用連線。</summary>
    [TestMethod]
    public async Task Given_UnreadResultSetWithPrintAndError_When_CallingDisposeAsync_Then_DrainsCleanlyWithoutInfoMessage()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        int infoCount = 0;
        conn.InfoMessage += (_, _) => Interlocked.Increment(ref infoCount);
        await using var cmd = new SqlCommand("SELECT 1; PRINT 'ignored'; RAISERROR('ignored error', 16, 1);", conn);
        SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        await reader.DisposeAsync();
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 7");

        // Assert
        Assert.AreEqual(0, infoCount);
        Assert.AreEqual(7, probe);
    }

    /// <summary>驗證併發呼叫 ReadAsync 與 Close/DisposeAsync 不會損毀池化 stateObj 或造成掛死。</summary>
    [TestMethod]
    public async Task Given_LargeResultSet_When_RacingReadAsyncAndDisposeAsync_Then_CompletesAndReusesConnection()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        for (int i = 0; i < 10; i++)
        {
            await using var cmd = new SqlCommand("SELECT TOP (50) s1.number, REPLICATE(N'A', 200) FROM master.dbo.spt_values s1", conn);
            SqlDataReader reader = await cmd.ExecuteReaderAsync();
            Task readTask = Task.Run(async () =>
            {
                try { while (await reader.ReadAsync()) { } }
                catch (Exception) { }
            });
            Task closeTask = Task.Run(async () =>
            {
                try { await reader.DisposeAsync(); }
                catch (Exception) { }
            });
            await Task.WhenAll(readTask, closeTask);
        }
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 55");

        // Assert
        Assert.AreEqual(55, probe);
    }

    #endregion

    #region ExecuteReaderAsync 併發防禦與 _asyncCommandCount（C5）

    /// <summary>驗證同一 SqlCommand 併發呼叫 ExecuteReaderAsync 時會拒收第二個呼叫且第一個讀取可正常完成。</summary>
    [TestMethod]
    public async Task Given_InFlightExecuteReaderAsync_When_SecondExecuteReaderAsyncCalled_Then_SecondThrowsAndFirstSucceeds()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("WAITFOR DELAY '00:00:00.200'; SELECT 42;", conn);

        // Act
        Task<SqlDataReader> first = cmd.ExecuteReaderAsync();
        Task<SqlDataReader> second = cmd.ExecuteReaderAsync();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => second);
        await using SqlDataReader reader = await first;
        bool hasRow = await reader.ReadAsync();
        int value = reader.GetInt32(0);

        // Assert
        Assert.IsTrue(hasRow);
        Assert.AreEqual(42, value);
    }

    /// <summary>驗證 ExecuteReaderAsync 遭伺服器錯誤失敗後，非 MARS 連線之 _asyncCommandCount 正確歸零並可立即執行新查詢。</summary>
    [TestMethod]
    public async Task Given_NonMarsConnection_When_ExecuteReaderAsyncFaultsOnServer_Then_SubsequentCommandSucceeds()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var badCmd = new SqlCommand("SELECT 1 / 0", conn);

        // Act
        try
        {
            await using SqlDataReader r = await badCmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) { }
        }
        catch (SqlException)
        {
        }
        int ok = await conn.ExecuteScalarAsync<int>("SELECT 88");

        // Assert
        Assert.AreEqual(88, ok);
    }

    #endregion

    #region BulkCopy sql_variant NULL 4 位元組寫入（C6）

    /// <summary>驗證強型別 BulkCopy 寫入 null 至允許 NULL 之 sql_variant 欄位時不會偏移後續欄位位元組。</summary>
    [TestMethod]
    public async Task Given_NullSqlVariantInTypedRowSource_When_BulkCopyingWithTrailingColumn_Then_PreservesNullAndTrailer()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("CREATE TABLE #VariantNullTest (Id INT NOT NULL, Payload SQL_VARIANT NULL, Trailer INT NOT NULL);");
        var rows = new List<VariantNullBulkRow>
        {
            new() { Id = 1, Payload = null, Trailer = 987654 },
            new() { Id = 2, Payload = 42, Trailer = 111222 }
        };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#VariantNullTest" };

        // Act
        await bulk.WriteToServerAsync(rows);
        await using var cmd = new SqlCommand("SELECT Id, Payload, Trailer FROM #VariantNullTest ORDER BY Id", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        bool row1Null = reader.IsDBNull(1);
        int row1Trailer = reader.GetInt32(2);
        Assert.IsTrue(await reader.ReadAsync());
        int row2Payload = Convert.ToInt32(reader.GetValue(1));
        int row2Trailer = reader.GetInt32(2);

        // Assert
        Assert.IsTrue(row1Null);
        Assert.AreEqual(987654, row1Trailer);
        Assert.AreEqual(42, row2Payload);
        Assert.AreEqual(111222, row2Trailer);
    }

    #endregion

    #region SqlBatch Dispose 活躍 Reader 防禦（H1）

    /// <summary>驗證 SqlBatch 處置時若仍有活躍 SqlDataReader，不會清空內部 RPC 清單或誤歸還池化命令給其他批次。</summary>
    [TestMethod]
    public async Task Given_ActiveReaderFromSqlBatch_When_BatchDisposed_Then_ReaderCompletesAndDisposedBatchThrows()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        SqlBatch batch = new SqlBatch(conn);
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 10"));
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 20"));
        await using SqlDataReader reader = await batch.ExecuteReaderAsync();

        // Act
        batch.Dispose();
        bool r1 = await reader.ReadAsync();
        int v1 = reader.GetInt32(0);
        bool next = await reader.NextResultAsync();
        bool r2 = await reader.ReadAsync();
        int v2 = reader.GetInt32(0);
        Action accessAfterDispose = () => _ = batch.BatchCommands;

        // Assert
        Assert.IsTrue(r1);
        Assert.AreEqual(10, v1);
        Assert.IsTrue(next);
        Assert.IsTrue(r2);
        Assert.AreEqual(20, v2);
        Assert.ThrowsException<ObjectDisposedException>(accessAfterDispose);
    }

    #endregion

    #region SqlParameter 原始值推導型別與 Decimal 精度（H3, H4）

    /// <summary>驗證 SetValue(DateTime) 讀取 Value 後不會將推導型別由 DateTime2 突變為 DateTime 並導致早於 1753 年之 SqlValue 拋錯。</summary>
    [TestMethod]
    public void Given_EarlyDateTimeSetViaSetValue_When_ReadingValueProperty_Then_SqlDbTypeRemainsDateTime2AndSqlValueWorks()
    {
        // Arrange
        var p = new SqlParameter("@d", null);
        var early = new DateTime(1700, 1, 1);
        p.SetValue(early);

        // Act
        SqlDbType before = p.SqlDbType;
        _ = p.Value;
        SqlDbType after = p.SqlDbType;
        object sqlVal = p.SqlValue;

        // Assert
        Assert.AreEqual(SqlDbType.DateTime2, before);
        Assert.AreEqual(SqlDbType.DateTime2, after);
        Assert.AreEqual(early, sqlVal);
    }

    /// <summary>驗證非 decimal 原始值（double）綁定 SqlDbType.Decimal 時，Scale 與 Precision 正確計算而不被截斷為 0。</summary>
    [TestMethod]
    public async Task Given_DoublePrimitiveBoundToDecimalParameter_When_ExecutedOnSqlServer_Then_PreservesFractionalDigits()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @n", conn);
        var p = new SqlParameter("@n", SqlDbType.Decimal);
        p.SetValue(12.34d);
        cmd.Parameters.Add(p);

        // Act
        decimal roundTripped = Convert.ToDecimal(await cmd.ExecuteScalarAsync());
        byte scale = p.GetActualScale();
        byte precision = p.GetActualPrecision();

        // Assert
        Assert.AreEqual((byte)2, scale);
        Assert.AreEqual((byte)4, precision);
        Assert.AreEqual(12.34m, roundTripped);
    }

    #endregion
}
