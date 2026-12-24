using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="SqlDynamicParameters"/> 之參數新增、取代、TVP/JSON/VECTOR 封裝、讀取與命令綁定回寫行為。
/// </summary>
[TestClass]
public sealed partial class SqlDynamicParametersTests
{
    /// <summary>驗證明確指定 NVarChar 且字串長度未超過 4000 時，大小應設為 4000。</summary>
    [TestMethod]
    public void Given_ExplicitNVarCharShortString_When_AddedAndApplied_Then_SetsSize4000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("Name", "abc", dbType: SqlDbType.NVarChar);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(4000, cmd.Parameters[0].Size);
    }

    /// <summary>驗證明確指定固定寬度 NChar 且未顯式指定大小時，不得設為非法 -1，應保留實際長度。</summary>
    [TestMethod]
    public void Given_ExplicitNCharLongString_When_AddedAndApplied_Then_PreservesActualLengthWithoutMinusOne()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();
        string longText = new('x', 4001);

        // Act
        dp.Add("@Code", longText, dbType: SqlDbType.NChar);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.NChar, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(4001, cmd.Parameters[0].Size);
    }

    /// <summary>驗證明確指定 VarChar 且字串長度未超過 8000 時，大小應設為 8000。</summary>
    [TestMethod]
    public void Given_ExplicitVarCharShortString_When_AddedAndApplied_Then_SetsSize8000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("Code", "ascii", dbType: SqlDbType.VarChar);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.VarChar, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(8000, cmd.Parameters[0].Size);
    }

    /// <summary>驗證明確指定固定寬度 Char 且未顯式指定大小時，不得設為非法 -1，應保留實際長度。</summary>
    [TestMethod]
    public void Given_ExplicitCharLongString_When_AddedAndApplied_Then_PreservesActualLengthWithoutMinusOne()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();
        string longAscii = new('a', 8001);

        // Act
        dp.Add("Code", longAscii, dbType: SqlDbType.Char);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.Char, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(8001, cmd.Parameters[0].Size);
    }

    /// <summary>驗證明確指定 VarBinary 且位元組陣列未超過 8000 時，大小應設為 8000。</summary>
    [TestMethod]
    public void Given_ExplicitVarBinaryShortBytes_When_AddedAndApplied_Then_SetsSize8000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("Data", new byte[] { 1, 2, 3 }, dbType: SqlDbType.VarBinary);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.VarBinary, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(8000, cmd.Parameters[0].Size);
    }

    /// <summary>驗證明確指定固定寬度 Binary 且未顯式指定大小時，不得設為非法 -1，應保留實際長度。</summary>
    [TestMethod]
    public void Given_ExplicitBinaryLongBytes_When_AddedAndApplied_Then_PreservesActualLengthWithoutMinusOne()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("Data", new byte[8001], dbType: SqlDbType.Binary);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.Binary, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(8001, cmd.Parameters[0].Size);
    }

    /// <summary>驗證以不同大小寫與前綴取代既有參數時，應覆寫原參數並維持 Count 為 1。</summary>
    [TestMethod]
    public void Given_ExistingParameter_When_ReplacedCaseInsensitively_Then_UpdatesValueAndKeepsCountOne()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("@UserId", 10);

        // Act
        dp.Add("userid", 42);

        // Assert
        Assert.AreEqual(1, dp.Count);
        Assert.AreEqual(42, dp.Get<int>("@UserId"));
    }

    /// <summary>驗證傳入空白參數名稱至 Add 時，應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_WhitespaceName_When_AddCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        Action act = () => dp.Add("   ", 1);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 AddTvp 應設定 Structured 型別與 TypeName 並保留 DbDataReader。</summary>
    [TestMethod]
    public void Given_ValidReader_When_AddTvpAndApplied_Then_ConfiguresStructuredParameter()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();
        DbDataReader reader = Substitute.For<DbDataReader>();

        // Act
        dp.AddTvp("Rows", "dbo.MyTvp", reader);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.Structured, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual("dbo.MyTvp", cmd.Parameters[0].TypeName);
        Assert.AreSame(reader, cmd.Parameters[0].Value);
    }

    /// <summary>驗證 AddTvp 傳入空白 typeName 時，應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_BlankTypeName_When_AddTvpCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        DbDataReader reader = Substitute.For<DbDataReader>();

        // Act
        Action act = () => dp.AddTvp("Rows", " ", reader);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 AddTvp 傳入 null reader 時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullReader_When_AddTvpCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        Action act = () => dp.AddTvp("Rows", "dbo.MyTvp", null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 AddJson 傳入有效 JSON 字串時，應封裝為非空 SqlJson 與 Json 型別。</summary>
    [TestMethod]
    public void Given_JsonString_When_AddJsonAndApplied_Then_BindsSqlJsonParameter()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.AddJson("Doc", "{\"ok\":true}");
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbTypeExtensions.Json, cmd.Parameters[0].SqlDbType);
        var sj = (SqlJson)cmd.Parameters[0].Value;
        Assert.IsFalse(sj.IsNull);
        Assert.AreEqual("{\"ok\":true}", sj.Value);
    }

    /// <summary>驗證 AddJson 傳入 null 時，應封裝為 IsNull 為 true 之 SqlJson。</summary>
    [TestMethod]
    public void Given_NullJson_When_AddJsonAndApplied_Then_BindsNullSqlJson()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.AddJson("Doc", null);
        dp.ApplyTo(cmd);

        // Assert
        var sj = (SqlJson)cmd.Parameters[0].Value;
        Assert.IsTrue(sj.IsNull);
    }

    /// <summary>驗證 AddVector 應封裝為 SqlVector 並略過 Size 設定。</summary>
    [TestMethod]
    public void Given_VectorMemory_When_AddVectorAndApplied_Then_BindsVectorWithoutSize()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();
        float[] vec = { 1.0f, 2.5f };

        // Act
        dp.AddVector("Emb", vec);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbTypeExtensions.Vector, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(16, cmd.Parameters[0].Size);
        Assert.IsInstanceOfType<SqlVector<float>>(cmd.Parameters[0].Value);
        Assert.AreEqual(2, ((SqlVector<float>)cmd.Parameters[0].Value).Length);
    }

    /// <summary>驗證 Get 在參數不存在時應拋出 KeyNotFoundException。</summary>
    [TestMethod]
    public void Given_MissingParameter_When_GetCalled_Then_ThrowsKeyNotFoundException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        Action act = () => dp.Get<int>("NotExists");

        // Assert
        Assert.ThrowsException<KeyNotFoundException>(act);
    }

    /// <summary>驗證 TryGet 在參數存在時應回傳 true 並轉型為目標型別。</summary>
    [TestMethod]
    public void Given_ExistingParameter_When_TryGetCalled_Then_ReturnsTrueWithConvertedValue()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("Amount", "123");

        // Act
        bool found = dp.TryGet<int>("@Amount", out int value);

        // Assert
        Assert.IsTrue(found);
        Assert.AreEqual(123, value);
    }

    /// <summary>驗證 TryGet 在參數不存在時應回傳 false 並輸出預設值。</summary>
    [TestMethod]
    public void Given_MissingParameter_When_TryGetCalled_Then_ReturnsFalse()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        bool found = dp.TryGet<int>("Missing", out int value);

        // Assert
        Assert.IsFalse(found);
        Assert.AreEqual(0, value);
    }

    /// <summary>驗證 TryGet 在名稱為空白時應回傳 false。</summary>
    [TestMethod]
    public void Given_WhitespaceName_When_TryGetCalled_Then_ReturnsFalse()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        bool found = dp.TryGet<string>("  ", out string? value);

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(value);
    }

    /// <summary>驗證 ApplyTo 傳入 null 命令時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullCommand_When_ApplyToCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        Action act = () => dp.ApplyTo(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 ApplyTo 對 Output NVarChar 未指定大小時應自動補齊 Size 為 -1。</summary>
    [TestMethod]
    public void Given_OutputNVarCharWithoutSize_When_ApplyToCalled_Then_SetsSizeMinusOne()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("OutMsg", dbType: SqlDbType.NVarChar, direction: ParameterDirection.Output);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(-1, cmd.Parameters[0].Size);
        Assert.AreEqual(ParameterDirection.Output, cmd.Parameters[0].Direction);
    }

    /// <summary>驗證 ApplyTo 對 Precision、Scale 與 Udt TypeName 應正確套用至 SqlParameter。</summary>
    [TestMethod]
    public void Given_PrecisionScaleAndUdt_When_ApplyToCalled_Then_SetsAllMetadata()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("Price", 12.34m, dbType: SqlDbType.Decimal, precision: 10, scale: 2);
        dp.Add("Geo", null, dbType: SqlDbType.Udt, typeName: "dbo.GeoPoint");
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual((byte)10, cmd.Parameters[0].Precision);
        Assert.AreEqual((byte)2, cmd.Parameters[0].Scale);
        Assert.AreEqual("dbo.GeoPoint", cmd.Parameters[1].UdtTypeName);
    }

    /// <summary>驗證 ReadBackFrom 傳入 null 命令時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullCommand_When_ReadBackFromCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        Action act = () => dp.ReadBackFrom(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 ReadBackFrom 應略過 Input 並自已綁定之 Output 與 ReturnValue 參數回讀數值。</summary>
    [TestMethod]
    public void Given_BoundOutputAndInputParameters_When_ReadBackFromCalled_Then_UpdatesOnlyNonInput()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("InVal", 5, direction: ParameterDirection.Input);
        dp.Add("OutVal", 0, dbType: SqlDbType.Int, direction: ParameterDirection.Output);
        dp.Add("RetVal", 0, dbType: SqlDbType.Int, direction: ParameterDirection.ReturnValue);
        using var cmd = new SqlCommand();
        dp.ApplyTo(cmd);
        cmd.Parameters["@InVal"].Value = 999;
        cmd.Parameters["@OutVal"].Value = 88;
        cmd.Parameters["@RetVal"].Value = 7;

        // Act
        dp.ReadBackFrom(cmd);

        // Assert
        Assert.AreEqual(5, dp.Get<int>("InVal"));
        Assert.AreEqual(88, dp.Get<int>("OutVal"));
        Assert.AreEqual(7, dp.Get<int>("RetVal"));
    }

    /// <summary>驗證 BoundParameter 為 null 時，ReadBackFrom 應依名稱自 command.Parameters 索引回讀。</summary>
    [TestMethod]
    public void Given_UnboundOutputEntry_When_ReadBackFromCalled_Then_ResolvesByNameFromCommand()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("OutVal", 0, dbType: SqlDbType.Int, direction: ParameterDirection.Output);
        using var cmd = new SqlCommand();
        cmd.Parameters.Add(new SqlParameter("@OutVal", SqlDbType.Int) { Direction = ParameterDirection.Output, Value = 77 });

        // Act
        dp.ReadBackFrom(cmd);

        // Assert
        Assert.AreEqual(77, dp.Get<int>("OutVal"));
    }
}
