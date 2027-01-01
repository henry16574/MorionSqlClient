// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 85,000 B POH/LOH 混合有界分桶緩衝池與非阻塞 Gen2 GC 修剪、
/// SqlVector 5 層 SIMD（Vector512 → Vector256 → Vector128 → Scalar）位元級等價與零配置、
/// SourceGen 管線模型 100% 值型別（readonly record struct）以及測試組件語意化命名護欄。
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed partial class HybridBufferPoolAndVectorSimdTests
{
    private static readonly Assembly s_sourceGenAssembly = Assembly.LoadFrom(
        Path.Combine(AppContext.BaseDirectory, "Morion.SqlClient.SourceGen.dll"));

    [GeneratedRegex(@"(Phase\d+|Cycle\d+|Round\d+|Step\d+|Part\d+|V\d{3,})", RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenIterationSuffixRegex();

    [TestInitialize]
    public void Setup()
    {
        HybridLargeIoBufferPool.Trim();
    }

    [TestCleanup]
    public void Cleanup()
    {
        HybridLargeIoBufferPool.Trim();
    }

    #region HybridLargeIoBufferPool & SniPacket / TdsParserStateObject 85,000 B 混合分桶測試

    /// <summary>
    /// 測試小於 85,000 B 之緩衝配置維持於 POH（出生即屬 MaxGeneration）且 SniPacket.IsPinnedBuffer 為 true（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SizeBelowLohThreshold_When_AllocatingExactOrSniPacketPinned_Then_StaysOnPohWithIsPinnedTrue()
    {
        // Arrange
        const int smallSize = 16_384;
        var packet = new SniPacket(owner: null, id: 1);

        // Act
        byte[] exact = HybridLargeIoBufferPool.AllocateExactIoBuffer(smallSize);
        packet.Allocate(headerLength: 8, dataLength: smallSize, preferPinned: true);
        bool packetPinned = packet.IsPinnedBuffer;
        int packetGen = GC.GetGeneration(packet.RawBuffer);
        packet.Release();

        // Assert
        Assert.AreEqual(GC.MaxGeneration, GC.GetGeneration(exact), "< 85,000 B 之 I/O 緩衝必須直接配置於 POH。");
        Assert.IsTrue(packetPinned, "< 85,000 B 且 preferPinned=true 時 SniPacket.IsPinnedBuffer 必須為 true。");
        Assert.AreEqual(GC.MaxGeneration, packetGen);
    }

    /// <summary>
    /// 測試大於等於 85,000 B 之緩衝改由非釘選 2 的冪次有界池租借、SniPacket.IsPinnedBuffer 為 false，且歸還重用達成 0 bytes 配置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SizeAtOrAboveLohThreshold_When_SniPacketAllocatesAndReuses_Then_UsesUnpinnedBucketWithZeroSteadyStateAllocation()
    {
        // Arrange
        const int largePayload = 100_000;
        var packet = new SniPacket(owner: null, id: 2);
        packet.Allocate(headerLength: 8, dataLength: largePayload, preferPinned: true);
        packet.RawBuffer[0] = 0xAA;
        packet.SetLengthFromDirectRead(64);
        byte[] firstBuffer = packet.RawBuffer;
        bool firstIsPinned = packet.IsPinnedBuffer;
        packet.Release(); // Clears touched bytes and returns 128 KB buffer to HybridLargeIoBufferPool

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        byte[] reused = HybridLargeIoBufferPool.RentLarge(largePayload);
        HybridLargeIoBufferPool.ReturnLarge(reused, clearLength: 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(firstIsPinned, ">= 85,000 B 緩衝嚴禁釘選於 POH，IsPinnedBuffer 必須為 false。");
        Assert.AreEqual(131_072, firstBuffer.Length, "100,000 B 應對齊至 128 KB (131,072 B) 2 的冪次分桶。");
        Assert.AreSame(firstBuffer, reused, "歸還後再次租借同桶大小必須直接重用池中陣列。");
        Assert.AreEqual(0, reused[0], "歸還前已觸及位元組必須完成清零。");
        Assert.AreEqual(0L, allocated, "穩態池命中租借與歸還不得產生任何託管配置。");
        Assert.AreEqual(0L, HybridLargeIoBufferPool.ActiveRentedBlocks);
    }

    /// <summary>
    /// 測試當傳入小於 85,000 B 或負數長度至大緩衝池時，應拋出 ArgumentOutOfRangeException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_SizeBelowThresholdOrNegative_When_RentLargeOrAllocateExactCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const int belowThreshold = HybridLargeIoBufferPool.LohThresholdBytes - 1;

        // Act & Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => HybridLargeIoBufferPool.RentLarge(belowThreshold));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => HybridLargeIoBufferPool.AllocateExactIoBuffer(-1));
    }

    /// <summary>
    /// 測試 OnGen2Gc 非阻塞減半修剪與 Trim 完整釋放行為，確認閒置大緩衝可依 GC 週期逐步歸零（正面生命週期測試）。
    /// </summary>
    [TestMethod]
    public void Given_FourPooledLargeBuffers_When_OnGen2GcAndTrimCalled_Then_HalvesDeterministicallyAndClearsToZero()
    {
        // Arrange
        byte[] b0 = HybridLargeIoBufferPool.RentLarge(90_000);
        byte[] b1 = HybridLargeIoBufferPool.RentLarge(90_000);
        byte[] b2 = HybridLargeIoBufferPool.RentLarge(90_000);
        byte[] b3 = HybridLargeIoBufferPool.RentLarge(90_000);
        b0[10] = 0x7F;
        HybridLargeIoBufferPool.ReturnLarge(b0);
        HybridLargeIoBufferPool.ReturnLarge(b1);
        HybridLargeIoBufferPool.ReturnLarge(b2);
        HybridLargeIoBufferPool.ReturnLarge(b3);
        int initialPooled = HybridLargeIoBufferPool.PooledBlocks;

        // Act
        bool keepArmedAfterFirstGen2 = HybridLargeIoBufferPool.OnGen2Gc();
        int afterFirstGen2 = HybridLargeIoBufferPool.PooledBlocks;
        HybridLargeIoBufferPool.Trim();
        int afterExplicitTrim = HybridLargeIoBufferPool.PooledBlocks;
        bool keepArmedWhenEmpty = HybridLargeIoBufferPool.OnGen2Gc();

        // Assert
        Assert.AreEqual(0, b0[10], "ReturnLarge 必須先清零緩衝內容再入池。");
        Assert.AreEqual(4, initialPooled);
        Assert.IsTrue(keepArmedAfterFirstGen2);
        Assert.AreEqual(2, afterFirstGen2, "首次 Gen2 回呼應將 4 個快取區塊減半為 2 個。");
        Assert.AreEqual(0, afterExplicitTrim, "Trim() 必須清空所有桶位。");
        Assert.IsFalse(keepArmedWhenEmpty, "池清空後 Gen2 哨兵應解除重新註冊以維持 0% 閒置開銷。");
    }

    /// <summary>
    /// 測試 TdsParserStateObject.ReturnSpareInBuffer 面對仍被 _inBuff 參考之大緩衝時，受別名守衛保護不會誤清零或誤入池（反面別名防護測試）。
    /// </summary>
    [TestMethod]
    public void Given_LargeBufferAliasedAsActiveInBuff_When_ReturnSpareInBufferCalled_Then_SkipsClearAndPoolUntilUnaliased()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] large = HybridLargeIoBufferPool.RentLarge(96_000);
        large[0] = 0x5A;
        FieldInfo inBuffField = typeof(TdsParserStateObject).GetField("_inBuff", BindingFlags.Instance | BindingFlags.NonPublic)!;
        byte[] originalInBuff = (byte[])inBuffField.GetValue(stateObj)!;

        // Act
        int pooledWhileAliased;
        byte byteWhileAliased;
        int pooledAfterUnaliased;
        byte byteAfterUnaliased;
        try
        {
            inBuffField.SetValue(stateObj, large);
            stateObj.ReturnSpareInBuffer(large);
            pooledWhileAliased = HybridLargeIoBufferPool.PooledBlocks;
            byteWhileAliased = large[0];

            inBuffField.SetValue(stateObj, originalInBuff);
            stateObj.ReturnSpareInBuffer(large);
            pooledAfterUnaliased = HybridLargeIoBufferPool.PooledBlocks;
            byteAfterUnaliased = large[0];
        }
        finally
        {
            inBuffField.SetValue(stateObj, originalInBuff);
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.AreEqual(0, pooledWhileAliased, "當緩衝仍為活躍 _inBuff 時嚴禁入池。");
        Assert.AreEqual(0x5A, byteWhileAliased, "當緩衝仍具別名時嚴禁清零破壞活躍資料。");
        Assert.AreEqual(1, pooledAfterUnaliased, "解除別名後應安全清零並歸還至大緩衝池。");
        Assert.AreEqual(0x00, byteAfterUnaliased);
    }

    #endregion

    #region SqlVector 5 層 SIMD (Vector512 / Vector256 / Vector128 / Scalar) 位元等價與 0 B 測試

    /// <summary>
    /// 測試各向量寬度與尾端長度下，WidenHalfSpanToSingle 與純量基準輸出位元完全一致且維持 0 bytes 託管配置（正面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(35)]
    [DataRow(67)]
    public void Given_NormalAndZeroHalfVectorsAcrossTailLengths_When_WidenHalfSpanToSingle_Then_MatchesScalarBitExactWithZeroAllocation(int length)
    {
        // Arrange
        Half[] source = new Half[length];
        for (int i = 0; i < length; i++)
        {
            source[i] = (i % 7) switch
            {
                0 => (Half)0.0f,
                1 => BitConverter.UInt16BitsToHalf(0x8000), // -0.0
                2 => (Half)((i + 1) * 0.125f),
                3 => (Half)(-(i + 1) * 1.5f),
                4 => Half.MaxValue,
                5 => Half.MinValue,
                _ => (Half)1.0f
            };
        }

        float[] expected = new float[length];
        float[] actual = new float[length];
        SqlVector<float>.WidenHalfScalar(source, expected);
        SqlVector<float>.WidenHalfSpanToSingle(source, actual); // JIT warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SqlVector<float>.WidenHalfSpanToSingle(source, actual);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, "WidenHalfSpanToSingle 暖機後不得產生任何託管配置。");
        for (int i = 0; i < length; i++)
        {
            Assert.AreEqual(
                BitConverter.SingleToInt32Bits(expected[i]),
                BitConverter.SingleToInt32Bits(actual[i]),
                $"索引 {i} (長度 {length}) 之 IEEE-754 位元表示不一致。");
        }
    }

    /// <summary>
    /// 測試混合含有 NaN、正負無限大與次正規數（Subnormal）之不同通道位移時，SIMD 回退與純量基準完全一致且維持 0 bytes 配置（反面特殊值測試）。
    /// </summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(4)]
    [DataRow(8)]
    [DataRow(16)]
    [DataRow(35)]
    public void Given_HalfVectorsWithNaNInfinityAndSubnormals_When_WidenHalfSpanToSingle_Then_PreservesExactSemanticsWithZeroAllocation(int length)
    {
        // Arrange
        Half[] specials =
        [
            Half.NaN,
            Half.PositiveInfinity,
            Half.NegativeInfinity,
            Half.Epsilon, // Smallest subnormal (2^-24)
            BitConverter.UInt16BitsToHalf(0x03FF), // Largest subnormal
            BitConverter.UInt16BitsToHalf(0x83FF), // Negative subnormal
            (Half)42.25f
        ];

        Half[] source = new Half[length];
        for (int i = 0; i < length; i++)
        {
            source[i] = specials[i % specials.Length];
        }

        float[] expected = new float[length];
        float[] actual = new float[length];
        SqlVector<float>.WidenHalfScalar(source, expected);
        SqlVector<float>.WidenHalfSpanToSingle(source, actual); // JIT warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SqlVector<float>.WidenHalfSpanToSingle(source, actual);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
        for (int i = 0; i < length; i++)
        {
            if (float.IsNaN(expected[i]))
            {
                Assert.IsTrue(float.IsNaN(actual[i]), $"索引 {i} 預期為 NaN。");
            }
            else
            {
                Assert.AreEqual(
                    BitConverter.SingleToInt32Bits(expected[i]),
                    BitConverter.SingleToInt32Bits(actual[i]),
                    $"特殊值索引 {i} 位元不一致。");
            }
        }
    }

    /// <summary>
    /// 測試當目標緩衝區長度小於來源 Half 向量長度時，應在前置邊界檢查拋出 ArgumentException 防止越界寫入（反面邊界防護測試）。
    /// </summary>
    [TestMethod]
    public void Given_DestinationShorterThanSource_When_WidenHalfSpanToSingle_Then_ThrowsArgumentException()
    {
        // Arrange
        Half[] source = new Half[16];
        float[] tooShort = new float[15];

        // Act & Assert
        Assert.ThrowsException<ArgumentException>(() => SqlVector<float>.WidenHalfSpanToSingle(source, tooShort));
        Assert.ThrowsException<ArgumentException>(() => SqlVector<float>.WidenHalfScalar(source, tooShort));
    }

    #endregion

    #region SourceGen readonly record struct 與測試組件語意化命名護欄

    /// <summary>
    /// 測試 Morion.SqlClient.SourceGen 組件內所有增量管線模型與比較器皆為值型別（readonly record struct / struct），杜絕堆積配置（正面架構護欄測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllSourceGenPipelineModels_When_InspectingClrTypes_Then_EveryModelIsValueType()
    {
        // Arrange
        Type[] allTypes = s_sourceGenAssembly.GetTypes();

        // Act
        string[] heapModels = allTypes
            .Where(static t => !t.IsValueType && !t.IsEnum && !t.IsInterface &&
                               !(t.IsAbstract && t.IsSealed) &&
                               !typeof(IIncrementalGenerator).IsAssignableFrom(t) &&
                               t.FullName is not null &&
                               !t.Name.Contains('<', StringComparison.Ordinal) &&
                               !t.FullName.Contains('<', StringComparison.Ordinal) &&
                               !t.FullName.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) &&
                               !t.FullName.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal))
            .Select(static t => t.FullName!)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.AreEqual(
            0,
            heapModels.Length,
            $"SourceGen 管線模型與比較器必須為 readonly record struct / readonly struct，發現參考型別: {string.Join(", ", heapModels)}");
    }

    /// <summary>
    /// 測試測試組件內不存在任何以 Phase、Cycle、Round、Step 或三位數版本號命名之型別（語意化命名護欄測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllTypesInTestAssembly_When_CheckingSemanticNaming_Then_ZeroIterationOrPhaseSuffixesExist()
    {
        // Arrange
        Regex forbidden = ForbiddenIterationSuffixRegex();
        Type[] types = typeof(HybridBufferPoolAndVectorSimdTests).Assembly.GetTypes();

        // Act
        string[] violatingTypes = types
            .Where(t => !t.Name.Contains('<', StringComparison.Ordinal) && forbidden.IsMatch(t.Name))
            .Select(static t => t.FullName ?? t.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.AreEqual(
            0,
            violatingTypes.Length,
            $"嚴禁以 Phase/Cycle/Round/Step/Part/版本號命名型別，違規清單: {string.Join(", ", violatingTypes)}");
    }

    /// <summary>
    /// 測試整個儲存庫內所有非 Designer 自動生成之 .cs 原始檔皆嚴格小於等於 1000 行且不含迭代/分塊後綴（模組化與語意命名護欄測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllRepositoryNonDesignerSourceFiles_When_AuditingLineCountAndNaming_Then_EveryFileIsAtMost1000LinesAndSemantic()
    {
        // Arrange
        Regex forbidden = ForbiddenIterationSuffixRegex();
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "MorionSqlClient.sln")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.IsNotNull(dir, "無法定位 MorionSqlClient.sln 方案根目錄。");
        string[] roots = ["src", "tests", "samples", "bench"];
        string[] sourceFiles = roots
            .Select(sub => Path.Combine(dir, sub))
            .Where(Directory.Exists)
            .SelectMany(subDir => Directory.GetFiles(subDir, "*.cs", SearchOption.AllDirectories))
            .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                               !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                               !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Act
        string[] oversizedFiles = sourceFiles
            .Select(f => (Rel: Path.GetRelativePath(dir, f), Lines: File.ReadAllLines(f).Length))
            .Where(static x => x.Lines > 1000)
            .OrderByDescending(static x => x.Lines)
            .Select(static x => $"{x.Rel} ({x.Lines} lines)")
            .ToArray();
        string[] badFileNames = sourceFiles
            .Where(f => forbidden.IsMatch(Path.GetFileNameWithoutExtension(f)))
            .Select(f => Path.GetRelativePath(dir, f))
            .OrderBy(static x => x, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.IsTrue(sourceFiles.Length > 450, "預期掃描全儲存庫所有 C# 原始檔。");
        Assert.AreEqual(0, oversizedFiles.Length, $"發現超過 1000 行之非 Designer .cs 檔案: {string.Join(", ", oversizedFiles)}");
        Assert.AreEqual(0, badFileNames.Length, $"發現違反語意化命名之 .cs 檔案: {string.Join(", ", badFileNames)}");
    }

    #endregion
}
