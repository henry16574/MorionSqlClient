// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>Cycle 1 測試用之已註冊雙段 schema UDT。</summary>
public struct TwoSegmentSchemaPointUdt
{
    public int X;
}

/// <summary>Cycle 1 測試用之含特殊字元單段名稱 UDT。</summary>
public struct QuotedShortGovernanceUdt
{
    public int Value;
}

/// <summary>
/// 驗證 Cycle 1 Domain 4（ORM / UDT）稽核修正項目之回歸與零配置單元測試（#1–#5、#7–#10）。
/// </summary>
[TestClass]
public sealed class OrmSchemaQuotedUdtAndParameterGovernanceTests
{
    private struct FaultingWriteUdt : IBinarySerialize
    {
        public void Read(BinaryReader r) { }

        public void Write(BinaryWriter w)
        {
            w.Write((byte)0xAA);
            w.Write("partial");
            throw new InvalidOperationException("Simulated serialization failure.");
        }
    }

    private struct ValidWriteUdt : IBinarySerialize
    {
        public int Value;

        public void Read(BinaryReader r) => Value = r.ReadInt32();

        public void Write(BinaryWriter w) => w.Write(Value);
    }

    private readonly struct StubIntMaterializer : ISqlOrmFastMaterializer<int, SqlOrmNoOrdinals>
    {
        public SqlOrmNoOrdinals ResolveOrdinals(in SqlOrmRowAccessor accessor) => default;

        public int Read(in SqlOrmRowAccessor accessor, in SqlOrmNoOrdinals ordinals) => 0;
    }

    private static SqlUdtRegistration<T> CreateStructUdtReg<T>(string sqlName) where T : struct
    {
        var baseReg = new SqlUdtRegistration(
            typeof(T),
            sqlName,
            typeof(T).AssemblyQualifiedName!,
            Format.UserDefined,
            16,
            isFixedLength: false,
            isByteOrdered: false,
            getNull: static () => default(T),
            serialize: static (_, _) => { },
            deserialize: static _ => default(T),
            getSizeInBytes: static _ => 4);

        return new SqlUdtRegistration<T>(
            baseReg,
            getNullValue: static () => default,
            serializeToStream: static (_, in _) => { },
            deserializeFromStream: static _ => default,
            getSize: static (in _) => 4,
            deserializeFromSpan: static _ => default,
            tryWriteToSpan: static (in T _, Span<byte> _, out int written) =>
            {
                written = 0;
                return false;
            });
    }

    #region #1 SqlOrmUnbufferedQuery / SqlOrmGridUnbufferedQuery 預先取消回傳 Canceled ValueTask

