// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供測試 SourceGen Format.UserDefined 值型別零裝箱序列化之 UDT 結構。</summary>
[SqlUserDefinedType(Format.UserDefined, MaxByteSize = 64)]
public struct TestGeoStructUdt : IBinarySerialize, INullable
{
    public double Lat { get; set; }
    public double Lon { get; set; }
    public int Alt { get; set; }

    public bool IsNull => false;
    public static TestGeoStructUdt Null => default;

    public void Read(BinaryReader r)
    {
        Lat = r.ReadDouble();
        Lon = r.ReadDouble();
        Alt = r.ReadInt32();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(Lat);
        w.Write(Lon);
        w.Write(Alt);
    }
}

/// <summary>未註冊之型別，供驗證 GetRequiredTyped 擲出 InvalidUdtException。</summary>
public struct UnregisteredDummyUdt
{
    public int Value { get; set; }
}

/// <summary>供測試 QueryEachAsync 攜帶狀態與 QueryAggregateAsync 之 readonly struct DTO。</summary>
[SqlMap]
public readonly record struct TestOrderMetricStruct(int Id, decimal Amount);

/// <summary>供測試 SqlBulkCopy decimal/DateTime 快速路徑之 [SqlRowSource] 模型。</summary>
[SqlRowSource]
public sealed class TestBulkDecimalDateTimeRow
{
    public decimal ExactAmt { get; set; }
    public decimal ScaledAmt { get; set; }
    public decimal NegZero { get; set; }
    public DateTime LegacyDt { get; set; }
}

/// <summary>
/// 驗證 OPT-11A (BulkCopy decimal/DateTime 快速路徑)、OPT-11B (零裝箱泛型 SourceGen UDT)、
/// OPT-11C (TCP 直連 Socket 傳輸) 與 OPT-11D (SQL 2025 UTF-8 JSON 零拷貝 API 及 ORM 結構串流)。
/// </summary>
[TestClass]
public sealed class BulkCopyUdtTcpJsonTests
{
    #region OPT-11A BulkCopy decimal / DateTime 快速路徑

    /// <summary>
    /// 測試同精度、升位精度、負零 (-0.00m) 與傳統 DateTime 透過 ISqlTypedRowSource 批次寫入時，結果須完全精確。
    /// </summary>
    [TestMethod]
    public async Task Given_TypedDecimalAndDateTimeRows_When_BulkCopyingExactAndUpScaledAndNegZero_Then_PersistsExactValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("""
            CREATE TABLE #BulkOpt11 (
                ExactAmt DECIMAL(18, 2) NOT NULL,
                ScaledAmt DECIMAL(18, 4) NOT NULL,
                NegZero DECIMAL(10, 2) NOT NULL,
                LegacyDt DATETIME NOT NULL
            );
            """, conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        var dt = new DateTime(2025, 6, 15, 13, 45, 30, 0, DateTimeKind.Unspecified);
        var rows = new List<TestBulkDecimalDateTimeRow>
        {
            new() { ExactAmt = 12345.67m, ScaledAmt = 42.5m, NegZero = -0.00m, LegacyDt = dt },
            new() { ExactAmt = -987.65m, ScaledAmt = -0.1m, NegZero = 0.00m, LegacyDt = dt.AddDays(1) },
        };

        // Act
        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkOpt11" })
        {
            await bulk.WriteToServerAsync(rows);
        }

        // Assert
        await using var query = new SqlCommand("SELECT ExactAmt, ScaledAmt, NegZero, LegacyDt FROM #BulkOpt11 ORDER BY ExactAmt DESC;", conn);
        await using SqlDataReader reader = await query.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        Assert.AreEqual(12345.67m, reader.GetDecimal(0));
        Assert.AreEqual(42.5000m, reader.GetDecimal(1));
        Assert.AreEqual(0.00m, reader.GetDecimal(2));
        Assert.AreEqual(dt, reader.GetDateTime(3));
        Assert.IsTrue(await reader.ReadAsync());
        Assert.AreEqual(-987.65m, reader.GetDecimal(0));
        Assert.AreEqual(-0.1000m, reader.GetDecimal(1));
    }

