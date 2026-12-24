using System;
using System.Data.SqlTypes;
using System.IO;
using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

public sealed partial class SqlOrmRuntimeConvertScalarTests
{
    /// <summary>驗證 ConvertScalar 將 SqlJson 轉為 string 時應取得 JSON 文字。</summary>
    [TestMethod]
    public void Given_SqlJson_When_ConvertScalarToString_Then_ReturnsJsonText()
    {
        // Arrange
        object raw = new SqlJson("{\"a\":1}");

        // Act
        string result = SqlOrmRuntime.ConvertScalar<string>(raw);

        // Assert
        Assert.AreEqual("{\"a\":1}", result);
    }

    /// <summary>驗證 ConvertScalar 將 SqlXml 轉為 string 時應取得 XML 文字。</summary>
    [TestMethod]
    public void Given_SqlXml_When_ConvertScalarToString_Then_ReturnsXmlText()
    {
        // Arrange
        using var xr = XmlReader.Create(new StringReader("<k>v</k>"));
        object raw = new SqlXml(xr);

        // Act
        string result = SqlOrmRuntime.ConvertScalar<string>(raw);

        // Assert
        Assert.AreEqual("<k>v</k>", result);
    }

    /// <summary>驗證 ConvertScalar 將 int 轉為 string 時應使用 InvariantCulture。</summary>
    [TestMethod]
    public void Given_Int32_When_ConvertScalarToString_Then_ReturnsString()
    {
        // Arrange
        object raw = 2026;

        // Act
        string result = SqlOrmRuntime.ConvertScalar<string>(raw);

        // Assert
        Assert.AreEqual("2026", result);
    }

    /// <summary>驗證 ConvertScalar 將非空字串轉為 char 時應取首字元。</summary>
    [TestMethod]
    public void Given_NonEmptyString_When_ConvertScalarToChar_Then_ReturnsFirstChar()
    {
        // Arrange
        object raw = "Ruri";

        // Act
        char result = SqlOrmRuntime.ConvertScalar<char>(raw);

        // Assert
        Assert.AreEqual('R', result);
    }

    /// <summary>驗證 ConvertScalar 將空字串轉為 char 時應回傳 '\0'。</summary>
    [TestMethod]
    public void Given_EmptyString_When_ConvertScalarToChar_Then_ReturnsNullChar()
    {
        // Arrange
        object raw = string.Empty;

        // Act
        char result = SqlOrmRuntime.ConvertScalar<char>(raw);

        // Assert
        Assert.AreEqual('\0', result);
    }

    /// <summary>驗證 ConvertScalar 將 ASCII 整數轉為 char 時應轉換為對應字元。</summary>
    [TestMethod]
    public void Given_AsciiCode_When_ConvertScalarToChar_Then_ReturnsChar()
    {
        // Arrange
        object raw = 65;

        // Act
        char result = SqlOrmRuntime.ConvertScalar<char>(raw);

        // Assert
        Assert.AreEqual('A', result);
    }

    /// <summary>驗證 ConvertScalar 將 Guid 字串轉為 Guid 時應正確解析。</summary>
    [TestMethod]
    public void Given_GuidString_When_ConvertScalarToGuid_Then_ParsesGuid()
    {
        // Arrange
        var expected = Guid.NewGuid();
        object raw = expected.ToString();

        // Act
        Guid result = SqlOrmRuntime.ConvertScalar<Guid>(raw);

        // Assert
        Assert.AreEqual(expected, result);
    }

    /// <summary>驗證 ConvertScalar 將 16 位元組陣列轉為 Guid 時應正確建構。</summary>
    [TestMethod]
    public void Given_GuidBytes_When_ConvertScalarToGuid_Then_CreatesGuid()
    {
        // Arrange
        var expected = Guid.NewGuid();
        object raw = expected.ToByteArray();

        // Act
        Guid result = SqlOrmRuntime.ConvertScalar<Guid>(raw);

        // Assert
        Assert.AreEqual(expected, result);
    }

