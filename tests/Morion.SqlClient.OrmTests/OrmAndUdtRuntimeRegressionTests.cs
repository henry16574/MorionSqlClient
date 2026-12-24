using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Dynamic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供測試可空列舉與字串列舉轉換之狀態列舉。</summary>
public enum SampleOrderStatus
{
    Pending = 0,
    Active = 1,
    Completed = 2,
}

/// <summary>供測試跨 Schema 與 Cache 失效之模擬 UDT 型別一。</summary>
public struct RegressionSchemaPointA { public int X; }

/// <summary>供測試跨 Schema 與 Cache 失效之模擬 UDT 型別二。</summary>
public struct RegressionSchemaPointB { public int X; }

/// <summary>供測試非泛型 Register 失效泛型快取之模擬 UDT 型別。</summary>
public struct RegressionCacheInvalidationUdt { public int Value; }

/// <summary>供測試在 Write 內呼叫 Dispose 或寫入故障串流之 IBinarySerialize 結構。</summary>
internal struct SelfDisposingTestUdt : IBinarySerialize
{
    public int Code;
    public void Read(BinaryReader r) { Code = r.ReadInt32(); r.Dispose(); }
    public void Write(BinaryWriter w) { w.Write(Code); w.Dispose(); }
}

/// <summary>寫入後固定拋出指定例外且 Flush 也會拋出另一例外之故障串流，用於驗證異常不被掩蓋。</summary>
internal sealed class FaultingFlushStream : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() => throw new IOException("Flush failed.");
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Original write error.");
}

/// <summary>供測試 KeyInfo 隱藏欄位情境下 ORM 欄位對應正確性之 DTO。</summary>
[SqlMap]
public sealed class KeyInfoVisibleRow
{
    public int Val { get; set; }
}

/// <summary>
/// 驗證 ORM 執行期與 UDT 執行期修復（<c>H8</c>–<c>H12</c>、<c>M4</c>–<c>M6</c>、<c>M9</c>）。
/// </summary>
[TestClass]
public sealed class OrmAndUdtRuntimeRegressionTests
{
    /// <summary>驗證 ExpandoObject（僅實作 IDictionary 而非 IReadOnlyDictionary）可由 BindDictionary 正常綁定全部參數。</summary>
    [TestMethod]
    public void Given_ExpandoObject_When_BindDictionaryCalled_Then_BindsAllDynamicEntries()
    {
        // Arrange
        dynamic expando = new ExpandoObject();
        expando.Alpha = 11;
        expando.Beta = "hello";
        using var cmd = new SqlCommand();

        // Act
        SqlOrmRuntime.BindDictionary(cmd, (object)expando);

        // Assert
        Assert.AreEqual(2, cmd.Parameters.Count);
        Assert.AreEqual(11, cmd.Parameters["@Alpha"].Value);
        Assert.AreEqual("hello", cmd.Parameters["@Beta"].Value);
    }

    /// <summary>驗證 ExpandoObject 透過編譯期攔截器直接傳入 QuerySingleAsync 時可於 SQL Server 正確綁定並回傳運算結果。</summary>
    [TestMethod]
    public async Task Given_ExpandoObject_When_PassedToQuerySingleAsync_Then_BindsParametersOnSqlServer()
    {
        // Arrange
        IDictionary<string, object?> bag = new ExpandoObject();
        bag["a"] = 19;
        bag["b"] = 23;
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        int sum = await conn.QuerySingleAsync<int>("SELECT @a + @b", bag);

        // Assert
        Assert.AreEqual(42, sum);
    }

