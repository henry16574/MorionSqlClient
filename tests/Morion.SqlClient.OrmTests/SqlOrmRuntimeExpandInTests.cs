using System;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="SqlOrmRuntime.ExpandInClause"/> 所有型別多載與 SQL 語法詞彙保護分支。
/// </summary>
[TestClass]
public sealed class SqlOrmRuntimeExpandInTests
{
    /// <summary>驗證 ExpandInClause 傳入 null 命令時應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullCommand_When_ExpandInClauseCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        SqlCommand cmd = null!;

        // Act
        Action act = () => SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 1, 2 });

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 ExpandInClause(int) 不帶括號語法時應自動補齊括號與索引參數。</summary>
    [TestMethod]
    public void Given_IntListWithoutParens_When_ExpandInClauseCalled_Then_AddsParensAndIntParams()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 10, 20, 30 });

        // Assert
        Assert.AreEqual("SELECT * FROM T WHERE Id IN (@Ids_0, @Ids_1, @Ids_2)", cmd.CommandText);
        Assert.AreEqual(3, cmd.Parameters.Count);
        Assert.AreEqual(SqlDbType.Int, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(20, cmd.Parameters[1].Value);
    }

    /// <summary>驗證 ExpandInClause 既有外圍括號時應保留括號而不重複包覆。</summary>
    [TestMethod]
    public void Given_SurroundingParens_When_ExpandInClauseCalled_Then_DoesNotDoubleWrapParens()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN (@Ids)");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "@Ids", new[] { 1, 2 });

        // Assert
        Assert.AreEqual("SELECT * FROM T WHERE Id IN (@Ids_0, @Ids_1)", cmd.CommandText);
        Assert.AreEqual(2, cmd.Parameters.Count);
    }

    /// <summary>驗證 ExpandInClause 遇到空集合時應展開為永假子查詢以維持 SQL 語法合法。</summary>
    [TestMethod]
    public void Given_EmptyIntList_When_ExpandInClauseCalled_Then_ExpandsToEmptyPredicateSubquery()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", Array.Empty<int>());

        // Assert
        Assert.AreEqual("SELECT * FROM T WHERE Id IN (SELECT CAST(NULL AS INT) WHERE 1=0)", cmd.CommandText);
        Assert.AreEqual(0, cmd.Parameters.Count);
    }

    /// <summary>驗證 ExpandInClause 遇到 null 集合時應安全展開為永假子查詢。</summary>
    [TestMethod]
    public void Given_NullIntEnumerable_When_ExpandInClauseCalled_Then_ExpandsToEmptyPredicateSubquery()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN (@Ids)");
        int[]? values = null;

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", values);

        // Assert
        Assert.AreEqual("SELECT * FROM T WHERE Id IN (SELECT CAST(NULL AS INT) WHERE 1=0)", cmd.CommandText);
    }

    /// <summary>驗證 ExpandInClause(long) 應展開並綁定 BigInt 參數。</summary>
    [TestMethod]
    public void Given_LongList_When_ExpandInClauseCalled_Then_BindsBigIntParameters()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE BigId IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 100L, 200L });

        // Assert
        Assert.AreEqual(SqlDbType.BigInt, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(200L, cmd.Parameters[1].Value);
    }

    /// <summary>驗證 ExpandInClause(short) 應展開並綁定 SmallInt 參數。</summary>
    [TestMethod]
    public void Given_ShortList_When_ExpandInClauseCalled_Then_BindsSmallIntParameters()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE SmallId IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new short[] { 1, 2 });

        // Assert
        Assert.AreEqual(SqlDbType.SmallInt, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual((short)2, cmd.Parameters[1].Value);
    }

    /// <summary>驗證 ExpandInClause(byte) 應展開並綁定 TinyInt 參數。</summary>
    [TestMethod]
    public void Given_ByteList_When_ExpandInClauseCalled_Then_BindsTinyIntParameters()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE TinyId IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new byte[] { 3, 4 });

        // Assert
        Assert.AreEqual(SqlDbType.TinyInt, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual((byte)4, cmd.Parameters[1].Value);
    }

    /// <summary>驗證 ExpandInClause(string) 應展開並綁定 NVarChar 參數。</summary>
    [TestMethod]
    public void Given_StringList_When_ExpandInClauseCalled_Then_BindsNVarCharParameters()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Code IN @Codes");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Codes", new string?[] { "A", null });

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual("A", cmd.Parameters[0].Value);
        Assert.AreEqual(DBNull.Value, cmd.Parameters[1].Value);
    }

    /// <summary>驗證 ExpandInClause(Guid) 應展開並綁定 UniqueIdentifier 參數。</summary>
    [TestMethod]
    public void Given_GuidList_When_ExpandInClauseCalled_Then_BindsGuidParameters()
    {
        // Arrange
        var g = Guid.NewGuid();
        using var cmd = new SqlCommand("SELECT * FROM T WHERE KeyId IN @Keys");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Keys", new[] { g });

        // Assert
        Assert.AreEqual(SqlDbType.UniqueIdentifier, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(g, cmd.Parameters[0].Value);
    }

    /// <summary>驗證 ExpandInClause(decimal) 應展開並綁定 Decimal 參數。</summary>
    [TestMethod]
    public void Given_DecimalList_When_ExpandInClauseCalled_Then_BindsDecimalParameters()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Price IN @Prices");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Prices", new[] { 1.25m, 2.50m });

        // Assert
        Assert.AreEqual(SqlDbType.Decimal, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(2.50m, cmd.Parameters[1].Value);
    }

    /// <summary>驗證 ExpandInClause 應略過單引號字串字面值內（含跳脫引號）的同名佔位符。</summary>
    [TestMethod]
    public void Given_PlaceholderInsideStringLiteral_When_ExpandInClauseCalled_Then_PreservesLiteral()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT '@Ids''@Ids' AS Txt, * FROM T WHERE Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 5 });

        // Assert
        Assert.AreEqual("SELECT '@Ids''@Ids' AS Txt, * FROM T WHERE Id IN (@Ids_0)", cmd.CommandText);
    }

    /// <summary>驗證 ExpandInClause 應略過單行註解內之同名佔位符。</summary>
    [TestMethod]
    public void Given_PlaceholderInsideLineComment_When_ExpandInClauseCalled_Then_PreservesComment()
    {
        // Arrange
        using var cmd = new SqlCommand("-- skip @Ids\nSELECT * FROM T WHERE Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 8 });

        // Assert
        Assert.AreEqual("-- skip @Ids\nSELECT * FROM T WHERE Id IN (@Ids_0)", cmd.CommandText);
    }

    /// <summary>驗證 ExpandInClause 應略過區塊註解內之同名佔位符。</summary>
    [TestMethod]
    public void Given_PlaceholderInsideBlockComment_When_ExpandInClauseCalled_Then_PreservesBlockComment()
    {
        // Arrange
        using var cmd = new SqlCommand("/* @Ids */ SELECT * FROM T WHERE Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 9 });

        // Assert
        Assert.AreEqual("/* @Ids */ SELECT * FROM T WHERE Id IN (@Ids_0)", cmd.CommandText);
    }

    /// <summary>驗證 ExpandInClause 不應誤匹配前綴相近之較長識別字 @IdsExtra。</summary>
    [TestMethod]
    public void Given_LongerIdentifierWithSamePrefix_When_ExpandInClauseCalled_Then_DoesNotReplacePrefix()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE A = @IdsExtra AND Id IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 1 });

        // Assert
        Assert.AreEqual("SELECT * FROM T WHERE A = @IdsExtra AND Id IN (@Ids_0)", cmd.CommandText);
    }

    /// <summary>驗證 SQL 多次出現相同 @Ids 佔位符時應全部展開且只加入參數一次。</summary>
    [TestMethod]
    public void Given_RepeatedPlaceholder_When_ExpandInClauseCalled_Then_ExpandsBothWithoutDuplicateParams()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN @Ids OR ParentId IN @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "Ids", new[] { 3, 4 });

        // Assert
        Assert.AreEqual("SELECT * FROM T WHERE Id IN (@Ids_0, @Ids_1) OR ParentId IN (@Ids_0, @Ids_1)", cmd.CommandText);
        Assert.AreEqual(2, cmd.Parameters.Count);
    }
}
