using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供測試 SourceGen Format.Native 零配置 span 序列化的 UDT 結構。</summary>
[SqlUserDefinedType(Format.Native, IsFixedLength = true, MaxByteSize = 12)]
public struct TestNativeVectorUdt : INullable
{
    public int X;
    public int Y;
    public int Z;

    public bool IsNull => false;
    public static TestNativeVectorUdt Null => default;
}

/// <summary>供測試 SourceGen Format.UserDefined 可重用編解碼器的 UDT 結構。</summary>
[SqlUdt(SqlName = "dbo.TestUserTagUdt", MaxByteSize = 128)]
public sealed class TestUserTagUdt : IBinarySerialize, INullable
{
    public int Code { get; set; }
    public string Label { get; set; } = string.Empty;

    public bool IsNull => false;
    public static TestUserTagUdt Null => new();

    public void Read(BinaryReader r)
    {
        Code = r.ReadInt32();
        Label = r.ReadString();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(Code);
        w.Write(Label ?? string.Empty);
    }
}

/// <summary>
/// 驗證 <see cref="MorionSqlExtensions.QueryIntoAsync{T}"/>、<see cref="MorionSqlExtensions.QueryEachAsync{T}"/>、
/// <see cref="SqlDynamicParameters"/> 結構體項目與字典升級、IN 子句展開快取及 SourceGen UDT 零配置編解碼。
/// </summary>
[TestClass]
public sealed class ZeroGcOrmAndUdtTests
{
    /// <summary>驗證 QueryIntoAsync 可將結果直接附加至呼叫端清單並回傳新增筆數。</summary>
    [TestMethod]
    public async Task Given_CallerOwnedList_When_QueryIntoAsyncCalled_Then_AppendsRowsAndReturnsCount()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        var dest = new List<int> { 99 };

        // Act
        int added = await conn.QueryIntoAsync("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3", dest);

