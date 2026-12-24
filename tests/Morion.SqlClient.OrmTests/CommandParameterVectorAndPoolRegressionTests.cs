using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供 BulkCopy 測試 TimeSpan 範圍錯誤與 Nullable 字串寫入之資料列。</summary>
[SqlRowSource]
public sealed class BulkCopyAuditTypedRow
{
    public int Id { get; set; }
    public string? TextVal { get; set; }
    public TimeSpan Duration { get; set; }
    public DateTime LegacyDt { get; set; }
}

/// <summary>
/// 驗證指令併發、交易非同步、TDS 讀取與 PLP、SqlParameter 原始值快速路徑、SqlVector、SpanParse、BulkCopy、連線池與 SNI 修復之回歸測試。
/// </summary>
[TestClass]
public sealed class CommandParameterVectorAndPoolRegressionTests
{
    #region 指令併發與融合查詢計數器（C1, C2）

    /// <summary>驗證融合非同步查詢於 SQL 執行錯誤後不會低溢位非同步計數器，且連線可乾淨復用。</summary>
    [TestMethod]
    public async Task Given_FusedAsyncQueryWithServerError_When_ReusingConnection_Then_SucceedsWithoutAsyncCountCorruption()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await Assert.ThrowsExceptionAsync<SqlException>(() => conn.QueryAsync<int>("SELECT 1 / 0"));

        // Act
        int result = await conn.ExecuteScalarAsync<int>("SELECT 42");

