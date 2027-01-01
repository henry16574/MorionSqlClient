using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>測試併發 UDT 註冊與撕裂讀取防禦之佔位結構。</summary>
public struct ConcurrentRegistryUdt
{
    public int Value;
}

/// <summary>測試非攔截泛型查詢已註冊 UDT 之標記型別。</summary>
public struct UninterceptedScalarUdt
{
    public int Code;
}

/// <summary>測試 DateOnly 與 TimeOnly 欄位作為 TVP / DataReader 之資料列。</summary>
[SqlRowSource]
public sealed class TemporalScheduleRow
{
    public DateOnly Day { get; set; }
    public TimeOnly At { get; set; }
}

/// <summary>
/// 驗證第二輪審查修復之 ORM 執行期、UDT 註冊表原子性／括號分段解析與 SourceGen 產生器回歸測試。
/// </summary>
[TestClass]
public sealed class UdtConcurrencyTvpScheduleAndMapperTests
{
    private static SqlUdtRegistration<T> CreateTypedUdt<T>(string sqlName) where T : struct
    {
        var untyped = new SqlUdtRegistration(
            typeof(T), sqlName, typeof(T).AssemblyQualifiedName ?? typeof(T).Name,
            Format.UserDefined, 64, false, false,
            static () => default(T),
            static (_, _) => { },
            static _ => default(T),
            static _ => 4);
        return new SqlUdtRegistration<T>(
            untyped,
            static () => default(T),
            static (Stream _, in T _) => { },
            static _ => default(T),
            static (in T _) => 4,
            static _ => default(T),
            static (in T _, global::System.Span<byte> _, out int written) => { written = 0; return true; });
    }

    #region UDT 註冊表原子更新與括號分段解析（H9, M11）

    /// <summary>驗證併發以不同 SqlUdtRegistration 實例更新同一型別時，TryGetTyped 不會讀到撕裂配對而回傳 false。</summary>
    [TestMethod]
    public void Given_DistinctTypedRegistrationsSwappedConcurrently_When_LookingUpTyped_Then_NeverReturnsFalse()
    {
        // Arrange
        var regA = CreateTypedUdt<ConcurrentRegistryUdt>("dbo.Round2Concurrent");
        var regB = CreateTypedUdt<ConcurrentRegistryUdt>("dbo.Round2Concurrent");
        SqlUdtRegistry.Register(regA);
        int missCount = 0;

        // Act
        Parallel.Invoke(
            () =>
            {
                for (int i = 0; i < 3000; i++)
                {
                    SqlUdtRegistry.Register((i & 1) == 0 ? regA : regB);
                }
            },
            () =>
            {
                for (int i = 0; i < 6000; i++)
                {
                    if (!SqlUdtRegistry.TryGetTyped<ConcurrentRegistryUdt>(out SqlUdtRegistration<ConcurrentRegistryUdt>? found) || found is null)
                    {
                        Interlocked.Increment(ref missCount);
                    }
                }
            });

        // Assert
        Assert.AreEqual(0, missCount);
    }

    /// <summary>驗證含點號之括號識別字 [dbo].[Geo.Point] 不會與其他 schema 之 sales.[Geo.Point] 發生跨 schema 誤配。</summary>
    [TestMethod]
    public void Given_BracketedDottedSqlUdtName_When_QueriedWithDifferentSchema_Then_DoesNotCrossMatch()
    {
        // Arrange
        var reg = CreateTypedUdt<UninterceptedScalarUdt>("[dbo].[Geo.Point]");
        SqlUdtRegistry.Register(reg);

        // Act
        bool exactMatch = SqlUdtRegistry.TryGetByName("[AppDb].[dbo].[Geo.Point]", out SqlUdtRegistration? exact);
        bool wrongSchema = SqlUdtRegistry.TryGetByName("sales.[Geo.Point]", out _);

        // Assert
        Assert.IsTrue(exactMatch);
        Assert.AreSame(reg.Untyped, exact);
        Assert.IsFalse(wrongSchema);
    }

    #endregion

    #region ORM 執行期邊界修復（H10, H11, M5, M6, M7, M8, M9, M10）

