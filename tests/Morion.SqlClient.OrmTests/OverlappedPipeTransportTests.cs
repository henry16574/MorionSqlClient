// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供大型多封包非同步 BulkCopy 傳輸測試使用之 [SqlRowSource] 模型。</summary>
[SqlRowSource]
public sealed class OverlappedPipeBlobRow
{
    public int Id { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// 驗證重疊傳輸層最佳化：Win32 直接事件 <c>SyncIo</c> (<c>hEvent | 1</c>)、
/// 逾時 <c>CancelIoEx</c> 清理、多槽重疊寫入與滑動視窗背壓、POH 緩衝區、
/// TCP+TLS <c>SslOverTdsStream</c> 非 async 直通與 <c>Socket.ReceiveTimeout</c> 快取。
/// </summary>
[TestClass]
public sealed class OverlappedPipeTransportTests
{
    /// <summary>
    /// 測試 Named Pipe 同步 GetBytes 讀取超過 256 KiB 多封包 VARBINARY(MAX) 資料時，位元須完全一致。
    /// </summary>
    [TestMethod]
    public void Given_LargeVarBinaryOverNamedPipe_When_ReadingSynchronouslyWithGetBytes_Then_MatchesBitExact()
    {
        // Arrange
        byte[] expected = new byte[300 * 1024];
        new Random(20261222).NextBytes(expected);
        byte[] actual = new byte[expected.Length];
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            PacketSize = 32767,
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();
        using (var ddl = new SqlCommand("CREATE TABLE #BlobSync (Data VARBINARY(MAX) NOT NULL);", conn))
        {
            ddl.ExecuteNonQuery();
        }
        using (var cmd = new SqlCommand("INSERT INTO #BlobSync VALUES (@d);", conn))
        {
            cmd.Parameters.Add("@d", SqlDbType.VarBinary, -1).Value = expected;
            cmd.ExecuteNonQuery();
        }

        // Act
        int totalRead = 0;
        using (var qry = new SqlCommand("SELECT Data FROM #BlobSync;", conn))
        using (SqlDataReader r = qry.ExecuteReader(CommandBehavior.SequentialAccess))
        {
            Assert.IsTrue(r.Read());
            while (totalRead < actual.Length)
            {
                long chunk = r.GetBytes(0, totalRead, actual, totalRead, actual.Length - totalRead);
                if (chunk <= 0) break;
                totalRead += (int)chunk;
            }
        }

        // Assert
        Assert.AreEqual(expected.Length, totalRead);
        Assert.IsTrue(expected.AsSpan().SequenceEqual(actual));
    }

    /// <summary>
    /// 測試 Named Pipe 同步查詢觸發 WAIT_TIMEOUT 時，CancelIoEx + GetOverlappedResult 應安全完成並擲出逾時 SqlException (-2)。
    /// </summary>
    [TestMethod]
    public void Given_SlowSyncQueryOverNamedPipe_When_ExceedingCommandTimeout_Then_ThrowsTimeoutSqlExceptionCleanly()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();
        using var cmd = new SqlCommand("WAITFOR DELAY '00:00:04'; SELECT 1;", conn) { CommandTimeout = 1 };

        // Act
        Action act = () =>
        {
            using SqlDataReader r = cmd.ExecuteReader();
            _ = r.Read();
        };

        // Assert
        SqlException ex = Assert.ThrowsException<SqlException>(act);
        Assert.AreEqual(-2, ex.Number);
    }

    /// <summary>
    /// 測試 Named Pipe 搭配 PacketSize=32767 執行多批次 >5 MiB 非同步 SqlBulkCopy（驗證多槽重疊寫入、滑動視窗與 POH 緩衝區）。
    /// </summary>
    [TestMethod]
    public async Task Given_MultiMegabyteBlobs_When_BulkCopyingWithLargePackets_Then_PersistsExactChecksum()
    {
        // Arrange
        const int rowCount = 90;
        const int blobSize = 65_536; // 90 * 64 KiB = 5.625 MiB
        byte[] expectedDigest;
        var rows = new List<OverlappedPipeBlobRow>(rowCount);
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            for (int i = 0; i < rowCount; i++)
            {
                byte[] payload = new byte[blobSize];
                new Random(1000 + i).NextBytes(payload);
                hasher.AppendData(payload);
                rows.Add(new OverlappedPipeBlobRow { Id = i, Payload = payload });
            }
            expectedDigest = hasher.GetHashAndReset();
        }
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            PacketSize = 32767,
            Pooling = false,
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #PipeBlobs (Id INT NOT NULL PRIMARY KEY, Payload VARBINARY(MAX) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }

        // Act
        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#PipeBlobs", BatchSize = 30 })
        {
            await bulk.WriteToServerAsync(rows);
        }

        // Assert
        byte[] actualDigest;
        byte[] readBuf = new byte[blobSize];
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        await using (var qry = new SqlCommand("SELECT Payload FROM #PipeBlobs ORDER BY Id;", conn))
        await using (SqlDataReader r = await qry.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
        {
            int count = 0;
            while (await r.ReadAsync())
            {
                int pos = 0;
                while (pos < blobSize)
                {
                    long n = r.GetBytes(0, pos, readBuf, pos, blobSize - pos);
                    if (n <= 0) break;
                    pos += (int)n;
                }
                Assert.AreEqual(blobSize, pos);
                hasher.AppendData(readBuf);
                count++;
            }
            Assert.AreEqual(rowCount, count);
            actualDigest = hasher.GetHashAndReset();
        }
        Assert.IsTrue(expectedDigest.AsSpan().SequenceEqual(actualDigest));
    }

    /// <summary>
    /// 測試透過 TCP Loopback Bridge 開啟 TLS (Encrypt=Mandatory) 執行 >128 KiB 多封包查詢與 1,000 列 SqlBulkCopy。
    /// </summary>
    [TestMethod]
    public async Task Given_TcpTlsBridge_When_RunningMultiPacketQueryAndBulkCopy_Then_SucceedsViaSslPassthrough()
    {
        // Arrange
        (IAsyncDisposable? bridge, string cs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Mandatory);
        await using var _ = bridge;
        byte[] expectedBlob = new byte[150 * 1024];
        new Random(4242).NextBytes(expectedBlob);
        var bulkRows = new List<OverlappedPipeBlobRow>(1000);
        byte[] small = new byte[128];
        new Random(99).NextBytes(small);
        for (int i = 0; i < 1000; i++)
        {
            bulkRows.Add(new OverlappedPipeBlobRow { Id = i, Payload = small });
        }

        // Act
        int bulkCount;
        byte[] actualBlob;
        SqlConnectionEncryptionMode? encMode;
        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync();
            encMode = conn.EncryptionInfo.NegotiatedEncryptionMode;
            await using (var ddl = new SqlCommand("CREATE TABLE #TlsBulk (Id INT NOT NULL PRIMARY KEY, Payload VARBINARY(MAX) NOT NULL);", conn))
            {
                await ddl.ExecuteNonQueryAsync();
            }
            using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#TlsBulk", BatchSize = 250 })
            {
                await bulk.WriteToServerAsync(bulkRows);
            }
            await using (var cnt = new SqlCommand("SELECT COUNT(*) FROM #TlsBulk;", conn))
            {
                bulkCount = (int)(await cnt.ExecuteScalarAsync())!;
            }
            await using var blobCmd = new SqlCommand("SELECT @b;", conn);
            blobCmd.Parameters.Add("@b", SqlDbType.VarBinary, -1).Value = expectedBlob;
            actualBlob = (byte[])(await blobCmd.ExecuteScalarAsync())!;
        }

        // Assert
        Assert.AreEqual(SqlConnectionEncryptionMode.Full, encMode);
        Assert.AreEqual(1000, bulkCount);
        Assert.IsTrue(expectedBlob.AsSpan().SequenceEqual(actualBlob));
    }

    /// <summary>
    /// 測試非 TLS TCP 連線交替使用不同 CommandTimeout 與無限逾時執行同步查詢（驗證 ReceiveTimeout 快取）。
    /// </summary>
    [TestMethod]
    public async Task Given_NonTlsTcpBridge_When_AlternatingSyncCommandTimeouts_Then_AllQueriesSucceed()
    {
        // Arrange
        (IAsyncDisposable? bridge, string cs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Optional);
        await using var _ = bridge;
        using var conn = new SqlConnection(cs);
        conn.Open();
        int[] timeouts = { 30, 30, 10, 0, 0, 15, 30 };
        int sum = 0;

        // Act
        for (int i = 0; i < timeouts.Length; i++)
        {
            using var cmd = new SqlCommand("SELECT 5;", conn) { CommandTimeout = timeouts[i] };
            sum += (int)cmd.ExecuteScalar()!;
        }

        // Assert
        Assert.AreEqual(timeouts.Length * 5, sum);
    }
}
