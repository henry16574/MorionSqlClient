using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供 BulkCopy 測試 NOT NULL 驗證之資料列。</summary>
[SqlRowSource]
public sealed class BulkNotNullTestRow
{
    public int Id { get; set; }
    public string? RequiredText { get; set; }
}

/// <summary>供 BulkCopy 測試 TimeOnly 與 TimeOnly? 快速寫入路徑之資料列。</summary>
[SqlRowSource]
public sealed class BulkTimeOnlyTestRow
{
    public int Id { get; set; }
    public TimeOnly StartAt { get; set; }
    public TimeOnly? EndAt { get; set; }
}

/// <summary>供測試字串型 Enum Output 參數透過編譯期攔截器回讀之參數類別。</summary>
public sealed class StringEnumOutputParam
{
    [SqlParam(DbType = SqlDbType.NVarChar, Size = 32, Direction = ParameterDirection.Output)]
    public SampleOrderStatus Status { get; set; }
}

/// <summary>
/// 驗證核心協定、參數、指令、緩衝、BulkCopy、TLS/SNI 並發、非同步完成器與 MetaType 修復（<c>C2</c>、<c>C3</c>、<c>C6</c>–<c>C9</c>、<c>H1</c>、<c>H2</c>、<c>H7</c>、<c>H14</c>、<c>M1</c>、<c>M8</c>、<c>M10</c>、<c>L1</c>）。
/// </summary>
[TestClass]
public sealed class CoreProtocolAndConnectionRegressionTests
{
    /// <summary>驗證以零配置 SetValue 賦值之 InputOutput 參數執行後，Value 必須回傳伺服器寫回的新值與 DBNull 而非殘留舊值。</summary>
    [TestMethod]
    public async Task Given_SetValueInputOutputParameters_When_ExecutedOnSqlServer_Then_ReturnsServerOutputAndNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SET @p1 = 999; SET @p2 = NULL;", conn);
        var p1 = new SqlParameter("@p1", SqlDbType.Int) { Direction = ParameterDirection.InputOutput };
        p1.SetValue(123);
        var p2 = new SqlParameter("@p2", SqlDbType.Int) { Direction = ParameterDirection.InputOutput };
        p2.SetValue(456);
        cmd.Parameters.Add(p1);
        cmd.Parameters.Add(p2);

        // Act
        await cmd.ExecuteNonQueryAsync();

