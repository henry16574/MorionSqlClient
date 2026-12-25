// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供零配置 Span/Memory/ValueTask ORM 端對端測試使用之 [SqlMap] 值型別列結構。</summary>
[SqlMap]
public struct ZeroAllocRowStruct
{
    public int Id { get; set; }
    public long Score { get; set; }
}

/// <summary>供測試未註冊型別查表路徑之私人哨兵型別。</summary>
internal sealed class UnregisteredRowSentinel
{
    public int Value { get; set; }
}

/// <summary>
/// 驗證新架構規範之熱路徑零配置斷言、SIMD 位元級等價性（<see cref="SqlVector{T}"/>）、
/// <see cref="SqlUdtRegistry"/> 凍結查表與 Span 零配置查詢、<see cref="SqlUdtReusableCodecs"/> 保留上限、
/// <see cref="SqlRowMapperRegistry"/> O(1) 泛型快取、<see cref="SqlDynamicParameters"/> 容量與池化重用，
/// 以及攔截版 <see cref="MorionSqlExtensions.QueryInto{T}(SqlConnection, string, Span{T}, object?, SqlTransaction?, int?, CommandType?)"/> 與
/// <see cref="MorionSqlExtensions.QueryIntoAsync{T}(SqlConnection, string, Memory{T}, object?, SqlTransaction?, int?, CommandType?, System.Threading.CancellationToken)"/>。
/// </summary>
[TestClass]
public sealed class ArchitectureComplianceAndZeroAllocTests
{
    #region SqlVector SIMD 與零裝箱測試

    /// <summary>驗證 SIMD WidenHalfSpanToSingle 對全部 65,536 種 IEEE 754 Half 位元組合（常規、次正規、±0、±Inf、NaN）與純量轉型位元級等價。</summary>
    [TestMethod]
    public void Given_All65536HalfBitPatterns_When_WidenHalfSpanToSingleCalled_Then_MatchesScalarCastBitExact()
    {
        // Arrange
        const int count = 65536;
        var halves = new Half[count];
        var expected = new float[count];
        var actual = new float[count];
        for (int bits = 0; bits < count; bits++)
        {
            Half h = BitConverter.UInt16BitsToHalf((ushort)bits);
            halves[bits] = h;
            expected[bits] = (float)h;
        }

        // Act
        SqlVector<Half>.WidenHalfSpanToSingle(halves, actual);

        // Assert
        for (int bits = 0; bits < count; bits++)
        {
            uint expBits = BitConverter.SingleToUInt32Bits(expected[bits]);
            uint actBits = BitConverter.SingleToUInt32Bits(actual[bits]);
            Assert.AreEqual(expBits, actBits, $"Bit mismatch at Half pattern 0x{bits:X4}.");
        }
    }

    /// <summary>驗證純常規值長陣列走 Vector256/Vector128 快速路徑且含尾端餘數（非 8 倍數）時，WidenHalfSpanToSingle 結果與純量完全一致。</summary>
    [TestMethod]
    public void Given_NormalHalfVectorWithNonMultipleLength_When_WidenHalfSpanToSingleCalled_Then_MatchesScalarCastBitExact()
    {
        // Arrange
        var halves = new Half[37];
        var expected = new float[37];
        var actual = new float[37];
        for (int i = 0; i < halves.Length; i++)
        {
            Half h = i == 0 ? Half.Zero : (i == 1 ? Half.NegativeZero : (Half)((i - 18) * 1.5f));
            halves[i] = h;
            expected[i] = (float)h;
        }

        // Act
        SqlVector<Half>.WidenHalfSpanToSingle(halves, actual);

        // Assert
        for (int i = 0; i < halves.Length; i++)
        {
            Assert.AreEqual(BitConverter.SingleToUInt32Bits(expected[i]), BitConverter.SingleToUInt32Bits(actual[i]));
        }
    }

    /// <summary>驗證 SqlVector&lt;Half&gt;.GetString 透過 ArrayPool 與 SIMD 展寬後可正確序列化為精確 JSON 陣列（如 65504）。</summary>
    [TestMethod]
    public void Given_HalfVectorWithMaxFiniteValue_When_GetStringCalled_Then_SerializesExactWidenedJson()
    {
        // Arrange
        Half[] values = { (Half)1.5f, (Half)(-2.25f), Half.MaxValue };
        var vector = new SqlVector<Half>(values);

        // Act
        string json = vector.GetString();

        // Assert
        Assert.AreEqual("[1.5,-2.25,65504]", json);
    }

