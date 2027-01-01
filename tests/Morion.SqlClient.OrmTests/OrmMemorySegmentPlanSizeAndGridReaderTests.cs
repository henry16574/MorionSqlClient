// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// Cycle 2 ORM 與 UDT 稽核回歸測試：驗證 Memory&lt;byte&gt; / ArraySegment&lt;byte&gt; 零複製協變、
/// SqlString / SqlBinary 計畫快取參數大小、SqlGridReader.AdvanceToNextResultAsync 已釋放回傳 faulted Task、
/// WidenHalfVector SIMD 位元等價、IN 子句快取大小寫無關與 HashSet 零暫存清單展開，以及 ReusableMemoryStream.Seek 溢位防護。
/// </summary>
[TestClass]
public sealed class OrmMemorySegmentPlanSizeAndGridReaderTests
{
    private static readonly MethodInfo s_widenHalfVector = typeof(SqlOrmRuntime)
        .GetMethod("WidenHalfVector", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_expandedInSqlCacheField = typeof(SqlOrmRuntime)
        .GetField("s_expandedInSqlCache", BindingFlags.Static | BindingFlags.NonPublic)!;

    #region Finding #1: Memory<byte> / ArraySegment<byte> 與 SqlString / SqlBinary 參數大小

    /// <summary>
    /// 驗證完整陣列之 Memory&lt;byte&gt; 經由 SqlDynamicParameters 綁定時，應推論為 VarBinary(8000) 且直接沿用原陣列（零複製正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_FullArrayMemoryByte_When_AddedToSqlDynamicParametersAndApplied_Then_UsesVarBinary8000ZeroCopy()
    {
        // Arrange
        byte[] backing = [1, 2, 3, 4];
        Memory<byte> mem = backing;
        var dp = new SqlDynamicParameters();
        dp.Add("@bin", mem);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        SqlParameter p = cmd.Parameters["@bin"];
        Assert.AreEqual(SqlDbType.VarBinary, p.SqlDbType);
        Assert.AreEqual(8000, p.Size);
        Assert.AreSame(backing, p.Value);
    }

    /// <summary>
    /// 驗證切片後的 Memory&lt;byte&gt; 經由 SqlDynamicParameters 綁定時，應複製精確切片位元組（邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_SlicedMemoryByte_When_AddedToSqlDynamicParametersAndApplied_Then_CopiesExactSlice()
    {
        // Arrange
        byte[] backing = [10, 20, 30, 40, 50];
        Memory<byte> slice = backing.AsMemory(1, 3);
        var dp = new SqlDynamicParameters();
        dp.Add("@bin", slice);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        SqlParameter p = cmd.Parameters["@bin"];
        Assert.AreEqual(SqlDbType.VarBinary, p.SqlDbType);
        Assert.AreEqual(8000, p.Size);
        CollectionAssert.AreEqual(new byte[] { 20, 30, 40 }, (byte[])p.Value!);
    }

    /// <summary>
    /// 驗證完整陣列之 ArraySegment&lt;byte&gt; 經由 SqlDynamicParameters 綁定時，應推論為 VarBinary(8000) 且零複製（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_FullArraySegmentByte_When_AddedToSqlDynamicParametersAndApplied_Then_UsesVarBinary8000ZeroCopy()
    {
        // Arrange
        byte[] backing = [7, 8, 9];
        var seg = new ArraySegment<byte>(backing);
        var dp = new SqlDynamicParameters();
        dp.Add("@bin", seg);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        SqlParameter p = cmd.Parameters["@bin"];
        Assert.AreEqual(SqlDbType.VarBinary, p.SqlDbType);
        Assert.AreEqual(8000, p.Size);
        Assert.AreSame(backing, p.Value);
    }

    /// <summary>
    /// 驗證預設（Array == null）之 ArraySegment&lt;byte&gt; 經 CoerceParameterValue 轉換為 DBNull.Value 並維持 VarBinary(8000)（反面/邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_DefaultArraySegmentByte_When_AppliedViaSqlDynamicParameters_Then_BindsDbNullWithVarBinary8000()
    {
        // Arrange
        ArraySegment<byte> emptySeg = default;
        var dp = new SqlDynamicParameters();
        dp.Add("@bin", emptySeg);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        SqlParameter p = cmd.Parameters["@bin"];
        Assert.AreEqual(SqlDbType.VarBinary, p.SqlDbType);
        Assert.AreEqual(8000, p.Size);
        Assert.AreEqual(DBNull.Value, p.Value);
    }

    /// <summary>
    /// 驗證切片後的 ArraySegment&lt;byte&gt; 經由 SqlDynamicParameters 綁定時，應複製精確切片位元組（邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_SlicedArraySegmentByte_When_AppliedViaSqlDynamicParameters_Then_CopiesExactSlice()
    {
        // Arrange
        byte[] backing = [5, 15, 25, 35, 45];
        var slice = new ArraySegment<byte>(backing, 1, 3);
        var dp = new SqlDynamicParameters();
        dp.Add("@bin", slice);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        SqlParameter p = cmd.Parameters["@bin"];
        Assert.AreEqual(SqlDbType.VarBinary, p.SqlDbType);
        Assert.AreEqual(8000, p.Size);
        CollectionAssert.AreEqual(new byte[] { 15, 25, 35 }, (byte[])p.Value!);
    }

    /// <summary>
    /// 驗證顯式指定 SqlDbType.NVarChar 之 SqlString 在 SqlDynamicParameters.Add 中仍套用 4000 計畫快取大小（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlStringWithExplicitNVarChar_When_AddedToSqlDynamicParametersAndApplied_Then_UsesSize4000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("@s", new SqlString("abc"), SqlDbType.NVarChar);
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(4000, cmd.Parameters["@s"].Size);
    }