    /// <summary>驗證 ConvertScalar 將 DateOnly 轉為 DateTime 時應設為當天午夜。</summary>
    [TestMethod]
    public void Given_DateOnly_When_ConvertScalarToDateTime_Then_ReturnsMidnightDateTime()
    {
        // Arrange
        object raw = new DateOnly(2026, 11, 20);

        // Act
        DateTime result = SqlOrmRuntime.ConvertScalar<DateTime>(raw);

        // Assert
        Assert.AreEqual(new DateTime(2026, 11, 20), result);
    }

    /// <summary>驗證 ConvertScalar 將 DateTimeOffset 轉為 DateTime 時應取其 DateTime 屬性。</summary>
    [TestMethod]
    public void Given_DateTimeOffset_When_ConvertScalarToDateTime_Then_ReturnsDateTime()
    {
        // Arrange
        var dto = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.FromHours(8));

        // Act
        DateTime result = SqlOrmRuntime.ConvertScalar<DateTime>(dto);

        // Assert
        Assert.AreEqual(dto.DateTime, result);
    }

    /// <summary>驗證 ConvertScalar 將日期字串轉為 DateTime 時應正確解析。</summary>
    [TestMethod]
    public void Given_DateTimeString_When_ConvertScalarToDateTime_Then_ParsesDateTime()
    {
        // Arrange
        object raw = "2026-11-20T09:15:00";

        // Act
        DateTime result = SqlOrmRuntime.ConvertScalar<DateTime>(raw);

        // Assert
        Assert.AreEqual(new DateTime(2026, 11, 20, 9, 15, 0), result);
    }

    /// <summary>驗證 ConvertScalar 將 DateTime 轉為 DateTimeOffset 時應建構 DateTimeOffset。</summary>
    [TestMethod]
    public void Given_DateTime_When_ConvertScalarToDateTimeOffset_Then_ReturnsDateTimeOffset()
    {
        // Arrange
        var dt = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

        // Act
        DateTimeOffset result = SqlOrmRuntime.ConvertScalar<DateTimeOffset>(dt);

        // Assert
        Assert.AreEqual(new DateTimeOffset(dt), result);
    }

    /// <summary>驗證 ConvertScalar 將字串轉為 DateTimeOffset 時應正確解析。</summary>
    [TestMethod]
    public void Given_IsoString_When_ConvertScalarToDateTimeOffset_Then_ParsesDateTimeOffset()
    {
        // Arrange
        object raw = "2026-11-20T09:00:00+08:00";

        // Act
        DateTimeOffset result = SqlOrmRuntime.ConvertScalar<DateTimeOffset>(raw);

        // Assert
        Assert.AreEqual(TimeSpan.FromHours(8), result.Offset);
    }

    /// <summary>驗證 ConvertScalar 將 DateTime 轉為 DateOnly 時應擷取日期部分。</summary>
    [TestMethod]
    public void Given_DateTime_When_ConvertScalarToDateOnly_Then_ReturnsDateOnly()
    {
        // Arrange
        object raw = new DateTime(2026, 11, 20, 18, 30, 0);

        // Act
        DateOnly result = SqlOrmRuntime.ConvertScalar<DateOnly>(raw);

        // Assert
        Assert.AreEqual(new DateOnly(2026, 11, 20), result);
    }

    /// <summary>驗證 ConvertScalar 將 DateTimeOffset 轉為 DateOnly 時應擷取日期部分。</summary>
    [TestMethod]
    public void Given_DateTimeOffset_When_ConvertScalarToDateOnly_Then_ReturnsDateOnly()
    {
        // Arrange
        object raw = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

        // Act
        DateOnly result = SqlOrmRuntime.ConvertScalar<DateOnly>(raw);

        // Assert
        Assert.AreEqual(new DateOnly(2026, 11, 20), result);
    }

    /// <summary>驗證 ConvertScalar 將字串轉為 DateOnly 時應正確解析。</summary>
    [TestMethod]
    public void Given_DateString_When_ConvertScalarToDateOnly_Then_ParsesDateOnly()
    {
        // Arrange
        object raw = "2026-11-20";

        // Act
        DateOnly result = SqlOrmRuntime.ConvertScalar<DateOnly>(raw);

        // Assert
        Assert.AreEqual(new DateOnly(2026, 11, 20), result);
    }

    /// <summary>驗證 ConvertScalar 將 TimeSpan 轉為 TimeOnly 時應正確轉換。</summary>
    [TestMethod]
    public void Given_TimeSpan_When_ConvertScalarToTimeOnly_Then_ReturnsTimeOnly()
    {
        // Arrange
        object raw = new TimeSpan(14, 5, 9);

        // Act
        TimeOnly result = SqlOrmRuntime.ConvertScalar<TimeOnly>(raw);

        // Assert
        Assert.AreEqual(new TimeOnly(14, 5, 9), result);
    }

    /// <summary>驗證 ConvertScalar 將 DateTime 轉為 TimeOnly 時應擷取時間部分。</summary>
    [TestMethod]
    public void Given_DateTime_When_ConvertScalarToTimeOnly_Then_ReturnsTimeOnly()
    {
        // Arrange
        object raw = new DateTime(2026, 11, 20, 14, 5, 9);

        // Act
        TimeOnly result = SqlOrmRuntime.ConvertScalar<TimeOnly>(raw);

        // Assert
        Assert.AreEqual(new TimeOnly(14, 5, 9), result);
    }

    /// <summary>驗證 ConvertScalar 將字串轉為 TimeOnly 時應正確解析。</summary>
    [TestMethod]
    public void Given_TimeString_When_ConvertScalarToTimeOnly_Then_ParsesTimeOnly()
    {
        // Arrange
        object raw = "09:30:15";

        // Act
        TimeOnly result = SqlOrmRuntime.ConvertScalar<TimeOnly>(raw);

        // Assert
        Assert.AreEqual(new TimeOnly(9, 30, 15), result);
    }

    /// <summary>驗證 ConvertScalar 將 TimeOnly 轉為 TimeSpan 時應正確轉換。</summary>
    [TestMethod]
    public void Given_TimeOnly_When_ConvertScalarToTimeSpan_Then_ReturnsTimeSpan()
    {
        // Arrange
        object raw = new TimeOnly(3, 45, 0);

        // Act
        TimeSpan result = SqlOrmRuntime.ConvertScalar<TimeSpan>(raw);

        // Assert
        Assert.AreEqual(new TimeSpan(3, 45, 0), result);
    }

    /// <summary>驗證 ConvertScalar 將字串轉為 TimeSpan 時應正確解析。</summary>
    [TestMethod]
    public void Given_TimeSpanString_When_ConvertScalarToTimeSpan_Then_ParsesTimeSpan()
    {
        // Arrange
        object raw = "01:02:03";

        // Act
        TimeSpan result = SqlOrmRuntime.ConvertScalar<TimeSpan>(raw);

        // Assert
        Assert.AreEqual(new TimeSpan(1, 2, 3), result);
    }

    /// <summary>驗證 ConvertScalar 將 SqlBinary 轉為 byte[] 時應取得原始位元組陣列。</summary>
    [TestMethod]
    public void Given_SqlBinary_When_ConvertScalarToByteArray_Then_ReturnsBytes()
    {
        // Arrange
        byte[] expected = { 4, 5, 6 };
        object raw = new SqlBinary(expected);

        // Act
        byte[] result = SqlOrmRuntime.ConvertScalar<byte[]>(raw);

        // Assert
        CollectionAssert.AreEqual(expected, result);
    }

    /// <summary>驗證 ConvertScalar 將 JSON 字串轉為 SqlJson 時應建構有效 SqlJson。</summary>
    [TestMethod]
    public void Given_JsonString_When_ConvertScalarToSqlJson_Then_ReturnsSqlJson()
    {
        // Arrange
        object raw = "{\"k\":\"v\"}";

        // Act
        SqlJson result = SqlOrmRuntime.ConvertScalar<SqlJson>(raw);

        // Assert
        Assert.AreEqual("{\"k\":\"v\"}", result.Value);
    }

    /// <summary>驗證 ConvertScalar 將 XML 字串轉為 SqlXml 時應建構有效 SqlXml。</summary>
    [TestMethod]
    public void Given_XmlString_When_ConvertScalarToSqlXml_Then_ReturnsSqlXml()
    {
        // Arrange
        object raw = "<root><n>1</n></root>";

        // Act
        SqlXml result = SqlOrmRuntime.ConvertScalar<SqlXml>(raw);

        // Assert
        StringAssert.Contains(result.Value, "<n>1</n>");
    }

    /// <summary>驗證 ConvertScalar 將 ReadOnlyMemory&lt;float&gt; 轉為 SqlVector&lt;float&gt; 時應正確建構。</summary>
    [TestMethod]
    public void Given_ReadOnlyMemoryFloat_When_ConvertScalarToSqlVectorFloat_Then_ReturnsVector()
    {
        // Arrange
        object raw = new ReadOnlyMemory<float>(new float[] { 1f, 2f });

        // Act
        SqlVector<float> result = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(raw);

        // Assert
        Assert.AreEqual(2, result.Length);
    }

    /// <summary>驗證 ConvertScalar 將 float[] 轉為 SqlVector&lt;float&gt; 時應正確建構。</summary>
    [TestMethod]
    public void Given_FloatArray_When_ConvertScalarToSqlVectorFloat_Then_ReturnsVector()
    {
        // Arrange
        object raw = new float[] { 3f, 4f, 5f };

        // Act
        SqlVector<float> result = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(raw);

        // Assert
        Assert.AreEqual(3, result.Length);
    }

    /// <summary>驗證 ConvertScalar 將向量 JSON 字串轉為 SqlVector&lt;float&gt; 時應正確解析。</summary>
    [TestMethod]
    public void Given_VectorJsonString_When_ConvertScalarToSqlVectorFloat_Then_ParsesVector()
    {
        // Arrange
        object raw = "[1.5, -2.5]";

        // Act
        SqlVector<float> result = SqlOrmRuntime.ConvertScalar<SqlVector<float>>(raw);

        // Assert
        Assert.AreEqual(2, result.Length);
        Assert.AreEqual(1.5f, result.Memory.Span[0]);
    }

    /// <summary>驗證 ConvertScalar 將 ReadOnlyMemory&lt;Half&gt; 轉為 SqlVector&lt;Half&gt; 時應正確建構。</summary>
    [TestMethod]
    public void Given_ReadOnlyMemoryHalf_When_ConvertScalarToSqlVectorHalf_Then_ReturnsVector()
    {
        // Arrange
        object raw = new ReadOnlyMemory<Half>(new Half[] { (Half)0.5f, (Half)1.5f });

        // Act
        SqlVector<Half> result = SqlOrmRuntime.ConvertScalar<SqlVector<Half>>(raw);

        // Assert
        Assert.AreEqual(2, result.Length);
    }

    /// <summary>驗證 ConvertScalar 將 Half[] 轉為 SqlVector&lt;Half&gt; 時應正確建構。</summary>
    [TestMethod]
    public void Given_HalfArray_When_ConvertScalarToSqlVectorHalf_Then_ReturnsVector()
    {
        // Arrange
        object raw = new Half[] { (Half)1.0f, (Half)2.0f };

        // Act
        SqlVector<Half> result = SqlOrmRuntime.ConvertScalar<SqlVector<Half>>(raw);

        // Assert
        Assert.AreEqual(2, result.Length);
    }
}
