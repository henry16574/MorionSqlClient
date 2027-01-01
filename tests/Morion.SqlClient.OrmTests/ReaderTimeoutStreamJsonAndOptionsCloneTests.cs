using System;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第四輪審查修復之核心 Reader、TDS 逾時競態、串流文字緩衝、參數快取、
/// SQL Server 2025 JSON 編碼、非同步交易取消、寫入錯誤保留、參數集合複製與連線選項複製回歸測試。
/// </summary>
[TestClass]
public sealed class ReaderTimeoutStreamJsonAndOptionsCloneTests
{
    private static readonly FieldInfo s_timeoutMillisecondsField =
        typeof(TdsParserStateObject).GetField("_timeoutMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_timeoutTimeField =
        typeof(TdsParserStateObject).GetField("_timeoutTime", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_timeoutStateField =
        typeof(TdsParserStateObject).GetField("_timeoutState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_onTimeoutAsyncMethod =
        typeof(TdsParserStateObject).GetMethod("OnTimeoutAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_asyncWriteCountField =
        typeof(TdsParserStateObject).GetField("_asyncWriteCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_delayedWriteExField =
        typeof(TdsParserStateObject).GetField("_delayedWriteAsyncCallbackException", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_writeCompletionField =
        typeof(TdsParserStateObject).GetField("_writeCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cachedParamListField =
        typeof(SqlCommand).GetField("_cachedParamList", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cachedParamListVectorShapesField =
        typeof(SqlCommand).GetField("_cachedParamListVectorShapes", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cacheParamListMethod =
        typeof(SqlCommand).GetMethod("CacheParamList", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_isAttentionCancellationOnlyMethod =
        typeof(TdsParser).GetMethod("IsAttentionCancellationOnly", BindingFlags.Static | BindingFlags.NonPublic)!;

    #region 缺陷 #1：非循序模式 SqlDataReader.GetBytes 具象化與 NULL 檢查

    /// <summary>驗證預設 CommandBehavior 下對未讀取的 VARBINARY 欄位呼叫 GetBytes 應先具象化欄位並正確複製位元組。</summary>
    [TestMethod]
    public async Task Given_UnreadVarBinaryColumnWithDefaultBehavior_When_GetBytesCalledWithBuffer_Then_MaterializesAndCopiesBytes()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(0x010203040506 AS VARBINARY(10))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        byte[] buffer = new byte[6];

        // Act
        long bytesRead = reader.GetBytes(0, 0, buffer, 0, buffer.Length);

        // Assert
        Assert.AreEqual(6L, bytesRead);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6 }, buffer);
    }

    /// <summary>驗證預設 CommandBehavior 下對未讀取的 VARBINARY(MAX) 欄位以 null 緩衝探測長度應回傳精確位元組數。</summary>
    [TestMethod]
    public async Task Given_UnreadVarBinaryMaxColumnWithDefaultBehavior_When_GetBytesCalledWithNullBuffer_Then_ReturnsExactByteLength()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(0xDEADBEEFCAFEBABE AS VARBINARY(MAX))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        long totalLength = reader.GetBytes(0, 0, null, 0, 0);

        // Assert
        Assert.AreEqual(8L, totalLength);
    }

    /// <summary>驗證預設 CommandBehavior 下對未讀取的 BINARY 欄位以指定偏移量呼叫 GetBytes 應正確切片複製。</summary>
    [TestMethod]
    public async Task Given_UnreadBinaryColumnWithDefaultBehavior_When_GetBytesCalledWithOffset_Then_CopiesRequestedSlice()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(0x102030405060 AS BINARY(6))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        byte[] buffer = new byte[5];

        // Act
        long bytesRead = reader.GetBytes(0, 2, buffer, 1, 3);

        // Assert
        Assert.AreEqual(3L, bytesRead);
        CollectionAssert.AreEqual(new byte[] { 0, 0x30, 0x40, 0x50, 0 }, buffer);
    }

    /// <summary>驗證預設 CommandBehavior 下對 NULL VARBINARY 欄位呼叫 GetBytes（含長度探測）應拋出 SqlNullValueException。</summary>
    [TestMethod]
    public async Task Given_NullVarBinaryColumnWithDefaultBehavior_When_GetBytesCalled_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VARBINARY(10))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => _ = reader.GetBytes(0, 0, null, 0, 0);

        // Assert
        Assert.ThrowsException<SqlNullValueException>(act);
    }

    /// <summary>驗證預設 CommandBehavior 下對 SQL 2025 NULL VECTOR(3) 欄位呼叫 GetBytes 應拋出 SqlNullValueException 而非回傳 0。</summary>
    [TestMethod]
    public async Task Given_NullVectorColumnWithDefaultBehavior_When_GetBytesCalled_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => _ = reader.GetBytes(0, 0, null, 0, 0);

        // Assert
        Assert.ThrowsException<SqlNullValueException>(act);
    }

    #endregion

    #region 缺陷 #2：黏滯計時器 TdsParserStateObject 逾時狀態競態防護

    /// <summary>驗證 GetTimeoutRemaining 會原子化將 _timeoutMilliseconds 歸零並具體化 _timeoutTime。</summary>
    [TestMethod]
    public void Given_PendingTimeoutMilliseconds_When_GetTimeoutRemainingCalled_Then_MaterializesTimeoutTimeAndZeroesMilliseconds()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        stateObj.SetTimeoutSeconds(30);

        // Act
        int remaining = stateObj.GetTimeoutRemaining();
        long remainingMsField = (long)s_timeoutMillisecondsField.GetValue(stateObj)!;
        long timeoutTimeField = (long)s_timeoutTimeField.GetValue(stateObj)!;

        // Assert
        Assert.AreEqual(30000, remaining);
        Assert.AreEqual(0L, remainingMsField);
        Assert.IsTrue(timeoutTimeField > 0 && timeoutTimeField < long.MaxValue);
    }

    /// <summary>驗證 _timeoutState 為 Running 且 _timeoutTime 尚未具體化時，OnTimeoutAsync 不得修改 _timeoutMilliseconds 或誤觸逾時。</summary>
    [TestMethod]
    public void Given_RunningStateWithUnmaterializedTimeout_When_OnTimeoutAsyncInvoked_Then_DoesNotMutateTimeoutMillisecondsOrExpire()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        stateObj.SetTimeoutSeconds(30);
        s_timeoutStateField.SetValue(stateObj, 1);

        // Act
        try
        {
            s_onTimeoutAsyncMethod.Invoke(stateObj, new object?[] { null });
        }
        finally
        {
            stateObj.DisposeCounters();
        }
        long remainingMsField = (long)s_timeoutMillisecondsField.GetValue(stateObj)!;
        long timeoutTimeField = (long)s_timeoutTimeField.GetValue(stateObj)!;

        // Assert
        Assert.AreEqual(30000L, remainingMsField);
        Assert.AreEqual(0L, timeoutTimeField);
        Assert.IsFalse(stateObj.IsTimeoutStateExpired);
    }

