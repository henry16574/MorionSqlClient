using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 使用 Roslyn <see cref="CSharpGeneratorDriver"/> 驗證 Micro-ORM Source Generator 之程式碼產生、編譯正確性與 <see cref="MorionSqlAotAttribute"/> 停用開關。
/// </summary>
[TestClass]
public sealed partial class OrmSourceGeneratorTests
{
    private static readonly Assembly s_sourceGenAssembly = LoadSourceGenAssembly();
    private static readonly MetadataReference[] s_references = BuildReferences();
    private static readonly CSharpParseOptions s_parseOptions = new CSharpParseOptions(LanguageVersion.Latest)
        .WithFeatures(new[] { KeyValuePair.Create("InterceptorsNamespaces", "Morion.SqlClient.Interceptors") });

    private static Assembly LoadSourceGenAssembly()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll");
        return Assembly.LoadFrom(path);
    }

    private static MetadataReference[] BuildReferences()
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

    internal static (Compilation OutputCompilation, ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<GeneratedSourceResult> GeneratedSources) RunOrmGenerator(
        string source,
        bool includeRowSourceAndUdt = false)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "TestInput.cs");
        var compilation = CSharpCompilation.Create(
            assemblyName: "OrmGenTestAsm",
            syntaxTrees: new[] { tree },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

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
        GeneratorDriverRunResult runResult = driver.GetRunResult();
        ImmutableArray<GeneratedSourceResult> generated = runResult.Results.SelectMany(static r => r.GeneratedSources).ToImmutableArray();
        return (outputCompilation, genDiagnostics, generated);
    }

    private static IIncrementalGenerator CreateGenerator(string typeFullName)
    {
        Type type = s_sourceGenAssembly.GetType(typeFullName, throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(type)!;
    }

    private static string GetGeneratedText(ImmutableArray<GeneratedSourceResult> sources, string hintSuffix)
    {
        GeneratedSourceResult match = sources.FirstOrDefault(s => s.HintName.EndsWith(hintSuffix, StringComparison.Ordinal));
        Assert.IsFalse(string.IsNullOrEmpty(match.HintName), $"Expected generated source ending with '{hintSuffix}'.");
        return match.SourceText.ToString();
    }

    /// <summary>驗證完整 Query/Execute/ExecuteScalar/QueryMultiple/GridReader 呼叫可無錯誤編譯並產生攔截器。</summary>
    [TestMethod]
    public void Given_AllOrmCallKinds_When_Generated_Then_CompilesWithZeroErrorsAndEmitsInterceptors()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public enum StatusCode { Ok = 1, Fail = 2 }

            [SqlMap]
            public sealed class ItemDto
            {
                public int Id { get; set; }
                public string Name { get; set; } = string.Empty;
                public StatusCode Status { get; set; }
            }

            public static class Queries
            {
                public static async Task RunAsync(SqlConnection conn)
                {
                    _ = await conn.ExecuteAsync("DELETE FROM T WHERE Id = @Id", new { Id = 1 });
                    _ = await conn.ExecuteScalarAsync<StatusCode>("SELECT 1");
                    _ = await conn.QueryAsync<ItemDto>("SELECT 1 AS Id, N'A' AS Name, 1 AS Status");
                    _ = await conn.QueryFirstOrDefaultAsync<ItemDto>("SELECT 1 AS Id, N'A' AS Name, 1 AS Status");
                    _ = await conn.QuerySingleAsync<(int Id, string Name)>("SELECT 1, N'A'");
                    await foreach (var _ in conn.QueryUnbufferedAsync<ItemDto>("SELECT 1 AS Id, N'A' AS Name, 1 AS Status")) { }
                    await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 1; SELECT 2;");
                    _ = await grid.ReadAsync<int>();
                    _ = await grid.ReadFirstOrDefaultAsync<int?>();
                    await foreach (var _ in grid.ReadUnbufferedAsync<int>()) { }
                }
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptorText = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptorText, "InterceptsLocationAttribute");
        StringAssert.Contains(interceptorText, "ConvertScalar_ReadEnum_E0");
    }

    /// <summary>驗證匿名型別、ValueTuple、字典、IN 子句、TVP 與 Output 回寫參數可正確編譯。</summary>
    [TestMethod]
    public void Given_AllParamShapesAndTvp_When_Generated_Then_CompilesCleanly()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Data;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlRowSource]
            public sealed class TvpRow
            {
                public int Id { get; set; }
                public string Title { get; set; } = string.Empty;
            }

            public sealed class ProcParam
            {
                public int InputId { get; set; }
                [SqlParam("OutTotal", Direction = ParameterDirection.Output)]
                public int Total { get; set; }
                [SqlParam(TypeName = "dbo.TvpType")]
                public IEnumerable<TvpRow> Rows { get; set; } = Array.Empty<TvpRow>();
                public IEnumerable<int> Ids { get; set; } = Array.Empty<int>();
                [SqlColumnIgnore]
                public string Ignored { get; set; } = "";
            }

            public static class Caller
            {
                public static async Task ExecAsync(SqlConnection conn, ProcParam p)
                {
                    _ = await conn.ExecuteAsync("SELECT @InputId, @OutTotal, @Rows WHERE 1 IN @Ids", p);
                    _ = await conn.ExecuteAsync("SELECT @A, @B", (A: 1, B: "x"));
                    _ = await conn.ExecuteAsync("SELECT @K", new Dictionary<string, object?> { ["K"] = 5 });
                    _ = await conn.ExecuteAsync("SELECT @D", new SqlDynamicParameters().Add("D", 9));
                    _ = await conn.ExecuteAsync("SELECT @S", new SqlParameter("@S", 1));
                }
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptorText = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptorText, "SetTvpParam");
        StringAssert.Contains(interceptorText, "ExpandInClause");
        StringAssert.Contains(interceptorText, "ReadBack_P");
    }

    /// <summary>驗證 [SqlMap] 與 [SqlRowSource] 應於 Mappers 檔案產生 ModuleInitializer 註冊。</summary>
    [TestMethod]
    public void Given_SqlMapAndSqlRowSource_When_Generated_Then_EmitsModuleInitializerMappers()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class MappedEntity
            {
                [SqlConstructor]
                public MappedEntity(int id, string title = "def")
                {
                    Id = id;
                    Title = title;
                }

                public int Id { get; }
                [SqlColumn("CustomTitle")]
                public string Title { get; }
                public required string Tag { get; init; }
            }

            [SqlRowSource]
            public sealed class RowSourceEntity
            {
                public int Code { get; set; }
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string mappersText = GetGeneratedText(sources, "Morion.SqlClient.Orm.Mappers.g.cs");
        StringAssert.Contains(mappersText, "ModuleInitializer");
        StringAssert.Contains(mappersText, "MappedEntity");
        StringAssert.Contains(mappersText, "RowSourceEntity");
    }

    /// <summary>驗證方法層級標記 [MorionSqlAot(false)] 時應停用攔截器產生並略過診斷。</summary>
    [TestMethod]
    public void Given_MethodWithMorionSqlAotFalse_When_Generated_Then_SkipsInterceptionAndDiagnostics()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class OptOut
            {
                [MorionSqlAot(false)]
                public static Task<int> RunAsync(SqlConnection conn, object opaque)
                    => conn.ExecuteAsync("SELECT 1", opaque);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, sources.Length);
    }

    /// <summary>驗證類別層級標記 [MorionSqlAot(false)] 時應停用內部所有方法之攔截器產生。</summary>
    [TestMethod]
    public void Given_ClassWithMorionSqlAotFalse_When_Generated_Then_SkipsInterceptionAndDiagnostics()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [MorionSqlAot(false)]
            public static class OptOutClass
            {
                public static Task<int> RunAsync(SqlConnection conn, object opaque)
                    => conn.ExecuteAsync("SELECT 1", opaque);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, sources.Length);
    }

    /// <summary>驗證組件層級標記 [assembly: MorionSqlAot(false)] 時應停用整個組件之攔截器產生。</summary>
    [TestMethod]
    public void Given_AssemblyWithMorionSqlAotFalse_When_Generated_Then_SkipsInterceptionAndDiagnostics()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            [assembly: MorionSqlAot(false)]

            namespace Sample;

            public static class OptOutAssembly
            {
                public static Task<int> RunAsync(SqlConnection conn, object opaque)
                    => conn.ExecuteAsync("SELECT 1", opaque);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, sources.Length);
    }

    /// <summary>驗證 [SqlParam(DbType = ...)] 參數成員應產生 SetTypedParam 且無編譯錯誤。</summary>
    [TestMethod]
    public void Given_SqlParamWithExplicitDbType_When_Generated_Then_CompilesCleanlyAndEmitsSetTypedParam()
    {
        // Arrange
        const string source = """
            using System.Data;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class ExplicitParam
            {
                [SqlParam(DbType = SqlDbType.VarChar, Size = 50)]
                public string Code { get; set; } = string.Empty;
            }

            public static class Caller
            {
                public static Task<int> RunAsync(SqlConnection conn, ExplicitParam p)
                    => conn.ExecuteAsync("SELECT @Code", p);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptorText = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptorText, "SetTypedParam");
    }

    /// <summary>驗證 [SqlParam] 僅指定 Size、Precision 與 Scale 時應產生具名參數呼叫並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_SqlParamWithSizePrecisionScale_When_Generated_Then_CompilesCleanly()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class SizedParam
            {
                [SqlParam(Size = 50)]
                public string Name { get; set; } = string.Empty;

                [SqlParam(Precision = 18, Scale = 4)]
                public decimal Price { get; set; }
            }

            public static class Caller
            {
                public static Task<int> RunAsync(SqlConnection conn, SizedParam p)
                    => conn.ExecuteAsync("SELECT @Name, @Price", p);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptorText = GetGeneratedText(sources, "Morion.SqlClient.Orm.Interceptors.g.cs");
        StringAssert.Contains(interceptorText, "SetParam");
    }
}
