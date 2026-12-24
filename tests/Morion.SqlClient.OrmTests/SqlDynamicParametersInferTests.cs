using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.IO;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

public sealed partial class SqlDynamicParametersTests
{
    /// <summary>驗證 InferTypeAndSize 遇到 null 時應回傳 null SqlDbType 與原大小。</summary>
    [TestMethod]
    public void Given_NullValue_When_InferTypeAndSize_Then_ReturnsNullDbType()
    {
        // Arrange
        object? value = null;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, 12);

        // Assert
        Assert.IsNull(dbType);
        Assert.AreEqual(12, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 DBNull 時應回傳 null SqlDbType。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_InferTypeAndSize_Then_ReturnsNullDbType()
    {
        // Arrange
        object value = DBNull.Value;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.IsNull(dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到短字串 Input 時應回傳 NVarChar(4000)。</summary>
    [TestMethod]
    public void Given_ShortInputString_When_InferTypeAndSize_Then_ReturnsNVarChar4000()
    {
        // Arrange
        string value = "hello";

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, dbType);
        Assert.AreEqual(4000, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到超過 4000 字元字串 Input 時應回傳 NVarChar(-1)。</summary>
    [TestMethod]
    public void Given_LongInputString_When_InferTypeAndSize_Then_ReturnsNVarCharMinusOne()
    {
        // Arrange
        string value = new('x', 4001);

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, dbType);
        Assert.AreEqual(-1, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 Output 字串時應回傳 NVarChar(-1)。</summary>
    [TestMethod]
    public void Given_OutputString_When_InferTypeAndSize_Then_ReturnsNVarCharMinusOne()
    {
        // Arrange
        string value = "out";

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Output, null);

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, dbType);
        Assert.AreEqual(-1, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 char 時應回傳 NChar(1)。</summary>
    [TestMethod]
    public void Given_CharValue_When_InferTypeAndSize_Then_ReturnsNCharOne()
    {
        // Arrange
        char value = 'Z';

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.NChar, dbType);
        Assert.AreEqual(1, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 bool 時應回傳 Bit。</summary>
    [TestMethod]
    public void Given_BoolValue_When_InferTypeAndSize_Then_ReturnsBit()
    {
        // Arrange
        bool value = true;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Bit, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 byte 時應回傳 TinyInt。</summary>
    [TestMethod]
    public void Given_ByteValue_When_InferTypeAndSize_Then_ReturnsTinyInt()
    {
        // Arrange
        byte value = 200;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.TinyInt, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 short 時應回傳 SmallInt。</summary>
    [TestMethod]
    public void Given_ShortValue_When_InferTypeAndSize_Then_ReturnsSmallInt()
    {
        // Arrange
        short value = -12;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.SmallInt, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 int 時應回傳 Int。</summary>
    [TestMethod]
    public void Given_IntValue_When_InferTypeAndSize_Then_ReturnsInt()
    {
        // Arrange
        int value = 42;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Int, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 long 時應回傳 BigInt。</summary>
    [TestMethod]
    public void Given_LongValue_When_InferTypeAndSize_Then_ReturnsBigInt()
    {
        // Arrange
        long value = 9_000_000_000L;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.BigInt, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 float 時應回傳 Real。</summary>
    [TestMethod]
    public void Given_FloatValue_When_InferTypeAndSize_Then_ReturnsReal()
    {
        // Arrange
        float value = 1.5f;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Real, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 double 時應回傳 Float。</summary>
    [TestMethod]
    public void Given_DoubleValue_When_InferTypeAndSize_Then_ReturnsFloat()
    {
        // Arrange
        double value = 3.14;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Float, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 decimal 時應回傳 Decimal。</summary>
    [TestMethod]
    public void Given_DecimalValue_When_InferTypeAndSize_Then_ReturnsDecimal()
    {
        // Arrange
        decimal value = 19.95m;

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Decimal, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 Guid 時應回傳 UniqueIdentifier。</summary>
    [TestMethod]
    public void Given_GuidValue_When_InferTypeAndSize_Then_ReturnsUniqueIdentifier()
    {
        // Arrange
        Guid value = Guid.NewGuid();

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.UniqueIdentifier, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 DateOnly 時應回傳 Date。</summary>
    [TestMethod]
    public void Given_DateOnlyValue_When_InferTypeAndSize_Then_ReturnsDate()
    {
        // Arrange
        var value = new DateOnly(2026, 11, 20);

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Date, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 TimeOnly 時應回傳 Time。</summary>
    [TestMethod]
    public void Given_TimeOnlyValue_When_InferTypeAndSize_Then_ReturnsTime()
    {
        // Arrange
        var value = new TimeOnly(9, 30, 0);

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Time, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 DateTime 時應回傳 DateTime2。</summary>
    [TestMethod]
    public void Given_DateTimeValue_When_InferTypeAndSize_Then_ReturnsDateTime2()
    {
        // Arrange
        var value = new DateTime(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc);

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.DateTime2, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 DateTimeOffset 時應回傳 DateTimeOffset。</summary>
    [TestMethod]
    public void Given_DateTimeOffsetValue_When_InferTypeAndSize_Then_ReturnsDateTimeOffset()
    {
        // Arrange
        var value = new DateTimeOffset(2026, 11, 20, 9, 30, 0, TimeSpan.FromHours(8));

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.DateTimeOffset, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 TimeSpan 時應回傳 Time。</summary>
    [TestMethod]
    public void Given_TimeSpanValue_When_InferTypeAndSize_Then_ReturnsTime()
    {
        // Arrange
        var value = TimeSpan.FromMinutes(15);

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Time, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到短 byte[] Input 時應回傳 VarBinary(8000)。</summary>
    [TestMethod]
    public void Given_ShortByteArrayInput_When_InferTypeAndSize_Then_ReturnsVarBinary8000()
    {
        // Arrange
        byte[] value = { 1, 2, 3 };

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.VarBinary, dbType);
        Assert.AreEqual(8000, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到超過 8000 位元組陣列或 Output 時應回傳 VarBinary(-1)。</summary>
    [TestMethod]
    public void Given_LongByteArrayInput_When_InferTypeAndSize_Then_ReturnsVarBinaryMinusOne()
    {
        // Arrange
        byte[] value = new byte[8001];

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.VarBinary, dbType);
        Assert.AreEqual(-1, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 Output byte[] 時應回傳 VarBinary(-1)。</summary>
    [TestMethod]
    public void Given_OutputByteArray_When_InferTypeAndSize_Then_ReturnsVarBinaryMinusOne()
    {
        // Arrange
        byte[] value = { 1 };

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Output, null);

        // Assert
        Assert.AreEqual(SqlDbType.VarBinary, dbType);
        Assert.AreEqual(-1, size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 SqlJson 時應回傳 Json 型別。</summary>
    [TestMethod]
    public void Given_SqlJsonValue_When_InferTypeAndSize_Then_ReturnsJson()
    {
        // Arrange
        var value = new SqlJson("{\"a\":1}");

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbTypeExtensions.Json, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 ISqlVector 時應回傳 Vector 並強制忽略既有大小。</summary>
    [TestMethod]
    public void Given_SqlVectorValue_When_InferTypeAndSize_Then_ReturnsVectorWithNullSize()
    {
        // Arrange
        var value = new SqlVector<float>(new float[] { 1f, 2f });

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, 99);

        // Assert
        Assert.AreEqual(SqlDbTypeExtensions.Vector, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 SqlXml 時應回傳 Xml 型別。</summary>
    [TestMethod]
    public void Given_SqlXmlValue_When_InferTypeAndSize_Then_ReturnsXml()
    {
        // Arrange
        using var xr = XmlReader.Create(new StringReader("<r/>"));
        var value = new SqlXml(xr);

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Xml, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 DbDataReader 時應回傳 Structured。</summary>
    [TestMethod]
    public void Given_DbDataReader_When_InferTypeAndSize_Then_ReturnsStructured()
    {
        // Arrange
        DbDataReader value = Substitute.For<DbDataReader>();

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Structured, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到 SqlDataRecord 序列時應回傳 Structured。</summary>
    [TestMethod]
    public void Given_SqlDataRecordSequence_When_InferTypeAndSize_Then_ReturnsStructured()
    {
        // Arrange
        IEnumerable<SqlDataRecord> value = Array.Empty<SqlDataRecord>();

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, null);

        // Assert
        Assert.AreEqual(SqlDbType.Structured, dbType);
        Assert.IsNull(size);
    }

    /// <summary>驗證 InferTypeAndSize 遇到未知型別物件時應落入 default 分支回傳 null SqlDbType。</summary>
    [TestMethod]
    public void Given_UnrecognizedObject_When_InferTypeAndSize_Then_ReturnsNullDbTypeAndPreservesSize()
    {
        // Arrange
        object value = new Uri("https://example.invalid");

        // Act
        var (dbType, size) = SqlDynamicParameters.InferTypeAndSize(value, ParameterDirection.Input, 32);

        // Assert
        Assert.IsNull(dbType);
        Assert.AreEqual(32, size);
    }
}
