using System;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="SqlOrmRuntime"/> 之 <see cref="SqlDataReader"/> 純量與列舉讀取輔助方法。
/// </summary>
[TestClass]
public sealed class SqlOrmRuntimeReaderTests
{
    /// <summary>定義供 <see cref="StubSqlDataReader"/> 委派與 NSubstitute 模擬的讀取器核心操作介面。</summary>
    public interface IStubReaderOps
    {
        /// <summary>判斷欄位是否為 DBNull。</summary>
        bool IsDBNull(int ordinal);
        /// <summary>取得欄位 CLR 型別。</summary>
        Type GetFieldType(int ordinal);
        /// <summary>取得欄位原始物件值。</summary>
        object GetValue(int ordinal);
        /// <summary>取得 Int32 值。</summary>
        int GetInt32(int ordinal);
        /// <summary>取得 Int64 值。</summary>
        long GetInt64(int ordinal);
        /// <summary>取得 Int16 值。</summary>
        short GetInt16(int ordinal);
        /// <summary>取得 Byte 值。</summary>
        byte GetByte(int ordinal);
        /// <summary>取得 Decimal 值。</summary>
        decimal GetDecimal(int ordinal);
        /// <summary>取得 String 值。</summary>
        string GetString(int ordinal);
        /// <summary>取得 DateTime 值。</summary>
        DateTime GetDateTime(int ordinal);
        /// <summary>取得 TimeSpan 值。</summary>
        TimeSpan GetTimeSpan(int ordinal);
        /// <summary>取得 SqlBinary 值。</summary>
        SqlBinary GetSqlBinary(int ordinal);
        /// <summary>取得 SqlJson 值。</summary>
        SqlJson GetSqlJson(int ordinal);
        /// <summary>取得 SqlXml 值。</summary>
        SqlXml GetSqlXml(int ordinal);
        /// <summary>取得單精度向量值。</summary>
        SqlVector<float> GetSqlVectorFloat(int ordinal);
        /// <summary>取得半精度向量值。</summary>
        SqlVector<Half> GetSqlVectorHalf(int ordinal);
    }

    private sealed class StubSqlDataReader : SqlDataReader
    {
        private readonly IStubReaderOps _ops;

        public StubSqlDataReader(IStubReaderOps ops)
            : base(new SqlCommand(), CommandBehavior.Default)
        {
            _ops = ops;
        }

        public override void Close() { }
        public override bool IsDBNull(int i) => _ops.IsDBNull(i);
        public override Type GetFieldType(int i) => _ops.GetFieldType(i);
        public override object GetValue(int i) => _ops.GetValue(i);
        public override int GetInt32(int i) => _ops.GetInt32(i);
        public override long GetInt64(int i) => _ops.GetInt64(i);
        public override short GetInt16(int i) => _ops.GetInt16(i);
        public override byte GetByte(int i) => _ops.GetByte(i);
        public override decimal GetDecimal(int i) => _ops.GetDecimal(i);
        public override string GetString(int i) => _ops.GetString(i);
        public override DateTime GetDateTime(int i) => _ops.GetDateTime(i);
        public override TimeSpan GetTimeSpan(int i) => _ops.GetTimeSpan(i);
        public override SqlBinary GetSqlBinary(int i) => _ops.GetSqlBinary(i);
        public override SqlJson GetSqlJson(int i) => _ops.GetSqlJson(i);
        public override SqlXml GetSqlXml(int i) => _ops.GetSqlXml(i);

        public override SqlVector<T> GetSqlVector<T>(int i)
        {
            if (typeof(T) == typeof(float)) return (SqlVector<T>)(object)_ops.GetSqlVectorFloat(i);
            if (typeof(T) == typeof(Half)) return (SqlVector<T>)(object)_ops.GetSqlVectorHalf(i);
            throw new NotSupportedException();
        }
    }

    private IStubReaderOps _ops = null!;
    private StubSqlDataReader _reader = null!;

    /// <summary>於每個測試執行前初始化 NSubstitute 讀取器替身。</summary>
    [TestInitialize]
    public void Setup()
    {
        _ops = Substitute.For<IStubReaderOps>();
        _reader = new StubSqlDataReader(_ops);
    }