    /// <summary>驗證 SqlOrmRuntime.ConvertScalar&lt;SqlXml&gt; 可正確解析 SQL Server 多根節點與純文字 XML 片段。</summary>
    [TestMethod]
    public void Given_XmlFragmentStrings_When_ConvertingToSqlXml_Then_ParsesWithoutXmlException()
    {
        // Arrange
        const string multiRoot = "<a/><b/>";
        const string plainText = "plain";
        const string empty = "";

        // Act
        SqlXml r1 = SqlOrmRuntime.ConvertScalar<SqlXml>(multiRoot);
        SqlXml r2 = SqlOrmRuntime.ConvertScalar<SqlXml>(plainText);
        SqlXml r3 = SqlOrmRuntime.ConvertScalar<SqlXml>(empty);

        // Assert
        Assert.AreEqual("<a /><b />", r1.Value);
        Assert.AreEqual("plain", r2.Value);
        Assert.AreEqual(string.Empty, r3.Value);
    }

    /// <summary>驗證 ConvertScalar&lt;SqlVector&lt;float&gt;?&gt; 遇 IsNull=true 之伺服器空向量時回傳 null 而非 HasValue=true。</summary>
    [TestMethod]
    public void Given_NullSqlVectorStruct_When_ConvertingToNullableSqlVector_Then_ReturnsNull()
    {
        // Arrange
        object nullVec = SqlVector<float>.CreateNull(3);

        // Act
        SqlVector<float>? nullableResult = SqlOrmRuntime.ConvertScalar<SqlVector<float>?>(nullVec);
        SqlVector<float> nonNullResult = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(nullVec);

        // Assert
        Assert.IsFalse(nullableResult.HasValue);
        Assert.IsTrue(nonNullResult.IsNull);
        Assert.AreEqual(3, nonNullResult.Length);
    }

