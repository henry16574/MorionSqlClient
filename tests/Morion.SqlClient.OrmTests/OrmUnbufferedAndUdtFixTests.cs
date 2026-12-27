// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供 UDT 短名稱碰撞測試使用之 dbo schema 型別（SQL 名稱與另一型別之 CLR 短名稱相同）。</summary>
public struct Fix28DboSqlCollisionUdt
{
    public int Value;
}

/// <summary>供 UDT 短名稱碰撞測試使用之 sales schema 型別（CLR 短名稱刻意與 dbo SQL 短名稱重疊）。</summary>
public struct Fix28SharedShortName
{
    public int Value;
}

/// <summary>供無 schema CLR 短名稱退回測試使用之 dbo schema SQL 短名稱碰撞型別。</summary>
public struct Fix28DboOnlySqlUdt
{
    public int Value;
}

/// <summary>供無 schema CLR 短名稱退回測試使用之無 schema 型別。</summary>
public struct Fix28SchemaLessClrName
{
    public int Value;
}

/// <summary>
/// 驗證融合非同步資源歸還（#15）、非緩衝讀取器清理順序（#26）、
/// 非緩衝與 Grid 串流 <c>ResolveOrdinals</c> 失敗後狀態保護（#27），
/// 以及 <see cref="SqlUdtRegistry"/> 跨 schema 短名稱查找（#28）之回歸測試。
/// </summary>
[TestClass]
public sealed class OrmUnbufferedAndUdtFixTests
{
    private static int s_throwingReadCalls;
    private static int s_countingResolveCalls;
    private static int s_countingReadCalls;

    private readonly struct ThrowingOrdinalMaterializer : ISqlOrmFastMaterializer<int, int>
    {
        public int ResolveOrdinals(in SqlOrmRowAccessor accessor)
            => throw new InvalidOperationException("Simulated ordinal resolution failure.");

        public int Read(in SqlOrmRowAccessor accessor, in int ordinals)
        {
            Interlocked.Increment(ref s_throwingReadCalls);
            return accessor.Reader.GetInt32(ordinals);
        }
    }

