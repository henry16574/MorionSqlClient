using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第四輪審查修復之 SourceGen 全部 9 項缺陷（含繼承遮蔽與大小寫隔離回歸）：
/// 關鍵字命名空間 Hint 名稱消毒、不支援成員過濾與診斷、UDT 非跳脫 AQN、
/// 跨組件 PE 中繼資料佈局驗證與顯式欄位偏移排序、跨組件 UDT ModuleInitializer、
/// TVP 可空元素／空參數名稱／多介面 IN-List 歧義診斷，以及 struct 主建構子欄位與繼承遮蔽解析。
/// </summary>
[TestClass]
public sealed class SourceGenHintSanitizationShadowingAndCrossAssemblyTests
{
    private static readonly Assembly s_sourceGenAssembly = Assembly.LoadFrom(
        Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll"));

    private static readonly MetadataReference[] s_references = BuildBaseReferences();

    private static readonly CSharpParseOptions s_parseOptions = new CSharpParseOptions(LanguageVersion.Latest)
        .WithFeatures(new[] { KeyValuePair.Create("InterceptorsNamespaces", "Morion.SqlClient.Interceptors") });

    private static MetadataReference[] BuildBaseReferences()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<MetadataReference>();
        string? tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            foreach (string p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = Path.GetFileNameWithoutExtension(p);
                if ((name.StartsWith("System.", StringComparison.Ordinal) ||
                     name is "mscorlib" or "netstandard" or "Microsoft.CSharp") &&
                    seen.Add(name))
                {
                    refs.Add(MetadataReference.CreateFromFile(p));
                }
            }
        }
        refs.Add(MetadataReference.CreateFromFile(typeof(SqlConnection).Assembly.Location));
        return refs.ToArray();
    }

    private static IIncrementalGenerator CreateGenerator(string typeFullName)
    {
        Type type = s_sourceGenAssembly.GetType(typeFullName, throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(type)!;
    }

    private static MetadataReference CompileToPeReference(string assemblyName, string source, bool includeUdtGenerator = false)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: assemblyName + ".cs");
        Compilation compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: new[] { tree },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        if (includeUdtGenerator)
        {
            ISourceGenerator udtGen = CreateGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator").AsSourceGenerator();
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { udtGen }, parseOptions: s_parseOptions);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out compilation, out ImmutableArray<Diagnostic> genDiags);
            Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        }

        using var ms = new MemoryStream();
        EmitResult emit = compilation.Emit(ms);
        Assert.IsTrue(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return MetadataReference.CreateFromImage(ms.ToArray());
    }

    private static (Compilation OutputCompilation, ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<GeneratedSourceResult> GeneratedSources) RunGenerators(
        string source,
        bool includeRowSourceAndUdt = false,
        bool allowUnsafe = false,
        params MetadataReference[] extraReferences)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "HintShadowTestInput.cs");
        MetadataReference[] allRefs = extraReferences.Length == 0
            ? s_references
            : s_references.Concat(extraReferences).ToArray();

        var compilation = CSharpCompilation.Create(
            assemblyName: "HintShadowTestAsm",
            syntaxTrees: new[] { tree },
            references: allRefs,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: allowUnsafe,
                nullableContextOptions: NullableContextOptions.Enable));

        var generators = new List<ISourceGenerator>
        {
            CreateGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator").AsSourceGenerator()
        };
        if (includeRowSourceAndUdt)
        {
            generators.Add(CreateGenerator("Morion.SqlClient.SourceGen.SqlRowSourceGenerator").AsSourceGenerator());
            generators.Add(CreateGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator").AsSourceGenerator());
        }

        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators.ToArray(), parseOptions: s_parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation outputCompilation, out ImmutableArray<Diagnostic> genDiagnostics);
        ImmutableArray<GeneratedSourceResult> generated = driver.GetRunResult().Results.SelectMany(static r => r.GeneratedSources).ToImmutableArray();
        return (outputCompilation, genDiagnostics, generated);
    }

    private static Diagnostic[] GetErrorsAndWarnings(Compilation compilation)
        => compilation.GetDiagnostics()
            .Where(static d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToArray();

    private static string GetGeneratedText(ImmutableArray<GeneratedSourceResult> sources, string hintSuffix)
    {
        GeneratedSourceResult match = sources.FirstOrDefault(s => s.HintName.EndsWith(hintSuffix, StringComparison.Ordinal));
        Assert.IsFalse(string.IsNullOrEmpty(match.HintName), $"Expected generated source ending with '{hintSuffix}'.");
        return match.SourceText.ToString();
    }

    #region Hint 名稱消毒（#1）

    /// <summary>驗證位於關鍵字命名空間與關鍵字類別名稱之 [SqlRowSource] 產出合法 Hint 名稱且零警告，且不中斷後續型別產生。</summary>
    [TestMethod]
    public void Given_SqlRowSourceInKeywordNamespaceAndTypeFollowedByAnother_When_Generated_Then_EmitsBothReadersWithZeroWarnings()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace App.@event;

            [SqlRowSource]
            public sealed class @class
            {
                public int Id { get; set; }
            }

            [SqlRowSource]
            public sealed class SecondRow
            {
                public string Name { get; set; } = string.Empty;
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        GeneratedSourceResult[] rowSources = sources.Where(static s => s.HintName.EndsWith(".SqlRowSource.g.cs", StringComparison.Ordinal)).ToArray();
        Assert.AreEqual(2, rowSources.Length);
        Assert.IsTrue(rowSources.All(static s => !s.HintName.Contains('@', StringComparison.Ordinal)));
        string combined = string.Join("\n", rowSources.Select(static s => s.SourceText.ToString()));
        StringAssert.Contains(combined, "classDataReader");
        StringAssert.Contains(combined, "SecondRowDataReader");
    }

    #endregion

    #region SqlRowSource 不支援成員過濾與診斷（#2）

    /// <summary>驗證未標記 [SqlColumn] 之 ref struct、指標、函式指標、指標陣列與固定緩衝區成員應靜默略過且零錯誤零警告。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithUnmarkedRefStructPointersAndFixedBuffer_When_Generated_Then_SkipsUnsupportedMembersWithoutWarnings()
    {
        // Arrange
        const string source = """
            using System;
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public unsafe struct UnsafeRow
            {
                public int Id;
                public ReadOnlySpan<char> CodeSpan => default;
                public int* Ptr;
                public delegate*<void> Fn;
                public int*[]? PtrArr;
                public fixed byte Raw[8];
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source, includeRowSourceAndUdt: true, allowUnsafe: true);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string code = GetGeneratedText(sources, ".SqlRowSource.g.cs");
        StringAssert.Contains(code, "public override int FieldCount => 1;");
        Assert.IsFalse(code.Contains("CodeSpan", StringComparison.Ordinal));
        Assert.IsFalse(code.Contains("Ptr", StringComparison.Ordinal));
        Assert.IsFalse(code.Contains("Fn", StringComparison.Ordinal));
        Assert.IsFalse(code.Contains("Raw", StringComparison.Ordinal));
    }

    /// <summary>驗證明確標記 [SqlColumn] 之 ReadOnlySpan 屬性應回報 MSQL002 錯誤。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithSqlColumnOnRefStructProperty_When_Generated_Then_ReportsMsql002Error()
    {
        // Arrange
        const string source = """
            using System;
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public sealed class BadSpanRow
            {
                public int Id { get; set; }
                [SqlColumn]
                public ReadOnlySpan<char> CodeSpan => default;
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL002" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證明確標記 [SqlColumn] 之原始指標屬性應回報 MSQL002 錯誤。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithSqlColumnOnPointerProperty_When_Generated_Then_ReportsMsql002Error()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public sealed unsafe class BadPtrRow
            {
                public int Id { get; set; }
                [SqlColumn]
                public int* Ptr { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true, allowUnsafe: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL002" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證明確標記 [SqlColumn] 之函式指標屬性應回報 MSQL002 錯誤。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithSqlColumnOnFunctionPointerProperty_When_Generated_Then_ReportsMsql002Error()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public sealed unsafe class BadFnPtrRow
            {
                public int Id { get; set; }
                [SqlColumn]
                public delegate*<void> Fn { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true, allowUnsafe: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL002" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證明確標記 [SqlColumn] 之固定大小緩衝區欄位應回報 MSQL002 錯誤。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithSqlColumnOnFixedSizeBuffer_When_Generated_Then_ReportsMsql002Error()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public unsafe struct BadFixedRow
            {
                public int Id;
                [SqlColumn]
                public fixed byte Raw[8];
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true, allowUnsafe: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL002" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    #endregion

    #region SqlUdt 關鍵字命名空間 AQN（#3）

    /// <summary>驗證位於關鍵字命名空間與關鍵字型別名稱之 [SqlUdt] 應輸出不含 @ 前綴之真實 CLR AssemblyQualifiedName。</summary>
    [TestMethod]
    public void Given_SqlUdtInKeywordNamespaceAndType_When_Generated_Then_EmitsUnescapedAssemblyQualifiedName()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace @event.@class;

            [SqlUdt(Format = Format.Native)]
            public struct @struct
            {
                public int X;
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string code = GetGeneratedText(sources, "__MorionSqlClientUdtRegistrations.g.cs");
        StringAssert.Contains(code, "\"event.class.struct, HintShadowTestAsm");
        Assert.IsFalse(code.Contains("\"@event.", StringComparison.Ordinal));
    }

    #endregion

    #region SqlUdt 原生佈局與跨組件 PE 中繼資料驗證（#4）

    /// <summary>驗證同組件原始碼中標記 LayoutKind.Auto 之 Format.Native UDT 應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_SourceNativeUdtWithLayoutKindAuto_When_Generated_Then_ReportsMsql001Error()
    {
        // Arrange
        const string source = """
            using System.Runtime.InteropServices;
            using Microsoft.SqlServer.Server;
            namespace Sample;

            [SqlUserDefinedType(Format.Native)]
            [StructLayout(LayoutKind.Auto)]
            public struct AutoSourceUdt
            {
                public int X;
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證參考 PE 組件中定義之 LayoutKind.Auto 巢狀 struct 嵌入 Format.Native UDT 時應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_MetadataNestedStructWithLayoutKindAuto_When_Generated_Then_ReportsMsql001Error()
    {
        // Arrange
        const string refSource = """
            using System.Runtime.InteropServices;
            namespace CrossMeta;

            [StructLayout(LayoutKind.Auto)]
            public struct CrossAuto
            {
                public int X;
                public int Y;
            }
            """;
        MetadataReference refAsm = CompileToPeReference("CrossMetaAutoAsm", refSource);
        const string consumerSource = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace Consumer;

            [SqlUdt(Format = Format.Native)]
            public struct OuterAutoUdt
            {
                public CrossMeta.CrossAuto Inner;
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(consumerSource, includeRowSourceAndUdt: true, allowUnsafe: false, refAsm);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證參考 PE 組件中具重疊 FieldOffset（union）之顯式佈局 struct 嵌入 Format.Native UDT 時應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_MetadataNestedStructWithOverlappingExplicitOffsets_When_Generated_Then_ReportsMsql001Error()
    {
        // Arrange
        const string refSource = """
            using System.Runtime.InteropServices;
            namespace CrossMeta;

            [StructLayout(LayoutKind.Explicit)]
            public struct CrossUnion
            {
                [FieldOffset(0)] public int A;
                [FieldOffset(0)] public float B;
            }
            """;
        MetadataReference refAsm = CompileToPeReference("CrossMetaUnionAsm", refSource);
        const string consumerSource = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace Consumer;

            [SqlUdt(Format = Format.Native)]
            public struct OuterUnionUdt
            {
                public CrossMeta.CrossUnion Inner;
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(consumerSource, includeRowSourceAndUdt: true, allowUnsafe: false, refAsm);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證參考 PE 組件中顯式佈局且宣告倒序之 FieldOffset struct 嵌入 Format.Native UDT 時，應依偏移遞增順序序列化。</summary>
    [TestMethod]
    public void Given_MetadataNestedStructWithReorderedExplicitOffsets_When_Generated_Then_SerializesInAscendingOffsetOrder()
    {
        // Arrange
        const string refSource = """
            using System.Runtime.InteropServices;
            namespace CrossMeta;

            [StructLayout(LayoutKind.Explicit)]
            public struct CrossReordered
            {
                [FieldOffset(4)] public int Second;
                [FieldOffset(0)] public int First;
            }
            """;
        MetadataReference refAsm = CompileToPeReference("CrossMetaReorderedAsm", refSource);
        const string consumerSource = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace Consumer;

            [SqlUdt(Format = Format.Native)]
            public struct OuterReorderedUdt
            {
                public CrossMeta.CrossReordered Inner;
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(consumerSource, includeRowSourceAndUdt: true, allowUnsafe: false, refAsm);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string code = GetGeneratedText(sources, "__MorionSqlClientUdtRegistrations.g.cs");
        StringAssert.Contains(code, "buf.Slice(0, 4), unchecked((uint)((int)(typed.Inner.First)))");
        StringAssert.Contains(code, "buf.Slice(4, 4), unchecked((uint)((int)(typed.Inner.Second)))");
    }

    #endregion

    #region 跨組件 UDT ModuleInitializer（#5）

    /// <summary>驗證查詢與參數引用跨組件 UDT 時，攔截器與 [SqlMap] 對應檔皆應產出 EnsureUdtModulesInitialized 並呼叫 RunModuleConstructor。</summary>
    [TestMethod]
    public void Given_CrossAssemblyUdtInQueryDtoParamAndSqlMap_When_Generated_Then_EmitsEnsureUdtModulesInitializedWithoutWarnings()
    {
        // Arrange
        const string udtAsmSource = """
            using System.IO;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace CrossDom;

            [SqlUdt(SqlName = "dbo.CrossDomainPoint", Format = Format.Native)]
            public struct CrossDomainPoint
            {
                public int X;
            }

            [SqlUdt(SqlName = "dbo.CrossDomainTag", Format = Format.UserDefined, MaxByteSize = 64)]
            public sealed class CrossDomainTag : IBinarySerialize
            {
                public string Label { get; set; } = string.Empty;
                public void Read(BinaryReader r) => Label = r.ReadString();
                public void Write(BinaryWriter w) => w.Write(Label);
            }
            """;
        MetadataReference udtAsmRef = CompileToPeReference("CrossDomainUdtAsm", udtAsmSource, includeUdtGenerator: true);

        const string consumerSource = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Consumer;

            [SqlMap]
            public sealed class PlaceDto
            {
                public CrossDom.CrossDomainPoint Loc { get; set; }
                public CrossDom.CrossDomainTag? Tag { get; set; }
            }

            public static class Caller
            {
                public static Task<List<PlaceDto>> LoadAsync(SqlConnection c)
                    => c.QueryAsync<PlaceDto>("SELECT 1 AS Loc, NULL AS Tag", new { Loc = default(CrossDom.CrossDomainPoint) });
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(consumerSource, includeRowSourceAndUdt: false, allowUnsafe: false, udtAsmRef);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string interceptors = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        string mappers = GetGeneratedText(sources, "Morion.SqlClient.Orm.Mappers.g.cs");
        StringAssert.Contains(interceptors, "internal static void EnsureUdtModulesInitialized()");
        StringAssert.Contains(interceptors, "RuntimeHelpers.RunModuleConstructor(typeof(global::CrossDom.CrossDomainPoint).Module.ModuleHandle);");
        StringAssert.Contains(interceptors, "RuntimeHelpers.RunModuleConstructor(typeof(global::CrossDom.CrossDomainTag).Module.ModuleHandle);");
        StringAssert.Contains(mappers, "internal static void EnsureUdtModulesInitialized()");
        StringAssert.Contains(mappers, "RuntimeHelpers.RunModuleConstructor(typeof(global::CrossDom.CrossDomainPoint).Module.ModuleHandle);");
        StringAssert.Contains(mappers, "RuntimeHelpers.RunModuleConstructor(typeof(global::CrossDom.CrossDomainTag).Module.ModuleHandle);");
    }

    #endregion

    #region TVP 可空元素與空參數名稱驗證（#6, #7）

    /// <summary>驗證 TVP 參數成員為 List&lt;ItemRow?&gt; 可空參考元素時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_TvpParamWithNullableReferenceListElement_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public sealed class ItemRow { public int Id { get; set; } }

            public sealed class BadTvpParam
            {
                [SqlParam(TypeName = "dbo.T1")]
                public List<ItemRow?> Items { get; set; } = new();
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, BadTvpParam p) => c.Execute("SELECT 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL006" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證 TVP 參數成員為 ItemRow?[] 可空陣列元素時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_TvpParamWithNullableReferenceArrayElement_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            [SqlRowSource]
            public sealed class ItemRow { public int Id { get; set; } }

            public sealed class BadArrayTvpParam
            {
                [SqlParam(TypeName = "dbo.T1")]
                public ItemRow?[] Items { get; set; } = Array.Empty<ItemRow?>();
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, BadArrayTvpParam p) => c.Execute("SELECT 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL006" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證 [SqlParam("@")] 剝除 @ 後為空名稱時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_SqlParamWithOnlyAtSignName_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public sealed class EmptyAtParam
            {
                [SqlParam("@")]
                public int X { get; set; }
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, EmptyAtParam p) => c.Execute("SELECT 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL006" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證 [SqlParam(Name = "  @@  ")] 經修剪並剝除 @ 後為空名稱時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_SqlParamWithWhitespacePaddedDoubleAtName_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public sealed class EmptyDoubleAtParam
            {
                [SqlParam(Name = "  @@  ")]
                public int X { get; set; }
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, EmptyDoubleAtParam p) => c.Execute("SELECT 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL006" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    #endregion

    #region 多介面 IN-List 歧義診斷與明確轉型（#8）

    /// <summary>驗證實作多個受支援 IEnumerable&lt;T&gt; 介面之 IN-List 參數成員應回報 MSQL004 歧義錯誤。</summary>
    [TestMethod]
    public void Given_InListParamImplementingTwoSupportedEnumerables_When_Generated_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System.Collections;
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public sealed class DualSeq : IEnumerable<int>, IEnumerable<string>
            {
                IEnumerator<int> IEnumerable<int>.GetEnumerator() { yield break; }
                IEnumerator<string> IEnumerable<string>.GetEnumerator() { yield break; }
                IEnumerator IEnumerable.GetEnumerator() { yield break; }
            }

            public sealed class DualParam
            {
                public DualSeq Ids { get; set; } = new();
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, DualParam p) => c.Execute("SELECT 1 WHERE 1 IN @Ids", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL004" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證僅單一受支援 IEnumerable&lt;T&gt; 之 IN-List 參數應輸出明確 (IEnumerable&lt;T&gt;?) 轉型並零警告編譯。</summary>
    [TestMethod]
    public void Given_InListParamWithSingleSupportedEnumerable_When_Generated_Then_EmitsExplicitEnumerableCastWithoutWarnings()
    {
        // Arrange
        const string source = """
            using System.Collections;
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public sealed class SingleWithExtraSeq : IEnumerable<int>, IEnumerable<object>
            {
                IEnumerator<int> IEnumerable<int>.GetEnumerator() { yield break; }
                IEnumerator<object> IEnumerable<object>.GetEnumerator() { yield break; }
                IEnumerator IEnumerable.GetEnumerator() { yield break; }
            }

            public sealed class ValidInListParam
            {
                public SingleWithExtraSeq Ids { get; set; } = new();
                public List<string> Names { get; set; } = new();
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, ValidInListParam p) => c.Execute("SELECT 1 WHERE 1 IN @Ids AND N'a' IN @Names", p);
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string interceptors = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptors, "(global::System.Collections.Generic.IEnumerable<int>?)p.Ids");
        StringAssert.Contains(interceptors, "(global::System.Collections.Generic.IEnumerable<string?>?)p.Names");
    }

    #endregion

    #region Struct 主建構子欄位與繼承遮蔽／大小寫隔離（#9）

    /// <summary>驗證以公開欄位承接參數之主建構子 struct 應選用主建構子並保留參數預設值。</summary>
    [TestMethod]
    public void Given_PrimaryConstructorStructBackedByPublicFields_When_Generated_Then_SelectsPrimaryCtorWithDefaultValue()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public struct PrimaryFieldStruct(int id, int count = 42)
            {
                public int Id = id;
                public int Count = count;
            }

            public static class Caller
            {
                public static PrimaryFieldStruct Get(SqlConnection c) => c.QueryFirst<PrimaryFieldStruct>("SELECT 1 AS Id");
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string interceptors = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptors, "new global::Sample.PrimaryFieldStruct(");
        StringAssert.Contains(interceptors, ": 42");
    }

    /// <summary>驗證衍生類別以 new 欄位遮蔽基底屬性之 [SqlColumn] 時，建構子參數應綁定衍生欄位之欄位名稱。</summary>
    [TestMethod]
    public void Given_DerivedNewFieldShadowingBasePropertySqlColumn_When_Generated_Then_BindsDerivedColumnName()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public class BaseRow
            {
                [SqlColumn("base_x")]
                public int X { get; set; }
            }

            public sealed class DerivedRow : BaseRow
            {
                [SqlColumn("derived_x")]
                public new int X;
                public DerivedRow(int x) { X = x; }
            }

            public static class Caller
            {
                public static DerivedRow Get(SqlConnection c) => c.QueryFirst<DerivedRow>("SELECT 1 AS derived_x");
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string interceptors = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptors, "\"derived_x\"");
        Assert.IsFalse(interceptors.Contains("\"base_x\"", StringComparison.Ordinal));
    }

    /// <summary>驗證衍生類別以標記 [SqlColumnIgnore] 之 new 欄位遮蔽基底屬性時，建構子應傳入預設值而非繫結資料欄。</summary>
    [TestMethod]
    public void Given_DerivedNewIgnoredFieldShadowingBaseProperty_When_Generated_Then_UsesDefaultValueInsteadOfColumn()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public class BaseRow
            {
                public int X { get; set; }
            }

            public sealed class DerivedRow : BaseRow
            {
                [SqlColumnIgnore]
                public new int X;
                public DerivedRow(int x = 99) { X = x; }
            }

            public static class Caller
            {
                public static DerivedRow Get(SqlConnection c) => c.QueryFirst<DerivedRow>("SELECT 1 AS X");
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string interceptors = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptors, "new global::Sample.DerivedRow(99)");
    }

    /// <summary>驗證不同大小寫之私有支援欄位 private readonly int id 不得覆寫唯讀屬性 public int Id，應選用帶參數建構子。</summary>
    [TestMethod]
    public void Given_ReadOnlyPropertyWithDifferentCasePrivateBackingField_When_Generated_Then_SelectsParameterizedConstructor()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;

            public sealed class ReadOnlyPropWithBackingField
            {
                public int Id => id;
                private readonly int id;
                public ReadOnlyPropWithBackingField(int id) { this.id = id; }
                public ReadOnlyPropWithBackingField() { }
            }

            public static class Caller
            {
                public static ReadOnlyPropWithBackingField Get(SqlConnection c)
                    => c.QueryFirst<ReadOnlyPropWithBackingField>("SELECT 7 AS Id");
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string interceptors = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptors, "new global::Sample.ReadOnlyPropWithBackingField(((");
        Assert.IsFalse(interceptors.Contains("new global::Sample.ReadOnlyPropWithBackingField()", StringComparison.Ordinal));
    }

    #endregion
}
