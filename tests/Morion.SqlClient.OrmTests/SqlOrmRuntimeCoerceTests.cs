using System;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

public sealed partial class SqlOrmRuntimeTests
{
    #region CoerceParameterValue、NeedsExplicitOutputSize、AddTypedParam 與 TryReadWithMapperOrScalar

    /// <summary>驗證 CoerceParameterValue 遇到 null 或 DBNull 時應回傳 DBNull.Value。</summary>
    [TestMethod]
    public void Given_NullValue_When_CoerceParameterValueCalled_Then_ReturnsDbNull()
    {
        // Arrange
        object? value = null;

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(value, SqlDbType.Int);

        // Assert
        Assert.AreEqual(DBNull.Value, coerced);
    }

    /// <summary>驗證 CoerceParameterValue 將 char 轉為單字元字串。</summary>
    [TestMethod]
    public void Given_CharValue_When_CoerceParameterValueCalled_Then_ReturnsString()
    {
        // Arrange
        char ch = 'K';

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(ch, SqlDbType.NChar);

        // Assert
        Assert.AreEqual("K", coerced);
    }

    /// <summary>驗證 CoerceParameterValue 針對 DateOnly 對應 NVarChar 時應轉為 ISO 日期字串。</summary>
    [TestMethod]
    public void Given_DateOnlyWithNVarChar_When_CoerceParameterValueCalled_Then_ReturnsIsoDateString()
    {
        // Arrange
        var d = new DateOnly(2026, 11, 20);

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(d, SqlDbType.NVarChar);

        // Assert
        Assert.AreEqual("2026-11-20", coerced);
    }

    /// <summary>驗證 CoerceParameterValue 針對 DateOnly 對應 DateTimeOffset 時應轉為 DateTimeOffset。</summary>
    [TestMethod]
    public void Given_DateOnlyWithDateTimeOffset_When_CoerceParameterValueCalled_Then_ReturnsDateTimeOffset()
    {
        // Arrange
        var d = new DateOnly(2026, 11, 20);

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(d, SqlDbType.DateTimeOffset);

        // Assert
        Assert.IsInstanceOfType<DateTimeOffset>(coerced);
    }

    /// <summary>驗證 CoerceParameterValue 針對 DateOnly 對應 DateTime2 時應轉為 DateTime。</summary>
    [TestMethod]
    public void Given_DateOnlyWithDateTime2_When_CoerceParameterValueCalled_Then_ReturnsDateTime()
    {
        // Arrange
        var d = new DateOnly(2026, 11, 20);

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(d, SqlDbType.DateTime2);

        // Assert
        Assert.AreEqual(new DateTime(2026, 11, 20), coerced);
    }

    /// <summary>驗證 CoerceParameterValue 針對 TimeOnly 對應 DateTime2 時應轉為 DateTime。</summary>
    [TestMethod]
    public void Given_TimeOnlyWithDateTime2_When_CoerceParameterValueCalled_Then_ReturnsDateTime()
    {
        // Arrange
        var t = new TimeOnly(8, 15, 30);

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(t, SqlDbType.DateTime2);

        // Assert
        Assert.AreEqual(DateOnly.MinValue.ToDateTime(t), coerced);
    }

    /// <summary>驗證 CoerceParameterValue 針對 TimeOnly 對應 VarChar 時應轉為時間字串。</summary>
    [TestMethod]
    public void Given_TimeOnlyWithVarChar_When_CoerceParameterValueCalled_Then_ReturnsRoundtripString()
    {
        // Arrange
        var t = new TimeOnly(8, 15, 30);

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(t, SqlDbType.VarChar);

        // Assert
        Assert.IsInstanceOfType<string>(coerced);
    }

    /// <summary>驗證 CoerceParameterValue 針對 TimeOnly 對應非時間 SqlDbType 時應轉為 TimeSpan。</summary>
    [TestMethod]
    public void Given_TimeOnlyWithNonTimeDbType_When_CoerceParameterValueCalled_Then_ReturnsTimeSpan()
    {
        // Arrange
        var t = new TimeOnly(8, 15, 30);

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(t, SqlDbType.BigInt);

        // Assert
        Assert.AreEqual(t.ToTimeSpan(), coerced);
    }

    /// <summary>驗證 AddTypedParam 應正確設定 Precision、Scale、Size 與 Direction。</summary>
    [TestMethod]
    public void Given_ExplicitMetadata_When_AddTypedParamCalled_Then_AppliesAllSettings()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter p = SqlOrmRuntime.AddTypedParam(cmd, "Amt", 12.34m, SqlDbType.Decimal, size: 0, precision: 18, scale: 4, dir: ParameterDirection.InputOutput);

        // Assert
        Assert.AreEqual(SqlDbType.Decimal, p.SqlDbType);
        Assert.AreEqual((byte)18, p.Precision);
        Assert.AreEqual((byte)4, p.Scale);
        Assert.AreEqual(ParameterDirection.InputOutput, p.Direction);
    }

    /// <summary>驗證 NeedsExplicitOutputSize 對 VarChar 回傳 true。</summary>
    [TestMethod]
    public void Given_VarCharDbType_When_NeedsExplicitOutputSizeCalled_Then_ReturnsTrue()
    {
        // Arrange
        SqlDbType varChar = SqlDbType.VarChar;

        // Act
        bool needs = SqlOrmRuntime.NeedsExplicitOutputSize(varChar);

        // Assert
        Assert.IsTrue(needs);
    }

    /// <summary>驗證 NeedsExplicitOutputSize 對 Int 回傳 false。</summary>
    [TestMethod]
    public void Given_IntDbType_When_NeedsExplicitOutputSizeCalled_Then_ReturnsFalse()
    {
        // Arrange
        SqlDbType intType = SqlDbType.Int;

        // Act
        bool needs = SqlOrmRuntime.NeedsExplicitOutputSize(intType);

        // Assert
        Assert.IsFalse(needs);
    }

    /// <summary>驗證 TryReadWithMapperOrScalar 對已知純量型別應回傳 false 且不拋出例外。</summary>
    [TestMethod]
    public void Given_KnownScalarType_When_TryReadWithMapperOrScalarCalled_Then_ReturnsFalse()
    {
        // Arrange
        ISqlRowMaterializer<DateOnly>? materializer;

        // Act
        bool hasMapper = SqlOrmRuntime.TryReadWithMapperOrScalar(out materializer);

        // Assert
        Assert.IsFalse(hasMapper);
        Assert.IsNull(materializer);
    }

    /// <summary>驗證 TryReadWithMapperOrScalar 對未註冊自訂類別應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_UnregisteredCustomType_When_TryReadWithMapperOrScalarCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        const string expectedHint = "SqlRowMapperRegistry.Register";

        // Act
        Action act = () => SqlOrmRuntime.TryReadWithMapperOrScalar<UnregisteredDummyRow>(out _);

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, expectedHint);
    }

    #endregion
}
