using System;
using System.Collections.Immutable;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>驗證拆分 partial [SqlRowSource] 宣告與 TimeOnly/關鍵字成員之執行期測試列型別（第一部分）。</summary>
[SqlRowSource]
public sealed partial class SplitKeywordAndTimeRow
{
    public int @class { get; set; }
    public string @event { get; set; } = string.Empty;
    public TimeOnly OpenTime { get; set; }
    public TimeOnly? CloseTime { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();
}

/// <summary>拆分 partial [SqlRowSource] 宣告（第二部分）。</summary>
public sealed partial class SplitKeywordAndTimeRow
{
    public string? Note { get; set; }
}

/// <summary>
/// 驗證 Roslyn Source Generator 在 <c>SqlUdtGenerator</c>、<c>SqlRowSourceGenerator</c>、
/// <c>OrmParameterEmitter</c>、<c>OrmTypeAnalyzer</c> 與 <c>ConnectionStringKeywordGenerator</c> 之所有邊界修復。
/// </summary>
[TestClass]
public sealed class SourceGenEdgeCasesRegressionTests
{
    private static readonly Assembly s_sourceGenAssembly =
        Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll"));

    private static (Compilation Output, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources)
        RunSpecificGenerator(string generatorTypeFullName, params string[] sources)
    {
        var parseOpts = new CSharpParseOptions(LanguageVersion.Latest);
        SyntaxTree[] trees = sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, parseOpts, path: $"Input_{i}.cs")).ToArray();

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
            "SourceGenEdgeTestAsm",
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var gen = (IIncrementalGenerator)Activator.CreateInstance(s_sourceGenAssembly.GetType(generatorTypeFullName, throwOnError: true)!)!;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { gen.AsSourceGenerator() }, parseOptions: parseOpts);
        driver = driver.RunGeneratorsAndUpdateCompilation(comp, out Compilation outComp, out ImmutableArray<Diagnostic> genDiags);
        ImmutableArray<GeneratedSourceResult> generated = driver.GetRunResult().Results.SelectMany(static r => r.GeneratedSources).ToImmutableArray();
        return (outComp, genDiags, generated);
    }

    /// <summary>驗證 Format.Native 唯讀結構含 readonly 欄位、自動屬性、私有欄位與關鍵字名稱時可零錯誤編譯並產生 BigEndian 與 UnsafeAccessor。</summary>
    [TestMethod]
    public void Given_ReadonlyAndKeywordNativeUdt_When_GeneratedBySqlUdtGenerator_Then_CompilesCleanlyWithBigEndianAndUnsafeAccessor()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;

            namespace Sample;

            [SqlUserDefinedType(Format.Native, Name = "dbo.KeywordNative")]
            public readonly struct KeywordNative
            {
                public readonly int @class;
                public double Score { get; }
                private readonly short _tag;
                public KeywordNative(int c, double s, short t) { @class = c; Score = s; _tag = t; }
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSpecificGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", source);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        string text = sources.Single().SourceText.ToString();

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors.Select(e => e.ToString())));
        StringAssert.Contains(text, "UnsafeAccessorKind.Field");
        StringAssert.Contains(text, "WriteUInt32BigEndian");
        StringAssert.Contains(text, "WriteNativeDouble");
    }

    /// <summary>驗證 file-local UDT 應被 SqlUdtGenerator 以 MSQL001 錯誤攔截，避免產生無法存取的程式碼。</summary>
    [TestMethod]
    public void Given_FileLocalNativeUdt_When_GeneratedBySqlUdtGenerator_Then_ReportsMsql001Error()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;

            namespace Sample;

            [SqlUserDefinedType(Format.Native)]
            file struct HiddenLocalUdt
            {
                public int X;
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) =
            RunSpecificGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", source);

        // Assert
        Assert.AreEqual(1, genDiags.Length);
        Assert.AreEqual("MSQL001", genDiags[0].Id);
        Assert.AreEqual(DiagnosticSeverity.Error, genDiags[0].Severity);
    }

    /// <summary>驗證 Format.Native UDT 含有私有 string 或 enum 不支援欄位時應回報 MSQL001 而非靜默忽略。</summary>
    [TestMethod]
    public void Given_NativeUdtWithPrivateUnsupportedField_When_GeneratedBySqlUdtGenerator_Then_ReportsMsql001Error()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;

            namespace Sample;

            public enum Kind { A = 1 }

            [SqlUserDefinedType(Format.Native)]
            public struct BadNativeUdt
            {
                public int X;
                private Kind _k;
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) =
            RunSpecificGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", source);

        // Assert
        Assert.AreEqual(1, genDiags.Length);
        Assert.AreEqual("MSQL001", genDiags[0].Id);
        Assert.AreEqual(DiagnosticSeverity.Error, genDiags[0].Severity);
    }

    /// <summary>驗證拆分在多份檔案的 partial [SqlRowSource] 型別即使重複標註特性也只會產生一份檔案而不拋出重複 HintName 例外。</summary>
    [TestMethod]
    public void Given_SplitPartialSqlRowSourceWithDuplicateAttr_When_Generated_Then_DeduplicatesHintWithoutThrowing()
    {
        // Arrange
        const string part1 = """
            using System;
            using Morion.SqlClient;
            namespace Sample;
            [SqlRowSource]
            public sealed partial class DualPartRow { public int @class { get; set; } public TimeOnly At { get; set; } }
            """;
        const string part2 = """
            using Morion.SqlClient;
            namespace Sample;
            [SqlRowSource]
            public sealed partial class DualPartRow { public string @event { get; set; } = ""; }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSpecificGenerator("Morion.SqlClient.SourceGen.SqlRowSourceGenerator", part1, part2);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(1, sources.Length);
    }

    /// <summary>驗證含關鍵字屬性與 TimeOnly 的拆分 partial [SqlRowSource] 型別可零錯誤編譯。</summary>
    [TestMethod]
    public void Given_SplitPartialSqlRowSourceWithKeywords_When_Generated_Then_CompilesCleanly()
    {
        // Arrange
        const string part1 = """
            using System;
            using Morion.SqlClient;
            namespace Sample;
            [SqlRowSource]
            public sealed partial class CleanDualPartRow { public int @class { get; set; } public TimeOnly At { get; set; } }
            """;
        const string part2 = """
            namespace Sample;
            public sealed partial class CleanDualPartRow { public string @event { get; set; } = ""; }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSpecificGenerator("Morion.SqlClient.SourceGen.SqlRowSourceGenerator", part1, part2);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(1, sources.Length);
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors.Select(e => e.ToString())));
    }

    /// <summary>驗證生成之 [SqlRowSource] 讀取器可透過 ISqlTypedRowSource.GetTimeSpanDirect 正確讀取 TimeOnly 與 TimeOnly? 而不拋出轉型例外。</summary>
    [TestMethod]
    public void Given_RowSourceWithTimeOnlyAndKeywords_When_ReadingViaTypedRowSource_Then_ReturnsExactTimeSpanAndValues()
    {
        // Arrange
        var row = new SplitKeywordAndTimeRow
        {
            @class = 77,
            @event = "Launch",
            OpenTime = new TimeOnly(9, 30, 15),
            CloseTime = new TimeOnly(18, 45, 0),
            Payload = new byte[] { 10, 20, 30, 40 },
            Note = "ok",
        };
        using DbDataReader reader = new[] { row }.ToSqlDataReader();
        var typed = (ISqlTypedRowSource)reader;

        // Act
        bool read = reader.Read();
        int clsVal = typed.GetInt32Direct(0);
        string evtVal = typed.GetStringDirect(1);
        TimeSpan openSpan = typed.GetTimeSpanDirect(2);
        TimeSpan closeSpan = typed.GetTimeSpanDirect(3);

        // Assert
        Assert.IsTrue(read);
        Assert.AreEqual(77, clsVal);
        Assert.AreEqual("Launch", evtVal);
        Assert.AreEqual(new TimeSpan(9, 30, 15), openSpan);
        Assert.AreEqual(new TimeSpan(18, 45, 0), closeSpan);
    }

    /// <summary>驗證生成之 [SqlRowSource] 讀取器在 GetBytes 遇負偏移或越界緩衝區時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InvalidOffsets_When_CallingGeneratedRowSourceGetBytes_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using DbDataReader reader = new[]
        {
            new SplitKeywordAndTimeRow { Payload = new byte[] { 1, 2, 3, 4 } }
        }.ToSqlDataReader();
        reader.Read();
        byte[] buf = new byte[2];

        // Act
        Action negData = () => reader.GetBytes(4, -1, buf, 0, 1);
        Action negBuf = () => reader.GetBytes(4, 0, buf, -1, 1);
        Action overflowBuf = () => reader.GetBytes(4, 0, buf, 1, 2);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(negData);
        Assert.ThrowsException<ArgumentOutOfRangeException>(negBuf);
        Assert.ThrowsException<ArgumentOutOfRangeException>(overflowBuf);
    }

    /// <summary>驗證生成之 [SqlRowSource] 讀取器在 GetChars 遇負偏移或越界長度時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InvalidOffsets_When_CallingGeneratedRowSourceGetChars_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using DbDataReader reader = new[]
        {
            new SplitKeywordAndTimeRow { @event = "abcdef" }
        }.ToSqlDataReader();
        reader.Read();
        char[] buf = new char[2];

        // Act
        Action negData = () => reader.GetChars(1, -1, buf, 0, 1);
        Action negLen = () => reader.GetChars(1, 0, buf, 0, -1);
        Action overflowBuf = () => reader.GetChars(1, 0, buf, 1, 3);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(negData);
        Assert.ThrowsException<ArgumentOutOfRangeException>(negLen);
        Assert.ThrowsException<ArgumentOutOfRangeException>(overflowBuf);
    }

    /// <summary>驗證 ORM 輸出列舉參數搭配字串 SqlDbType 時產生 ConvertScalar_ReadEnum_* 且無號整數明確型別會先拓寬再裝箱，且明確 Scale=0 傳遞 hasScale: true。</summary>
    [TestMethod]
    public void Given_EnumStringOutputUnsignedTypedAndZeroScaleParams_When_GeneratedByOrmGenerator_Then_CompilesCleanlyWithExpectedHelpers()
    {
        // Arrange
        const string source = """
            using System;
            using System.Data;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public enum JobState { Idle = 0, Active = 1, Failed = 2 }

            public sealed class JobArgs
            {
                [SqlParam(DbType = SqlDbType.NVarChar, Size = 32, Direction = ParameterDirection.Output)]
                public JobState State { get; set; }

                [SqlParam(DbType = SqlDbType.BigInt)]
                public uint UnsignedId { get; set; }

                [SqlParam(Precision = 10, Scale = 0)]
                public decimal WholeAmt { get; set; }

                [SqlParam(DbType = SqlDbType.DateTime2, Scale = 0)]
                public DateTime Stamp { get; set; }
            }

            public static class Repo
            {
                public static Task<int> RunAsync(SqlConnection conn, JobArgs args)
                    => conn.ExecuteAsync("SELECT 1", args);
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            OrmSourceGeneratorTests.RunOrmGenerator(source);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        string generated = sources.Single(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors.Select(e => e.ToString())));
        StringAssert.Contains(generated, "ConvertScalar_ReadEnum_E0(__raw)");
        StringAssert.Contains(generated, "(object)((long)p.UnsignedId)");
        StringAssert.Contains(generated, "scale: (byte)0, hasScale: true");
        StringAssert.Contains(generated, "hasScale: true");
    }

    /// <summary>驗證未提供 [SetsRequiredMembers] 建構子卻在 required 屬性上標註 [SqlColumnIgnore] 時，應輸出 MSQL006 錯誤而非產生無法編譯的 CS9035 程式碼。</summary>
    [TestMethod]
    public void Given_RequiredPropertyMarkedSqlColumnIgnoreWithoutSetsRequiredMembers_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class BadRequiredDto
            {
                public int Id { get; set; }

                [SqlColumnIgnore]
                public required string Secret { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Diagnostic[] msql006 = genDiags.Where(d => d.Id == "MSQL006").ToArray();
        Assert.AreEqual(1, msql006.Length);
        Assert.AreEqual(DiagnosticSeverity.Error, msql006[0].Severity);
        StringAssert.Contains(msql006[0].GetMessage(), "Secret");
    }

    /// <summary>驗證建構子標註 [SetsRequiredMembers] 時，required 屬性搭配 [SqlColumnIgnore] 應允許通過並零錯誤編譯。</summary>
    [TestMethod]
    public void Given_RequiredPropertyIgnoredWithSetsRequiredMembersCtor_When_Generated_Then_CompilesWithoutDiagnostics()
    {
        // Arrange
        const string source = """
            using System.Diagnostics.CodeAnalysis;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class ValidRequiredDto
            {
                [SetsRequiredMembers]
                public ValidRequiredDto()
                {
                    Secret = "init";
                }

                public int Id { get; set; }

                [SqlColumnIgnore]
                public required string Secret { get; set; }
            }
            """;

        // Act
        (Compilation output, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        Diagnostic[] compErrors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, compErrors.Length, string.Join(Environment.NewLine, compErrors.Select(e => e.ToString())));
    }

    /// <summary>驗證 ConnectionStringKeywordGenerator 針對含 NetworkLibrary 目標之編譯可正確對應 Net 與 Network 同義詞。</summary>
    [TestMethod]
    public void Given_NetworkLibraryKeywordAndSynonyms_When_GeneratedByKeywordGenerator_Then_EmitsNetAndNetworkAliases()
    {
        // Arrange
        const string stub = """
            using System;
            namespace Microsoft.Data.Common.ConnectionString
            {
                [AttributeUsage(AttributeTargets.Class)]
                internal sealed class SqlConnectionKeywordMapAttribute : Attribute { }
                internal static class DbConnectionStringKeywords
                {
                    internal const string DataSource = "Data Source";
                    internal const string NetworkLibrary = "Network Library";
                }
                internal static class DbConnectionStringSynonyms
                {
                    internal const string Server = "server";
                    internal const string Net = "net";
                    internal const string Network = "network";
                }
            }
            namespace Microsoft.Data.SqlClient
            {
                [Microsoft.Data.Common.ConnectionString.SqlConnectionKeywordMap]
                public sealed partial class SqlConnectionStringBuilder
                {
                    internal enum Keywords { DataSource, NetworkLibrary, KeywordsCount }
                }
                internal sealed partial class SqlConnectionOptions { }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSpecificGenerator("Morion.SqlClient.SourceGen.ConnectionStringKeywordGenerator", stub);
        string builderGen = sources.Single(s => s.HintName == "SqlConnectionStringBuilder.KeywordGen.g.cs").SourceText.ToString();
        string optionsGen = sources.Single(s => s.HintName == "SqlConnectionOptions.KeywordGen.g.cs").SourceText.ToString();

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        StringAssert.Contains(builderGen, "{ DbConnectionStringSynonyms.Net, Keywords.NetworkLibrary }");
        StringAssert.Contains(builderGen, "{ DbConnectionStringSynonyms.Network, Keywords.NetworkLibrary }");
        StringAssert.Contains(optionsGen, "map.Add(DbConnectionStringSynonyms.Net, DbConnectionStringKeywords.NetworkLibrary);");
        StringAssert.Contains(optionsGen, "map.Add(DbConnectionStringSynonyms.Network, DbConnectionStringKeywords.NetworkLibrary);");
    }
}
