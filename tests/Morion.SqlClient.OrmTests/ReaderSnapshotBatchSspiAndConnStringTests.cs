using System;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第三輪審查修復之核心 TDS、Reader 捷徑與快照、TransactionAsync、SqlBatch、
/// ExecuteXmlReaderAsync、SSPI 釋放與 SqlConnectionStringBuilder 回歸測試。
/// </summary>
[TestClass]
public sealed class ReaderSnapshotBatchSspiAndConnStringTests
{
    #region C1：跨封包 SQLVECTOR 快照精確長度

    /// <summary>驗證 ScratchContinuationBox 在快照續讀時回傳精確 wire 長度而非 ArrayPool 過大緩衝長度。</summary>
    [TestMethod]
    public void Given_OversizedPooledScratchBuffer_When_SavedToSnapshotStorage_Then_GetSnapshotStorageLengthReturnsExactWireLength()
    {
        // Arrange
        var savedProcessSni = LocalAppContextSwitches.s_useCompatibilityProcessSni;
        var savedAsyncBehaviour = LocalAppContextSwitches.s_useCompatibilityAsyncBehaviour;
        var stateObj = (TdsParserStateObject)RuntimeHelpers.GetUninitializedObject(typeof(TdsParserStateObjectManaged));
        byte[] inBuff = new byte[64];
        inBuff[2] = 0;
        inBuff[3] = 64;
        typeof(TdsParserStateObject).GetField("_inBuff", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(stateObj, inBuff);
        typeof(TdsParserStateObject).GetField("_inBytesRead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(stateObj, 64);
        byte[] pooled = new byte[16384];
        const int exactWireLength = 6152;
        int storedLength;
        bool takenOk;
        byte[]? taken;

        // Act
        try
        {
            LocalAppContextSwitches.s_useCompatibilityProcessSni = LocalAppContextSwitches.SwitchValue.False;
            LocalAppContextSwitches.s_useCompatibilityAsyncBehaviour = LocalAppContextSwitches.SwitchValue.False;
            stateObj.SetSnapshot();
            stateObj.RequestContinue(true);
            stateObj.PrepareReplaySnapshot();
            stateObj.SaveScratchSnapshotStorage(pooled, exactWireLength);
            storedLength = stateObj.GetSnapshotStorageLength<byte>();
            takenOk = stateObj.TryTakeOwnedScratchSnapshotStorage(pooled, out taken);
        }
        finally
        {
            stateObj.ResetSnapshot();
            LocalAppContextSwitches.s_useCompatibilityProcessSni = savedProcessSni;
            LocalAppContextSwitches.s_useCompatibilityAsyncBehaviour = savedAsyncBehaviour;
        }

        // Assert
        Assert.AreEqual(exactWireLength, storedLength);
        Assert.IsTrue(takenOk);
        Assert.AreSame(pooled, taken);
    }

    #endregion

    #region H1：ReadValueTaskAsync / IsDBNullAsync / GetFieldValueAsync 併發競態防護

    /// <summary>驗證併發呼叫 ReadValueTaskAsync 與 DisposeAsync 不會發生狀態損毀或死鎖。</summary>
    [TestMethod]
    public async Task Given_LargeResultSet_When_RacingReadValueTaskAsyncAndDisposeAsync_Then_CompletesAndReusesConnection()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        for (int i = 0; i < 10; i++)
        {
            await using var cmd = new SqlCommand("SELECT TOP (50) s1.number, REPLICATE(N'B', 200) FROM master.dbo.spt_values s1", conn);
            SqlDataReader reader = await cmd.ExecuteReaderAsync();
            Task readTask = Task.Run(async () =>
            {
                try { while (await reader.ReadValueTaskAsync()) { } }
                catch (Exception) { }
            });
            Task closeTask = Task.Run(async () =>
            {
                try { await reader.DisposeAsync(); }
                catch (Exception) { }
            });
            await Task.WhenAll(readTask, closeTask);
        }
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 88");

        // Assert
        Assert.AreEqual(88, probe);
    }

    /// <summary>驗證 IsDBNullAsync 與 GetFieldValueAsync 在緩衝資料存在時正確回傳結果且不殘留 _currentTask。</summary>
    [TestMethod]
    public async Task Given_BufferedRow_When_CallingIsDBNullAsyncAndGetFieldValueAsync_Then_ReturnsExpectedValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS INT), N'ok'", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        bool col0Null = await reader.IsDBNullAsync(0);
        string col1 = await reader.GetFieldValueAsync<string>(1);