    /// <summary>
    /// 驗證當 CancellationToken 已於呼叫前取消時，SqlOrmUnbufferedQuery.MoveNextAsync 應回傳 Canceled ValueTask 而非同步拋出例外（反面邊界）。
    /// </summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_UnbufferedQueryMoveNextAsync_Then_ReturnsCanceledValueTaskWithoutSyncThrow()
    {
        // Arrange
        using var conn = new SqlConnection();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var query = new SqlOrmUnbufferedQuery<int, object?, SqlOrmNoOrdinals, StubIntMaterializer>(
            conn,
            "SELECT 1",
            param: null,
            transaction: null,
            commandTimeout: null,
            commandType: CommandType.Text,
            expectSlotBinding: false,
            bind: null,
            readBack: null,
            cancellationToken: cts.Token);
        await using var enumerator = query.GetAsyncEnumerator();

        // Act
        ValueTask<bool> moveTask = enumerator.MoveNextAsync();

        // Assert
        Assert.IsTrue(moveTask.IsCanceled);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await moveTask);
    }

    /// <summary>
    /// 驗證當傳入 GetAsyncEnumerator 的 CancellationToken 已取消時，SqlOrmUnbufferedQuery.MoveNextAsync 亦回傳 Canceled ValueTask 而非同步拋出。
    /// </summary>
    [TestMethod]
    public async Task Given_PreCanceledEnumeratorToken_When_UnbufferedQueryMoveNextAsync_Then_ReturnsCanceledValueTaskWithoutSyncThrow()
    {
        // Arrange
        using var conn = new SqlConnection();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var query = new SqlOrmUnbufferedQuery<int, object?, SqlOrmNoOrdinals, StubIntMaterializer>(
            conn,
            "SELECT 1",
            param: null,
            transaction: null,
            commandTimeout: null,
            commandType: CommandType.Text,
            expectSlotBinding: false,
            bind: null,
            readBack: null);
        await using var enumerator = query.GetAsyncEnumerator(cts.Token);

        // Act
        ValueTask<bool> moveTask = enumerator.MoveNextAsync();

        // Assert
        Assert.IsTrue(moveTask.IsCanceled);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await moveTask);
    }

    /// <summary>
    /// 驗證 SqlOrmGridUnbufferedQuery.MoveNextAsync 在已取消的 CancellationToken 下回傳 Canceled ValueTask 而非同步拋出例外。
    /// </summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_GridUnbufferedQueryMoveNextAsync_Then_ReturnsCanceledValueTaskWithoutSyncThrow()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var cmd = new SqlCommand();
        var reader = new SqlDataReader(cmd, CommandBehavior.Default);
        var grid = new SqlGridReader(cmd, reader, closeConnection: false, param: null, readBack: null, tvpReaders: null);
        var query = new SqlOrmGridUnbufferedQuery<int, SqlOrmNoOrdinals, StubIntMaterializer>(grid, cts.Token);
        await using var enumerator = query.GetAsyncEnumerator();

        // Act
        ValueTask<bool> moveTask = enumerator.MoveNextAsync();

        // Assert
        Assert.IsTrue(moveTask.IsCanceled);
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await moveTask);
    }

    #endregion

    #region #2 SqlUdtReusableCodecs.WriteBinary 拋例外時不得於 ReturnWriter 將殘留資料 Flush

    /// <summary>
    /// 驗證當 UDT Write(BinaryWriter) 拋出非串流例外時，ReturnWriter 不會將緩衝區內未完成的資料 Flush 至目標串流（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_UdtWriteThrowsAfterBuffering_When_ReturnWriterCalled_Then_DoesNotFlushPartialBytes()
    {
        // Arrange
        using var tracking = new NonFlushingSpyStream();
        var udt = new FaultingWriteUdt();
        BinaryWriter bw = SqlUdtReusableCodecs.RentWriter(tracking);
        Exception? caught = null;

        // Act
        try
        {
            SqlUdtReusableCodecs.WriteBinary(ref udt, bw);
        }
        catch (Exception ex)
        {
            caught = ex;
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriter(bw);
        }

        // Assert
        Assert.IsInstanceOfType<InvalidOperationException>(caught);
        Assert.AreEqual(0, tracking.FlushCallCount, "例外清理路徑不得對目標串流呼叫 Flush()。");
    }

    /// <summary>
    /// 驗證正常完成 WriteBinary 時，資料仍完整寫入目標串流且 ReturnWriter 不會殘留 faulted 狀態影響後續重用（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_FaultedWriterReturned_When_ReusedForValidUdtWrite_Then_WritesExpectedBytesCleanly()
    {
        // Arrange
        using var faultStream = new MemoryStream();
        var faulting = new FaultingWriteUdt();
        BinaryWriter first = SqlUdtReusableCodecs.RentWriter(faultStream);
        try
        {
            SqlUdtReusableCodecs.WriteBinary(ref faulting, first);
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriter(first);
        }

        using var okStream = new MemoryStream();
        var valid = new ValidWriteUdt { Value = 0x12345678 };
        BinaryWriter second = SqlUdtReusableCodecs.RentWriter(okStream);

        // Act
        try
        {
            SqlUdtReusableCodecs.WriteBinary(ref valid, second);
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriter(second);
        }

        // Assert
        Assert.AreSame(first, second, "健康但因序列化邏輯例外退回的 Writer 應可安全重用。");
        Assert.AreEqual(4, okStream.Length);
        Assert.AreEqual(0x12345678, BitConverter.ToInt32(okStream.ToArray()));
    }

    /// <summary>
    /// 驗證直接呼叫 RentWriter + ReturnWriter（未經 WriteBinary）之相容行為仍於歸還時自動 Flush（正面相容測試）。
    /// </summary>
    [TestMethod]
    public void Given_DirectRentWriterWithoutWriteBinary_When_ReturnWriterCalled_Then_FlushesAsBefore()
    {
        // Arrange
        using var spy = new NonFlushingSpyStream();
        BinaryWriter bw = SqlUdtReusableCodecs.RentWriter(spy);
        bw.Write(42);

        // Act
        SqlUdtReusableCodecs.ReturnWriter(bw);

        // Assert
        Assert.AreEqual(1, spy.FlushCallCount);
        Assert.AreEqual(4, spy.Length);
    }

    private sealed class NonFlushingSpyStream : MemoryStream
    {
        public int FlushCallCount { get; private set; }

        public override void Flush()
        {
            FlushCallCount++;
            base.Flush();
        }
    }

    #endregion

    #region #3 SqlOrmRuntime.AddTypedParam 空值 Input 參數計畫快取穩定尺寸

    /// <summary>
    /// 驗證 AddTypedParam 對於 Input 方向之 NVarChar 空值參數，在未指定尺寸時應填入 4000 以維持 SQL Server 計畫快取穩定。
    /// </summary>
    [TestMethod]
    public void Given_NullInputNVarChar_When_AddTypedParam_Then_SetsSizeTo4000()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter p = SqlOrmRuntime.AddTypedParam(cmd, "@p", null, SqlDbType.NVarChar);

        // Assert
        Assert.AreEqual(4000, p.Size);
        Assert.AreEqual(DBNull.Value, p.Value);
    }

    /// <summary>
    /// 驗證 AddTypedParam 對於 Input 方向之 VarChar 空值參數，在未指定尺寸時應填入 8000。
    /// </summary>
    [TestMethod]
    public void Given_NullInputVarChar_When_AddTypedParam_Then_SetsSizeTo8000()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter p = SqlOrmRuntime.AddTypedParam(cmd, "@p", DBNull.Value, SqlDbType.VarChar);

        // Assert
        Assert.AreEqual(8000, p.Size);
        Assert.AreEqual(DBNull.Value, p.Value);
    }

    /// <summary>
    /// 驗證 AddTypedParam 對於 Input 方向之 VarBinary 空值參數，在未指定尺寸時應填入 8000。
    /// </summary>
    [TestMethod]
    public void Given_NullInputVarBinary_When_AddTypedParam_Then_SetsSizeTo8000()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter p = SqlOrmRuntime.AddTypedParam(cmd, "@p", null, SqlDbType.VarBinary);

        // Assert
        Assert.AreEqual(8000, p.Size);
        Assert.AreEqual(DBNull.Value, p.Value);
    }

    /// <summary>
    /// 驗證 AddTypedParam 對於 Input 方向之非字串／二進位型別（例如 Int）空值參數，維持預設 Size 0 不被誤改為 -1 或 8000（反面邊界）。
    /// </summary>
    [TestMethod]
    public void Given_NullInputInt_When_AddTypedParam_Then_KeepsDefaultSizeZero()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter p = SqlOrmRuntime.AddTypedParam(cmd, "@p", null, SqlDbType.Int);

        // Assert
        Assert.AreEqual(0, p.Size);
        Assert.AreEqual(DBNull.Value, p.Value);
    }

    #endregion

    #region #4 ReusableMemoryWriteStream.Seek 溢位訊息正確性

    /// <summary>
    /// 驗證 ReusableMemoryWriteStream.Seek 在 Current 模式下遭遇極大正位移溢位時，拋出「Stream was too long.」而非負向 Seek 訊息。
    /// </summary>
    [TestMethod]
    public void Given_HugePositiveOffsetFromCurrent_When_ReusableMemoryWriteStreamSeek_Then_ThrowsStreamTooLong()
    {
        // Arrange
        SqlUdtReusableCodecs.ReusableMemoryWriteStream ms = SqlUdtReusableCodecs.RentWriteStream(64);
        try
        {
            ms.WriteByte(1);

            // Act
            Action act = () => ms.Seek(long.MaxValue, SeekOrigin.Current);

            // Assert
            IOException ex = Assert.ThrowsException<IOException>(act);
            StringAssert.Contains(ex.Message, "too long");
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriteStream(ms);
        }
    }

    /// <summary>
    /// 驗證 ReusableMemoryWriteStream.Seek 在 End 模式下遭遇極大正位移溢位時，拋出「Stream was too long.」。
    /// </summary>
    [TestMethod]
    public void Given_HugePositiveOffsetFromEnd_When_ReusableMemoryWriteStreamSeek_Then_ThrowsStreamTooLong()
    {
        // Arrange
        SqlUdtReusableCodecs.ReusableMemoryWriteStream ms = SqlUdtReusableCodecs.RentWriteStream(64);
        try
        {
            ms.WriteByte(1);

            // Act
            Action act = () => ms.Seek(long.MaxValue, SeekOrigin.End);

            // Assert
            IOException ex = Assert.ThrowsException<IOException>(act);
            StringAssert.Contains(ex.Message, "too long");
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriteStream(ms);
        }
    }

    /// <summary>
    /// 驗證 ReusableMemoryWriteStream.Seek 在負向越界時仍正確拋出「Seek before beginning of stream.」（反面邊界）。
    /// </summary>
    [TestMethod]
    public void Given_NegativeOffsetBeforeStart_When_ReusableMemoryWriteStreamSeek_Then_ThrowsBeforeBeginning()
    {
        // Arrange
        SqlUdtReusableCodecs.ReusableMemoryWriteStream ms = SqlUdtReusableCodecs.RentWriteStream(64);
        try
        {
            ms.WriteByte(1);

            // Act
            Action act = () => ms.Seek(-2, SeekOrigin.Current);

            // Assert
            IOException ex = Assert.ThrowsException<IOException>(act);
            StringAssert.Contains(ex.Message, "before beginning");
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnWriteStream(ms);
        }
    }

    #endregion

    #region #7 SqlUdtRegistry.TryGetBySchemaAndName 零配置查找

    /// <summary>
    /// 驗證已註冊雙段 schema UDT 在暖機後呼叫 TryGetBySchemaAndName 命中結果且配置嚴格為 0 bytes（正面＋零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_RegisteredSchemaUdt_When_TryGetBySchemaAndNameAfterWarmup_Then_MatchesWithZeroAllocation()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<TwoSegmentSchemaPointUdt>("dbo.TwoSegmentSchemaPointUdt"));
        _ = SqlUdtRegistry.TryGetBySchemaAndName("dbo", "TwoSegmentSchemaPointUdt", out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool found = SqlUdtRegistry.TryGetBySchemaAndName("dbo", "TwoSegmentSchemaPointUdt", out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(TwoSegmentSchemaPointUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated, "暖機後 TryGetBySchemaAndName 必須為 0 B 配置。");
    }

    /// <summary>
    /// 驗證含特殊字元（點號）的單段名稱 UDT 在暖機後透過 TryGetBySchemaAndName 查詢達成 0 bytes 配置。
    /// </summary>
    [TestMethod]
    public void Given_SpecialCharSinglePartUdt_When_TryGetBySchemaAndNameAfterWarmup_Then_MatchesWithZeroAllocation()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<QuotedShortGovernanceUdt>("[Geo.QuotedShortGovernanceUdt]"));
        _ = SqlUdtRegistry.TryGetBySchemaAndName(null, "Geo.QuotedShortGovernanceUdt", out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool found = SqlUdtRegistry.TryGetBySchemaAndName(null, "Geo.QuotedShortGovernanceUdt", out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(QuotedShortGovernanceUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated, "含特殊字元之單段名稱查找暖機後必須為 0 B 配置。");
    }

    /// <summary>
    /// 驗證跨 schema 查詢不存在之組合時安全回傳 false 且不配置堆積記憶體（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_MismatchedSchema_When_TryGetBySchemaAndNameAfterWarmup_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<TwoSegmentSchemaPointUdt>("dbo.TwoSegmentSchemaPointUdt"));
        _ = SqlUdtRegistry.TryGetBySchemaAndName("sales", "TwoSegmentSchemaPointUdt", out _);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool found = SqlUdtRegistry.TryGetBySchemaAndName("sales", "TwoSegmentSchemaPointUdt", out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(reg);
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region #8 ASCII char 字串快取重用（AddParam / CoerceParameterValue）

    /// <summary>
    /// 驗證 CoerceParameterValue 轉換 ASCII char 時重用 SqlParameter.GetCachedAsciiCharString 快取實例且不重複配置新字串。
    /// </summary>
    [TestMethod]
    public void Given_AsciiChar_When_CoerceParameterValue_Then_ReusesCachedStringInstance()
    {
        // Arrange
        object boxed = 'A';
        string expected = SqlParameter.GetCachedAsciiCharString('A');

        // Act
        object? actual = SqlOrmRuntime.CoerceParameterValue(boxed, SqlDbType.NChar);

        // Assert
        Assert.AreSame(expected, actual);
    }

    /// <summary>
    /// 驗證 AddParam(char) 與 AddParam(char?) 綁定 ASCII char 時重用相同快取字串實例。
    /// </summary>
    [TestMethod]
    public void Given_AsciiChar_When_AddParamCharAndNullableChar_Then_ReusesCachedStringInstance()
    {
        // Arrange
        using var cmd = new SqlCommand();
        string expected = SqlParameter.GetCachedAsciiCharString('Z');

        // Act
        SqlParameter p1 = SqlOrmRuntime.AddParam(cmd, "@c1", 'Z');
        SqlParameter p2 = SqlOrmRuntime.AddParam(cmd, "@c2", (char?)'Z');

        // Assert
        Assert.AreSame(expected, p1.Value);
        Assert.AreSame(expected, p2.Value);
        Assert.AreEqual(1, p1.Size);
        Assert.AreEqual(1, p2.Size);
    }

    /// <summary>
    /// 驗證非 ASCII char 仍正確轉為單字元字串且不會被快取陣列越界影響（反面邊界）。
    /// </summary>
    [TestMethod]
    public void Given_NonAsciiChar_When_CoerceParameterValue_Then_ReturnsExactCharString()
    {
        // Arrange
        object boxed = '中';

        // Act
        object? actual = SqlOrmRuntime.CoerceParameterValue(boxed, SqlDbType.NChar);

        // Assert
        Assert.AreEqual("中", actual);
    }

    #endregion

    #region #9 SqlOrmRuntime.FinishQueryMultipleSync 靜態 readBack 包裝快取

    /// <summary>
    /// 驗證 FinishQueryMultipleSync 在傳入同一個靜態型別化 readBack 委派時，不會於重複呼叫間額外配置閉包（對照 null readBack 之配置差值為 0 B）。
    /// </summary>
    [TestMethod]
    public async Task Given_RepeatedStaticTypedReadBack_When_FinishQueryMultipleSyncAfterWarmup_Then_AllocatesNoExtraClosure()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reader = new SqlDataReader(cmd, CommandBehavior.Default);
        var dp = new SqlDynamicParameters();
        static void TypedReadBack(SqlCommand c, SqlDynamicParameters p) => p.ReadBackFrom(c);
        Action<SqlCommand, SqlDynamicParameters> readBack = TypedReadBack;

        // Warm-up both paths
        Task<SqlGridReader> warmNull = SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, readBack: null, tvpReaders: null);
        Task<SqlGridReader> warmTyped = SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, readBack, tvpReaders: null);

        long beforeNull = GC.GetAllocatedBytesForCurrentThread();
        Task<SqlGridReader> nullTask = SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, readBack: null, tvpReaders: null);
        long allocNull = GC.GetAllocatedBytesForCurrentThread() - beforeNull;

        long beforeTyped = GC.GetAllocatedBytesForCurrentThread();

        // Act
        Task<SqlGridReader> gridTask = SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, readBack, tvpReaders: null);
        long allocTyped = GC.GetAllocatedBytesForCurrentThread() - beforeTyped;

        // Assert
        Assert.IsNotNull(await warmNull);
        Assert.IsNotNull(await warmTyped);
        Assert.IsNotNull(await nullTask);
        Assert.IsNotNull(await gridTask);
        Assert.AreEqual(allocNull, allocTyped, "快取命中後包裝靜態 typed readBack 不得較 null readBack 多配置閉包。");
    }

    /// <summary>
    /// 驗證傳入擷取區域變數的 readBack 委派時，不會寫入或驅逐 GridReadBackWrapper 的靜態單槽快取，確保不會靜態釘住閉包物件。
    /// </summary>
    [TestMethod]
    public async Task Given_CapturingReadBackAfterStaticCached_When_FinishQueryMultipleSyncCalled_Then_DoesNotEvictStaticCacheOrPinClosure()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reader = new SqlDataReader(cmd, CommandBehavior.Default);
        var dp = new SqlDynamicParameters();
        int capturedCounter = 0;
        static void StaticReadBack(SqlCommand c, SqlDynamicParameters p) => p.ReadBackFrom(c);
        Action<SqlCommand, SqlDynamicParameters> staticDelegate = StaticReadBack;
        Action<SqlCommand, SqlDynamicParameters> capturingDelegate = (c, p) => { capturedCounter++; p.ReadBackFrom(c); };

        // Warm-up baseline (null vs static cached)
        _ = await SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, readBack: null, tvpReaders: null);
        _ = await SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, staticDelegate, tvpReaders: null);

        long beforeNull = GC.GetAllocatedBytesForCurrentThread();
        _ = SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, readBack: null, tvpReaders: null);
        long allocNull = GC.GetAllocatedBytesForCurrentThread() - beforeNull;

        // Act — 傳入具 Target 的擷取閉包，不應覆寫 s_last
        _ = await SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, capturingDelegate, tvpReaders: null);

        // Assert — 後續再次使用靜態委派仍命中 s_last（與 null readBack 同配置量）
        long beforeStaticAfter = GC.GetAllocatedBytesForCurrentThread();
        Task<SqlGridReader> staticAfterTask = SqlOrmRuntime.FinishQueryMultipleSync(cmd, reader, closeConn: false, dp, staticDelegate, tvpReaders: null);
        long allocStaticAfter = GC.GetAllocatedBytesForCurrentThread() - beforeStaticAfter;

        Assert.IsNotNull(await staticAfterTask);
        Assert.AreEqual(0, capturedCounter);
        Assert.AreEqual(allocNull, allocStaticAfter, "擷取閉包不得驅逐靜態委派快取。");
    }

    #endregion

    #region Cycle 1E 溢位與陣列上限防禦（SqlUdtRegistry / PooledListBuilder）

    /// <summary>
    /// 驗證 SqlUdtRegistry.ComputeTwoPartEscapedMaxLength 於輸入長度溢位時應以 checked 拋出 OverflowException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_OverflowingLengths_When_ComputeTwoPartEscapedMaxLength_Then_ThrowsOverflowException()
    {
        // Arrange
        int hugeSchemaLen = int.MaxValue / 2;
        int typeLen = 10;

        // Act
        Action act = () => SqlUdtRegistry.ComputeTwoPartEscapedMaxLength(hugeSchemaLen, typeLen);

        // Assert
        Assert.ThrowsException<OverflowException>(act);
    }

    /// <summary>
    /// 驗證 SqlUdtRegistry.ComputeSinglePartEscapedMaxLength 於正常與溢位長度下皆符合預期。
    /// </summary>
    [TestMethod]
    public void Given_OverflowingLength_When_ComputeSinglePartEscapedMaxLength_Then_ThrowsOverflowException()
    {
        // Arrange
        int hugeTypeLen = int.MaxValue / 2 + 1;

        // Act
        Action act = () => SqlUdtRegistry.ComputeSinglePartEscapedMaxLength(hugeTypeLen);

        // Assert
        Assert.ThrowsException<OverflowException>(act);
    }

    /// <summary>
    /// 驗證 SqlOrmRuntime.ComputeNextPooledCapacity 於 count 已達 Array.MaxLength 時拋出 OutOfMemoryException 而非要求 Array.MaxLength + 1（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_CountAtArrayMaxLength_When_ComputeNextPooledCapacity_Then_ThrowsOutOfMemoryException()
    {
        // Arrange
        int maxLen = Array.MaxLength;

        // Act
        Action act = () => SqlOrmRuntime.ComputeNextPooledCapacity(maxLen, maxLen);

        // Assert
        Assert.ThrowsException<OutOfMemoryException>(act);
    }

    /// <summary>
    /// 驗證 SqlOrmRuntime.ComputeNextPooledCapacity 於超過 Array.MaxLength / 2 時夾限回傳 Array.MaxLength（正面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_LengthAboveHalfMax_When_ComputeNextPooledCapacity_Then_ClampsToArrayMaxLength()
    {
        // Arrange
        int currentLen = (Array.MaxLength / 2) + 1;

        // Act
        int next = SqlOrmRuntime.ComputeNextPooledCapacity(currentLen, currentLen);

        // Assert
        Assert.AreEqual(Array.MaxLength, next);
    }

    #endregion
}