        // Assert
        Assert.AreEqual(42, result);
    }

    /// <summary>驗證同一 SqlCommand 併發呼叫 ExecuteScalarAsync 時會安全拒收第二個呼叫，且第一個執行正常完成。</summary>
    [TestMethod]
    public async Task Given_InFlightScalarAsyncCommand_When_ConcurrentExecuteScalarAsyncCalled_Then_SecondThrowsAndFirstCompletes()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("WAITFOR DELAY '00:00:00.250'; SELECT 77;", conn);

        // Act
        Task<object?> firstTask = cmd.ExecuteScalarAsync();
        await Task.Delay(30);
        Func<Task> secondAct = () => cmd.ExecuteScalarAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(secondAct);
        object? firstResult = await firstTask;
        Assert.AreEqual(77, firstResult);
    }

    #endregion

    #region 交易非同步與儲存點（C3, C4, H7, M3, M10）

    /// <summary>驗證 SqlTransaction.RollbackAsync 遇已取消之 CancellationToken 時遵循 TAP 慣例回傳已取消 Task 而非同步拋錯。</summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_CallingTransactionRollbackAsync_Then_ReturnsFaultedOrCanceledTaskAsynchronously()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Task rollbackTask = tx.RollbackAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => rollbackTask);
        await tx.RollbackAsync();
    }

    /// <summary>驗證長度 32 字元（SQL Server 儲存點識別碼最大長度）之儲存點名稱可於 SaveAsync 與 RollbackAsync 正常運作。</summary>
    [TestMethod]
    public async Task Given_MaxSql32CharSavepointName_When_SavingAndRollingBackAsync_Then_SucceedsCleanly()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        string savepoint32 = new('S', 32);

        // Act
        await tx.SaveAsync(savepoint32);
        await tx.RollbackAsync(savepoint32);
        await tx.CommitAsync();
        int check = await conn.ExecuteScalarAsync<int>("SELECT 1");

        // Assert
        Assert.AreEqual(1, check);
    }

    /// <summary>驗證超過 127 字元（128 字元會使 1-byte 長度溢位成 0）之儲存點名稱應拋出 ArgumentOutOfRangeException 而非靜默截斷封包。</summary>
    [TestMethod]
    public async Task Given_128CharSavepointName_When_CallingSaveAsync_Then_ThrowsArgumentOutOfRangeWithoutCorruptingConnection()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        string savepoint128 = new('S', 128);

        // Act
        Func<Task> act = () => tx.SaveAsync(savepoint128);

        // Assert
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(act);
        await tx.RollbackAsync();
        int check = await conn.ExecuteScalarAsync<int>("SELECT 1");
        Assert.AreEqual(1, check);
    }

    /// <summary>驗證尚有開啟中 DataReader 時呼叫 CommitAsync 失敗後不會洩漏 MARS Session 且後續查詢仍可正常運作。</summary>
    [TestMethod]
    public async Task Given_ActiveReaderOnMarsTransaction_When_CommitAsyncFails_Then_DoesNotLeakSession()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = true
        };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        await using var cmd = new SqlCommand("SELECT 1 UNION ALL SELECT 2", conn, tx);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Func<Task> act = () => tx.CommitAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<SqlException>(act);
        await reader.DisposeAsync();
        int verify = await conn.ExecuteScalarAsync<int>("SELECT 99");
        Assert.AreEqual(99, verify);
    }

    #endregion

    #region Reader 非同步、多封包 PLP 與 GetChars（C5, C6, C11, H4, H5, M10, M11）

    /// <summary>驗證多結果集提早以 DisposeAsync 關閉時可乾淨排空剩餘資料列並讓連線繼續執行下一個查詢。</summary>
    [TestMethod]
    public async Task Given_MultiResultSetWithEarlyDisposeAsync_When_DisposingReaderEarly_Then_ConnectionRemainsReusable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N, REPLICATE(N'A', 200) AS Pad FROM sys.all_objects a CROSS JOIN sys.all_objects b; " +
            "SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS M FROM sys.all_objects;",
            conn);

        // Act
        await using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
        {
            Assert.IsTrue(await reader.ReadAsync());
            Assert.IsTrue(await reader.NextResultAsync());
            Assert.IsTrue(await reader.ReadAsync());
        }
        int followUp = await conn.ExecuteScalarAsync<int>("SELECT 12345");

        // Assert
        Assert.AreEqual(12345, followUp);
    }

    /// <summary>驗證大於多個 TDS 封包（> 40 KB）之 NVARCHAR(MAX) PLP 欄位在非同步讀取時內容完整無損毀。</summary>
    [TestMethod]
    public async Task Given_LargeMultiPacketPlpString_When_ReadAsyncCalled_Then_ReturnsExactPayload()
    {
        // Arrange
        string expected = new('Z', 45_000);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT REPLICATE(CAST(N'Z' AS NVARCHAR(MAX)), 45000)", conn);

        // Act
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        string actual = reader.GetString(0);

        // Assert
        Assert.AreEqual(expected.Length, actual.Length);
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 GetChars(Span) 傳入超過 int.MaxValue 之 dataOffset 時與標準 SqlDataReader.GetChars 一致拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public async Task Given_DataOffsetGreaterThanIntMaxValue_When_CallingZeroAllocGetChars_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT N'hello'", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();
        char[] dest = new char[8];

        // Act
        Action act = () => _ = reader.GetChars(0, (long)int.MaxValue + 10L, dest.AsSpan());

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    #endregion

    #region SqlParameter 原始值快速路徑（C12）

    /// <summary>驗證以 SetValue(int) 賦值之 SqlParameter 在 Clone 後保留正確值與推導型別。</summary>
    [TestMethod]
    public void Given_PrimitiveIntParameter_When_Cloned_Then_PreservesValueAndInferredType()
    {
        // Arrange
        var p = new SqlParameter("@p", 0);
        p.ResetSqlDbType();
        p.SetValue(42);

        // Act
        var clone = (SqlParameter)((ICloneable)p).Clone();

        // Assert
        Assert.AreEqual(42, clone.Value);
        Assert.AreEqual(SqlDbType.Int, clone.SqlDbType);
    }

    /// <summary>驗證以 SetValue(int) 賦值之 SqlParameter 存取 SqlValue 時回傳 SqlInt32 而非 SqlInt32.Null。</summary>
    [TestMethod]
    public void Given_PrimitiveIntParameter_When_ReadingSqlValue_Then_ReturnsSqlInt32()
    {
        // Arrange
        var p = new SqlParameter { ParameterName = "@p" };
        p.SetValue(123);

        // Act
        object sqlVal = p.SqlValue;

        // Assert
        Assert.AreEqual(new SqlInt32(123), sqlVal);
    }

    /// <summary>驗證以 SetValue(decimal) 賦值之 SqlParameter 可正確推算 Precision 與 Scale。</summary>
    [TestMethod]
    public void Given_PrimitiveDecimalParameter_When_ReadingPrecisionAndScale_Then_ReturnsActualMetadata()
    {
        // Arrange
        var p = new SqlParameter { ParameterName = "@p" };
        p.SetValue(1234.567m);

        // Act
        byte precision = p.PrecisionInternal;
        byte scale = p.ScaleInternal;

        // Assert
        Assert.AreEqual((byte)7, precision);
        Assert.AreEqual((byte)3, scale);
    }

    /// <summary>驗證未鎖定 SqlDbType 之參數先 SetValue(int) 再覆寫為字串後，推導型別應更新為 NVarChar 並可正常執行查詢。</summary>
    [TestMethod]
    public async Task Given_InferredPrimitiveIntParameter_When_OverwrittenWithString_Then_UpdatesSqlDbTypeAndExecutes()
    {
        // Arrange
        var p = new SqlParameter { ParameterName = "@p" };
        p.SetValue(42);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @p", conn);
        cmd.Parameters.Add(p);

        // Act
        p.Value = "hello-morion";
        object? result = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, p.SqlDbType);
        Assert.AreEqual("hello-morion", result);
    }

    #endregion

    #region SqlVector 預設值與 ORM NULL 處理（H12）

    /// <summary>驗證 default(SqlVector&lt;float&gt;) 與 default(SqlVector&lt;Half&gt;) 均視為 Null 且可安全讀取內部屬性不拋錯。</summary>
    [TestMethod]
    public void Given_DefaultSqlVectorStructs_When_InspectingNullAndPayload_Then_TreatedAsNullSafely()
    {
        // Arrange
        SqlVector<float> defaultFloat = default;
        SqlVector<Half> defaultHalf = default;

        // Act
        bool floatIsNull = defaultFloat.IsNull;
        bool halfIsNull = defaultHalf.IsNull;
        byte[] floatPayload = ((ISqlVector)defaultFloat).VectorPayload;
        byte[] halfPayload = ((ISqlVector)defaultHalf).VectorPayload;

        // Assert
        Assert.IsTrue(floatIsNull);
        Assert.IsTrue(halfIsNull);
        Assert.AreEqual(0, floatPayload.Length);
        Assert.AreEqual(0, halfPayload.Length);
    }

    /// <summary>驗證 SqlVector&lt;float&gt;.Parse 遇 JSON 字面值 "null" 時拋出 InvalidOperationException（內層為 JsonException）而非產出損毀非 Null 向量。</summary>
    [TestMethod]
    public void Given_JsonNullLiteral_When_CallingSqlVectorParse_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        const string jsonNull = "null";

        // Act
        Action act = () => _ = SqlVector<float>.Parse(jsonNull);

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        Assert.IsInstanceOfType<System.Text.Json.JsonException>(ex.InnerException);
    }

    /// <summary>驗證 SqlOrmRuntime.ConvertScalar 遇 DBNull 時對 SqlVector、SqlJson 與 SqlXml 均回傳有效 Null 實例。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForSqlTypes_Then_ReturnsValidNullSentinels()
    {
        // Arrange
        object dbNull = DBNull.Value;

        // Act
        SqlVector<float> vecFloat = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(dbNull);
        SqlVector<Half> vecHalf = SqlOrmRuntime.ConvertScalar<SqlVector<Half>>(dbNull);
        SqlJson json = SqlOrmRuntime.ConvertScalar<SqlJson>(dbNull);
        SqlXml xml = SqlOrmRuntime.ConvertScalar<SqlXml>(dbNull);

        // Assert
        Assert.IsTrue(vecFloat.IsNull);
        Assert.IsTrue(vecHalf.IsNull);
        Assert.IsTrue(json.IsNull);
        Assert.IsTrue(xml.IsNull);
    }

    #endregion

    #region SqlConnectionStringBuilder 原子性與列舉器防禦（H11）

    /// <summary>驗證設入無效 ConnectionString 失敗時應完整回滾，保留先前已設定的有效屬性。</summary>
    [TestMethod]
    public void Given_ValidConnectionStringBuilder_When_AssigningInvalidConnectionString_Then_RollsBackPreviousStateAtomically()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = "OriginalServer",
            InitialCatalog = "OriginalDb",
            ConnectTimeout = 45
        };

        // Act
        Action act = () => csb.ConnectionString = "Data Source=Broken;UnknownKeywordThatDoesNotExist=123";

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
        Assert.AreEqual("OriginalServer", csb.DataSource);
        Assert.AreEqual("OriginalDb", csb.InitialCatalog);
        Assert.AreEqual(45, csb.ConnectTimeout);
    }

    /// <summary>驗證透過基底 DbConnectionStringBuilder 參考讀取 ConnectionString 時可回傳完整連線字串。</summary>
    [TestMethod]
    public void Given_PopulatedSqlConnectionStringBuilder_When_ReadingViaBaseDbConnectionStringBuilder_Then_ReturnsNonEmptyConnectionString()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = "PolyServer",
            InitialCatalog = "PolyDb"
        };
        DbConnectionStringBuilder baseRef = csb;

        // Act
        string baseConnStr = baseRef.ConnectionString;

        // Assert
        StringAssert.Contains(baseConnStr, "PolyServer");
        StringAssert.Contains(baseConnStr, "PolyDb");
    }

    /// <summary>驗證 SpecifiedKeywordEnumerator 於 MoveNext 呼叫前存取 Key 或 Value 時拋出 InvalidOperationException 而非 IndexOutOfRangeException。</summary>
    [TestMethod]
    public void Given_FreshConnectionStringEnumerator_When_ReadingKeyBeforeMoveNext_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder { DataSource = "TestSrv" };
        IDictionaryEnumerator enumerator = ((IDictionary)csb).GetEnumerator();

        // Act
        Action readKey = () => _ = enumerator.Key;
        Action readValue = () => _ = enumerator.Value;

        // Assert
        Assert.ThrowsException<InvalidOperationException>(readKey);
        Assert.ThrowsException<InvalidOperationException>(readValue);
    }

    #endregion

    #region SqlBulkCopy 強型別寫入邊界與錯誤包裝（H6, M8）

    /// <summary>驗證強型別 BulkCopy 寫入 null 字串至允許 NULL 之 NVARCHAR 欄位時寫入 SQL NULL 而非拋出 NRE。</summary>
    [TestMethod]
    public async Task Given_NullStringInTypedRowSource_When_BulkCopyingToNullableColumn_Then_WritesSqlNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("CREATE TABLE #BulkNullStr (Id INT NOT NULL, TextVal NVARCHAR(50) NULL, Duration TIME NOT NULL, LegacyDt DATETIME NOT NULL);");
        var rows = new List<BulkCopyAuditTypedRow>
        {
            new() { Id = 1, TextVal = null, Duration = TimeSpan.FromHours(2), LegacyDt = new DateTime(2025, 6, 1) }
        };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkNullStr" };

        // Act
        await bulk.WriteToServerAsync(rows);
        string? stored = await conn.ExecuteScalarAsync<string?>("SELECT TextVal FROM #BulkNullStr WHERE Id = 1");

        // Assert
        Assert.IsNull(stored);
    }

    /// <summary>驗證強型別 BulkCopy 寫入超出 [0, 24h) 之 TimeSpan 至 SQL TIME 欄位時拋出附欄位名稱之 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_OutOfRangeTimeSpan_When_BulkCopyingToTimeColumn_Then_ThrowsWrappedInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("CREATE TABLE #BulkBadTime (Id INT NOT NULL, TextVal NVARCHAR(50) NULL, Duration TIME NOT NULL, LegacyDt DATETIME NOT NULL);");
        var rows = new List<BulkCopyAuditTypedRow>
        {
            new() { Id = 1, TextVal = "ok", Duration = TimeSpan.FromHours(25), LegacyDt = new DateTime(2025, 6, 1) }
        };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkBadTime" };

        // Act
        Func<Task> act = () => bulk.WriteToServerAsync(rows);

        // Assert
        InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, "Duration");
    }

    /// <summary>驗證強型別 BulkCopy 寫入早於 1753-01-01 之 DateTime 至 DATETIME 欄位時拋出附欄位名稱之 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_OutOfRangeLegacyDateTime_When_BulkCopyingToDateTimeColumn_Then_ThrowsWrappedInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("CREATE TABLE #BulkBadDt (Id INT NOT NULL, TextVal NVARCHAR(50) NULL, Duration TIME NOT NULL, LegacyDt DATETIME NOT NULL);");
        var rows = new List<BulkCopyAuditTypedRow>
        {
            new() { Id = 1, TextVal = "ok", Duration = TimeSpan.FromHours(1), LegacyDt = new DateTime(1700, 1, 1) }
        };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkBadDt" };

        // Act
        Func<Task> act = () => bulk.WriteToServerAsync(rows);

        // Assert
        InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, "LegacyDt");
    }

    #endregion

    #region OrmCommandPool 與 SNI 穩健性（M2, H9, H10, M9）

    /// <summary>驗證 OrmCommandCache 冷路徑傳入負數 commandTimeout 時應立即拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_NegativeCommandTimeout_When_RentingNewOrmCommand_Then_ThrowsArgumentException()
    {
        // Arrange
        using var conn = new SqlConnection();
        var cache = new OrmCommandCache();

        // Act
        Action act = () => cache.RentCommand(conn, "SELECT 1", transaction: null, commandTimeout: -5, commandType: CommandType.Text);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 OrmCommandCache 歸還指令時清除自訂 RetryLogicProvider 與重設 UpdatedRowSource，且重複歸還為冪等操作。</summary>
    [TestMethod]
    public void Given_PooledCommandWithCustomState_When_ReturnedTwiceAndRented_Then_ResetsStateSafely()
    {
        // Arrange
        using var conn = new SqlConnection();
        var cache = new OrmCommandCache();
        SqlCommand cmd = cache.RentCommand(conn, "SELECT 1", transaction: null, commandTimeout: 10, commandType: CommandType.Text);
        SqlRetryLogicBaseProvider customRetry = SqlConfigurableRetryFactory.CreateFixedRetryProvider(
            new SqlRetryLogicOption { NumberOfTries = 2, DeltaTime = TimeSpan.FromMilliseconds(1) });
        cmd.UpdatedRowSource = UpdateRowSource.None;
        cmd.RetryLogicProvider = customRetry;

        // Act
        cache.ReturnCommand(cmd);
        cache.ReturnCommand(cmd);
        SqlCommand rentedAgain = cache.RentCommand(conn, "SELECT 2", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Assert
        Assert.AreSame(cmd, rentedAgain);
        Assert.AreEqual(UpdateRowSource.Both, rentedAgain.UpdatedRowSource);
        Assert.AreNotSame(customRetry, rentedAgain.RetryLogicProvider);
        Assert.AreSame(SqlConfigurableRetryFactory.NoneRetryProvider, rentedAgain.RetryLogicProvider);
    }

    /// <summary>驗證 ConcurrentQueueSemaphore 在高併發取消與釋放交錯下不會死鎖、結構體撕裂或洩漏許可。</summary>
    [TestMethod]
    public async Task Given_ConcurrentQueueSemaphore_When_StressingCancelAndRelease_Then_CompletesWithoutDeadlockOrLeak()
    {
        // Arrange
        var sem = new ConcurrentQueueSemaphore(initialCount: 0);
        const int iterations = 200;

        // Act
        int granted = 0;
        int canceled = 0;
        for (int i = 0; i < iterations; i++)
        {
            using var cts = new CancellationTokenSource();
            Task waitTask = sem.WaitAsync(cts.Token);
            Task t1 = Task.Run(() => cts.Cancel());
            Task t2 = Task.Run(() => sem.Release());
            await Task.WhenAll(t1, t2);
            try
            {
                await waitTask;
                granted++;
            }
            catch (OperationCanceledException)
            {
                canceled++;
                Assert.IsTrue(sem.TryWaitSync(), "Released permit must remain available when waiter was canceled.");
            }
        }

        // Assert
        Assert.AreEqual(iterations, granted + canceled);
        Assert.IsFalse(sem.TryWaitSync());
    }

    /// <summary>驗證 SniSmuxHeader.TryRead 遇到長度小於 16 位元組的畸形標頭時回傳 false，且 Read 拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_MalformedSmuxHeaderWithLengthLessThan16_When_ReadingHeader_Then_RejectsSafely()
    {
        // Arrange
        var header = new SniSmuxHeader();
        byte[] malformed = new byte[16];
        malformed[4] = 8; // rawLength = 8 < HEADER_LENGTH (16)

        // Act
        bool tryResult = header.TryRead(malformed);
        Action readAct = () => header.Read(malformed);

        // Assert
        Assert.IsFalse(tryResult);
        Assert.ThrowsException<InvalidOperationException>(readAct);
    }

    /// <summary>驗證 SniNpHandle 在釋放清空內部串流後呼叫 CheckConnection 回傳非 0 錯誤碼而非拋出 NullReferenceException。</summary>
    [TestMethod]
    public void Given_DisposedSniNpHandle_When_CallingCheckConnection_Then_ReturnsErrorWithoutNullReference()
    {
        // Arrange
        var handle = (SniNpHandle)RuntimeHelpers.GetUninitializedObject(typeof(SniNpHandle));
        FieldInfo? lockField = typeof(SniNpHandle).GetField("_handleLock", BindingFlags.Instance | BindingFlags.NonPublic);
        if (lockField is not null)
        {
            lockField.SetValue(handle, Activator.CreateInstance(lockField.FieldType));
        }
        typeof(SniNpHandle).GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(handle, 0u);
        handle.Dispose();

        // Act
        uint status = handle.CheckConnection();

        // Assert
        Assert.AreNotEqual(0u, status);
    }

    #endregion
}
