// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Data;
using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// Domain 2（TDS Parser / DataReader / SqlSequential* / EnvChange / TdsValueSetter）Cycle 2 審計修正回歸與零配置測試。
/// </summary>
[TestClass]
public sealed class TdsSequentialReaderEnvChangeAndValueSetterTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_innerConnection")]
    private static extern ref Microsoft.Data.ProviderBase.DbConnectionInternal? GetInnerConnection(SqlConnection connection);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_CachedContexts")]
    private static extern void SetCachedContexts(SqlConnectionInternal internalConnection, CachedContexts value);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_connection")]
    private static extern ref SqlConnection? GetReaderConnection(SqlDataReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_data")]
    private static extern ref SqlBuffer[]? GetReaderData(SqlDataReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_disposalTokenSource")]
    private static extern ref CancellationTokenSource GetStreamDisposalCts(SqlSequentialStream stream);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_disposalTokenSource")]
    private static extern ref CancellationTokenSource GetTextReaderDisposalCts(SqlSequentialTextReader textReader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_currentTask")]
    private static extern ref Task? GetStreamCurrentTask(SqlSequentialStream stream);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_currentTask")]
    private static extern ref Task? GetTextReaderCurrentTask(SqlSequentialTextReader textReader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_metaData")]
    private static extern ref TdsColumnMetadataToken? GetReaderMetaData(SqlDataReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_stateObj")]
    private static extern ref TdsParserStateObject? GetReaderStateObj(SqlDataReader reader);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WillHaveEnoughData")]
    private static extern bool CallWillHaveEnoughData(SqlDataReader reader, int targetColumn, bool headerOnly);

    private static (SqlDataReader Reader, SqlConnectionInternal InternalConn, SqlBuffer[] Buffers) CreateReaderWithPooledBuffers()
    {
        var internalConn = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var cachedContexts = new CachedContexts();
        SetCachedContexts(internalConn, cachedContexts);

        var conn = new SqlConnection();
        GetInnerConnection(conn) = internalConn;

        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        var buffers = new[] { new SqlBuffer(), new SqlBuffer() };
        buffers[0].Int32 = 42;
        GetReaderConnection(reader) = conn;
        GetReaderData(reader) = buffers;
        return (reader, internalConn, buffers);
    }

    #region #1 SqlDataReader.ResetForInternalReuse 歸還 _data 至緩衝池

    /// <summary>
    /// 測試 ResetForInternalReuse(null, Default) 在清除 _connection 前會將已配置的 SqlBuffer[] 清零並歸還至 CachedContexts（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_ReaderWithDataAndConnection_When_ResetForInternalReuseWithNullCommand_Then_ClearsAndPoolsDataBuffers()
    {
        // Arrange
        (SqlDataReader reader, SqlConnectionInternal internalConn, SqlBuffer[] originalBuffers) = CreateReaderWithPooledBuffers();

        // Act
        reader.ResetForInternalReuse(command: null, CommandBehavior.Default);

        // Assert
        Assert.IsNull(GetReaderData(reader));
        Assert.IsNull(GetReaderConnection(reader));
        SqlBuffer[]? recycled = internalConn.CachedContexts.TakeDataReaderBuffers(originalBuffers.Length);
        Assert.AreSame(originalBuffers, recycled);
        Assert.IsTrue(recycled![0].IsEmpty);
    }

    /// <summary>
    /// 測試在已暖機條件下對無 _data 的 SqlDataReader 重複呼叫 ResetForInternalReuse 保持零配置（熱路徑 0L 測試）。
    /// </summary>
    [TestMethod]
    public void Given_WarmedReaderWithoutData_When_ResetForInternalReuseCalled_Then_AllocatesZeroBytes()
    {
        // Arrange
        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        reader.ResetForInternalReuse(command: null, CommandBehavior.Default);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        reader.ResetForInternalReuse(command: null, CommandBehavior.Default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region #2 SqlSequentialStream / SqlSequentialTextReader ReadAsync 與 Dispose 競爭

    /// <summary>
    /// 測試當 SqlSequentialStream 的 _disposalTokenSource 已被 Dispose 時，ReadAsync 回傳錯誤 Task 而非同步拋出 ObjectDisposedException（回歸測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_DisposedDisposalTokenSource_When_SqlSequentialStreamReadAsyncCalled_Then_ReturnsFaultedTaskAndClearsCurrentTask()
    {
        // Arrange
        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        var stream = new SqlSequentialStream(reader, columnIndex: 0);
        GetStreamDisposalCts(stream).Dispose();
        byte[] buffer = new byte[16];

        // Act
        Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
        Func<Task> awaitRead = async () => await readTask.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(awaitRead);
        Assert.IsNull(GetStreamCurrentTask(stream));
    }

    /// <summary>
    /// 測試當 SqlSequentialTextReader 的 _disposalTokenSource 已被 Dispose 時，ReadAsync 回傳錯誤 Task 而非同步拋出 ObjectDisposedException（回歸測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_DisposedDisposalTokenSource_When_SqlSequentialTextReaderReadAsyncCalled_Then_ReturnsFaultedTaskAndClearsCurrentTask()
    {
        // Arrange
        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        var textReader = new SqlSequentialTextReader(reader, columnIndex: 0, System.Text.Encoding.Unicode);
        GetTextReaderDisposalCts(textReader).Dispose();
        char[] buffer = new char[16];

        // Act
        Task<int> readTask = textReader.ReadAsync(buffer, 0, buffer.Length);
        Func<Task> awaitRead = async () => await readTask.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(awaitRead);
        Assert.IsNull(GetTextReaderCurrentTask(textReader));
    }

    /// <summary>
    /// 測試當 SqlSequentialStream 已有讀取操作執行中時，ReadAsync 應回傳 AsyncOperationPending 之錯誤 Task（反面測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingOperation_When_SqlSequentialStreamReadAsyncCalled_Then_ReturnsFaultedInvalidOperationTask()
    {
        // Arrange
        var reader = new SqlDataReader(command: null, CommandBehavior.Default);
        using var stream = new SqlSequentialStream(reader, columnIndex: 0);
        GetStreamCurrentTask(stream) = Task.CompletedTask;
        byte[] buffer = new byte[8];

        // Act
        Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
        Func<Task> awaitRead = async () => await readTask.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(awaitRead);
    }

    #endregion

    #region #3 TdsParserStateObject.ComputeGrownPartialPacketLength 上限夾緊

    /// <summary>
    /// 測試 ComputeGrownPartialPacketLength 在超過 Array.MaxLength/2 時會夾緊至 Array.MaxLength 而非 int.MaxValue（正面與邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_CurrentLengthAboveHalfMaxArray_When_ComputeGrownPartialPacketLengthCalled_Then_ClampsToArrayMaxLength()
    {
        // Arrange
        int currentLength = (Array.MaxLength / 2) + 10;
        int requiredLength = currentLength + 1024;

        // Act
        int grown = TdsParserStateObject.ComputeGrownPartialPacketLength(currentLength, requiredLength);

        // Assert
        Assert.AreEqual(Array.MaxLength, grown);
    }

    /// <summary>
    /// 測試 ComputeGrownPartialPacketLength 在 requiredLength 超過 Array.MaxLength 時拋出 OutOfMemoryException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_RequiredLengthAboveArrayMaxLength_When_ComputeGrownPartialPacketLengthCalled_Then_ThrowsOutOfMemoryException()
    {
        // Arrange
        int currentLength = 1024;
        int requiredLength = Array.MaxLength + 1;

        // Act
        Action act = () => TdsParserStateObject.ComputeGrownPartialPacketLength(currentLength, requiredLength);

        // Assert
        Assert.ThrowsException<OutOfMemoryException>(act);
    }

    #endregion

    #region #4 SqlDataReader.WaitWithoutAllocatingHandle 免核心控制代碼等待

    /// <summary>
    /// 測試 WaitWithoutAllocatingHandle 等候已失敗 Task 時維持僅等待語意，不向外拋出例外（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_FaultedTask_When_WaitWithoutAllocatingHandleCalled_Then_SwallowsTaskExceptionAndCompletes()
    {
        // Arrange
        Task faulted = Task.FromException(new InvalidOperationException("boom"));

        // Act
        Exception? recorded = RecordException(() => SqlDataReader.WaitWithoutAllocatingHandle(faulted));

        // Assert
        Assert.IsNull(recorded);
        Assert.IsTrue(faulted.IsFaulted);
    }

    /// <summary>
    /// 測試 WaitWithoutAllocatingHandle 等候已完成 Task 時保持零配置（熱路徑 0L 測試）。
    /// </summary>
    [TestMethod]
    public void Given_CompletedTask_When_WaitWithoutAllocatingHandleCalled_Then_AllocatesZeroBytes()
    {
        // Arrange
        Task completed = Task.CompletedTask;
        SqlDataReader.WaitWithoutAllocatingHandle(completed);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        SqlDataReader.WaitWithoutAllocatingHandle(completed);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    #endregion

    #region #7 MaxPooledPlpCharBufferLength 池化門檻驗證

    /// <summary>
    /// 測試 TryReadPlpUnicodeChars 之池化門檻已下修至 ArrayPool 實際上限 1M chars（2 MiB）（邊界驗證）。
    /// </summary>
    [TestMethod]
    public void Given_MaxPooledPlpCharBufferLength_When_CheckedAgainstArrayPoolLimit_Then_IsOneMillionChars()
    {
        // Arrange
        const int expected = 1 << 20;

        // Act
        int actual = TdsParser.MaxPooledPlpCharBufferLength;

        // Assert
        Assert.AreEqual(expected, actual);
    }

    #endregion

    #region #8 TdsValueSetter.EnsureSqlVariantAnsiLength 邊界防護

    /// <summary>
    /// 測試 EnsureSqlVariantAnsiLength 對合法上限（8000 bytes）不拋出例外（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidVariantAnsiByteLength_When_EnsureSqlVariantAnsiLengthCalled_Then_DoesNotThrow()
    {
        // Arrange
        int validLength = TdsEnums.TYPE_SIZE_LIMIT;

        // Act
        Exception? recorded = RecordException(() => TdsValueSetter.EnsureSqlVariantAnsiLength(validLength));

        // Assert
        Assert.IsNull(recorded);
    }

    /// <summary>
    /// 測試 EnsureSqlVariantAnsiLength 對超過 8000 bytes 之多位元組展開長度拋出 ArgumentException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_OversizedVariantAnsiByteLength_When_EnsureSqlVariantAnsiLengthCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        int oversized = TdsEnums.TYPE_SIZE_LIMIT + 1;

        // Act
        Action act = () => TdsValueSetter.EnsureSqlVariantAnsiLength(oversized);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    #endregion

    #region #9 TdsParser.ExtractJsonCharSpan Null SqlChars 防護

    /// <summary>
    /// 測試 ExtractJsonCharSpan 面對 SqlChars.Null 時回傳空 Span 而非拋出 SqlNullValueException（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullSqlChars_When_ExtractJsonCharSpanCalled_Then_ReturnsEmptySpan()
    {
        // Arrange
        SqlChars nullChars = SqlChars.Null;

        // Act
        int length = TdsParser.ExtractJsonCharSpan(nullChars, offset: 0, maxCharCount: 16).Length;

        // Assert
        Assert.AreEqual(0, length);
    }

    /// <summary>
    /// 測試 ExtractJsonCharSpan 面對有效 SqlChars 時能正確切片回傳內容（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidSqlChars_When_ExtractJsonCharSpanCalled_Then_ReturnsExpectedSlice()
    {
        // Arrange
        var validChars = new SqlChars("{\"k\":1}".ToCharArray());

        // Act
        string sliced = new string(TdsParser.ExtractJsonCharSpan(validChars, offset: 1, maxCharCount: 5));

        // Assert
        Assert.AreEqual("\"k\":1", sliced);
    }

    #endregion

    #region #11 SqlEnvChange.Clear 租用與非租用緩衝清零

    /// <summary>
    /// 測試 SqlEnvChange.Clear 會將非租用位元組緩衝區原地清零並釋放參考（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NonRentedBinaryBuffers_When_SqlEnvChangeClearCalled_Then_ZerosAndClearsReferences()
    {
        // Arrange
        byte[] nonRentedNew = [1, 2, 3, 4];
        byte[] nonRentedOld = [5, 6, 7, 8];
        var env = new SqlEnvChange
        {
            _newBinValue = nonRentedNew,
            _newBinRented = false,
            _oldBinValue = nonRentedOld,
            _oldBinRented = false
        };

        // Act
        env.Clear();

        // Assert
        Assert.IsNull(env._newBinValue);
        Assert.IsNull(env._oldBinValue);
        Assert.IsTrue(nonRentedNew.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        Assert.IsTrue(nonRentedOld.AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>
    /// 測試 SqlEnvChange.Clear 會將租用緩衝區透過 ArrayPool clearArray 清零歸還並重設旗標（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_RentedBinaryBuffers_When_SqlEnvChangeClearCalled_Then_ReturnsClearedBuffersAndResetsFlags()
    {
        // Arrange
        byte[] rentedNew = ArrayPool<byte>.Shared.Rent(16);
        byte[] rentedOld = ArrayPool<byte>.Shared.Rent(16);
        rentedNew.AsSpan().Fill(0x5A);
        rentedOld.AsSpan().Fill(0xA5);
        var env = new SqlEnvChange
        {
            _newBinValue = rentedNew,
            _newBinRented = true,
            _oldBinValue = rentedOld,
            _oldBinRented = true
        };

        // Act
        env.Clear();

        // Assert
        Assert.IsNull(env._newBinValue);
        Assert.IsNull(env._oldBinValue);
        Assert.IsFalse(env._newBinRented);
        Assert.IsFalse(env._oldBinRented);
        Assert.IsTrue(rentedNew.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        Assert.IsTrue(rentedOld.AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    #endregion

    #region #12 內部葉節點類別封閉驗證

    /// <summary>
    /// 測試本次審計封閉之內部葉節點類別皆已標記 sealed（治理規範驗證）。
    /// </summary>
    [TestMethod]
    [DataRow(typeof(SqlDataReader.SharedState))]
    [DataRow(typeof(ParameterPeekAheadValue))]
    [DataRow(typeof(SqlDbColumn))]
    public void Given_TdsLeafInternalType_When_CheckingIsSealed_Then_ReturnsTrue(Type type)
    {
        // Arrange
        Type target = type;

        // Act
        bool isSealed = target.IsSealed;

        // Assert
        Assert.IsTrue(isSealed, $"{target.Name} 應標記為 sealed。");
    }

    #endregion

    #region PLP WillHaveEnoughData 快速路徑回歸

    /// <summary>
    /// 測試已完整讀取完畢的 PLP 欄位（_columnDataBytesRemaining、_longlen、_longlenleft 皆為 0）在具備足夠緩衝位元組時，WillHaveEnoughData 應回傳 true 以走同步零配置快路徑。
    /// </summary>
    [TestMethod]
    public void Given_FullyConsumedPlpColumnWithZeroRemainingAndZeroLongLen_When_WillHaveEnoughDataCalled_Then_ReturnsTrue()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] buffer = new byte[16];
        stateObj.SetBuffer(buffer, 0, buffer.Length);
        stateObj._inBytesPacket = buffer.Length;
        stateObj._longlen = 0;
        stateObj._longlenleft = 0;
        var metadata = new TdsColumnMetadataToken(1);
        metadata[0].MetaType = MetaType.MetaMaxVarBinary;
        var reader = new SqlDataReader(command: null, CommandBehavior.SequentialAccess)
        {
            _sharedState = new SqlDataReader.SharedState
            {
                _dataReady = true,
                _nextColumnHeaderToRead = 1,
                _nextColumnDataToRead = 0,
                _columnDataBytesRemaining = 0L,
            },
        };
        GetReaderMetaData(reader) = metadata;
        GetReaderStateObj(reader) = stateObj;
        bool hasEnough;

        // Act
        try
        {
            hasEnough = CallWillHaveEnoughData(reader, 0, false);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsTrue(hasEnough);
    }

    /// <summary>
    /// 測試尚未讀取完畢的 PLP 欄位（_longlenleft 非 0）即使 _columnDataBytesRemaining 為 0，WillHaveEnoughData 仍應回傳 false 防止同步路徑誤讀網路封包。
    /// </summary>
    [TestMethod]
    public void Given_UnconsumedPlpColumnWithNonZeroLongLen_When_WillHaveEnoughDataCalled_Then_ReturnsFalse()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: false);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        byte[] buffer = new byte[64];
        stateObj.SetBuffer(buffer, 0, buffer.Length);
        stateObj._inBytesPacket = buffer.Length;
        stateObj._longlen = 16;
        stateObj._longlenleft = 16;
        var metadata = new TdsColumnMetadataToken(1);
        metadata[0].MetaType = MetaType.MetaMaxVarBinary;
        var reader = new SqlDataReader(command: null, CommandBehavior.SequentialAccess)
        {
            _sharedState = new SqlDataReader.SharedState
            {
                _dataReady = true,
                _nextColumnHeaderToRead = 1,
                _nextColumnDataToRead = 0,
                _columnDataBytesRemaining = 0L,
            },
        };
        GetReaderMetaData(reader) = metadata;
        GetReaderStateObj(reader) = stateObj;
        bool hasEnough;

        // Act
        try
        {
            hasEnough = CallWillHaveEnoughData(reader, 0, false);
        }
        finally
        {
            stateObj.DisposeCounters();
        }

        // Assert
        Assert.IsFalse(hasEnough);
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
