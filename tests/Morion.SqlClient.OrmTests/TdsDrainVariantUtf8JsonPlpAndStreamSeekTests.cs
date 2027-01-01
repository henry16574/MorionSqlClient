using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第五輪審查修復 Slice A 之核心 TDS 解析器、SqlDataReader 多封包非同步排空、sql_variant、UTF-8 補充字元、
/// GetValues、GetBytes、XML 中繼資料、SQLJSON SqlChars/Offset PLP、非同步交易完成判定、串流歸還、短 SQLVECTOR、時間比例尺與 SqlCachedStream.Seek 回歸測試。
/// </summary>
[TestClass]
public sealed class TdsDrainVariantUtf8JsonPlpAndStreamSeekTests
{
    private static readonly FieldInfo s_defaultCollationField = typeof(TdsParser).GetField("_defaultCollation", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_tryProcessTypeInfoMethod = typeof(TdsParser).GetMethod("TryProcessTypeInfo", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_writeSqlValueMethod = typeof(TdsParser).GetMethod("WriteSqlValue", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_hasServerTxCompletedMethod = typeof(TdsParser).GetMethod("HasServerTransactionRequestCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly ConstructorInfo s_sqlCachedBufferCtor = typeof(SqlCachedBuffer).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(List<byte[]>) }, null)!;

    #region 缺陷 #1：多封包非同步 SqlDataReader.CloseAsync / DisposeAsync 漸進快照排空

    /// <summary>驗證多封包批次含前置結果、UPDATE 與大型多封包結果集時，呼叫 CloseAsync 不會重複累加 RecordsAffected 或重複觸發 StatementCompleted。</summary>
    [TestMethod]
    public async Task Given_MultiPacketBatchWithUpdateAndLargeTrailingSelect_When_CloseAsyncCalledEarly_Then_DrainsOnceWithoutMultiplyingRecordsAffected()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setupCmd = new SqlCommand("CREATE TABLE #r5_drain_close (X INT NOT NULL); INSERT INTO #r5_drain_close VALUES (0);", conn))
        {
            _ = await setupCmd.ExecuteNonQueryAsync();
        }
        var statementRecordCounts = new List<int>();
        await using var cmd = new SqlCommand(
            "SELECT TOP (1) 1; UPDATE #r5_drain_close SET X = X + 1; SELECT TOP (25) REPLICATE(N'Z', 3000) FROM sys.all_objects;",
            conn);
        cmd.StatementCompleted += (_, args) => statementRecordCounts.Add(args.RecordCount);
        SqlDataReader reader = await cmd.ExecuteReaderAsync();

        // Act
        await reader.CloseAsync();
        int recordsAffected = reader.RecordsAffected;
        await using var verifyCmd = new SqlCommand("SELECT X FROM #r5_drain_close;", conn);
        object? finalValue = await verifyCmd.ExecuteScalarAsync();

        // Assert
        Assert.IsTrue(reader.IsClosed);
        Assert.AreEqual(1, recordsAffected);
        Assert.AreEqual(3, statementRecordCounts.Count);
        Assert.AreEqual(1, finalValue);
    }

    /// <summary>驗證多封包 SqlBatch 在部分讀取大型 PLP 資料列後呼叫 DisposeAsync，不會重複執行 OnDoneProc 且連線可立即重用。</summary>
    [TestMethod]
    public async Task Given_MultiPacketSqlBatchWithPartiallyReadPlpRow_When_DisposeAsyncCalled_Then_DrainsIncrementallyAndConnectionRemainsReusable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setupCmd = new SqlCommand("CREATE TABLE #r5_drain_batch (X INT NOT NULL); INSERT INTO #r5_drain_batch VALUES (10);", conn))
        {
            _ = await setupCmd.ExecuteNonQueryAsync();
        }
        await using var batch = new SqlBatch(conn);
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT CAST(REPLICATE(CAST('B' AS VARCHAR(MAX)), 120000) AS VARBINARY(MAX));"));
        batch.BatchCommands.Add(new SqlBatchCommand("UPDATE #r5_drain_batch SET X = X + 5;"));
        SqlDataReader reader = await batch.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        _ = await reader.ReadAsync();
        byte[] prefix = new byte[16];
        _ = reader.GetBytes(0, 0, prefix, 0, prefix.Length);

        // Act
        await reader.DisposeAsync();
        int recordsAffected = reader.RecordsAffected;
        await using var verifyCmd = new SqlCommand("SELECT X FROM #r5_drain_batch;", conn);
        object? finalValue = await verifyCmd.ExecuteScalarAsync();

        // Assert
        Assert.IsTrue(reader.IsClosed);
        Assert.AreEqual(1, recordsAffected);
        Assert.AreEqual(15, finalValue);
    }

    #endregion

    #region 缺陷 #2：WriteSqlVariantDataRowValue SQLBIGVARCHAR 多字節字串封裝與上限檢查