        // Assert
        Assert.AreEqual(3, added);
        CollectionAssert.AreEqual(new[] { 99, 1, 2, 3 }, dest);
    }

    /// <summary>驗證 QueryIntoAsync 傳入 null destination 時應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public async Task Given_NullDestination_When_QueryIntoAsyncCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        await using var conn = new SqlConnection("Server=tcp:127.0.0.1,1433;Database=master;");

        // Act
        Func<Task> act = async () => await conn.QueryIntoAsync<int>("SELECT 1", null!);

        // Assert
        await Assert.ThrowsExceptionAsync<ArgumentNullException>(act);
    }

    /// <summary>驗證 QueryEachAsync 可逐列串流回呼且不配置結果清單。</summary>
    [TestMethod]
    public async Task Given_StreamingQuery_When_QueryEachAsyncCalled_Then_InvokesCallbackPerRow()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        int total = 0;

        // Act
        int count = await conn.QueryEachAsync<int>("SELECT 10 UNION ALL SELECT 20 UNION ALL SELECT 30", v => total += v);

        // Assert
        Assert.AreEqual(3, count);
        Assert.AreEqual(60, total);
    }

    /// <summary>驗證 QueryEachAsync 傳入 null callback 時應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public async Task Given_NullCallback_When_QueryEachAsyncCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        await using var conn = new SqlConnection("Server=tcp:127.0.0.1,1433;Database=master;");

        // Act
        Func<Task> act = async () => await conn.QueryEachAsync<int>("SELECT 1", null!);

        // Assert
        await Assert.ThrowsExceptionAsync<ArgumentNullException>(act);
    }

    /// <summary>驗證 SqlDynamicParameters 在 4 個以下參數時走線性掃描並支援大小寫不敏感覆寫與查詢。</summary>
    [TestMethod]
    public void Given_UpToFourDynamicParams_When_OverwrittenAndQueried_Then_ReturnsUpdatedValue()
    {
        // Arrange
        var dp = new SqlDynamicParameters()
            .Add("a", 1)
            .Add("b", 2)
            .Add("c", 3)
            .Add("A", 10);

        // Act
        int val = dp.Get<int>("a");

        // Assert
        Assert.AreEqual(3, dp.Count);
        Assert.AreEqual(10, val);
    }

    /// <summary>驗證 SqlDynamicParameters 超過 4 個參數時會升級至字典並維持查詢與遺漏鍵邊界行為。</summary>
    [TestMethod]
    public void Given_MoreThanFourDynamicParams_When_PromotedToDictionary_Then_LookupsAndMissingKeySucceed()
    {
        // Arrange
        var dp = new SqlDynamicParameters()
            .Add("p1", 1)
            .Add("p2", 2)
            .Add("p3", 3)
            .Add("p4", 4)
            .Add("p5", 5)
            .Add("p6", 6);

        // Act
        bool found = dp.TryGet<int>("P5", out int v5);
        bool missing = dp.TryGet<int>("nope", out int _);

        // Assert
        Assert.IsTrue(found);
        Assert.AreEqual(5, v5);
        Assert.IsFalse(missing);
    }

    /// <summary>驗證 ExpandInClause 在空集合時會展開為安全的空結果子查詢。</summary>
    [TestMethod]
    public void Given_EmptyCollection_When_ExpandInClauseCalled_Then_GeneratesFalsePredicate()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", Array.Empty<int>());

        // Assert
        StringAssert.Contains(cmd.CommandText, "WHERE 1=0");
        Assert.AreEqual(0, cmd.Parameters.Count);
    }

    /// <summary>驗證 ExpandInClause 在超過快取上限（40 筆）時仍能正確產生參數名稱與數值。</summary>
    [TestMethod]
    public void Given_FortyItems_When_ExpandInClauseCalled_Then_CreatesAllIndexedParameters()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN @BigIds");
        var items = new int[40];
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = i + 1;
        }

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "BigIds", items);

        // Assert
        Assert.AreEqual(40, cmd.Parameters.Count);
        StringAssert.Contains(cmd.CommandText, "@BigIds_39");
        Assert.AreEqual(40, cmd.Parameters[39].Value);
    }

    /// <summary>驗證 SourceGen Format.Native UDT 透過 BinaryPrimitives 與 stackalloc 序列化往返正確。</summary>
    [TestMethod]
    public void Given_NativeUdtStruct_When_SerializedAndDeserializedViaRegistry_Then_RoundtripsExactFields()
    {
        // Arrange
        SqlUdtRegistration reg = SqlUdtRegistry.GetRequired<TestNativeVectorUdt>();
        var input = new TestNativeVectorUdt { X = 11, Y = -22, Z = 33 };

        // Act
        byte[] bytes = reg.SerializeToBytes!(input);
        var output = (TestNativeVectorUdt)reg.DeserializeFromBytes!(bytes);

        // Assert
        Assert.AreEqual(12, bytes.Length);
        Assert.AreEqual(11, output.X);
        Assert.AreEqual(-22, output.Y);
        Assert.AreEqual(33, output.Z);
    }

    /// <summary>驗證 SourceGen Format.Native UDT 反序列化遇截斷位元組陣列時應拋出 EndOfStreamException。</summary>
    [TestMethod]
    public void Given_TruncatedBytes_When_NativeUdtDeserialized_Then_ThrowsEndOfStreamException()
    {
        // Arrange
        SqlUdtRegistration reg = SqlUdtRegistry.GetRequired<TestNativeVectorUdt>();
        var tooShort = new byte[4];

        // Act
        Action act = () => _ = reg.DeserializeFromBytes!(tooShort);

        // Assert
        Assert.ThrowsException<EndOfStreamException>(act);
    }

    /// <summary>驗證 SourceGen Format.UserDefined UDT 透過可重用編解碼器往返與計算長度皆正確。</summary>
    [TestMethod]
    public void Given_UserDefinedUdt_When_SerializedAndMeasuredViaReusableCodecs_Then_RoundtripsAndMatchesSize()
    {
        // Arrange
        SqlUdtRegistration reg = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        var input = new TestUserTagUdt { Code = 777, Label = "ZeroGcTag" };

        // Act
        int measuredSize = reg.GetSizeInBytes(input);
        byte[] bytes = reg.SerializeToBytes!(input);
        var output = (TestUserTagUdt)reg.DeserializeFromBytes!(bytes);

        // Assert
        Assert.AreEqual(bytes.Length, measuredSize);
        Assert.AreEqual(777, output.Code);
        Assert.AreEqual("ZeroGcTag", output.Label);
    }
}
