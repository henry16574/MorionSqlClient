using System;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OracleTests;

[SqlUdt(SqlName = "dbo.OraclePoint", Format = Format.UserDefined, MaxByteSize = 32, IsByteOrdered = true)]
public struct OraclePoint : IBinarySerialize
{
    public int X { get; set; }
    public int Y { get; set; }
    public static OraclePoint Null => new();
    public void Read(BinaryReader r) { X = r.ReadInt32(); Y = r.ReadInt32(); }
    public void Write(BinaryWriter w) { w.Write(X); w.Write(Y); }
}

[SqlUserDefinedType(Format.Native, Name = "dbo.OraclePair", IsFixedLength = true)]
public struct OraclePair
{
    public int A;
    public long B;
}

[SqlRowSource]
public sealed class OracleBulkRow
{
    public OracleBulkRow(int id, string code, decimal amt, string? extra)
    {
        Id = id;
        Code = code;
        Amt = amt;
        Extra = extra;
    }

    [SqlColumn(Order = 0)]
    public int Id { get; }

    [SqlColumn("CodeName", Order = 1)]
    public string Code { get; }

    [SqlColumn(Order = 2)]
    public decimal Amt { get; }

    [SqlColumn(Order = 3)]
    public string? Extra { get; }

    [SqlColumnIgnore]
    public string Hidden { get; } = "hidden";
}

/// <summary>
/// 驗證 <c>Morion.SqlClient.SourceGen</c> 產生之零反射 UDT 註冊與 <c>[SqlRowSource]</c> 資料讀取器。
/// </summary>
[TestClass]
public sealed class SourceGenUdtAndRowSourceTests
{
    /// <summary>
    /// 驗證模組初始設定式自動將 <c>[SqlUdt]</c> 與 <c>[SqlUserDefinedType(Format.Native)]</c> 註冊進 <see cref="SqlUdtRegistry"/> 並完成位元序列化往返。
    /// </summary>
    [TestMethod]
    public void Given_SourceGeneratedUdts_When_SerializedAndDeserialized_Then_RoundtripsWithoutReflection()
    {
        // Arrange
        bool hasPoint = SqlUdtRegistry.TryGet(typeof(OraclePoint), out SqlUdtRegistration? pointReg);
        bool hasPair = SqlUdtRegistry.TryGetByName("dbo.OraclePair", out SqlUdtRegistration? pairReg);
        var pt = new OraclePoint { X = 11, Y = -22 };
        var pair = new OraclePair { A = 7, B = 999_999_999_123L };

        // Act
        using var msPt = new MemoryStream();
        pointReg!.Serialize(msPt, pt);
        msPt.Position = 0;
        var ptBack = (OraclePoint)pointReg.Deserialize(msPt);

        using var msPair = new MemoryStream();
        pairReg!.Serialize(msPair, pair);
        msPair.Position = 0;
        var pairBack = (OraclePair)pairReg.Deserialize(msPair);

        // Assert
        Assert.IsTrue(hasPoint);
        Assert.IsTrue(hasPair);
        Assert.AreEqual(8, pointReg.GetSizeInBytes(pt));
        Assert.AreEqual(12, pairReg.GetSizeInBytes(pair));
        Assert.AreEqual(pt.X, ptBack.X);
        Assert.AreEqual(pt.Y, ptBack.Y);
        Assert.AreEqual(pair.A, pairBack.A);
        Assert.AreEqual(pair.B, pairBack.B);
    }

    /// <summary>
    /// 驗證 <c>[SqlRowSource]</c> 產生之 <see cref="DbDataReader"/> 正確套用欄位重新命名、排序、忽略與可空欄位處理。
    /// </summary>
    [TestMethod]
    public async Task Given_SqlRowSourceCollection_When_ReadViaGeneratedDataReader_Then_SchemaAndValuesAreAccurate()
    {
        // Arrange
        var rows = new[]
        {
            new OracleBulkRow(1, "C1", 12.34m, null),
            new OracleBulkRow(2, "C2", 56.78m, "hello"),
        };

        // Act
        using DbDataReader reader = rows.ToSqlDataReader();
        bool r1 = await reader.ReadAsync();
        object v1Id = reader.GetValue(0);
        string v1Code = reader.GetString(1);
        bool v1ExtraNull = reader.IsDBNull(3);
        bool r2 = await reader.ReadAsync();
        string v2Extra = reader.GetString(3);
        DataTable? schema = reader.GetSchemaTable();

        // Assert
        Assert.AreEqual(4, reader.FieldCount);
        Assert.AreEqual("Id", reader.GetName(0));
        Assert.AreEqual("CodeName", reader.GetName(1));
        Assert.AreEqual(1, reader.GetOrdinal("CodeName"));
        Assert.IsTrue(r1);
        Assert.AreEqual(1, v1Id);
        Assert.AreEqual("C1", v1Code);
        Assert.IsTrue(v1ExtraNull);
        Assert.IsTrue(r2);
        Assert.AreEqual("hello", v2Extra);
        Assert.AreEqual(4, schema!.Rows.Count);
    }
}
