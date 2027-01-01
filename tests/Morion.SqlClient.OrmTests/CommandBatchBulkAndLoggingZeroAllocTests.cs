// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// Domain 3（SqlCommand / SqlBatch / SqlBulkCopy / SqlParameter / Logging）Cycle 2 旋轉交叉稽核回歸與零配置測試。
/// </summary>
[TestClass]
public sealed class CommandBatchBulkAndLoggingZeroAllocTests
{
    private static readonly MethodInfo s_finishNonQueryAfterReadCoreMethod =
        typeof(SqlCommand).GetMethod("FinishNonQueryAfterReadCore", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_completeNonQueryAfterReadAsyncMethod =
        typeof(SqlCommand).GetMethod("CompleteNonQueryAfterReadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_completeNonQueryAfterWriteAsyncMethod =
        typeof(SqlCommand).GetMethod("CompleteNonQueryAfterWriteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_orderHintOnRemoveMethod =
        typeof(SqlBulkCopyColumnOrderHintCollection).GetMethod("OnRemove", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdDesignTimeInvisibleField =
        typeof(SqlCommand).GetField("_designTimeInvisible", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [TestCleanup]
    public void Cleanup()
    {
        MorionSqlClientLogging.LoggerFactory = NullLoggerFactory.Instance;
    }

    #region #1 FinishNonQueryAfterRead / CompleteNonQueryAfter*Async EndExecute 事件對稱性

    /// <summary>
    /// 測試 CompleteNonQueryAfterReadAsync 在 stateObj 為 null 提前失敗時，仍會發出恰好一次 EndExecute 事件（回歸測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_NullStateObject_When_CompleteNonQueryAfterReadAsyncFails_Then_EmitsEndExecuteEventOnce()
    {
        // Arrange
        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Data.SqlClient").Returns(logger);
        MorionSqlClientLogging.LoggerFactory = factory;

        using var cmd = new SqlCommand("SELECT 1");
        using var conn = new SqlConnection();
        ValueTask<bool> completedRead = new(true);
        CancellationTokenRegistration reg = default;

        // Act
        Task<int> task = (Task<int>)s_completeNonQueryAfterReadAsyncMethod.Invoke(
            cmd,
            [conn, true, completedRead, reg])!;
        Func<Task> awaitTask = async () => await task.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(awaitTask);
        logger.Received(1).Log(
            LogLevel.Debug,
            Arg.Is<EventId>(static e => e.Id == 2),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    /// <summary>
    /// 測試 CompleteNonQueryAfterWriteAsync 在寫入完成後 _stateObj 為 null 時會發出恰好一次 EndExecute 事件（回歸測試）。
    /// </summary>
    [TestMethod]
    public async Task Given_NullStateObject_When_CompleteNonQueryAfterWriteAsyncRuns_Then_EmitsEndExecuteEventOnce()
    {
        // Arrange
        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Data.SqlClient").Returns(logger);
        MorionSqlClientLogging.LoggerFactory = factory;

        using var cmd = new SqlCommand("SELECT 1");
        using var conn = new SqlConnection();
        Task writeTask = Task.CompletedTask;
        CancellationTokenRegistration reg = default;

        // Act
        Task<int> task = (Task<int>)s_completeNonQueryAfterWriteAsyncMethod.Invoke(
            cmd,
            [conn, true, writeTask, reg])!;
        Func<Task> awaitTask = async () => await task.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<NullReferenceException>(awaitTask);
        logger.Received(1).Log(
            LogLevel.Debug,
            Arg.Is<EventId>(static e => e.Id == 2),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    /// <summary>
    /// 測試 FinishNonQueryAfterReadCore 在早期失敗（連線未開啟／stateObj 為 null）時維持 endEventWritten 為 false，
    /// 交由外層 catch 發出恰好一次 EndExecute 事件而不重複輸出（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_EarlyFailure_When_FinishNonQueryAfterReadCoreCalled_Then_LeavesEndEventWrittenFalse()
    {
        // Arrange
        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Data.SqlClient").Returns(logger);
        MorionSqlClientLogging.LoggerFactory = factory;

        using var cmd = new SqlCommand("SELECT 1");
        using var conn = new SqlConnection();
        object?[] args = [conn, true, false, false];

        // Act
        Action act = () => s_finishNonQueryAfterReadCoreMethod.Invoke(cmd, args);

        // Assert
        TargetInvocationException tie = Assert.ThrowsException<TargetInvocationException>(act);
        Assert.IsInstanceOfType<InvalidOperationException>(tie.InnerException);
        Assert.IsFalse((bool)args[3]!);
        logger.DidNotReceive().Log(
            LogLevel.Debug,
            Arg.Is<EventId>(static e => e.Id == 2),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    #endregion

    #region #2 SqlBatchCommandCollection.CopyTo(DbBatchCommand[], int)

    /// <summary>
    /// 測試 SqlBatchCommandCollection.CopyTo 可接受基底型別 DbBatchCommand[] 陣列並依序複製所有項目（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_BaseDbBatchCommandArray_When_CopyToCalled_Then_CopiesAllItemsInOrder()
    {
        // Arrange
        var cmd1 = new SqlBatchCommand("SELECT 1");
        var cmd2 = new SqlBatchCommand("SELECT 2");
        var collection = new SqlBatchCommandCollection([cmd1, cmd2]);
        DbBatchCommand[] dest = new DbBatchCommand[3];

        // Act
        collection.CopyTo(dest, arrayIndex: 1);

        // Assert
        Assert.IsNull(dest[0]);
        Assert.AreSame(cmd1, dest[1]);
        Assert.AreSame(cmd2, dest[2]);
    }

    /// <summary>
    /// 測試 SqlBatchCommandCollection.CopyTo 在 Warm-up 後複製至 SqlBatchCommand[] 快速路徑維持 0 bytes 配置（零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_TypedSqlBatchCommandArray_When_CopyToAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        var collection = new SqlBatchCommandCollection([new SqlBatchCommand("SELECT 1"), new SqlBatchCommand("SELECT 2")]);
        var dest = new SqlBatchCommand[2];
        collection.CopyTo(dest, 0); // JIT Warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        collection.CopyTo(dest, 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 SqlBatchCommandCollection.CopyTo 面對 null 目標陣列、負索引或空間不足時應擲出對應例外（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullBaseArray_When_CopyToCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var collection = new SqlBatchCommandCollection([new SqlBatchCommand("SELECT 1")]);

        // Act
        Action act = () => collection.CopyTo((DbBatchCommand[])null!, 0);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 SqlBatchCommandCollection.CopyTo 面對負 arrayIndex 時應擲出 ArgumentOutOfRangeException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NegativeArrayIndex_When_CopyToBaseArrayCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var collection = new SqlBatchCommandCollection([new SqlBatchCommand("SELECT 1")]);
        DbBatchCommand[] dest = new DbBatchCommand[1];

        // Act
        Action act = () => collection.CopyTo(dest, -1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試 SqlBatchCommandCollection.CopyTo 面對容量不足之目標陣列時應擲出 ArgumentException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_TooSmallBaseArray_When_CopyToCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var collection = new SqlBatchCommandCollection([new SqlBatchCommand("SELECT 1"), new SqlBatchCommand("SELECT 2")]);
        DbBatchCommand[] dest = new DbBatchCommand[1];

        // Act
        Action act = () => collection.CopyTo(dest, 0);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    #endregion

    #region #3 SqlBulkCopyColumnMappingCollection.Insert 驗證

    /// <summary>
    /// 測試 SqlBulkCopyColumnMappingCollection.Insert 傳入 null 時應擲出 ArgumentNullException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullMapping_When_ColumnMappingsInsertCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using var bulk = new SqlBulkCopy(new SqlConnection());

        // Act
        Action act = () => bulk.ColumnMappings.Insert(0, null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 SqlBulkCopyColumnMappingCollection.Insert 傳入未設定來源或目的地之無效對應時應擲出 InvalidOperationException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_EmptyMapping_When_ColumnMappingsInsertCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var bulk = new SqlBulkCopy(new SqlConnection());
        var empty = new SqlBulkCopyColumnMapping { SourceColumn = string.Empty };

        // Act
        Action act = () => bulk.ColumnMappings.Insert(0, empty);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>
    /// 測試 SqlBulkCopyColumnMappingCollection.Insert 傳入合法對應時成功插入指定位置（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidMapping_When_ColumnMappingsInsertCalled_Then_InsertsAtIndex()
    {
        // Arrange
        using var bulk = new SqlBulkCopy(new SqlConnection());
        var first = new SqlBulkCopyColumnMapping("A", "A");
        var inserted = new SqlBulkCopyColumnMapping("B", "B");
        bulk.ColumnMappings.Add(first);

        // Act
        bulk.ColumnMappings.Insert(0, inserted);

        // Assert
        Assert.AreEqual(2, bulk.ColumnMappings.Count);
        Assert.AreSame(inserted, bulk.ColumnMappings[0]);
    }

    #endregion

    #region #4 & #8 SqlBulkCopyColumnOrderHintCollection Insert / OnRemove / Clear

    /// <summary>
    /// 測試 SqlBulkCopyColumnOrderHintCollection.Insert 傳入未初始化的預設 OrderHint 時應擲出 ArgumentException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_UninitializedOrderHint_When_InsertCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var hints = new SqlBulkCopyColumnOrderHintCollection();
        var invalidHint = (SqlBulkCopyColumnOrderHint)RuntimeHelpers.GetUninitializedObject(typeof(SqlBulkCopyColumnOrderHint));

        // Act
        Action act = () => hints.Insert(0, invalidHint);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>
    /// 測試 SqlBulkCopyColumnOrderHintCollection.OnRemove 收到非 OrderHint 物件時應以參數名稱 value 擲出 ArgumentNullException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InvalidObject_When_OrderHintOnRemoveCalled_Then_ThrowsArgumentNullExceptionWithValueParamName()
    {
        // Arrange
        var hints = new SqlBulkCopyColumnOrderHintCollection();

        // Act
        Action act = () => s_orderHintOnRemoveMethod.Invoke(hints, [0, "not-a-hint"]);

        // Assert
        var tie = Assert.ThrowsException<TargetInvocationException>(act);
        var inner = tie.InnerException as ArgumentNullException;
        Assert.IsNotNull(inner);
        Assert.AreEqual("value", inner.ParamName);
    }

    /// <summary>
    /// 測試 SqlBulkCopyColumnOrderHintCollection.Clear 會正確解除事件註冊並清空重複欄位追蹤（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_PopulatedOrderHints_When_ClearCalled_Then_ClearsCollectionAndAllowsReAddingSameColumns()
    {
        // Arrange
        var hints = new SqlBulkCopyColumnOrderHintCollection();
        var h1 = new SqlBulkCopyColumnOrderHint("ColA", SortOrder.Ascending);
        var h2 = new SqlBulkCopyColumnOrderHint("ColB", SortOrder.Descending);
        hints.Add(h1);
        hints.Add(h2);

        // Act
        hints.Clear();

        // Assert
        Assert.AreEqual(0, hints.Count);
        Assert.AreEqual(1, (hints.Add("ColA", SortOrder.Descending) is not null ? hints.Count : 0));
    }

    #endregion

    #region #5 & #9 SqlCommand.Batch 池化重設與連線空檢查

    /// <summary>
    /// 測試 ResetForBatchPoolReturn 會清除 EnableOptimizedParameterBinding 與 _designTimeInvisible 旗標（回歸測試）。
    /// </summary>
    [TestMethod]
    public void Given_BatchCommandWithStickyFlags_When_ResetForBatchPoolReturnCalled_Then_ResetsFlags()
    {
        // Arrange
        using var conn = new SqlConnection();
        using var cmd = new SqlCommand("SELECT 1", conn)
        {
            EnableOptimizedParameterBinding = true,
            DesignTimeVisible = false,
        };
        s_cmdDesignTimeInvisibleField.SetValue(cmd, true);

        // Act
        cmd.ResetForBatchPoolReturn(conn);

        // Assert
        Assert.IsFalse(cmd.EnableOptimizedParameterBinding);
        Assert.IsFalse((bool)s_cmdDesignTimeInvisibleField.GetValue(cmd)!);
    }

    /// <summary>
    /// 測試 ValidateBatchCommandBeforeSetup 在 _activeConnection 為 null 時應擲出 InvalidOperationException 而非 NullReferenceException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullActiveConnection_When_ValidateBatchCommandBeforeSetupCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT 1");

        // Act
        Action act = () => cmd.ValidateBatchCommandBeforeSetup("ExecuteReader");

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    #endregion
}