    /// <summary>於每個測試執行後釋放替身讀取器資源。</summary>
    [TestCleanup]
    public void Cleanup()
    {
        _reader.Dispose();
    }

    /// <summary>驗證 ReadDateOnly 應自 GetDateTime 轉換為對應之 DateOnly。</summary>
    [TestMethod]
    public void Given_DateTimeColumn_When_ReadDateOnlyCalled_Then_ReturnsDateOnly()
    {
        // Arrange
        _ops.GetDateTime(0).Returns(new DateTime(2026, 11, 20, 14, 0, 0));

        // Act
        DateOnly result = SqlOrmRuntime.ReadDateOnly(_reader, 0);

        // Assert
        Assert.AreEqual(new DateOnly(2026, 11, 20), result);
    }

    /// <summary>驗證 ReadTimeOnly 應自 GetTimeSpan 轉換為對應之 TimeOnly。</summary>
    [TestMethod]
    public void Given_TimeSpanColumn_When_ReadTimeOnlyCalled_Then_ReturnsTimeOnly()
    {
        // Arrange
        _ops.GetTimeSpan(0).Returns(new TimeSpan(9, 45, 12));

        // Act
        TimeOnly result = SqlOrmRuntime.ReadTimeOnly(_reader, 0);

        // Assert
        Assert.AreEqual(new TimeOnly(9, 45, 12), result);
    }

    /// <summary>驗證 ReadChar 讀取非空字串時應回傳首字元。</summary>
    [TestMethod]
    public void Given_NonEmptyStringColumn_When_ReadCharCalled_Then_ReturnsFirstChar()
    {
        // Arrange
        _ops.GetString(0).Returns("Alpha");

        // Act
        char result = SqlOrmRuntime.ReadChar(_reader, 0);

        // Assert
        Assert.AreEqual('A', result);
    }

    /// <summary>驗證 ReadChar 讀取空字串時應回傳空字元 '\0'。</summary>
    [TestMethod]
    public void Given_EmptyStringColumn_When_ReadCharCalled_Then_ReturnsNullChar()
    {
        // Arrange
        _ops.GetString(0).Returns(string.Empty);

        // Act
        char result = SqlOrmRuntime.ReadChar(_reader, 0);

        // Assert
        Assert.AreEqual('\0', result);
    }

    /// <summary>驗證 ReadByteArray 應傳回 GetSqlBinary 之位元組陣列。</summary>
    [TestMethod]
    public void Given_BinaryColumn_When_ReadByteArrayCalled_Then_ReturnsBytes()
    {
        // Arrange
        byte[] expected = { 10, 20, 30 };
        _ops.GetSqlBinary(0).Returns(new SqlBinary(expected));

        // Act
        byte[] result = SqlOrmRuntime.ReadByteArray(_reader, 0);

        // Assert
        CollectionAssert.AreEqual(expected, result);
    }

