// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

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

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證五大增量原始碼產生器之增量快取命中（<see cref="IncrementalStepRunReason.Cached"/> / <see cref="IncrementalStepRunReason.Unchanged"/>）、
/// 精準診斷位置回報、大型原生 UDT 池化回退，以及零配置 ORM 多載（Span/Memory/List/Each/Aggregate）攔截器產出。
/// </summary>
[TestClass]
public sealed class SourceGeneratorIncrementalCacheTests
{
    private static readonly Assembly s_sourceGenAssembly = Assembly.LoadFrom(
        Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll"));

    private static readonly MetadataReference[] s_references = BuildReferences();

    private static readonly CSharpParseOptions s_parseOptions = new CSharpParseOptions(LanguageVersion.Latest)
        .WithFeatures(new[] { KeyValuePair.Create("InterceptorsNamespaces", "Morion.SqlClient.Interceptors") });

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

    private static IIncrementalGenerator CreateGenerator(string typeFullName)
    {
        Type type = s_sourceGenAssembly.GetType(typeFullName, throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(type)!;
    }

    private static (GeneratorDriverRunResult FirstRun, GeneratorDriverRunResult SecondRun) RunTwoPassIncremental(
        string generatorTypeFullName,
        string initialSource,
        string unrelatedAddedSource)
    {
        SyntaxTree tree1 = CSharpSyntaxTree.ParseText(initialSource, s_parseOptions, path: "Primary.cs");
        var compilation1 = CSharpCompilation.Create(
            assemblyName: "IncrementalCacheTestAsm",
            syntaxTrees: new[] { tree1 },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        ISourceGenerator generator = CreateGenerator(generatorTypeFullName).AsSourceGenerator();
        var options = new GeneratorDriverOptions(
            disabledOutputs: IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { generator }, parseOptions: s_parseOptions, driverOptions: options);

        driver = driver.RunGenerators(compilation1);
        GeneratorDriverRunResult firstRun = driver.GetRunResult();

        SyntaxTree unrelatedTree = CSharpSyntaxTree.ParseText(unrelatedAddedSource, s_parseOptions, path: "Unrelated.cs");
        Compilation compilation2 = compilation1.AddSyntaxTrees(unrelatedTree);
        driver = driver.RunGenerators(compilation2);
        GeneratorDriverRunResult secondRun = driver.GetRunResult();

        return (firstRun, secondRun);
    }

    private static void AssertAllOutputStepsCached(GeneratorDriverRunResult secondRun)
    {
        GeneratorRunResult genResult = secondRun.Results[0];
        Assert.IsTrue(genResult.GeneratedSources.Length > 0, "Expected at least one generated source file.");
        Assert.IsTrue(genResult.TrackedOutputSteps.Count > 0, "Expected tracked output steps.");

        foreach (KeyValuePair<string, ImmutableArray<IncrementalGeneratorRunStep>> kv in genResult.TrackedOutputSteps)
        {
            foreach (IncrementalGeneratorRunStep step in kv.Value)
            {
                foreach ((object? _, IncrementalStepRunReason reason) in step.Outputs)
                {
                    Assert.IsTrue(
                        reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                        $"Output step '{kv.Key}' was not cached on unrelated edit; actual reason: {reason}.");
                }
            }
        }
    }

    private static (Compilation OutputCompilation, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources) RunSingleGenerator(
        string generatorTypeFullName,
        string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "SingleTest.cs");
        var compilation = CSharpCompilation.Create(
            assemblyName: "SingleGenTestAsm",
            syntaxTrees: new[] { tree },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        ISourceGenerator generator = CreateGenerator(generatorTypeFullName).AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { generator }, parseOptions: s_parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation outComp, out ImmutableArray<Diagnostic> genDiags);
        return (outComp, genDiags, driver.GetRunResult().Results[0].GeneratedSources);
    }

    #region 五大增量產生器快取命中測試

    /// <summary>驗證新增無關檔案時，SqlOrmInterceptorGenerator 第二次執行的所有輸出步驟皆命中快取。</summary>
    [TestMethod]
    public void Given_UnrelatedEdit_When_SqlOrmInterceptorGeneratorRunsAgain_Then_OutputsAreCached()
    {
        // Arrange
        const string initialSource = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace CacheSample;

            [SqlMap]
            public sealed class OrderRow
            {
                public int Id { get; set; }
                public string Name { get; set; } = string.Empty;
            }

            public static class Repo
            {
                public static Task<List<OrderRow>> LoadAsync(SqlConnection c) => c.QueryAsync<OrderRow>("SELECT 1 AS Id, N'A' AS Name");
            }
            """;
        const string unrelated = "namespace CacheSample { public static class UnrelatedHelper { public static int Ping() => 1; } }";

        // Act
        (_, GeneratorDriverRunResult secondRun) = RunTwoPassIncremental(
            "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator",
            initialSource,
            unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    /// <summary>驗證新增無關檔案時，SqlUdtGenerator 第二次執行的所有輸出步驟皆命中快取。</summary>
    [TestMethod]
    public void Given_UnrelatedEdit_When_SqlUdtGeneratorRunsAgain_Then_OutputsAreCached()
    {
        // Arrange
        const string initialSource = """
            using System.Data.SqlTypes;
            using Microsoft.SqlServer.Server;

            namespace CacheSample;

            [SqlUserDefinedType(Format.Native, IsFixedLength = true, MaxByteSize = 8)]
            public struct Point2D : INullable
            {
                public int X;
                public int Y;
                public bool IsNull => false;
                public static Point2D Null => default;
            }
            """;
        const string unrelated = "namespace CacheSample { public static class UnrelatedUdtHelper { public static int Ping() => 2; } }";

        // Act
        (_, GeneratorDriverRunResult secondRun) = RunTwoPassIncremental(
            "Morion.SqlClient.SourceGen.SqlUdtGenerator",
            initialSource,
            unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    /// <summary>驗證新增無關檔案時，SqlRowSourceGenerator 第二次執行的所有輸出步驟皆命中快取。</summary>
    [TestMethod]
    public void Given_UnrelatedEdit_When_SqlRowSourceGeneratorRunsAgain_Then_OutputsAreCached()
    {
        // Arrange
        const string initialSource = """
            using Morion.SqlClient;

            namespace CacheSample;

            [SqlRowSource]
            public sealed class BulkItem
            {
                public int Id { get; set; }
                public string Label { get; set; } = string.Empty;
            }
            """;
        const string unrelated = "namespace CacheSample { public static class UnrelatedRowHelper { public static int Ping() => 3; } }";

        // Act
        (_, GeneratorDriverRunResult secondRun) = RunTwoPassIncremental(
            "Morion.SqlClient.SourceGen.SqlRowSourceGenerator",
            initialSource,
            unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    /// <summary>驗證新增無關檔案時，ConnectionStringKeywordGenerator 第二次執行的所有輸出步驟皆命中快取。</summary>
    [TestMethod]
    public void Given_UnrelatedEdit_When_ConnectionStringKeywordGeneratorRunsAgain_Then_OutputsAreCached()
    {
        // Arrange
        const string initialSource = """
            using System;
            namespace Microsoft.Data.Common.ConnectionString
            {
                [AttributeUsage(AttributeTargets.Class)]
                internal sealed class SqlConnectionKeywordMapAttribute : Attribute { }

                internal static class DbConnectionStringKeywords
                {
                    internal const string DataSource = "Data Source";
                    internal const string InitialCatalog = "Initial Catalog";
                }

                internal static class DbConnectionStringSynonyms
                {
                    internal const string Server = "server";
                    internal const string Database = "database";
                }
            }

            namespace Microsoft.Data.SqlClient
            {
                [Microsoft.Data.Common.ConnectionString.SqlConnectionKeywordMap]
                public sealed partial class SqlConnectionStringBuilder
                {
                    internal enum Keywords
                    {
                        DataSource = 0,
                        InitialCatalog = 1,
                        KeywordsCount = 2
                    }
                }
            }
            """;
        const string unrelated = "namespace CacheSample { public static class UnrelatedKeywordHelper { public static int Ping() => 4; } }";

        // Act
        (_, GeneratorDriverRunResult secondRun) = RunTwoPassIncremental(
            "Morion.SqlClient.SourceGen.ConnectionStringKeywordGenerator",
            initialSource,
            unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    /// <summary>驗證新增無關檔案時，TypeDispatchGenerator 第二次執行的所有輸出步驟皆命中快取。</summary>
    [TestMethod]
    public void Given_UnrelatedEdit_When_TypeDispatchGeneratorRunsAgain_Then_OutputsAreCached()
    {
        // Arrange
        const string initialSource = """
            using System;
            namespace Morion.SqlClient.Internal
            {
                [AttributeUsage(AttributeTargets.Class)]
                internal sealed class SqlTypeDispatchTargetAttribute : Attribute { }
            }

            namespace Microsoft.Data.SqlClient
            {
                [Morion.SqlClient.Internal.SqlTypeDispatchTarget]
                internal sealed partial class MetaType
                {
                    internal static readonly object s_metaInt = new();
                    internal static readonly object s_metaUniqueId = new();
                }
            }
            """;
        const string unrelated = "namespace CacheSample { public static class UnrelatedDispatchHelper { public static int Ping() => 5; } }";

        // Act
        (_, GeneratorDriverRunResult secondRun) = RunTwoPassIncremental(
            "Morion.SqlClient.SourceGen.TypeDispatchGenerator",
            initialSource,
            unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    #endregion

    #region UDT 緩衝策略與診斷位置測試

    /// <summary>驗證原生 UDT 超過 1024 位元組時，SqlUdtGenerator 應改用 ArrayPool.Shared 而非 stackalloc 並使用 AllocateUninitializedArray。</summary>
    [TestMethod]
    public void Given_LargeNativeUdtOver1024Bytes_When_SqlUdtGeneratorRuns_Then_UsesArrayPoolInsteadOfStackalloc()
    {
        // Arrange
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("using System.Data.SqlTypes;");
        sb.AppendLine("using Microsoft.SqlServer.Server;");
        sb.AppendLine("namespace UdtSample;");
        sb.AppendLine("[SqlUserDefinedType(Format.Native, IsFixedLength = true, MaxByteSize = 1200)]");
        sb.AppendLine("public struct HugeNativeUdt : INullable");
        sb.AppendLine("{");
        for (int i = 0; i < 150; i++)
        {
            sb.AppendLine($"    public long F{i};");
        }
        sb.AppendLine("    public bool IsNull => false;");
        sb.AppendLine("    public static HugeNativeUdt Null => default;");
        sb.AppendLine("}");

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", sb.ToString());

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, outComp.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error));
        string code = sources[0].SourceText.ToString();
        StringAssert.Contains(code, "ArrayPool<byte>.Shared.Rent");
        StringAssert.Contains(code, "GC.AllocateUninitializedArray<byte>");
        Assert.IsFalse(code.Contains("stackalloc byte[", StringComparison.Ordinal), "Large UDT must not emit stackalloc.");
    }

    /// <summary>驗證小型原生 UDT（<= 1024 位元組）時，SqlUdtGenerator 應使用 stackalloc 與 AllocateUninitializedArray。</summary>
    [TestMethod]
    public void Given_SmallNativeUdtUnder1024Bytes_When_SqlUdtGeneratorRuns_Then_UsesStackallocAndUninitializedArray()
    {
        // Arrange
        const string source = """
            using System.Data.SqlTypes;
            using Microsoft.SqlServer.Server;

            namespace UdtSample;

            [SqlUserDefinedType(Format.Native, IsFixedLength = true, MaxByteSize = 16)]
            public struct CompactNativeUdt : INullable
            {
                public long A;
                public long B;
                public bool IsNull => false;
                public static CompactNativeUdt Null => default;
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Assert.AreEqual(0, outComp.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error));
        string code = sources[0].SourceText.ToString();
        StringAssert.Contains(code, "stackalloc byte[16]");
        StringAssert.Contains(code, "GC.AllocateUninitializedArray<byte>");
    }

    /// <summary>驗證無效的 [SqlUdt]（未實作 IBinarySerialize）在診斷錯誤 MSQL001 中回報精準來源行號而非 Location.None。</summary>
    [TestMethod]
    public void Given_InvalidSqlUdtWithoutIBinarySerialize_When_SqlUdtGeneratorRuns_Then_DiagnosticHasPreciseSourceLocation()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;

            namespace UdtErrorSample;

            [SqlUdt]
            public sealed class BrokenUdt
            {
                public int Id { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.SqlUdtGenerator", source);

        // Assert
        Assert.AreEqual(1, genDiags.Length);
        Assert.AreEqual("MSQL001", genDiags[0].Id);
        Assert.AreNotEqual(Location.None, genDiags[0].Location);
        Assert.AreEqual("SingleTest.cs", genDiags[0].Location.GetLineSpan().Path);
        Assert.IsTrue(genDiags[0].Location.GetLineSpan().StartLinePosition.Line >= 4);
    }

    /// <summary>驗證無效的抽象 [SqlRowSource] 在診斷錯誤 MSQL002 中回報精準來源行號而非 Location.None。</summary>
    [TestMethod]
    public void Given_AbstractSqlRowSource_When_SqlRowSourceGeneratorRuns_Then_DiagnosticHasPreciseSourceLocation()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;

            namespace RowSourceErrorSample;

            [SqlRowSource]
            public abstract class BrokenRowSource
            {
                public int Id { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.SqlRowSourceGenerator", source);

        // Assert
        Assert.AreEqual(1, genDiags.Length);
        Assert.AreEqual("MSQL002", genDiags[0].Id);
        Assert.AreNotEqual(Location.None, genDiags[0].Location);
        Assert.AreEqual("SingleTest.cs", genDiags[0].Location.GetLineSpan().Path);
        Assert.IsTrue(genDiags[0].Location.GetLineSpan().StartLinePosition.Line >= 4);
    }

    #endregion

    #region 零配置 ORM 攔截器個別多載測試

    /// <summary>驗證同步 QueryInto(Span) 呼叫可產生直接零配置攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryIntoSpanCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsDirectSpanInterceptor()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static int Run(SqlConnection c, Span<RowDto> dest) => c.QueryInto("SELECT 1 AS Id", dest);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "ThrowDestinationTooShort");
        StringAssert.Contains(interceptor, "global::System.Span<");
    }

    /// <summary>驗證同步 QueryInto(List) 呼叫可產生直接清單寫入攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryIntoListCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsDirectListInterceptor()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static int Run(SqlConnection c, List<RowDto> dest) => c.QueryInto("SELECT 1 AS Id", dest);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "global::System.ArgumentNullException.ThrowIfNull(destination)");
        StringAssert.Contains(interceptor, "destination.Add(");
    }

    /// <summary>驗證非同步 QueryIntoAsync(Memory) 呼叫可產生 ValueTask 融合攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryIntoMemoryAsyncCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsValueTaskMemoryInterceptor()
    {
        // Arrange
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static ValueTask<int> RunAsync(SqlConnection c, Memory<RowDto> dest) => c.QueryIntoAsync("SELECT 1 AS Id", dest);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "StartQueryIntoMemoryFastAsync");
        StringAssert.Contains(interceptor, "ValueTask<int>");
    }

    /// <summary>驗證非同步 QueryIntoAsync(List) 呼叫可產生融合清單攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryIntoListAsyncCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsFusedListAsyncInterceptor()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static Task<int> RunAsync(SqlConnection c, List<RowDto> dest) => c.QueryIntoAsync("SELECT 1 AS Id", dest);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "StartQueryIntoListFastAsync");
    }

