using System;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供測試 [SqlRowSource] 繼承屬性、Enum 映射、_hasCurrent 與 NULL 防呆之基底列型別。</summary>
public class AuditRowSourceBase
{
    public int BaseId { get; set; }
    public virtual string? BaseLabel { get; set; }
    public int IgnoredInDerived { get; set; }
}

/// <summary>供測試 [SqlRowSource] 繼承與各底層型別 Enum 映射之衍生列型別。</summary>
[SqlRowSource]
public sealed class AuditRowSourceDerived : AuditRowSourceBase
{
    [SqlColumnIgnore]
    public new int IgnoredInDerived { get; set; }
    public SampleOrderStatus IntStatus { get; set; }
    public HighBitUlongFlags BigFlags { get; set; }
    public HighBitUlongFlags? NullableFlags { get; set; }
    public byte[]? BinaryData { get; set; }
    public string? TextData { get; set; }
}

/// <summary>供測試 CHAR/NCHAR 尾端空白字串列舉透過 SourceGen 映射之 DTO。</summary>
[SqlMap]
public sealed class PaddedCharEnumDto
{
    public SampleOrderStatus Status { get; set; }
}

/// <summary>
/// 驗證 SourceGen 建構子預設值、Struct 建構子選擇、CHAR/NCHAR 列舉修剪、巢狀 UDT、Format.Native 自動大小與 SqlRowSourceGenerator 修復之回歸測試。
/// </summary>
[TestClass]
public sealed class SourceGenAuditRegressionTests
{
    private static readonly Assembly s_sourceGenAssembly =
        Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll"));

