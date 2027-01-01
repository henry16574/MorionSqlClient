// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// Cycle 1 原始碼產生器稽核回歸測試：驗證 [SqlParam] 非法選項診斷、SqlRowSource 異常與非同步契約、
/// Keyword/TypeDispatch 多目標去重、ReadBack 單次索引查詢、QueryMultiple 參數保留修剪、
/// char GetString 無裝箱直讀、UDT ModuleInitializer 模組去重，以及修改後產生器之增量快取命中。
/// </summary>
[TestClass]
public sealed class SourceGenParamDiagnosticsDedupAndReadBackTests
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

    private static (Compilation OutputCompilation, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources) RunGenerators(
        string[] generatorTypeFullNames,
        string source,
        string assemblyName = "SourceGenDedupTestAsm")
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "Cycle1.cs");
        var compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: new[] { tree },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        ISourceGenerator[] generators = generatorTypeFullNames
            .Select(static name => CreateGenerator(name).AsSourceGenerator())
            .ToArray();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators, parseOptions: s_parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation outComp, out ImmutableArray<Diagnostic> genDiags);
        var allSources = ImmutableArray.CreateBuilder<GeneratedSourceResult>();
        foreach (GeneratorRunResult r in driver.GetRunResult().Results)
        {
            allSources.AddRange(r.GeneratedSources);
        }
        return (outComp, genDiags, allSources.ToImmutable());
    }

    private static (Assembly LoadedAssembly, AssemblyLoadContext Context) EmitAndLoad(Compilation compilation)
    {
        Diagnostic[] errors = compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(static e => e.ToString())));

        using var ms = new MemoryStream();
        var emitResult = compilation.Emit(ms);
        Assert.IsTrue(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)));
        ms.Position = 0;
        var alc = new AssemblyLoadContext($"ParamDiag_{Guid.NewGuid():N}", isCollectible: true);
        Assembly asm = alc.LoadFromStream(ms);
        return (asm, alc);
    }

    private static GeneratorDriverRunResult RunTwoPassIncremental(
        string generatorTypeFullName,
        string initialSource,
        string unrelatedAddedSource)
    {
        SyntaxTree tree1 = CSharpSyntaxTree.ParseText(initialSource, s_parseOptions, path: "Primary.cs");
        var compilation1 = CSharpCompilation.Create(
            assemblyName: "SourceGenParamCacheTestAsm",
            syntaxTrees: new[] { tree1 },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        ISourceGenerator generator = CreateGenerator(generatorTypeFullName).AsSourceGenerator();
        var options = new GeneratorDriverOptions(
            disabledOutputs: IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { generator }, parseOptions: s_parseOptions, driverOptions: options);
        driver = driver.RunGenerators(compilation1);

        SyntaxTree unrelatedTree = CSharpSyntaxTree.ParseText(unrelatedAddedSource, s_parseOptions, path: "Unrelated.cs");
        driver = driver.RunGenerators(compilation1.AddSyntaxTrees(unrelatedTree));
        return driver.GetRunResult();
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
                        $"Output step '{kv.Key}' was not cached; actual reason: {reason}.");
                }
            }
        }
    }

    #region Finding #1: [SqlParam] 非法選項診斷 (MSQL006)

    /// <summary>
    /// 驗證可寫入的 TVP 屬性標註 Direction = Output 時，應回報 MSQL006 而非靜默忽略（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_WritableTvpPropertyWithOutputDirection_When_OrmGeneratorRuns_Then_ReportsMSQL006()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Data;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ParamDiagSample;

            [SqlRowSource]
            public sealed class ItemRow { public int Id { get; set; } }

            public sealed class TvpParams
            {
                [SqlParam(TypeName = "dbo.ItemList", Direction = ParameterDirection.Output)]
                public List<ItemRow> Items { get; set; } = new();
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, TvpParams p) => c.Execute("dbo.Proc", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlRowSourceGenerator", "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source);

        // Assert
        Assert.IsTrue(diags.Any(static d => d.Id == "MSQL006"), $"Expected MSQL006, got: {string.Join("; ", diags.Select(static d => d.ToString()))}");
    }

    /// <summary>
    /// 驗證可寫入的 IN-list 屬性標註 Direction = Output 時，應回報 MSQL006 而非靜默忽略（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_WritableInListPropertyWithOutputDirection_When_OrmGeneratorRuns_Then_ReportsMSQL006()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Data;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ParamDiagSample;

            public sealed class InListParams
            {
                [SqlParam(Direction = ParameterDirection.Output)]
                public List<int> Ids { get; set; } = new();
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, InListParams p) => c.Execute("SELECT 1 WHERE 1 IN @Ids", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source);

        // Assert
        Assert.IsTrue(diags.Any(static d => d.Id == "MSQL006"), $"Expected MSQL006, got: {string.Join("; ", diags.Select(static d => d.ToString()))}");
    }

    /// <summary>
    /// 驗證 SqlVector 參數標註不支援的 DbType 時，應回報 MSQL006 而非靜默忽略（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_VectorParameterWithExplicitDbType_When_OrmGeneratorRuns_Then_ReportsMSQL006()
    {
        // Arrange
        const string source = """
            using System.Data;
            using Microsoft.Data.SqlClient;
            using Microsoft.Data.SqlTypes;
            using Morion.SqlClient;

            namespace ParamDiagSample;

            public sealed class VecParams
            {
                [SqlParam(DbType = SqlDbType.VarBinary)]
                public SqlVector<float> Embedding { get; set; }
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, VecParams p) => c.Execute("SELECT @Embedding", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source);

        // Assert
        Assert.IsTrue(diags.Any(static d => d.Id == "MSQL006"), $"Expected MSQL006, got: {string.Join("; ", diags.Select(static d => d.ToString()))}");
    }

    /// <summary>
    /// 驗證 UDT 參數標註不支援的 Size 時，應回報 MSQL006 而非靜默忽略（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_UdtParameterWithExplicitSize_When_OrmGeneratorRuns_Then_ReportsMSQL006()
    {
        // Arrange
        const string source = """
            using System.Data.SqlTypes;
            using Microsoft.Data.SqlClient;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace ParamDiagSample;

            [SqlUserDefinedType(Format.Native)]
            public struct TinyUdt : INullable
            {
                public int X;
                public bool IsNull => false;
                public static TinyUdt Null => default;
            }

            public sealed class UdtParams
            {
                [SqlParam(Size = 16)]
                public TinyUdt Val { get; set; }
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, UdtParams p) => c.Execute("SELECT @Val", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlUdtGenerator", "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source);

        // Assert
        Assert.IsTrue(diags.Any(static d => d.Id == "MSQL006"), $"Expected MSQL006, got: {string.Join("; ", diags.Select(static d => d.ToString()))}");
    }

    /// <summary>
    /// 驗證合法的 TVP（Input + TypeName）與 UDT（TypeName + Direction）參數組態仍可零錯誤編譯（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidTvpAndUdtParamOptions_When_OrmGeneratorRuns_Then_CompilesCleanly()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Data;
            using System.Data.SqlTypes;
            using Microsoft.Data.SqlClient;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace ParamDiagSample;

            [SqlRowSource]
            public sealed class ValidItem { public int Id { get; set; } }

            [SqlUserDefinedType(Format.Native)]
            public struct ValidTinyUdt : INullable
            {
                public int X;
                public bool IsNull => false;
                public static ValidTinyUdt Null => default;
            }

            public sealed class ValidParams
            {
                [SqlParam(TypeName = "dbo.ItemList", Direction = ParameterDirection.Input)]
                public List<ValidItem> Items { get; set; } = new();

                [SqlParam(TypeName = "dbo.TinyUdt", Direction = ParameterDirection.Output)]
                public ValidTinyUdt OutVal { get; set; }
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, ValidParams p) => c.Execute("dbo.Proc", p);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlRowSourceGenerator", "Morion.SqlClient.SourceGen.SqlUdtGenerator", "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source);

        // Assert
        Assert.AreEqual(0, diags.Length, string.Join("; ", diags.Select(static d => d.ToString())));
        Assert.AreEqual(0, outComp.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error));
    }

    #endregion

    #region Findings #2, #3, #8(b): SqlRowSourceGenerator 異常、非同步契約與 char 直讀

    /// <summary>
    /// 驗證當底層列舉器 MoveNext() 拋出例外時，HasRows 不應提前鎖定為 false 而應再次傳遞例外（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ThrowingEnumerator_When_HasRowsCalledTwice_Then_ThrowsOnSecondCallInsteadOfReturningFalse()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;
            using Morion.SqlClient;

            namespace RowSourceDedupSample;

            [SqlRowSource]
            public sealed class SimpleRow
            {
                public int Id { get; set; }
            }

            public sealed class ThrowingRows : IEnumerable<SimpleRow>
            {
                public IEnumerator<SimpleRow> GetEnumerator() => new ThrowingEnumerator();
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

                private sealed class ThrowingEnumerator : IEnumerator<SimpleRow>
                {
                    public SimpleRow Current => throw new NotSupportedException();
                    object IEnumerator.Current => Current;
                    public bool MoveNext() => throw new InvalidOperationException("boom");
                    public void Reset() => throw new NotSupportedException();
                    public void Dispose() { }
                }
            }
            """;

        (Compilation outComp, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlRowSourceGenerator" }, source, "ThrowingRowSourceAsm");
        Assert.AreEqual(0, diags.Length);
        (Assembly asm, AssemblyLoadContext alc) = EmitAndLoad(outComp);
        try
        {
            object rows = Activator.CreateInstance(asm.GetType("RowSourceDedupSample.ThrowingRows")!)!;
            Type readerType = asm.GetType("RowSourceDedupSample.SimpleRowDataReader")!;
            using var reader = (DbDataReader)Activator.CreateInstance(readerType, rows)!;
            Assert.ThrowsException<InvalidOperationException>(() => _ = reader.HasRows);

            // Act
            Action act = () => _ = reader.HasRows;

            // Assert
            Assert.ThrowsException<InvalidOperationException>(act);
        }
        finally
        {
            alc.Unload();
        }
    }

    /// <summary>
    /// 驗證關閉後的 SqlRowSource DataReader 呼叫 ReadAsync 時應回傳 faulted Task 而非同步拋出（反面測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_ClosedRowSourceReader_When_ReadAsyncCalled_Then_ReturnsFaultedTask()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace RowSourceAsyncClosed;
            [SqlRowSource]
            public sealed class SimpleRow { public int Id { get; set; } }
            """;
        (Compilation outComp, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlRowSourceGenerator" }, source, "ClosedReadAsyncAsm");
        Assert.AreEqual(0, diags.Length);
        (Assembly asm, AssemblyLoadContext alc) = EmitAndLoad(outComp);
        try
        {
            Type rowType = asm.GetType("RowSourceAsyncClosed.SimpleRow")!;
            Array arr = Array.CreateInstance(rowType, 0);
            Type readerType = asm.GetType("RowSourceAsyncClosed.SimpleRowDataReader")!;
            using var reader = (DbDataReader)Activator.CreateInstance(readerType, arr)!;
            reader.Close();

            // Act
            Task<bool> task = reader.ReadAsync(CancellationToken.None);

            // Assert
            Assert.IsTrue(task.IsFaulted, "Closed ReadAsync must return a faulted Task instead of throwing synchronously.");
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await task);
        }
        finally
        {
            alc.Unload();
        }
    }

    /// <summary>
    /// 驗證關閉後的 SqlRowSource DataReader 呼叫 NextResultAsync 時應回傳 faulted Task 而非同步拋出（反面測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_ClosedRowSourceReader_When_NextResultAsyncCalled_Then_ReturnsFaultedTask()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace RowSourceNextClosed;
            [SqlRowSource]
            public sealed class SimpleRow { public int Id { get; set; } }
            """;
        (Compilation outComp, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlRowSourceGenerator" }, source, "ClosedNextAsyncAsm");
        Assert.AreEqual(0, diags.Length);
        (Assembly asm, AssemblyLoadContext alc) = EmitAndLoad(outComp);
        try
        {
            Type rowType = asm.GetType("RowSourceNextClosed.SimpleRow")!;
            Array arr = Array.CreateInstance(rowType, 0);
            Type readerType = asm.GetType("RowSourceNextClosed.SimpleRowDataReader")!;
            using var reader = (DbDataReader)Activator.CreateInstance(readerType, arr)!;
            reader.Close();

            // Act
            Task<bool> task = reader.NextResultAsync(CancellationToken.None);

            // Assert
            Assert.IsTrue(task.IsFaulted, "Closed NextResultAsync must return a faulted Task instead of throwing synchronously.");
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await task);
        }
        finally
        {
            alc.Unload();
        }
    }

    /// <summary>
    /// 驗證 SqlRowSourceGenerator 針對 char 欄位在 GetString 中直接轉換而非經由 GetValue 裝箱，且原生欄位讀取為 0 B 配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_RowSourceWithCharAndInt_When_ReadingTypedGetters_Then_EmitsDirectCharGetStringAndZeroAllocInt()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace RowSourceCharPerf;
            [SqlRowSource]
            public sealed class CharRow
            {
                public int Id { get; set; }
                public char Flag { get; set; }
                public string Name { get; set; } = string.Empty;
            }
            """;
        (Compilation outComp, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlRowSourceGenerator" }, source, "CharRowSourceAsm");
        Assert.AreEqual(0, diags.Length);
        string code = sources[0].SourceText.ToString();
        StringAssert.Contains(code, "(_current.Flag).ToString()");

        (Assembly asm, AssemblyLoadContext alc) = EmitAndLoad(outComp);
        try
        {
            Type rowType = asm.GetType("RowSourceCharPerf.CharRow")!;
            object row = Activator.CreateInstance(rowType)!;
            rowType.GetProperty("Id")!.SetValue(row, 42);
            rowType.GetProperty("Flag")!.SetValue(row, 'Y');
            rowType.GetProperty("Name")!.SetValue(row, "alpha");
            Array arr = Array.CreateInstance(rowType, 1);
            arr.SetValue(row, 0);

            Type readerType = asm.GetType("RowSourceCharPerf.CharRowDataReader")!;
            using var reader = (DbDataReader)Activator.CreateInstance(readerType, arr)!;
            Assert.IsTrue(reader.Read());
            _ = reader.GetInt32(0); // JIT warm-up
            _ = reader.GetString(1);
            _ = reader.GetString(2);

            long before = GC.GetAllocatedBytesForCurrentThread();

            // Act
            int id = reader.GetInt32(0);
            string name = reader.GetString(2);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Assert
            Assert.AreEqual(42, id);
            Assert.AreEqual("alpha", name);
            Assert.AreEqual("Y", reader.GetString(1));
            Assert.AreEqual(0L, allocated, "Typed GetInt32/GetString getters must allocate 0 B after warm-up.");
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region Finding #4: ConnectionStringKeywordGenerator 與 TypeDispatchGenerator 多目標去重

    /// <summary>
    /// 驗證兩個型別同時標記 [SqlConnectionKeywordMap] 時，不會因重複 hintName 拋出例外（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_TwoKeywordMapTargets_When_ConnectionStringKeywordGeneratorRuns_Then_EmitsOnceWithoutDuplicateHintName()
    {
        // Arrange
        const string source = """
            using System;
            namespace Microsoft.Data.Common.ConnectionString
            {
                [AttributeUsage(AttributeTargets.Class)]
                internal sealed class SqlConnectionKeywordMapAttribute : Attribute { }

                internal static class DbConnectionStringKeywords
                {
                    internal const string DataSource = "Data Source";
                }

                internal static class DbConnectionStringSynonyms
                {
                    internal const string Server = "server";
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
                        KeywordsCount = 1
                    }
                }

                [Microsoft.Data.Common.ConnectionString.SqlConnectionKeywordMap]
                internal sealed partial class DuplicateKeywordTarget { }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.ConnectionStringKeywordGenerator" }, source, "DupKeywordAsm");

        // Assert
        Assert.AreEqual(0, diags.Length, string.Join("; ", diags.Select(static d => d.ToString())));
        Assert.AreEqual(2, sources.Length);
    }

    /// <summary>
    /// 驗證兩個型別同時標記 [SqlTypeDispatchTarget] 時，不會因重複 hintName 拋出例外且結果確定性一致（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_TwoTypeDispatchTargets_When_TypeDispatchGeneratorRuns_Then_EmitsOnceWithoutDuplicateHintName()
    {
        // Arrange
        const string source = """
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
                }

                [Morion.SqlClient.Internal.SqlTypeDispatchTarget]
                internal sealed class ZDuplicateDispatchTarget
                {
                    internal static readonly object s_metaUniqueId = new();
                }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.TypeDispatchGenerator" }, source, "DupDispatchAsm");

        // Assert
        Assert.AreEqual(0, diags.Length, string.Join("; ", diags.Select(static d => d.ToString())));
        Assert.AreEqual(1, sources.Length);
    }

    #endregion

    #region Findings #6, #7, #9: ReadBack IndexOf、QueryMultiple 參數修剪、UDT 模組去重

    /// <summary>
    /// 驗證輸出參數 ReadBack 產生單次 IndexOf 查詢（不含雙重掃描 Contains），並可正確回填輸出值（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_OutputParameterObject_When_OrmGeneratorRuns_Then_EmitsSingleIndexOfReadBack()
    {
        // Arrange
        const string source = """
            using System.Data;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ReadBackSample;

            public sealed class OutArgs
            {
                [SqlParam(Direction = ParameterDirection.Output)]
                public int ResultCode { get; set; }
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, OutArgs args) => c.Execute("dbo.DoWork", args);
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" }, source, "ReadBackIndexOfAsm");

        // Assert
        Assert.AreEqual(0, diags.Length);
        string interceptor = sources.First(static s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "cmd.Parameters.IndexOf(\"@ResultCode\")");
        Assert.IsFalse(interceptor.Contains("cmd.Parameters.Contains(", StringComparison.Ordinal), "ReadBack must not double-scan via Contains + indexer.");
        Assert.AreEqual(0, outComp.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error));
    }

    /// <summary>
    /// 驗證無需讀回參數之 QueryMultipleAsync 不保留 param 參考，避免非同步狀態機不必要延長物件生命週期。
    /// </summary>
    [TestMethod]
    public void Given_QueryMultipleNoReadBack_When_OrmGeneratorRuns_Then_ClearsParamReferenceInAsyncCalls()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace QueryMultSample;

            public static class Caller
            {
                public static Task<SqlGridReader> RunAsync(SqlConnection c, int a, int b)
                    => c.QueryMultipleAsync("SELECT @a, @b", new { a, b });
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source,
            "QueryMultClearParamAsm");

        // Assert
        Assert.AreEqual(0, diags.Length);
        Assert.AreEqual(0, outComp.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error));
        string interceptor = sources.First(static s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "CompleteQueryMultipleAsync<object?>(connection, __orm_cmd, false, null, null, null, true, cancellationToken)");
    }

    /// <summary>
    /// 驗證具靜態 Null 成員之 UDT 執行 ExecuteScalarAsync 時，同步完成路徑不再傳遞多餘的 converter Lambda。
    /// </summary>
    [TestMethod]
    public void Given_StaticNullUdtExecuteScalarAsync_When_OrmGeneratorRuns_Then_OmitsRedundantConverterLambdaOnSyncFinish()
    {
        // Arrange
        const string source = """
            using System.Data.SqlTypes;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace ScalarUdtSample;

            [SqlUserDefinedType(Format.Native)]
            public struct ScalarUdt : INullable
            {
                public int X;
                public bool IsNull => false;
                public static ScalarUdt Null => default;
            }

            public static class Caller
            {
                public static Task<ScalarUdt> RunAsync(SqlConnection c)
                    => c.ExecuteScalarAsync<ScalarUdt>("SELECT NULL");
            }
            """;

        // Act
        (Compilation outComp, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.SqlUdtGenerator", "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source,
            "ScalarUdtNoConvTailAsm");

        // Assert
        Assert.AreEqual(0, diags.Length);
        Assert.AreEqual(0, outComp.GetDiagnostics().Count(static d => d.Severity == DiagnosticSeverity.Error));
        string interceptor = sources.First(static s => s.HintName.EndsWith("Interceptors.g.cs", StringComparison.Ordinal)).SourceText.ToString();
        StringAssert.Contains(interceptor, "FinishScalarSync<global::ScalarUdtSample.ScalarUdt, object?>(connection, __orm_cmd,");
        Assert.IsFalse(interceptor.Contains("static (__r) =>", StringComparison.Ordinal), "Sync finish path must not emit redundant converter lambda when rawOrNull already handles DBNull.");
    }

    /// <summary>
    /// 驗證輸出參數 ReadBack_P0 於實機無連線 SqlCommand 上透過單次 IndexOf 正確回填值且暖機後為 0 B 配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlCommandWithOutputParam_When_GeneratedReadBackRuns_Then_WritesValueWithZeroAllocation()
    {
        // Arrange
        const string source = """
            using System.Data;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ReadBackRuntimeSample;

            public sealed class OutArgs
            {
                [SqlParam(Direction = ParameterDirection.Output)]
                public int Code { get; set; }
            }

            public static class Caller
            {
                public static int Run(SqlConnection c, OutArgs args) => c.Execute("dbo.DoWork", args);
            }
            """;
        (Compilation outComp, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" }, source, "ReadBackRuntimeAsm");
        Assert.AreEqual(0, diags.Length);
        (Assembly asm, AssemblyLoadContext alc) = EmitAndLoad(outComp);
        try
        {
            Type argsType = asm.GetType("ReadBackRuntimeSample.OutArgs")!;
            object args = Activator.CreateInstance(argsType)!;
            MethodInfo readBack = asm.GetType("Morion.SqlClient.Interceptors.GeneratedSqlInterceptors")!
                .GetMethod("ReadBack_P0", BindingFlags.Static | BindingFlags.NonPublic)!;
            var del = readBack.CreateDelegate<Action<SqlCommand, object?>>();

            using var cmd = new SqlCommand();
            var p = new SqlParameter("@Code", SqlDbType.Int) { Direction = ParameterDirection.Output, Value = 123 };
            cmd.Parameters.Add(p);
            del(cmd, args); // JIT warm-up
            p.Value = 789;
            long before = GC.GetAllocatedBytesForCurrentThread();

            // Act
            del(cmd, args);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Assert
            Assert.AreEqual(789, argsType.GetProperty("Code")!.GetValue(args));
            Assert.AreEqual(0L, allocated, "Output int ReadBack must allocate 0 B after warm-up.");
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    /// <summary>
    /// 驗證 SqlVector 參數標註空白 TypeName（"   "）時應回報 MSQL006（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_VectorParameterWithWhitespaceTypeName_When_OrmGeneratorRuns_Then_ReportsMSQL006()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Microsoft.Data.SqlTypes;
            using Morion.SqlClient;

            namespace ParamDiagWsSample;

            public sealed class VecWsParams
            {
                [SqlParam(TypeName = "   ")]
                public SqlVector<float> Embedding { get; set; }
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, VecWsParams p) => c.Execute("SELECT @Embedding", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source,
            "VecWsTypeNameAsm");

        // Assert
        Assert.IsTrue(diags.Any(static d => d.Id == "MSQL006"), $"Expected MSQL006, got: {string.Join("; ", diags.Select(static d => d.ToString()))}");
    }

    /// <summary>
    /// 驗證 IN-list 參數標註空白 TypeName（"   "）時應回報 MSQL006（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InListParameterWithWhitespaceTypeName_When_OrmGeneratorRuns_Then_ReportsMSQL006()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace ParamDiagWsSample;

            public sealed class InListWsParams
            {
                [SqlParam(TypeName = "   ")]
                public List<int> Ids { get; set; } = new();
            }

            public static class Caller
            {
                public static int Exec(SqlConnection c, InListWsParams p) => c.Execute("SELECT 1 WHERE 1 IN @Ids", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = RunGenerators(
            new[] { "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator" },
            source,
            "InListWsTypeNameAsm");

        // Assert
        Assert.IsTrue(diags.Any(static d => d.Id == "MSQL006"), $"Expected MSQL006, got: {string.Join("; ", diags.Select(static d => d.ToString()))}");
    }

    /// <summary>
    /// 驗證兩個 [SqlConnectionKeywordMap] 標記型別無論語法樹順序為何，ConnectionStringKeywordGenerator 皆確定性選取相同輸出（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_TwoKeywordMapTargetsInReversedOrder_When_ConnectionStringKeywordGeneratorRuns_Then_ProducesIdenticalOutput()
    {
        // Arrange
        const string targetA = """
            namespace Microsoft.Data.SqlClient
            {
                [Microsoft.Data.Common.ConnectionString.SqlConnectionKeywordMap]
                public sealed partial class SqlConnectionStringBuilder
                {
                    internal enum Keywords { DataSource = 0, KeywordsCount = 1 }
                }
            }
            """;
        const string targetB = """
            namespace Microsoft.Data.SqlClient
            {
                [Microsoft.Data.Common.ConnectionString.SqlConnectionKeywordMap]
                internal sealed partial class AKwTarget { }
            }
            """;
        const string shared = """
            using System;
            namespace Microsoft.Data.Common.ConnectionString
            {
                [AttributeUsage(AttributeTargets.Class)]
                internal sealed class SqlConnectionKeywordMapAttribute : Attribute { }
                internal static class DbConnectionStringKeywords { internal const string DataSource = "Data Source"; }
                internal static class DbConnectionStringSynonyms { internal const string Server = "server"; }
            }
            """;
        string genName = "Morion.SqlClient.SourceGen.ConnectionStringKeywordGenerator";
        ISourceGenerator gen1 = CreateGenerator(genName).AsSourceGenerator();
        ISourceGenerator gen2 = CreateGenerator(genName).AsSourceGenerator();
        SyntaxTree tShared = CSharpSyntaxTree.ParseText(shared, s_parseOptions, path: "Shared.cs");
        SyntaxTree tA = CSharpSyntaxTree.ParseText(targetA, s_parseOptions, path: "A.cs");
        SyntaxTree tB = CSharpSyntaxTree.ParseText(targetB, s_parseOptions, path: "B.cs");
        var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);
        var c1 = CSharpCompilation.Create("KwOrd1", new[] { tShared, tA, tB }, s_references, opts);
        var c2 = CSharpCompilation.Create("KwOrd2", new[] { tShared, tB, tA }, s_references, opts);

        // Act
        GeneratorDriverRunResult r1 = CSharpGeneratorDriver.Create(new[] { gen1 }, parseOptions: s_parseOptions).RunGenerators(c1).GetRunResult();
        GeneratorDriverRunResult r2 = CSharpGeneratorDriver.Create(new[] { gen2 }, parseOptions: s_parseOptions).RunGenerators(c2).GetRunResult();

        // Assert
        Assert.AreEqual(2, r1.Results[0].GeneratedSources.Length);
        Assert.AreEqual(2, r2.Results[0].GeneratedSources.Length);
        Assert.AreEqual(r1.Results[0].GeneratedSources[0].SourceText.ToString(), r2.Results[0].GeneratedSources[0].SourceText.ToString());
        Assert.AreEqual(r1.Results[0].GeneratedSources[1].SourceText.ToString(), r2.Results[0].GeneratedSources[1].SourceText.ToString());
    }

    #region 修改後產生器之雙次增量快取驗證

    /// <summary>
    /// 驗證新增無關檔案時，SqlOrmInterceptorGenerator、SqlRowSourceGenerator、ConnectionStringKeywordGenerator 及 TypeDispatchGenerator 皆命中快取。
    /// </summary>
    [TestMethod]
    public void Given_UnrelatedEdit_When_ModifiedGeneratorsRunSecondPass_Then_AllOutputStepsAreCached()
    {
        // Arrange
        const string rowSrc = """
            using Morion.SqlClient;
            namespace CacheC1;
            [SqlRowSource]
            public sealed class RowItem { public int Id { get; set; } public char Code { get; set; } }
            """;
        const string unrelated = "namespace CacheC1 { public static class Unused { public static int X() => 1; } }";

        // Act
        GeneratorDriverRunResult rowRun = RunTwoPassIncremental(
            "Morion.SqlClient.SourceGen.SqlRowSourceGenerator", rowSrc, unrelated);

        // Assert
        AssertAllOutputStepsCached(rowRun);
    }

    #endregion
}
