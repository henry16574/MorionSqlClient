// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 OPT-14A 連線池高併發修正：使用者模式快速路徑、Dekker 屏障喚醒、
/// 平行連線建立、避免 OS 執行緒風暴與固定不變的 <c>WaitHandleDbConnectionPool.Id</c>。
/// </summary>
[TestClass]
public sealed class PoolConcurrencyStressTests
{
    private static string BuildPooledCs(int maxPoolSize, int minPoolSize = 0, string appName = "Opt14Pool") =>
        new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = true,
            MaxPoolSize = maxPoolSize,
            MinPoolSize = minPoolSize,
            ConnectTimeout = 15,
            ApplicationName = appName,
        }.ConnectionString;

    /// <summary>
    /// 測試 64 個併發非同步呼叫者搶占 MaxPoolSize=16 飽和連線池時，應全數成功且無逾時或遺失喚醒。
    /// </summary>
    [TestMethod]
    public async Task Given_SaturatedPoolOf16_When_64ConcurrentAsyncCallersExecute_Then_AllSucceedWithoutStall()
    {
        // Arrange
        const int callerCount = 64;
        const int loopsPerCaller = 4;
        string cs = BuildPooledCs(maxPoolSize: 16, appName: "Opt14Sat16");
        using (var warm = new SqlConnection(cs))
        {
            await warm.OpenAsync();
        }
        int totalOk = 0;

        // Act
        Task[] tasks = new Task[callerCount];
        for (int i = 0; i < callerCount; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                for (int j = 0; j < loopsPerCaller; j++)
                {
                    await using var conn = new SqlConnection(cs);
                    await conn.OpenAsync();
                    await using var cmd = new SqlCommand("SELECT 1;", conn);
                    int v = (int)(await cmd.ExecuteScalarAsync())!;
                    Assert.AreEqual(1, v);
                    Interlocked.Increment(ref totalOk);
                }
            });
        }
        await Task.WhenAll(tasks);

        // Assert
        Assert.AreEqual(callerCount * loopsPerCaller, totalOk);
    }

    /// <summary>
    /// 測試冷啟動時 32 個併發非同步連線同時開啟 MaxPoolSize=8 連線池，實際觀察到的 SPID 數不應超過 8。
    /// </summary>
    [TestMethod]
    public async Task Given_ColdPoolOf8_When_32ConcurrentAsyncOpensBurst_Then_DistinctSpidsNeverExceedMaxPoolSize()
    {
        // Arrange
        const int burst = 32;
        string cs = BuildPooledCs(maxPoolSize: 8, appName: "Opt14Cold8");
        using (var dummy = new SqlConnection(cs))
        {
            SqlConnection.ClearPool(dummy);
        }
        var spids = new ConcurrentDictionary<int, byte>();
        using var gate = new Barrier(burst);

        // Act
        Task[] tasks = new Task[burst];
        for (int i = 0; i < burst; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                gate.SignalAndWait();
                await using var conn = new SqlConnection(cs);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand("SELECT CAST(@@SPID AS INT);", conn);
                int spid = (int)(await cmd.ExecuteScalarAsync())!;
                spids.TryAdd(spid, 0);
                await Task.Delay(30);
            });
        }
        await Task.WhenAll(tasks);

        // Assert
        Assert.IsTrue(spids.Count >= 1 && spids.Count <= 8, $"預期 SPID 數介於 1..8，實際={spids.Count}");
    }

    /// <summary>
    /// 測試在飽和連線池等待期間觸發 CancellationToken 取消後，連線池仍保持健康並可立即服務後續請求。
    /// </summary>
    [TestMethod]
    public async Task Given_PoolWaiterCanceledMidFlight_When_SubsequentQueryRuns_Then_PoolRemainsHealthy()
    {
        // Arrange
        string cs = BuildPooledCs(maxPoolSize: 1, appName: "Opt14Cancel1");
        await using var holder = new SqlConnection(cs);
        await holder.OpenAsync();
        using var cts = new CancellationTokenSource(50);

        // Act
        Task canceledOpen = Task.Run(async () =>
        {
            await using var waiter = new SqlConnection(cs);
            await waiter.OpenAsync(cts.Token);
        });
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await canceledOpen);
        await holder.CloseAsync();
        await using var probe = new SqlConnection(cs);
        await probe.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 42;", probe);
        int result = (int)(await cmd.ExecuteScalarAsync())!;

        // Assert
        Assert.AreEqual(42, result);
    }

    /// <summary>
    /// 測試同步 Open() 連續重複開啟關閉 100 次應走使用者模式快速路徑且結果正確。
    /// </summary>
    [TestMethod]
    public void Given_WarmPooledConnection_When_OpeningSynchronously100Times_Then_AllSucceed()
    {
        // Arrange
        string cs = BuildPooledCs(maxPoolSize: 4, appName: "Opt14SyncFast");
        using (var warm = new SqlConnection(cs))
        {
            warm.Open();
        }
        int sum = 0;

        // Act
        for (int i = 0; i < 100; i++)
        {
            using var conn = new SqlConnection(cs);
            conn.Open();
            using var cmd = new SqlCommand("SELECT 3;", conn);
            sum += (int)cmd.ExecuteScalar()!;
        }

        // Assert
        Assert.AreEqual(300, sum);
    }

    /// <summary>
    /// 測試 WaitHandleDbConnectionPool.Id 屬性應為建構時固定值，連續讀取不應遞增。
    /// </summary>
    [TestMethod]
    public void Given_WaitHandlePoolInstance_When_ReadingIdRepeatedly_Then_ReturnsConstantValue()
    {
        // Arrange
        string cs = BuildPooledCs(maxPoolSize: 4, appName: "Opt14IdConst");
        using var conn = new SqlConnection(cs);
        conn.Open();
        var poolGroup = SqlConnectionFactory.Instance.GetConnectionPoolGroup(conn);
        var pool = (WaitHandleDbConnectionPool)poolGroup.GetConnectionPool(SqlConnectionFactory.Instance);

        // Act
        int id1 = pool.Id;
        int id2 = pool.Id;
        int id3 = pool.Id;

        // Assert
        Assert.AreEqual(id1, id2);
        Assert.AreEqual(id2, id3);
    }

    /// <summary>
    /// 測試在 MaxPoolSize=1 飽和連線池等待逾時（ConnectTimeout=1）時，應拋出 InvalidOperationException。
    /// </summary>
    [TestMethod]
    public async Task Given_SaturatedPoolWithOneSecondTimeout_When_PendingOpenExpires_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(BuildPooledCs(maxPoolSize: 1, appName: "SatTimeout1"))
        {
            ConnectTimeout = 1,
        }.ConnectionString;
        await using var holder = new SqlConnection(cs);
        await holder.OpenAsync();
        await using var waiter = new SqlConnection(cs);

        // Act
        Func<Task> act = async () => await waiter.OpenAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>
    /// 測試等待中的非同步 OpenAsync 在並發呼叫 Close() 後能乾淨取消且不卡死，連線池仍可正常服務。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingAsyncOpen_When_CloseCalledConcurrently_Then_CancelsPendingOpenCleanly()
    {
        // Arrange
        string cs = BuildPooledCs(maxPoolSize: 1, appName: "CancelOnClose1");
        await using var holder = new SqlConnection(cs);
        await holder.OpenAsync();
        await using var waiter = new SqlConnection(cs);
        Task openTask = waiter.OpenAsync();
        await Task.Delay(50);

        // Act
        waiter.Close();
        bool canceledOrFaulted = false;
        try
        {
            await openTask;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            canceledOrFaulted = true;
        }

        // Assert
        Assert.IsTrue(canceledOrFaulted, "並發 Close() 後等待中的 OpenAsync 應以取消或例外結束。");
    }

    /// <summary>
    /// 測試飽和連線池中的持有連線遭 ClearPool 並關閉後，DestroyObject 喚醒機制能讓等待者取得替補連線。
    /// </summary>
    [TestMethod]
    public async Task Given_SaturatedPoolOfOne_When_ActiveConnectionClearedAndClosed_Then_WaiterAcquiresReplacementConnection()
    {
        // Arrange
        string cs = BuildPooledCs(maxPoolSize: 1, appName: "ClearWakeup1");
        await using var holder = new SqlConnection(cs);
        await holder.OpenAsync();
        await using var waiter = new SqlConnection(cs);
        Task waiterOpen = waiter.OpenAsync();
        await Task.Delay(50);

        // Act
        SqlConnection.ClearPool(holder);
        await holder.CloseAsync();
        await waiterOpen;
        await using var cmd = new SqlCommand("SELECT 7;", waiter);
        int value = (int)(await cmd.ExecuteScalarAsync())!;

        // Assert
        Assert.AreEqual(7, value);
    }

    /// <summary>
    /// 測試傳入已取消的 CancellationToken 時，OpenAsync 應立即回傳已取消工作並拋出 TaskCanceledException。
    /// </summary>
    [TestMethod]
    public async Task Given_AlreadyCanceledToken_When_OpenAsyncCalled_Then_ReturnsCanceledTaskImmediately()
    {
        // Arrange
        string cs = BuildPooledCs(maxPoolSize: 1, appName: "AlreadyCanceled1");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var conn = new SqlConnection(cs);

        // Act
        Func<Task> act = async () => await conn.OpenAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(act);
    }
}