    /// <summary>
    /// 測試來源小數位數多於目的欄位時，快速路徑須正確回退至 AdjustDecimalScale 並四捨五入寫入。
    /// </summary>
    [TestMethod]
    public async Task Given_TypedDecimalScaleDown_When_BulkCopyingMoreFractionDigits_Then_FallsBackAndRoundsCorrectly()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("""
            CREATE TABLE #BulkScaleDown (
                ExactAmt DECIMAL(10, 2) NOT NULL,
                ScaledAmt DECIMAL(10, 2) NOT NULL,
                NegZero DECIMAL(10, 2) NOT NULL,
                LegacyDt DATETIME NOT NULL
            );
            """, conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        var rows = new List<TestBulkDecimalDateTimeRow>
        {
            new() { ExactAmt = 12.346m, ScaledAmt = 99.991m, NegZero = 0.004m, LegacyDt = new DateTime(2025, 1, 2, 3, 4, 5) },
        };

        // Act
        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkScaleDown" })
        {
            await bulk.WriteToServerAsync(rows);
        }

        // Assert
        await using var query = new SqlCommand("SELECT ExactAmt, ScaledAmt, NegZero FROM #BulkScaleDown;", conn);
        await using SqlDataReader reader = await query.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        Assert.AreEqual(12.35m, reader.GetDecimal(0));
        Assert.AreEqual(99.99m, reader.GetDecimal(1));
        Assert.AreEqual(0.00m, reader.GetDecimal(2));
    }

    /// <summary>
    /// 測試 decimal 數值超過目的欄位 precision 時，須包裝為附欄位與列號上下文之 InvalidOperationException（內層保留 ArgumentException），與標準 SqlBulkCopy 行為一致。
    /// </summary>
    [TestMethod]
    public async Task Given_TypedDecimalOverflow_When_BulkCopyingIntoNarrowPrecision_Then_ThrowsWrappedInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("""
            CREATE TABLE #BulkOverflow (
                ExactAmt DECIMAL(5, 2) NOT NULL,
                ScaledAmt DECIMAL(5, 2) NOT NULL,
                NegZero DECIMAL(5, 2) NOT NULL,
                LegacyDt DATETIME NOT NULL
            );
            """, conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        var rows = new List<TestBulkDecimalDateTimeRow>
        {
            new() { ExactAmt = 1234.56m, ScaledAmt = 1m, NegZero = 0m, LegacyDt = new DateTime(2025, 1, 1) },
        };
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#BulkOverflow" };

        // Act
        Func<Task> act = async () => await bulk.WriteToServerAsync(rows);

        // Assert
        InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.IsInstanceOfType<ArgumentException>(ex.InnerException);
        StringAssert.Contains(ex.Message, "ExactAmt");
    }

    #endregion

    #region OPT-11B 零裝箱泛型 SourceGen UDT

    /// <summary>
    /// 測試 Format.UserDefined 值型別 UDT 透過 SqlUdtRegistry 泛型註冊來回串流序列化應保留完整欄位值。
    /// </summary>
    [TestMethod]
    public void Given_UserDefinedStructUdt_When_RoundtrippingViaTypedRegistryStream_Then_PreservesValues()
    {
        // Arrange
        SqlUdtRegistration<TestGeoStructUdt> reg = SqlUdtRegistry.GetRequiredTyped<TestGeoStructUdt>();
        var input = new TestGeoStructUdt { Lat = 25.033, Lon = 121.565, Alt = 12 };
        using var ms = new MemoryStream(64);

        // Act
        reg.Serialize(ms, in input);
        ms.Position = 0;
        TestGeoStructUdt output = reg.Deserialize(ms);

        // Assert
        Assert.AreEqual(input.Lat, output.Lat);
        Assert.AreEqual(input.Lon, output.Lon);
        Assert.AreEqual(input.Alt, output.Alt);
    }