    /// <summary>
    /// 驗證顯式指定 SqlDbType.VarBinary 之 SqlBinary 在 AddTypedParam 與 SetTypedParam 中皆套用 8000 大小（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlBinaryWithExplicitVarBinary_When_AddTypedParamAndSetTypedParam_Then_BothUseSize8000()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var val = new SqlBinary([1, 2, 3]);

        // Act
        SqlParameter p1 = SqlOrmRuntime.AddTypedParam(cmd, "@b1", val, SqlDbType.VarBinary);
        SqlParameter p2 = SqlOrmRuntime.SetTypedParam(cmd, 1, "@b2", val, SqlDbType.VarBinary);

        // Assert
        Assert.AreEqual(8000, p1.Size);
        Assert.AreEqual(8000, p2.Size);
    }

    /// <summary>
    /// 驗證 SqlString.Null 與超長 SqlString（&gt; 4000 字元）在 SetTypedParam 中分別設定為 4000 與 -1（邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullAndOversizedSqlString_When_SetTypedParam_Then_Uses4000AndMax()
    {
        // Arrange
        using var cmd = new SqlCommand();
        SqlString longStr = new(new string('x', 4001));

        // Act
        SqlParameter pNull = SqlOrmRuntime.SetTypedParam(cmd, 0, "@n", SqlString.Null, SqlDbType.NVarChar);
        SqlParameter pLong = SqlOrmRuntime.SetTypedParam(cmd, 1, "@l", longStr, SqlDbType.NVarChar);

        // Assert
        Assert.AreEqual(4000, pNull.Size);
        Assert.AreEqual(-1, pLong.Size);
    }

    #endregion

    #region Finding #2: SqlGridReader.AdvanceToNextResultAsync 已釋放契約

    /// <summary>
    /// 驗證已 Dispose 之 SqlGridReader 呼叫 AdvanceToNextResultAsync 時，應回傳 faulted Task 而非同步拋出（反面測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_DisposedGridReader_When_AdvanceToNextResultAsyncCalled_Then_ReturnsFaultedTask()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reader = new SqlDataReader(cmd, CommandBehavior.Default);
        var grid = new SqlGridReader(cmd, reader, closeConnection: false, param: null, readBack: null, tvpReaders: null);
        grid.Dispose();

        // Act
        Task<bool> task = grid.AdvanceToNextResultAsync(CancellationToken.None);

        // Assert
        Assert.IsTrue(task.IsFaulted, "AdvanceToNextResultAsync must return a faulted Task when disposed.");
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(async () => await task);
    }

    #endregion

    #region Finding #3: WidenHalfVector SIMD 等價與特殊浮點邊界

    /// <summary>
    /// 驗證 WidenHalfVector 在各尾端長度下對照純量 (float)Half 轉換完全等價，且涵蓋 NaN、±Inf、±0 與次正規數（正面測試）。
    /// </summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(19)]
    public void Given_HalfVectorLengths_When_WidenHalfVectorInvoked_Then_MatchesScalarBitExactly(int length)
    {
        // Arrange
        Half[] values = new Half[length];
        for (int i = 0; i < length; i++)
        {
            values[i] = (i % 6) switch
            {
                0 => Half.Zero,
                1 => Half.NegativeZero,
                2 => Half.PositiveInfinity,
                3 => Half.NegativeInfinity,
                4 => Half.Epsilon,
                _ => (Half)(i * 1.25f - 4.5f)
            };
        }
        var halfVec = new SqlVector<Half>(values);

        // Act
        var widened = (SqlVector<float>)s_widenHalfVector.Invoke(null, new object[] { halfVec })!;

        // Assert
        Assert.IsFalse(widened.IsNull);
        ReadOnlySpan<float> actual = widened.Memory.Span;
        Assert.AreEqual(length, actual.Length);
        for (int i = 0; i < length; i++)
        {
            Assert.AreEqual(BitConverter.SingleToInt32Bits((float)values[i]), BitConverter.SingleToInt32Bits(actual[i]));
        }
    }

    /// <summary>
    /// 驗證 SQL NULL 與含 NaN 之 Half 向量經 WidenHalfVector 轉換時保留維度與 NaN 語意（反面/特殊值測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullAndNanHalfVectors_When_WidenHalfVectorInvoked_Then_PreservesNullLengthAndNan()
    {
        // Arrange
        var nullHalf = SqlVector<Half>.CreateNull(5);
        var nanHalf = new SqlVector<Half>(new[] { Half.NaN, (Half)(-3.5f) });

        // Act
        var widenedNull = (SqlVector<float>)s_widenHalfVector.Invoke(null, new object[] { nullHalf })!;
        var widenedNan = (SqlVector<float>)s_widenHalfVector.Invoke(null, new object[] { nanHalf })!;

        // Assert
        Assert.IsTrue(widenedNull.IsNull);
        Assert.AreEqual(5, widenedNull.Length);
        Assert.IsTrue(float.IsNaN(widenedNan.Memory.Span[0]));
        Assert.AreEqual(-3.5f, widenedNan.Memory.Span[1]);
    }

    #endregion

    #region Findings #4 & #5: IN 子句快取大小寫無關與 HashSet 展開

    /// <summary>
    /// 驗證同一 SQL 分別以 @Ids 與 @ids 展開 IN 子句時，ExpandedInSqlKey 應視為相同快取鍵而不新增重複項目（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_DifferentParamCasing_When_ExpandInClauseCalled_Then_ReusesSingleCacheEntry()
    {
        // Arrange
        string sql = $"SELECT 1 WHERE Id IN @C2Case_{Guid.NewGuid():N}";
        string upperParam = sql[(sql.IndexOf('@') + 1)..];
        string lowerParam = upperParam.ToLowerInvariant();
        int[] values = [1, 2, 3];
        var cache = (System.Collections.IDictionary)s_expandedInSqlCacheField.GetValue(null)!;
        int countBefore = cache.Count;
        using var cmd1 = new SqlCommand(sql);
        using var cmd2 = new SqlCommand(sql);

        // Act
        SqlOrmRuntime.ExpandInClause(cmd1, upperParam, values);
        int countAfterFirst = cache.Count;
        SqlOrmRuntime.ExpandInClause(cmd2, lowerParam, values);
        int countAfterSecond = cache.Count;

        // Assert
        Assert.AreEqual(countAfterFirst, countAfterSecond, "Case-only parameter name differences should hit the same ExpandedInSqlKey cache entry.");
        Assert.AreEqual(cmd1.CommandText, cmd2.CommandText);
        Assert.IsTrue(countAfterFirst <= countBefore + 1);
    }

    /// <summary>
    /// 驗證傳入 HashSet&lt;int&gt;（非 IReadOnlyList）展開 IN 子句時，SQL 與參數值正確生成且暖機後快取命中路徑不配置 List（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_HashSetInt_When_ExpandInClauseCalled_Then_ExpandsCorrectlyWithoutTempList()
    {
        // Arrange
        const string sql = "SELECT 1 WHERE A IN @HsIds OR B IN @HsIds";
        var set = new HashSet<int> { 11, 22, 33 };
        using var warmCmd = new SqlCommand(sql);
        SqlOrmRuntime.ExpandInClause(warmCmd, "HsIds", set); // Warm-up SQL cache

        using var cmd = new SqlCommand(sql);
        cmd.Parameters.Add(new SqlParameter("@HsIds_0", SqlDbType.Int));
        cmd.Parameters.Add(new SqlParameter("@HsIds_1", SqlDbType.Int));
        cmd.Parameters.Add(new SqlParameter("@HsIds_2", SqlDbType.Int));
        cmd.Parameters.Clear();
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "HsIds", set);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual("SELECT 1 WHERE A IN (@HsIds_0, @HsIds_1, @HsIds_2) OR B IN (@HsIds_0, @HsIds_1, @HsIds_2)", cmd.CommandText);
        Assert.AreEqual(3, cmd.Parameters.Count);
        Assert.AreEqual(11, cmd.Parameters["@HsIds_0"].Value);
        Assert.AreEqual(22, cmd.Parameters["@HsIds_1"].Value);
        Assert.AreEqual(33, cmd.Parameters["@HsIds_2"].Value);
        Assert.IsTrue(allocated < 1024, $"Expected minimal allocation without intermediate List copy, actual: {allocated} B.");
    }

    /// <summary>
    /// 驗證當 s_inParamNameCache 達 64 筆上限後以不同大小寫重複呼叫 ExpandInClause，SQL 佔位符與綁定參數名稱應保持精確大小寫一致（CS/BIN 定序防護測試）。
    /// </summary>
    [TestMethod]
    public void Given_Over64CachedPrefixesAndMixedCasing_When_ExpandInClauseCalled_Then_SqlPlaceholderMatchesBoundParamCase()
    {
        // Arrange
        var nameCache = (System.Collections.IDictionary)typeof(SqlOrmRuntime)
            .GetField("s_inParamNameCache", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        for (int i = 0; i < 64 && nameCache.Count < 64; i++)
        {
            string fillName = $"Fill_{i}_{Guid.NewGuid():N}";
            // Include @{fillName}_0 in SQL so expansion triggers collision handling and populates s_inParamNameCache without filling s_expandedInSqlCache.
            using var fillCmd = new SqlCommand($"SELECT @{fillName}_0 WHERE X IN @{fillName}");
            SqlOrmRuntime.ExpandInClause(fillCmd, fillName, new[] { 1 });
        }
        Assert.IsTrue(nameCache.Count >= 64, "Expected s_inParamNameCache to reach MaxCachedInPrefixes (64).");

        string sql = $"SELECT 1 WHERE Id IN @MixCase_{Guid.NewGuid():N}";
        string upperParam = sql[(sql.IndexOf('@') + 1)..];
        string lowerParam = upperParam.ToLowerInvariant();
        int[] values = [10, 20];
        using var cmdFirst = new SqlCommand(sql);
        SqlOrmRuntime.ExpandInClause(cmdFirst, upperParam, values);
        using var cmdSecond = new SqlCommand(sql);

        // Act
        SqlOrmRuntime.ExpandInClause(cmdSecond, lowerParam, values);

        // Assert
        Assert.AreEqual(cmdFirst.CommandText, cmdSecond.CommandText);
        Assert.AreEqual(2, cmdSecond.Parameters.Count);
        StringAssert.Contains(cmdSecond.CommandText, cmdSecond.Parameters[0].ParameterName);
        StringAssert.Contains(cmdSecond.CommandText, cmdSecond.Parameters[1].ParameterName);
        Assert.AreEqual(cmdFirst.Parameters[0].ParameterName, cmdSecond.Parameters[0].ParameterName);
        Assert.AreEqual(cmdFirst.Parameters[1].ParameterName, cmdSecond.Parameters[1].ParameterName);
    }

    #endregion

    #region Finding #7: ReusableMemoryStream.Seek 溢位防護與零配置 Seek

    /// <summary>
    /// 驗證 ReusableMemoryStream.Seek 遭遇 Current/End 正向溢位偏移時應拋出 IOException 而非靜默回捲（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_PositiveOverflowOffset_When_ReusableMemoryStreamSeek_Then_ThrowsIOException()
    {
        // Arrange
        var reader = SqlUdtReusableCodecs.RentReader([1, 2, 3, 4]);
        try
        {
            reader.BaseStream.Position = 2;

            // Act
            Action actCurrent = () => reader.BaseStream.Seek(long.MaxValue, SeekOrigin.Current);

            // Assert
            Assert.ThrowsException<IOException>(actCurrent);
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnReader(reader);
        }
    }

    /// <summary>
    /// 驗證 ReusableMemoryStream.Seek 遭遇 End 正向溢位偏移時應拋出 IOException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_EndOverflowOffset_When_ReusableMemoryStreamSeek_Then_ThrowsIOException()
    {
        // Arrange
        var reader = SqlUdtReusableCodecs.RentReader([1, 2, 3, 4]);
        try
        {
            // Act
            Action actEnd = () => reader.BaseStream.Seek(long.MaxValue, SeekOrigin.End);

            // Assert
            Assert.ThrowsException<IOException>(actEnd);
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnReader(reader);
        }
    }

    /// <summary>
    /// 驗證 ReusableMemoryStream.Seek 於合法範圍內達成 0 B 配置（正面零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidSeekOffset_When_ReusableMemoryStreamSeekAfterWarmup_Then_ZeroAllocation()
    {
        // Arrange
        var reader = SqlUdtReusableCodecs.RentReader([1, 2, 3, 4, 5, 6, 7, 8]);
        try
        {
            Stream s = reader.BaseStream;
            _ = s.Seek(2, SeekOrigin.Begin); // Warm-up
            _ = s.Seek(3, SeekOrigin.Current);
            _ = s.Seek(-2, SeekOrigin.End);
            long before = GC.GetAllocatedBytesForCurrentThread();

            // Act
            long pos = s.Seek(1, SeekOrigin.Begin);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // Assert
            Assert.AreEqual(1L, pos);
            Assert.AreEqual(0L, allocated, "ReusableMemoryStream.Seek must allocate 0 B after warm-up.");
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnReader(reader);
        }
    }

    #endregion
}