    /// <summary>驗證已具體化 30 秒截止時間的查詢若提前觸發前次黏滯計時器 OnTimeoutAsync，應重新排程而不誤判逾時。</summary>
    [TestMethod]
    public void Given_RunningStateWithMaterialized30sTimeout_When_OnTimeoutAsyncInvokedEarly_Then_RearmsWithoutExpiring()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        stateObj.SetTimeoutSeconds(30);
        _ = stateObj.GetTimeoutRemaining();
        long expectedDeadline = (long)s_timeoutTimeField.GetValue(stateObj)!;
        s_timeoutStateField.SetValue(stateObj, 1);
        (bool Armed, long DueTicks) stickyState;

        // Act
        try
        {
            s_onTimeoutAsyncMethod.Invoke(stateObj, new object?[] { null });
            stickyState = stateObj.GetStickyTimerStateForTest();
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(stateObj.IsTimeoutStateExpired);
        Assert.IsTrue(stickyState.Armed);
        Assert.AreEqual(expectedDeadline, stickyState.DueTicks);
    }

    #endregion

    #region 缺陷 #3：SqlSequentialTextReader 池化緩衝大小上限、讀取上限與歸還

    /// <summary>驗證 SequentialAccess 下透過 GetTextReader 大量讀取後接續 Peek 與小塊 Read 不會因池化陣列過大而發生 BlockCopy 溢位。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessNVarCharMax_When_LargeReadFollowedByPeekAndSmallReads_Then_ReadsAllCharsWithoutOverflow()
    {
        // Arrange
        string expected = new string('A', 120) + new string('B', 120) + "END";
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(REPLICATE(N'A', 120) + REPLICATE(N'B', 120) + N'END' AS NVARCHAR(MAX))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var sb = new StringBuilder(expected.Length);
        int peekedChar;

        // Act
        using (TextReader tr = reader.GetTextReader(0))
        {
            char[] firstChunk = new char[100];
            int n1 = tr.Read(firstChunk, 0, firstChunk.Length);
            sb.Append(firstChunk, 0, n1);

            peekedChar = tr.Peek();
            int singleChar = tr.Read();
            if (singleChar >= 0)
            {
                sb.Append((char)singleChar);
            }

            char[] smallChunk = new char[10];
            int n;
            while ((n = tr.Read(smallChunk, 0, smallChunk.Length)) > 0)
            {
                sb.Append(smallChunk, 0, n);
            }
        }

        // Assert
        Assert.AreEqual(expected[100], (char)peekedChar);
        Assert.AreEqual(expected, sb.ToString());
    }

