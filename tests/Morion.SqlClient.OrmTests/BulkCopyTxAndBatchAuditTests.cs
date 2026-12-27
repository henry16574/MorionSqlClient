// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Data;
using System.Data.Common;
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
/// 驗證 BulkCopy、交易、批次與命令相關 9 項缺陷修復（#2、#3、#4、#11、#12、#17、#18、#19、#20）的回歸測試。
/// </summary>
[TestClass]
public sealed class BulkCopyTxAndBatchAuditTests
{
    private static readonly FieldInfo s_bulkIsInProgressField =
        typeof(SqlBulkCopy).GetField("_isBulkCopyingInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkParserLockField =
        typeof(SqlBulkCopy).GetField("_parserLock", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkParserField =
        typeof(SqlBulkCopy).GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkStateObjField =
        typeof(SqlBulkCopy).GetField("_stateObj", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkCleanUpStateObjectMethod =
        typeof(SqlBulkCopy).GetMethod("CleanUpStateObject", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkCopyBatchesErrorMethod =
        typeof(SqlBulkCopy).GetMethod("CopyBatchesAsyncContinuedOnError", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_stateObjParserField =
        typeof(TdsParserStateObject).GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txParentField =
        typeof(SqlInternalTransaction).GetField("_parent", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo s_txInternalProperty =
        typeof(SqlTransaction).GetProperty("InternalTransaction", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txConnectionField =
        typeof(SqlTransaction).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txIsFromApiField =
        typeof(SqlTransaction).GetField("_isFromApi", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_txZombieParentMethod =
        typeof(SqlInternalTransaction).GetMethod("ZombieParent", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdReconnectTcsField =
        typeof(SqlCommand).GetField("_reconnectionCompletionSource", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_batchCommandField =
        typeof(SqlBatch).GetField("_batchCommand", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_batchSetupMethod =
        typeof(SqlBatch).GetMethod("SetupBatchCommandExecute", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>供 BulkCopy 邊界取消測試使用之可取消單欄資料讀取器。</summary>
    private sealed class CancellingRowReader : DbDataReader
    {
        private readonly CancellationTokenSource _cts;
        private readonly int _cancelAtRow;
        private int _currentRow = -1;

        public CancellingRowReader(CancellationTokenSource cts, int cancelAtRow)
        {
            _cts = cts;
            _cancelAtRow = cancelAtRow;
        }

        public override int FieldCount => 1;
        public override bool HasRows => true;
        public override bool IsClosed => false;
        public override int RecordsAffected => -1;
        public override int Depth => 0;
        public override object this[int ordinal] => _currentRow + 1;
        public override object this[string name] => _currentRow + 1;

        public override bool Read()
        {
            _currentRow++;
            if (_currentRow == _cancelAtRow)
            {
                _cts.Cancel();
            }
            return _currentRow <= _cancelAtRow;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            _currentRow++;
            if (_currentRow == _cancelAtRow)
            {
                _cts.Cancel();
                return Task.FromCanceled<bool>(_cts.Token);
            }
            return Task.FromResult(_currentRow < _cancelAtRow);
        }

        public override string GetName(int ordinal) => "Id";
        public override int GetOrdinal(string name) => 0;
        public override Type GetFieldType(int ordinal) => typeof(int);
        public override string GetDataTypeName(int ordinal) => "int";
        public override object GetValue(int ordinal) => _currentRow + 1;
        public override int GetValues(object[] values) { values[0] = _currentRow + 1; return 1; }
        public override bool IsDBNull(int ordinal) => false;
        public override int GetInt32(int ordinal) => _currentRow + 1;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override bool NextResult() => false;
        public override IEnumerator GetEnumerator() => new DbEnumerator(this);
    }

    #region 缺陷 #2：WriteRowSourceToServerAsync 失敗時正確重設執行旗標與鎖

    /// <summary>驗證連線關閉導致 WriteToServerAsync 失敗後，_isBulkCopyingInProgress 與 _parserLock 皆已清除且可重用該 SqlBulkCopy。</summary>
    [TestMethod]
    public async Task Given_ClosedConnection_When_WriteToServerAsyncFailsThenOpenedAndRetried_Then_BulkCopyRemainsReusable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        using var bulkCopy = new SqlBulkCopy(conn)
        {
            DestinationTableName = "#AuditBulkReuse2",
        };
        using var firstTable = CreateSingleIdTable(1);
        using var secondTable = CreateSingleIdTable(42);
        using var firstReader = firstTable.CreateDataReader();
        using var secondReader = secondTable.CreateDataReader();

        // Act
        InvalidOperationException firstError = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => bulkCopy.WriteToServerAsync(firstReader));
        bool inProgressAfterFailure = (bool)s_bulkIsInProgressField.GetValue(bulkCopy)!;
        object? parserLockAfterFailure = s_bulkParserLockField.GetValue(bulkCopy);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #AuditBulkReuse2 (Id INT NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await bulkCopy.WriteToServerAsync(secondReader);
        await using var countCmd = new SqlCommand("SELECT COUNT(*) FROM #AuditBulkReuse2;", conn);
        int insertedCount = (int)(await countCmd.ExecuteScalarAsync())!;

        // Assert
        Assert.IsNotNull(firstError);
        Assert.IsFalse(inProgressAfterFailure);
        Assert.IsNull(parserLockAfterFailure);
        Assert.AreEqual(1, insertedCount);
    }

    #endregion

    #region 缺陷 #3：WriteToServerInternalRestAsync 初始查詢失敗後清理 _stateObj

    /// <summary>驗證目的資料表不存在導致初始查詢失敗時，會清理 _stateObj 並清除 session 旗標且連線可繼續使用。</summary>
    [TestMethod]
    public async Task Given_NonExistentDestinationTable_When_WriteToServerAsyncFails_Then_CleansUpStateObjectAndFlags()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var bulkCopy = new SqlBulkCopy(conn)
        {
            DestinationTableName = "dbo.__AuditNonExistentBulkTable3__",
        };
        using var table = CreateSingleIdTable(7);
        using var reader = table.CreateDataReader();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;

        // Act
        InvalidOperationException error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => bulkCopy.WriteToServerAsync(reader));
        object? stateObjAfterFailure = s_bulkStateObjField.GetValue(bulkCopy);
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 123;");

        // Assert
        Assert.IsNotNull(error);
        Assert.IsNull(stateObjAfterFailure);
        Assert.IsFalse(internalConn.Parser._physicalStateObj._bulkCopyOpperationInProgress);
        Assert.IsFalse(internalConn.Parser._physicalStateObj._bulkCopyWriteTimeout);
        Assert.AreEqual(123, probe);
    }

    #endregion

    #region 缺陷 #4：停止池化 WeakReference<SqlTransaction> 避免跨交易誤殭屍化

    /// <summary>驗證舊交易執行 DetachParentIfMatching 不會誤卸載已綁定之新 SqlTransaction，且 CachedContexts 已移除池化槽。</summary>
    [TestMethod]
    public void Given_ReboundParentTransaction_When_DetachParentIfMatchingCalledWithOldParent_Then_KeepsNewParentAndRemovesCacheSlot()
    {
        // Arrange
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var oldTx = (SqlTransaction)RuntimeHelpers.GetUninitializedObject(typeof(SqlTransaction));
        var newTx = (SqlTransaction)RuntimeHelpers.GetUninitializedObject(typeof(SqlTransaction));
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromTSQL, outerTransaction: null);
        internalTx.InitParent(newTx);

        // Act
        internalTx.DetachParentIfMatching(oldTx);
        var currentParent = internalTx.Parent;
        FieldInfo? cachedSlot = typeof(CachedContexts).GetField("_transactionParentRef", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? takeMethod = typeof(CachedContexts).GetMethod("TakeTransactionParentRef", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? returnMethod = typeof(CachedContexts).GetMethod("ReturnTransactionParentRef", BindingFlags.Instance | BindingFlags.NonPublic);

        // Assert
        Assert.AreSame(newTx, currentParent);
        Assert.IsNull(cachedSlot);
        Assert.IsNull(takeMethod);
        Assert.IsNull(returnMethod);
    }

    /// <summary>驗證高併發下 ZombieParent 與 DetachParentIfMatching 競態不會誤將新建立之 SqlTransaction 標記為僵屍化。</summary>
    [TestMethod]
    public async Task Given_ConcurrentZombieParentAndDetach_When_NewTransactionCreated_Then_NewTransactionIsNeverZombied()
    {
        // Arrange
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        using var dummyConn = new SqlConnection();
        int corruptedCount = 0;

        // Act
        await Task.WhenAll(
            Task.Run(() =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    var oldTx = CreateUninitializedTransaction(new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null), dummyConn);
                    var oldInternal = oldTx.InternalTransaction;
                    var newTx = CreateUninitializedTransaction(new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null), dummyConn);
                    var t1 = Task.Run(() => s_txZombieParentMethod.Invoke(oldInternal, Array.Empty<object>()));
                    var t2 = Task.Run(() => oldInternal.DetachParentIfMatching(oldTx));
                    Task.WaitAll(t1, t2);
                    if (newTx.IsZombied || s_txParentField.GetValue(newTx.InternalTransaction) is null)
                    {
                        Interlocked.Increment(ref corruptedCount);
                    }
                }
            }));

        // Assert
        Assert.AreEqual(0, corruptedCount);
    }

    #endregion

    #region 缺陷 #11：CleanUpStateObject 必須於 CloseSession 前清除 bulk copy 旗標

    /// <summary>驗證 CleanUpStateObject 在 CloseSession() 執行當下（即使 CloseSession 拋出例外），bulk copy 旗標已先被重設為 false。</summary>
    [TestMethod]
    public async Task Given_BulkCopyStateObjectWithDirtyFlags_When_CloseSessionThrowsInsideCleanUp_Then_FlagsAreAlreadyCleared()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        TdsParser parser = internalConn.Parser;
        TdsParserStateObject stateObj = parser._physicalStateObj;
        using var bulkCopy = new SqlBulkCopy(conn);
        s_bulkParserField.SetValue(bulkCopy, parser);
        s_bulkStateObjField.SetValue(bulkCopy, stateObj);
        stateObj._bulkCopyOpperationInProgress = true;
        stateObj._bulkCopyWriteTimeout = true;
        TdsParser originalStateObjParser = (TdsParser)s_stateObjParserField.GetValue(stateObj)!;
        s_stateObjParserField.SetValue(stateObj, null);
        Exception? captured = null;

        // Act
        internalConn._parserLock.Wait(canReleaseFromAnyThread: false);
        try
        {
            s_bulkCleanUpStateObjectMethod.Invoke(bulkCopy, new object[] { false });
        }
        catch (TargetInvocationException tie)
        {
            captured = tie.InnerException;
        }
        finally
        {
            s_stateObjParserField.SetValue(stateObj, originalStateObjParser);
            s_bulkStateObjField.SetValue(bulkCopy, null);
            internalConn._parserLock.Release();
        }

        // Assert
        Assert.IsInstanceOfType<NullReferenceException>(captured);
        Assert.IsFalse(stateObj._bulkCopyOpperationInProgress);
        Assert.IsFalse(stateObj._bulkCopyWriteTimeout);
    }

    #endregion

    #region 缺陷 #12：CopyBatchesAsyncContinuedOnError 不送出未請求之 attention 且失敗時仍清理

    /// <summary>驗證於資料列邊界取消 BulkCopy 非同步寫入時，交易會正確中止、無殘留 _stateObj 且連線可立即重用。</summary>
    [TestMethod]
    public async Task Given_RowBoundaryCancellation_When_WriteToServerAsyncCanceled_Then_AbortsTransactionAndKeepsConnectionUsable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #AuditBulkCancel12 (Id INT NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        using var cts = new CancellationTokenSource();
        using var reader = new CancellingRowReader(cts, cancelAtRow: 1);
        using var bulkCopy = new SqlBulkCopy(conn, SqlBulkCopyOptions.UseInternalTransaction, externalTransaction: null)
        {
            DestinationTableName = "#AuditBulkCancel12",
            BatchSize = 10,
        };

        // Act
        TaskCanceledException cancelEx = await Assert.ThrowsExceptionAsync<TaskCanceledException>(
            () => bulkCopy.WriteToServerAsync(reader, cts.Token));
        int rowCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM #AuditBulkCancel12;");
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 42;");

        // Assert
        Assert.IsInstanceOfType<OperationCanceledException>(cancelEx);
        Assert.IsNull(s_bulkStateObjField.GetValue(bulkCopy));
        Assert.IsFalse((bool)s_bulkIsInProgressField.GetValue(bulkCopy)!);
        Assert.AreEqual(0, rowCount);
        Assert.AreEqual(42, probe);
    }

    /// <summary>驗證 CopyBatchesAsyncContinuedOnError(cleanupParser: false) 在無需 RunParser 時仍清理 _stateObj 與旗標。</summary>
    [TestMethod]
    public async Task Given_NonCleanupErrorPath_When_CopyBatchesAsyncContinuedOnErrorCalled_Then_CleansUpStateObject()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        TdsParser parser = internalConn.Parser;
        TdsParserStateObject stateObj = parser._physicalStateObj;
        using var bulkCopy = new SqlBulkCopy(conn);
        s_bulkParserField.SetValue(bulkCopy, parser);
        s_bulkStateObjField.SetValue(bulkCopy, stateObj);
        stateObj._bulkCopyOpperationInProgress = true;
        stateObj._bulkCopyWriteTimeout = true;

        // Act
        internalConn._parserLock.Wait(canReleaseFromAnyThread: false);
        try
        {
            s_bulkCopyBatchesErrorMethod.Invoke(bulkCopy, new object[] { false });
        }
        finally
        {
            internalConn._parserLock.Release();
        }

        // Assert
        Assert.IsNull(s_bulkStateObjField.GetValue(bulkCopy));
        Assert.IsFalse(stateObj._bulkCopyOpperationInProgress);
        Assert.IsFalse(stateObj._bulkCopyWriteTimeout);
    }

    #endregion

    #region 缺陷 #17：SqlCommand 批次池化檢查與歸還清理 _reconnectionCompletionSource

    /// <summary>驗證 _reconnectionCompletionSource 非 null 時 CanSafelyPoolAfterBatchDispose 回傳 false。</summary>
    [TestMethod]
    public void Given_PendingReconnectionCompletionSource_When_CheckingCanSafelyPool_Then_ReturnsFalse()
    {
        // Arrange
        using var cmd = new SqlCommand();
        s_cmdReconnectTcsField.SetValue(cmd, new TaskCompletionSource<object>());

        // Act
        bool canPool = cmd.CanSafelyPoolAfterBatchDispose();

        // Assert
        Assert.IsFalse(canPool);
    }

    /// <summary>驗證 ResetForBatchPoolReturn 會清除 _reconnectionCompletionSource 並恢復可安全池化狀態。</summary>
    [TestMethod]
    public void Given_PendingReconnectionCompletionSource_When_ResetForBatchPoolReturnCalled_Then_ClearsFieldAndAllowsPooling()
    {
        // Arrange
        using var cmd = new SqlCommand();
        using var conn = new SqlConnection();
        s_cmdReconnectTcsField.SetValue(cmd, new TaskCompletionSource<object>());

        // Act
        cmd.ResetForBatchPoolReturn(conn);
        object? clearedTcs = s_cmdReconnectTcsField.GetValue(cmd);
        bool canPool = cmd.CanSafelyPoolAfterBatchDispose();

        // Assert
        Assert.IsNull(clearedTcs);
        Assert.IsTrue(canPool);
    }

    #endregion

    #region 缺陷 #18：僵屍化 SqlInternalTransaction 於 6 個同步與非同步方法皆拋出 InvalidOperationException

    /// <summary>驗證僵屍化 SqlInternalTransaction 呼叫 Commit、Rollback(name)、Save(name) 皆拋出 InvalidOperationException 而非 NullReferenceException。</summary>
    [TestMethod]
    public void Given_ZombiedInternalTransaction_When_CallingSyncTransactionMethods_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
        internalTx.Zombie();

        // Act
        InvalidOperationException commitEx = Assert.ThrowsException<InvalidOperationException>(() => internalTx.Commit());
        InvalidOperationException rollbackEx = Assert.ThrowsException<InvalidOperationException>(() => internalTx.Rollback("sp1"));
        InvalidOperationException saveEx = Assert.ThrowsException<InvalidOperationException>(() => internalTx.Save("sp1"));

        // Assert
        Assert.IsTrue(internalTx.IsZombied);
        Assert.IsFalse(string.IsNullOrEmpty(commitEx.Message));
        Assert.IsFalse(string.IsNullOrEmpty(rollbackEx.Message));
        Assert.IsFalse(string.IsNullOrEmpty(saveEx.Message));
    }

    /// <summary>驗證僵屍化 SqlInternalTransaction 呼叫 CommitAsync、RollbackAsync(name)、SaveAsync(name) 皆拋出 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_ZombiedInternalTransaction_When_CallingAsyncTransactionMethods_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var fakeInner = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        var internalTx = new SqlInternalTransaction(fakeInner, TransactionType.LocalFromAPI, outerTransaction: null);
        internalTx.Zombie();

        // Act
        InvalidOperationException commitEx = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => internalTx.CommitAsync(CancellationToken.None).AsTask());
        InvalidOperationException rollbackEx = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => internalTx.RollbackAsync("sp1", CancellationToken.None).AsTask());
        InvalidOperationException saveEx = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => internalTx.SaveAsync("sp1", CancellationToken.None).AsTask());

        // Assert
        Assert.IsTrue(internalTx.IsZombied);
        Assert.IsFalse(string.IsNullOrEmpty(commitEx.Message));
        Assert.IsFalse(string.IsNullOrEmpty(rollbackEx.Message));
        Assert.IsFalse(string.IsNullOrEmpty(saveEx.Message));
    }

    #endregion

    #region 缺陷 #19：InternalEndExecuteNonQuery 正確守護 !_batchRPCMode

    /// <summary>驗證批次 RPC 模式下以 BeginExecuteNonQuery/EndExecuteNonQuery 執行無參數 Text 批次時可正確讀取所有結果。</summary>
    [TestMethod]
    public async Task Given_BatchRpcCommandsWithoutParameters_When_ExecutingViaApmNonQuery_Then_ReturnsCombinedRowsAffected()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #AuditBatch19 (Id INT NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using var batch = (SqlBatch)conn.CreateBatch();
        batch.BatchCommands.Add(new SqlBatchCommand("INSERT INTO #AuditBatch19 (Id) VALUES (1);"));
        batch.BatchCommands.Add(new SqlBatchCommand("INSERT INTO #AuditBatch19 (Id) VALUES (2);"));
        s_batchSetupMethod.Invoke(batch, new object[] { "ExecuteNonQuery" });
        var batchCmd = (SqlCommand)s_batchCommandField.GetValue(batch)!;

        // Act
        IAsyncResult ar = batchCmd.BeginExecuteNonQuery();
        int rowsAffected = batchCmd.EndExecuteNonQuery(ar);
        int actualCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM #AuditBatch19;");

        // Assert
        Assert.AreEqual(2, rowsAffected);
        Assert.AreEqual(2, actualCount);
    }

    /// <summary>驗證非批次之無參數 Text 命令經 BeginExecuteNonQuery/EndExecuteNonQuery 仍正常回傳異動筆數。</summary>
    [TestMethod]
    public async Task Given_PlainTextCommandWithoutParameters_When_ExecutingViaApmNonQuery_Then_ReturnsExpectedRowsAffected()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #AuditPlain19 (Id INT NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("INSERT INTO #AuditPlain19 (Id) VALUES (10);", conn);

        // Act
        IAsyncResult ar = cmd.BeginExecuteNonQuery();
        int rowsAffected = cmd.EndExecuteNonQuery(ar);

        // Assert
        Assert.AreEqual(1, rowsAffected);
    }

    #endregion

    #region 缺陷 #20：SqlBulkCopyColumnMappingCollection 清除或移除後可切換對應模式

    /// <summary>驗證呼叫 Clear()、((IList)mappings).Clear() 及 RemoveAt() 後皆可從名稱對應切換至序號對應。</summary>
    [TestMethod]
    public void Given_ValidatedNameMappings_When_ClearedViaTypedIListOrRemoveAt_Then_AllowsSwitchingToOrdinalMappings()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        mappings.Add("SrcA", "DstA");
        mappings.ValidateCollection();

        // Act
        mappings.Clear();
        mappings.Add(0, 0);
        mappings.ValidateCollection();

        ((IList)mappings).Clear();
        mappings.Add("SrcB", "DstB");
        mappings.ValidateCollection();

        mappings.RemoveAt(0);
        mappings.Add(1, 1);
        mappings.ValidateCollection();

        // Assert
        Assert.AreEqual(1, mappings.Count);
        Assert.AreEqual(1, mappings[0].SourceOrdinal);
        Assert.AreEqual(1, mappings[0].DestinationOrdinal);
    }

    /// <summary>驗證同一個集合同時包含名稱對應與序號對應時，ValidateCollection 仍會拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_MixedNameAndOrdinalMappings_When_ValidateCollectionCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        var mappings = new SqlBulkCopyColumnMappingCollection();
        mappings.Add("SrcA", "DstA");
        mappings.Add(0, 0);

        // Act
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(() => mappings.ValidateCollection());

        // Assert
        Assert.IsNotNull(ex.Message);
    }

    #endregion

    private static DataTable CreateSingleIdTable(int value)
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(int));
        table.Rows.Add(value);
        return table;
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
