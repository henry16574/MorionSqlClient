// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 OPT-14C MARS SMUX 修正：非同步 <c>SMUX_ACK</c>、<c>SMUX_FIN</c> 封包不洩漏、
/// 無 <c>async void</c> 狀態機以及 TCP+TLS 下多串流交錯讀取。
/// </summary>
[TestClass]
public sealed class MarsStressTests
{
    private static string BuildMarsCs(string baseCs) =>
        new SqlConnectionStringBuilder(baseCs)
        {
            MultipleActiveResultSets = true,
            Pooling = false,
        }.ConnectionString;

    /// <summary>
    /// 測試單一 MARS 連線同時開啟 4 個多封包 DataReader 並交錯讀取與寫入，驗證非同步 SMUX_ACK 無死鎖。
    /// </summary>
    [TestMethod]
    public async Task Given_FourActiveMarsReaders_When_ReadingMultiPacketStreamsInterleavedWithWrites_Then_AllDataMatches()
    {
        // Arrange
        const int rowsPerReader = 200;
        await using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #MarsAck (Id INT NOT NULL PRIMARY KEY, Pad NVARCHAR(400) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using (var seed = new SqlCommand(
            ";WITH n AS (SELECT TOP (@c) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects) " +
            "INSERT INTO #MarsAck (Id, Pad) SELECT id, REPLICATE(N'X', 400) FROM n;", conn))
        {
            seed.Parameters.Add("@c", SqlDbType.Int).Value = rowsPerReader;
            await seed.ExecuteNonQueryAsync();
        }

        // Act
        var cmds = new SqlCommand[4];
        var readers = new SqlDataReader[4];
        var sums = new int[4];
        for (int i = 0; i < 4; i++)
        {
            cmds[i] = new SqlCommand("SELECT Id, Pad FROM #MarsAck ORDER BY Id;", conn);
            readers[i] = await cmds[i].ExecuteReaderAsync();
        }
        int writesDone = 0;
        try
        {
            for (int r = 0; r < rowsPerReader; r++)
            {
                for (int i = 0; i < 4; i++)
                {
                    Assert.IsTrue(await readers[i].ReadAsync());
                    sums[i] += readers[i].GetInt32(0);
                }
                if (r % 50 == 0)
                {
                    await using var upd = new SqlCommand("SELECT 1;", conn);
                    writesDone += (int)(await upd.ExecuteScalarAsync())!;
                }
            }
        }
        finally
        {
            for (int i = 0; i < 4; i++)
            {
                await readers[i].DisposeAsync();
                cmds[i].Dispose();
            }
        }

        // Assert
        int expectedSum = rowsPerReader * (rowsPerReader + 1) / 2;
        Assert.AreEqual(4, writesDone);
        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(expectedSum, sums[i]);
        }
    }

    /// <summary>
    /// 測試單一 MARS 連線快速建立並關閉 50 個命令工作階段，驗證 SMUX_FIN 清理不洩漏封包也不卡死。
    /// </summary>
    [TestMethod]
    public async Task Given_SingleMarsConnection_When_Churning50RapidSessions_Then_AllCompleteCleanly()
    {
        // Arrange
        await using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        await conn.OpenAsync();
        int total = 0;

        // Act
        for (int i = 0; i < 50; i++)
        {
            await using var cmd = new SqlCommand("SELECT @v;", conn);
            cmd.Parameters.Add("@v", SqlDbType.Int).Value = i;
            await using SqlDataReader r = await cmd.ExecuteReaderAsync();
            Assert.IsTrue(await r.ReadAsync());
            total += r.GetInt32(0);
        }

        // Assert
        Assert.AreEqual(50 * 49 / 2, total);
    }

    /// <summary>
    /// 測試透過 TCP Loopback Bridge 開啟 TLS 與 MARS 同時交錯讀取雙結果集，應全數成功。
    /// </summary>
    [TestMethod]
    public async Task Given_TcpTlsBridgeWithMars_When_InterleavingDualReaders_Then_Succeeds()
    {
        // Arrange
        (System.IAsyncDisposable? bridge, string cs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Mandatory, multipleActiveResultSets: true);
        await using var _ = bridge;

        // Act
        int sum1 = 0;
        int sum2 = 0;
        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync();
            await using var c1 = new SqlCommand("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3;", conn);
            await using var c2 = new SqlCommand("SELECT 10 UNION ALL SELECT 20 UNION ALL SELECT 30;", conn);
            await using SqlDataReader r1 = await c1.ExecuteReaderAsync();
            await using SqlDataReader r2 = await c2.ExecuteReaderAsync();
            while (await r1.ReadAsync() && await r2.ReadAsync())
            {
                sum1 += r1.GetInt32(0);
                sum2 += r2.GetInt32(0);
            }
        }

        // Assert
        Assert.AreEqual(6, sum1);
        Assert.AreEqual(60, sum2);
    }

    /// <summary>
    /// 測試單一 MARS 連線在 4 個併發非同步工作執行超過 64 幀串流讀取並穿插短命純量查詢時，無死鎖且總和精確。
    /// </summary>
    [TestMethod]
    public async Task Given_MarsWithHighFrameStreak_When_FourWorkersStreamAndInterleaveScalars_Then_AllChecksumsMatch()
    {
        // Arrange
        const int workers = 4;
        const int iterations = 20;
        const int rowCount = 120;
        await using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #MarsStreak (Id INT NOT NULL PRIMARY KEY, Payload NVARCHAR(800) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using (var seed = new SqlCommand(
            ";WITH n AS (SELECT TOP (@c) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects) " +
            "INSERT INTO #MarsStreak (Id, Payload) SELECT id, REPLICATE(N'M', 800) FROM n;", conn))
        {
            seed.Parameters.Add("@c", SqlDbType.Int).Value = rowCount;
            await seed.ExecuteNonQueryAsync();
        }

        // Act
        long total = 0;
        var tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                long local = 0;
                for (int i = 0; i < iterations; i++)
                {
                    await using var cmd = new SqlCommand("SELECT Id, Payload FROM #MarsStreak ORDER BY Id;", conn);
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync();
                    int seen = 0;
                    while (await r.ReadAsync())
                    {
                        local += r.GetInt32(0) + r.GetString(1).Length;
                        seen++;
                        if (seen == 60)
                        {
                            await using var sc = new SqlCommand("SELECT @v;", conn);
                            sc.Parameters.Add("@v", SqlDbType.Int).Value = workerId * 100 + i;
                            local += (int)(await sc.ExecuteScalarAsync())!;
                        }
                    }
                }
                Interlocked.Add(ref total, local);
            });
        }
        await Task.WhenAll(tasks);

        // Assert
        long expectedRows = (long)rowCount * (rowCount + 1) / 2 + (long)rowCount * 800;
        long expectedScalars = 0;
        for (int w = 0; w < workers; w++)
        {
            for (int i = 0; i < iterations; i++)
            {
                expectedScalars += w * 100 + i;
            }
        }
        Assert.AreEqual(expectedRows * workers * iterations + expectedScalars, total);
    }

    /// <summary>
    /// 測試 MARS 連線連續送出大型多封包參數以觸發 SMUX 寫入視窗背壓與 ACK 排空，資料往返應完整無誤。
    /// </summary>
    [TestMethod]
    public async Task Given_MarsWriteBackpressure_When_SendingMultiPacketPayloads_Then_AllLengthsMatch()
    {
        // Arrange
        const int calls = 8;
        const int payloadBytes = 32768;
        byte[] payload = new byte[payloadBytes];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }
        await using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        await conn.OpenAsync();

        // Act
        int totalLen = 0;
        var tasks = new Task<int>[calls];
        for (int i = 0; i < calls; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                await using var cmd = new SqlCommand("SELECT DATALENGTH(@p);", conn);
                cmd.Parameters.Add("@p", SqlDbType.VarBinary, -1).Value = payload;
                object? result = await cmd.ExecuteScalarAsync();
                return (int)(long)result!;
            });
        }
        int[] lengths = await Task.WhenAll(tasks);
        foreach (int len in lengths)
        {
            totalLen += len;
        }

        // Assert
        Assert.AreEqual(calls * payloadBytes, totalLen);
    }

    /// <summary>
    /// 測試單一 MARS 連線使用同步 ExecuteReader 並穿插同步 ExecuteScalar，驗證延遲建立的同步事件路徑正常。
    /// </summary>
    [TestMethod]
    public void Given_SyncMarsReaders_When_InterleavingScalarReads_Then_AllValuesMatch()
    {
        // Arrange
        using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        conn.Open();
        int rowSum = 0;
        int scalarSum = 0;

        // Act
        using (var rdrCmd = new SqlCommand("SELECT v FROM (VALUES (1),(2),(3),(4),(5)) t(v) ORDER BY v;", conn))
        using (SqlDataReader rdr = rdrCmd.ExecuteReader())
        {
            while (rdr.Read())
            {
                int v = rdr.GetInt32(0);
                rowSum += v;
                using var scCmd = new SqlCommand("SELECT @v * 10;", conn);
                scCmd.Parameters.Add("@v", SqlDbType.Int).Value = v;
                scalarSum += (int)scCmd.ExecuteScalar()!;
            }
        }

        // Assert
        Assert.AreEqual(15, rowSum);
        Assert.AreEqual(150, scalarSum);
    }

    /// <summary>
    /// 測試 Named Pipe MARS POH 封包直通與連續切片投遞路徑，同時交錯讀取大型多幀 (>8KB) 與小型單幀結果集時資料完整。
    /// </summary>
    [TestMethod]
    public async Task Given_MarsNamedPipeLargeAndSmallInterleavedFrames_When_ReadingConcurrently_Then_AllChecksumsMatch()
    {
        // Arrange
        const int largeRows = 12;
        const int smallRows = 60;
        await using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand(
            "CREATE TABLE #MarsMixLarge (Id INT NOT NULL PRIMARY KEY, Big NVARCHAR(MAX) NOT NULL);" +
            "CREATE TABLE #MarsMixSmall (Id INT NOT NULL PRIMARY KEY, Tag NVARCHAR(32) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using (var seed = new SqlCommand(
            ";WITH n AS (SELECT TOP (@l) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects) " +
            "INSERT INTO #MarsMixLarge (Id, Big) SELECT id, REPLICATE(CAST(N'L' AS NVARCHAR(MAX)), 5000) FROM n;" +
            ";WITH m AS (SELECT TOP (@s) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects) " +
            "INSERT INTO #MarsMixSmall (Id, Tag) SELECT id, N'small-tag' FROM m;", conn))
        {
            seed.Parameters.Add("@l", SqlDbType.Int).Value = largeRows;
            seed.Parameters.Add("@s", SqlDbType.Int).Value = smallRows;
            await seed.ExecuteNonQueryAsync();
        }

        // Act
        Task<long> largeTask = Task.Run(async () =>
        {
            long sum = 0;
            await using var cmd = new SqlCommand("SELECT Id, Big FROM #MarsMixLarge ORDER BY Id;", conn);
            await using SqlDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                sum += r.GetInt32(0) + r.GetString(1).Length;
            }
            return sum;
        });
        Task<long> smallTask = Task.Run(async () =>
        {
            long sum = 0;
            await using var cmd = new SqlCommand("SELECT Id, Tag FROM #MarsMixSmall ORDER BY Id;", conn);
            await using SqlDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                sum += r.GetInt32(0) + r.GetString(1).Length;
            }
            return sum;
        });
        long[] results = await Task.WhenAll(largeTask, smallTask);

        // Assert
        Assert.AreEqual((long)largeRows * (largeRows + 1) / 2 + (long)largeRows * 5000, results[0]);
        Assert.AreEqual((long)smallRows * (smallRows + 1) / 2 + (long)smallRows * 9, results[1]);
    }

    /// <summary>
    /// 測試 TCP+TLS 回退串流路徑在 MARS 下併發讀取大型多幀資料時，所有檢查碼皆精確相符。
    /// </summary>
    [TestMethod]
    public async Task Given_TcpTlsBridgeWithMarsLargePayloads_When_ReadingConcurrently_Then_AllChecksumsMatch()
    {
        // Arrange
        (System.IAsyncDisposable? bridge, string cs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Mandatory, multipleActiveResultSets: true);
        await using var _ = bridge;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();

        // Act
        Task<long> t1 = Task.Run(async () =>
        {
            long sum = 0;
            await using var cmd = new SqlCommand(
                "SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), REPLICATE(CAST(N'T' AS NVARCHAR(MAX)), 4500) FROM sys.all_objects;", conn);
            await using SqlDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                sum += r.GetInt64(0) + r.GetString(1).Length;
            }
            return sum;
        });
        Task<long> t2 = Task.Run(async () =>
        {
            long sum = 0;
            await using var cmd = new SqlCommand(
                "SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), N'tcp-tls' FROM sys.all_objects;", conn);
            await using SqlDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                sum += r.GetInt64(0) + r.GetString(1).Length;
            }
            return sum;
        });
        long[] results = await Task.WhenAll(t1, t2);

        // Assert
        Assert.AreEqual(55L + 10L * 4500, results[0]);
        Assert.AreEqual(820L + 40L * 7, results[1]);
    }

    /// <summary>
    /// 測試放大 MARS SMUX 接收視窗後，4 個併發多封包讀取器各串流 200 列長字串，所有檢查碼應完全吻合。
    /// </summary>
    [TestMethod]
    public async Task Given_MarsEnabledWithExpandedReceiveWindow_When_FourConcurrentMultiPacketReadersStream_Then_AllPayloadsMatchChecksum()
    {
        // Arrange
        const int readers = 4;
        const int rowsPerReader = 200;
        const int charLen = 500;
        await using var conn = new SqlConnection(BuildMarsCs(OrmTestFixture.ExpressConnectionString));
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #MarsWin (Id INT NOT NULL PRIMARY KEY, Payload NVARCHAR(500) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using (var seed = new SqlCommand(
            ";WITH n AS (SELECT TOP (@c) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects) " +
            "INSERT INTO #MarsWin (Id, Payload) SELECT id, REPLICATE(N'M', 500) FROM n;", conn))
        {
            seed.Parameters.Add("@c", SqlDbType.Int).Value = rowsPerReader;
            await seed.ExecuteNonQueryAsync();
        }

        // Act
        Task<long>[] tasks = new Task<long>[readers];
        for (int w = 0; w < readers; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                long localSum = 0;
                await using var cmd = new SqlCommand("SELECT Id, Payload FROM #MarsWin ORDER BY Id;", conn);
                await using SqlDataReader r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    localSum += r.GetInt32(0) + r.GetString(1).Length;
                }
                return localSum;
            });
        }
        long[] results = await Task.WhenAll(tasks);

        // Assert
        long expectedPerReader = (long)rowsPerReader * (rowsPerReader + 1) / 2 + (long)rowsPerReader * charLen;
        for (int w = 0; w < readers; w++)
        {
            Assert.AreEqual(expectedPerReader, results[w]);
        }
    }
}