    /// <summary>驗證非同步 QueryEachAsync(Action) 呼叫可產生融合串流攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryEachAsyncCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsFusedEachInterceptor()
    {
        // Arrange
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static Task<int> RunAsync(SqlConnection c, Action<RowDto> cb) => c.QueryEachAsync("SELECT 1 AS Id", cb);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "StartQueryEachFastAsync");
    }

    /// <summary>驗證非同步 QueryEachAsync(TState, Action) 呼叫可產生無閉包狀態傳遞融合攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryEachAsyncWithStateCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsFusedStatefulEachInterceptor()
    {
        // Arrange
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static Task<int> RunAsync(SqlConnection c, int[] acc)
                    => c.QueryEachAsync<RowDto, int[]>("SELECT 1 AS Id", acc, static (r, s) => s[0] += r.Id);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "StartQueryEachStateFastAsync");
    }

    /// <summary>驗證非同步 QueryAggregateAsync 呼叫可產生零清單融合彙總攔截器並無錯誤編譯。</summary>
    [TestMethod]
    public void Given_QueryAggregateAsyncCall_When_SqlOrmInterceptorGeneratorRuns_Then_EmitsFusedAggregateInterceptor()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ZeroAllocSample;

            [SqlMap]
            public sealed class RowDto { public int Id { get; set; } }

            public static class Caller
            {
                public static Task<long> RunAsync(SqlConnection c)
                    => c.QueryAggregateAsync<RowDto, long>("SELECT 1 AS Id", 0L, static (acc, r) => acc + r.Id);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunSingleGenerator("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", source);

        // Assert
        Assert.AreEqual(0, genDiags.Length);
        Diagnostic[] errors = outComp.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
        string interceptor = sources.First(s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "StartQueryAggregateFastAsync");
    }

    #endregion
}