    /// <summary>驗證 SqlVector&lt;float&gt;.GetString 無裝箱序列化正確內容。</summary>
    [TestMethod]
    public void Given_FloatVector_When_GetStringCalled_Then_SerializesExactJson()
    {
        // Arrange
        var vector = new SqlVector<float>(new[] { 1.25f, -3.5f, 0f });

        // Act
        string json = vector.GetString();

        // Assert
        Assert.AreEqual("[1.25,-3.5,0]", json);
    }

    /// <summary>驗證 float16 TDS 負載透過 FromTdsPayload 讀取為 SqlVector&lt;float&gt; 時可經由 SIMD 準確展寬。</summary>
    [TestMethod]
    public void Given_Float16TdsPayload_When_FromTdsPayloadReadAsFloat32_Then_WidensElementsAccurately()
    {
        // Arrange
        Half[] source = new Half[19];
        for (int i = 0; i < source.Length; i++)
        {
            source[i] = (Half)((i - 9) * 0.5f);
        }
        ISqlVector halfVec = new SqlVector<Half>(source);
        byte[] payload = halfVec.VectorPayload;

        // Act
        SqlVector<float> widened = SqlVector<float>.FromTdsPayload(payload, allowWidening: true);

        // Assert
        Assert.AreEqual(source.Length, widened.Length);
        ReadOnlySpan<float> span = widened.Memory.Span;
        for (int i = 0; i < source.Length; i++)
        {
            Assert.AreEqual((float)source[i], span[i]);
        }
    }

    /// <summary>驗證 SqlVector&lt;float&gt;.Parse 可將有效 JSON 陣列解析為浮點向量。</summary>
    [TestMethod]
    public void Given_ValidJsonArray_When_SqlVectorFloatParseCalled_Then_ReturnsExpectedElements()
    {
        // Arrange
        const string json = "[0.5,-1.25,42]";

        // Act
        SqlVector<float> parsed = SqlVector<float>.Parse(json);

        // Assert
        Assert.AreEqual(3, parsed.Length);
        Assert.AreEqual(0.5f, parsed.Memory.Span[0]);
        Assert.AreEqual(-1.25f, parsed.Memory.Span[1]);
        Assert.AreEqual(42f, parsed.Memory.Span[2]);
    }

    /// <summary>驗證 SqlVector&lt;Half&gt;.Parse 不支援從 JSON 窄化解析並拋出 NotSupportedException。</summary>
    [TestMethod]
    public void Given_HalfVectorType_When_SqlVectorParseCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        const string json = "[1.0, 2.0]";

        // Act
        Action act = () => _ = SqlVector<Half>.Parse(json);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    #endregion

    #region SqlUdtRegistry 凍結查表與零配置 Span 查詢測試

