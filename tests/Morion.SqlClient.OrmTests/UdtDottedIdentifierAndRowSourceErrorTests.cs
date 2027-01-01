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
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>測試單段含點括號 UDT 名稱之佔位結構。</summary>
public struct SingleDottedPointUdt
{
    public int X;
}

/// <summary>測試具明確 schema 之含點括號 UDT 名稱佔位結構。</summary>
public struct ExplicitSchemaDottedUdt
{
    public int X;
}

/// <summary>測試含左括號之單段 UDT 名稱佔位結構。</summary>
public struct BracketCharacterNameUdt
{
    public int X;
}

/// <summary>測試 Unbuffered 查詢第 2 列拋例外時不得執行 output read-back 之資料列。</summary>
public sealed class FaultingAccessorRow
{
    public int Id { get; set; }
}

/// <summary>
/// 驗證第三輪審查修復之 ORM 執行期、UDT 名稱解析／跨 schema 隔離／編碼器重設與 SourceGen 回歸測試。
/// </summary>
[TestClass]
public sealed class UdtDottedIdentifierAndRowSourceErrorTests
{
    private readonly struct FailOnSecondRowMaterializer : ISqlOrmFastMaterializer<FaultingAccessorRow, int>
    {
        public int ResolveOrdinals(in SqlOrmRowAccessor accessor) => 0;

        public FaultingAccessorRow Read(in SqlOrmRowAccessor accessor, in int ordinals)
        {
            accessor.TryGetInt32(ordinals, out int id);
            if (id == 2)
            {
                throw new InvalidOperationException("row 2 boom");
            }
            return new FaultingAccessorRow { Id = id };
        }
    }

    private sealed class FailAfterThresholdStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly int _failAfterBytes;