    /// <summary>驗證 IsKnownScalarType 與 ConvertScalar 正確支援可空列舉（Nullable Enum）與大小寫不敏感字串列舉。</summary>
    [TestMethod]
    public void Given_NullableAndStringEnumValues_When_ConvertedBySqlOrmRuntime_Then_ReturnsExpectedEnumValues()
    {
        // Arrange
        bool known = SqlOrmRuntime.IsKnownScalarType<SampleOrderStatus?>();

        // Act
        SampleOrderStatus? nullVal = SqlOrmRuntime.ConvertScalar<SampleOrderStatus?>(DBNull.Value);
        SampleOrderStatus? numVal = SqlOrmRuntime.ConvertScalar<SampleOrderStatus?>(2);
        SampleOrderStatus? strVal = SqlOrmRuntime.ConvertScalar<SampleOrderStatus?>("active");
        SampleOrderStatus nonNullStr = SqlOrmRuntime.ConvertScalar<SampleOrderStatus>("Completed");

        // Assert
        Assert.IsTrue(known);
        Assert.IsNull(nullVal);
        Assert.AreEqual(SampleOrderStatus.Completed, numVal);
        Assert.AreEqual(SampleOrderStatus.Active, strVal);
        Assert.AreEqual(SampleOrderStatus.Completed, nonNullStr);
    }

    /// <summary>驗證 ConvertScalar 遇到無效列舉字串名稱時應拋出 FormatException。</summary>
    [TestMethod]
    public void Given_InvalidEnumString_When_ConvertScalarCalled_Then_ThrowsFormatException()
    {
        // Arrange
        const string invalid = "NotAnOrderStatus";

        // Act
        Action act = () => SqlOrmRuntime.ConvertScalar<SampleOrderStatus>(invalid);

        // Assert
        Assert.ThrowsException<FormatException>(act);
    }

    /// <summary>驗證固定寬度 NChar/Char/Binary 短值不膨脹為 4000/8000，且 Output 方向不設為非法 -1。</summary>
    [TestMethod]
    public void Given_FixedWidthNCharCharBinary_When_BoundViaSetTypedParam_Then_DoesNotPadOrSetMinusOne()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter pNChar = SqlOrmRuntime.SetTypedParam(cmd, 0, "@c1", "AB", SqlDbType.NChar);
        SqlParameter pCharOut = SqlOrmRuntime.SetTypedParam(cmd, 1, "@c2", null, SqlDbType.Char, dir: ParameterDirection.Output);
        SqlParameter pBin = SqlOrmRuntime.SetTypedParam(cmd, 2, "@b1", new byte[] { 1, 2 }, SqlDbType.Binary);