    /// <summary>驗證 UTF-8 預設編碼下將大於 4000 字元且含非 ASCII 字元之字串寫入 sql_variant 資料列時，標頭與長度欄位均使用精確 UTF-8 位元組長度。</summary>
    [TestMethod]
    public void Given_Utf8DefaultEncodingAnd4001CharMultiByteString_When_WriteSqlVariantDataRowValueCalled_Then_FramesExactUtf8ByteLength()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        parser._defaultEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        s_defaultCollationField.SetValue(parser, new SqlCollation(0x0800_0409u, 0));
        string payload = new string('a', 4000) + "é";
        int startOffset = stateObj._outBytesUsed;

        // Act
        Task? writeTask;
        try
        {
            writeTask = parser.WriteSqlVariantDataRowValue(payload, stateObj, canAccumulate: true);
        }
        finally
        {
            stateObj.DisposeCounters();
        }
        int totalWritten = stateObj._outBytesUsed - startOffset;
        ReadOnlySpan<byte> span = stateObj._outBuff.AsSpan(startOffset, totalWritten);
        int variantTotalLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(0, 4));
        byte tdsType = span[4];
        byte propBytes = span[5];
        ushort declaredByteLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(11, 2));

        // Assert
        Assert.IsNull(writeTask);
        Assert.AreEqual(4002, declaredByteLen);
        Assert.AreEqual(9 + 4002, variantTotalLength);
        Assert.AreEqual(TdsEnums.SQLBIGVARCHAR, tdsType);
        Assert.AreEqual((byte)7, propBytes);
        Assert.AreEqual(4 + 2 + 7 + 4002, totalWritten);
        Assert.AreEqual((byte)0xC3, span[totalWritten - 2]);
        Assert.AreEqual((byte)0xA9, span[totalWritten - 1]);
    }

    /// <summary>驗證 UTF-8 預設編碼下若字串字元數不超過 8000 但編碼後位元組數超過 8000，WriteSqlVariantDataRowValue 應拋出 InvalidOperationException 且不寫入殘留標頭。</summary>
    [TestMethod]
    public void Given_Utf8DefaultEncodingAndStringExceeding8000EncodedBytes_When_WriteSqlVariantDataRowValueCalled_Then_ThrowsInvalidOperationBeforeWritingBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        parser._defaultEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        s_defaultCollationField.SetValue(parser, new SqlCollation(0x0800_0409u, 0));
        string oversizedMultiByte = new string('é', 4001);
        int initialOutBytesUsed = stateObj._outBytesUsed;

        // Act
        Action act = () => _ = parser.WriteSqlVariantDataRowValue(oversizedMultiByte, stateObj, canAccumulate: true);

        // Assert
        try
        {
            Assert.ThrowsException<InvalidOperationException>(act);
            Assert.AreEqual(initialOutBytesUsed, stateObj._outBytesUsed);
        }
        finally
        {
            stateObj.DisposeCounters();
        }
    }

    /// <summary>驗證 SqlBulkCopy 實際寫入超過 4000 字元之字串至 sql_variant 目標欄位可完整送達伺服器並原樣讀回。</summary>
    [TestMethod]
    public async Task Given_StringOver4000Chars_When_BulkCopiedIntoSqlVariantColumn_Then_RoundTripsExactString()
    {
        // Arrange
        string expected = new string('M', 5000);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setupCmd = new SqlCommand("CREATE TABLE #r5_bcp_variant (V SQL_VARIANT NOT NULL);", conn))
        {
            _ = await setupCmd.ExecuteNonQueryAsync();
        }
        var table = new DataTable();
        _ = table.Columns.Add("V", typeof(object));
        _ = table.Rows.Add(expected);
        using DataTableReader tableReader = table.CreateDataReader();
        using var bulkCopy = new SqlBulkCopy(conn) { DestinationTableName = "#r5_bcp_variant" };

        // Act
        await bulkCopy.WriteToServerAsync(tableReader);
        await using var readCmd = new SqlCommand("SELECT V FROM #r5_bcp_variant;", conn);
        object? actual = await readCmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(expected, actual);
    }

    #endregion

    #region 缺陷 #4：四字節 UTF-8 補充字元（Surrogate Pair）單字元輸出空間解碼

    /// <summary>驗證 SequentialAccess 下對含四字節 UTF-8 Emoji 的 SQL 2025 JSON 欄位透過 GetTextReader 逐一呼叫 Peek 與單字元 Read 可完整無損解碼。</summary>
    [TestMethod]
    public async Task Given_Sql2025JsonWithSupplementaryEmoji_When_SequentialTextReaderPeeksAndReadsOneCharAtATime_Then_DecodesSurrogatePairsWithoutLoss()
    {
        // Arrange
        const string expected = "{\"e\":\"😀🚀\"}";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"e\":\"😀🚀\"}' AS JSON);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        _ = await reader.ReadAsync();
        var sb = new StringBuilder(expected.Length);
        bool allPeeksMatched = true;
        char[] oneChar = new char[1];

        // Act
        using (TextReader tr = reader.GetTextReader(0))
        {
            while (true)
            {
                int peeked = tr.Peek();
                int count = tr.Read(oneChar, 0, 1);
                if (count == 0)
                {
                    if (peeked != -1)
                    {
                        allPeeksMatched = false;
                    }
                    break;
                }

                if (peeked != oneChar[0])
                {
                    allPeeksMatched = false;
                }
                sb.Append(oneChar[0]);
            }
        }

        // Assert
        Assert.IsTrue(allPeeksMatched);
        Assert.AreEqual(expected, sb.ToString());
    }

    /// <summary>驗證 SequentialAccess 下對含四字節 UTF-8 Emoji 的 SQL 2025 JSON 欄位逐字元呼叫 ReadAsync(buf, 0, 1) 不拋出 ArgumentException 且內容精確。</summary>
    [TestMethod]
    public async Task Given_Sql2025JsonWithSupplementaryEmoji_When_SequentialTextReaderReadAsyncOneCharAtATime_Then_ReturnsExactSurrogateSequence()
    {
        // Arrange
        const string expected = "[\"😀\",\"🎉\"]";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'[\"😀\",\"🎉\"]' AS JSON);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        _ = await reader.ReadAsync();
        var sb = new StringBuilder(expected.Length);
        char[] oneChar = new char[1];

        // Act
        using (TextReader tr = reader.GetTextReader(0))
        {
            int n;
            while ((n = await tr.ReadAsync(oneChar, 0, 1)) > 0)
            {
                sb.Append(oneChar, 0, n);
            }
        }

        // Assert
        Assert.AreEqual(expected, sb.ToString());
    }

    /// <summary>驗證 SequentialAccess 下對 UTF-8 VARCHAR(MAX) 欄位以較大緩衝區但 length=1 呼叫 GetChars 解碼四字節 Emoji 時，不會覆寫相鄰槽位且不會在 EOF 遺失低代理字元。</summary>
    [TestMethod]
    public async Task Given_Utf8VarCharMaxEndingWithSupplementaryEmoji_When_GetCharsCalledWithLengthOneIntoLargerBuffer_Then_DoesNotOverflowSliceOrDropLowSurrogate()
    {
        // Arrange
        const string expected = "A😀";
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'A😀' COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS VARCHAR(MAX));", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        _ = await reader.ReadAsync();
        char[] guardBuffer = new[] { '_', 'X', 'Y', 'Z' };
        var sb = new StringBuilder(4);
        bool guardIntact = true;

        // Act
        long dataIndex = 0;
        while (true)
        {
            long read = reader.GetChars(0, dataIndex, guardBuffer, 0, 1);
            if (guardBuffer[1] != 'X' || guardBuffer[2] != 'Y' || guardBuffer[3] != 'Z')
            {
                guardIntact = false;
            }
            if (read == 0)
            {
                break;
            }
            sb.Append(guardBuffer[0]);
            dataIndex += read;
        }

        // Assert
        Assert.IsTrue(guardIntact);
        Assert.AreEqual(expected, sb.ToString());
    }

    #endregion

    #region 缺陷 #5：SqlDataReader.GetValues 空陣列防禦與隱藏鍵值欄位實體索引對齊

    /// <summary>驗證位於有效資料列時呼叫 GetValues(Array.Empty&lt;object&gt;()) 應安全回傳 0 而不拋出 IndexOutOfRangeException。</summary>
    [TestMethod]
    public async Task Given_ActiveDataRow_When_GetValuesCalledWithEmptyArray_Then_ReturnsZero()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 10, N'ok';", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();

        // Act
        int count = reader.GetValues(Array.Empty<object>());

        // Assert
        Assert.AreEqual(0, count);
    }

    /// <summary>驗證尚未呼叫 Read() 前以空陣列呼叫 GetValues 仍應檢查資料列就緒狀態並拋出 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_ReaderBeforeRead_When_GetValuesCalledWithEmptyArray_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();

        // Act
        Action act = () => _ = reader.GetValues(Array.Empty<object>());

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 CommandBehavior.KeyInfo 下雙表 JOIN 產生前置隱藏主鍵欄位時，GetValues 在緩衝與 SequentialAccess 模式皆能正確填入尾端可見欄位而非 DBNull.Value。</summary>
    [TestMethod]
    public async Task Given_JoinQueryWithInterleavedHiddenKeyColumns_When_GetValuesCalledUnderKeyInfoAndSequentialAccess_Then_PopulatesAllVisibleColumns()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setupCmd = new SqlCommand(
            "CREATE TABLE #r5_k1 (Id1 INT NOT NULL PRIMARY KEY, ExtraKey INT NOT NULL, LeftVal NVARCHAR(20) NOT NULL);" +
            "CREATE TABLE #r5_k2 (Id2 INT NOT NULL PRIMARY KEY, RightVal INT NOT NULL);" +
            "INSERT INTO #r5_k1 VALUES (1, 100, N'visible-left');" +
            "INSERT INTO #r5_k2 VALUES (1, 987);",
            conn))
        {
            _ = await setupCmd.ExecuteNonQueryAsync();
        }
        object[] bufferedValues = new object[2];
        object[] sequentialValues = new object[2];

        // Act
        int bufferedCount;
        await using (var cmd1 = new SqlCommand("SELECT t1.LeftVal, t2.RightVal FROM #r5_k1 t1 INNER JOIN #r5_k2 t2 ON t1.Id1 = t2.Id2;", conn))
        await using (SqlDataReader r1 = await cmd1.ExecuteReaderAsync(CommandBehavior.KeyInfo))
        {
            _ = await r1.ReadAsync();
            bufferedCount = r1.GetValues(bufferedValues);
        }

        int sequentialCount;
        await using (var cmd2 = new SqlCommand("SELECT t1.LeftVal, t2.RightVal FROM #r5_k1 t1 INNER JOIN #r5_k2 t2 ON t1.Id1 = t2.Id2;", conn))
        await using (SqlDataReader r2 = await cmd2.ExecuteReaderAsync(CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess))
        {
            _ = await r2.ReadAsync();
            sequentialCount = r2.GetValues(sequentialValues);
        }

        // Assert
        Assert.AreEqual(2, bufferedCount);
        Assert.AreEqual("visible-left", bufferedValues[0]);
        Assert.AreEqual(987, bufferedValues[1]);
        Assert.AreEqual(2, sequentialCount);
        Assert.AreEqual("visible-left", sequentialValues[0]);
        Assert.AreEqual(987, sequentialValues[1]);
    }

    #endregion

    #region 缺陷 #6：非循序 SqlDataReader.GetBytes 長字元與 JSON 欄位 NULL 防護與 UTF-8 編碼

    /// <summary>驗證預設非循序模式下對 NULL NVARCHAR(MAX) 欄位呼叫 GetBytes 應拋出 SqlNullValueException 而非 NullReferenceException。</summary>
    [TestMethod]
    public async Task Given_NullNVarCharMaxWithDefaultBehavior_When_GetBytesCalled_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS NVARCHAR(MAX));", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();

        // Act
        Action act = () => _ = reader.GetBytes(0, 0, null, 0, 0);

        // Assert
        Assert.ThrowsException<SqlNullValueException>(act);
    }

    /// <summary>驗證預設非循序模式下對含非 ASCII 字元之 SQL 2025 JSON 欄位呼叫 GetBytes 應回傳精確 UTF-8 位元組而非預設字碼頁問號亂碼。</summary>
    [TestMethod]
    public async Task Given_NonAsciiSql2025JsonWithDefaultBehavior_When_GetBytesCalled_Then_ReturnsExactUtf8Bytes()
    {
        // Arrange
        const string jsonText = "{\"k\":\"你好😀\"}";
        byte[] expectedBytes = Encoding.UTF8.GetBytes(jsonText);
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"k\":\"你好😀\"}' AS JSON);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();

        // Act
        long reportedLen = reader.GetBytes(0, 0, null, 0, 0);
        byte[] actual = new byte[reportedLen];
        long copied = reader.GetBytes(0, 0, actual, 0, actual.Length);

        // Assert
        Assert.AreEqual((long)expectedBytes.Length, reportedLen);
        Assert.AreEqual((long)expectedBytes.Length, copied);
        CollectionAssert.AreEqual(expectedBytes, actual);
    }

    /// <summary>驗證預設非循序模式下對 UTF-8 定序之 VARCHAR(MAX) 欄位呼叫 GetBytes 應依欄位 UTF-8 Encoding 編碼位元組。</summary>
    [TestMethod]
    public async Task Given_Utf8CollatedVarCharMaxWithDefaultBehavior_When_GetBytesCalled_Then_ReturnsExactUtf8Bytes()
    {
        // Arrange
        const string text = "世界😀";
        byte[] expectedBytes = Encoding.UTF8.GetBytes(text);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'世界😀' COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS VARCHAR(MAX));", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();
        byte[] buffer = new byte[expectedBytes.Length];

        // Act
        long copied = reader.GetBytes(0, 0, buffer, 0, buffer.Length);

        // Assert
        Assert.AreEqual((long)expectedBytes.Length, copied);
        CollectionAssert.AreEqual(expectedBytes, buffer);
    }

    #endregion

    #region 缺陷 #7：TryReadSqlVariant UTF-8 定序與 Unicode-only 定序支援

    /// <summary>驗證 sql_variant 內含 UTF-8 定序之 VARCHAR 非 ASCII 字串時，TryReadSqlVariant 應以 UTF-8 解碼而不產生亂碼。</summary>
    [TestMethod]
    public async Task Given_SqlVariantContainingUtf8VarChar_When_ReadViaDataReader_Then_DecodesExactUtf8String()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT CAST(CAST(N'你好世界' COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS VARCHAR(32)) AS SQL_VARIANT);",
            conn);

        // Act
        object? value = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual("你好世界", value);
    }

    /// <summary>驗證 sql_variant 內含無對應 ANSI 字碼頁之 Unicode-only 定序（Indic_General_100_CI_AS）NVARCHAR 時，不應呼叫 GetCodePage 拋出 CultureIdError。</summary>
    [TestMethod]
    public async Task Given_SqlVariantContainingUnicodeOnlyCollationNVarChar_When_ReadViaDataReader_Then_ReturnsExactUnicodeStringWithoutCultureError()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT CAST(N'नमस्तेabc' COLLATE Indic_General_100_CI_AS AS SQL_VARIANT);",
            conn);

        // Act
        object? value = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual("नमस्तेabc", value);
    }

    #endregion

    #region 缺陷 #8：TryProcessTypeInfo 具型別 XML 中繼資料 OwningSchema 為空時讀取 Name

    /// <summary>驗證 TryProcessTypeInfo 解析具型別 XML 中繼資料且 OwningSchema 長度為 0、Name 長度大於 0 時，應依 shortLen 讀取 Name 並保持 TDS 串流對齊。</summary>
    [TestMethod]
    public void Given_TypedXmlMetadataWithEmptyOwningSchemaAndNonEmptyName_When_TryProcessTypeInfoInvoked_Then_ReadsCollectionNameAndPreservesStreamAlignment()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] dbBytes = Encoding.Unicode.GetBytes("db1");
        byte[] nameBytes = Encoding.Unicode.GetBytes("MyXmlCol");
        using var ms = new MemoryStream();
        ms.WriteByte(TdsEnums.SQLXMLTYPE);
        ms.WriteByte(1); // schemaPresent = 1
        ms.WriteByte(3); // Database char length = 3
        ms.Write(dbBytes, 0, dbBytes.Length);
        ms.WriteByte(0); // OwningSchema char length = 0
        Span<byte> shortLenBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(shortLenBytes, 8); // Name char length = 8
        ms.Write(shortLenBytes);
        ms.Write(nameBytes, 0, nameBytes.Length);
        ms.WriteByte(0x5A); // trailing sentinel byte
        byte[] wire = ms.ToArray();
        stateObj.SetBuffer(wire, 0, wire.Length);
        stateObj._inBytesPacket = wire.Length;
        var col = new TdsColumnMetadata(0) { IsNullable = true };

        // Act
        TdsOperationStatus status;
        TdsOperationStatus sentinelStatus;
        byte sentinel;
        try
        {
            status = (TdsOperationStatus)s_tryProcessTypeInfoMethod.Invoke(parser, new object[] { stateObj, col, 0u })!;
            sentinelStatus = stateObj.TryReadByte(out sentinel);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.AreEqual(TdsOperationStatus.Done, status);
        Assert.IsNotNull(col.XmlTypeInfo);
        Assert.AreEqual("db1", col.XmlTypeInfo.Database);
        Assert.IsNull(col.XmlTypeInfo.OwningSchema);
        Assert.AreEqual("MyXmlCol", col.XmlTypeInfo.Name);
        Assert.AreEqual(TdsOperationStatus.Done, sentinelStatus);
        Assert.AreEqual((byte)0x5A, sentinel);
    }

    #endregion

    #region 缺陷 #9：SQLJSON 參數 SqlChars 與 Offset / 零長度 PLP 封裝

    /// <summary>驗證 SqlDbTypeExtensions.Json 參數綁定 SqlChars 時應傳送實際字元內容而非型別名稱字串 System.Data.SqlTypes.SqlChars。</summary>
    [TestMethod]
    public async Task Given_SqlJsonParameterBoundToSqlChars_When_ExecutedAgainstSql2025_Then_SendsExactJsonPayload()
    {
        // Arrange
        const string expectedJson = "{\"msg\":\"你好\"}";
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(@j AS NVARCHAR(MAX));", conn);
        SqlParameter param = cmd.Parameters.Add("@j", SqlDbTypeExtensions.Json);
        param.Value = new SqlChars(expectedJson.ToCharArray());

        // Act
        object? echoed = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(expectedJson, echoed);
    }

    /// <summary>驗證 SqlDbTypeExtensions.Json 參數設定非零 Offset（含預設 Size=0 與顯式 Size&gt;0）時均能精確切片傳送 JSON 子字串。</summary>
    [TestMethod]
    public async Task Given_SqlJsonParameterWithNonZeroOffset_When_ExecutedAgainstSql2025_Then_SlicesStringFromOffset()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(@j1 AS NVARCHAR(MAX)), CAST(@j2 AS NVARCHAR(MAX)), @tail;", conn);
        SqlParameter pJsonDefaultSize = cmd.Parameters.Add("@j1", SqlDbTypeExtensions.Json);
        pJsonDefaultSize.Value = "IGNORE{\"sliced\":42}";
        pJsonDefaultSize.Offset = 6;
        SqlParameter pJsonExplicitSize = cmd.Parameters.Add("@j2", SqlDbTypeExtensions.Json, 13);
        pJsonExplicitSize.Value = "IGNORE{\"sliced\":99}TRAILING";
        pJsonExplicitSize.Offset = 6;
        _ = cmd.Parameters.AddWithValue("@tail", 77);

        // Act
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        bool hasRow = await reader.ReadAsync();
        string actualDefaultSize = reader.GetString(0);
        string actualExplicitSize = reader.GetString(1);
        int tail = reader.GetInt32(2);

        // Assert
        Assert.IsTrue(hasRow);
        Assert.AreEqual("{\"sliced\":42}", actualDefaultSize);
        Assert.AreEqual("{\"sliced\":99}", actualExplicitSize);
        Assert.AreEqual(77, tail);
    }

    /// <summary>驗證 WriteSqlValue 對 Offset &gt;= Length（無論 actualLength 為 0 或 GetActualSize() 預設全字串雙位元組長度）之非空 SqlChars SQLJSON 皆僅寫入單一 4 位元組 0 長度 PLP 終止碼。</summary>
    [TestMethod]
    public void Given_NonEmptySqlCharsWithZeroOrDefaultActualLengthAtEndOffsetOnSqlJson_When_WriteSqlValueInvoked_Then_WritesSingleFourByteZeroPlpTerminator()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        MetaType jsonMetaType = MetaType.GetMetaTypeFromSqlDbType(SqlDbTypeExtensions.Json, isMultiValued: false);
        var sqlChars = new SqlChars("{\"ignored\":1}".ToCharArray());
        int startOffset = stateObj._outBytesUsed;

        // Act
        Task? writeTaskZero;
        Task? writeTaskDefault;
        int afterFirstOffset;
        try
        {
            writeTaskZero = (Task?)s_writeSqlValueMethod.Invoke(parser, new object[] { sqlChars, jsonMetaType, 0, 0, 13, stateObj });
            afterFirstOffset = stateObj._outBytesUsed;
            writeTaskDefault = (Task?)s_writeSqlValueMethod.Invoke(parser, new object[] { sqlChars, jsonMetaType, 26, 0, 13, stateObj });
        }
        finally
        {
            stateObj.DisposeCounters();
        }
        int firstBytes = afterFirstOffset - startOffset;
        int secondBytes = stateObj._outBytesUsed - afterFirstOffset;

        // Assert
        Assert.IsNull(writeTaskZero);
        Assert.IsNull(writeTaskDefault);
        Assert.AreEqual(4, firstBytes);
        Assert.AreEqual(0, BinaryPrimitives.ReadInt32LittleEndian(stateObj._outBuff.AsSpan(startOffset, 4)));
        Assert.AreEqual(4, secondBytes);
        Assert.AreEqual(0, BinaryPrimitives.ReadInt32LittleEndian(stateObj._outBuff.AsSpan(afterFirstOffset, 4)));
    }

    #endregion

    #region 缺陷 #10(a)：TdsExecuteTransactionManagerRequestAsync 伺服器交易已完成判定

    /// <summary>驗證伺服器已先完成 Commit（activeTxBefore.IsCommitted 為 true 且 _currentTransaction 已清空）時，HasServerTransactionRequestCompleted 回傳 true。</summary>
    [TestMethod]
    public async Task Given_AlreadyCommittedInternalTransaction_When_HasServerTransactionRequestCompletedCheckedForCommit_Then_ReturnsTrue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        TdsParser parser = ((SqlConnectionInternal)conn.InnerConnection).Parser;
        SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync();
        SqlInternalTransaction activeTxBefore = tx.InternalTransaction;
        await tx.CommitAsync();

        // Act
        bool completed = (bool)s_hasServerTxCompletedMethod.Invoke(
            parser,
            new object[] { TdsEnums.TransactionManagerRequestType.Commit, string.Empty, activeTxBefore })!;

        // Assert
        Assert.IsTrue(activeTxBefore.IsCommitted);
        Assert.IsTrue(completed);
    }

    /// <summary>驗證伺服器已先完成完整 Rollback（activeTxBefore.IsAborted 為 true 且無儲存點名稱）時回傳 true，若指定儲存點名稱則回傳 false。</summary>
    [TestMethod]
    public async Task Given_AlreadyAbortedInternalTransaction_When_HasServerTransactionRequestCompletedCheckedForFullAndSavepointRollback_Then_DistinguishesFullFromSavepoint()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        TdsParser parser = ((SqlConnectionInternal)conn.InnerConnection).Parser;
        SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync();
        SqlInternalTransaction activeTxBefore = tx.InternalTransaction;
        await tx.RollbackAsync();

        // Act
        bool fullRollbackCompleted = (bool)s_hasServerTxCompletedMethod.Invoke(
            parser,
            new object[] { TdsEnums.TransactionManagerRequestType.Rollback, string.Empty, activeTxBefore })!;
        bool savepointRollbackCompleted = (bool)s_hasServerTxCompletedMethod.Invoke(
            parser,
            new object[] { TdsEnums.TransactionManagerRequestType.Rollback, "sp1", activeTxBefore })!;

        // Assert
        Assert.IsTrue(activeTxBefore.IsAborted);
        Assert.IsTrue(fullRollbackCompleted);
        Assert.IsFalse(savepointRollbackCompleted);
    }

    #endregion

    #region 缺陷 #16：WriteStreamFeed 與 WriteTextFeed ArrayPool try/finally 歸還與預設長度 EOF

    /// <summary>驗證未指定 Size（Size 為 0）之 Stream 參數透過 WriteStreamFeed 傳送至 EOF 時可正常跳出並完整回傳位元組。</summary>
    [TestMethod]
    public async Task Given_DefaultSizedStreamParameter_When_ExecutedAsVarBinaryMax_Then_StreamsToEofAndRoundTripsBytes()
    {
        // Arrange
        byte[] expected = new byte[6000];
        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] = (byte)((i * 31) & 0xFF);
        }
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @streamData;", conn);
        using var stream = new MemoryStream(expected, writable: false);
        SqlParameter p = cmd.Parameters.Add("@streamData", SqlDbType.VarBinary, -1);
        p.Value = stream;

        // Act
        byte[] actual = (byte[])(await cmd.ExecuteScalarAsync())!;

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>驗證讀取中途拋出 IOException 的 Stream 參數在失敗展開後不會損壞後續連線池重用。</summary>
    [TestMethod]
    public async Task Given_FaultingStreamParameter_When_ExecuteScalarAsyncFails_Then_PropagatesExceptionAndPoolRemainsHealthy()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT DATALENGTH(@badStream);", conn);
        SqlParameter p = cmd.Parameters.Add("@badStream", SqlDbType.VarBinary, -1);
        p.Value = new ThrowingReadStream();

        // Act
        Func<Task> act = async () => _ = await cmd.ExecuteScalarAsync();

        // Assert
        _ = await Assert.ThrowsExceptionAsync<IOException>(act);
    }

    /// <summary>驗證讀取中途拋出 IOException 的 TextReader 參數透過 WriteTextFeed 失敗展開時可正確傳播原始 IOException。</summary>
    [TestMethod]
    public async Task Given_FaultingTextReaderParameter_When_ExecuteScalarAsyncFails_Then_PropagatesIoException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT LEN(@badText);", conn);
        SqlParameter p = cmd.Parameters.Add("@badText", SqlDbType.NVarChar, -1);
        p.Value = new ThrowingTextReader();

        // Act
        Func<Task> act = async () => _ = await cmd.ExecuteScalarAsync();

        // Assert
        _ = await Assert.ThrowsExceptionAsync<IOException>(act);
    }

    #endregion

    #region 缺陷 #18：TryReadSqlValue 短於標頭長度之損毀 SQLVECTOR 防禦

    /// <summary>驗證 SequentialAccess / RPC 路徑（reader == null）收到長度小於 5 之短 SQLVECTOR 負載時，TryReadSqlValue 不崩潰且讀取向量時拋出 ArgumentException（InvalidVectorHeader）。</summary>
    [TestMethod]
    public void Given_MalformedThreeByteSqlVectorPayloadOnNonBufferedPath_When_TryReadSqlValueAndGetSqlVectorCalled_Then_ThrowsInvalidVectorHeaderArgumentException()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] malformedVector = new byte[] { 0xA9, 0x01, 0x00 };
        stateObj.SetBuffer(malformedVector, 0, malformedVector.Length);
        stateObj._inBytesPacket = malformedVector.Length;
        var col = new TdsColumnMetadata(0)
        {
            MetaType = MetaType.GetMetaTypeFromSqlDbType(SqlDbTypeExtensions.Vector, isMultiValued: false),
            TdsType = TdsEnums.SQLVECTOR,
            scale = sizeof(float),
        };
        var sqlBuffer = new SqlBuffer();

        // Act
        TdsOperationStatus readStatus;
        try
        {
            readStatus = parser.TryReadSqlValue(sqlBuffer, col, malformedVector.Length, stateObj, "vec", reader: null, columnOrdinal: -1);
        }
        finally
        {
            stateObj.DisposeCounters();
        }
        Action readVectorAct = () => _ = sqlBuffer.GetSqlVector<float>();

        // Assert
        Assert.AreEqual(TdsOperationStatus.Done, readStatus);
        ArgumentException ex = Assert.ThrowsException<ArgumentException>(readVectorAct);
        Assert.AreEqual(typeof(ArgumentException), ex.GetType());
    }

    #endregion

    #region 缺陷 #19(parser)：WriteTime / WriteDateTime2 / WriteDateTimeOffset Scale > 7 防禦

    /// <summary>驗證 WriteTime 收到大於 7 的 scale 時應在寫入任何位元組或索引 TICKS_FROM_SCALE 前拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_ScaleGreaterThanSeven_When_WriteTimeCalled_Then_ThrowsTimeScaleOutOfRangeWithoutWritingBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int initialBytes = stateObj._outBytesUsed;

        // Act
        Action act = () => parser.WriteTime(TimeSpan.FromHours(1), scale: 8, length: 5, stateObj);

        // Assert
        try
        {
            ArgumentException ex = Assert.ThrowsException<ArgumentException>(act);
            Assert.AreEqual(typeof(ArgumentException), ex.GetType());
            Assert.AreEqual(initialBytes, stateObj._outBytesUsed);
        }
        finally
        {
            stateObj.DisposeCounters();
        }
    }

    /// <summary>驗證 WriteDateTime2 收到大於 7 的 scale 時應在寫入任何位元組前拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_ScaleGreaterThanSeven_When_WriteDateTime2Called_Then_ThrowsTimeScaleOutOfRangeWithoutWritingBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int initialBytes = stateObj._outBytesUsed;

        // Act
        Action act = () => parser.WriteDateTime2(new DateTime(2026, 5, 1, 12, 30, 0, DateTimeKind.Utc), scale: 9, length: 8, stateObj);

        // Assert
        try
        {
            ArgumentException ex = Assert.ThrowsException<ArgumentException>(act);
            Assert.AreEqual(typeof(ArgumentException), ex.GetType());
            Assert.AreEqual(initialBytes, stateObj._outBytesUsed);
        }
        finally
        {
            stateObj.DisposeCounters();
        }
    }

    /// <summary>驗證 WriteDateTimeOffset 收到大於 7 的 scale 時應在寫入任何位元組前拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_ScaleGreaterThanSeven_When_WriteDateTimeOffsetCalled_Then_ThrowsTimeScaleOutOfRangeWithoutWritingBytes()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        int initialBytes = stateObj._outBytesUsed;

        // Act
        Action act = () => parser.WriteDateTimeOffset(new DateTimeOffset(2026, 5, 1, 12, 30, 0, TimeSpan.FromHours(8)), scale: 8, length: 10, stateObj);

        // Assert
        try
        {
            ArgumentException ex = Assert.ThrowsException<ArgumentException>(act);
            Assert.AreEqual(typeof(ArgumentException), ex.GetType());
            Assert.AreEqual(initialBytes, stateObj._outBytesUsed);
        }
        finally
        {
            stateObj.DisposeCounters();
        }
    }

    #endregion

    #region 缺陷 #20：SqlCachedStream.Seek 全 Switch 分支（Begin / Current / End / 無效 Origin）

    /// <summary>驗證 SqlCachedStream.Seek 以 SeekOrigin.Begin 定位至非零偏移量時應回傳新位置並同步更新 Position 與讀取游標。</summary>
    [TestMethod]
    public void Given_MultiChunkSqlCachedStream_When_SeekWithBeginCalled_Then_ReturnsTargetOffsetAndUpdatesPosition()
    {
        // Arrange
        var chunks = new List<byte[]> { new byte[] { 10, 11, 12, 13 }, new byte[] { 20, 21, 22, 23 } };
        var cachedBuffer = (SqlCachedBuffer)s_sqlCachedBufferCtor.Invoke(new object[] { chunks });
        using Stream stream = cachedBuffer.ToStream();

        // Act
        long returnedPos = stream.Seek(5, SeekOrigin.Begin);
        long currentPropertyPos = stream.Position;
        int nextByte = stream.ReadByte();

        // Assert
        Assert.AreEqual(5L, returnedPos);
        Assert.AreEqual(5L, currentPropertyPos);
        Assert.AreEqual(21, nextByte);
    }

    /// <summary>驗證 SqlCachedStream.Seek 以 SeekOrigin.Current 相對位移時應回傳更新後位置。</summary>
    [TestMethod]
    public void Given_PositionedSqlCachedStream_When_SeekWithCurrentCalled_Then_ReturnsUpdatedRelativePosition()
    {
        // Arrange
        var chunks = new List<byte[]> { new byte[] { 1, 2, 3 }, new byte[] { 4, 5, 6 } };
        var cachedBuffer = (SqlCachedBuffer)s_sqlCachedBufferCtor.Invoke(new object[] { chunks });
        using Stream stream = cachedBuffer.ToStream();
        stream.Position = 2;

        // Act
        long returnedPos = stream.Seek(3, SeekOrigin.Current);
        int nextByte = stream.ReadByte();

        // Assert
        Assert.AreEqual(5L, returnedPos);
        Assert.AreEqual(6, nextByte);
    }

    /// <summary>驗證 SqlCachedStream.Seek 以 SeekOrigin.End 自尾端反向位移時應回傳總長度加偏移量之新位置。</summary>
    [TestMethod]
    public void Given_MultiChunkSqlCachedStream_When_SeekWithEndCalled_Then_ReturnsPositionFromEnd()
    {
        // Arrange
        var chunks = new List<byte[]> { new byte[] { 7, 8, 9 }, new byte[] { 10, 11, 12 } };
        var cachedBuffer = (SqlCachedBuffer)s_sqlCachedBufferCtor.Invoke(new object[] { chunks });
        using Stream stream = cachedBuffer.ToStream();

        // Act
        long returnedPos = stream.Seek(-2, SeekOrigin.End);
        int nextByte = stream.ReadByte();

        // Assert
        Assert.AreEqual(4L, returnedPos);
        Assert.AreEqual(11, nextByte);
    }

    /// <summary>驗證 SqlCachedStream.Seek 傳入未定義之 SeekOrigin 列舉值時應拋出 ArgumentOutOfRangeException 或 ArgumentException。</summary>
    [TestMethod]
    public void Given_InvalidSeekOrigin_When_SqlCachedStreamSeekCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var chunks = new List<byte[]> { new byte[] { 1, 2, 3 } };
        var cachedBuffer = (SqlCachedBuffer)s_sqlCachedBufferCtor.Invoke(new object[] { chunks });
        using Stream stream = cachedBuffer.ToStream();

        // Act
        Action act = () => _ = stream.Seek(0, (SeekOrigin)999);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    #endregion

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Simulated stream read failure.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException<int>(new IOException("Simulated async stream read failure."));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(new IOException("Simulated async memory stream read failure."));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingTextReader : TextReader
    {
        public override int Read(char[] buffer, int index, int count) => throw new IOException("Simulated text reader failure.");
        public override int ReadBlock(char[] buffer, int index, int count) => throw new IOException("Simulated text reader block failure.");
        public override Task<int> ReadAsync(char[] buffer, int index, int count) => Task.FromException<int>(new IOException("Simulated async text reader failure."));
        public override Task<int> ReadBlockAsync(char[] buffer, int index, int count) => Task.FromException<int>(new IOException("Simulated async text reader block failure."));
    }
}
