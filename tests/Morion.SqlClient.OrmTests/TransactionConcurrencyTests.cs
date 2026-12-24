// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 OPT-14B 真非同步 <see cref="SqlTransaction"/>：
/// <c>BeginTransactionAsync</c>、<c>SaveAsync</c>、<c>RollbackAsync</c>、<c>CommitAsync</c> 與 <c>DisposeAsync</c>
/// 的完整生命週期、高併發混合交易、取消語意、Zombie 防護與 MARS 相容性。
/// </summary>
[TestClass]
public sealed class TransactionConcurrencyTests
{
    /// <summary>
    /// 測試真非同步交易完整流程：BeginTransactionAsync → INSERT → SaveAsync → INSERT → RollbackAsync(savepoint) → CommitAsync。
    /// </summary>
    [TestMethod]
    public async Task Given_OpenConnection_When_UsingAsyncTransactionWithSavepointAndCommit_Then_PersistsOnlySavedWork()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #Opt14Tx (Id INT NOT NULL PRIMARY KEY);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }

        // Act
        await using (DbTransaction tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await using (var ins1 = new SqlCommand("INSERT INTO #Opt14Tx VALUES (1);", conn, (SqlTransaction)tx))
            {
                await ins1.ExecuteNonQueryAsync();
            }
            await tx.SaveAsync("sp1");
            await using (var ins2 = new SqlCommand("INSERT INTO #Opt14Tx VALUES (2);", conn, (SqlTransaction)tx))
            {
                await ins2.ExecuteNonQueryAsync();
            }
            await tx.RollbackAsync("sp1");
            await tx.CommitAsync();
        }

        // Assert
        await using var cnt = new SqlCommand("SELECT SUM(Id) FROM #Opt14Tx;", conn);
        int sum = (int)(await cnt.ExecuteScalarAsync())!;
        Assert.AreEqual(1, sum);
    }

    /// <summary>
    /// 測試 32 條併發連線各執行 10 次混合交易（80% CommitAsync / 20% RollbackAsync），最終筆數應精確相符。
    /// </summary>
    [TestMethod]
    public async Task Given_32ConcurrentConnections_When_RunningMixedAsyncCommitsAndRollbacks_Then_ExactCommittedCountPersists()
    {
        // Arrange
        const int workers = 32;
        const int txPerWorker = 10;
        const string tableName = "dbo.Opt14TxStress";
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 40,
            ApplicationName = "Opt14TxStress",
        }.ConnectionString;
        await using (var setup = new SqlConnection(cs))
        {
            await setup.OpenAsync();
            await using var ddl = new SqlCommand($"IF OBJECT_ID('{tableName}') IS NOT NULL DROP TABLE {tableName}; CREATE TABLE {tableName} (Id INT IDENTITY PRIMARY KEY, Worker INT NOT NULL);", setup);
            await ddl.ExecuteNonQueryAsync();
        }
        int expectedCommitted = 0;

        // Act
        try
        {
            Task[] tasks = new Task[workers];
            for (int w = 0; w < workers; w++)
            {
                int workerId = w;
                tasks[w] = Task.Run(async () =>
                {
                    await using var conn = new SqlConnection(cs);
                    await conn.OpenAsync();
                    for (int t = 0; t < txPerWorker; t++)
                    {
                        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
                        await using (var ins = new SqlCommand($"INSERT INTO {tableName} (Worker) VALUES (@w);", conn, tx))
                        {
                            ins.Parameters.Add("@w", SqlDbType.Int).Value = workerId;
                            await ins.ExecuteNonQueryAsync();
                        }
                        if (t % 5 == 0)
                        {
                            await tx.RollbackAsync();
                        }
                        else
                        {
                            await tx.CommitAsync();
                            Interlocked.Increment(ref expectedCommitted);
                        }
                    }
                });
            }
            await Task.WhenAll(tasks);

            // Assert
            await using var verify = new SqlConnection(cs);
            await verify.OpenAsync();
            await using var cnt = new SqlCommand($"SELECT COUNT(*) FROM {tableName};", verify);
            int actualCount = (int)(await cnt.ExecuteScalarAsync())!;
            Assert.AreEqual(workers * 8, expectedCommitted);
            Assert.AreEqual(expectedCommitted, actualCount);
        }
        finally
        {
            await using var cleanup = new SqlConnection(cs);
            await cleanup.OpenAsync();
            await using var drop = new SqlCommand($"IF OBJECT_ID('{tableName}') IS NOT NULL DROP TABLE {tableName};", cleanup);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// 測試已取消之 CancellationToken 傳入所有真非同步交易方法時，應立即擲出 OperationCanceledException。
    /// </summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_CallingAsyncTransactionMethods_Then_ThrowsOperationCanceled()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        Task beginTask = conn.BeginTransactionAsync(cts.Token).AsTask();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        Task saveTask = tx.SaveAsync("sp", cts.Token);
        Task rbNameTask = tx.RollbackAsync("sp", cts.Token);
        Task commitTask = tx.CommitAsync(cts.Token);
        Task rbTask = tx.RollbackAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () => await beginTask);
        Assert.IsTrue(saveTask.IsCanceled);
        Assert.IsTrue(rbNameTask.IsCanceled);
        Assert.IsTrue(commitTask.IsCanceled);
        Assert.IsTrue(rbTask.IsCanceled);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await saveTask);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await rbNameTask);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await commitTask);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await rbTask);
    }

    /// <summary>
    /// 測試已 CommitAsync 完成之交易再呼叫 CommitAsync 應擲出 InvalidOperationException，而 DisposeAsync 應安全略過。
    /// </summary>
    [TestMethod]
    public async Task Given_CommittedTransaction_When_CallingCommitAsyncAgainAndDisposeAsync_Then_CommitThrowsAndDisposeNoOps()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        await tx.CommitAsync();

        // Act
        Task secondCommit = tx.CommitAsync();
        ValueTask disposeVt = tx.DisposeAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await secondCommit);
        Assert.IsTrue(disposeVt.IsCompletedSuccessfully);
    }

    /// <summary>
    /// 測試啟用 MARS 的連線上執行真非同步交易 Begin/Insert/Commit 應正常運作。
    /// </summary>
    [TestMethod]
    public async Task Given_MarsConnection_When_UsingAsyncTransaction_Then_CommitsSuccessfully()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = true,
            Pooling = false,
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #MarsTx (V INT NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }

        // Act
        await using (var tx = (SqlTransaction)await conn.BeginTransactionAsync())
        {
            await using var ins = new SqlCommand("INSERT INTO #MarsTx VALUES (77);", conn, tx);
            await ins.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        await using var qry = new SqlCommand("SELECT V FROM #MarsTx;", conn);
        int value = (int)(await qry.ExecuteScalarAsync())!;

        // Assert
        Assert.AreEqual(77, value);
    }
}
