using System;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="SqlOrmRuntime.ConvertScalar{T}"/> 針對空值、數值型別、布林與列舉之無反射轉換分支。
/// </summary>
[TestClass]
public sealed partial class SqlOrmRuntimeConvertScalarTests
{
    private enum ByteEnum : byte { None = 0, First = 1 }
    private enum SByteEnum : sbyte { Neg = -1, Pos = 2 }
    private enum Int16Enum : short { Low = -10, High = 10 }
    private enum UInt16Enum : ushort { Val = 500 }
    private enum Int32Enum : int { Active = 7 }
    private enum UInt32Enum : uint { Big = 70000 }
    private enum Int64Enum : long { Huge = 5_000_000_000L }
    private enum UInt64Enum : ulong { MaxLike = 10_000_000_000UL }

    /// <summary>驗證 ConvertScalar 遇到 null 時應回傳型別預設值。</summary>
    [TestMethod]
    public void Given_Null_When_ConvertScalar_Then_ReturnsDefault()
    {
        // Arrange
        object? raw = null;

        // Act
        int? result = SqlOrmRuntime.ConvertScalar<int?>(raw);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 ConvertScalar 遇到 DBNull 時應回傳型別預設值。</summary>
    [TestMethod]
    public void Given_DbNull_When_ConvertScalar_Then_ReturnsDefault()
    {
        // Arrange
        object raw = DBNull.Value;

        // Act
        int result = SqlOrmRuntime.ConvertScalar<int>(raw);

        // Assert
        Assert.AreEqual(0, result);
    }

    /// <summary>驗證 ConvertScalar 遇到已符合目標型別 T 的實例時應直接回傳。</summary>
    [TestMethod]
    public void Given_ExactTypeMatch_When_ConvertScalar_Then_ReturnsDirectInstance()
    {
        // Arrange
        var expected = new SqlJson("{\"direct\":true}");

        // Act
        SqlJson result = SqlOrmRuntime.ConvertScalar<SqlJson>(expected);

        // Assert
        Assert.AreSame(expected, result);
    }

    /// <summary>驗證 ConvertScalar 遇到 IsNull 為 true 的 INullable 時應回傳預設值。</summary>
    [TestMethod]
    public void Given_IsNullSqlNullable_When_ConvertScalarToString_Then_ReturnsNull()
    {
        // Arrange
        object raw = SqlJson.Null;

        // Act
        string? result = SqlOrmRuntime.ConvertScalar<string?>(raw);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 ConvertScalar 轉換整數 1 至 bool 應回傳 true。</summary>
    [TestMethod]
    public void Given_IntOne_When_ConvertScalarToBool_Then_ReturnsTrue()
    {
        // Arrange
        object raw = 1;

        // Act
        bool result = SqlOrmRuntime.ConvertScalar<bool>(raw);

        // Assert
        Assert.IsTrue(result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int32 至 byte? 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToNullableByte_Then_ReturnsByte()
    {
        // Arrange
        object raw = 250;

        // Act
        byte? result = SqlOrmRuntime.ConvertScalar<byte?>(raw);

        // Assert
        Assert.AreEqual((byte)250, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int32 至 sbyte 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToSByte_Then_ReturnsSByte()
    {
        // Arrange
        object raw = -12;

        // Act
        sbyte result = SqlOrmRuntime.ConvertScalar<sbyte>(raw);

        // Assert
        Assert.AreEqual((sbyte)-12, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int32 至 short 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToInt16_Then_ReturnsInt16()
    {
        // Arrange
        object raw = -320;

        // Act
        short result = SqlOrmRuntime.ConvertScalar<short>(raw);

        // Assert
        Assert.AreEqual((short)-320, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int32 至 ushort 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToUInt16_Then_ReturnsUInt16()
    {
        // Arrange
        object raw = 60000;

        // Act
        ushort result = SqlOrmRuntime.ConvertScalar<ushort>(raw);

        // Assert
        Assert.AreEqual((ushort)60000, result);
    }

    /// <summary>驗證 ConvertScalar 轉換字串至 int 應正確解析。</summary>
    [TestMethod]
    public void Given_NumericString_When_ConvertScalarToInt32_Then_ReturnsInt32()
    {
        // Arrange
        object raw = "42";

        // Act
        int result = SqlOrmRuntime.ConvertScalar<int>(raw);

        // Assert
        Assert.AreEqual(42, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int64 至 uint 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int64_When_ConvertScalarToUInt32_Then_ReturnsUInt32()
    {
        // Arrange
        object raw = 3_000_000_000L;

        // Act
        uint result = SqlOrmRuntime.ConvertScalar<uint>(raw);

        // Assert
        Assert.AreEqual(3_000_000_000U, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int32 至 long? 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToNullableInt64_Then_ReturnsInt64()
    {
        // Arrange
        object raw = 999;

        // Act
        long? result = SqlOrmRuntime.ConvertScalar<long?>(raw);

        // Assert
        Assert.AreEqual(999L, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Decimal 至 ulong 應正確轉型。</summary>
    [TestMethod]
    public void Given_Decimal_When_ConvertScalarToUInt64_Then_ReturnsUInt64()
    {
        // Arrange
        object raw = 123456789012m;

        // Act
        ulong result = SqlOrmRuntime.ConvertScalar<ulong>(raw);

        // Assert
        Assert.AreEqual(123456789012UL, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Double 至 float 應正確轉型。</summary>
    [TestMethod]
    public void Given_Double_When_ConvertScalarToSingle_Then_ReturnsSingle()
    {
        // Arrange
        object raw = 2.5d;

        // Act
        float result = SqlOrmRuntime.ConvertScalar<float>(raw);

        // Assert
        Assert.AreEqual(2.5f, result);
    }

    /// <summary>驗證 ConvertScalar 轉換 Decimal 至 double 應正確轉型。</summary>
    [TestMethod]
    public void Given_Decimal_When_ConvertScalarToDouble_Then_ReturnsDouble()
    {
        // Arrange
        object raw = 3.25m;

        // Act
        double result = SqlOrmRuntime.ConvertScalar<double>(raw);

        // Assert
        Assert.AreEqual(3.25d, result, 1e-9);
    }

    /// <summary>驗證 ConvertScalar 轉換 Int32 至 decimal 應正確轉型。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToDecimal_Then_ReturnsDecimal()
    {
        // Arrange
        object raw = 500;

        // Act
        decimal result = SqlOrmRuntime.ConvertScalar<decimal>(raw);

        // Assert
        Assert.AreEqual(500m, result);
    }

    /// <summary>驗證 ConvertScalar 針對 Byte 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToByteEnum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = 1;

        // Act
        ByteEnum result = SqlOrmRuntime.ConvertScalar<ByteEnum>(raw);

        // Assert
        Assert.AreEqual(ByteEnum.First, result);
    }

    /// <summary>驗證 ConvertScalar 針對 SByte 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToSByteEnum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = -1;

        // Act
        SByteEnum result = SqlOrmRuntime.ConvertScalar<SByteEnum>(raw);

        // Assert
        Assert.AreEqual(SByteEnum.Neg, result);
    }

    /// <summary>驗證 ConvertScalar 針對 Int16 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToInt16Enum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = -10;

        // Act
        Int16Enum result = SqlOrmRuntime.ConvertScalar<Int16Enum>(raw);

        // Assert
        Assert.AreEqual(Int16Enum.Low, result);
    }

    /// <summary>驗證 ConvertScalar 針對 UInt16 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToUInt16Enum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = 500;

        // Act
        UInt16Enum result = SqlOrmRuntime.ConvertScalar<UInt16Enum>(raw);

        // Assert
        Assert.AreEqual(UInt16Enum.Val, result);
    }

    /// <summary>驗證 ConvertScalar 針對 Int32 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToInt32Enum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = 7L;

        // Act
        Int32Enum result = SqlOrmRuntime.ConvertScalar<Int32Enum>(raw);

        // Assert
        Assert.AreEqual(Int32Enum.Active, result);
    }

    /// <summary>驗證 ConvertScalar 針對 UInt32 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToUInt32Enum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = 70000L;

        // Act
        UInt32Enum result = SqlOrmRuntime.ConvertScalar<UInt32Enum>(raw);

        // Assert
        Assert.AreEqual(UInt32Enum.Big, result);
    }

    /// <summary>驗證 ConvertScalar 針對 Int64 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToInt64Enum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = 5_000_000_000m;

        // Act
        Int64Enum result = SqlOrmRuntime.ConvertScalar<Int64Enum>(raw);

        // Assert
        Assert.AreEqual(Int64Enum.Huge, result);
    }

    /// <summary>驗證 ConvertScalar 針對 UInt64 基底列舉應正確轉換。</summary>
    [TestMethod]
    public void Given_NumericValue_When_ConvertScalarToUInt64Enum_Then_ReturnsEnum()
    {
        // Arrange
        object raw = 10_000_000_000m;

        // Act
        UInt64Enum result = SqlOrmRuntime.ConvertScalar<UInt64Enum>(raw);

        // Assert
        Assert.AreEqual(UInt64Enum.MaxLike, result);
    }

    /// <summary>驗證 ConvertScalar 遇到無法解析之數值字串時應拋出 FormatException。</summary>
    [TestMethod]
    public void Given_InvalidNumericString_When_ConvertScalarToInt32_Then_ThrowsFormatException()
    {
        // Arrange
        object raw = "not-a-number";

        // Act
        Action act = () => SqlOrmRuntime.ConvertScalar<int>(raw);

        // Assert
        Assert.ThrowsException<FormatException>(act);
    }
}