    /// <summary>驗證 SequentialAccess 下透過 GetTextReader 進行非同步大塊 ReadAsync 後接續小塊 ReadAsync 至 EOF 可正確讀畢並清理緩衝。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessNVarCharMax_When_LargeReadAsyncFollowedBySmallReadAsyncUntilEof_Then_ReadsExactContent()
    {
        // Arrange
        string expected = new string('X', 130) + new string('Y', 115) + "TAIL";
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(REPLICATE(N'X', 130) + REPLICATE(N'Y', 115) + N'TAIL' AS NVARCHAR(MAX))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var sb = new StringBuilder(expected.Length);

        // Act
        using (TextReader tr = reader.GetTextReader(0))
        {
            char[] firstChunk = new char[100];
            int n1 = await tr.ReadAsync(firstChunk, 0, firstChunk.Length);
            sb.Append(firstChunk, 0, n1);

            char[] smallChunk = new char[7];
            int n;
            while ((n = await tr.ReadAsync(smallChunk, 0, smallChunk.Length)) > 0)
            {
                sb.Append(smallChunk, 0, n);
            }
        }

        // Assert
        Assert.AreEqual(expected, sb.ToString());
    }

    /// <summary>驗證 SQL 2025 UTF-8 JSON 欄位在大量讀取殘留大量 ASCII 位元組後接續單字元 Read 不會溢位並完整解碼多字節字元。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessSql2025Json_When_LargeReadFollowedBySingleCharReads_Then_ReadsExactUtf8ContentWithoutOverflow()
    {
        // Arrange
        string expected = "{\"a\":\"" + new string('x', 150) + "\",\"b\":\"你好世界\"}";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"a\":\"' + REPLICATE(N'x', 150) + N'\",\"b\":\"你好世界\"}' AS JSON)", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var sb = new StringBuilder(expected.Length);

        // Act
        using (TextReader tr = reader.GetTextReader(0))
        {
            char[] firstChunk = new char[100];
            int n1 = tr.Read(firstChunk, 0, firstChunk.Length);
            sb.Append(firstChunk, 0, n1);

            int singleChar = tr.Read();
            if (singleChar >= 0)
            {
                sb.Append((char)singleChar);
            }

            sb.Append(tr.ReadToEnd());
        }

        // Assert
        Assert.AreEqual(expected, sb.ToString());
    }

    #endregion

    #region 缺陷 #4：BuildParamList / CacheParamList 快取穩定性與 Vector 形狀清除

    /// <summary>驗證重用含 Vector 參數之 SqlCommand 依序執行 Vector -> DBNull -> Vector 時，不殘留陳舊參數宣告或 Vector 形狀且第三次執行成功。</summary>
    [TestMethod]
    public async Task Given_ReusedCommandWithVectorParameterAfterDbNull_When_ExecutedAgainWithVector_Then_ReturnsExpectedVector()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @v", conn);
        SqlParameter p = cmd.Parameters.Add("@v", SqlDbTypeExtensions.Vector);
        p.Value = new SqlVector<float>(new float[] { 1f, 2f, 3f });
        _ = await cmd.ExecuteScalarAsync();
        p.Value = DBNull.Value;
        _ = await cmd.ExecuteScalarAsync();
        p.Value = new SqlVector<float>(new float[] { 4f, 5f, 6f });

        // Act
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        bool hasRow = await reader.ReadAsync();
        SqlVector<float> result = reader.GetSqlVector<float>(0);

