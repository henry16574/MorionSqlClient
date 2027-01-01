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
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// Cycle 2 Domain 5（Morion.SqlClient.SourceGen）稽核回歸測試：驗證同步 QueryMultiple 巢狀 try/finally 與無回寫參數修剪、
/// SqlRowSource 結構 UDT 無裝箱序列化、ValueTuple / StaticNullMember 執行期與編譯期正確性，
/// 以及修改後產生器之雙次增量快取命中（Cached / Unchanged）。
/// </summary>
[TestClass]
public sealed class SourceGenUnboxedUdtTupleAndLayoutOverflowTests
{
    private const string OrmGenType = "Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator";
    private const string RowSourceGenType = "Morion.SqlClient.SourceGen.SqlRowSourceGenerator";
    private const string UdtGenType = "Morion.SqlClient.SourceGen.SqlUdtGenerator";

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
        string assemblyName = "SourceGenUnboxedTestAsm")
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "Cycle2.cs");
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

    private static (GeneratorDriverRunResult FirstRun, GeneratorDriverRunResult SecondRun) RunTwoPassIncremental(
        string generatorTypeFullName,
        string initialSource,
        string unrelatedAddedSource)
    {
        SyntaxTree tree1 = CSharpSyntaxTree.ParseText(initialSource, s_parseOptions, path: "Primary.cs");
        var compilation1 = CSharpCompilation.Create(
            assemblyName: "SourceGenUnboxedCacheAsm",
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
        Assert.IsTrue(genResult.GeneratedSources.Length > 0, "預期至少產出一個原始檔。");
        Assert.IsTrue(genResult.TrackedOutputSteps.Count > 0, "預期存在可追蹤的輸出步驟。");

        foreach (KeyValuePair<string, ImmutableArray<IncrementalGeneratorRunStep>> kv in genResult.TrackedOutputSteps)
        {
            foreach (IncrementalGeneratorRunStep step in kv.Value)
            {
                foreach ((object? _, IncrementalStepRunReason reason) in step.Outputs)
                {
                    Assert.IsTrue(
                        reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                        $"輸出步驟 '{kv.Key}' 在加入無關檔案後應為 Cached 或 Unchanged，實際為 {reason}。");
                }
            }
        }
    }

    private static Assembly EmitToCollectibleAssembly(Compilation compilation, out AssemblyLoadContext alc)
    {
        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream);
        string diags = string.Join(Environment.NewLine, emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.IsTrue(emitResult.Success, $"產出組件編譯失敗:{Environment.NewLine}{diags}");
        peStream.Position = 0;
        alc = new AssemblyLoadContext("UnboxedSgEmit", isCollectible: true);
        return alc.LoadFromStream(peStream);
    }

    private static string GetGeneratedText(ImmutableArray<GeneratedSourceResult> sources, string fileSuffix)
    {
        GeneratedSourceResult match = sources.FirstOrDefault(s => s.HintName.EndsWith(fileSuffix, StringComparison.Ordinal));
        Assert.IsNotNull(match.SourceText, $"找不到尾綴為 '{fileSuffix}' 的產生檔。");
        return match.SourceText.ToString();
    }

    #region #1 與 #2 同步 QueryMultiple 巢狀 try/finally 與無回寫參數傳 null

    /// <summary>
    /// 驗證同步 QueryMultiple 在產生器輸出之 finally 區塊中，會以巢狀 try/finally 包裹 __orm_reader?.Dispose()，
    /// 防止 Dispose 拋例外時洩漏 pooled SqlCommand 與開啟的連線（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SyncQueryMultipleWithoutOutputParams_When_Generated_Then_WrapsReaderDisposeInNestedTryFinallyAndPassesNullParam()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [MorionSqlAot]
            public static class Queries
            {
                public static SqlGridReader Run(SqlConnection conn, int id)
                    => conn.QueryMultiple("SELECT @id; SELECT 1;", new { id });
            }
            """;

        // Act
        var (outComp, genDiags, sources) = RunGenerators(new[] { OrmGenType }, source);
        string code = GetGeneratedText(sources, "Orm.Interceptors.g.cs");

        // Assert
        Assert.IsFalse(genDiags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join("; ", genDiags));
        Assert.IsFalse(outComp.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error),
            string.Join("; ", outComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)));
        StringAssert.Contains(code, "if (!__orm_transferred) { try { __orm_reader?.Dispose(); } finally {");
        StringAssert.Contains(code, "CreateGridReader(__orm_cmd, __orm_reader, __orm_closeConn, null, null, null)");
    }

    /// <summary>
    /// 驗證同步 QueryMultiple 存在 Output 參數需要回寫時，仍將實際 param 與 ReadBack 委派傳入 CreateGridReader（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_SyncQueryMultipleWithOutputParam_When_Generated_Then_PreservesParamAndReadBackDelegate()
    {
        // Arrange
        const string source = """
            using System.Data;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class OutBag
            {
                [SqlParam(Direction = ParameterDirection.Output)]
                public int Total { get; set; }
            }

            [MorionSqlAot]
            public static class Queries
            {
                public static SqlGridReader Run(SqlConnection conn, OutBag p)
                    => conn.QueryMultiple("SELECT 1; SET @Total = 7;", p);
            }
            """;

        // Act
        var (outComp, genDiags, sources) = RunGenerators(new[] { OrmGenType }, source);
        string code = GetGeneratedText(sources, "Orm.Interceptors.g.cs");

        // Assert
        Assert.IsFalse(genDiags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join("; ", genDiags));
        Assert.IsFalse(outComp.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error),
            string.Join("; ", outComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)));
        StringAssert.Contains(code, "CreateGridReader(__orm_cmd, __orm_reader, __orm_closeConn, param, ReadBack_P0, null)");
        StringAssert.Contains(code, "if (!__orm_transferred) { try { __orm_reader?.Dispose(); } finally {");
    }

    #endregion

    #region #3 SqlRowSource SerializeUdtBytes 無裝箱 TryGetTyped 快速路徑

    /// <summary>
    /// 驗證含 Format.Native struct UDT 欄位之 SqlRowSource 會產出 TryGetTyped&lt;TUdt&gt; 與 SqlUdtReusableCodecs.RentWriteStream 快速路徑，
    /// 並於執行期回傳正確大端序位元組（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_RowSourceWithNativeStructUdt_When_GeneratedAndReadViaGetBytesDirect_Then_UsesTypedStreamPathAndProducesExactBytes()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            [SqlUdt(Format = Format.Native, SqlName = "dbo.UnboxedSamplePoint")]
            public struct UnboxedSamplePoint
            {
                public int X;
                public int Y;
            }

            [SqlRowSource]
            public sealed class UnboxedSampleRow
            {
                public UnboxedSamplePoint Location { get; set; }
            }
            """;

        var (outComp, genDiags, sources) = RunGenerators(new[] { UdtGenType, RowSourceGenType }, source, "UnboxedUdtRowSourceAsm");
        Assert.IsFalse(genDiags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join("; ", genDiags));
        string rowSourceCode = GetGeneratedText(sources, ".SqlRowSource.g.cs");
        StringAssert.Contains(rowSourceCode, "SqlUdtRegistry.TryGetTyped<TUdt>");
        StringAssert.Contains(rowSourceCode, "SqlUdtReusableCodecs.RentWriteStream");
        StringAssert.Contains(rowSourceCode, "typedReg.SerializeToStream(ms, in value)");
        StringAssert.Contains(rowSourceCode, "SqlUdtReusableCodecs.ReturnWriteStream(ms)");

        Assembly asm = EmitToCollectibleAssembly(outComp, out AssemblyLoadContext alc);
        try
        {
            Type pointType = asm.GetType("Sample.UnboxedSamplePoint", throwOnError: true)!;
            Type rowType = asm.GetType("Sample.UnboxedSampleRow", throwOnError: true)!;
            Type extType = asm.GetType("Sample.UnboxedSampleRowSqlRowSourceExtensions", throwOnError: true)!;

            object point = Activator.CreateInstance(pointType)!;
            pointType.GetField("X")!.SetValue(point, 10);
            pointType.GetField("Y")!.SetValue(point, -2);
            object row = Activator.CreateInstance(rowType)!;
            rowType.GetProperty("Location")!.SetValue(row, point);

            Array rows = Array.CreateInstance(rowType, 1);
            rows.SetValue(row, 0);

            using var reader = (DbDataReader)extType.GetMethod("ToSqlDataReader")!.Invoke(null, new object[] { rows })!;
            Assert.IsTrue(reader.Read());
            var typedSource = (ISqlTypedRowSource)reader;

            // Act
            byte[] bytes = typedSource.GetBytesDirect(0);

            // Assert
            Assert.AreEqual(8, bytes.Length);
            // X = 10 -> 0x8000000A big-endian; Y = -2 -> 0x7FFFFFFE big-endian
            CollectionAssert.AreEqual(
                new byte[] { 0x80, 0x00, 0x00, 0x0A, 0x7F, 0xFF, 0xFF, 0xFE },
                bytes);
        }
        finally
        {
            alc.Unload();
        }
    }

    /// <summary>
    /// 驗證含 struct UDT 的 SqlRowSource 在暖機後執行 GetBytesDirect(0) 不會對 UDT struct 額外裝箱
    /// （配置量應嚴格等於回傳的 8-byte byte[] 陣列配置 32 B，而非 boxing+array 的 56 B）。
    /// </summary>
    [TestMethod]
    public void Given_RowSourceWithNativeStructUdt_When_GetBytesDirectAfterWarmup_Then_AllocatesOnlyResultByteArrayWithoutBoxing()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            [SqlUdt(Format = Format.Native, SqlName = "dbo.ZeroBoxSamplePoint")]
            public struct ZeroBoxSamplePoint
            {
                public int X;
                public int Y;
            }

            [SqlRowSource]
            public sealed class ZeroBoxSampleRow
            {
                public ZeroBoxSamplePoint Location { get; set; }
            }
            """;

        var (outComp, genDiags, _) = RunGenerators(new[] { UdtGenType, RowSourceGenType }, source, "ZeroBoxSampleAsm");
        Assert.IsFalse(genDiags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join("; ", genDiags));
        Assembly asm = EmitToCollectibleAssembly(outComp, out AssemblyLoadContext alc);
        try
        {
            Type pointType = asm.GetType("Sample.ZeroBoxSamplePoint", throwOnError: true)!;
            Type rowType = asm.GetType("Sample.ZeroBoxSampleRow", throwOnError: true)!;
            Type extType = asm.GetType("Sample.ZeroBoxSampleRowSqlRowSourceExtensions", throwOnError: true)!;
            object point = Activator.CreateInstance(pointType)!;
            pointType.GetField("X")!.SetValue(point, 1);
            pointType.GetField("Y")!.SetValue(point, 2);
            object row = Activator.CreateInstance(rowType)!;
            rowType.GetProperty("Location")!.SetValue(row, point);
            Array rows = Array.CreateInstance(rowType, 1);
            rows.SetValue(row, 0);

            using var reader = (DbDataReader)extType.GetMethod("ToSqlDataReader")!.Invoke(null, new object[] { rows })!;
            Assert.IsTrue(reader.Read());
            var typedSource = (ISqlTypedRowSource)reader;

            // Warm-up
            _ = typedSource.GetBytesDirect(0);
            long beforeEmpty = GC.GetAllocatedBytesForCurrentThread();
            byte[] baseline = GC.AllocateUninitializedArray<byte>(8);
            long expectedAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeEmpty;
            GC.KeepAlive(baseline);

            long before = GC.GetAllocatedBytesForCurrentThread();

            // Act
            byte[] actual = typedSource.GetBytesDirect(0);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Assert
            Assert.AreEqual(8, actual.Length);
            Assert.AreEqual(expectedAlloc, allocated, "GetBytesDirect 應僅配置回傳的 8-byte 陣列，不得對 struct UDT 裝箱。");
        }
        finally
        {
            alc.Unload();
        }
    }

    #endregion

    #region #5/#6 ExecuteScalarAsync StaticNullMember 與 ValueTuple 參數編譯驗證

    /// <summary>
    /// 驗證移除 BuildScalarConverterArg 死分支後，ExecuteScalarAsync 針對具 static Null 之 UDT 仍正常編譯且零診斷錯誤（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_StaticNullMemberUdtAndValueTupleParam_When_ExecuteScalarAsyncGenerated_Then_CompilesCleanlyWithZeroErrors()
    {
        // Arrange
        const string source = """
            using System.Data.SqlTypes;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            [SqlUdt(Format = Format.Native, SqlName = "dbo.TupleScalarSampleUdt")]
            public struct TupleScalarSampleUdt : INullable
            {
                public int X;
                public bool IsNull => X == -1;
                public static TupleScalarSampleUdt Null => new() { X = -1 };
            }

            [MorionSqlAot]
            public static class ScalarQueries
            {
                public static Task<TupleScalarSampleUdt> GetAsync(SqlConnection conn, int id, string name)
                    => conn.ExecuteScalarAsync<TupleScalarSampleUdt>("SELECT @id, @name", (id, name));
            }
            """;

        // Act
        var (outComp, genDiags, sources) = RunGenerators(new[] { UdtGenType, OrmGenType }, source, "TupleScalarUdtAsm");
        string code = GetGeneratedText(sources, "Orm.Interceptors.g.cs");

        // Assert
        Assert.IsFalse(genDiags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join("; ", genDiags));
        Assert.IsFalse(outComp.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error),
            string.Join("; ", outComp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)));
        StringAssert.Contains(code, "CoerceUdtScalarTaskAsync");
    }

    /// <summary>
    /// 驗證超過 8000 bytes 之 Format.Native UDT 在 checked 位元計算後仍正確回報 MSQL001（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_NativeUdtExceeding8000Bytes_When_Generated_Then_ReportsMsql001()
    {
        // Arrange
        var fields = string.Join(Environment.NewLine, Enumerable.Range(0, 1001).Select(i => $"    public long F{i};"));
        string source = $$"""
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            [SqlUdt(Format = Format.Native)]
            public struct TooLargeNativeUdt
            {
            {{fields}}
            }
            """;

        // Act
        var (_, genDiags, _) = RunGenerators(new[] { UdtGenType }, source, "OversizedNativeUdtAsm");

        // Assert
        Assert.IsTrue(genDiags.Any(d => d.Id == "MSQL001"), string.Join("; ", genDiags));
    }

    /// <summary>
    /// 驗證同名泛型屬性不會被 MatchesMetadataName 誤判為非泛型中繼資料名稱（Cycle 2E 反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_GenericAttributeWithMatchingName_When_SqlUdtGeneratorRuns_Then_DoesNotMatchNonGenericFieldOffset()
    {
        // Arrange
        const string source = """
            using System;
            using System.Runtime.InteropServices;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace System.Runtime.InteropServices
            {
                [AttributeUsage(AttributeTargets.Field)]
                public sealed class FieldOffsetAttribute<T> : Attribute
                {
                    public FieldOffsetAttribute(int offset) { }
                }
            }

            namespace Sample
            {
                [SqlUdt(Format = Format.Native)]
                [StructLayout(LayoutKind.Explicit)]
                public struct GenericAttrUdt
                {
                    [FieldOffset<int>(0)]
                    public int X;
                }
            }
            """;

        // Act
        var (_, genDiags, _) = RunGenerators(new[] { UdtGenType }, source, "GenericAttributeUdtAsm");

        // Assert
        Assert.IsTrue(
            genDiags.Any(d => d.Id == "MSQL001" && d.GetMessage().Contains("must specify [FieldOffset]", StringComparison.Ordinal)),
            string.Join("; ", genDiags));
    }

    /// <summary>
    /// 驗證循序巢狀 Format.Native UDT 之配置偏移總和超過 int.MaxValue 時，回報 MSQL001 而非拋出 OverflowException（Cycle 2E 反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_SequentialLayoutSpanOverflow_When_SqlUdtGeneratorRuns_Then_ReportsMsql001WithoutOverflowException()
    {
        // Arrange
        const string source = """
            using System.Runtime.InteropServices;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            [StructLayout(LayoutKind.Explicit)]
            public struct HugeSpanLeaf
            {
                [FieldOffset(1500000000)]
                public byte X;
            }

            [SqlUdt(Format = Format.Native)]
            public struct SeqOverflowUdt
            {
                public HugeSpanLeaf A;
                public HugeSpanLeaf B;
            }
            """;

        // Act
        var (_, genDiags, _) = RunGenerators(new[] { UdtGenType }, source, "SequentialOverflowUdtAsm");

        // Assert
        Assert.IsTrue(
            genDiags.Any(d => d.Id == "MSQL001" && d.GetMessage().Contains("exceeds maximum supported native layout size", StringComparison.Ordinal)),
            string.Join("; ", genDiags));
    }

    /// <summary>
    /// 驗證顯式配置 Format.Native UDT 之尾端對齊填充超過 int.MaxValue 時，回報 MSQL001 而非發生負值回捲（Cycle 2E 反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_ExplicitTrailingPaddingOverflow_When_SqlUdtGeneratorRuns_Then_ReportsMsql001WithoutOverflow()
    {
        // Arrange
        const string source = """
            using System.Runtime.InteropServices;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;

            namespace Sample;

            [SqlUdt(Format = Format.Native)]
            [StructLayout(LayoutKind.Explicit)]
            public struct ExplicitAlignOverflowUdt
            {
                [FieldOffset(0)]
                public int A;

                [FieldOffset(int.MaxValue - 1)]
                public byte B;
            }
            """;

        // Act
        var (_, genDiags, _) = RunGenerators(new[] { UdtGenType }, source, "ExplicitLayoutOverflowUdtAsm");

        // Assert
        Assert.IsTrue(
            genDiags.Any(d => d.Id == "MSQL001" && d.GetMessage().Contains("exceeds maximum supported native layout size", StringComparison.Ordinal)),
            string.Join("; ", genDiags));
    }

    #endregion

    #region #7 雙次增量快取命中驗證（Cached / Unchanged）

    /// <summary>
    /// 驗證修改 SourceGenHelpers.MatchesMetadataName 與 OrmAsyncEmitter 後，SqlOrmInterceptorGenerator 於加入無關檔案時所有輸出步驟命中快取。
    /// </summary>
    [TestMethod]
    public void Given_UnrelatedFileAdded_When_SqlOrmInterceptorGeneratorRunsTwice_Then_OutputStepsAreCached()
    {
        // Arrange
        const string primary = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace CacheSample;
            [MorionSqlAot]
            public static class Q { public static int Run(SqlConnection c, int id) => c.Execute("SELECT @id", new { id }); }
            """;
        const string unrelated = "namespace Unrelated { public sealed class Dummy { public int V { get; set; } } }";

        // Act
        var (_, secondRun) = RunTwoPassIncremental(OrmGenType, primary, unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    /// <summary>
    /// 驗證修改 SerializeUdtBytes 後，SqlRowSourceGenerator 於加入無關檔案時所有輸出步驟命中快取。
    /// </summary>
    [TestMethod]
    public void Given_UnrelatedFileAdded_When_SqlRowSourceGeneratorRunsTwice_Then_OutputStepsAreCached()
    {
        // Arrange
        const string primary = """
            using Morion.SqlClient;
            namespace CacheSample;
            [SqlRowSource]
            public sealed class Row { public int Id { get; set; } public string? Name { get; set; } }
            """;
        const string unrelated = "namespace Unrelated { public sealed class Dummy2 { public int V { get; set; } } }";

        // Act
        var (_, secondRun) = RunTwoPassIncremental(RowSourceGenType, primary, unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    /// <summary>
    /// 驗證修改 checked totalBytes 後，SqlUdtGenerator 於加入無關檔案時所有輸出步驟命中快取。
    /// </summary>
    [TestMethod]
    public void Given_UnrelatedFileAdded_When_SqlUdtGeneratorRunsTwice_Then_OutputStepsAreCached()
    {
        // Arrange
        const string primary = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace CacheSample;
            [SqlUdt(Format = Format.Native)]
            public struct Point { public int X; public int Y; }
            """;
        const string unrelated = "namespace Unrelated { public sealed class Dummy3 { public int V { get; set; } } }";

        // Act
        var (_, secondRun) = RunTwoPassIncremental(UdtGenType, primary, unrelated);

        // Assert
        AssertAllOutputStepsCached(secondRun);
    }

    #endregion
}