    /// <summary>驗證 SqlOrmRuntime.IsKnownScalarType 對已註冊 UDT 回傳 true。</summary>
    [TestMethod]
    public void Given_RegisteredUdtType_When_CheckingIsKnownScalarType_Then_ReturnsTrue()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateTypedUdt<UninterceptedScalarUdt>("[dbo].[Geo.Point]"));

        // Act
        bool isKnown = SqlOrmRuntime.IsKnownScalarType<UninterceptedScalarUdt>();

        // Assert
        Assert.IsTrue(isKnown);
    }

    /// <summary>驗證 SqlGridReader.AdvanceToNextResultAsync 遇預取消 Token 時不會提前清除 _firstResultPending 而跳過第 1 結果集。</summary>
    [TestMethod]
    public async Task Given_PreCanceledTokenOnFirstGridRead_When_RetriedWithValidToken_Then_PreservesFirstResultSet()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 100; SELECT 200;");
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        // Act
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => grid.ReadAsync<int>(canceledCts.Token));
        List<int> firstSet = await grid.ReadAsync<int>(CancellationToken.None);
        List<int> secondSet = await grid.ReadAsync<int>(CancellationToken.None);

        // Assert
        CollectionAssert.AreEqual(new[] { 100 }, firstSet);
        CollectionAssert.AreEqual(new[] { 200 }, secondSet);
    }

    /// <summary>驗證 QueryUnbufferedAsync 在指令執行失敗時不會於 DisposeAsync 中呼叫 _readBack 覆寫既有輸出參數。</summary>
    [TestMethod]
    public async Task Given_FailedUnbufferedQueryWithDynamicOutput_When_Disposed_Then_PreservesExistingOutputValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var dp = new SqlDynamicParameters();
        dp.Add("@out", 777, SqlDbType.Int, ParameterDirection.Output);

        // Act
        try
        {
            await foreach (int _ in conn.QueryUnbufferedAsync<int>("SELECT 1/0; SET @out = 999;", dp))
            {
            }
        }
        catch (SqlException)
        {
        }

        // Assert
        Assert.AreEqual(777, dp.Get<int>("@out"));
    }

    /// <summary>驗證 QueryEachAsync 在單一封包緩衝資料列之回呼內取消 CancellationToken 時立即停止迭代。</summary>
    [TestMethod]
    public async Task Given_BufferedRowsInQueryEachAsync_When_CanceledInsideCallback_Then_StopsImmediately()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        int visited = 0;

        // Act
        Func<Task> act = async () => await conn.QueryEachAsync<int>(
            "SELECT TOP (100) number FROM master.dbo.spt_values WHERE type = 'P' ORDER BY number",
            row =>
            {
                visited++;
                if (visited == 5) cts.Cancel();
            },
            cancellationToken: cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(act);
        Assert.AreEqual(5, visited);
    }

    #endregion

    #region SqlRowSource DateOnly/TimeOnly 與 Close 清理（C12, M14）

    /// <summary>驗證 [SqlRowSource] 含 DateOnly 與 TimeOnly 欄位時可呼叫 GetDateTime / GetTimeSpanDirect 且 Close() 後禁止再讀取。</summary>
    [TestMethod]
    public void Given_RowSourceWithDateOnlyAndTimeOnly_When_ReadingAndClosing_Then_ConvertsProperlyAndBlocksReadsAfterClose()
    {
        // Arrange
        var rows = new[] { new TemporalScheduleRow { Day = new DateOnly(2026, 5, 1), At = new TimeOnly(9, 30, 15) } };
        using var reader = new TemporalScheduleRowDataReader(rows);
        Assert.IsTrue(reader.Read());

        // Act
        DateTime dt = reader.GetDateTime(0);
        TimeSpan ts = ((ISqlTypedRowSource)reader).GetTimeSpanDirect(1);
        reader.Close();
        Action readAfterClose = () => _ = reader.GetDateTime(0);

        // Assert
        Assert.AreEqual(new DateTime(2026, 5, 1, 0, 0, 0), dt);
        Assert.AreEqual(new TimeSpan(9, 30, 15), ts);
        Assert.ThrowsException<InvalidOperationException>(readAfterClose);
    }

    #endregion

    #region SourceGen C10–C14, H12–H18, M12–M18

    /// <summary>驗證 Format.Native UDT 內含 BCL struct (DateTime) 時應於編譯期回報 MSQL001 而非產出 _dummyPrimitive UnsafeAccessor。</summary>
    [TestMethod]
    public void Given_NativeUdtWithBclDateTimeField_When_Generated_Then_ReportsDiagnosticError()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.SqlServer.Server;
            namespace Sample;
            [SqlUserDefinedType(Format.Native)]
            public struct BadStampUdt { public DateTime CreatedAt; }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(diags.Any(d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
    }

    /// <summary>驗證 Format.UserDefined UDT 具未滿足之 required 成員時應回報 MSQL001。</summary>
    [TestMethod]
    public void Given_UserDefinedUdtWithRequiredMember_When_Generated_Then_ReportsDiagnosticError()
    {
        // Arrange
        const string source = """
            using System.IO;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace Sample;
            [SqlUdt(Format = Format.UserDefined)]
            public sealed class ReqUdt : IBinarySerialize
            {
                public required int V { get; set; }
                public void Read(BinaryReader r) => V = r.ReadInt32();
                public void Write(BinaryWriter w) => w.Write(V);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(diags.Any(d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
    }

    /// <summary>驗證 8 欄以上 ValueTuple 參數應綁定 p.Item8 而非重複使用 p.Item1。</summary>
    [TestMethod]
    public void Given_EightElementValueTupleParam_When_Generated_Then_BindsItem8AndCompiles()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            public static class Repo
            {
                public static int Run(SqlConnection conn)
                    => conn.Execute("SELECT @a,@b,@c,@d,@e,@f,@g,@h", (a: 1, b: 2, c: 3, d: 4, e: 5, f: 6, g: 7, h: new[] { 10, 20 }));
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> generated) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        string interceptor = string.Join(Environment.NewLine, generated.Select(static g => g.SourceText.ToString()));
        Diagnostic[] errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors));
        StringAssert.Contains(interceptor, "p.Item8");
    }

    /// <summary>驗證 Nullable&lt;TStruct&gt;、Nullable&lt;ValueTuple&gt; 與 object 查詢結果皆可正確產生並零錯誤編譯。</summary>
    [TestMethod]
    public void Given_NullableStructTupleAndObjectQueries_When_Generated_Then_CompilesCleanly()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            public struct PointDto { public int X { get; set; } public int Y { get; set; } }
            public static class Repo
            {
                public static PointDto? P(SqlConnection c) => c.QueryFirstOrDefault<PointDto?>("SELECT 1 AS X, 2 AS Y");
                public static (int Id, string Name)? T(SqlConnection c) => c.QueryFirstOrDefault<(int Id, string Name)?>("SELECT 1, 'a'");
                public static List<object> O(SqlConnection c) => c.Query<object>("SELECT 42");
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> generated) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        string interceptor = string.Join(Environment.NewLine, generated.Select(static g => g.SourceText.ToString()));
        Diagnostic[] errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors));
        Assert.IsFalse(interceptor.Contains("new global::Sample.PointDto?()", StringComparison.Ordinal));
        StringAssert.Contains(interceptor, "GetValue(0)");
    }

    /// <summary>驗證衍生類別 new 遮蔽無效成員、override 繼承特性、[Flags] 字串列舉、ImmutableArray? 與內層 [MorionSqlAot(true)] 皆可正確產碼與編譯。</summary>
    [TestMethod]
    public void Given_InheritanceFlagsNullableEnumerableAndNestedAotOverride_When_Generated_Then_CompilesWithZeroErrors()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            [Flags] public enum Perms { None = 0, Read = 1, Write = 2 }
            public class BaseDto { [SqlColumn("user_id")] public virtual int Id { get; set; } public int Hidden { get; set; } }
            public sealed class DerivedDto : BaseDto { public override int Id { get; set; } public new string Hidden { get; } = ""; }
            public sealed class NullableDefDto(int? count = 5, string sep = "\u2028") { public int? Count { get; } = count; public string Sep { get; } = sep; }
            public sealed class FilterParam { public ImmutableArray<int>? Ids { get; set; } }
            [MorionSqlAot(false)]
            public static class Outer
            {
                [MorionSqlAot(true)]
                public static List<DerivedDto> Load(SqlConnection c) => c.Query<DerivedDto>("SELECT 1 AS user_id");
                [MorionSqlAot(true)]
                public static Perms ReadPerms(SqlConnection c) => c.ExecuteScalar<Perms>("SELECT N'Read, Write'");
                [MorionSqlAot(true)]
                public static NullableDefDto ReadDef(SqlConnection c) => c.QuerySingle<NullableDefDto>("SELECT NULL AS count");
                [MorionSqlAot(true)]
                public static List<int> Filter(SqlConnection c, FilterParam p) => c.Query<int>("SELECT 1 WHERE 1 IN @Ids", p);
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> generated) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        string interceptor = string.Join(Environment.NewLine, generated.Select(static g => g.SourceText.ToString()));
        Diagnostic[] errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors));
        StringAssert.Contains(interceptor, "\"user_id\"");
        StringAssert.Contains(interceptor, "TryParseFlags_");
        StringAssert.Contains(interceptor, "\\u2028");
        StringAssert.Contains(interceptor, "p.Ids.HasValue");
    }

    /// <summary>驗證直接將 List&lt;int&gt; 作為 param 傳入時應回報 MSQL004。</summary>
    [TestMethod]
    public void Given_ListPassedDirectlyAsParam_When_Generated_Then_ReportsMsql004()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            public static class Repo
            {
                public static int Bad(SqlConnection c) => c.Execute("SELECT 1", new List<int> { 1, 2 });
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Assert.IsTrue(genDiags.Any(d => d.Id == "MSQL004" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證 A.B.C 與 A_B.C 同名扁平化碰撞下 UDT 與 RowSource 產生器皆可產出不衝突 HintName 與識別字並零錯誤編譯。</summary>
    [TestMethod]
    public void Given_FlattenedNameCollidingNamespaces_When_GeneratingUdtAndRowSource_Then_NoCollisionAndZeroErrors()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace A.B
            {
                [SqlUserDefinedType(Format.Native)] public struct C { public int X; }
                [SqlRowSource] public sealed class R { public int X { get; set; } }
            }
            namespace A_B
            {
                [SqlUserDefinedType(Format.Native)] public struct C { public int X; }
                [SqlRowSource] public sealed class R { public int X { get; set; } }
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);
        Diagnostic[] errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors));
    }

    #endregion
}
