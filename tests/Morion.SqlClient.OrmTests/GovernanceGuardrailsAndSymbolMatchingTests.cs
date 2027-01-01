// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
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

/// <summary>
/// 驗證靜態分析與編譯期護欄：測試類別封閉性（CA1852）、
/// 增量產生器零配置符號與泛型 Arity 比對、跨平台 Android 優先判定，以及 TVP 釋放 Fail-Closed 例外防護。
/// </summary>
[TestClass]
public sealed class GovernanceGuardrailsAndSymbolMatchingTests
{
    private static readonly Assembly s_sourceGenAssembly = Assembly.LoadFrom(
        Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll"));

    private static readonly Type s_sourceGenHelpersType =
        s_sourceGenAssembly.GetType("Morion.SqlClient.SourceGen.SourceGenHelpers", throwOnError: true)!;

    private static readonly Func<INamespaceSymbol?, string, bool> s_matchesNamespace =
        s_sourceGenHelpersType
            .GetMethod("MatchesNamespace", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<INamespaceSymbol?, string, bool>>();

    private static readonly Func<INamedTypeSymbol?, string, bool> s_matchesMetadataName =
        s_sourceGenHelpersType
            .GetMethod("MatchesMetadataName", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<INamedTypeSymbol?, string, bool>>();

    private static readonly Func<ImmutableArray<INamedTypeSymbol>, string, bool> s_containsInterface =
        s_sourceGenHelpersType
            .GetMethod("ContainsInterface", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ImmutableArray<INamedTypeSymbol>, string, bool>>();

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

    private static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources) RunOrmGenerator(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "ArityTest.cs");
        var compilation = CSharpCompilation.Create(
            assemblyName: "ArityGenTestAsm",
            syntaxTrees: new[] { tree },
            references: s_references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        Type genType = s_sourceGenAssembly.GetType("Morion.SqlClient.SourceGen.Orm.SqlOrmInterceptorGenerator", throwOnError: true)!;
        var generator = ((IIncrementalGenerator)Activator.CreateInstance(genType)!).AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { generator }, parseOptions: s_parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diags);
        return (diags, driver.GetRunResult().Results[0].GeneratedSources);
    }

    /// <summary>
    /// 測試組件內所有標註 [TestClass] 之具體測試類別皆必須標記為 sealed（正面護欄測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllConcreteTestClassesInAssembly_When_CheckingModifiers_Then_EveryTestClassIsSealed()
    {
        // Arrange
        Type[] types = typeof(GovernanceGuardrailsAndSymbolMatchingTests).Assembly.GetTypes();

        // Act
        string[] unsealedNames = types
            .Where(static t => t is { IsClass: true, IsAbstract: false, IsSealed: false } &&
                               t.IsDefined(typeof(TestClassAttribute), inherit: false))
            .Select(static t => t.FullName ?? t.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.AreEqual(
            0,
            unsealedNames.Length,
            $"所有 [TestClass] 具體類別皆須標記 sealed (CA1852)，未封閉清單: {string.Join(", ", unsealedNames)}");
    }

    /// <summary>
    /// 測試當 Android 與 Linux 旗標同時為 true 時，UserAgent.ResolveOsType 必須優先回傳 Android 且暖機後維持 0 bytes 配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_AndroidAndLinuxFlagsBothTrue_When_ResolveOsType_Then_PrioritizesAndroidWithZeroAllocation()
    {
        // Arrange
        _ = UserAgent.ResolveOsType(isWindows: false, isAndroid: true, isLinux: true, isMacOS: false, isFreeBSD: false);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        string osType = UserAgent.ResolveOsType(isWindows: false, isAndroid: true, isLinux: true, isMacOS: false, isFreeBSD: false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual("Android", osType);
        Assert.AreEqual(0L, allocated, "ResolveOsType 暖機後不得產生任何託管堆積配置。");
    }

    /// <summary>
    /// 測試當所有已知作業系統旗標皆為 false 時，UserAgent.ResolveOsType 應安全回退至 Unknown 且維持 0 bytes 配置（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllPlatformFlagsFalse_When_ResolveOsType_Then_ReturnsUnknownWithZeroAllocation()
    {
        // Arrange
        _ = UserAgent.ResolveOsType(isWindows: false, isAndroid: false, isLinux: false, isMacOS: false, isFreeBSD: false);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        string osType = UserAgent.ResolveOsType(isWindows: false, isAndroid: false, isLinux: false, isMacOS: false, isFreeBSD: false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual("Unknown", osType);
        Assert.AreEqual(0L, allocated);
        Assert.AreEqual(OperatingSystem.IsAndroid(), OsConstants.IsAndroid);
    }

    /// <summary>
    /// 測試 SourceGenHelpers 之命名空間、完整型別與介面比對在命中時皆維持 0 bytes 託管配置（正面零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_MatchingRoslynSymbols_When_MatchingNamespaceAndInterface_Then_ReturnsTrueWithZeroAllocation()
    {
        // Arrange
        const string source = """
            using System.IO;
            using Microsoft.SqlServer.Server;

            namespace Morion.SqlClient
            {
                public struct SampleUdt : IBinarySerialize
                {
                    public void Read(BinaryReader r) { }
                    public void Write(BinaryWriter w) { }
                }
            }
            """;
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions);
        var compilation = CSharpCompilation.Create("ZeroAllocSymAsm", new[] { tree }, s_references);
        INamedTypeSymbol udtType = compilation.GetTypeByMetadataName("Morion.SqlClient.SampleUdt")!;
        INamespaceSymbol ns = udtType.ContainingNamespace;
        ImmutableArray<INamedTypeSymbol> allInterfaces = udtType.AllInterfaces;

        _ = s_matchesNamespace(ns, "Morion.SqlClient");
        _ = s_matchesMetadataName(udtType, "Morion.SqlClient.SampleUdt");
        _ = s_containsInterface(allInterfaces, "Microsoft.SqlServer.Server.IBinarySerialize");

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool nsOk = s_matchesNamespace(ns, "Morion.SqlClient");
        bool typeOk = s_matchesMetadataName(udtType, "Morion.SqlClient.SampleUdt");
        bool ifaceOk = s_containsInterface(allInterfaces, "Microsoft.SqlServer.Server.IBinarySerialize");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(nsOk);
        Assert.IsTrue(typeOk);
        Assert.IsTrue(ifaceOk);
        Assert.AreEqual(0L, allocated, "符號階層比對暖機後不得產生任何字串拼接或託管配置。");
    }

    /// <summary>
    /// 測試 SourceGenHelpers 面對前綴偽造命名空間、泛型 Arity 不符或未實作介面時，皆安全回傳 false 且維持 0 bytes 配置（反面零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_MismatchedNamespaceOrGenericArity_When_MatchingSymbols_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        const string source = """
            namespace FakePrefix.Morion.SqlClient
            {
                public sealed class GenericFake<T> { }
            }
            """;
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions);
        var compilation = CSharpCompilation.Create("ZeroAllocNegSymAsm", new[] { tree }, s_references);
        INamedTypeSymbol genericType = compilation.GetTypeByMetadataName("FakePrefix.Morion.SqlClient.GenericFake`1")!;
        INamespaceSymbol fakeNs = genericType.ContainingNamespace;
        ImmutableArray<INamedTypeSymbol> allInterfaces = genericType.AllInterfaces;

        _ = s_matchesNamespace(fakeNs, "Morion.SqlClient");
        _ = s_matchesMetadataName(genericType, "FakePrefix.Morion.SqlClient.GenericFake");
        _ = s_containsInterface(allInterfaces, "Microsoft.SqlServer.Server.IBinarySerialize");

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool nsMatch = s_matchesNamespace(fakeNs, "Morion.SqlClient");
        bool typeMatch = s_matchesMetadataName(genericType, "FakePrefix.Morion.SqlClient.GenericFake");
        bool ifaceMatch = s_containsInterface(allInterfaces, "Microsoft.SqlServer.Server.IBinarySerialize");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(nsMatch);
        Assert.IsFalse(typeMatch);
        Assert.IsFalse(ifaceMatch);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試當匿名函式經隱式轉換為 System.Linq.Expressions 下雙泛型參數類別（Arity=2）或巢狀 Expression 類別時，不應誤發 MSQL003（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_TwoArityOrNestedClassNamedExpressionWithImplicitConversion_When_RunningOrmInterceptorGenerator_Then_InterceptsWithoutMsql003()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace System.Linq.Expressions
            {
                public sealed class Expression<T1, T2>
                {
                    public static implicit operator Expression<T1, T2>(Func<T1, T2> _) => new();
                }

                public static class Wrapper
                {
                    public sealed class Expression<T>
                    {
                        public static implicit operator Expression<T>(Func<T, int> _) => new();
                    }
                }
            }

            namespace SampleApp
            {
                public static class Runner
                {
                    public static void Run()
                    {
                        System.Linq.Expressions.Expression<SqlConnection, int> conv2 =
                            (SqlConnection conn) => conn.Execute("DELETE FROM dbo.Items WHERE Id = 1");
                        System.Linq.Expressions.Wrapper.Expression<SqlConnection> nestedConv =
                            (SqlConnection conn) => conn.Execute("DELETE FROM dbo.Items WHERE Id = 2");
                        _ = conv2;
                        _ = nestedConv;
                    }
                }
            }
            """;

        // Act
        (ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> sources) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(0, diags.Length, $"非標準表達式樹之雙泛型類別或巢狀類別轉換不應觸發 MSQL003，實際診斷: {string.Join("; ", diags)}");
        Assert.IsTrue(sources.Length > 0, "應成功產出 ORM 攔截器程式碼。");
    }

    /// <summary>
    /// 測試當呼叫真正位於 System.Linq.Expressions.Expression&lt;TDelegate&gt; 表達式樹內時，應精準回報 MSQL003 診斷（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_GenuineLinqExpressionTree_When_RunningOrmInterceptorGenerator_Then_ReportsMsql003Diagnostic()
    {
        // Arrange
        const string source = """
            using System;
            using System.Linq.Expressions;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace SampleApp
            {
                public static class Runner
                {
                    public static Expression<Func<SqlConnection, int>> Build() =>
                        conn => conn.Execute("DELETE FROM dbo.Items WHERE Id = 1");
                }
            }
            """;

        // Act
        (ImmutableArray<Diagnostic> diags, _) = RunOrmGenerator(source);

        // Assert
        Assert.AreEqual(1, diags.Length);
        Assert.AreEqual("MSQL003", diags[0].Id);
    }

    /// <summary>
    /// 測試 DisposeTvpReaders 遇到單一 Reader 拋出一般可捕捉例外時，仍繼續釋放後續 Reader（正面韌性測試）。
    /// </summary>
    [TestMethod]
    public void Given_ReaderThrowingCatchableException_When_DisposeTvpReaders_Then_RemainingReadersAreStillDisposed()
    {
        // Arrange
        var faulty = new TrackingTvpReader(new InvalidOperationException("transient dispose error"));
        var healthy = new TrackingTvpReader(exceptionToThrow: null);
        var list = new List<DbDataReader>(2) { faulty, healthy };

        // Act
        SqlOrmRuntime.DisposeTvpReaders(list);

        // Assert
        Assert.IsTrue(faulty.DisposeCalled);
        Assert.IsTrue(healthy.DisposeCalled);
    }

    /// <summary>
    /// 測試 DisposeTvpReaders 遇到不可吞沒之致命例外（OutOfMemoryException）時，嚴禁以空 catch 靜默吞沒（反面 Fail-Closed 測試）。
    /// </summary>
    [TestMethod]
    public void Given_ReaderThrowingOutOfMemoryException_When_DisposeTvpReaders_Then_PropagatesFatalException()
    {
        // Arrange
        var fatalReader = new TrackingTvpReader(new OutOfMemoryException("simulated fatal OOM"));
        var list = new List<DbDataReader>(1) { fatalReader };

        // Act & Assert
        Assert.ThrowsException<OutOfMemoryException>(() => SqlOrmRuntime.DisposeTvpReaders(list));
    }

    /// <summary>
    /// 測試 DisposeTvpReaders 處理空集合與 null 時，暖機後維持 0 bytes 託管配置（零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_EmptyOrNullReaderList_When_DisposeTvpReaders_Then_AllocatesZeroBytes()
    {
        // Arrange
        var emptyList = new List<DbDataReader>(0);
        SqlOrmRuntime.DisposeTvpReaders(null);
        SqlOrmRuntime.DisposeTvpReaders(emptyList);

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SqlOrmRuntime.DisposeTvpReaders(null);
        SqlOrmRuntime.DisposeTvpReaders(emptyList);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, "DisposeTvpReaders 於空集合與 null 路徑不得產生任何託管配置。");
    }

    private sealed class TrackingTvpReader : DbDataReader
    {
        private readonly Exception? _exceptionToThrow;

        public TrackingTvpReader(Exception? exceptionToThrow) => _exceptionToThrow = exceptionToThrow;

        public bool DisposeCalled { get; private set; }

        protected override void Dispose(bool disposing)
        {
            DisposeCalled = true;
            if (disposing && _exceptionToThrow is not null)
            {
                throw _exceptionToThrow;
            }
            base.Dispose(disposing);
        }

        public override int Depth => 0;
        public override int FieldCount => 0;
        public override bool HasRows => false;
        public override bool IsClosed => DisposeCalled;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override string GetString(int ordinal) => string.Empty;
        public override object GetValue(int ordinal) => DBNull.Value;
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
        public override bool Read() => false;
    }
}
