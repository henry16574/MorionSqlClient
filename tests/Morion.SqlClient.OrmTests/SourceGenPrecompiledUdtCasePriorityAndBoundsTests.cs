using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供驗證靜態欄位 <c>Null</c> 哨兵註冊與 ORM <c>NULL</c> 水合之測試 UDT。</summary>
[SqlUdt(SqlName = "dbo.StaticFieldNullSentinelUdt", Format = Format.UserDefined, MaxByteSize = 32)]
public struct StaticFieldNullSentinelUdt : IBinarySerialize, INullable
{
    private bool _isNull;
    public int Code { get; set; }
    public StaticFieldNullSentinelUdt(int code) { _isNull = false; Code = code; }
    public static readonly StaticFieldNullSentinelUdt Null = new() { _isNull = true };
    public bool IsNull => _isNull;
    public void Read(BinaryReader r) { _isNull = r.ReadBoolean(); Code = r.ReadInt32(); }
    public void Write(BinaryWriter w) { w.Write(_isNull); w.Write(Code); }
}

/// <summary>供驗證顯式實作 <see cref="INullable"/> 之非裝箱退回測試結構。</summary>
public struct ExplicitINullableStructUdt : INullable
{
    private readonly bool _isNull;
    public int Number { get; }
    public ExplicitINullableStructUdt(int number, bool isNull = false) { Number = number; _isNull = isNull; }
    bool INullable.IsNull => _isNull;
}

/// <summary>供驗證可空位元組陣列 <c>byte[]?</c> 分類為 <c>VarBinary(-1)</c> 之測試資料列。</summary>
[SqlRowSource]
public sealed class NullableBlobColumnRow { public byte[]? Data { get; set; } }

/// <summary>供驗證 <see cref="INullable"/>、<see cref="Half"/>、<c>SqlTypes</c>、JSON、XML、Vector 與 UDT 映射之測試資料列。</summary>
[SqlRowSource]
public sealed class RichSqlTypesColumnRow
{
    public Half Score { get; set; }
    public SqlInt32 Qty { get; set; } = SqlInt32.Null;
    public SqlDecimal Price { get; set; } = SqlDecimal.Null;
    public SqlString Label { get; set; } = SqlString.Null;
    public SqlBytes Payload { get; set; } = SqlBytes.Null;
    public SqlChars Chars { get; set; } = SqlChars.Null;
    public SqlJson Doc { get; set; } = SqlJson.Null;
    public SqlXml Xml { get; set; } = SqlXml.Null;
    public SqlVector<float> Vec32 { get; set; } = SqlVector<float>.CreateNull(3);
    public SqlVector<Half> Vec16 { get; set; } = SqlVector<Half>.CreateNull(2);
    public StaticFieldNullSentinelUdt Loc { get; set; } = StaticFieldNullSentinelUdt.Null;
    public ExplicitINullableStructUdt ExplicitVal { get; set; } = new(0, isNull: true);
}

/// <summary>供驗證大小寫碰撞欄位優先順序與讀取器狀態機之測試資料列。</summary>
[SqlRowSource]
public sealed class CaseCollidingColumnRow
{
    [SqlColumn("id", Order = 0)] public int Lower { get; set; }
    [SqlColumn("ID", Order = 1)] public int Upper { get; set; }
}

/// <summary>供驗證 <c>ulong</c> 旗標列舉對負數 <c>BIGINT</c> 轉換之測試列舉。</summary>
[Flags]
public enum UnsignedLongFlagsEnum : ulong { None = 0UL, Low = 1UL, HighBit = 0x8000_0000_0000_0000UL, AllBits = ulong.MaxValue }

/// <summary>供驗證非可空列舉輸出參數收到 <c>DBNull</c> 時重設為 <c>default</c> 之測試列舉。</summary>
public enum ExecutionRunModeEnum { Idle = 0, Active = 1 }

/// <summary>供驗證列舉輸出參數在 <c>DBNull</c> 回寫時重設為預設值之參數模型。</summary>
public sealed class EnumInputOutputParamBag
{
    [SqlParam(Direction = ParameterDirection.InputOutput)] public ExecutionRunModeEnum Mode { get; set; } = ExecutionRunModeEnum.Active;
    [SqlParam(Direction = ParameterDirection.InputOutput)] public int Num { get; set; } = 77;
}

/// <summary>供驗證具可設定屬性之 UDT <c>NULL</c> 水合 DTO。</summary>
[SqlMap]
public sealed class UdtConstructorPlaceDto
{
    public int Id { get; set; }
    public StaticFieldNullSentinelUdt Loc { get; set; } = new(99);
    public StaticFieldNullSentinelUdt? OptLoc { get; set; } = new(55);
}

/// <summary>供驗證建構子參數之 UDT <c>NULL</c> 水合 Record。</summary>
public sealed record UdtConstructorPlaceRecord(int Id, StaticFieldNullSentinelUdt Loc, StaticFieldNullSentinelUdt? OptLoc);

/// <summary>供驗證 ORM 對應器精確大小寫欄位優先順序之 DTO。</summary>
[SqlMap]
public sealed class ExactCasePriorityDto
{
    public int Id { get; set; }
    [SqlColumn("code")] public int LowerCode { get; set; }
    [SqlColumn("CODE")] public int UpperCode { get; set; }
}