        // Assert
        Assert.IsTrue(hasRow);
        Assert.IsFalse(result.IsNull);
        CollectionAssert.AreEqual(new float[] { 4f, 5f, 6f }, result.Memory.ToArray());
    }

    /// <summary>驗證 CacheParamList 在 allowCache 為 false（例如 ANSI 參數擴張大小）時會清除 _cachedParamList 與 _cachedParamListVectorShapes。</summary>
    [TestMethod]
    public void Given_CommandWithCachedVectorParamList_When_CacheParamListCalledWithAllowCacheFalse_Then_InvalidatesCacheAndVectorShapes()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT @v");
        SqlParameter p = cmd.Parameters.Add("@v", SqlDbTypeExtensions.Vector);
        p.Value = new SqlVector<float>(new float[] { 1f, 2f, 3f });
        s_cacheParamListMethod.Invoke(cmd, new object?[] { cmd.Parameters, false, "@v vector(3)", true });
        object? cachedBefore = s_cachedParamListField.GetValue(cmd);
        object? shapesBefore = s_cachedParamListVectorShapesField.GetValue(cmd);

        // Act
        s_cacheParamListMethod.Invoke(cmd, new object?[] { cmd.Parameters, false, "@v varchar(30)", false });

        // Assert
        Assert.IsNotNull(cachedBefore);
        Assert.IsNotNull(shapesBefore);
        Assert.IsNull(s_cachedParamListField.GetValue(cmd));
        Assert.IsNull(s_cachedParamListVectorShapesField.GetValue(cmd));
    }

    /// <summary>驗證命令由 Vector 參數改為非 Vector 參數重新快取時，應清除殘留的 _cachedParamListVectorShapes。</summary>
    [TestMethod]
    public void Given_CommandWithCachedVectorParamList_When_CachedWithNonVectorParameter_Then_ClearsVectorShapesArray()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT @p");
        SqlParameter p = cmd.Parameters.Add("@p", SqlDbTypeExtensions.Vector);
        p.Value = new SqlVector<float>(new float[] { 1f, 2f, 3f });
        s_cacheParamListMethod.Invoke(cmd, new object?[] { cmd.Parameters, false, "@p vector(3)", true });
        object? shapesBefore = s_cachedParamListVectorShapesField.GetValue(cmd);
        p.SqlDbType = SqlDbType.Int;
        p.Value = 7;

        // Act
        s_cacheParamListMethod.Invoke(cmd, new object?[] { cmd.Parameters, false, "@p int", true });

        // Assert
        Assert.IsNotNull(shapesBefore);
        Assert.AreEqual("@p int", s_cachedParamListField.GetValue(cmd));
        Assert.IsNull(s_cachedParamListVectorShapesField.GetValue(cmd));
    }

    /// <summary>驗證重用 VarChar(10) 參數執行不穩定長字串時，應作廢先前參數宣告快取以避免保留不安全快取項目。</summary>
    [TestMethod]
    public async Task Given_ReusedCommandWithVarChar10Parameter_When_ExecutedWithUnstableLongString_Then_InvalidatesParamListCache()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @p", conn);
        SqlParameter p = cmd.Parameters.Add("@p", SqlDbType.VarChar, 10);
        p.Value = "ab";
        _ = await cmd.ExecuteScalarAsync();
        object? cachedBefore = s_cachedParamListField.GetValue(cmd);
        p.Value = "0123456789";

        // Act
        object? result = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual("@p varchar(10)", cachedBefore);
        Assert.AreEqual("0123456789", result);
        Assert.IsNull(s_cachedParamListField.GetValue(cmd));
    }

    #endregion

    #region 缺陷 #5：SQL Server 2025 SQLJSON UTF-8 編碼與 TextReader/GetChars

    /// <summary>驗證 SequentialAccess 下對 SQL 2025 JSON 欄位呼叫 GetFieldValue&lt;TextReader&gt; 應使用 UTF-8 正確解碼非 ASCII 字元而非擲回 NullReferenceException。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessSql2025JsonColumn_When_GetFieldValueTextReaderCalled_Then_ReturnsExactUtf8Json()
    {
        // Arrange
        const string expected = "{\"msg\":\"你好世界\"}";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"msg\":\"你好世界\"}' AS JSON)", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        string actual;
        using (TextReader tr = reader.GetFieldValue<TextReader>(0))
        {
            actual = tr.ReadToEnd();
        }

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 SequentialAccess 下對 SQL 2025 JSON 欄位呼叫 GetFieldValueAsync&lt;TextReader&gt; 應正確回傳 UTF-8 內容。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessSql2025JsonColumn_When_GetFieldValueAsyncTextReaderCalled_Then_ReturnsExactUtf8Json()
    {
        // Arrange
        const string expected = "{\"msg\":\"你好世界\"}";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"msg\":\"你好世界\"}' AS JSON)", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        string actual;
        using (TextReader tr = await reader.GetFieldValueAsync<TextReader>(0))
        {
            actual = await tr.ReadToEndAsync();
        }

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>驗證 SequentialAccess 下對 SQL 2025 JSON 欄位呼叫 GetChars 應以 UTF-8 解碼非 ASCII 內容且不產生亂碼。</summary>
    [TestMethod]
    public async Task Given_SequentialAccessSql2025JsonColumn_When_GetCharsCalledOnNonAsciiJson_Then_DecodesUtf8WithoutMojibake()
    {
        // Arrange
        const string expected = "{\"msg\":\"你好世界\"}";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"msg\":\"你好世界\"}' AS JSON)", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var sb = new StringBuilder();
        char[] buffer = new char[64];

        // Act
        long offset = 0;
        long read;
        while ((read = reader.GetChars(0, offset, buffer, 0, buffer.Length)) > 0)
        {
            sb.Append(buffer, 0, (int)read);
            offset += read;
        }

        // Assert
        Assert.AreEqual(expected, sb.ToString());
    }

    #endregion

    #region 缺陷 #6：TdsParser.TransactionAsync 注意力取消辨識與無孤立交易

    /// <summary>驗證僅含 Attention 取消錯誤之 SqlException 經 IsAttentionCancellationOnly 判定應回傳 true。</summary>
    [TestMethod]
    public void Given_PureAttentionCancelSqlException_When_IsAttentionCancellationOnlyCalled_Then_ReturnsTrue()
    {
        // Arrange
        var errors = new SqlErrorCollection();
        errors.Add(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, "srv", SQLMessage.OperationCancelled(), "", 0));
        SqlException ex = SqlException.CreateException(errors, "16.0");

        // Act
        bool isAttentionOnly = (bool)s_isAttentionCancellationOnlyMethod.Invoke(null, new object[] { ex })!;

        // Assert
        Assert.IsTrue(isAttentionOnly);
    }

    /// <summary>驗證同時包含真實伺服器錯誤與取消錯誤之 SqlException 經 IsAttentionCancellationOnly 判定應回傳 false。</summary>
    [TestMethod]
    public void Given_SqlExceptionWithRealServerError_When_IsAttentionCancellationOnlyCalled_Then_ReturnsFalse()
    {
        // Arrange
        var errors = new SqlErrorCollection();
        errors.Add(new SqlError(50000, 1, 16, "srv", "Real server failure", "", 1));
        errors.Add(new SqlError(0, 0, TdsEnums.MIN_ERROR_CLASS, "srv", SQLMessage.OperationCancelled(), "", 0));
        SqlException ex = SqlException.CreateException(errors, "16.0");

        // Act
        bool isAttentionOnly = (bool)s_isAttentionCancellationOnlyMethod.Invoke(null, new object[] { ex })!;

        // Assert
        Assert.IsFalse(isAttentionOnly);
    }

    /// <summary>驗證逾時錯誤 SqlException 經 IsAttentionCancellationOnly 判定應回傳 false 以免誤轉為 OperationCanceledException。</summary>
    [TestMethod]
    public void Given_TimeoutSqlException_When_IsAttentionCancellationOnlyCalled_Then_ReturnsFalse()
    {
        // Arrange
        var errors = new SqlErrorCollection();
        errors.Add(new SqlError(TdsEnums.TIMEOUT_EXPIRED, 0, TdsEnums.MIN_ERROR_CLASS, "srv", "Timeout expired", "", 0, TdsEnums.SNI_WAIT_TIMEOUT));
        SqlException ex = SqlException.CreateException(errors, "16.0");

        // Act
        bool isAttentionOnly = (bool)s_isAttentionCancellationOnlyMethod.Invoke(null, new object[] { ex })!;

        // Assert
        Assert.IsFalse(isAttentionOnly);
    }

    /// <summary>驗證傳入已取消令牌呼叫 BeginTransactionAsync 時應拋出 OperationCanceledException。</summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_BeginTransactionAsyncCalled_Then_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Func<Task> act = async () => _ = await conn.BeginTransactionAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(act);
    }

    /// <summary>驗證 BeginTransactionAsync 被取消後連線不得殘留孤立交易，後續仍可正常開啟並提交新交易。</summary>
    [TestMethod]
    public async Task Given_CanceledBeginTransactionAsync_When_SubsequentTransactionBegins_Then_NoOrphanedTransactionExists()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            _ = await conn.BeginTransactionAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        // Act
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        await using var cmd = new SqlCommand("SELECT 42", conn, tx);
        object? scalar = await cmd.ExecuteScalarAsync();
        await tx.CommitAsync();

        // Assert
        Assert.AreEqual(42, scalar);
    }

    #endregion

    #region 缺陷 #7：TdsAsyncWriteCompletion 與 TdsParserStateObject 傳輸錯誤保留

    /// <summary>驗證已武裝的 TdsAsyncWriteCompletion 記錄例外後呼叫 TryDisarmOrGetFault 應回傳 false 並保留原始例外實例。</summary>
    [TestMethod]
    public void Given_ArmedWriteCompletion_When_TryCompleteExceptionThenTryDisarmOrGetFault_Then_ReturnsOriginalFault()
    {
        // Arrange
        var completion = new TdsAsyncWriteCompletion();
        _ = completion.Arm(runContinuationsAsynchronously: false);
        var transportEx = new InvalidDataException("transport failure");

        // Act
        bool completed = completion.TryCompleteException(transportEx);
        bool disarmedCleanly = completion.TryDisarmOrGetFault(out Exception? fault);

        // Assert
        Assert.IsTrue(completed);
        Assert.IsFalse(disarmedCleanly);
        Assert.AreSame(transportEx, fault);
    }

    /// <summary>驗證已因例外完成之 TdsAsyncWriteCompletion 再次收到同實例例外時回傳 true，收到不同例外（如 ClosedConnectionError）則回傳 false 且不覆蓋原例外。</summary>
    [TestMethod]
    public void Given_AlreadyFaultedWriteCompletion_When_TryCompleteExceptionCalledAgain_Then_RecognizesSameAndRejectsDifferent()
    {
        // Arrange
        var completion = new TdsAsyncWriteCompletion();
        _ = completion.Arm(runContinuationsAsynchronously: false);
        var realEx = new InvalidDataException("real sql transport error");
        var closedEx = new InvalidOperationException("connection closed");
        bool firstResult = completion.TryCompleteException(realEx);

        // Act
        bool sameInstanceResult = completion.TryCompleteException(realEx);
        bool differentInstanceResult = completion.TryCompleteException(closedEx);
        bool disarmedCleanly = completion.TryDisarmOrGetFault(out Exception? fault);

        // Assert
        Assert.IsTrue(firstResult);
        Assert.IsTrue(sameInstanceResult);
        Assert.IsFalse(differentInstanceResult);
        Assert.IsFalse(disarmedCleanly);
        Assert.AreSame(realEx, fault);
    }

    /// <summary>驗證 Parser 為 Broken 且存在 _delayedWriteAsyncCallbackException 時，WaitForAccumulatedWritesValueTask 應優先拋出原始例外而非 ClosedConnectionError。</summary>
    [TestMethod]
    public async Task Given_BrokenParserWithDelayedWriteException_When_WaitForAccumulatedWritesValueTaskCalled_Then_SurfacesDelayedException()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true) { State = TdsParserState.Broken };
        TdsParserStateObject stateObj = parser._physicalStateObj;
        var errors = new SqlErrorCollection();
        errors.Add(new SqlError(10054, 0, 20, "srv", "Transport reset", "", 0));
        SqlException transportSqlEx = SqlException.CreateException(errors, "16.0");
        s_delayedWriteExField.SetValue(stateObj, transportSqlEx);

        // Act
        ValueTask<bool> vt = stateObj.WaitForAccumulatedWritesValueTask();
        Func<Task> act = async () => _ = await vt;

        // Assert
        SqlException caught = await Assert.ThrowsExceptionAsync<SqlException>(act);
        Assert.AreSame(transportSqlEx, caught);
    }

    /// <summary>驗證 TryFailPendingWriteCompletions 於 OnConnectionClosed 之前執行時，會鎖定原始傳輸例外且不讓後續 ClosedConnectionError 覆寫。</summary>
    [TestMethod]
    public async Task Given_ArmedWriteCompletionWithPendingWrite_When_TryFailPendingWriteCompletionsCalled_Then_PreservesOriginalExceptionOverClosedError()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true) { State = TdsParserState.OpenLoggedIn };
        TdsParserStateObject stateObj = parser._physicalStateObj;
        var writeCompletion = (TdsAsyncWriteCompletion)s_writeCompletionField.GetValue(stateObj)!;
        s_asyncWriteCountField.SetValue(stateObj, 1);
        ValueTask<bool> vt = stateObj.WaitForAccumulatedWritesValueTask();
        var realEx = new InvalidDataException("socket reset during write");

        // Act
        stateObj.TryFailPendingWriteCompletions(realEx);
        bool lateClosedWon = writeCompletion.TryCompleteException(new InvalidOperationException("closed"));
        s_asyncWriteCountField.SetValue(stateObj, 0);
        Func<Task> act = async () => _ = await vt;

        // Assert
        InvalidDataException caught = await Assert.ThrowsExceptionAsync<InvalidDataException>(act);
        Assert.IsFalse(lateClosedWon);
        Assert.AreSame(realEx, caught);
    }

    /// <summary>驗證 Parser 已為 Broken 但仍有進行中非同步寫入（_asyncWriteCount &gt; 0）時，WaitForWriteWindowValueTask 不得提早解除武裝而應保留後續回呼發佈的真實錯誤。</summary>
    [TestMethod]
    public async Task Given_BrokenParserWithInFlightAsyncWrites_When_WaitForWriteWindowValueTaskAwaitsCallbackFault_Then_SurfacesRealFault()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true) { State = TdsParserState.Broken };
        TdsParserStateObject stateObj = parser._physicalStateObj;
        s_asyncWriteCountField.SetValue(stateObj, 4);
        var realEx = new InvalidDataException("async write callback fault");

        // Act
        ValueTask<bool> vt = stateObj.WaitForWriteWindowValueTask(maxInFlight: 4, resumeAt: 2);
        stateObj.TryFailPendingWriteCompletions(realEx);
        s_asyncWriteCountField.SetValue(stateObj, 0);
        Func<Task> act = async () => _ = await vt;

        // Assert
        InvalidDataException caught = await Assert.ThrowsExceptionAsync<InvalidDataException>(act);
        Assert.AreSame(realEx, caught);
    }

    #endregion

    #region 缺陷 #8：CloseActiveSequentialStreamAndTextReader 清除 _currentTextReader

    /// <summary>驗證 SequentialAccess 兩筆資料列於第一列使用 GetTextReader 後推進至第二列呼叫 GetChars 不會誤拋 NonSequentialColumnAccess。</summary>
    [TestMethod]
    public async Task Given_TwoRowSequentialAccessQuery_When_GetTextReaderUsedOnRow1ThenGetCharsOnRow2_Then_SucceedsWithoutError()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT v FROM (VALUES (1, CAST(N'row1-text' AS NVARCHAR(MAX))), (2, CAST(N'row2-text' AS NVARCHAR(MAX)))) t(id, v) ORDER BY id",
            conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        using (TextReader tr = reader.GetTextReader(0))
        {
            _ = tr.ReadToEnd();
        }
        Assert.IsTrue(await reader.ReadAsync());
        char[] buffer = new char[16];

        // Act
        long charsRead = reader.GetChars(0, 0, buffer, 0, buffer.Length);

        // Assert
        Assert.AreEqual(9L, charsRead);
        Assert.AreEqual("row2-text", new string(buffer, 0, (int)charsRead));
    }

    #endregion

    #region 缺陷 #9：SqlParameterCollection.CopyTo 零筆與單筆參數驗證契約

    /// <summary>驗證空 SqlParameterCollection 呼叫 CopyTo(null, 0) 應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_EmptyParameterCollection_When_CopyToNullArray_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        Action act = () => cmd.Parameters.CopyTo((Array)null!, 0);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證空 SqlParameterCollection 呼叫 CopyTo 傳入多維陣列應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_EmptyParameterCollection_When_CopyToMultiDimensionalArray_Then_ThrowsArgumentException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var target = new SqlParameter[1, 1];

        // Act
        Action act = () => cmd.Parameters.CopyTo(target, 0);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證空 SqlParameterCollection 呼叫 CopyTo 傳入負索引應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_EmptyParameterCollection_When_CopyToNegativeIndex_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var target = new SqlParameter[1];

        // Act
        Action act = () => cmd.Parameters.CopyTo((Array)target, -1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證空 SqlParameterCollection 呼叫 CopyTo 傳入超出陣列長度索引應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_EmptyParameterCollection_When_CopyToIndexPastArrayLength_Then_ThrowsArgumentException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var target = new SqlParameter[1];

        // Act
        Action act = () => cmd.Parameters.CopyTo((Array)target, 2);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證單筆 SqlParameterCollection 呼叫 CopyTo 傳入負索引應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_SingleItemParameterCollection_When_CopyToNegativeIndex_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        cmd.Parameters.AddWithValue("@a", 1);
        var target = new SqlParameter[1];

        // Act
        Action act = () => cmd.Parameters.CopyTo((Array)target, -1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證單筆 SqlParameterCollection 呼叫 CopyTo 目標陣列剩餘空間不足時應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_SingleItemParameterCollection_When_CopyToInsufficientLengthArray_Then_ThrowsArgumentException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        cmd.Parameters.AddWithValue("@a", 1);
        var target = Array.Empty<SqlParameter>();

        // Act
        Action act = () => cmd.Parameters.CopyTo((Array)target, 0);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證單筆 SqlParameterCollection 呼叫 CopyTo 目標陣列元素型別不相容時應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_SingleItemParameterCollection_When_CopyToIncompatibleElementTypeArray_Then_ThrowsArgumentException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        cmd.Parameters.AddWithValue("@a", 1);
        var target = new int[1];

        // Act
        Action act = () => cmd.Parameters.CopyTo(target, 0);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證單筆 SqlParameterCollection 呼叫 CopyTo 傳入非零下界一維陣列時應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_SingleItemParameterCollection_When_CopyToNonZeroLowerBoundArray_Then_ThrowsArgumentException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        cmd.Parameters.AddWithValue("@a", 1);
        Array target = Array.CreateInstance(typeof(SqlParameter), new[] { 1 }, new[] { 1 });

        // Act
        Action act = () => cmd.Parameters.CopyTo(target, 0);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證單筆 SqlParameterCollection 呼叫 CopyTo 至合法 SqlParameter[] 與 object[] 目標陣列指定索引時可正確複製。</summary>
    [TestMethod]
    public void Given_SingleItemParameterCollection_When_CopyToValidArrays_Then_CopiesParameterAtSpecifiedIndex()
    {
        // Arrange
        using var cmd = new SqlCommand();
        SqlParameter p = cmd.Parameters.AddWithValue("@a", 1);
        var typedTarget = new SqlParameter[2];
        var objectTarget = new object[2];

        // Act
        cmd.Parameters.CopyTo(typedTarget, 1);
        cmd.Parameters.CopyTo((Array)objectTarget, 1);

        // Assert
        Assert.IsNull(typedTarget[0]);
        Assert.AreSame(p, typedTarget[1]);
        Assert.IsNull(objectTarget[0]);
        Assert.AreSame(p, objectTarget[1]);
    }

    #endregion

    #region 缺陷 #10：SqlConnectionOptions User Instance 複製建構函式

    /// <summary>驗證 SqlConnectionOptions 複製建構函式應完整保留 TrustServerCertificate、ServerCertificate、IPAddressPreference 與 TypeSystemAssemblyVersion（SQL Server 2012）。</summary>
    [TestMethod]
    public void Given_ConnectionOptionsWithTlsIpPrefAndTypeSystem2012_When_ClonedForUserInstance_Then_PreservesAllOptions()
    {
        // Arrange
        var original = new SqlConnectionOptions(
            @"Server=.;User Instance=True;Trust Server Certificate=True;Server Certificate=C:\certs\sql.cer;IP Address Preference=IPv6First;Type System Version=SQL Server 2012;");

        // Act
        var cloned = new SqlConnectionOptions(
            original,
            dataSource: @"np:\\.\pipe\LOCALDB#TEST\tsql\query",
            userInstance: false,
            setEnlistValue: null);

        // Assert
        Assert.IsTrue(cloned.TrustServerCertificate);
        Assert.AreEqual(@"C:\certs\sql.cer", cloned.ServerCertificate);
        Assert.AreEqual(SqlConnectionIPAddressPreference.IPv6First, cloned.IPAddressPreference);
        Assert.AreEqual(new Version("11.0.0.0"), cloned.TypeSystemAssemblyVersion);
        Assert.AreEqual(@"np:\\.\pipe\LOCALDB#TEST\tsql\query", cloned.DataSource);
        Assert.IsFalse(cloned.UserInstance);
    }

    /// <summary>驗證預設 TypeSystemVersion 之 SqlConnectionOptions 複製建構函式於 .NET 10 應保留非 null 的 10.0.0.0 TypeSystemAssemblyVersion 與 UsePlatformDefault。</summary>
    [TestMethod]
    public void Given_ConnectionOptionsWithDefaultTypeSystem_When_ClonedForUserInstance_Then_PreservesAssemblyVersion10AndEnlistOverride()
    {
        // Arrange
        var original = new SqlConnectionOptions(
            "Server=.;User Instance=True;Trust Server Certificate=False;IP Address Preference=UsePlatformDefault;");

        // Act
        var cloned = new SqlConnectionOptions(
            original,
            dataSource: @"np:\\.\pipe\LOCALDB#TEST\tsql\query",
            userInstance: false,
            setEnlistValue: false);

        // Assert
        Assert.IsFalse(cloned.TrustServerCertificate);
        Assert.AreEqual(SqlConnectionIPAddressPreference.UsePlatformDefault, cloned.IPAddressPreference);
        Assert.AreEqual(new Version("10.0.0.0"), cloned.TypeSystemAssemblyVersion);
        Assert.IsFalse(cloned.Enlist);
    }

    #endregion
}