        // Assert
        Assert.AreEqual(2, pNChar.Size);
        Assert.AreNotEqual(-1, pCharOut.Size);
        Assert.AreEqual(2, pBin.Size);
    }

    /// <summary>驗證明確傳入 Scale=0 與 hasScale=true 時，Decimal、DateTime2 與 Time 參數皆精準保留 Scale=0。</summary>
    [TestMethod]
    public void Given_ExplicitZeroScale_When_BoundViaSetParamAndSetTypedParam_Then_SetsScaleZero()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var now = new DateTime(2026, 5, 1, 12, 0, 0);

        // Act
        SqlParameter pDec = SqlOrmRuntime.SetParam(cmd, 0, "@d", 123m, precision: 10, scale: 0, hasScale: true);
        SqlParameter pDt = SqlOrmRuntime.SetParam(cmd, 1, "@dt", now, scale: 0, hasScale: true);
        SqlParameter pTime = SqlOrmRuntime.SetTypedParam(cmd, 2, "@tm", TimeSpan.FromMinutes(5), SqlDbType.Time, scale: 0, hasScale: true);

        // Assert
        Assert.AreEqual((byte)0, pDec.Scale);
        Assert.AreEqual((byte)0, pDt.Scale);
        Assert.AreEqual((byte)0, pTime.Scale);
    }

    /// <summary>驗證 SqlDynamicParameters 可自動推斷 sbyte、ushort、uint、ulong、Enum、ReadOnlyMemory&lt;byte&gt; 與 SqlTypes。</summary>
    [TestMethod]
    public void Given_UnsignedEnumMemoryAndSqlTypes_When_AddedToSqlDynamicParameters_Then_InfersSafeSqlTypes()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();
        dp.Add("pSByte", (sbyte)-7);
        dp.Add("pUShort", (ushort)50000);
        dp.Add("pUInt", 3_000_000_000u);
        dp.Add("pULong", 10_000_000_000UL);
        dp.Add("pEnum", SampleOrderStatus.Active);
        dp.Add("pMem", (ReadOnlyMemory<byte>)new byte[] { 7, 8, 9 });
        dp.Add("pSqlDec", new SqlDecimal(12.34m));
        dp.Add("pSqlStr", new SqlString("ok"));

        // Act
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.SmallInt, cmd.Parameters["@pSByte"].SqlDbType);
        Assert.AreEqual((short)-7, cmd.Parameters["@pSByte"].Value);
        Assert.AreEqual(SqlDbType.Int, cmd.Parameters["@pUShort"].SqlDbType);
        Assert.AreEqual(SqlDbType.BigInt, cmd.Parameters["@pUInt"].SqlDbType);
        Assert.AreEqual(SqlDbType.Decimal, cmd.Parameters["@pULong"].SqlDbType);
        Assert.AreEqual(SqlDbType.Int, cmd.Parameters["@pEnum"].SqlDbType);
        Assert.AreEqual(SqlDbType.VarBinary, cmd.Parameters["@pMem"].SqlDbType);
        Assert.AreEqual(SqlDbType.Decimal, cmd.Parameters["@pSqlDec"].SqlDbType);
        Assert.AreEqual(SqlDbType.NVarChar, cmd.Parameters["@pSqlStr"].SqlDbType);
    }

    /// <summary>驗證 CommandBehavior.KeyInfo 產生隱藏主鍵欄位時，OrmFastFieldCount 與 OrmFastGetName 僅回報可見欄位且透過 SqlOrmRowAccessor 正確取值。</summary>
    [TestMethod]
    public async Task Given_KeyInfoQueryWithHiddenKeyColumn_When_ReadingOrmFastMetadata_Then_ExposesOnlyVisibleColumns()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setup = new SqlCommand("CREATE TABLE #KeyInfoTest (Id INT PRIMARY KEY, Val INT NOT NULL); INSERT INTO #KeyInfoTest VALUES (1, 999);", conn))
        {
            await setup.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("SELECT Val FROM #KeyInfoTest", conn);

        // Act
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.KeyInfo);
        var accessor = new SqlOrmRowAccessor(reader);
        int rawFieldCount = reader.FieldCount;
        int fastFieldCount = accessor.FieldCount;
        string fastCol0 = accessor.GetName(0);
        bool hasRow = await reader.ReadAsync();
        bool hasVal = accessor.TryGetInt32(0, out int val);

        // Assert
        Assert.IsTrue(hasRow);
        Assert.AreEqual(2, rawFieldCount);
        Assert.AreEqual(1, fastFieldCount);
        Assert.AreEqual("Val", fastCol0);
        Assert.IsTrue(hasVal);
        Assert.AreEqual(999, val);
    }

    /// <summary>驗證 CommandBehavior.KeyInfo 含隱藏欄位時，透過 OrmFastGetName 存取超出可見欄位索引會拋出 IndexOutOfRangeException。</summary>
    [TestMethod]
    public async Task Given_KeyInfoQueryWithHiddenKeyColumn_When_AccessingHiddenOrdinalViaOrmFastGetName_Then_ThrowsIndexOutOfRangeException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setup = new SqlCommand("CREATE TABLE #KeyInfoTest2 (Id INT PRIMARY KEY, Val INT NOT NULL); INSERT INTO #KeyInfoTest2 VALUES (1, 999);", conn))
        {
            await setup.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("SELECT Val FROM #KeyInfoTest2", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.KeyInfo);

        // Act
        Action act = () => _ = reader.OrmFastGetName(1);

        // Assert
        Assert.ThrowsException<IndexOutOfRangeException>(act);
    }

    /// <summary>驗證 SqlUdtRegistry 拒絕跨 Schema 短名回退，並於多 Schema 同名時拒絕無歧義裸短名查詢。</summary>
    [TestMethod]
    public void Given_TwoSchemasWithSameUdtShortName_When_LookingUpCrossSchemaOrUnqualified_Then_ReturnsFalse()
    {
        // Arrange
        static SqlUdtRegistration MakeReg(Type t, string sqlName) => new(
            t, sqlName, t.AssemblyQualifiedName ?? t.FullName!, Format.UserDefined, 16, true, false,
            () => Activator.CreateInstance(t)!, (_, _) => { }, _ => Activator.CreateInstance(t)!, _ => 4);
        SqlUdtRegistry.Register(MakeReg(typeof(RegressionSchemaPointA), "geo.RegPoint"));
        SqlUdtRegistry.Register(MakeReg(typeof(RegressionSchemaPointB), "fin.RegPoint"));

        // Act
        bool exactGeo = SqlUdtRegistry.TryGetByName("geo.RegPoint", out SqlUdtRegistration? regGeo);
        bool exactFin = SqlUdtRegistry.TryGetByName("fin.RegPoint", out SqlUdtRegistration? regFin);
        bool crossSchema = SqlUdtRegistry.TryGetByName("sales.RegPoint", out _);
        bool ambiguousShort = SqlUdtRegistry.TryGetByName("RegPoint", out _);

        // Assert
        Assert.IsTrue(exactGeo);
        Assert.AreEqual(typeof(RegressionSchemaPointA), regGeo!.ClrType);
        Assert.IsTrue(exactFin);
        Assert.AreEqual(typeof(RegressionSchemaPointB), regFin!.ClrType);
        Assert.IsFalse(crossSchema);
        Assert.IsFalse(ambiguousShort);
    }

    /// <summary>驗證非泛型 SqlUdtRegistry.Register 覆寫既有型別時會同步失效泛型 Cache&lt;T&gt;。</summary>
    [TestMethod]
    public void Given_CachedGenericUdt_When_ReRegisteredViaNonGenericRegister_Then_GenericLookupReturnsUpdatedRegistration()
    {
        // Arrange
        var v1 = new SqlUdtRegistration(
            typeof(RegressionCacheInvalidationUdt), "dbo.CacheUdtV1", typeof(RegressionCacheInvalidationUdt).AssemblyQualifiedName!,
            Format.UserDefined, 16, true, false, () => default(RegressionCacheInvalidationUdt),
            (_, _) => { }, _ => default(RegressionCacheInvalidationUdt), _ => 4);
        var v2 = new SqlUdtRegistration(
            typeof(RegressionCacheInvalidationUdt), "dbo.CacheUdtV2", typeof(RegressionCacheInvalidationUdt).AssemblyQualifiedName!,
            Format.UserDefined, 32, true, false, () => default(RegressionCacheInvalidationUdt),
            (_, _) => { }, _ => default(RegressionCacheInvalidationUdt), _ => 8);
        SqlUdtRegistry.Register(v1);
        _ = SqlUdtRegistry.TryGet<RegressionCacheInvalidationUdt>(out _);

        // Act
        SqlUdtRegistry.Register(v2);
        bool found = SqlUdtRegistry.TryGet<RegressionCacheInvalidationUdt>(out SqlUdtRegistration? current);

        // Assert
        Assert.IsTrue(found);
        Assert.AreEqual("dbo.CacheUdtV2", current!.SqlName);
        Assert.AreEqual(32, current.MaxByteSize);
    }

    /// <summary>驗證空 IN 集合套用於 UNIQUEIDENTIFIER 欄位時使用型別中立子查詢（SELECT NULL WHERE 1=0）且於 SQL Server 無 Msg 206 錯誤。</summary>
    [TestMethod]
    public async Task Given_EmptyGuidInList_When_QueriedAgainstSqlServer_Then_ReturnsEmptyWithoutTypeClash()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST('00000000-0000-0000-0000-000000000001' AS UNIQUEIDENTIFIER) AS G WHERE CAST('00000000-0000-0000-0000-000000000001' AS UNIQUEIDENTIFIER) IN @Ids", conn);
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", Array.Empty<Guid>());

        // Act
        object? scalar = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.IsNull(scalar);
        StringAssert.Contains(cmd.CommandText, "SELECT NULL WHERE 1=0");
    }

    /// <summary>驗證 ExpandInClause 詞法掃描器正確跳過 [O'Brien]、"a'b" 識別字與巢狀區塊註解內的假單引號與佔位符。</summary>
    [TestMethod]
    public void Given_BracketedQuotedAndNestedCommentSql_When_ExpandInClauseCalled_Then_ExpandsOnlyRealPlaceholder()
    {
        // Arrange
        const string sql = "SELECT [O'Brien], \"a'b\" /* outer /* @Ids */ still comment */ FROM T WHERE Id IN @Ids";
        using var cmd = new SqlCommand(sql);

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 7, 8 });

        // Assert
        Assert.AreEqual(
            "SELECT [O'Brien], \"a'b\" /* outer /* @Ids */ still comment */ FROM T WHERE Id IN (@Ids_0, @Ids_1)",
            cmd.CommandText);
        Assert.AreEqual(2, cmd.Parameters.Count);
    }

    /// <summary>驗證 ExpandInClause 展開後超過 SQL Server 2100 參數上限時應立即拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_Over2100InValues_When_ExpandInClauseCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN @Ids");
        int[] values = new int[2101];

        // Act
        Action act = () => SqlOrmRuntime.ExpandInClause(cmd, "Ids", values);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證可複用 BinaryReader 遇截斷 UTF-8 多字節序列拋錯後，同執行緒後續讀取不會被殘留 Decoder 狀態污染。</summary>
    [TestMethod]
    public void Given_TruncatedUtf8OnReusableReader_When_NextUdtStringReadOnSameThread_Then_DecodesCleanlyWithoutPollution()
    {
        // Arrange
        byte[] badPayload = new byte[] { 0x05, 0xE4, 0xB8 }; // 宣告 5 bytes 但僅有半個 3-byte UTF-8 字元
        BinaryReader brBad = SqlUdtReusableCodecs.RentSpanReader(badPayload);
        try { _ = brBad.ReadString(); }
        catch (EndOfStreamException) { }
        finally { SqlUdtReusableCodecs.ReturnReader(brBad); }

        using var goodMs = new MemoryStream();
        using (var bw = new BinaryWriter(goodMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write("你好Morion");
        }
        byte[] goodPayload = goodMs.ToArray();

        // Act
        BinaryReader brGood = SqlUdtReusableCodecs.RentSpanReader(goodPayload);
        string decoded;
        try { decoded = brGood.ReadString(); }
        finally { SqlUdtReusableCodecs.ReturnReader(brGood); }

        // Assert
        Assert.AreEqual("你好Morion", decoded);
    }

    /// <summary>驗證使用者 UDT 誤呼叫 reader.Dispose() 或 writer.Dispose() 時，不會毒化同執行緒後續的 RentReader/RentWriter。</summary>
    [TestMethod]
    public void Given_UdtThatDisposesReaderAndWriter_When_NextCodecRentedOnSameThread_Then_WorksWithoutObjectDisposedException()
    {
        // Arrange
        var bad = new SelfDisposingTestUdt { Code = 123 };
        using var ms1 = new MemoryStream();
        BinaryWriter bw1 = SqlUdtReusableCodecs.RentWriter(ms1);
        try { SqlUdtReusableCodecs.WriteBinary(ref bad, bw1); }
        finally { SqlUdtReusableCodecs.ReturnWriter(bw1); }

        BinaryReader br1 = SqlUdtReusableCodecs.RentSpanReader(ms1.ToArray());
        try { SqlUdtReusableCodecs.ReadBinary(ref bad, br1); }
        finally { SqlUdtReusableCodecs.ReturnReader(br1); }

        // Act
        using var ms2 = new MemoryStream();
        BinaryWriter bw2 = SqlUdtReusableCodecs.RentWriter(ms2);
        try { bw2.Write(456); }
        finally { SqlUdtReusableCodecs.ReturnWriter(bw2); }

        BinaryReader br2 = SqlUdtReusableCodecs.RentSpanReader(ms2.ToArray());
        int readBack;
        try { readBack = br2.ReadInt32(); }
        finally { SqlUdtReusableCodecs.ReturnReader(br2); }

        // Assert
        Assert.AreEqual(456, readBack);
    }

    /// <summary>驗證 ReturnWriter 在故障串流上不會以 Flush 例外覆蓋原本寫入階段拋出的例外。</summary>
    [TestMethod]
    public void Given_FaultingStreamOnWriteAndFlush_When_WriteFailsAndReturnWriterRuns_Then_PreservesOriginalWriteException()
    {
        // Arrange
        using var faulting = new FaultingFlushStream();

        // Act
        Action act = () =>
        {
            BinaryWriter bw = SqlUdtReusableCodecs.RentWriter(faulting);
            try { bw.Write(12345); }
            finally { SqlUdtReusableCodecs.ReturnWriter(bw); }
        };

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual("Original write error.", ex.Message);
    }

    /// <summary>驗證 ReusableMemoryWriteStream 與 ReusableCountingStream 支援 CanSeek、Seek、覆寫定位與 SetLength 補零擴充。</summary>
    [TestMethod]
    public void Given_ReusableWriteAndCountingStreams_When_SeekingAndSettingLength_Then_UpdatesPositionLengthAndBufferAccurately()
    {
        // Arrange
        SqlUdtReusableCodecs.ReusableMemoryWriteStream ms = SqlUdtReusableCodecs.RentWriteStream(16);
        SqlUdtReusableCodecs.ReusableCountingStream cs = SqlUdtReusableCodecs.RentCountingStream();

        // Act
        byte[] result;
        long countLen;
        bool bothSeekable;
        try
        {
            bothSeekable = ms.CanSeek && cs.CanSeek;
            ms.Write(new byte[] { 1, 2, 3, 4 });
            ms.Seek(1, SeekOrigin.Begin);
            ms.WriteByte(99);
            ms.SetLength(6);
            result = ms.ToArray();

            cs.Write(new byte[] { 1, 2, 3, 4 });
            cs.Seek(1, SeekOrigin.Begin);
            cs.WriteByte(99);
            cs.SetLength(6);
            countLen = cs.Length;
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriteStream(ms);
            SqlUdtReusableCodecs.ReturnCountingStream(cs);
        }

        // Assert
        Assert.IsTrue(bothSeekable);
        CollectionAssert.AreEqual(new byte[] { 1, 99, 3, 4, 0, 0 }, result);
        Assert.AreEqual(6L, countLen);
    }

    /// <summary>驗證 SqlCommand 靜態 ORM 參數名稱快取具有嚴格上限，不會因動態參數名稱而無限制成長。</summary>
    [TestMethod]
    public void Given_ManyDistinctParameterNames_When_CachingOrmParamLists_Then_CacheCountRemainsStrictlyBounded()
    {
        // Arrange
        MethodInfo singleHelper = typeof(SqlCommand).GetMethod("TryCacheSingleFixedParamList", BindingFlags.Static | BindingFlags.NonPublic)!;
        FieldInfo cacheField = typeof(SqlCommand).GetField("s_singleFixedParamListCache", BindingFlags.Static | BindingFlags.NonPublic)!;
        var dict = (ConcurrentDictionary<(string, SqlDbType), string>)cacheField.GetValue(null)!;

        // Act
        for (int i = 0; i < 400; i++)
        {
            singleHelper.Invoke(null, new object[] { ($"@dyn_bound_test_{i}", SqlDbType.Int), $"@dyn_bound_test_{i} int" });
        }

        // Assert
        Assert.IsTrue(dict.Count <= 256, $"Expected cache count <= 256, got {dict.Count}.");
    }
}