/// <summary>
/// 驗證第五輪審查修復之 SourceGen 全部 9 項缺陷（#1–#9 與 <c>ExecuteScalarAsync&lt;TUdt&gt;</c> 同步／非同步對齊）：
/// 跨組件 <c>internal</c> 欄位 <c>[UnsafeAccessor]</c>、<c>byte[]?</c> <c>VarBinary(-1)</c> 分類、
/// <see cref="INullable"/> 與 <c>SqlTypes</c>/JSON/XML/Vector/UDT 映射、二進位區段與 <c>char[]</c>/<see cref="Half"/> 參數繫結、
/// <c>TypeDispatchGenerator</c> TVP 型別推論、<c>ulong</c> 列舉負數與 <c>checkOverflow</c> 防護及 <c>DBNull</c> 輸出重設、
/// 靜態欄位／屬性 <c>TUdt.Null</c> 水合、文化無關 <c>FieldRef_*</c> 決定性排序與 <c>MaxByteSize</c>／對齊結構重疊驗證，
/// 以及 <c>GetOrdinal</c> 精確大小寫優先、<c>NextResult</c> 狀態清理與 <c>HasRows</c> 延遲窺視。
/// </summary>
[TestClass]
public sealed class SourceGenPrecompiledUdtCasePriorityAndBoundsTests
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

    private static byte[] CompileToPeBytes(string assemblyName, string source, bool includeUdtGenerator = false)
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
        return ms.ToArray();
    }

    private static (Compilation OutputCompilation, ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<GeneratedSourceResult> GeneratedSources) RunGenerators(
        string source,
        bool includeRowSourceAndUdt = false,
        bool checkOverflow = false,
        params MetadataReference[] extraReferences)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, s_parseOptions, path: "PrecompCaseTestInput.cs");
        MetadataReference[] allRefs = extraReferences.Length == 0
            ? s_references
            : s_references.Concat(extraReferences).ToArray();

        var compilation = CSharpCompilation.Create(
            assemblyName: "PrecompCaseTestAsm",
            syntaxTrees: new[] { tree },
            references: allRefs,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                checkOverflow: checkOverflow,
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

    private static IEnumerable<SqlDataRecord> YieldSampleSqlDataRecords()
    {
        var rec = new SqlDataRecord(new SqlMetaData("Id", SqlDbType.Int));
        rec.SetInt32(0, 1);
        yield return rec;
    }

    private static IEnumerable<CaseCollidingColumnRow> YieldEmptySampleRows() { yield break; }

    private static IEnumerable<CaseCollidingColumnRow> YieldTwoSampleRows()
    {
        yield return new CaseCollidingColumnRow { Lower = 101, Upper = 1001 };
        yield return new CaseCollidingColumnRow { Lower = 202, Upper = 2002 };
    }

    #region #1 跨組件公開巢狀 struct 之 internal 欄位 [UnsafeAccessor]

    /// <summary>驗證外部組件公開 struct 含非公開 internal 欄位嵌入 Format.Native UDT 時，應產出 [UnsafeAccessor] 且零錯誤零警告編譯。</summary>
    [TestMethod]
    public void Given_CrossAssemblyPublicNestedStructWithInternalField_When_SqlUdtGeneratorRuns_Then_EmitsUnsafeAccessorAndCompilesCleanly()
    {
        // Arrange
        const string extSource = """
            namespace ExtNativeLayoutLib;
            public struct CrossLayoutInner { public int A; internal int SecretB; public CrossLayoutInner(int a, int b) { A = a; SecretB = b; } }
            """;
        byte[] extPe = CompileToPeBytes("ExtNativeLayoutAsm", extSource);
        MetadataReference extRef = MetadataReference.CreateFromImage(extPe);
        const string consumerSource = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace LayoutConsumerApp;
            [SqlUdt(SqlName = "dbo.OuterCrossNativeUdt", Format = Format.Native)]
            public struct OuterCrossNativeUdt { public ExtNativeLayoutLib.CrossLayoutInner Inner; }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, ImmutableArray<GeneratedSourceResult> sources) =
            RunGenerators(consumerSource, includeRowSourceAndUdt: true, checkOverflow: false, extRef);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
        string code = GetGeneratedText(sources, "__MorionSqlClientUdtRegistrations.g.cs");
        StringAssert.Contains(code, "UnsafeAccessorKind.Field, Name = \"SecretB\"");
    }

    #endregion

    #region #2 SqlRowSource 可空 byte[]? 欄位分類

    /// <summary>驗證 [SqlRowSource] 之可空 byte[]? 屬性應分類為 SqlDbType.VarBinary（MaxLength = -1）而非 SqlDbType.Variant。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithNullableByteArray_When_InspectingSchemaAndValues_Then_MapsToVarBinaryMax()
    {
        // Arrange
        byte[] largePayload = new byte[9000];
        largePayload[0] = 0xAB;
        largePayload[8999] = 0xCD;
        NullableBlobColumnRow[] rows =
        {
            new() { Data = largePayload },
            new() { Data = null }
        };
        using DbDataReader reader = rows.ToSqlDataReader();
        var typed = (ISqlTypedRowSource)reader;

        // Act
        bool firstRead = reader.Read();
        bool firstIsNull = reader.IsDBNull(0);
        byte[] firstDirect = typed.GetBytesDirect(0);
        bool secondRead = reader.Read();
        bool secondIsNull = reader.IsDBNull(0);
        object secondVal = reader.GetValue(0);

        // Assert
        Assert.AreEqual("varbinary", reader.GetDataTypeName(0));
        Assert.AreEqual(typeof(byte[]), reader.GetFieldType(0));
        Assert.AreEqual(SqlDbType.VarBinary, typed.GetColumnSqlDbType(0));
        Assert.AreEqual(-1, typed.GetColumnMaxLength(0));
        Assert.IsTrue(typed.GetColumnAllowDbNull(0));
        Assert.IsTrue(firstRead && !firstIsNull);
        Assert.AreEqual(9000, firstDirect.Length);
        Assert.IsTrue(secondRead && secondIsNull);
        Assert.AreSame(DBNull.Value, secondVal);
    }

    #endregion

    #region #3 SqlRowSource INullable 與豐富 SQL 型別映射

    /// <summary>驗證 SqlTypes.Null、SqlJson.Null、SqlXml.Null、SqlVector.CreateNull、UDT.Null 與顯式 INullable 皆回報 IsDBNull 為 true 及 DBNull.Value。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithNullSqlTypesJsonXmlVectorAndUdt_When_ReadingNullRow_Then_ReportsAllowDbNullIsDbNullAndDbNullValue()
    {
        // Arrange
        var rows = new[] { new RichSqlTypesColumnRow() };
        using DbDataReader reader = rows.ToSqlDataReader();
        var typed = (ISqlTypedRowSource)reader;

        // Act
        bool moved = reader.Read();
        var values = new object[reader.FieldCount];
        reader.GetValues(values);

        // Assert
        Assert.IsTrue(moved);
        for (int ord = 1; ord < reader.FieldCount; ord++)
        {
            Assert.IsTrue(typed.GetColumnAllowDbNull(ord), $"Expected AllowDbNull == true at ordinal {ord}.");
            Assert.IsTrue(reader.IsDBNull(ord), $"Expected IsDBNull == true at ordinal {ord}.");
            Assert.AreSame(DBNull.Value, values[ord], $"Expected DBNull.Value at ordinal {ord}.");
        }
    }

    /// <summary>驗證非空之 Half、SqlTypes.*、SqlJson、SqlXml、SqlVector 與 UDT 皆映射精確 SqlDbType 並以直達屬性避免 struct 裝箱。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithPopulatedRichSqlTypes_When_ReadingRowAndInspectingGeneratedCode_Then_MapsExactTypesWithoutStructBoxing()
    {
        // Arrange
        using var xr = XmlReader.Create(new StringReader("<r>7</r>"));
        var row = new RichSqlTypesColumnRow
        {
            Score = (Half)2.5f,
            Qty = new SqlInt32(42),
            Price = new SqlDecimal(19.75m),
            Label = new SqlString("alpha"),
            Payload = new SqlBytes(new byte[] { 9, 8 }),
            Chars = new SqlChars("xy".ToCharArray()),
            Doc = new SqlJson("{\"ok\":1}"),
            Xml = new SqlXml(xr),
            Vec32 = new SqlVector<float>(new float[] { 1.0f, 2.0f, 3.0f }),
            Vec16 = new SqlVector<Half>(new Half[] { (Half)0.5f, (Half)1.5f }),
            Loc = new StaticFieldNullSentinelUdt(77),
            ExplicitVal = new ExplicitINullableStructUdt(5, isNull: false)
        };
        using DbDataReader reader = new[] { row }.ToSqlDataReader();
        var typed = (ISqlTypedRowSource)reader;
        const string genProbe = """
            using System.Data.SqlTypes;
            using Morion.SqlClient;
            namespace BoxingProbeApp;
            [SqlRowSource]
            public sealed class BoxProbeRow { public SqlInt32 Qty { get; set; } }
            """;

        // Act
        bool moved = reader.Read();
        (_, ImmutableArray<Diagnostic> probeDiags, ImmutableArray<GeneratedSourceResult> probeSources) =
            RunGenerators(genProbe, includeRowSourceAndUdt: true);
        string generatedReader = GetGeneratedText(probeSources, ".SqlRowSource.g.cs");

        // Assert
        Assert.IsTrue(moved);
        Assert.AreEqual(0, probeDiags.Length);
        Assert.IsFalse(generatedReader.Contains("(global::System.Data.SqlTypes.INullable)_current.Qty", StringComparison.Ordinal));
        StringAssert.Contains(generatedReader, "_current.Qty.IsNull");
        Assert.AreEqual(SqlDbType.Real, typed.GetColumnSqlDbType(0));
        Assert.AreEqual(SqlDbType.Int, typed.GetColumnSqlDbType(1));
        Assert.AreEqual(SqlDbType.Decimal, typed.GetColumnSqlDbType(2));
        Assert.AreEqual(SqlDbType.NVarChar, typed.GetColumnSqlDbType(3));
        Assert.AreEqual(SqlDbType.VarBinary, typed.GetColumnSqlDbType(4));
        Assert.AreEqual(SqlDbType.NVarChar, typed.GetColumnSqlDbType(5));
        Assert.AreEqual(SqlDbTypeExtensions.Json, typed.GetColumnSqlDbType(6));
        Assert.AreEqual(SqlDbType.Xml, typed.GetColumnSqlDbType(7));
        Assert.AreEqual(SqlDbTypeExtensions.Vector, typed.GetColumnSqlDbType(8));
        Assert.AreEqual(SqlDbTypeExtensions.Vector, typed.GetColumnSqlDbType(9));
        Assert.AreEqual(SqlDbType.Udt, typed.GetColumnSqlDbType(10));
        Assert.AreEqual("dbo.StaticFieldNullSentinelUdt", reader.GetDataTypeName(10));
        Assert.AreEqual(2.5f, reader.GetFloat(0), 1e-5f);
        Assert.AreEqual(42, reader.GetInt32(1));
        Assert.AreEqual(19.75m, reader.GetDecimal(2));
        Assert.AreEqual("alpha", reader.GetString(3));
        CollectionAssert.AreEqual(new byte[] { 9, 8 }, typed.GetBytesDirect(4));
        Assert.AreEqual("xy", reader.GetString(5));
        Assert.AreEqual("{\"ok\":1}", reader.GetString(6));
        StringAssert.Contains(reader.GetString(7), "<r>7</r>");
        Assert.IsTrue(typed.GetBytesDirect(7).Length > 2);
        Assert.IsTrue(typed.GetBytesDirect(10).Length > 0);
        Assert.IsFalse(reader.IsDBNull(11));
    }

    #endregion

    #region #4 OrmParameterEmitter 二進位區段、char[] 與 Half 參數

    /// <summary>驗證 ArraySegment&lt;byte&gt;、ReadOnlyMemory&lt;byte&gt;、Memory&lt;byte&gt;、char[] 與 Half 參數皆作為純量繫結且不誤觸 ExpandInClause。</summary>
    [TestMethod]
    public async Task Given_BinarySegmentsCharArrayAndHalfParameters_When_QueryingLiveSql_Then_RoundTripsScalarsWithoutExpandInClause()
    {
        // Arrange
        byte[] raw = { 0x10, 0x20, 0x30, 0x40, 0x50 };
        var seg = new ArraySegment<byte>(raw, 1, 3);
        var rom = new ReadOnlyMemory<byte>(raw, 2, 2);
        var mem = new Memory<byte>(raw, 0, 4);
        char[] chars = { 'M', 'o', 'r', 'i', 'o', 'n' };
        Half score = (Half)1.5f;
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        (byte[] A, byte[] B, byte[] C, string D, float E) row = await conn.QueryFirstAsync<(byte[] A, byte[] B, byte[] C, string D, float E)>(
            "SELECT @Seg, @Rom, @Mem, @Chars, @Score;",
            new { Seg = seg, Rom = rom, Mem = mem, Chars = chars, Score = score });

        // Assert
        CollectionAssert.AreEqual(new byte[] { 0x20, 0x30, 0x40 }, row.A);
        CollectionAssert.AreEqual(new byte[] { 0x30, 0x40 }, row.B);
        CollectionAssert.AreEqual(new byte[] { 0x10, 0x20, 0x30, 0x40 }, row.C);
        Assert.AreEqual("Morion", row.D);
        Assert.AreEqual(1.5f, row.E, 1e-5f);
    }

    /// <summary>驗證可空為 null 或 default(ArraySegment&lt;byte&gt;) 之二進位緩衝、char[]? 與 Half? 參數皆安全繫結為 SQL NULL。</summary>
    [TestMethod]
    public async Task Given_DefaultOrNullBinarySegmentsCharArrayAndHalfParameters_When_QueryingLiveSql_Then_BindsSqlNull()
    {
        // Arrange
        ArraySegment<byte> defaultSeg = default;
        ArraySegment<byte>? nullSeg = null;
        ReadOnlyMemory<byte>? nullRom = null;
        Memory<byte>? nullMem = null;
        char[]? nullChars = null;
        Half? nullHalf = null;
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        (byte[]? A, byte[]? B, byte[]? C, byte[]? D, string? E, float? F) row =
            await conn.QueryFirstAsync<(byte[]? A, byte[]? B, byte[]? C, byte[]? D, string? E, float? F)>(
                "SELECT @DefSeg, @NullSeg, @NullRom, @NullMem, @NullChars, @NullHalf;",
                new { DefSeg = defaultSeg, NullSeg = nullSeg, NullRom = nullRom, NullMem = nullMem, NullChars = nullChars, NullHalf = nullHalf });

        // Assert
        Assert.IsNull(row.A);
        Assert.IsNull(row.B);
        Assert.IsNull(row.C);
        Assert.IsNull(row.D);
        Assert.IsNull(row.E);
        Assert.IsNull(row.F);
    }

    /// <summary>驗證直接將純量 Half 作為根參數物件傳入時應回報 MSQL004 診斷錯誤。</summary>
    [TestMethod]
    public void Given_RawHalfPassedDirectlyAsRootParam_When_OrmGeneratorRuns_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace PrecompSampleApp;
            public static class Caller { public static int Run(SqlConnection c) => c.Execute("SELECT 1", (Half)1.5f); }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL004" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    #endregion

    #region #5 TypeDispatchGenerator TVP 與 SqlDataRecord 型別推論

    /// <summary>驗證 DataTable、[SqlRowSource] DbDataReader、IEnumerable&lt;SqlDataRecord&gt; 迭代器與單筆 SqlDataRecord 皆自動推論為 SqlDbType.Structured。</summary>
    [TestMethod]
    public void Given_DataTableRowSourceReaderAndSqlDataRecords_When_CreatingSqlParameterFromValue_Then_InfersStructuredSqlDbType()
    {
        // Arrange
        using var dt = new DataTable("Items");
        using DbDataReader rowReader = new[] { new CaseCollidingColumnRow { Lower = 1, Upper = 2 } }.ToSqlDataReader();
        IEnumerable<SqlDataRecord> recordSeq = YieldSampleSqlDataRecords();
        var singleRec = new SqlDataRecord(new SqlMetaData("Id", SqlDbType.Int));

        // Act
        var pTable = new SqlParameter("@t1", dt);
        var pReader = new SqlParameter("@t2", rowReader);
        var pSeq = new SqlParameter("@t3", recordSeq);
        var pSingle = new SqlParameter("@t4", singleRec);

        // Assert
        Assert.AreEqual(SqlDbType.Structured, pTable.SqlDbType);
        Assert.AreEqual(SqlDbType.Structured, pReader.SqlDbType);
        Assert.AreEqual(SqlDbType.Structured, pSeq.SqlDbType);
        Assert.AreEqual(SqlDbType.Structured, pSingle.SqlDbType);
    }

    #endregion

    #region #6 ulong 列舉負數 BIGINT、CheckForOverflowUnderflow 與列舉輸出 DBNull 重設

    /// <summary>驗證負數 BIGINT 讀取至 ulong 列舉及開啟 CheckForOverflowUnderflow=true 編譯執行時皆不擲出 OverflowException。</summary>
    [TestMethod]
    public async Task Given_NegativeBigIntAndCheckOverflowCompilation_When_MaterializingUlongAndByteEnums_Then_SucceedsWithoutOverflow()
    {
        // Arrange
        const string overflowSource = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace OffsetOverflowUdt;

            [Flags]
            public enum CheckedUlongFlags : ulong { None = 0, All = ulong.MaxValue }
            public enum CheckedByteFlags : byte { Zero = 0, Top = 0x80 }

            public static class Caller
            {
                public static CheckedUlongFlags ScalarU(SqlConnection c) => c.ExecuteScalar<CheckedUlongFlags>("SELECT CAST(-1 AS BIGINT)");
                public static CheckedByteFlags ScalarB(SqlConnection c) => c.ExecuteScalar<CheckedByteFlags>("SELECT -128");
                public static CheckedUlongFlags QueryU(SqlConnection c) => c.QueryFirst<CheckedUlongFlags>("SELECT CAST(-1 AS BIGINT)");
            }
            """;
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        UnsignedLongFlagsEnum liveScalar = conn.ExecuteScalar<UnsignedLongFlagsEnum>("SELECT CAST(-1 AS BIGINT);");
        UnsignedLongFlagsEnum liveQuery = await conn.QueryFirstAsync<UnsignedLongFlagsEnum>("SELECT CAST(-1 AS BIGINT);");
        (Compilation checkedComp, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(overflowSource, checkOverflow: true);

        // Assert
        Assert.AreEqual(UnsignedLongFlagsEnum.AllBits, liveScalar);
        Assert.AreEqual(UnsignedLongFlagsEnum.AllBits, liveQuery);
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(checkedComp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
    }

    /// <summary>驗證非可空列舉 InputOutput 參數於 SQL 回傳 NULL (DBNull) 時應重設為 default 而非殘留呼叫前舊值。</summary>
    [TestMethod]
    public async Task Given_NonNullableEnumInputOutputParam_When_SqlSetsOutputToNull_Then_ResetsEnumPropertyToDefault()
    {
        // Arrange
        var paramObj = new EnumInputOutputParamBag { Mode = ExecutionRunModeEnum.Active, Num = 77 };
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        await conn.ExecuteAsync("SET @Mode = NULL; SET @Num = NULL;", paramObj);

        // Assert
        Assert.AreEqual(ExecutionRunModeEnum.Idle, paramObj.Mode);
        Assert.AreEqual(0, paramObj.Num);
    }

    #endregion

    #region #7 與 #87/#88 靜態欄位／屬性 TUdt.Null 水合與預編譯外部 UDT ExecuteScalarAsync

    /// <summary>驗證宣告 public static readonly Null 欄位之 UDT 在註冊表、QueryFirstAsync、ExecuteScalar 與 ExecuteScalarAsync 收到 SQL NULL 時皆回傳 Null 哨兵。</summary>
    [TestMethod]
    public async Task Given_UdtWithStaticReadonlyNullField_When_HydratingSqlNullAcrossOrmApis_Then_ReturnsIsNullTrueSentinel()
    {
        // Arrange
        bool registered = SqlUdtRegistry.TryGetTyped<StaticFieldNullSentinelUdt>(out SqlUdtRegistration<StaticFieldNullSentinelUdt>? reg);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        StaticFieldNullSentinelUdt queryNull = await conn.QueryFirstAsync<StaticFieldNullSentinelUdt>("SELECT NULL;");
        StaticFieldNullSentinelUdt syncScalarNull = conn.ExecuteScalar<StaticFieldNullSentinelUdt>("SELECT NULL;");
        StaticFieldNullSentinelUdt asyncScalarNull = await conn.ExecuteScalarAsync<StaticFieldNullSentinelUdt>("SELECT NULL;");
        UdtConstructorPlaceDto dtoNull = await conn.QueryFirstAsync<UdtConstructorPlaceDto>("SELECT 1 AS Id, NULL AS Loc, NULL AS OptLoc;");
        UdtConstructorPlaceRecord recNull = await conn.QueryFirstAsync<UdtConstructorPlaceRecord>("SELECT 2 AS Id, NULL AS Loc, NULL AS OptLoc;");

        // Assert
        Assert.IsTrue(registered && reg is not null && reg.GetNullValue().IsNull);
        Assert.IsTrue(queryNull.IsNull);
        Assert.IsTrue(syncScalarNull.IsNull);
        Assert.IsTrue(asyncScalarNull.IsNull);
        Assert.IsTrue(dtoNull.Id == 1 && dtoNull.Loc.IsNull && !dtoNull.OptLoc.HasValue);
        Assert.IsTrue(recNull.Id == 2 && recNull.Loc.IsNull && !recNull.OptLoc.HasValue);
    }

    /// <summary>驗證未經 Morion.SqlClient.SourceGen 註冊之預編譯外部 [SqlUserDefinedType] 組件在攔截之 ExecuteScalarAsync 與 QueryFirstAsync 收到 SQL NULL 時仍直接回傳 TUdt.Null。</summary>
    [TestMethod]
    public async Task Given_PrecompiledExternalSqlUserDefinedTypeNotInRegistry_When_ExecuteScalarAsyncReceivesSqlNull_Then_ReturnsStaticNullSentinel()
    {
        // Arrange
        const string extUdtSource = """
            using System.Data.SqlTypes;
            using System.IO;
            using Microsoft.SqlServer.Server;
            namespace ExtPrecompiledLib;

            [SqlUserDefinedType(Format.UserDefined, MaxByteSize = 32)]
            public struct UnregisteredPrecompUdt : IBinarySerialize, INullable
            {
                private bool _isNull;
                public int Tag { get; set; }
                public bool IsNull => _isNull;
                public static UnregisteredPrecompUdt Null => new() { _isNull = true };
                public void Read(BinaryReader r) { _isNull = r.ReadBoolean(); Tag = r.ReadInt32(); }
                public void Write(BinaryWriter w) { w.Write(_isNull); w.Write(Tag); }
            }
            """;
        byte[] extPe = CompileToPeBytes("ExtPrecompiledUdtAsm", extUdtSource, includeUdtGenerator: false);
        MetadataReference extRef = MetadataReference.CreateFromImage(extPe);
        const string callerSource = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace CallerPrecompiledApp;

            public static class Runner
            {
                public static async Task<bool> ScalarIsNullAsync(SqlConnection c)
                    => (await c.ExecuteScalarAsync<ExtPrecompiledLib.UnregisteredPrecompUdt>("SELECT NULL;")).IsNull;

                public static async Task<bool> QueryIsNullAsync(SqlConnection c)
                    => (await c.QueryFirstAsync<ExtPrecompiledLib.UnregisteredPrecompUdt>("SELECT NULL;")).IsNull;
            }
            """;
        (Compilation outComp, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(callerSource, includeRowSourceAndUdt: false, checkOverflow: false, extRef);
        using var callerMs = new MemoryStream();
        EmitResult emitResult = outComp.Emit(callerMs);
        var alc = new AssemblyLoadContext("PrecompiledUdtAlc", isCollectible: true);
        await using var closedConn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await using var openConn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await openConn.OpenAsync();

        // Act
        bool openScalarIsNull;
        bool closedScalarIsNull;
        bool queryIsNull;
        try
        {
            using var extStream = new MemoryStream(extPe);
            _ = alc.LoadFromStream(extStream);
            callerMs.Position = 0;
            Assembly callerAsm = alc.LoadFromStream(callerMs);
            Type runnerType = callerAsm.GetType("CallerPrecompiledApp.Runner", throwOnError: true)!;
            MethodInfo scalarMethod = runnerType.GetMethod("ScalarIsNullAsync")!;
            MethodInfo queryMethod = runnerType.GetMethod("QueryIsNullAsync")!;
            openScalarIsNull = await (Task<bool>)scalarMethod.Invoke(null, new object[] { openConn })!;
            closedScalarIsNull = await (Task<bool>)scalarMethod.Invoke(null, new object[] { closedConn })!;
            queryIsNull = await (Task<bool>)queryMethod.Invoke(null, new object[] { openConn })!;
        }
        finally
        {
            alc.Unload();
        }

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Assert.IsTrue(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));
        Assert.IsTrue(openScalarIsNull);
        Assert.IsTrue(closedScalarIsNull);
        Assert.IsTrue(queryIsNull);
    }

    #endregion

    #region #8 文化無關 FieldRef_* 排序、MaxByteSize 驗證與對齊結構 [FieldOffset] 重疊偵測

    /// <summary>驗證含 aa 與 z 唯讀欄位之 Format.Native UDT 在 da-DK 與 en-US 文化下產出位元組完全一致之註冊程式碼。</summary>
    [TestMethod]
    public void Given_NativeUdtWithReadonlyFieldsAaAndZ_When_GeneratedUnderDanishAndEnglishCultures_Then_EmitsIdenticalCode()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace CultureSampleApp;
            [SqlUdt(Format = Format.Native)]
            public readonly struct CultureLayoutUdt { public readonly int aa; public readonly int z; }
            """;
        CultureInfo original = CultureInfo.CurrentCulture;

        // Act
        string daCode;
        string enCode;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("da-DK");
            (_, _, ImmutableArray<GeneratedSourceResult> daSources) = RunGenerators(source, includeRowSourceAndUdt: true);
            daCode = GetGeneratedText(daSources, "__MorionSqlClientUdtRegistrations.g.cs");

            CultureInfo.CurrentCulture = new CultureInfo("en-US");
            (_, _, ImmutableArray<GeneratedSourceResult> enSources) = RunGenerators(source, includeRowSourceAndUdt: true);
            enCode = GetGeneratedText(enSources, "__MorionSqlClientUdtRegistrations.g.cs");
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        // Assert
        Assert.AreEqual(enCode, daCode);
    }

    /// <summary>驗證 [SqlUserDefinedType(Format.UserDefined)] 未指定 MaxByteSize（預設 0）時應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_ClrUserDefinedUdtWithoutMaxByteSize_When_SqlUdtGeneratorRuns_Then_ReportsMsql001Error()
    {
        // Arrange
        const string source = """
            using System.IO;
            using Microsoft.SqlServer.Server;
            namespace InvalidMaxByteSizeUdt;
            [SqlUserDefinedType(Format.UserDefined)]
            public struct MissingMaxSizeUdt : IBinarySerialize { public int X; public void Read(BinaryReader r) => X = r.ReadInt32(); public void Write(BinaryWriter w) => w.Write(X); }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證 MaxByteSize 超過 8000 或小於 -1 時應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_UdtWithMaxByteSizeOver8000OrBelowMinusOne_When_SqlUdtGeneratorRuns_Then_ReportsMsql001Errors()
    {
        // Arrange
        const string source = """
            using System.IO;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace InvalidBoundsUdt;
            [SqlUdt(Format = Format.UserDefined, MaxByteSize = 8001)]
            public struct Over8000Udt : IBinarySerialize { public void Read(BinaryReader r) { } public void Write(BinaryWriter w) { } }
            [SqlUdt(Format = Format.UserDefined, MaxByteSize = -2)]
            public struct BelowMinusOneUdt : IBinarySerialize { public void Read(BinaryReader r) { } public void Write(BinaryWriter w) { } }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.AreEqual(2, genDiags.Count(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證 Format.Native UDT 指定之 MaxByteSize 小於實際序列化位元組大小時應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_NativeUdtWithMaxByteSizeSmallerThanSerializedBytes_When_SqlUdtGeneratorRuns_Then_ReportsMsql001Error()
    {
        // Arrange
        const string source = """
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace UndersizedNativeUdt;
            [SqlUdt(Format = Format.Native, MaxByteSize = 4)]
            public struct EightByteNativeUdt { public long Value; }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證含對齊填補之巢狀 Sequential struct（記憶體跨距 8 bytes）與外層 [FieldOffset(6)] 欄位重疊時應回報 MSQL001 錯誤。</summary>
    [TestMethod]
    public void Given_ExplicitLayoutNativeUdtWithPaddedNestedStructOverlappingFieldOffset6_When_SqlUdtGeneratorRuns_Then_ReportsMsql001Error()
    {
        // Arrange
        const string source = """
            using System.Runtime.InteropServices;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace OverlappingFieldUdt;
            public struct PaddedSeq { public byte Tag; public int Code; }
            [SqlUdt(Format = Format.Native)]
            [StructLayout(LayoutKind.Explicit)]
            public struct OuterPaddedOverlapUdt { [FieldOffset(0)] public PaddedSeq First; [FieldOffset(6)] public short Overlap; }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(genDiags.Any(static d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, genDiags));
    }

    /// <summary>驗證標記 Pack = 1 之緊湊巢狀 Sequential struct（記憶體跨距 5 bytes）接續外層 [FieldOffset(6)] 欄位時應零錯誤通過編譯。</summary>
    [TestMethod]
    public void Given_ExplicitLayoutNativeUdtWithPack1NestedStructBeforeFieldOffset6_When_SqlUdtGeneratorRuns_Then_CompilesWithZeroDiagnostics()
    {
        // Arrange
        const string source = """
            using System.Runtime.InteropServices;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace PackedNonOverlapUdt;
            [StructLayout(LayoutKind.Sequential, Pack = 1)]
            public struct PackedSeq { public byte Tag; public int Code; }
            [SqlUdt(Format = Format.Native)]
            [StructLayout(LayoutKind.Explicit)]
            public struct OuterPackedValidUdt { [FieldOffset(0)] public PackedSeq First; [FieldOffset(6)] public short Next; }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> genDiags, _) = RunGenerators(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.AreEqual(0, genDiags.Length, string.Join(Environment.NewLine, genDiags));
        Diagnostic[] problems = GetErrorsAndWarnings(comp);
        Assert.AreEqual(0, problems.Length, string.Join(Environment.NewLine, problems.Select(static d => d.ToString())));
    }

    #endregion

    #region #9 GetOrdinal 與 ORM 精確大小寫優先、NextResult 狀態重設與 HasRows 窺視

    /// <summary>驗證 [SqlRowSource] GetOrdinal 優先匹配精確大小寫（Ordinal），查無精確匹配時方退回不區分大小寫。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithCaseCollidingColumns_When_CallingGetOrdinal_Then_PrefersExactCaseBeforeCaseInsensitive()
    {
        // Arrange
        using DbDataReader reader = Array.Empty<CaseCollidingColumnRow>().ToSqlDataReader();

        // Act
        int exactUpper = reader.GetOrdinal("ID");
        int exactLower = reader.GetOrdinal("id");
        int fallbackMixed = reader.GetOrdinal("Id");

        // Assert
        Assert.AreEqual(1, exactUpper);
        Assert.AreEqual(0, exactLower);
        Assert.AreEqual(0, fallbackMixed);
    }

    /// <summary>驗證 [SqlRowSource] GetOrdinal 傳入 null 名稱時應擲出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_SqlRowSourceReader_When_CallingGetOrdinalWithNull_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using DbDataReader reader = Array.Empty<CaseCollidingColumnRow>().ToSqlDataReader();

        // Act
        Action act = () => _ = reader.GetOrdinal(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 ORM 對應器面對僅大小寫不同之查詢結果欄（id vs Id、CODE vs code）時優先綁定精確大小寫欄位。</summary>
    [TestMethod]
    public async Task Given_OrmDtoAndCaseCollidingSelectColumns_When_QueryingLiveSql_Then_ResolvesExactCaseOrdinalsFirst()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        ExactCasePriorityDto dto = await conn.QueryFirstAsync<ExactCasePriorityDto>(
            "SELECT 10 AS id, 20 AS Id, 30 AS CODE, 40 AS code;");

        // Assert
        Assert.AreEqual(20, dto.Id);
        Assert.AreEqual(40, dto.LowerCode);
        Assert.AreEqual(30, dto.UpperCode);
    }

    /// <summary>驗證 [SqlRowSource] 讀取器在 Read() 後呼叫 NextResult() 會清除目前列狀態，後續呼叫 GetValue 應擲出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_SqlRowSourceReaderAfterReadAndNextResult_When_CallingGetValue_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using DbDataReader reader = new[] { new CaseCollidingColumnRow { Lower = 7, Upper = 8 } }.ToSqlDataReader();
        _ = reader.Read();
        bool nextResult = reader.NextResult();

        // Act
        Action act = () => _ = reader.GetValue(0);

        // Assert
        Assert.IsFalse(nextResult);
        Assert.IsFalse(reader.HasRows);
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證已關閉之 [SqlRowSource] 讀取器呼叫 NextResult() 時應擲出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_ClosedSqlRowSourceReader_When_CallingNextResult_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        DbDataReader reader = new[] { new CaseCollidingColumnRow { Lower = 1, Upper = 2 } }.ToSqlDataReader();
        reader.Close();

        // Act
        Action act = () => _ = reader.NextResult();

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證傳入已取消之 CancellationToken 呼叫 NextResultAsync 時應回傳已取消工作並擲出 TaskCanceledException。</summary>
    [TestMethod]
    public async Task Given_CanceledCancellationToken_When_CallingNextResultAsync_Then_ThrowsTaskCanceledException()
    {
        // Arrange
        using DbDataReader reader = new[] { new CaseCollidingColumnRow { Lower = 1, Upper = 2 } }.ToSqlDataReader();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Func<Task> act = async () => _ = await reader.NextResultAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(act);
    }

    /// <summary>驗證空 ImmutableArray、Enumerable.Empty、空 yield 迭代器與已關閉讀取器之 HasRows 皆回傳 false。</summary>
    [TestMethod]
    public void Given_EmptyCollectionsEmptyIteratorAndClosedReader_When_CheckingHasRows_Then_AllReturnFalse()
    {
        // Arrange
        using DbDataReader rImmutable = ImmutableArray<CaseCollidingColumnRow>.Empty.ToSqlDataReader();
        using DbDataReader rEmpty = Enumerable.Empty<CaseCollidingColumnRow>().ToSqlDataReader();
        using DbDataReader rYieldEmpty = YieldEmptySampleRows().ToSqlDataReader();
        DbDataReader rClosed = new[] { new CaseCollidingColumnRow { Lower = 1, Upper = 2 } }.ToSqlDataReader();
        rClosed.Close();

        // Act
        bool hImmutable = rImmutable.HasRows;
        bool hEmpty = rEmpty.HasRows;
        bool hYieldEmpty = rYieldEmpty.HasRows;
        bool hClosed = rClosed.HasRows;

        // Assert
        Assert.IsFalse(hImmutable);
        Assert.IsFalse(hEmpty);
        Assert.IsFalse(hYieldEmpty);
        Assert.IsFalse(hClosed);
    }

    /// <summary>驗證延遲 yield 迭代器在 Read() 前先存取 HasRows 會回傳 true，且後續 Read() 不會漏讀第 0 筆資料列。</summary>
    [TestMethod]
    public void Given_LazyYieldEnumerable_When_CheckingHasRowsBeforeReadingAllRows_Then_ReturnsTrueWithoutSkippingRowZero()
    {
        // Arrange
        using DbDataReader reader = YieldTwoSampleRows().ToSqlDataReader();
        var readLowers = new List<int>();

        // Act
        bool hasRowsBeforeRead = reader.HasRows;
        while (reader.Read())
        {
            readLowers.Add(reader.GetInt32(0));
        }

        // Assert
        Assert.IsTrue(hasRowsBeforeRead);
        CollectionAssert.AreEqual(new[] { 101, 202 }, readLowers);
    }

    #endregion
}
