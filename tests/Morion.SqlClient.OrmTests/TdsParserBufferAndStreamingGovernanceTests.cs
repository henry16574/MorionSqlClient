// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// Domain 2（TDS Parser / DataReader / SqlBuffer / Streaming / Server）Cycle 1 審計修正回歸與零配置測試。
/// </summary>
[TestClass]
public sealed class TdsParserBufferAndStreamingGovernanceTests
{
    private static byte[] BuildFloat16VectorPayload(ReadOnlySpan<Half> values)
    {
        byte[] payload = new byte[TdsEnums.VECTOR_HEADER_SIZE + (values.Length * 2)];
        payload[0] = 0xA9;
        payload[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2), (ushort)values.Length);
        payload[TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET] = (byte)MetaType.SqlVectorElementType.Float16;
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(
                payload.AsSpan(TdsEnums.VECTOR_HEADER_SIZE + (i * 2)),
                BitConverter.HalfToUInt16Bits(values[i]));
        }
        return payload;
    }

    #region #1 EnvChange 池化歸還與清零

    /// <summary>
    /// 測試 ReturnEnvChangeList 會將鏈結與未鏈結的 SqlEnvChange 節點內租用緩衝區清零並歸還至物件池（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_LinkedAndUnlinkedEnvChangesWithRentedBuffers_When_ReturnEnvChangeListCalled_Then_ClearsBuffersAndRecyclesNodes()
    {
        // Arrange
        byte[] rentedNew = ArrayPool<byte>.Shared.Rent(16);
        byte[] rentedOld = ArrayPool<byte>.Shared.Rent(16);
        rentedNew.AsSpan().Fill(0xAB);
        rentedOld.AsSpan().Fill(0xCD);

        SqlEnvChange head = SqlEnvChange.Rent();
        head._newBinValue = rentedNew;
        head._newBinRented = true;
        SqlEnvChange tail = SqlEnvChange.Rent();
        tail._oldBinValue = rentedOld;
        tail._oldBinRented = true;
        head._next = tail;

        SqlEnvChange unlinked = SqlEnvChange.Rent();
        unlinked._newLength = 42;

        // Act
        TdsParser.ReturnEnvChangeList(head, unlinked);

        // Assert
        Assert.IsNull(head._newBinValue);
        Assert.IsFalse(head._newBinRented);
        Assert.IsNull(tail._oldBinValue);
        Assert.IsFalse(tail._oldBinRented);
        Assert.IsNull(head._next);
        Assert.AreEqual(0, unlinked._newLength);
        Assert.IsTrue(rentedNew.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        Assert.IsTrue(rentedOld.AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>
    /// 測試對空鏈結呼叫 ReturnEnvChangeList 時應安全無動作且不擲出例外（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullEnvChangeNodes_When_ReturnEnvChangeListCalled_Then_DoesNotThrow()
    {
        // Arrange
        SqlEnvChange? head = null;
        SqlEnvChange? unlinked = null;

        // Act
        Exception? caught = RecordException(() => TdsParser.ReturnEnvChangeList(head, unlinked));

        // Assert
        Assert.IsNull(caught);
    }

    #endregion

    #region #4 SqlStreamingXml.Close 空參考防護

    /// <summary>
    /// 測試 SqlStreamingXml 在尚未呼叫 GetChars 初始化 XmlReader/XmlWriter 前直接 Close 不會擲出 NullReferenceException（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_UninitializedSqlStreamingXml_When_CloseCalled_Then_DoesNotThrowNullReferenceException()
    {
        // Arrange
        var streamingXml = new SqlStreamingXml(0, null);

        // Act
        Exception? caught = RecordException(streamingXml.Close);

        // Assert
        Assert.IsNull(caught);
    }

    #endregion

    #region #6 SqlUnicodeEncoding.GetMaxByteCount 邊界與溢位防護

    /// <summary>
    /// 測試 SqlUnicodeEncoding.GetMaxByteCount 於合法字元數時回傳精確的兩倍位元組數（正面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1, 2)]
    [DataRow(16, 32)]
    [DataRow(1024, 2048)]
    public void Given_ValidCharCount_When_SqlUnicodeEncodingGetMaxByteCountCalled_Then_ReturnsExactDouble(int charCount, int expectedBytes)
    {
        // Arrange
        var encoding = SqlUnicodeEncoding.SqlUnicodeEncodingInstance;

        // Act
        int actual = encoding.GetMaxByteCount(charCount);

        // Assert
        Assert.AreEqual(expectedBytes, actual);
    }

    /// <summary>
    /// 測試 SqlUnicodeEncoding.GetMaxByteCount 於負數輸入時擲出 ArgumentOutOfRangeException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NegativeCharCount_When_SqlUnicodeEncodingGetMaxByteCountCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var encoding = SqlUnicodeEncoding.SqlUnicodeEncodingInstance;

        // Act
        Action act = () => _ = encoding.GetMaxByteCount(-1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試 SqlUnicodeEncoding.GetMaxByteCount 於超過 int.MaxValue / 2 時擲出 ArgumentOutOfRangeException 而非負數溢位（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_OverflowingCharCount_When_SqlUnicodeEncodingGetMaxByteCountCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var encoding = SqlUnicodeEncoding.SqlUnicodeEncodingInstance;
        int overflowing = (int.MaxValue / 2) + 1;

        // Act
        Action act = () => _ = encoding.GetMaxByteCount(overflowing);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    #endregion

    #region #10 TdsParserStaticMethods.GetRemainingTimeout 溢位防護

    /// <summary>
    /// 測試 GetRemainingTimeout 在非正數逾時時直接回傳原值（正面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void Given_NonPositiveTimeout_When_GetRemainingTimeoutCalled_Then_ReturnsInputTimeout(int timeout)
    {
        // Arrange
        long start = 100;

        // Act
        int remaining = TdsParserStaticMethods.GetRemainingTimeout(timeout, start);

        // Assert
        Assert.AreEqual(timeout, remaining);
    }

    /// <summary>
    /// 測試 GetRemainingTimeout 在 start 接近 long.MaxValue 時應攔截溢位並安全回傳 timeout（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_StartNearLongMaxValue_When_GetRemainingTimeoutCalled_Then_HandlesOverflowWithoutThrowing()
    {
        // Arrange
        long start = long.MaxValue - 1;
        int timeout = 30;

        // Act
        int remaining = TdsParserStaticMethods.GetRemainingTimeout(timeout, start);

        // Assert
        Assert.AreEqual(timeout, remaining);
    }

    #endregion

    #region #11 SqlBuffer.TryCopyVectorDirect Float16 -> float SIMD 與零配置

    /// <summary>
    /// 測試 TryCopyVectorDirect&lt;float&gt; 讀取 Float16 向量於各尾端長度下與純量轉型位元級等價且熱路徑 0 bytes 託管配置（正面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(19)]
    public void Given_Float16VectorBuffer_When_TryCopyVectorDirectFloatAfterWarmup_Then_MatchesScalarWithZeroAllocation(int length)
    {
        // Arrange
        var source = new Half[length];
        var expected = new float[length];
        for (int i = 0; i < length; i++)
        {
            Half h = i switch
            {
                0 => Half.Zero,
                1 => Half.NegativeZero,
                2 => (Half)1.5f,
                3 => Half.Epsilon, // subnormal
                4 => Half.PositiveInfinity,
                5 => Half.NegativeInfinity,
                6 => Half.NaN,
                _ => (Half)((i - 10) * 0.75f),
            };
            source[i] = h;
            expected[i] = (float)h;
        }

        byte[] payload = BuildFloat16VectorPayload(source);
        var buf = new SqlBuffer();
        buf.SetToVectorSlice(payload, payload.Length, length, (byte)MetaType.SqlVectorElementType.Float16);
        var dest = new float[length];

        _ = buf.TryCopyVectorDirect<float>(dest, out _); // JIT Warm-up
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool succeeded = buf.TryCopyVectorDirect<float>(dest, out int written);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(succeeded);
        Assert.AreEqual(length, written);
        Assert.AreEqual(0L, allocated);
        for (int i = 0; i < length; i++)
        {
            Assert.AreEqual(
                BitConverter.SingleToUInt32Bits(expected[i]),
                BitConverter.SingleToUInt32Bits(dest[i]));
        }
    }

    /// <summary>
    /// 測試目標 Span 長度小於向量維度時，TryCopyVectorDirect&lt;float&gt; 應回傳 false 且寫入筆數為 0、維持 0 bytes 配置（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_DestinationTooSmall_When_TryCopyVectorDirectFloat_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        Half[] source = [(Half)1f, (Half)2f, (Half)3f, (Half)4f];
        byte[] payload = BuildFloat16VectorPayload(source);
        var buf = new SqlBuffer();
        buf.SetToVectorSlice(payload, payload.Length, source.Length, (byte)MetaType.SqlVectorElementType.Float16);
        Span<float> small = stackalloc float[3];
        _ = buf.TryCopyVectorDirect<float>(small, out _); // JIT Warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool succeeded = buf.TryCopyVectorDirect<float>(small, out int written);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(succeeded);
        Assert.AreEqual(0, written);
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region #13 TdsColumnMetadataCache 前綴快篩與零配置命中

    /// <summary>
    /// 測試 TdsColumnMetadataCache 命中快取時回傳原不可變中繼資料且於 Warm-up 後達成 0 bytes 配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_StoredMetadataEntry_When_TryLookupAfterWarmup_Then_HitsWithZeroAllocation()
    {
        // Arrange
        var cache = new TdsColumnMetadataCache();
        byte[] wire = [0x01, 0x02, 0x03, 0x04, 0x10, 0x20, 0x30, 0x40];
        var token = new TdsColumnMetadataToken(1);
        cache.Store(1, 1252, 1033, wire, token);
        _ = cache.TryLookup(1, 1252, 1033, wire, out _, out _); // JIT Warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool hit = cache.TryLookup(1, 1252, 1033, wire, out TdsColumnMetadataToken? actual, out int consumed);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(hit);
        Assert.AreSame(token, actual);
        Assert.AreEqual(wire.Length, consumed);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 TdsColumnMetadataCache 遇到短 wire（&lt; 4 bytes）與不同前綴位元組時可正確區分命中與未命中（邊界與反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ShortAndMismatchedWireBytes_When_TryLookupCalled_Then_RejectsMismatchAndMatchesExactShortWire()
    {
        // Arrange
        var cache = new TdsColumnMetadataCache();
        byte[] shortWire = [0xAA, 0xBB];
        byte[] longerSamePrefix = [0xAA, 0xBB, 0xCC, 0xDD];
        byte[] differentPrefix = [0x00, 0xBB, 0xCC, 0xDD];
        var token = new TdsColumnMetadataToken(1);
        cache.Store(1, 1252, 1033, shortWire, token);

        // Act
        bool hitShort = cache.TryLookup(1, 1252, 1033, longerSamePrefix, out TdsColumnMetadataToken? shortActual, out int shortConsumed);
        bool hitMismatch = cache.TryLookup(1, 1252, 1033, differentPrefix, out _, out _);

        // Assert
        Assert.IsTrue(hitShort);
        Assert.AreSame(token, shortActual);
        Assert.AreEqual(shortWire.Length, shortConsumed);
        Assert.IsFalse(hitMismatch);
    }

    #endregion

    #region #15 MetaDataUtilsSmi FrozenDictionary 查詢

    /// <summary>
    /// 測試改用 FrozenDictionary 後，MetaDataUtilsSmi.DetermineExtendedTypeCode 對常見型別與未知型別皆回傳正確結果（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_KnownAndUnknownTypes_When_DetermineExtendedTypeCodeCalled_Then_ReturnsExpectedCodes()
    {
        // Arrange
        Type knownType = typeof(int);
        Type unknownType = typeof(TdsParserBufferAndStreamingGovernanceTests);

        // Act
        ExtendedClrTypeCode knownCode = MetaDataUtilsSmi.DetermineExtendedTypeCodeFromType(knownType);
        ExtendedClrTypeCode unknownCode = MetaDataUtilsSmi.DetermineExtendedTypeCodeFromType(unknownType);

        // Assert
        Assert.AreEqual(ExtendedClrTypeCode.Int32, knownCode);
        Assert.AreEqual(ExtendedClrTypeCode.Invalid, unknownCode);
    }

    #endregion

    #region #16 葉節點內部類別封閉驗證

    /// <summary>
    /// 測試本次審計封閉之內部葉節點類別皆已標記 sealed（治理規範驗證）。
    /// </summary>
    [TestMethod]
    [DataRow(typeof(TdsParameterSetter))]
    [DataRow(typeof(TdsRecordBufferSetter))]
    [DataRow(typeof(TdsValueSetter))]
    [DataRow(typeof(FederatedAuthenticationFeatureExtensionData))]
    [DataRow(typeof(TdsEnvChangeRoutingInfo))]
    [DataRow(typeof(SmiGettersStream))]
    [DataRow(typeof(SmiSettersStream))]
    [DataRow(typeof(SmiQueryMetaData))]
    [DataRow(typeof(SmiMetaDataPropertyCollection))]
    [DataRow(typeof(SmiUniqueKeyProperty))]
    [DataRow(typeof(SmiOrderProperty))]
    [DataRow(typeof(SmiDefaultFieldsProperty))]
    public void Given_LeafInternalType_When_CheckingIsSealed_Then_ReturnsTrue(Type type)
    {
        // Arrange
        Type target = type;

        // Act
        bool isSealed = target.IsSealed;

        // Assert
        Assert.IsTrue(isSealed, $"{target.Name} 應標記為 sealed。");
    }

    #endregion

    #region #3 SqlSequentialStream.ReadAsync 取消權杖保留與 CTS 釋放

    /// <summary>
    /// 測試 SqlSequentialStream.ReadAsync 收到已取消之 CancellationToken 時，回傳之取消例外須保留原始 CancellationToken（回歸測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_SqlSequentialStreamReadAsyncCalled_Then_PreservesCallerCancellationToken()
    {
        // Arrange
        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        using var stream = new SqlSequentialStream(reader, columnIndex: 0);
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();
        byte[] buffer = new byte[16];

        // Act
        Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, cts.Token);
        Func<Task> awaitRead = async () => await readTask.ConfigureAwait(false);

        // Assert
        var ex = await Assert.ThrowsExceptionAsync<System.Threading.Tasks.TaskCanceledException>(awaitRead);
        Assert.AreEqual(cts.Token, ex.CancellationToken);
    }

    #endregion

    private static Exception? RecordException(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}