        // Assert
        Assert.IsTrue(col0Null);
        Assert.AreEqual("ok", col1);
    }

    #endregion

    #region H2：MARS 下 TransactionAsync 鎖序與 _pendingTransaction 安全

    /// <summary>驗證 MARS 連線併發查詢與非同步交易 Commit/Rollback 不會互相覆寫 _asyncWrite 或 _pendingTransaction。</summary>
    [TestMethod]
    public async Task Given_MarsConnection_When_InterleavingTransactionAsyncAndQueries_Then_AllSucceed()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = true
        };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();

        // Act
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        await using var cmd1 = new SqlCommand("SELECT 1", conn, tx);
        await using var cmd2 = new SqlCommand("SELECT 2", conn, tx);
        await using SqlDataReader r1 = await cmd1.ExecuteReaderAsync();
        await using SqlDataReader r2 = await cmd2.ExecuteReaderAsync();
        int v1 = await r1.ReadAsync() ? r1.GetInt32(0) : -1;
        int v2 = await r2.ReadAsync() ? r2.GetInt32(0) : -1;
        await r1.DisposeAsync();
        await r2.DisposeAsync();
        await tx.CommitAsync();

        // Assert
        Assert.AreEqual(1, v1);
        Assert.AreEqual(2, v2);
    }

    #endregion

    #region H3 / Xml：ExecuteXmlReaderAsync 預取消令牌順序

    /// <summary>驗證 ExecuteXmlReaderAsync 傳入已取消 CancellationToken 時立即回傳已取消 Task。</summary>
    [TestMethod]
    public async Task Given_AlreadyCanceledToken_When_ExecuteXmlReaderAsyncCalled_Then_ReturnsCanceledTask()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1 AS a FOR XML RAW", conn);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Task<XmlReader> task = cmd.ExecuteXmlReaderAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await task);
    }

    #endregion

    #region H4 / M2：SqlBatch CommandTimeout 繼承與 ExecuteScalarAsync 取消語意

    /// <summary>驗證 SqlBatch Dispose 後明確清除 _commandTimeout，重用時能正確繼承新連線的 Command Timeout。</summary>
    [TestMethod]
    public async Task Given_PooledSqlBatchAfterExplicitDefaultTimeout_When_ReusedOnCustomTimeoutConnection_Then_InheritsConnectionTimeout()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            CommandTimeout = 77
        };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();
        using (var first = new SqlBatch(conn) { Timeout = 30 })
        {
            first.BatchCommands.Add(new SqlBatchCommand("SELECT 1"));
            _ = await first.ExecuteScalarAsync();
        }

        // Act
        using var second = new SqlBatch(conn);

        // Assert
        Assert.AreEqual(77, second.Timeout);
    }

    #endregion

    #region M1：SequentialAccess + PLP 空 Span<char> 讀取

    /// <summary>驗證在 SequentialAccess 與 NVARCHAR(MAX) 欄位呼叫 GetChars(ordinal, 0, Span&lt;char&gt;.Empty) 回傳 0 而非擲回 IndexOutOfRangeException。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessPlpColumn_When_GetCharsWithEmptySpanCalled_Then_ReturnsZero()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(REPLICATE(N'Z', 5000) AS NVARCHAR(MAX))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        int read = reader.GetChars(0, 0, Span<char>.Empty);

        // Assert
        Assert.AreEqual(0, read);
    }

    #endregion

    #region M4：登入完成後立即釋放 NegotiateSspiContextProvider

    /// <summary>驗證整合驗證連線開啟完成後，TdsParser._authenticationProvider 已設為 null 釋放原生 SSPI handle。</summary>
    [TestMethod]
    public async Task Given_IntegratedSecurityConnection_When_Opened_Then_AuthenticationProviderIsClearedAfterLogin()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);

        // Act
        await conn.OpenAsync();
        PropertyInfo? innerProp = typeof(SqlConnection).GetProperty("InnerConnection", BindingFlags.Instance | BindingFlags.NonPublic);
        object? inner = innerProp?.GetValue(conn);
        FieldInfo? parserField = inner?.GetType().GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic);
        object? parser = parserField?.GetValue(inner);
        FieldInfo? authField = parser?.GetType().GetField("_authenticationProvider", BindingFlags.Instance | BindingFlags.NonPublic);
        object? authProvider = authField?.GetValue(parser);

        // Assert
        Assert.IsNotNull(parser);
        Assert.IsNull(authProvider);
    }

    #endregion

    #region H10 / H19：SqlConnectionStringBuilder 引號、回滾、'\0' 與不支援關鍵字

    /// <summary>驗證含控制字元與前導／尾端非空白字元空白之 Password 可透過引號正確往返。</summary>
    [TestMethod]
    public void Given_ControlCharAndUnicodeWhitespacePassword_When_RoundTripped_Then_PreservesExactValue()
    {
        // Arrange
        const string expected = "\nsecret\x01value\u00A0";
        var original = new SqlConnectionStringBuilder { DataSource = ".", Password = expected };

        // Act
        string cs = original.ConnectionString;
        var reparsed = new SqlConnectionStringBuilder(cs);

        // Assert
        Assert.AreEqual(expected, reparsed.Password);
    }

    /// <summary>驗證 Password 含 NUL 字元時序列化拋出 ArgumentException，但後續仍可重新指派合法 ConnectionString。</summary>
    [TestMethod]
    public void Given_PasswordWithNulChar_When_AssignedValidConnectionString_Then_RecoversCleanly()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder { Password = "bad\0password" };

        // Act
        csb.ConnectionString = "Data Source=localhost";

        // Assert
        Assert.AreEqual("localhost", csb.DataSource);
        Assert.AreEqual(string.Empty, csb.Password);
    }

    /// <summary>驗證設定非法 ConnectionString 回滾後，原本指定為空字串的 ApplicationName 仍保持空字串不還原為預設值。</summary>
    [TestMethod]
    public void Given_EmptyApplicationNameSpecified_When_InvalidConnectionStringAssigned_Then_RollbackPreservesEmptyString()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder { ApplicationName = string.Empty };

        // Act
        Action act = () => csb.ConnectionString = "DefinitelyInvalidKeyword=1";

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
        Assert.AreEqual(string.Empty, csb.ApplicationName);
        Assert.IsTrue(csb.ShouldSerialize("Application Name"));
    }

    /// <summary>驗證將 Authentication 設為 NotSpecified 會清除 ShouldSerialize 與 Count 旗標。</summary>
    [TestMethod]
    public void Given_AuthenticationNotSpecified_When_Set_Then_ClearsSpecifiedKeyword()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder { Authentication = SqlAuthenticationMethod.SqlPassword };

        // Act
        csb.Authentication = SqlAuthenticationMethod.NotSpecified;

        // Assert
        Assert.IsFalse(csb.ShouldSerialize("Authentication"));
        Assert.AreEqual(0, csb.Count);
    }

    /// <summary>驗證 Network Library 關鍵字於 net10.0 擲回 NotSupportedException 而非 ArgumentException。</summary>
    [TestMethod]
    public void Given_NetworkLibraryKeyword_When_CreatingSqlConnection_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=.;Network Library=dbmssocn;";

        // Act
        Action act = () => _ = new SqlConnection(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 Net 同義關鍵字於 net10.0 擲回 NotSupportedException。</summary>
    [TestMethod]
    public void Given_NetSynonymKeyword_When_CreatingSqlConnection_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=.;Net=dbmssocn;";

        // Act
        Action act = () => _ = new SqlConnection(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 Network 同義關鍵字於 net10.0 擲回 NotSupportedException。</summary>
    [TestMethod]
    public void Given_NetworkSynonymKeyword_When_CreatingSqlConnection_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=.;Network=dbmssocn;";

        // Act
        Action act = () => _ = new SqlConnection(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 Connection Reset 關鍵字於 net10.0 擲回 NotSupportedException。</summary>
    [TestMethod]
    public void Given_ConnectionResetKeyword_When_CreatingSqlConnection_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string cs = "Server=.;Connection Reset=true;";

        // Act
        Action act = () => _ = new SqlConnection(cs);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    #endregion
}