        public FailAfterThresholdStream(int failAfterBytes) => _failAfterBytes = failAfterBytes;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_inner.Length + count > _failAfterBytes)
            {
                throw new IOException("simulated mid-string write failure");
            }
            _inner.Write(buffer, offset, count);
        }
    }

    private static SqlUdtRegistration<T> CreateUdtReg<T>(string sqlName) where T : struct
    {
        var baseReg = new SqlUdtRegistration(
            typeof(T),
            sqlName,
            typeof(T).AssemblyQualifiedName!,
            Microsoft.SqlServer.Server.Format.UserDefined,
            16,
            isFixedLength: false,
            isByteOrdered: false,
            static () => default(T),
            static (_, _) => { },
            static _ => default(T),
            static _ => 4);
        return new SqlUdtRegistration<T>(
            baseReg,
            static () => default(T),
            static (Stream _, in T _) => { },
            static _ => default(T),
            static (in T _) => 4,
            static _ => default(T),
            static (in T _, Span<byte> _, out int bw) => { bw = 0; return false; });
    }

    #region UDT 執行期（H11, H12）

    /// <summary>驗證單段含點括號 UDT 名稱 [Geo.DottedSqlPoint] 不會被誤拆成 schema=Geo 與短名=DottedSqlPoint。</summary>
    [TestMethod]
    public void Given_SinglePartBracketedDottedUdtName_When_ParsedAndLookedUp_Then_MatchesCorrectNamesOnly()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateUdtReg<SingleDottedPointUdt>("[Geo.DottedSqlPoint]"));

        // Act
        bool bracketed = SqlUdtRegistry.TryGetByName("[Geo.DottedSqlPoint]", out _);
        bool unbracketed = SqlUdtRegistry.TryGetByName("Geo.DottedSqlPoint", out _);
        bool dboQualified = SqlUdtRegistry.TryGetByName("dbo.[Geo.DottedSqlPoint]", out _);
        bool fakeSchema = SqlUdtRegistry.TryGetByName("[Geo].[DottedSqlPoint]", out _);
        bool fakeShort = SqlUdtRegistry.TryGetByName("DottedSqlPoint", out _);

        // Assert
        Assert.IsTrue(bracketed);
        Assert.IsTrue(unbracketed);
        Assert.IsTrue(dboQualified);
        Assert.IsFalse(fakeSchema);
        Assert.IsFalse(fakeShort);
    }

    /// <summary>驗證 TryGetBySchemaAndName 對明確 schema 註冊之含點 UDT 嚴格執行跨 schema 隔離。</summary>
    [TestMethod]
    public void Given_SchemaQualifiedDottedUdt_When_LookedUpWithDifferentSchema_Then_DoesNotCrossMatch()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateUdtReg<ExplicitSchemaDottedUdt>("[dbo].[Geo.SchemaOnly]"));

        // Act
        bool sameSchema = SqlUdtRegistry.TryGetBySchemaAndName("dbo", "Geo.SchemaOnly", out _);
        bool otherSchema = SqlUdtRegistry.TryGetBySchemaAndName("sales", "Geo.SchemaOnly", out _);

        // Assert
        Assert.IsTrue(sameSchema);
        Assert.IsFalse(otherSchema);
    }

    /// <summary>驗證單段含左括號之 UDT 名稱 [My[Type] 往返解析不遺失括號字元。</summary>
    [TestMethod]
    public void Given_UdtNameContainingOpenBracket_When_Parsed_Then_PreservesExactShortName()
    {
        // Arrange
        const string sqlName = "[My[Type]";

        // Act
        SqlUdtRegistry.ParseSqlNameParts(sqlName, out string normalized, out string? schema, out string shortName);

        // Assert
        Assert.IsNull(schema);
        Assert.AreEqual("My[Type", shortName);
        Assert.AreEqual("[My[Type]", normalized);
    }

    /// <summary>驗證 ReusableBinaryWriter 在跨分塊 surrogate 字串寫入失敗歸還後會重設 Encoder 狀態不汙染後續寫入。</summary>
    [TestMethod]
    public void Given_MidStringChunkedSurrogateWriteFailure_When_WriterReturnedAndReused_Then_NextStringEncodesCorrectly()
    {
        // Arrange
        string chunkedWithSurrogate = new string('A', 255) + "\U0001F600" + new string('B', 200);
        using var failing = new FailAfterThresholdStream(failAfterBytes: 256);
        BinaryWriter bw1 = SqlUdtReusableCodecs.RentWriter(failing);
        try
        {
            bw1.Write(chunkedWithSurrogate);
        }
        catch (IOException)
        {
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriter(bw1);
        }

        // Act
        string nextValue = new string('C', 300);
        using var ok = new MemoryStream();
        BinaryWriter bw2 = SqlUdtReusableCodecs.RentWriter(ok);
        try
        {
            bw2.Write(nextValue);
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriter(bw2);
        }
        using var br = new BinaryReader(new MemoryStream(ok.ToArray()));
        string roundTripped = br.ReadString();

        // Assert
        Assert.AreEqual(nextValue, roundTripped);
    }

    #endregion

    #region ORM 執行期（H13, H14, M6, M7）

    /// <summary>驗證 CreateCanceledOrFaultedTask 與 ValueTask 版本在未取消令牌下回傳 faulted Task 而非拋 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_UncanceledOperationCanceledException_When_CreatingTaskOrValueTask_Then_FaultsWithoutArgumentOutOfRange()
    {
        // Arrange
        var oce = new OperationCanceledException("manual cancel");

        // Act
        Task<int> task = SqlOrmRuntime.CreateCanceledOrFaultedTask<int>(oce, CancellationToken.None);
        ValueTask<int> vt = SqlOrmRuntime.CreateCanceledOrFaultedValueTask<int>(oce, CancellationToken.None);

        // Assert
        Assert.IsTrue(task.IsFaulted);
        Assert.IsInstanceOfType<OperationCanceledException>(task.Exception!.InnerException);
        Assert.IsTrue(vt.IsFaulted);
    }

    /// <summary>驗證 QueryUnbufferedAsync 同步快路徑於第 2 列物化拋例外時會標記 _faulted 並略過 output read-back。</summary>
    [TestMethod]
    public async Task Given_UnbufferedQueryWithOutputReadBack_When_SecondRowThrowsOnSyncFastPath_Then_SkipsReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        bool readBackCalled = false;
        Action<SqlCommand, object?> readBack = (_, _) => readBackCalled = true;
        var enumerable = new SqlOrmUnbufferedQuery<FaultingAccessorRow, object?, int, FailOnSecondRowMaterializer>(
            conn,
            "SELECT 1 UNION ALL SELECT 2",
            null,
            null,
            null,
            CommandType.Text,
            expectSlotBinding: false,
            bind: null,
            readBack: readBack,
            behavior: CommandBehavior.SingleResult,
            cancellationToken: CancellationToken.None);

        // Act
        Func<Task> act = async () =>
        {
            await foreach (FaultingAccessorRow _ in enumerable)
            {
            }
        };

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.IsFalse(readBackCalled);
    }

    /// <summary>驗證 SetTypedParam 對 null 之 NVarChar/VarChar/VarBinary 預設綁定 4000/8000 而非 MAX (-1)。</summary>
    [TestMethod]
    public void Given_NullStringOrBinaryInSetTypedParam_When_SizeOmitted_Then_BindsStandardNonMaxSizes()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter pNVar = SqlOrmRuntime.SetTypedParam(cmd, 0, "@nv", null, SqlDbType.NVarChar);
        SqlParameter pVar = SqlOrmRuntime.SetTypedParam(cmd, 1, "@v", null, SqlDbType.VarChar);
        SqlParameter pBin = SqlOrmRuntime.SetTypedParam(cmd, 2, "@b", null, SqlDbType.VarBinary);

        // Assert
        Assert.AreEqual(4000, pNVar.Size);
        Assert.AreEqual(8000, pVar.Size);
        Assert.AreEqual(8000, pBin.Size);
    }

    /// <summary>驗證 MatchesOrmSlot 對已升級為 PLP (MAX) 且 size=0 的槽位回傳 false。</summary>
    [TestMethod]
    public void Given_PlpPromotedZeroSizeParameter_When_MatchesOrmSlotCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT @p");
        SqlParameter p = SqlOrmRuntime.SetParam(cmd, 0, "@p", new string('A', 4500));
        p.Validate(0, isCommandProc: false);
        p.ValidateTypeLengths();
        p.ClearValueForOrmReturn();

        // Act
        bool matched = p.MatchesOrmSlot("@p", SqlDbType.NVarChar, ParameterDirection.Input, 0, 0, 0, false, null);

        // Assert
        Assert.IsFalse(matched);
    }

    /// <summary>驗證 ConvertScalar 支援 SqlDecimal、裁切後 SqlBytes.Value、SqlBinary 轉 Guid 與 2000 維 SqlVector&lt;Half&gt; 擴展。</summary>
    [TestMethod]
    public void Given_SqlTypesAndWideHalfVector_When_ConvertScalarCalled_Then_ConvertsAccurately()
    {
        // Arrange
        var sqlDec = new SqlDecimal(12.5m);
        var sqlBytes = new SqlBytes(new byte[] { 1, 2, 3, 99, 99 });
        sqlBytes.SetLength(3);
        var guid = Guid.NewGuid();
        var sqlBin = new SqlBinary(guid.ToByteArray());
        var wideHalf = new SqlVector<Half>(new Half[2000]);
        var wideNullHalf = SqlVector<Half>.CreateNull(2000);

        // Act
        decimal dec = SqlOrmRuntime.ConvertScalar<decimal>(sqlDec);
        byte[] bytes = SqlOrmRuntime.ConvertScalar<byte[]>(sqlBytes);
        Guid parsedGuid = SqlOrmRuntime.ConvertScalar<Guid>(sqlBin);
        SqlVector<float> widened = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(wideHalf);
        SqlVector<float> widenedNull = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(wideNullHalf);

        // Assert
        Assert.AreEqual(12.5m, dec);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, bytes);
        Assert.AreEqual(guid, parsedGuid);
        Assert.AreEqual(2000, widened.Length);
        Assert.IsFalse(widened.IsNull);
        Assert.AreEqual(2000, widenedNull.Length);
        Assert.IsTrue(widenedNull.IsNull);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取非原生欄位型別時可透過 ConvertScalar 轉換而不拋 InvalidCastException。</summary>
    [TestMethod]
    public async Task Given_NonNativeColumnTypes_When_ReadScalarFromReaderCalled_Then_ConvertsCleanly()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT N'{\"a\":1}', N'<a/><b/>', 65", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        SqlJson json = SqlOrmRuntime.ReadScalarFromReader<SqlJson>(reader, 0);
        SqlXml xml = SqlOrmRuntime.ReadScalarFromReader<SqlXml>(reader, 1);
        char ch = SqlOrmRuntime.ReadScalarFromReader<char>(reader, 2);

        // Assert
        Assert.AreEqual("{\"a\":1}", json.Value);
        Assert.AreEqual("<a /><b />", xml.Value);
        Assert.AreEqual('A', ch);
    }

    #endregion

    #region SourceGen（C5, C6, C7, H15–H18, M8, M9）

    /// <summary>驗證匿名參數內含 private enum 時回報 MSQL004 而非輸出無法編譯之型別。</summary>
    [TestMethod]
    public void Given_AnonymousParamWithPrivateEnum_When_Generated_Then_ReportsMsql004()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            public class Repo
            {
                private enum SecretStatus { Active = 1 }
                public int Run(SqlConnection c) => c.Execute("SELECT @Status", new { Status = SecretStatus.Active });
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Assert.IsTrue(diags.Any(d => d.Id == "MSQL004" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
    }

    /// <summary>驗證三層 new 隱藏繼承鏈不會在參數、SqlRowSource 或 ORM 物化器重複產生同名成員。</summary>
    [TestMethod]
    public void Given_ThreeLevelNewHidingHierarchy_When_Generated_Then_EmitsSingleMemberOnly()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            public class Base { public int X { get; set; } }
            public class Mid : Base { [SqlColumnIgnore] public new int X { get; set; } }
            [SqlRowSource]
            public sealed class Derived : Mid { public new int X { get; set; } }
            public static class Caller
            {
                public static int Exec(SqlConnection c, Derived d) => c.Execute("SELECT @X", d);
            }
            """;

        // Act
        (Compilation _, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> genSources) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);
        string generated = string.Join("\n", genSources.Select(static s => s.SourceText.ToString()));

        // Assert
        Assert.IsFalse(diags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
        int paramBindCount = generated.Split("\"@X\"").Length - 1;
        Assert.AreEqual(1, paramBindCount);
    }

    /// <summary>驗證位於 C# 關鍵字命名空間之 SqlRowSource 可正常編譯。</summary>
    [TestMethod]
    public void Given_SqlRowSourceInKeywordNamespace_When_Generated_Then_CompilesWithoutErrors()
    {
        // Arrange
        const string source = """
            using Morion.SqlClient;
            namespace App.@event;
            [SqlRowSource]
            public sealed class EventRow { public int Id { get; set; } }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> diags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

        // Assert
        Assert.IsFalse(diags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
        Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
    }

    /// <summary>驗證具 private 無參數建構子之 struct UDT 回報 MSQL001。</summary>
    [TestMethod]
    public void Given_StructUdtWithPrivateParameterlessCtor_When_Generated_Then_ReportsMsql001()
    {
        // Arrange
        const string source = """
            using System.IO;
            using Microsoft.SqlServer.Server;
            using Morion.SqlClient;
            namespace Sample;
            [SqlUdt(Format = Format.UserDefined)]
            public struct PrivateCtorUdt : IBinarySerialize
            {
                public int X;
                private PrivateCtorUdt() { X = 1; }
                public void Read(BinaryReader r) => X = r.ReadInt32();
                public void Write(BinaryWriter w) => w.Write(X);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> diags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);

        // Assert
        Assert.IsTrue(diags.Any(d => d.Id == "MSQL001" && d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
    }

    /// <summary>驗證 SqlRowSource 含巢狀泛型、8 元素 Tuple、不規則多維陣列、dynamic 與 char/unsigned 成員時可正常編譯。</summary>
    [TestMethod]
    public void Given_SqlRowSourceWithComplexFieldTypes_When_Generated_Then_CompilesWithoutErrors()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using Morion.SqlClient;
            namespace Sample;
            public class Outer<T> { public class Inner<U> { } }
            [SqlRowSource]
            public sealed class ComplexRow
            {
                public Outer<int>.Inner<string>? Nested { get; set; }
                public (int A, int B, int C, int D, int E, int F, int G, string H) EightTuple { get; set; }
                public int[][,] Jagged { get; set; } = [];
                public dynamic? Dyn { get; set; }
                public char Flag { get; set; }
                public sbyte S8 { get; set; }
                public ushort U16 { get; set; }
                public uint U32 { get; set; }
                public ulong U64 { get; set; }
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> diags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source, includeRowSourceAndUdt: true);
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

        // Assert
        Assert.IsFalse(diags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
        Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
    }

    /// <summary>驗證具預設值之 positional readonly record struct 優先選用主建構子以保留預設值。</summary>
    [TestMethod]
    public void Given_PositionalRecordStructWithDefaultParam_When_Generated_Then_UsesPrimaryConstructorWithDefault()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;
            namespace Sample;
            public readonly record struct TaggedPoint(int X, int Y = 10);
            public static class Caller
            {
                public static TaggedPoint? Get(SqlConnection c) => c.QueryFirstOrDefault<TaggedPoint>("SELECT 5 AS X");
            }
            """;

        // Act
        (Compilation _, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> genSources) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        string generated = string.Join("\n", genSources.Select(static s => s.SourceText.ToString()));

        // Assert
        Assert.IsFalse(diags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
        StringAssert.Contains(generated, "new global::Sample.TaggedPoint(");
        StringAssert.Contains(generated, ": 10");
    }

    /// <summary>驗證 #nullable disable 之 DTO 與具預設值 SqlJson 建構子參數可於 #nullable enable 產生碼中零錯誤編譯並保留 sentinel。</summary>
    [TestMethod]
    public void Given_NullableDisableDtoAndDefaultedSqlJsonCtor_When_Generated_Then_CompilesAndPreservesSentinel()
    {
        // Arrange
        const string source = """
            #nullable disable
            using System;
            using Microsoft.Data.SqlClient;
            using Microsoft.Data.SqlTypes;
            using Morion.SqlClient;
            namespace Sample;
            public sealed class LegacyDto
            {
                public string Name { get; set; } = "default";
                public SqlJson Payload { get; set; }
            }
            public sealed record JsonCtorRow(int Id, SqlJson Data = null);
            public sealed class OverloadedCtorDto
            {
                public int Id { get; }
                public OverloadedCtorDto(int id, Guid tag = default) => Id = id;
                public OverloadedCtorDto(int id, DateTime tag = default) => Id = id;
            }
            public static class Caller
            {
                public static LegacyDto GetLegacy(SqlConnection c) => c.QueryFirstOrDefault<LegacyDto>("SELECT NULL AS Name, NULL AS Payload");
                public static JsonCtorRow GetJson(SqlConnection c) => c.QueryFirstOrDefault<JsonCtorRow>("SELECT 1 AS Id, NULL AS Data");
                public static string GetStr(SqlConnection c) => c.ExecuteScalar<string>("SELECT NULL");
            }
            """;

        // Act
        (Compilation comp, ImmutableArray<Diagnostic> diags, ImmutableArray<GeneratedSourceResult> genSources) = OrmSourceGeneratorTests.RunOrmGenerator(source);
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        string generated = string.Join("\n", genSources.Select(static s => s.SourceText.ToString()));

        // Assert
        Assert.IsFalse(diags.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join(Environment.NewLine, diags));
        Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
        StringAssert.Contains(generated, "SqlJson.Null");
        StringAssert.Contains(generated, "default!");
    }

    #endregion
}