    /// <summary>
    /// 測試 Format.Native 值型別 UDT 透過 TrySerialize 與 ReadOnlySpan Deserialize 來回轉換應保留完整欄位值。
    /// </summary>
    [TestMethod]
    public void Given_NativeStructUdt_When_RoundtrippingViaTypedRegistrySpan_Then_PreservesValues()
    {
        // Arrange
        var input = new TestNativeVectorUdt { X = 10, Y = -20, Z = 30 };
        Span<byte> buf = stackalloc byte[16];

        // Act
        bool ok = SqlUdtRegistry.TrySerialize(in input, buf, out int written);
        TestNativeVectorUdt output = SqlUdtRegistry.Deserialize<TestNativeVectorUdt>(buf.Slice(0, written));

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(12, written);
        Assert.AreEqual(10, output.X);
        Assert.AreEqual(-20, output.Y);
        Assert.AreEqual(30, output.Z);
    }

    /// <summary>
    /// 測試 Format.UserDefined 值型別 UDT 預熱後透過 TrySerialize 與 Span 反序列化應為 0 位元組配置。
    /// </summary>
    [TestMethod]
    public void Given_UserDefinedStructUdt_When_RoundtrippingViaSpanAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        SqlUdtRegistration<TestGeoStructUdt> reg = SqlUdtRegistry.GetRequiredTyped<TestGeoStructUdt>();
        var input = new TestGeoStructUdt { Lat = 24.1477, Lon = 120.6736, Alt = 88 };
        Span<byte> buf = stackalloc byte[64];
        reg.TrySerialize(in input, buf, out int warmupLen);
        _ = reg.Deserialize(buf.Slice(0, warmupLen));
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int altSum = 0;
        for (int i = 0; i < 1000; i++)
        {
            reg.TrySerialize(in input, buf, out int written);
            TestGeoStructUdt roundtrip = reg.Deserialize(buf.Slice(0, written));
            altSum += roundtrip.Alt;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(88_000, altSum);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 Format.Native 值型別 UDT 預熱後透過 TrySerialize 與 Span 反序列化應為 0 位元組配置。
    /// </summary>
    [TestMethod]
    public void Given_NativeStructUdt_When_RoundtrippingViaSpanAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        SqlUdtRegistration<TestNativeVectorUdt> reg = SqlUdtRegistry.GetRequiredTyped<TestNativeVectorUdt>();
        var input = new TestNativeVectorUdt { X = 3, Y = 4, Z = 5 };
        Span<byte> buf = stackalloc byte[16];
        reg.TrySerialize(in input, buf, out int warmupLen);
        _ = reg.Deserialize(buf.Slice(0, warmupLen));
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            reg.TrySerialize(in input, buf, out int written);
            TestNativeVectorUdt roundtrip = reg.Deserialize(buf.Slice(0, written));
            sum += roundtrip.X + roundtrip.Y + roundtrip.Z;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(12_000, sum);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試查詢未註冊的 UDT 型別時，GetRequiredTyped 應擲出 InvalidUdtException。
    /// </summary>
    [TestMethod]
    public void Given_UnregisteredUdtType_When_CallingGetRequiredTyped_Then_ThrowsInvalidUdtException()
    {
        // Arrange
        Action? act = null;

        // Act
        act = static () => _ = SqlUdtRegistry.GetRequiredTyped<UnregisteredDummyUdt>();

        // Assert
        Assert.ThrowsException<InvalidUdtException>(act);
    }

    /// <summary>
    /// 測試目的緩衝區過小時，TrySerialize 應回傳 false 且 bytesWritten 為 0。
    /// </summary>
    [TestMethod]
    public void Given_SmallDestinationSpan_When_CallingTrySerialize_Then_ReturnsFalse()
    {
        // Arrange
        var input = new TestNativeVectorUdt { X = 1, Y = 2, Z = 3 };
        Span<byte> tooSmall = stackalloc byte[4];

        // Act
        bool ok = SqlUdtRegistry.TrySerialize(in input, tooSmall, out int written);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, written);
    }