        // Assert
        Assert.AreEqual(999, p1.Value);
        Assert.AreEqual(DBNull.Value, p2.Value);
    }

    /// <summary>驗證 SetValue(int) 搭配不同固定寬度 SqlDbType.BigInt 時應自動轉型並正確執行，不得拋出 NullReferenceException。</summary>
    [TestMethod]
    public async Task Given_SetValueIntWithExplicitBigIntSqlDbType_When_ExecutedOnSqlServer_Then_CoercesWithoutNullReference()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @p + 1", conn);
        var p = new SqlParameter("@p", SqlDbType.BigInt);
        p.SetValue(42);
        cmd.Parameters.Add(p);

        // Act
        object? result = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(43L, result);
    }

    /// <summary>驗證 SqlBuffer 以 SetToVectorSlice 儲存過大池化緩衝區時，ByteArrayInternal 回傳精準長度的獨立複本而不洩漏尾部資料。</summary>
    [TestMethod]
    public void Given_OversizedPooledBufferInSqlBufferVectorSlice_When_ReadingByteArrayInternal_Then_ReturnsExactIsolatedCopy()
    {
        // Arrange
        byte[] pooledScratch = new byte[64];
        for (int i = 0; i < pooledScratch.Length; i++) pooledScratch[i] = (byte)(i + 1);
        var sqlBuffer = new SqlBuffer();
        sqlBuffer.SetToVectorSlice(pooledScratch, sliceLength: 12, elementCount: 1, elementType: 0);

        // Act
        byte[] copied = sqlBuffer.ByteArray;
        pooledScratch[0] = 0xFF;

        // Assert
        Assert.AreEqual(12, copied.Length);
        Assert.AreEqual((byte)1, copied[0]);
        Assert.AreEqual((byte)12, copied[11]);
    }

    /// <summary>驗證大型跨封包非同步讀取 NVARCHAR(MAX) 與 VARBINARY(MAX) 後續接欄位不會發生 PLP 偏移覆寫或資料損毀。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPlpColumns_When_ReadAsynchronously_Then_PreservesAllBytesAndTrailingColumn()
    {
        // Arrange
        string expectedText = new string('A', 35_000) + new string('Z', 35_000);
        byte[] expectedBytes = new byte[70_000];
        for (int i = 0; i < expectedBytes.Length; i++) expectedBytes[i] = (byte)(i * 31);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @txt, @bin, CAST(777 AS INT)", conn);
        cmd.Parameters.Add("@txt", SqlDbType.NVarChar, -1).Value = expectedText;
        cmd.Parameters.Add("@bin", SqlDbType.VarBinary, -1).Value = expectedBytes;

        // Act
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        bool read = await reader.ReadAsync();
        string actualText = reader.GetString(0);
        byte[] actualBytes = (byte[])reader.GetValue(1);
        int trailing = reader.GetInt32(2);

        // Assert
        Assert.IsTrue(read);
        Assert.AreEqual(expectedText, actualText);
        CollectionAssert.AreEqual(expectedBytes, actualBytes);
        Assert.AreEqual(777, trailing);
    }

    /// <summary>驗證 SqlBulkCopy 快速路徑將 null 寫入 NOT NULL 欄位時應拋出 InvalidOperationException 而非寫入損毀封包。</summary>
    [TestMethod]
    public async Task Given_NullValueForNotNullBulkColumn_When_WriteToServerAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #BulkNotNull (Id INT NOT NULL, RequiredText NVARCHAR(50) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        var rows = new[] { new BulkNotNullTestRow { Id = 1, RequiredText = null } };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkNotNull" };

        // Act
        Func<Task> act = async () => await bulk.WriteToServerAsync(rows);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>驗證 SqlBulkCopy 快速路徑可透過 [SqlRowSource] 正確批次寫入 TimeOnly 與 TimeOnly? 並原樣讀回。</summary>
    [TestMethod]
    public async Task Given_TimeOnlyRowSource_When_BulkCopiedAsync_Then_RoundtripsExactTimeValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #BulkTimeOnly (Id INT NOT NULL, StartAt TIME(7) NOT NULL, EndAt TIME(7) NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        var rows = new[]
        {
            new BulkTimeOnlyTestRow { Id = 1, StartAt = new TimeOnly(8, 15, 30), EndAt = new TimeOnly(17, 45, 10) },
            new BulkTimeOnlyTestRow { Id = 2, StartAt = new TimeOnly(23, 59, 59), EndAt = null },
        };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkTimeOnly" };

        // Act
        await bulk.WriteToServerAsync(rows);
        await using var verify = new SqlCommand("SELECT StartAt, EndAt FROM #BulkTimeOnly ORDER BY Id", conn);
        await using SqlDataReader r = await verify.ExecuteReaderAsync();
        bool hasRow1 = await r.ReadAsync();
        TimeSpan s1 = hasRow1 ? r.GetTimeSpan(0) : default;
        TimeSpan e1 = hasRow1 ? r.GetTimeSpan(1) : default;
        bool hasRow2 = await r.ReadAsync();
        TimeSpan s2 = hasRow2 ? r.GetTimeSpan(0) : default;
        bool e2Null = hasRow2 && r.IsDBNull(1);

        // Assert
        Assert.IsTrue(hasRow1);
        Assert.IsTrue(hasRow2);
        Assert.AreEqual(new TimeSpan(8, 15, 30), s1);
        Assert.AreEqual(new TimeSpan(17, 45, 10), e1);
        Assert.AreEqual(new TimeSpan(23, 59, 59), s2);
        Assert.IsTrue(e2Null);
    }

    /// <summary>驗證啟用 Encrypt 與 MARS 的連線上高度併發交錯執行同步與非同步查詢時，TLS 串流與 SMUX_SYN 不會發生併發寫入崩潰或死鎖。</summary>
    [TestMethod]
    public async Task Given_EncryptedMarsConnection_When_ExecutingConcurrentSyncAndAsyncQueries_Then_CompletesWithoutCrashOrDeadlock()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            MultipleActiveResultSets = true,
            Pooling = false,
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var tasks = new List<Task<int>>();

        // Act
        for (int i = 0; i < 12; i++)
        {
            int idx = i;
            if ((idx & 1) == 0)
            {
                tasks.Add(Task.Run(() =>
                {
                    using var cmd = new SqlCommand($"SELECT {idx}", conn);
                    return (int)cmd.ExecuteScalar()!;
                }));
            }
            else
            {
                tasks.Add(Task.Run(async () =>
                {
                    await using var cmd = new SqlCommand($"SELECT {idx}", conn);
                    return (int)(await cmd.ExecuteScalarAsync())!;
                }));
            }
        }
        int[] results = await Task.WhenAll(tasks);

        // Assert
        Assert.AreEqual(12, results.Length);
        for (int i = 0; i < 12; i++)
        {
            Assert.AreEqual(i, results[i]);
        }
    }

    /// <summary>驗證已取消 Token 傳入 ExecuteScalarAsync/ExecuteNonQueryAsync 後，不洩漏非同步計數器且同連線可立即繼續正常查詢。</summary>
    [TestMethod]
    public async Task Given_PreCanceledAsyncCommands_When_FollowedByHealthyQuery_Then_ConnectionRemainsReusable()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd1 = new SqlCommand("SELECT 1", conn);
        await using var cmd2 = new SqlCommand("SELECT 1", conn);
        try { await cmd1.ExecuteScalarAsync(cts.Token); } catch (OperationCanceledException) { }
        try { await cmd2.ExecuteNonQueryAsync(cts.Token); } catch (OperationCanceledException) { }
        await using var healthyCmd = new SqlCommand("SELECT 1234", conn);

        // Act
        object? result = await healthyCmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(1234, result);
    }

    /// <summary>驗證重複執行相同查詢並命中 TdsColumnMetadataCache 時，SqlCommand.StatementCompleted 事件仍於每次執行皆正常觸發。</summary>
    [TestMethod]
    public async Task Given_CachedMetadataQuery_When_ExecutedRepeatedly_Then_StatementCompletedFiresEveryTime()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        int firedCount = 0;
        await using var cmd = new SqlCommand("SELECT 1 AS A, N'ok' AS B", conn);
        cmd.StatementCompleted += (_, _) => Interlocked.Increment(ref firedCount);

        // Act
        for (int i = 0; i < 3; i++)
        {
            await using SqlDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) { }
        }

        // Assert
        Assert.AreEqual(3, firedCount);
    }

    /// <summary>驗證 ORM 輸出列舉參數搭配字串 SqlDbType 於 SQL Server 回寫字串列舉名時可透過生成輔助函式正確還原。</summary>
    [TestMethod]
    public async Task Given_StringEnumOutputParam_When_ExecutedViaOrmInterceptor_Then_ReadsBackEnumFromString()
    {
        // Arrange
        var args = new StringEnumOutputParam { Status = SampleOrderStatus.Pending };
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        await conn.ExecuteAsync("SET @Status = N'Active'", args);

        // Assert
        Assert.AreEqual(SampleOrderStatus.Active, args.Status);
    }

    /// <summary>驗證 TdsAsyncReadCompletion 在舊世代 OnReadFaulted 佇列尚未執行前即重新 Arm() 並成功完成時，不會被過期例外污染。</summary>
    [TestMethod]
    public async Task Given_DelayedFaultFromPreviousGeneration_When_ReArmedAndCompleted_Then_IgnoresStaleFault()
    {
        // Arrange
        var completion = new TdsAsyncReadCompletion();
        _ = completion.Arm(runContinuationsAsynchronously: false);
        completion.OnReadFaulted(new IOException("stale fault"));

        // Act
        ValueTask<bool> nextRead = completion.Arm(runContinuationsAsynchronously: false);
        completion.OnReadCompleted();
        bool ok = await nextRead;
        await Task.Delay(25);

        // Assert
        Assert.IsTrue(ok);
    }

    /// <summary>驗證 SqlDataReader.GetChars(ordinal, 0, Span&lt;char&gt;.Empty) 遇 NULL 欄位時仍依標準 ADO.NET 拋出 SqlNullValueException。</summary>
    [TestMethod]
    public async Task Given_NullStringColumn_When_GetCharsCalledWithEmptySpan_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS NVARCHAR(20))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();

        // Act
        Action act = () => _ = reader.GetChars(0, 0, Span<char>.Empty);

        // Assert
        Assert.ThrowsException<SqlNullValueException>(act);
    }

    /// <summary>驗證 MetaType.GetNullSqlValue 涵蓋 SqlJson、SqlBytes、SqlChars、DateOnly、TimeOnly 與 string，回傳正確的空值物件。</summary>
    [TestMethod]
    public void Given_SqlTypesAndDateTimeOnly_When_GetNullSqlValueCalled_Then_ReturnsExpectedNullInstances()
    {
        // Arrange
        Type[] types = { typeof(SqlJson), typeof(SqlBytes), typeof(SqlChars), typeof(DateOnly), typeof(TimeOnly), typeof(string) };

        // Act
        object jsonNull = MetaType.GetNullSqlValue(types[0]);
        object bytesNull = MetaType.GetNullSqlValue(types[1]);
        object charsNull = MetaType.GetNullSqlValue(types[2]);
        object dateOnlyNull = MetaType.GetNullSqlValue(types[3]);
        object timeOnlyNull = MetaType.GetNullSqlValue(types[4]);
        object stringNull = MetaType.GetNullSqlValue(types[5]);

        // Assert
        Assert.IsInstanceOfType<SqlJson>(jsonNull);
        Assert.IsTrue(((SqlJson)jsonNull).IsNull);
        Assert.IsInstanceOfType<SqlBytes>(bytesNull);
        Assert.IsTrue(((SqlBytes)bytesNull).IsNull);
        Assert.IsInstanceOfType<SqlChars>(charsNull);
        Assert.IsTrue(((SqlChars)charsNull).IsNull);
        Assert.AreSame(DBNull.Value, dateOnlyNull);
        Assert.AreSame(DBNull.Value, timeOnlyNull);
        Assert.AreSame(DBNull.Value, stringNull);
    }
}
