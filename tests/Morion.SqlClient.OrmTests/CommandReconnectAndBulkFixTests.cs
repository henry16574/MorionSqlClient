// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Data;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證重連競態護欄、重連狀態清理、ORM 池化條件、BulkCopy 交易中止、交易僵屍化原子性及欄位對應唯讀保護之回歸測試。
/// </summary>
[TestClass]
public sealed class CommandReconnectAndBulkFixTests
{
    private static readonly Type s_reconnectGateType =
        typeof(SqlCommand).GetNestedType("ReconnectGate", BindingFlags.NonPublic)!;
    private static readonly ConstructorInfo s_reconnectGateCtor =
        s_reconnectGateType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            [typeof(TaskCompletionSource<object>)])!;
    private static readonly MethodInfo s_reconnectGateTryClaimMethod =
        s_reconnectGateType.GetMethod("TryClaimExecution", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
    private static readonly FieldInfo s_cmdReconnectTcsField =
        typeof(SqlCommand).GetField("_reconnectionCompletionSource", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdReconnectGateField =
        typeof(SqlCommand).GetField("_reconnectionGate", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdStateObjField =
        typeof(SqlCommand).GetField("_stateObj", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdAsyncReadStagePendingField =
        typeof(SqlCommand).GetField("_asyncReadStagePending", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdSetupNonQueryReconnectMethod =
        typeof(SqlCommand).GetMethod("RunExecuteNonQueryTdsSetupReconnnectContinuation", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdSetupReaderReconnectMethod =
        typeof(SqlCommand).GetMethod("RunExecuteReaderTdsSetupReconnectContinuation", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdThrowIfReconnectCanceledMethod =
        typeof(SqlCommand).GetMethod("ThrowIfReconnectionHasBeenCanceled", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdVerifyEndExecuteStateMethod =
        typeof(SqlCommand).GetMethod("VerifyEndExecuteState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdClearCompletedReconnectMethod =
        typeof(SqlCommand).GetMethod("ClearCompletedReconnectionState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkInternalTxField =
        typeof(SqlBulkCopy).GetField("_internalTransaction", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkAbortTxMethod =
        typeof(SqlBulkCopy).GetMethod("AbortTransaction", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_connInnerField =
        typeof(SqlConnection).GetField("_innerConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_internalConnParserField =
        typeof(SqlConnectionInternal).GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserStateField =
        typeof(TdsParser).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_parserCurrentTxField =
        typeof(TdsParser).GetField("_currentTransaction", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo s_txInternalProperty =
        typeof(SqlTransaction).GetProperty("InternalTransaction", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txConnectionField =
        typeof(SqlTransaction).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txIsFromApiField =
        typeof(SqlTransaction).GetField("_isFromApi", BindingFlags.Instance | BindingFlags.NonPublic)!;

    #region ReconnectGate 與取消／逾時競態防護

    /// <summary>
    /// 驗證 NonQuery 重連期間若 Cancel 先完成，重連成功續接不得再執行命令且必須保留已取消的 TCS 供後續檢查。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingNonQueryReconnect_When_CancelWinsBeforeReconnectCompletes_Then_DoesNotExecuteAndPreservesCanceledTcs()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reconnectTcs = new TaskCompletionSource<object>();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        s_cmdSetupNonQueryReconnectMethod.Invoke(
            cmd,
            ["ExecuteNonQuery", true, 30, false, reconnectTcs.Task, 0L, completion, gate]);

        // Act
        cmd.Cancel();
        reconnectTcs.SetResult(null!);
        await Task.Delay(50);

        // Assert
        Assert.IsTrue(completion.Task.IsCanceled);
        Assert.IsNull(s_cmdStateObjField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.AreSame(completion, s_cmdReconnectTcsField.GetValue(cmd));
    }

    /// <summary>
    /// 驗證 Reader 重連期間若 Cancel 先完成，重連成功續接不得再執行命令且必須保留已取消的 TCS 供後續檢查。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingReaderReconnect_When_CancelWinsBeforeReconnectCompletes_Then_DoesNotExecuteAndPreservesCanceledTcs()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reconnectTcs = new TaskCompletionSource<object>();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        s_cmdSetupReaderReconnectMethod.Invoke(
            cmd,
            [CommandBehavior.Default, RunBehavior.UntilDone, false, true, 30, false, false, null, reconnectTcs.Task, 0L, completion, gate, false]);

        // Act
        cmd.Cancel();
        reconnectTcs.SetResult(null!);
        await Task.Delay(50);

        // Assert
        Assert.IsTrue(completion.Task.IsCanceled);
        Assert.IsNull(s_cmdStateObjField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.AreSame(completion, s_cmdReconnectTcsField.GetValue(cmd));
    }

    /// <summary>
    /// 驗證 NonQuery 重連逾時先到期時，會以 SqlException 失敗結束並清除閘門與 TCS 欄位。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingNonQueryReconnect_When_TimeoutExpiresBeforeReconnectCompletes_Then_FaultsWithTimeoutAndClearsState()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reconnectTcs = new TaskCompletionSource<object>();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        s_cmdSetupNonQueryReconnectMethod.Invoke(
            cmd,
            ["ExecuteNonQuery", true, 1, false, reconnectTcs.Task, 0L, completion, gate]);

        // Act
        await Assert.ThrowsExceptionAsync<SqlException>(async () => await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        reconnectTcs.SetResult(null!);
        bool cleared = SpinWait.SpinUntil(
            () => s_cmdReconnectGateField.GetValue(cmd) is null && s_cmdReconnectTcsField.GetValue(cmd) is null,
            TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(cleared);
        Assert.IsTrue(completion.Task.IsFaulted);
        Assert.IsTrue(cmd.CanSafelyPoolAfterBatchDispose());
    }

    /// <summary>
    /// 驗證 ReconnectGate 已被執行續接認領後呼叫 Cancel，不得繞過閘門直接取消 _reconnectionCompletionSource。
    /// </summary>
    [TestMethod]
    public void Given_ClaimedReconnectGate_When_CancelCalled_Then_DoesNotCancelCompletionSource()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        bool claimed = (bool)s_reconnectGateTryClaimMethod.Invoke(gate, null)!;
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        cmd.Cancel();

        // Assert
        Assert.IsTrue(claimed);
        Assert.IsFalse(completion.Task.IsCanceled);
        Assert.AreSame(gate, s_cmdReconnectGateField.GetValue(cmd));
    }

    #endregion

    #region 重連狀態清理與池化條件一致性

    /// <summary>
    /// 驗證 NonQuery 重連任務失敗時，會清除閘門與 TCS 並恢復批次與 ORM 池化資格。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingNonQueryReconnect_When_ReconnectFails_Then_ClearsFieldsAndAllowsPooling()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reconnectTcs = new TaskCompletionSource<object>();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        s_cmdSetupNonQueryReconnectMethod.Invoke(
            cmd,
            ["ExecuteNonQuery", true, 30, false, reconnectTcs.Task, 0L, completion, gate]);

        // Act
        reconnectTcs.SetException(new InvalidOperationException("reconnect failed"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Assert
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsTrue(cmd.CanSafelyPoolAfterBatchDispose());
        Assert.IsTrue(cmd.CanReturnToOrmPool());
    }

    /// <summary>
    /// 驗證 Reader 重連任務失敗時，會清除閘門與 TCS 並恢復批次與 ORM 池化資格。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingReaderReconnect_When_ReconnectFails_Then_ClearsFieldsAndAllowsPooling()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reconnectTcs = new TaskCompletionSource<object>();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        s_cmdSetupReaderReconnectMethod.Invoke(
            cmd,
            [CommandBehavior.Default, RunBehavior.UntilDone, false, true, 30, false, false, null, reconnectTcs.Task, 0L, completion, gate, false]);

        // Act
        reconnectTcs.SetException(new InvalidOperationException("reader reconnect failed"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(async () => await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Assert
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsTrue(cmd.CanSafelyPoolAfterBatchDispose());
        Assert.IsTrue(cmd.CanReturnToOrmPool());
    }

    /// <summary>
    /// 驗證 NonQuery 重連任務被取消時，會清除閘門與 TCS 並恢復批次與 ORM 池化資格。
    /// </summary>
    [TestMethod]
    public async Task Given_PendingNonQueryReconnect_When_ReconnectCanceled_Then_ClearsFieldsAndAllowsPooling()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var reconnectTcs = new TaskCompletionSource<object>();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        s_cmdSetupNonQueryReconnectMethod.Invoke(
            cmd,
            ["ExecuteNonQuery", true, 30, false, reconnectTcs.Task, 0L, completion, gate]);

        // Act
        reconnectTcs.SetCanceled();
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () => await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Assert
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsTrue(cmd.CanSafelyPoolAfterBatchDispose());
        Assert.IsTrue(cmd.CanReturnToOrmPool());
    }

    /// <summary>
    /// 驗證 ThrowIfReconnectionHasBeenCanceled 偵測到已取消 TCS 時，會先清除兩個重連欄位再拋出 SqlException。
    /// </summary>
    [TestMethod]
    public void Given_CanceledReconnectionState_When_ThrowIfReconnectionHasBeenCanceledCalled_Then_ClearsFieldsAndThrowsSqlException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var completion = new TaskCompletionSource<object>();
        completion.SetCanceled();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        Action act = () => InvokeUnwrapping(s_cmdThrowIfReconnectCanceledMethod, cmd);

        // Assert
        Assert.ThrowsException<SqlException>(act);
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
    }

    /// <summary>
    /// 驗證 VerifyEndExecuteState 處理已取消任務且無 _stateObj 時，會先清除已取消的重連欄位再拋出 SqlException。
    /// </summary>
    [TestMethod]
    public void Given_CanceledReconnectionState_When_VerifyEndExecuteStateCalled_Then_ClearsFieldsAndThrowsSqlException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var completion = new TaskCompletionSource<object>();
        completion.SetCanceled();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        Action act = () => InvokeUnwrapping(s_cmdVerifyEndExecuteStateMethod, cmd, completion.Task, "EndExecuteNonQuery", false);

        // Assert
        Assert.ThrowsException<SqlException>(act);
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
    }

    /// <summary>
    /// 驗證 ClearCompletedReconnectionState 會清除已完成的殘留重連 TCS 與閘門。
    /// </summary>
    [TestMethod]
    public void Given_CompletedReconnectionState_When_ClearCompletedReconnectionStateCalled_Then_ClearsBothFields()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var completion = new TaskCompletionSource<object>();
        completion.SetResult(null!);
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        s_cmdClearCompletedReconnectMethod.Invoke(cmd, null);

        // Assert
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
    }

    /// <summary>
    /// 驗證已完成但尚未清除的重連 TCS 與閘門不會阻擋批次或 ORM 池化資格。
    /// </summary>
    [TestMethod]
    public void Given_CompletedReconnectionState_When_CheckingPoolEligibility_Then_ReturnsTrueForBothPools()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var completion = new TaskCompletionSource<object>();
        completion.SetCanceled();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        bool canBatchPool = cmd.CanSafelyPoolAfterBatchDispose();
        bool canOrmPool = cmd.CanReturnToOrmPool();

        // Assert
        Assert.IsTrue(canBatchPool);
        Assert.IsTrue(canOrmPool);
    }

    /// <summary>
    /// 驗證 ResetForBatchPoolReturn 會同時清除未完成的 _reconnectionCompletionSource 與 _reconnectionGate。
    /// </summary>
    [TestMethod]
    public void Given_PendingReconnectGate_When_ResetForBatchPoolReturnCalled_Then_ClearsBothFields()
    {
        // Arrange
        using var cmd = new SqlCommand();
        using var conn = new SqlConnection();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        cmd.ResetForBatchPoolReturn(conn);

        // Assert
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.IsTrue(cmd.CanSafelyPoolAfterBatchDispose());
    }

    /// <summary>
    /// 驗證 ResetForOrmReturn 會同時清除未完成的 _reconnectionCompletionSource 與 _reconnectionGate。
    /// </summary>
    [TestMethod]
    public void Given_PendingReconnectGate_When_ResetForOrmReturnCalled_Then_ClearsBothFields()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var cache = new OrmCommandCache();
        var completion = new TaskCompletionSource<object>();
        object gate = CreateReconnectGate(completion);
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);

        // Act
        cmd.ResetForOrmReturn(cache);

        // Assert
        Assert.IsNull(s_cmdReconnectTcsField.GetValue(cmd));
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
        Assert.IsTrue(cmd.CanReturnToOrmPool());
    }

    /// <summary>
    /// 驗證 _asyncReadStagePending 為 true 時，CanReturnToOrmPool 必須回傳 false 以與批次池化規則一致。
    /// </summary>
    [TestMethod]
    public void Given_AsyncReadStagePending_When_CanReturnToOrmPoolCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var cmd = new SqlCommand();
        s_cmdAsyncReadStagePendingField.SetValue(cmd, true);

        // Act
        bool canPool = cmd.CanReturnToOrmPool();

        // Assert
        Assert.IsFalse(canPool);
    }

    /// <summary>
    /// 驗證 _asyncReadStagePending 為 false 且無其他阻塞狀態時，CanReturnToOrmPool 回傳 true（正面對照）。
    /// </summary>
    [TestMethod]
    public void Given_NoPendingAsyncReadStage_When_CanReturnToOrmPoolCalled_Then_ReturnsTrue()
    {
        // Arrange
        using var cmd = new SqlCommand();
        s_cmdAsyncReadStagePendingField.SetValue(cmd, false);

        // Act
        bool canPool = cmd.CanReturnToOrmPool();

        // Assert
        Assert.IsTrue(canPool);
    }

    #endregion

    #region SqlBulkCopy.AbortTransaction 安全性

    /// <summary>
    /// 驗證連線已關閉且內部交易尚未僵屍化時，AbortTransaction 不拋例外並會僵屍化、釋放及清空 _internalTransaction。
    /// </summary>
    [TestMethod]
    public void Given_ClosedConnectionWithLiveTransaction_When_AbortTransactionCalled_Then_ZombiesAndNullsTransactionWithoutThrowing()
    {
        // Arrange
        using var conn = new SqlConnection();
        using var bulkCopy = new SqlBulkCopy(conn);
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
        SqlTransaction tx = CreateUninitializedTransaction(internalTx, conn);
        s_bulkInternalTxField.SetValue(bulkCopy, tx);

        // Act
        InvokeUnwrapping(s_bulkAbortTxMethod, bulkCopy);

        // Assert
        Assert.IsNull(s_bulkInternalTxField.GetValue(bulkCopy));
        Assert.IsTrue(internalTx.IsZombied);
    }

    /// <summary>
    /// 驗證連線標記為 doomed 且 Parser 仍為 OpenLoggedIn 時，AbortTransaction 不會嘗試回滾而會安全僵屍化並清空交易。
    /// </summary>
    [TestMethod]
    public void Given_DoomedConnectionWithOpenParser_When_AbortTransactionCalled_Then_ZombiesAndNullsTransactionWithoutRollback()
    {
        // Arrange
        using var conn = new SqlConnection();
        object? originalInner = s_connInnerField.GetValue(conn);
        using var bulkCopy = new SqlBulkCopy(conn);
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var fakeParser = (TdsParser)RuntimeHelpers.GetUninitializedObject(typeof(TdsParser));
        s_parserStateField.SetValue(fakeParser, TdsParserState.OpenLoggedIn);
        s_internalConnParserField.SetValue(fakeInner, fakeParser);
        fakeInner.DoomThisConnection();
        s_connInnerField.SetValue(conn, fakeInner);
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
        s_parserCurrentTxField.SetValue(fakeParser, internalTx);
        SqlTransaction tx = CreateUninitializedTransaction(internalTx, conn);
        s_bulkInternalTxField.SetValue(bulkCopy, tx);

        // Act
        try
        {
            InvokeUnwrapping(s_bulkAbortTxMethod, bulkCopy);
        }
        finally
        {
            s_connInnerField.SetValue(conn, originalInner);
        }

        // Assert
        Assert.IsNull(s_bulkInternalTxField.GetValue(bulkCopy));
        Assert.IsTrue(internalTx.IsZombied);
        Assert.IsNull(fakeParser.CurrentTransaction);
    }

    /// <summary>
    /// 驗證連線未 doomed 但 Parser 狀態為 Broken 時，AbortTransaction 不會嘗試回滾而會安全僵屍化並清空交易。
    /// </summary>
    [TestMethod]
    public void Given_BrokenParserOnConnection_When_AbortTransactionCalled_Then_ZombiesAndNullsTransactionWithoutRollback()
    {
        // Arrange
        using var conn = new SqlConnection();
        object? originalInner = s_connInnerField.GetValue(conn);
        using var bulkCopy = new SqlBulkCopy(conn);
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var fakeParser = (TdsParser)RuntimeHelpers.GetUninitializedObject(typeof(TdsParser));
        s_parserStateField.SetValue(fakeParser, TdsParserState.Broken);
        s_internalConnParserField.SetValue(fakeInner, fakeParser);
        s_connInnerField.SetValue(conn, fakeInner);
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
        s_parserCurrentTxField.SetValue(fakeParser, internalTx);
        SqlTransaction tx = CreateUninitializedTransaction(internalTx, conn);
        s_bulkInternalTxField.SetValue(bulkCopy, tx);

        // Act
        try
        {
            InvokeUnwrapping(s_bulkAbortTxMethod, bulkCopy);
        }
        finally
        {
            s_connInnerField.SetValue(conn, originalInner);
        }

        // Assert
        Assert.IsNull(s_bulkInternalTxField.GetValue(bulkCopy));
        Assert.IsTrue(internalTx.IsZombied);
        Assert.IsNull(fakeParser.CurrentTransaction);
    }

    #endregion

    #region SqlInternalTransaction.Zombie 原子性

    /// <summary>
    /// 驗證兩個執行緒併發呼叫 Zombie 時，透過原子交換僅有一方會解除 Parser 上的交易關聯且不會觸發重複中斷斷言。
    /// </summary>
    [TestMethod]
    public async Task Given_ActiveInternalTransaction_When_ZombieCalledConcurrently_Then_DisconnectsExactlyOnce()
    {
        // Arrange
        const int Iterations = 100;
        bool allSucceeded = true;

        // Act
        for (int i = 0; i < Iterations; i++)
        {
            var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
            var fakeParser = (TdsParser)RuntimeHelpers.GetUninitializedObject(typeof(TdsParser));
            s_internalConnParserField.SetValue(fakeInner, fakeParser);
            var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
            s_parserCurrentTxField.SetValue(fakeParser, internalTx);

            using var barrier = new Barrier(2);
            Task t1 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                internalTx.Zombie();
            });
            Task t2 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                internalTx.Zombie();
            });
            await Task.WhenAll(t1, t2);

            if (!internalTx.IsZombied || fakeParser.CurrentTransaction is not null)
            {
                allSucceeded = false;
                break;
            }
        }

        // Assert
        Assert.IsTrue(allSucceeded);
    }

    /// <summary>
    /// 驗證已僵屍化的 SqlInternalTransaction 再次呼叫 Zombie 時具冪等性且不會拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_AlreadyZombiedInternalTransaction_When_ZombieCalledAgain_Then_RemainsZombied()
    {
        // Arrange
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
        internalTx.Zombie();

        // Act
        internalTx.Zombie();

        // Assert
        Assert.IsTrue(internalTx.IsZombied);
    }

    #endregion

    #region SqlBulkCopyColumnMappingCollection IList 唯讀保護

    /// <summary>
    /// 驗證唯讀狀態下透過 ((IList)mappings).Clear() 清除時，必須拋出 InvalidOperationException 且不得清空項目。
    /// </summary>
    [TestMethod]
    public void Given_ReadOnlyMappingCollection_When_ClearedViaIList_Then_ThrowsAndPreservesItems()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        mappings.Add("SrcA", "DstA");
        mappings.ReadOnly = true;

        // Act
        Action act = () => ((IList)mappings).Clear();

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual(1, mappings.Count);
    }

    /// <summary>
    /// 驗證唯讀狀態下透過 ((IList)mappings).Insert 插入時，必須拋出 InvalidOperationException 且不得新增項目。
    /// </summary>
    [TestMethod]
    public void Given_ReadOnlyMappingCollection_When_InsertedViaIList_Then_ThrowsAndPreservesItems()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        mappings.Add("SrcA", "DstA");
        mappings.ReadOnly = true;

        // Act
        Action act = () => ((IList)mappings).Insert(0, new SqlBulkCopyColumnMapping("SrcB", "DstB"));

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual(1, mappings.Count);
    }

    /// <summary>
    /// 驗證唯讀狀態下透過 ((IList)mappings).Remove 移除時，必須拋出 InvalidOperationException 且不得移除項目。
    /// </summary>
    [TestMethod]
    public void Given_ReadOnlyMappingCollection_When_RemovedViaIList_Then_ThrowsAndPreservesItems()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        SqlBulkCopyColumnMapping item = mappings.Add("SrcA", "DstA");
        mappings.ReadOnly = true;

        // Act
        Action act = () => ((IList)mappings).Remove(item);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual(1, mappings.Count);
    }

    /// <summary>
    /// 驗證唯讀狀態下透過 ((IList)mappings).RemoveAt 移除時，必須拋出 InvalidOperationException 且不得移除項目。
    /// </summary>
    [TestMethod]
    public void Given_ReadOnlyMappingCollection_When_RemovedAtViaIList_Then_ThrowsAndPreservesItems()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        mappings.Add("SrcA", "DstA");
        mappings.ReadOnly = true;

        // Act
        Action act = () => ((IList)mappings).RemoveAt(0);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreEqual(1, mappings.Count);
    }

    /// <summary>
    /// 驗證唯讀狀態下透過 ((IList)mappings)[0] 覆寫時，必須拋出 InvalidOperationException 且不得變更既有項目。
    /// </summary>
    [TestMethod]
    public void Given_ReadOnlyMappingCollection_When_ReplacedViaIListIndexer_Then_ThrowsAndPreservesOriginalItem()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        SqlBulkCopyColumnMapping original = mappings.Add("SrcA", "DstA");
        mappings.ReadOnly = true;

        // Act
        Action act = () => ((IList)mappings)[0] = new SqlBulkCopyColumnMapping("SrcB", "DstB");

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
        Assert.AreSame(original, mappings[0]);
    }

    /// <summary>
    /// 驗證非唯讀狀態下透過 ((IList)mappings).Clear() 可正常清空並維持可寫行為（正面對照）。
    /// </summary>
    [TestMethod]
    public void Given_WritableMappingCollection_When_ClearedViaIList_Then_RemovesAllItems()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        mappings.Add("SrcA", "DstA");

        // Act
        ((IList)mappings).Clear();

        // Assert
        Assert.AreEqual(0, mappings.Count);
    }

    #endregion

    private static object CreateReconnectGate(TaskCompletionSource<object> completion) =>
        s_reconnectGateCtor.Invoke([completion]);

    private static void InvokeUnwrapping(MethodInfo method, object target, params object?[] args)
    {
        try
        {
            method.Invoke(target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    private static SqlTransaction CreateUninitializedTransaction(SqlInternalTransaction internalTx, SqlConnection dummyConnection)
    {
        var tx = (SqlTransaction)RuntimeHelpers.GetUninitializedObject(typeof(SqlTransaction));
        s_txConnectionField.SetValue(tx, dummyConnection);
        s_txIsFromApiField.SetValue(tx, true);
        s_txInternalProperty.SetValue(tx, internalTx);
        internalTx.InitParent(tx);
        return tx;
    }
}