    #endregion

    #region OPT-11C TCP 直連 Socket 傳輸（Loopback Bridge -> SQL Express）

    /// <summary>
    /// 測試透過本機 TCP Loopback 橋接以非 TLS 連線執行查詢與 SqlBulkCopy（走 SocketDirectTransport 直連路徑）。
    /// </summary>
    [TestMethod]
    public async Task Given_TcpLoopbackBridgeWithoutTls_When_ExecutingQueryAndBulkCopy_Then_SucceedsViaDirectSocket()
    {
        // Arrange
        (IAsyncDisposable? bridge, string cs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Optional);
        await using var _ = bridge;

        // Act
        int count;
        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync();
            await using (var ddl = new SqlCommand("CREATE TABLE #TcpBulk (ExactAmt DECIMAL(10, 2), ScaledAmt DECIMAL(10, 2), NegZero DECIMAL(10, 2), LegacyDt DATETIME);", conn))
            {
                await ddl.ExecuteNonQueryAsync();
            }
            var rows = new List<TestBulkDecimalDateTimeRow>
            {
                new() { ExactAmt = 10.50m, ScaledAmt = 20.25m, NegZero = 0m, LegacyDt = new DateTime(2025, 3, 4) },
                new() { ExactAmt = 30.75m, ScaledAmt = 40.00m, NegZero = 0m, LegacyDt = new DateTime(2025, 3, 5) },
            };
            using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#TcpBulk" })
            {
                await bulk.WriteToServerAsync(rows);
            }
            await using var cmd = new SqlCommand("SELECT COUNT(*) FROM #TcpBulk;", conn);
            count = (int)(await cmd.ExecuteScalarAsync())!;
        }