    private readonly struct CountingIntMaterializer : ISqlOrmFastMaterializer<int, int>
    {
        public int ResolveOrdinals(in SqlOrmRowAccessor accessor)
        {
            Interlocked.Increment(ref s_countingResolveCalls);
            return 0;
        }

        public int Read(in SqlOrmRowAccessor accessor, in int ordinals)
        {
            Interlocked.Increment(ref s_countingReadCalls);
            return accessor.Reader.GetInt32(ordinals);
        }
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
            static () => default(T),
            static (_, _) => { },
            static _ => default(T),
            static _ => 4);
        return new SqlUdtRegistration<T>(
            baseReg,
            static () => default(T),
            static (Stream _, in T _) => { },
            static _ => default(T),
            static (in T _) => 4,
            static _ => default(T),
            static (in T _, Span<byte> _, out int bw) => { bw = 0; return false; });
    }

    private static void RegisterFix28CollisionPair()
    {
        SqlUdtRegistry.Register(CreateStructUdtReg<Fix28DboSqlCollisionUdt>("dbo.Fix28SharedShortName"));
        SqlUdtRegistry.Register(CreateStructUdtReg<Fix28SharedShortName>("sales.ActualSalesPayload"));
    }

    [TestInitialize]
    public void ResetCounters()
    {
        s_throwingReadCalls = 0;
        s_countingResolveCalls = 0;
        s_countingReadCalls = 0;
    }

    #region 融合非同步路徑例外與資源歸還驗證（#15）

    /// <summary>驗證 CompleteQueryOneFusedNoCancelAsync 在材質化失敗時仍透過 finally 歸還集區化命令且後續查詢可重用。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndAsyncDelay_When_FusedOneNoCancelMaterializerThrows_Then_ReturnsPooledCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        Func<Task> act = () => SqlOrmRuntime.StartQueryOneFastAsync<int, object?, int, ThrowingOrdinalMaterializer>(
            conn, cmd1, param: null, readBack: null, tvpReaders: null,
            CommandBehavior.SingleResult, throwIfEmpty: false, throwIfMultiple: false, CancellationToken.None);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, s_throwingReadCalls);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 2;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQueryOneFusedGeneralAsync 在材質化失敗時仍歸還集區化命令且不觸發 readBack。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionWithCancelToken_When_FusedOneGeneralMaterializerThrows_Then_ReturnsCommandAndSkipsReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        bool readBackCalled = false;
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        Func<Task> act = () => SqlOrmRuntime.StartQueryOneFastAsync<int, object?, int, ThrowingOrdinalMaterializer>(
            conn, cmd1, param: null, readBack: (_, _) => readBackCalled = true, tvpReaders: null,
            CommandBehavior.SingleResult, throwIfEmpty: false, throwIfMultiple: false, cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.IsFalse(readBackCalled);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 2;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQueryListFusedNoCancelAsync 在材質化失敗時仍歸還集區化命令並維持連線可用。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndAsyncDelay_When_FusedListNoCancelMaterializerThrows_Then_ReturnsPooledCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        Func<Task> act = () => SqlOrmRuntime.StartQueryListFastAsync<int, object?, int, ThrowingOrdinalMaterializer>(
            conn, cmd1, param: null, readBack: null, tvpReaders: null,
            CommandBehavior.SingleResult, CancellationToken.None);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, s_throwingReadCalls);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 2;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQueryListFusedGeneralAsync 在正常完成時回傳完整清單並歸還集區化命令且執行 readBack。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionWithCancelToken_When_FusedListGeneralSucceeds_Then_ReturnsRowsRunsReadBackAndReturnsCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        bool readBackCalled = false;
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 10 UNION ALL SELECT 20;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        List<int> rows = await SqlOrmRuntime.StartQueryListFastAsync<int, object?, int, CountingIntMaterializer>(
            conn, cmd1, param: null, readBack: (_, _) => readBackCalled = true, tvpReaders: null,
            CommandBehavior.SingleResult, cts.Token);

        // Assert
        CollectionAssert.AreEqual(new[] { 10, 20 }, rows);
        Assert.IsTrue(readBackCalled);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 30;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQuerySinkFusedNoCancelAsync 在材質化失敗時仍歸還集區化命令。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndAsyncDelay_When_FusedSinkNoCancelMaterializerThrows_Then_ReturnsPooledCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var sink = new List<int>();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        Func<Task> act = () => SqlOrmRuntime.StartQueryEachStateFastAsync<int, List<int>, object?, int, ThrowingOrdinalMaterializer>(
            conn, cmd1, sink, static (item, list) => list.Add(item), param: null, readBack: null, tvpReaders: null,
            CommandBehavior.SingleResult, CancellationToken.None);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, sink.Count);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 2;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQuerySinkFusedGeneralAsync 在材質化失敗時仍歸還集區化命令且不觸發 readBack。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionWithCancelToken_When_FusedSinkGeneralMaterializerThrows_Then_ReturnsCommandAndSkipsReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        bool readBackCalled = false;
        var sink = new List<int>();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        Func<Task> act = () => SqlOrmRuntime.StartQueryEachStateFastAsync<int, List<int>, object?, int, ThrowingOrdinalMaterializer>(
            conn, cmd1, sink, static (item, list) => list.Add(item), param: null, readBack: (_, _) => readBackCalled = true,
            tvpReaders: null, CommandBehavior.SingleResult, cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.IsFalse(readBackCalled);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 2;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQueryIntoMemoryFusedAsync 在正常完成時寫入所有列、執行 readBack 並歸還集區化命令（#8）。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionWithCancelToken_When_FusedIntoMemoryGeneralSucceeds_Then_WritesRowsRunsReadBackAndReturnsCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        bool readBackCalled = false;
        int[] buffer = new int[4];
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 10 UNION ALL SELECT 20;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        int written = await SqlOrmRuntime.StartQueryIntoMemoryFastAsync<int, object?, int, CountingIntMaterializer>(
            conn, cmd1, buffer, param: null, readBack: (_, _) => readBackCalled = true,
            tvpReaders: null, CommandBehavior.SingleResult, cts.Token);

        // Assert
        Assert.AreEqual(2, written);
        Assert.AreEqual(10, buffer[0]);
        Assert.AreEqual(20, buffer[1]);
        Assert.IsTrue(readBackCalled);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 30;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 CompleteQueryIntoMemoryFusedAsync 在材質化失敗時仍透過巢狀 finally 歸還集區化命令且不觸發 readBack（#8）。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionWithCancelToken_When_FusedIntoMemoryGeneralMaterializerThrows_Then_ReturnsCommandAndSkipsReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        using var cts = new CancellationTokenSource();
        bool readBackCalled = false;
        int[] buffer = new int[4];
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1;", transaction: null, commandTimeout: null, commandType: CommandType.Text);

        // Act
        Func<Task> act = async () => _ = await SqlOrmRuntime.StartQueryIntoMemoryFastAsync<int, object?, int, ThrowingOrdinalMaterializer>(
            conn, cmd1, buffer, param: null, readBack: (_, _) => readBackCalled = true,
            tvpReaders: null, CommandBehavior.SingleResult, cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, s_throwingReadCalls);
        Assert.IsFalse(readBackCalled);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(
            conn, "SELECT 2;", transaction: null, commandTimeout: null, commandType: CommandType.Text);
        Assert.AreSame(cmd1, cmd2);
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
    }

    /// <summary>驗證 MorionSqlExtensions.QueryIntoAsync(Memory) 緩衝區不足時仍歸還讀取器與集區化命令且跳過 readBack（#8）。</summary>
    [TestMethod]
    public async Task Given_ShortMemoryBuffer_When_QueryIntoAsyncMemoryThrows_Then_ReturnsCommandAndReaderRemainsUsable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string sql = "SELECT 1 UNION ALL SELECT 2; SET @OutVal = 99;";
        var dp = new SqlDynamicParameters(1).Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        int[] buffer = new int[1];
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);

        // Act
        Func<Task> act = async () => _ = await MorionSqlExtensions.QueryIntoAsync<int>(conn, sql, buffer.AsMemory(), dp);

        // Assert
        await Assert.ThrowsExceptionAsync<ArgumentException>(act);
        Assert.AreEqual(0, dp.Get<int>("OutVal"));
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 3;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
        int followUp = await MorionSqlExtensions.QueryIntoAsync<int>(conn, "SELECT 42;", buffer.AsMemory());
        Assert.AreEqual(1, followUp);
        Assert.AreEqual(42, buffer[0]);
    }

    /// <summary>驗證 MorionSqlExtensions.QueryIntoAsync(List) 正常讀取時寫入所有列並回讀輸出參數與歸還命令（#8）。</summary>
    [TestMethod]
    public async Task Given_MultiRowQuery_When_QueryIntoAsyncListSucceeds_Then_AppendsRowsAndReturnsPooledCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string sql = "SELECT 5 UNION ALL SELECT 6; SET @OutVal = 12;";
        var dp = new SqlDynamicParameters(1).Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        var list = new List<int>(2);
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);

        // Act
        int added = await MorionSqlExtensions.QueryIntoAsync<int>(conn, sql, list, dp);

        // Assert
        Assert.AreEqual(2, added);
        CollectionAssert.AreEqual(new[] { 5, 6 }, list);
        Assert.AreEqual(12, dp.Get<int>("OutVal"));
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
    }

    /// <summary>驗證 MorionSqlExtensions.QueryEachAsync(Action) 在回呼拋例外時仍釋放讀取器並歸還集區化命令（#8）。</summary>
    [TestMethod]
    public async Task Given_ThrowingRowCallback_When_QueryEachAsyncThrows_Then_ReturnsCommandAndReaderRemainsUsable()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string sql = "SELECT 1 UNION ALL SELECT 2;";
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);

        // Act
        Func<Task> act = () => MorionSqlExtensions.QueryEachAsync<int>(
            conn, sql, static _ => throw new InvalidOperationException("Simulated callback failure."));

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
        int sum = await MorionSqlExtensions.QueryAggregateAsync<int, int>(conn, sql, 0, static (acc, row) => acc + row);
        Assert.AreEqual(3, sum);
    }

    /// <summary>驗證 MorionSqlExtensions.QueryEachAsync(TState) 在回呼拋例外時仍歸還讀取器與命令並維持連線可用（#8）。</summary>
    [TestMethod]
    public async Task Given_ThrowingStateCallback_When_QueryEachAsyncWithStateThrows_Then_ReturnsCommandAndSkipsReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string sql = "SELECT 1 UNION ALL SELECT 2; SET @OutVal = 55;";
        var dp = new SqlDynamicParameters(1).Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);

        // Act
        Func<Task> act = () => MorionSqlExtensions.QueryEachAsync<int, int>(
            conn, sql, state: 10, static (_, _) => throw new InvalidOperationException("Simulated state callback failure."), dp);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, dp.Get<int>("OutVal"));
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
    }

    /// <summary>驗證 MorionSqlExtensions.QueryAggregateAsync 在累加函式拋例外時仍歸還讀取器與命令且跳過 readBack（#8）。</summary>
    [TestMethod]
    public async Task Given_ThrowingAccumulator_When_QueryAggregateAsyncThrows_Then_ReturnsCommandAndSkipsReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string sql = "SELECT 10 UNION ALL SELECT 20; SET @OutVal = 66;";
        var dp = new SqlDynamicParameters(1).Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);

        // Act
        Func<Task> act = () => MorionSqlExtensions.QueryAggregateAsync<int, int>(
            conn, sql, 0, static (_, _) => throw new InvalidOperationException("Simulated accumulator failure."), dp);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, dp.Get<int>("OutVal"));
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
    }

    /// <summary>驗證 SqlOrmUnbufferedQuery 透過非同步 readVt 取得讀取器後提前釋放，仍正確釋放並歸還讀取器與命令（#13）。</summary>
    [TestMethod]
    public async Task Given_AsyncDelayedMultiRowQuery_When_SqlOrmUnbufferedQueryDisposedAfterFirstRow_Then_ReturnsReaderAndCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);
        bool readBackCalled = false;
        var query = new SqlOrmUnbufferedQuery<int, object?, int, CountingIntMaterializer>(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 10 UNION ALL SELECT 20 UNION ALL SELECT 30;",
            param: null, transaction: null, commandTimeout: null, commandType: CommandType.Text,
            expectSlotBinding: false, bind: null, readBack: (_, _) => readBackCalled = true);
        _ = await query.MoveNextAsync();
        int first = query.Current;

        // Act
        await query.DisposeAsync();

        // Assert
        Assert.AreEqual(10, first);
        Assert.IsTrue(readBackCalled);
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
        int followUp = await MorionSqlExtensions.QueryAggregateAsync<int, int>(conn, "SELECT 7;", 0, static (a, b) => a + b);
        Assert.AreEqual(7, followUp);
    }

    /// <summary>驗證 SqlOrmUnbufferedQuery 在非同步 readVt 階段發生 SQL 例外時，應中止並歸還命令且維持連線可用（#13）。</summary>
    [TestMethod]
    public async Task Given_AsyncDelayedThrowingQuery_When_SqlOrmUnbufferedQueryFirstMoveNextThrows_Then_AbortsAndReturnsCommand()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        SqlCommand pooled = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        SqlOrmRuntime.ReturnCommand(conn, pooled);
        bool readBackCalled = false;
        await using var query = new SqlOrmUnbufferedQuery<int, object?, int, CountingIntMaterializer>(
            conn, "WAITFOR DELAY '00:00:00.02'; THROW 50000, 'Simulated server error', 1;",
            param: null, transaction: null, commandTimeout: null, commandType: CommandType.Text,
            expectSlotBinding: false, bind: null, readBack: (_, _) => readBackCalled = true);

        // Act
        Func<Task> act = async () => _ = await query.MoveNextAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<SqlException>(act);
        await query.DisposeAsync();
        Assert.IsFalse(readBackCalled);
        SqlCommand reused = SqlOrmRuntime.RentCommand(conn, "SELECT 0;", null, null, CommandType.Text);
        Assert.AreSame(pooled, reused);
        SqlOrmRuntime.ReturnCommand(conn, reused);
        int followUp = await MorionSqlExtensions.QueryAggregateAsync<int, int>(conn, "SELECT 9;", 0, static (a, b) => a + b);
        Assert.AreEqual(9, followUp);
    }

    #endregion

    #region 非緩衝串流清理與 ResolveOrdinals 失敗防護（#26, #27）

    /// <summary>驗證 SqlOrmUnbufferedQuery 首次 MoveNextAsync 在 ResolveOrdinals 拋例外時不得呼叫 Read 且釋放後不得觸發 readBack。</summary>
    [TestMethod]
    public async Task Given_ThrowingOrdinalMaterializer_When_SqlOrmUnbufferedQueryFirstMoveNextAsync_Then_ThrowsWithoutReadOrReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        bool readBackCalled = false;
        await using var query = new SqlOrmUnbufferedQuery<int, object?, int, ThrowingOrdinalMaterializer>(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1 UNION ALL SELECT 2;",
            param: null, transaction: null, commandTimeout: null, commandType: CommandType.Text,
            expectSlotBinding: false, bind: null, readBack: (_, _) => readBackCalled = true);

        // Act
        Func<Task> act = async () => _ = await query.MoveNextAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        await query.DisposeAsync();
        Assert.AreEqual(0, s_throwingReadCalls);
        Assert.IsFalse(readBackCalled);
    }

    /// <summary>驗證 SqlOrmUnbufferedQuery 在 ResolveOrdinals 失敗進入 faulted 狀態後，後續 MoveNextAsync 應直接回傳 false 且不呼叫 Read。</summary>
    [TestMethod]
    public async Task Given_FaultedSqlOrmUnbufferedQuery_When_MoveNextAsyncCalledAgain_Then_ReturnsFalseWithoutCallingRead()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var query = new SqlOrmUnbufferedQuery<int, object?, int, ThrowingOrdinalMaterializer>(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 1 UNION ALL SELECT 2;",
            param: null, transaction: null, commandTimeout: null, commandType: CommandType.Text,
            expectSlotBinding: false, bind: null, readBack: null);
        try
        {
            _ = await query.MoveNextAsync();
            Assert.Fail("Expected InvalidOperationException from ResolveOrdinals.");
        }
        catch (InvalidOperationException)
        {
        }

        // Act
        bool moved = await query.MoveNextAsync();

        // Assert
        Assert.IsFalse(moved);
        Assert.AreEqual(0, s_throwingReadCalls);
    }

    /// <summary>驗證 SqlOrmUnbufferedQuery 正常多列串流僅解析一次欄位索引並依序回傳所有列。</summary>
    [TestMethod]
    public async Task Given_MultiRowQuery_When_SqlOrmUnbufferedQueryEnumerated_Then_StreamsAllRowsAndResolvesOrdinalsOnce()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var query = new SqlOrmUnbufferedQuery<int, object?, int, CountingIntMaterializer>(
            conn, "WAITFOR DELAY '00:00:00.02'; SELECT 10 UNION ALL SELECT 20 UNION ALL SELECT 30;",
            param: null, transaction: null, commandTimeout: null, commandType: CommandType.Text,
            expectSlotBinding: false, bind: null, readBack: null);
        var items = new List<int>(3);

        // Act
        await foreach (int v in query)
        {
            items.Add(v);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { 10, 20, 30 }, items);
        Assert.AreEqual(1, s_countingResolveCalls);
        Assert.AreEqual(3, s_countingReadCalls);
    }

    /// <summary>驗證 SqlOrmUnbufferedQuery 在 0 列結果集且延後設定 _started 時，仍會執行 FinishReadBackAsync 並回讀輸出參數。</summary>
    [TestMethod]
    public async Task Given_ZeroRowQueryWithReadBack_When_SqlOrmUnbufferedQueryEnumerated_Then_YieldsEmptyAndExecutesReadBack()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var dp = new SqlDynamicParameters(1).Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        var query = new SqlOrmUnbufferedQuery<int, SqlDynamicParameters, int, CountingIntMaterializer>(
            conn, "SELECT 1 WHERE 1 = 0; SET @OutVal = 77;",
            param: dp, transaction: null, commandTimeout: null, commandType: CommandType.Text,
            expectSlotBinding: false,
            bind: static (SqlCommand c, SqlDynamicParameters p, ref List<DbDataReader>? _) => p.ApplyTo(c),
            readBack: static (SqlCommand c, SqlDynamicParameters p) => p.ReadBackFrom(c));
        var items = new List<int>();

        // Act
        await foreach (int v in query)
        {
            items.Add(v);
        }

        // Assert
        Assert.AreEqual(0, items.Count);
        Assert.AreEqual(77, dp.Get<int>("OutVal"));
    }

    /// <summary>驗證 SqlOrmGridUnbufferedQuery 首次 MoveNextAsync 在 ResolveOrdinals 拋例外時不得呼叫 Read。</summary>
    [TestMethod]
    public async Task Given_ThrowingOrdinalMaterializer_When_SqlOrmGridUnbufferedQueryFirstMoveNextAsync_Then_ThrowsWithoutCallingRead()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 1 UNION ALL SELECT 2;");
        await using var stream = new SqlOrmGridUnbufferedQuery<int, int, ThrowingOrdinalMaterializer>(grid);

        // Act
        Func<Task> act = async () => _ = await stream.MoveNextAsync();

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
        Assert.AreEqual(0, s_throwingReadCalls);
    }

    /// <summary>驗證 SqlOrmGridUnbufferedQuery 在 ResolveOrdinals 失敗後進入 faulted 狀態，後續 MoveNextAsync 直接回傳 false。</summary>
    [TestMethod]
    public async Task Given_FaultedSqlOrmGridUnbufferedQuery_When_MoveNextAsyncCalledAgain_Then_ReturnsFalseWithoutCallingRead()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 1 UNION ALL SELECT 2;");
        await using var stream = new SqlOrmGridUnbufferedQuery<int, int, ThrowingOrdinalMaterializer>(grid);
        try
        {
            _ = await stream.MoveNextAsync();
            Assert.Fail("Expected InvalidOperationException from ResolveOrdinals.");
        }
        catch (InvalidOperationException)
        {
        }

        // Act
        bool moved = await stream.MoveNextAsync();

        // Assert
        Assert.IsFalse(moved);
        Assert.AreEqual(0, s_throwingReadCalls);
    }

    /// <summary>驗證 SqlOrmGridUnbufferedQuery 遇已取消權杖拋例外後會標記 faulted，後續 MoveNextAsync 短路回傳 false。</summary>
    [TestMethod]
    public async Task Given_PreCanceledToken_When_SqlOrmGridUnbufferedQueryCalledTwice_Then_SecondCallReturnsFalse()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 1 UNION ALL SELECT 2;");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var stream = new SqlOrmGridUnbufferedQuery<int, int, CountingIntMaterializer>(grid, cts.Token);
        try
        {
            _ = await stream.MoveNextAsync();
            Assert.Fail("Expected OperationCanceledException.");
        }
        catch (OperationCanceledException)
        {
        }

        // Act
        bool moved = await stream.MoveNextAsync();

        // Assert
        Assert.IsFalse(moved);
        Assert.AreEqual(0, s_countingResolveCalls);
    }

    /// <summary>驗證 SqlOrmGridUnbufferedQuery 正常多列結果集僅解析一次欄位索引並依序輸出全部資料。</summary>
    [TestMethod]
    public async Task Given_MultiRowGridResultSet_When_SqlOrmGridUnbufferedQueryEnumerated_Then_StreamsAllRowsAndResolvesOrdinalsOnce()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using SqlGridReader grid = await conn.QueryMultipleAsync("SELECT 11 UNION ALL SELECT 22 UNION ALL SELECT 33;");
        var stream = new SqlOrmGridUnbufferedQuery<int, int, CountingIntMaterializer>(grid);
        var items = new List<int>(3);

        // Act
        await foreach (int v in stream)
        {
            items.Add(v);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { 11, 22, 33 }, items);
        Assert.AreEqual(1, s_countingResolveCalls);
        Assert.AreEqual(3, s_countingReadCalls);
    }

    #endregion

    #region SqlUdtRegistry 跨 schema 短名稱查找驗證（#28）

    /// <summary>驗證 dbo SQL 短名稱撞名時，查詢 sales schema 仍應繼續比對 CLR 短名稱並命中 sales 型別。</summary>
    [TestMethod]
    public void Given_SqlShortNameInDboAndClrShortNameInSales_When_TryGetByNameWithSalesSchema_Then_ResolvesClrShortNameUdt()
    {
        // Arrange
        RegisterFix28CollisionPair();

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("sales.Fix28SharedShortName", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(Fix28SharedShortName), reg.ClrType);
    }

    /// <summary>驗證 dbo SQL 短名稱撞名時，以方括號查詢 [sales].[Fix28SharedShortName] 亦應命中 sales CLR 短名稱型別。</summary>
    [TestMethod]
    public void Given_SqlShortNameInDboAndClrShortNameInSales_When_TryGetByNameWithBracketedSalesSchema_Then_ResolvesClrShortNameUdt()
    {
        // Arrange
        RegisterFix28CollisionPair();

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("[sales].[Fix28SharedShortName]", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(Fix28SharedShortName), reg.ClrType);
    }

    /// <summary>驗證 dbo SQL 短名稱撞名時，查詢相符之 dbo.Fix28SharedShortName 仍應優先命中 SQL 短名稱型別。</summary>
    [TestMethod]
    public void Given_SqlShortNameInDboAndClrShortNameInSales_When_TryGetByNameWithDboSchema_Then_ResolvesSqlShortNameUdt()
    {
        // Arrange
        RegisterFix28CollisionPair();

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("dbo.Fix28SharedShortName", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(Fix28DboSqlCollisionUdt), reg.ClrType);
    }

    /// <summary>驗證查詢 schema 與 SQL 短名稱及 CLR 短名稱候選皆不相符時（hr），應回傳 false 且不得跨 schema 誤配。</summary>
    [TestMethod]
    public void Given_SqlShortNameInDboAndClrShortNameInSales_When_TryGetByNameWithMismatchedHrSchema_Then_ReturnsFalse()
    {
        // Arrange
        RegisterFix28CollisionPair();

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("hr.Fix28SharedShortName", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsFalse(matched);
        Assert.IsNull(reg);
    }

    /// <summary>驗證 dbo SQL 短名稱不符時，若 CLR 短名稱候選本身未指定 schema，仍可正確退回命中該無 schema 型別。</summary>
    [TestMethod]
    public void Given_SqlShortNameInDboAndSchemaLessClrShortName_When_TryGetByNameWithOtherSchema_Then_ResolvesSchemaLessClrUdt()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Fix28DboOnlySqlUdt>("dbo.Fix28SchemaLessClrName"));
        SqlUdtRegistry.Register(CreateStructUdtReg<Fix28SchemaLessClrName>("Fix28SchemaLessAlias"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("analytics.Fix28SchemaLessClrName", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(Fix28SchemaLessClrName), reg.ClrType);
    }

    #endregion
}