    /// <summary>驗證 IsStringColumn 依 GetFieldType 是否為 string 正確回傳布林值。</summary>
    [TestMethod]
    public void Given_StringFieldType_When_IsStringColumnCalled_Then_ReturnsTrue()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(string));

        // Act
        bool isString = SqlOrmRuntime.IsStringColumn(_reader, 0);

        // Assert
        Assert.IsTrue(isString);
    }

    /// <summary>驗證 ReadEnumInt64 遇到 Int32 欄位時應呼叫 GetInt32 並回傳 Int64。</summary>
    [TestMethod]
    public void Given_Int32FieldType_When_ReadEnumInt64Called_Then_ReadsViaGetInt32()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(int));
        _ops.GetInt32(0).Returns(3);

        // Act
        long result = SqlOrmRuntime.ReadEnumInt64(_reader, 0);

        // Assert
        Assert.AreEqual(3L, result);
        _ops.Received(1).GetInt32(0);
    }

    /// <summary>驗證 ReadEnumInt64 遇到 Int64 欄位時應呼叫 GetInt64。</summary>
    [TestMethod]
    public void Given_Int64FieldType_When_ReadEnumInt64Called_Then_ReadsViaGetInt64()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(long));
        _ops.GetInt64(0).Returns(900L);

        // Act
        long result = SqlOrmRuntime.ReadEnumInt64(_reader, 0);

        // Assert
        Assert.AreEqual(900L, result);
        _ops.Received(1).GetInt64(0);
    }

    /// <summary>驗證 ReadEnumInt64 遇到 Int16 欄位時應呼叫 GetInt16。</summary>
    [TestMethod]
    public void Given_Int16FieldType_When_ReadEnumInt64Called_Then_ReadsViaGetInt16()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(short));
        _ops.GetInt16(0).Returns((short)12);

        // Act
        long result = SqlOrmRuntime.ReadEnumInt64(_reader, 0);

        // Assert
        Assert.AreEqual(12L, result);
        _ops.Received(1).GetInt16(0);
    }

    /// <summary>驗證 ReadEnumInt64 遇到 Byte 欄位時應呼叫 GetByte。</summary>
    [TestMethod]
    public void Given_ByteFieldType_When_ReadEnumInt64Called_Then_ReadsViaGetByte()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(byte));
        _ops.GetByte(0).Returns((byte)5);

        // Act
        long result = SqlOrmRuntime.ReadEnumInt64(_reader, 0);

        // Assert
        Assert.AreEqual(5L, result);
        _ops.Received(1).GetByte(0);
    }

    /// <summary>驗證 ReadEnumInt64 遇到 Decimal 欄位時應呼叫 GetDecimal 並轉為 Int64。</summary>
    [TestMethod]
    public void Given_DecimalFieldType_When_ReadEnumInt64Called_Then_ReadsViaGetDecimal()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(decimal));
        _ops.GetDecimal(0).Returns(42m);

        // Act
        long result = SqlOrmRuntime.ReadEnumInt64(_reader, 0);

        // Assert
        Assert.AreEqual(42L, result);
        _ops.Received(1).GetDecimal(0);
    }

    /// <summary>驗證 ReadEnumInt64 遇到其他欄位型別時應退回 GetValue 並轉型為 Int64。</summary>
    [TestMethod]
    public void Given_FallbackFieldType_When_ReadEnumInt64Called_Then_ReadsViaGetValue()
    {
        // Arrange
        _ops.GetFieldType(0).Returns(typeof(double));
        _ops.GetValue(0).Returns(7.0);

        // Act
        long result = SqlOrmRuntime.ReadEnumInt64(_reader, 0);

        // Assert
        Assert.AreEqual(7L, result);
        _ops.Received(1).GetValue(0);
    }

    /// <summary>驗證 ReadScalarFromReader 遇到 DBNull 時應回傳型別預設值。</summary>
    [TestMethod]
    public void Given_DbNullOrdinal_When_ReadScalarFromReaderCalled_Then_ReturnsDefault()
    {
        // Arrange
        _ops.IsDBNull(0).Returns(true);

        // Act
        int? result = SqlOrmRuntime.ReadScalarFromReader<int?>(_reader, 0);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 SqlJson 時應直接呼叫 GetSqlJson。</summary>
    [TestMethod]
    public void Given_SqlJsonTarget_When_ReadScalarFromReaderCalled_Then_UsesGetSqlJson()
    {
        // Arrange
        var expected = new SqlJson("{\"k\":1}");
        _ops.IsDBNull(0).Returns(false);
        _ops.GetSqlJson(0).Returns(expected);

        // Act
        SqlJson result = SqlOrmRuntime.ReadScalarFromReader<SqlJson>(_reader, 0);

        // Assert
        Assert.AreSame(expected, result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 SqlXml 時應直接呼叫 GetSqlXml。</summary>
    [TestMethod]
    public void Given_SqlXmlTarget_When_ReadScalarFromReaderCalled_Then_UsesGetSqlXml()
    {
        // Arrange
        using var xr = XmlReader.Create(new StringReader("<x/>"));
        var expected = new SqlXml(xr);
        _ops.IsDBNull(0).Returns(false);
        _ops.GetSqlXml(0).Returns(expected);

        // Act
        SqlXml result = SqlOrmRuntime.ReadScalarFromReader<SqlXml>(_reader, 0);

        // Assert
        Assert.AreSame(expected, result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 SqlVector&lt;float&gt; 時應直接呼叫 GetSqlVector。</summary>
    [TestMethod]
    public void Given_SqlVectorFloatTarget_When_ReadScalarFromReaderCalled_Then_UsesGetSqlVector()
    {
        // Arrange
        var expected = new SqlVector<float>(new float[] { 1f, 2f });
        _ops.IsDBNull(0).Returns(false);
        _ops.GetSqlVectorFloat(0).Returns(expected);

        // Act
        SqlVector<float> result = SqlOrmRuntime.ReadScalarFromReader<SqlVector<float>>(_reader, 0);

        // Assert
        Assert.AreEqual(2, result.Length);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 SqlVector&lt;Half&gt; 時應直接呼叫 GetSqlVector。</summary>
    [TestMethod]
    public void Given_SqlVectorHalfTarget_When_ReadScalarFromReaderCalled_Then_UsesGetSqlVector()
    {
        // Arrange
        var expected = new SqlVector<Half>(new Half[] { (Half)1.0f, (Half)2.0f });
        _ops.IsDBNull(0).Returns(false);
        _ops.GetSqlVectorHalf(0).Returns(expected);

        // Act
        SqlVector<Half> result = SqlOrmRuntime.ReadScalarFromReader<SqlVector<Half>>(_reader, 0);

        // Assert
        Assert.AreEqual(2, result.Length);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 DateOnly 時應透過 ReadDateOnly 讀取。</summary>
    [TestMethod]
    public void Given_DateOnlyTarget_When_ReadScalarFromReaderCalled_Then_UsesReadDateOnly()
    {
        // Arrange
        _ops.IsDBNull(0).Returns(false);
        _ops.GetDateTime(0).Returns(new DateTime(2026, 5, 1));

        // Act
        DateOnly result = SqlOrmRuntime.ReadScalarFromReader<DateOnly>(_reader, 0);

        // Assert
        Assert.AreEqual(new DateOnly(2026, 5, 1), result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 TimeOnly 時應透過 ReadTimeOnly 讀取。</summary>
    [TestMethod]
    public void Given_TimeOnlyTarget_When_ReadScalarFromReaderCalled_Then_UsesReadTimeOnly()
    {
        // Arrange
        _ops.IsDBNull(0).Returns(false);
        _ops.GetTimeSpan(0).Returns(new TimeSpan(10, 20, 30));

        // Act
        TimeOnly result = SqlOrmRuntime.ReadScalarFromReader<TimeOnly>(_reader, 0);

        // Assert
        Assert.AreEqual(new TimeOnly(10, 20, 30), result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 char 時應透過 ReadChar 讀取。</summary>
    [TestMethod]
    public void Given_CharTarget_When_ReadScalarFromReaderCalled_Then_UsesReadChar()
    {
        // Arrange
        _ops.IsDBNull(0).Returns(false);
        _ops.GetString(0).Returns("R");

        // Act
        char result = SqlOrmRuntime.ReadScalarFromReader<char>(_reader, 0);

        // Assert
        Assert.AreEqual('R', result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取 byte[] 時應透過 ReadByteArray 讀取。</summary>
    [TestMethod]
    public void Given_ByteArrayTarget_When_ReadScalarFromReaderCalled_Then_UsesReadByteArray()
    {
        // Arrange
        byte[] bytes = { 7, 8 };
        _ops.IsDBNull(0).Returns(false);
        _ops.GetSqlBinary(0).Returns(new SqlBinary(bytes));

        // Act
        byte[] result = SqlOrmRuntime.ReadScalarFromReader<byte[]>(_reader, 0);

        // Assert
        CollectionAssert.AreEqual(bytes, result);
    }

    /// <summary>驗證 ReadScalarFromReader 讀取一般純量型別時應委派 ConvertScalar 進行轉換。</summary>
    [TestMethod]
    public void Given_Int32Target_When_ReadScalarFromReaderCalled_Then_ConvertsGetValue()
    {
        // Arrange
        _ops.IsDBNull(0).Returns(false);
        _ops.GetValue(0).Returns("321");

        // Act
        int result = SqlOrmRuntime.ReadScalarFromReader<int>(_reader, 0);

        // Assert
        Assert.AreEqual(321, result);
    }
}