        // Assert
        Assert.AreEqual(2, count);
    }

    /// <summary>
    /// 測試透過本機 TCP Loopback 橋接以 TLS 加密連線執行查詢（自動退回 SslStream）。
    /// </summary>
    [TestMethod]
    public async Task Given_TcpLoopbackBridgeWithTls_When_ExecutingQuery_Then_SucceedsViaSslFallback()
    {
        // Arrange
        (IAsyncDisposable? bridge, string cs) = OrmTestFixture.AcquireTcpExpress(SqlConnectionEncryptOption.Mandatory);
        await using var _ = bridge;

        // Act
        int? result;
        SqlConnectionEncryptionMode? mode;
        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync();
            mode = conn.EncryptionInfo.NegotiatedEncryptionMode;
            await using var cmd = new SqlCommand("SELECT 12345;", conn);
            result = (int?)(await cmd.ExecuteScalarAsync());
        }

        // Assert
        Assert.AreEqual(12345, result);
        Assert.AreEqual(SqlConnectionEncryptionMode.Full, mode);
    }

    #endregion

    #region OPT-11D SQL 2025 UTF-8 JSON 零拷貝 API 與 ORM struct DTO 串流

    /// <summary>
    /// 測試 SQL Server 2025 json 欄位透過 TryGetJsonUtf8Span 可直接交由 Utf8JsonReader 解析。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbJsonColumn_When_CallingTryGetJsonUtf8Span_Then_ParsesWithUtf8JsonReader()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"name\":\"Morion\",\"score\":42}' AS json);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        bool hasValue = reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8);
        string? name = null;
        int score = 0;
        var jsonReader = new Utf8JsonReader(utf8);
        while (jsonReader.Read())
        {
            if (jsonReader.TokenType == JsonTokenType.PropertyName)
            {
                if (jsonReader.ValueTextEquals("name"u8) && jsonReader.Read()) name = jsonReader.GetString();
                else if (jsonReader.ValueTextEquals("score"u8) && jsonReader.Read()) score = jsonReader.GetInt32();
            }
        }

        // Assert
        Assert.IsTrue(hasValue);
        Assert.AreEqual("Morion", name);
        Assert.AreEqual(42, score);
    }

    /// <summary>
    /// 測試 SQL Server 2025 json 欄位透過 GetJsonUtf8Memory 取得非空 UTF-8 記憶區並可解析為 JsonDocument。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbJsonColumn_When_CallingGetJsonUtf8Memory_Then_ReturnsValidUtf8Payload()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(N'{\"ok\":true,\"items\":[1,2,3]}' AS json);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        ReadOnlyMemory<byte> memory = reader.GetJsonUtf8Memory(0);

        // Assert
        using JsonDocument doc = JsonDocument.Parse(memory);
        Assert.IsTrue(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.AreEqual(3, doc.RootElement.GetProperty("items").GetArrayLength());
    }

    /// <summary>
    /// 測試 SQL Server 2025 json 欄位為 NULL 時，TryGetJsonUtf8Span 應回傳 false。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbNullJsonColumn_When_CallingTryGetJsonUtf8Span_Then_ReturnsFalse()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS json);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        bool hasValue = reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8);

        // Assert
        Assert.IsFalse(hasValue);
        Assert.IsTrue(utf8.IsEmpty);
    }

    /// <summary>
    /// 測試 SQL Server 2025 json 欄位為 NULL 時，GetJsonUtf8Memory 應擲出 SqlNullValueException。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbNullJsonColumn_When_CallingGetJsonUtf8Memory_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS json);", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => _ = reader.GetJsonUtf8Memory(0);

        // Assert
        Assert.ThrowsException<SqlNullValueException>(act);
    }

    /// <summary>
    /// 測試非 json 欄位呼叫 TryGetJsonUtf8Span 時，應擲出 InvalidCastException。
    /// </summary>
    [TestMethod]
    public async Task Given_NonJsonColumn_When_CallingTryGetJsonUtf8Span_Then_ThrowsInvalidCastException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT N'{\"a\":1}';", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => _ = reader.TryGetJsonUtf8Span(0, out _);

        // Assert
        Assert.ThrowsException<InvalidCastException>(act);
    }

    /// <summary>
    /// 測試 QueryEachAsync 搭配 TState 與靜態委派串流 readonly struct DTO 時應無閉包配置並送達全部資料列。
    /// </summary>
    [TestMethod]
    public async Task Given_ReadonlyStructDto_When_CallingQueryEachAsyncWithState_Then_DeliversAllRows()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT 1 AS Id, CAST(10.25 AS DECIMAL(10, 2)) AS Amount UNION ALL SELECT 2, CAST(20.75 AS DECIMAL(10, 2));";
        var bucket = new decimal[1];

        // Act
        int count = await conn.QueryEachAsync<TestOrderMetricStruct, decimal[]>(
            sql,
            bucket,
            static (row, state) => state[0] += row.Amount);

        // Assert
        Assert.AreEqual(2, count);
        Assert.AreEqual(31.00m, bucket[0]);
    }

    /// <summary>
    /// 測試 QueryAggregateAsync 搭配 readonly struct DTO 摺疊計算總和應回傳精確結果。
    /// </summary>
    [TestMethod]
    public async Task Given_ReadonlyStructDto_When_CallingQueryAggregateAsync_Then_FoldsExactSum()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT 1 AS Id, CAST(5.50 AS DECIMAL(10, 2)) AS Amount UNION ALL SELECT 2, CAST(14.50 AS DECIMAL(10, 2)) UNION ALL SELECT 3, CAST(30.00 AS DECIMAL(10, 2));";

        // Act
        decimal total = await conn.QueryAggregateAsync<TestOrderMetricStruct, decimal>(
            sql,
            0m,
            static (acc, row) => acc + row.Amount);

        // Assert
        Assert.AreEqual(50.00m, total);
    }

    #endregion
}