    /// <summary>驗證 SqlUdtRegistry.TryGetByName(ReadOnlySpan) 精確命中已註冊 UDT 且熱身後託管配置為 0 位元組。</summary>
    [TestMethod]
    public void Given_RegisteredUdt_When_TryGetByNameSpanCalledAfterWarmup_Then_HitsWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        ReadOnlySpan<char> key = "dbo.TestUserTagUdt".AsSpan();
        Assert.IsTrue(SqlUdtRegistry.TryGetByName(key, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(key, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(TestUserTagUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 SqlUdtRegistry.TryGetByName(ReadOnlySpan) 面對組件限定名稱與前後空白時可零配置剝除組件後綴並命中完整 CLR 型別名稱。</summary>
    [TestMethod]
    public void Given_AssemblyQualifiedUdtNameSpan_When_TryGetByNameCalledAfterWarmup_Then_ResolvesFullClrNameWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        ReadOnlySpan<char> key = $"  {typeof(TestUserTagUdt).FullName}, CustomAsm, Version=1.0.0.0  ".AsSpan();
        Assert.IsTrue(SqlUdtRegistry.TryGetByName(key, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(key, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(TestUserTagUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 SqlUdtRegistry.TryGetByName(ReadOnlySpan) 查詢不存在名稱時回傳 false 且不配置記憶體。</summary>
    [TestMethod]
    public void Given_UnknownUdtNameSpan_When_TryGetByNameCalled_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        ReadOnlySpan<char> unknown = "dbo.DoesNotExistUdt".AsSpan();
        _ = SqlUdtRegistry.TryGetByName(unknown, out _);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(unknown, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(reg);
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region SqlUdtReusableCodecs 保留上限與穩態零配置測試

    /// <summary>驗證 SqlUdtReusableCodecs.RentSpanReader 在 64 KB 上限內於熱身後反覆讀取不產生託管配置。</summary>
    [TestMethod]
    public void Given_SmallSpanUnderRetentionCap_When_RentAndReturnSpanReaderCalledAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        byte[] payload = new byte[128];
        BitConverter.TryWriteBytes(payload, 0x12345678);
        BinaryReader warm = SqlUdtReusableCodecs.RentSpanReader(payload);
        _ = warm.ReadInt32();
        SqlUdtReusableCodecs.ReturnReader(warm);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        BinaryReader reader = SqlUdtReusableCodecs.RentSpanReader(payload);
        int value = reader.ReadInt32();
        SqlUdtReusableCodecs.ReturnReader(reader);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0x12345678, value);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證超過 64 KB 之超大 UDT 讀取會透過 ArrayPool 臨時借用並完整讀取內容且歸還。</summary>
    [TestMethod]
    public void Given_OversizedSpanOver64Kb_When_RentAndReturnSpanReaderCalled_Then_ReadsAllBytesAndReturnsBuffer()
    {
        // Arrange
        const int size = SqlUdtReusableCodecs.MaxRetainedBufferBytes + 4096;
        byte[] payload = new byte[size];
        payload[0] = 0x5A;
        payload[size - 1] = 0xA5;

        // Act
        BinaryReader reader = SqlUdtReusableCodecs.RentSpanReader(payload);
        byte first = reader.ReadByte();
        reader.BaseStream.Seek(size - 1, SeekOrigin.Begin);
        byte last = reader.ReadByte();
        SqlUdtReusableCodecs.ReturnReader(reader);

        // Assert
        Assert.AreEqual(0x5A, first);
        Assert.AreEqual(0xA5, last);
    }

    /// <summary>驗證超過 64 KB 之 ReusableMemoryWriteStream 在歸還後應釋放超大暫存陣列且後續小寫入仍正常運作。</summary>
    [TestMethod]
    public void Given_OversizedWriteStreamSpike_When_ReturnWriteStreamCalled_Then_ReleasesOversizedBufferAndRemainsUsable()
    {
        // Arrange
        byte[] huge = new byte[SqlUdtReusableCodecs.MaxRetainedBufferBytes + 8192];
        huge[0] = 0x77;
        huge[^1] = 0x88;

        // Act
        SqlUdtReusableCodecs.ReusableMemoryWriteStream ws = SqlUdtReusableCodecs.RentWriteStream(huge.Length);
        ws.Write(huge);
        byte[] firstResult = ws.ToArray();
        SqlUdtReusableCodecs.ReturnWriteStream(ws);

        SqlUdtReusableCodecs.ReusableMemoryWriteStream wsNext = SqlUdtReusableCodecs.RentWriteStream(16);
        wsNext.WriteByte(0x11);
        wsNext.WriteByte(0x22);
        byte[] secondResult = wsNext.ToArray();
        SqlUdtReusableCodecs.ReturnWriteStream(wsNext);

        // Assert
        Assert.AreEqual(huge.Length, firstResult.Length);
        Assert.AreEqual(0x77, firstResult[0]);
        Assert.AreEqual(0x88, firstResult[^1]);
        CollectionAssert.AreEqual(new byte[] { 0x11, 0x22 }, secondResult);
    }

    #endregion

    #region SqlRowMapperRegistry O(1) 泛型快取測試

    /// <summary>驗證 SqlRowMapperRegistry.TryGet 命中已註冊映射器時於熱身後託管配置為 0 位元組。</summary>
    [TestMethod]
    public void Given_RegisteredRowMapper_When_TryGetCalledAfterWarmup_Then_ReturnsMapperWithZeroAllocation()
    {
        // Arrange
        Assert.IsTrue(SqlRowMapperRegistry.TryGet<ZeroAllocRowStruct>(out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlRowMapperRegistry.TryGet<ZeroAllocRowStruct>(out ISqlRowMaterializer<ZeroAllocRowStruct>? mapper);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(mapper);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 SqlRowMapperRegistry.TryGet 查詢未註冊型別時回傳 false 且託管配置為 0 位元組。</summary>
    [TestMethod]
    public void Given_UnregisteredType_When_TryGetCalled_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        _ = SqlRowMapperRegistry.TryGet<UnregisteredRowSentinel>(out _);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlRowMapperRegistry.TryGet<UnregisteredRowSentinel>(out ISqlRowMaterializer<UnregisteredRowSentinel>? mapper);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(mapper);
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region SqlDynamicParameters 容量、清空與池化重用測試

    /// <summary>驗證 SqlDynamicParameters 傳入負容量時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_NegativeCapacity_When_ConstructingSqlDynamicParameters_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const int invalidCapacity = -1;

        // Act
        Action act = () => _ = new SqlDynamicParameters(invalidCapacity);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 SqlDynamicParameters 在加入超過 64 個參數後呼叫 Clear 可重設計數並正常重複使用。</summary>
    [TestMethod]
    public void Given_OversizedSqlDynamicParameters_When_ClearCalled_Then_ResetsCountAndAllowsCleanReuse()
    {
        // Arrange
        var dp = new SqlDynamicParameters(80);
        for (int i = 0; i < 80; i++)
        {
            dp.Add($"p{i}", i);
        }

        // Act
        dp.Clear();
        dp.Add("fresh", 42);

        // Assert
        Assert.AreEqual(1, dp.Count);
        Assert.AreEqual(42, dp.Get<int>("fresh"));
        Assert.IsFalse(dp.TryGet<int>("p0", out _));
    }

    /// <summary>驗證 SqlDynamicParameters 透過池化參數槽位執行 Output 參數查詢時能正確回寫輸出值並釋放參照。</summary>
    [TestMethod]
    public async Task Given_DynamicParametersWithOutput_When_ExecutedViaOrm_Then_ReadsBackOutputParameterAccurately()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        var dp = new SqlDynamicParameters(2)
            .Add("inVal", 15, SqlDbType.Int)
            .Add("outVal", dbType: SqlDbType.Int, direction: ParameterDirection.Output);

        // Act
        _ = await conn.ExecuteAsync("SET @outVal = @inVal * 3;", dp);

        // Assert
        Assert.AreEqual(45, dp.Get<int>("outVal"));
    }

    #endregion

    #region 攔截版零配置 ORM 多載端對端測試

    /// <summary>驗證同步 QueryInto(Span) 透過攔截器將查詢結果直接寫入堆疊 Span 且回傳正確筆數。</summary>
    [TestMethod]
    public void Given_StackAllocatedSpan_When_QueryIntoSyncCalled_Then_WritesRowsDirectlyIntoSpan()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        conn.Open();
        Span<ZeroAllocRowStruct> buffer = stackalloc ZeroAllocRowStruct[4];
        const string sql = "SELECT 1 AS Id, CAST(100 AS BIGINT) AS Score UNION ALL SELECT 2, CAST(250 AS BIGINT);";

        // Act
        int written = conn.QueryInto(sql, buffer);

        // Assert
        Assert.AreEqual(2, written);
        Assert.AreEqual(1, buffer[0].Id);
        Assert.AreEqual(100L, buffer[0].Score);
        Assert.AreEqual(2, buffer[1].Id);
        Assert.AreEqual(250L, buffer[1].Score);
    }

    /// <summary>驗證同步 QueryInto(Span) 遇結果列數超過 Span 容量時應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_TooShortSpan_When_QueryIntoSyncCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        conn.Open();
        const string sql = "SELECT 1 AS Id, CAST(10 AS BIGINT) AS Score UNION ALL SELECT 2, CAST(20 AS BIGINT);";

        // Act
        Action act = () =>
        {
            Span<ZeroAllocRowStruct> tooSmall = stackalloc ZeroAllocRowStruct[1];
            _ = conn.QueryInto(sql, tooSmall);
        };

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證同步 QueryInto(List) 透過攔截器附加資料列至既有清單並回傳新增筆數。</summary>
    [TestMethod]
    public void Given_CallerOwnedList_When_QueryIntoSyncCalled_Then_AppendsRowsAndReturnsCount()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        conn.Open();
        var list = new List<ZeroAllocRowStruct> { new() { Id = 99, Score = 999 } };
        const string sql = "SELECT 1 AS Id, CAST(10 AS BIGINT) AS Score UNION ALL SELECT 2, CAST(20 AS BIGINT);";

        // Act
        int added = conn.QueryInto(sql, list);

        // Assert
        Assert.AreEqual(2, added);
        Assert.AreEqual(3, list.Count);
        Assert.AreEqual(99, list[0].Id);
        Assert.AreEqual(20L, list[2].Score);
    }

    /// <summary>驗證非同步 ValueTask QueryIntoAsync(Memory) 透過攔截器直接寫入呼叫端緩衝並回傳正確筆數。</summary>
    [TestMethod]
    public async Task Given_CallerOwnedMemory_When_QueryIntoAsyncMemoryCalled_Then_WritesRowsViaValueTask()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        var backing = new ZeroAllocRowStruct[4];
        const string sql = "SELECT 10 AS Id, CAST(1000 AS BIGINT) AS Score UNION ALL SELECT 20, CAST(2000 AS BIGINT);";

        // Act
        int written = await conn.QueryIntoAsync(sql, backing.AsMemory());

        // Assert
        Assert.AreEqual(2, written);
        Assert.AreEqual(10, backing[0].Id);
        Assert.AreEqual(1000L, backing[0].Score);
        Assert.AreEqual(20, backing[1].Id);
        Assert.AreEqual(2000L, backing[1].Score);
    }

    /// <summary>驗證非同步 ValueTask QueryIntoAsync(Memory) 遇結果列數超過 Memory 容量時應拋出 ArgumentException。</summary>
    [TestMethod]
    public async Task Given_TooShortMemory_When_QueryIntoAsyncMemoryCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        var tooSmall = new ZeroAllocRowStruct[1];
        const string sql = "SELECT 1 AS Id, CAST(1 AS BIGINT) AS Score UNION ALL SELECT 2, CAST(2 AS BIGINT);";

        // Act
        Func<Task> act = async () => _ = await conn.QueryIntoAsync(sql, tooSmall.AsMemory());

        // Assert
        await Assert.ThrowsExceptionAsync<ArgumentException>(act);
    }

    /// <summary>驗證帶狀態之 QueryEachAsync 透過靜態回呼無閉包累計結果並回傳正確列數。</summary>
    [TestMethod]
    public async Task Given_StatefulStaticCallback_When_QueryEachAsyncCalled_Then_AccumulatesExactTotal()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        long[] sumBox = new long[1];
        const string sql = "SELECT 1 AS Id, CAST(11 AS BIGINT) AS Score UNION ALL SELECT 2, CAST(22 AS BIGINT) UNION ALL SELECT 3, CAST(33 AS BIGINT);";

        // Act
        int count = await conn.QueryEachAsync<ZeroAllocRowStruct, long[]>(sql, sumBox, static (row, acc) => acc[0] += row.Score);

        // Assert
        Assert.AreEqual(3, count);
        Assert.AreEqual(66L, sumBox[0]);
    }

    /// <summary>驗證 QueryAggregateAsync 透過融合攔截器彙總所有資料列並回傳精確總和。</summary>
    [TestMethod]
    public async Task Given_SeedAndStaticAggregator_When_QueryAggregateAsyncCalled_Then_ReturnsExactAggregate()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT 1 AS Id, CAST(5 AS BIGINT) AS Score UNION ALL SELECT 2, CAST(15 AS BIGINT) UNION ALL SELECT 3, CAST(25 AS BIGINT);";

        // Act
        long total = await conn.QueryAggregateAsync<ZeroAllocRowStruct, long>(sql, 100L, static (acc, row) => acc + row.Score);

        // Assert
        Assert.AreEqual(145L, total);
    }

    /// <summary>驗證單列查詢在尾端 DONE 已緩衝於本地接收緩衝時，DisposeAsync 同步完成且零配置。</summary>
    [TestMethod]
    public async Task Given_SingleRowWithBufferedDone_When_ReaderDisposeAsyncCalled_Then_CompletesSyncWithZeroAlloc()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT TOP (1) 42 AS Id;", conn);
        for (int i = 0; i < 3; i++)
        {
            SqlDataReader warm = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);
            Assert.IsTrue(await warm.ReadAsync());
            await warm.DisposeAsync();
        }
        SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        ValueTask disposeVt = reader.DisposeAsync();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(disposeVt.IsCompletedSuccessfully);
        Assert.AreEqual(0L, allocated);
    }

    #endregion
}