    private static (Compilation Output, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources)
        RunGenerator(string generatorTypeFullName, params string[] sources)
    {
        var parseOpts = new CSharpParseOptions(LanguageVersion.Latest);
        SyntaxTree[] trees = sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, parseOpts, path: $"AuditGen_{i}.cs")).ToArray();

        var refs = new System.Collections.Generic.List<MetadataReference>();
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            foreach (string p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = Path.GetFileNameWithoutExtension(p);
                if ((name.StartsWith("System.", StringComparison.Ordinal) || name is "mscorlib" or "netstandard" or "Microsoft.CSharp") && seen.Add(name))
                {
                    refs.Add(MetadataReference.CreateFromFile(p));
                }
            }
        }
        refs.Add(MetadataReference.CreateFromFile(typeof(SqlConnection).Assembly.Location));

        var comp = CSharpCompilation.Create(
            "SourceGenAuditTestAsm",
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var gen = (IIncrementalGenerator)Activator.CreateInstance(s_sourceGenAssembly.GetType(generatorTypeFullName, throwOnError: true)!)!;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { gen.AsSourceGenerator() }, parseOptions: parseOpts);
        driver = driver.RunGeneratorsAndUpdateCompilation(comp, out Compilation outComp, out ImmutableArray<Diagnostic> genDiags);
        ImmutableArray<GeneratedSourceResult> generated = driver.GetRunResult().Results.SelectMany(static r => r.GeneratedSources).ToImmutableArray();
        return (outComp, genDiags, generated);
    }

    #region OrmTypeAnalyzer 預設值與 Struct 建構子（H15, M7）

    /// <summary>驗證建構子含可空列舉非 null 預設值、負數列舉預設值與窄整數預設值時，ORM SourceGen 產碼零錯誤編譯。</summary>
    [TestMethod]
    public void Given_CtorWithNullableNegativeEnumAndNarrowIntDefaults_When_GeneratedByOrmGenerator_Then_CompilesWithZeroErrors()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public enum SignedMode { Unknown = -1, Ready = 1 }

            public sealed class DefaultValueDto
            {
                public SignedMode? OptMode { get; }
                public SignedMode Mode { get; }
                public byte B { get; }
                public sbyte Sb { get; }
                public short Sh { get; }
                public ushort Us { get; }

                public DefaultValueDto(
                    SignedMode? optMode = SignedMode.Ready,
                    SignedMode mode = SignedMode.Unknown,
                    byte b = 5,
                    sbyte sb = -2,
                    short sh = -10,
                    ushort us = 20)
                {
                    OptMode = optMode;
                    Mode = mode;
                    B = b;
                    Sb = sb;
                    Sh = sh;
                    Us = us;
                }
            }

            public static class Repo
            {
                public static Task<List<DefaultValueDto>> LoadAsync(SqlConnection conn)
                    => conn.QueryAsync<DefaultValueDto>("SELECT 1");
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors));
    }

    /// <summary>驗證具有不可存取之顯式無參數建構子與公開參數建構子之 struct，ORM 產生器應改選公開參數建構子且產出碼零編譯錯誤。</summary>
    [TestMethod]
    public void Given_StructWithPrivateParameterlessCtorAndPublicParameterizedCtor_When_Generated_Then_UsesParameterizedCtorWithoutGeneratedErrors()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public struct GuardedStruct
            {
                public int Id { get; set; }
                private GuardedStruct() { Id = -1; }
                public GuardedStruct(int id) { Id = id; }
            }

            public static class Repo
            {
                public static Task<List<GuardedStruct>> LoadAsync(SqlConnection conn)
                    => conn.QueryAsync<GuardedStruct>("SELECT 1 AS Id");
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> generated) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        Diagnostic[] generatedErrors = output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error &&
                        d.Location.SourceTree is not null &&
                        d.Location.SourceTree.FilePath.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string allGenerated = string.Join(Environment.NewLine, generated.Select(static g => g.SourceText.ToString()));

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, generatedErrors.Length, string.Join(Environment.NewLine, generatedErrors));
        StringAssert.Contains(allGenerated, "new global::Sample.GuardedStruct(");
        Assert.IsFalse(allGenerated.Contains("new global::Sample.GuardedStruct()", StringComparison.Ordinal));
    }

    /// <summary>驗證僅有 private 無參數建構子且無公開參數建構子之 struct，ORM 產生器應回報診斷錯誤而非產出無法編譯的 new S()。</summary>
    [TestMethod]
    public void Given_StructWithOnlyPrivateParameterlessCtor_When_Generated_Then_ReportsDiagnosticError()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public struct InaccessibleCtorStruct
            {
                public int Id { get; set; }
                private InaccessibleCtorStruct() { Id = 0; }
            }

            public static class Repo
            {
                public static Task<List<InaccessibleCtorStruct>> LoadAsync(SqlConnection conn)
                    => conn.QueryAsync<InaccessibleCtorStruct>("SELECT 1 AS Id");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Assert.IsTrue(genDiags.Any(d => d.Id == "MSQL005" && d.Severity == DiagnosticSeverity.Error));
    }

    /// <summary>驗證混有 get-only 建構子屬性與可寫屬性之 struct，ORM 產生器應呼叫參數建構子並同時指派可寫屬性。</summary>
    [TestMethod]
    public void Given_MixedReadOnlyAndWritableStruct_When_Generated_Then_CallsParameterizedCtorAndSetsWritableMember()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public struct MixedStruct
            {
                public int Id { get; }
                public string? Name { get; set; }
                public MixedStruct(int id) { Id = id; Name = null; }
            }

            public static class Repo
            {
                public static Task<List<MixedStruct>> LoadAsync(SqlConnection conn)
                    => conn.QueryAsync<MixedStruct>("SELECT 1 AS Id, N'A' AS Name");
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            OrmSourceGeneratorTests.RunOrmGenerator(source);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        string allCode = string.Join("\n", sources.Select(s => s.SourceText.ToString()));

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors));
        StringAssert.Contains(allCode, "new global::Sample.MixedStruct((");
        StringAssert.Contains(allCode, "__obj.Name =");
    }

    /// <summary>驗證 SQL Server 固定寬度 CHAR(16) 欄位帶尾端空白之列舉字串可由 SourceGen 映射器正確修剪並解析。</summary>
    [TestMethod]
    public async Task Given_FixedWidthCharEnumColumnWithTrailingSpaces_When_QueriedViaSourceGenOrm_Then_TrimsAndParsesEnum()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        PaddedCharEnumDto row = await conn.QuerySingleAsync<PaddedCharEnumDto>("SELECT CAST('Active' AS CHAR(16)) AS Status");

        // Assert
        Assert.AreEqual(SampleOrderStatus.Active, row.Status);
    }

    #endregion

    #region SqlUdtGenerator 巢狀型別與 Format.Native 預設大小（H15, M6）

    /// <summary>驗證不同外層類別下的同名巢狀 UDT 會產生不衝突的 SafeName 與正確含 '+' 的 AQN 並零錯誤編譯。</summary>
    [TestMethod]
    public void Given_TwoNestedUdtsWithSameInnerName_When_GeneratedBySqlUdtGenerator_Then_ProducesUniqueNamesAndOuterPlusInnerAqn()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            public static class OuterA
            {
                [SqlUdt(SqlName = "geo.PointA", Format = Format.Native)]
                public struct Point { public int X; public int Y; }
            }

            public static class OuterB
            {
                [SqlUdt(SqlName = "geo.PointB", Format = Format.Native)]
                public struct Point { public double Lat; public double Lon; }
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", source);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        string text = sources.Single().SourceText.ToString();

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors));
        StringAssert.Contains(text, "Sample.OuterA+Point, ");
        StringAssert.Contains(text, "Sample.OuterB+Point, ");
        StringAssert.Contains(text, "(global::Microsoft.SqlServer.Server.Format)1, 8,");
        StringAssert.Contains(text, "(global::Microsoft.SqlServer.Server.Format)1, 16,");
    }

    #endregion

    #region SqlRowSourceGenerator 繼承、Enum 映射、_hasCurrent 與 NULL 防呆（H15）

    /// <summary>驗證衍生 [SqlRowSource] 類別包含繼承自基底類別之屬性且尊重衍生類 [SqlColumnIgnore]。</summary>
    [TestMethod]
    public void Given_DerivedSqlRowSource_When_InspectingColumns_Then_IncludesBasePropertiesAndHonorsDerivedIgnore()
    {
        // Arrange
        var rows = new[]
        {
            new AuditRowSourceDerived
            {
                BaseId = 7,
                BaseLabel = "parent-label",
                IntStatus = SampleOrderStatus.Completed,
                BigFlags = HighBitUlongFlags.HighBit,
                NullableFlags = null,
                BinaryData = new byte[] { 1, 2 },
                TextData = "abc"
            }
        };

        // Act
        using DbDataReader reader = rows.ToSqlDataReader();
        Assert.IsTrue(reader.Read());

        // Assert
        Assert.AreEqual(7, reader.FieldCount);
        Assert.AreEqual("BaseId", reader.GetName(0));
        Assert.AreEqual(7, reader.GetInt32(0));
        Assert.AreEqual("BaseLabel", reader.GetName(1));
        Assert.AreEqual("parent-label", reader.GetString(1));
        Assert.ThrowsException<IndexOutOfRangeException>(() => reader.GetOrdinal("IgnoredInDerived"));
    }

    /// <summary>驗證 [SqlRowSource] 將一般 int 列舉與 ulong 列舉映射至數值 SQL 型別而非 Variant，並正確回傳數值。</summary>
    [TestMethod]
    public void Given_EnumColumnsInSqlRowSource_When_ReadingMetadataAndValues_Then_MapsToNumericSqlTypesWithoutVariant()
    {
        // Arrange
        var rows = new[]
        {
            new AuditRowSourceDerived
            {
                BaseId = 1,
                IntStatus = SampleOrderStatus.Completed,
                BigFlags = HighBitUlongFlags.HighBit,
                NullableFlags = HighBitUlongFlags.AllBits
            }
        };

        // Act
        using DbDataReader reader = rows.ToSqlDataReader();
        var typed = (ISqlTypedRowSource)reader;
        Assert.IsTrue(reader.Read());
        int statusOrd = reader.GetOrdinal("IntStatus");
        int bigOrd = reader.GetOrdinal("BigFlags");
        int nullOrd = reader.GetOrdinal("NullableFlags");

        // Assert
        Assert.AreEqual(SqlDbType.Int, typed.GetColumnSqlDbType(statusOrd));
        Assert.AreEqual(typeof(int), reader.GetFieldType(statusOrd));
        Assert.AreEqual(2, reader.GetInt32(statusOrd));
        Assert.AreEqual(2, reader.GetValue(statusOrd));

        Assert.AreEqual(SqlDbType.Decimal, typed.GetColumnSqlDbType(bigOrd));
        Assert.AreEqual(typeof(decimal), reader.GetFieldType(bigOrd));
        Assert.AreEqual((decimal)HighBitUlongFlags.HighBit, reader.GetDecimal(bigOrd));
        Assert.AreEqual((decimal)HighBitUlongFlags.AllBits, reader.GetDecimal(nullOrd));
    }

    /// <summary>驗證 [SqlRowSource] 產生之強型別 Getter 在尚未呼叫 Read() 前應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_RowSourceReaderBeforeRead_When_CallingTypedGetters_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var rows = new[] { new AuditRowSourceDerived { BaseId = 99, TextData = "x" } };
        using DbDataReader reader = rows.ToSqlDataReader();

        // Act
        Action getIntAct = () => _ = reader.GetInt32(0);
        Action getStrAct = () => _ = reader.GetString(1);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(getIntAct);
        Assert.ThrowsException<InvalidOperationException>(getStrAct);
    }

    /// <summary>驗證 [SqlRowSource] 之 GetBytes 與 GetChars 遇到 NULL 欄位時拋出 SqlNullValueException 而非 NRE。</summary>
    [TestMethod]
    public void Given_RowSourceWithNullBinaryAndText_When_CallingGetBytesAndGetChars_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        var rows = new[] { new AuditRowSourceDerived { BaseId = 1, BinaryData = null, TextData = null } };
        using DbDataReader reader = rows.ToSqlDataReader();
        Assert.IsTrue(reader.Read());
        int binOrd = reader.GetOrdinal("BinaryData");
        int txtOrd = reader.GetOrdinal("TextData");

        // Act
        Action getBytesAct = () => _ = reader.GetBytes(binOrd, 0, null, 0, 0);
        Action getCharsAct = () => _ = reader.GetChars(txtOrd, 0, null, 0, 0);

        // Assert
        Assert.ThrowsException<SqlNullValueException>(getBytesAct);
        Assert.ThrowsException<SqlNullValueException>(getCharsAct);
    }

    #endregion
}
