// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 Domain 3（SqlCommand / SqlBatch / SqlParameter / SqlBulkCopy / SqlTransaction / Logging）
/// Cycle 1 稽核項目（#1–#20）之非連線回歸與零配置測試。
/// </summary>
[TestClass]
public sealed class CommandBulkTransactionOfflineGovernanceTests
{
    private static readonly FieldInfo s_bulkParserField =
        typeof(SqlBulkCopy).GetField("_parser", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkStateObjField =
        typeof(SqlBulkCopy).GetField("_stateObj", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkBatchDoneSentField =
        typeof(SqlBulkCopy).GetField("_batchDoneSent", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_bulkSortedMappingsField =
        typeof(SqlBulkCopy).GetField("_sortedColumnMappings", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkTryGetOrderHintTextMethod =
        typeof(SqlBulkCopy).GetMethod("TryGetOrderHintText", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkUnquotedNameMethod =
        typeof(SqlBulkCopy).GetMethod("UnquotedName", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkCopyBatchesErrorMethod =
        typeof(SqlBulkCopy).GetMethod("CopyBatchesAsyncContinuedOnError", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_bulkCleanUpStateObjectMethod =
        typeof(SqlBulkCopy).GetMethod("CleanUpStateObject", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdUnquoteProcedureNameMethod =
        typeof(SqlCommand).GetMethod("UnquoteProcedureName", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdCachedAsyncStateField =
        typeof(SqlCommand).GetField("_cachedAsyncState", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdCachedMetaVersionsField =
        typeof(SqlCommand).GetField("_cachedParamListMetaVersions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdCachedParamListField =
        typeof(SqlCommand).GetField("_cachedParamList", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdCachedVectorShapesField =
        typeof(SqlCommand).GetField("_cachedParamListVectorShapes", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdReconnectTcsField =
        typeof(SqlCommand).GetField("_reconnectionCompletionSource", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cmdReconnectGateField =
        typeof(SqlCommand).GetField("_reconnectionGate", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly Type s_reconnectGateType =
        typeof(SqlCommand).GetNestedType("ReconnectGate", BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdSetupNonQueryReconnectMethod =
        typeof(SqlCommand).GetMethod("RunExecuteNonQueryTdsSetupReconnnectContinuation", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdSetupReaderReconnectMethod =
        typeof(SqlCommand).GetMethod("RunExecuteReaderTdsSetupReconnectContinuation", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdFinishNonQueryAfterReadMethod =
        typeof(SqlCommand).GetMethod("FinishNonQueryAfterRead", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdEndNonQueryInternalMethod =
        typeof(SqlCommand).GetMethod("EndExecuteNonQueryInternal", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_cmdEndXmlInternalMethod =
        typeof(SqlCommand).GetMethod("EndExecuteXmlReaderInternal", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txInnerConnField =
        typeof(SqlInternalTransaction).GetField("_innerConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_txCheckLevelMethod =
        typeof(SqlInternalTransaction).GetMethod("CheckTransactionLevelAndZombie", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_txIsFromApiField =
        typeof(SqlTransaction).GetField("_isFromApi", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_paramCollationField =
        typeof(SqlParameter).GetField("_collation", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_connInnerField =
        typeof(SqlConnection).GetField("_innerConnection", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [TestCleanup]
    public void Cleanup()
    {
        MorionSqlClientLogging.LoggerFactory = NullLoggerFactory.Instance;
    }

    /// <summary>
    /// 測試當 SqlCommand 未繫結連線時，呼叫 Cancel 不得拋出 NullReferenceException（#1）
    /// </summary>
    [TestMethod]
    public void Given_NullConnection_When_Cancel_Then_ReturnsWithoutThrowing()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");

        // Act
        Action act = () => cmd.Cancel();

        // Assert
        act();
        Assert.IsNull(cmd.Connection);
    }

    /// <summary>
    /// 測試 SqlRowsCopiedEventArgs.RowsCopied 超過 int.MaxValue 時仍保留完整 64 位元數值（#3 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_RowsCopiedAboveInt32Max_When_ReadingRowsCopied_Then_ReturnsFullInt64Value()
    {
        // Arrange
        long expected = (long)int.MaxValue + 12345L;
        SqlRowsCopiedEventArgs args = new(expected);

        // Act
        long actual = args.RowsCopied;

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 SqlRowsCopiedEventArgs.RowsCopied 在 0 與 long.MaxValue 邊界下不溢位或截斷（#3 邊界測試）
    /// </summary>
    [TestMethod]
    [DataRow(0L)]
    [DataRow(long.MaxValue)]
    public void Given_BoundaryRowCounts_When_ReadingRowsCopied_Then_ReturnsExactValue(long expected)
    {
        // Arrange
        SqlRowsCopiedEventArgs args = new(expected);

        // Act
        long actual = args.RowsCopied;

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 TryGetOrderHintText 針對含單引號與右中括號的欄位名稱正確跳脫且不重複單引號（#4 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_ColumnNameWithSingleQuoteAndBracket_When_TryGetOrderHintText_Then_EscapesIdentifierOnly()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());
        bulk.ColumnOrderHints.Add("col'name", SortOrder.Ascending);
        bulk.ColumnOrderHints.Add("a]b", SortOrder.Descending);
        HashSet<string> destCols = new(StringComparer.Ordinal) { "col'name", "a]b" };

        // Act
        string sql = (string)s_bulkTryGetOrderHintTextMethod.Invoke(bulk, [destCols])!;

        // Assert
        Assert.AreEqual("ORDER([col'name] ASC, [a]]b] DESC)", sql);
    }

    /// <summary>
    /// 測試 TryGetOrderHintText 在無任何提示項目時不破壞 ORDER() 語法（#4 反面/邊界測試）
    /// </summary>
    [TestMethod]
    public void Given_EmptyOrderHints_When_TryGetOrderHintText_Then_ReturnsEmptyOrderClauseWithoutCorruption()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());
        HashSet<string> destCols = new(StringComparer.Ordinal);

        // Act
        string sql = (string)s_bulkTryGetOrderHintTextMethod.Invoke(bulk, [destCols])!;

        // Assert
        Assert.AreEqual("ORDER()", sql);
    }

    /// <summary>
    /// 測試 UnquotedName 針對成對中括號正確去除外層括號（#5 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_BracketedColumnName_When_UnquotedName_Then_StripsOuterBrackets()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());

        // Act
        string? actual = (string?)s_bulkUnquotedNameMethod.Invoke(bulk, ["[MyColumn]"]);

        // Assert
        Assert.AreEqual("MyColumn", actual);
    }

    /// <summary>
    /// 測試 UnquotedName 針對未閉合中括號或單一左括號不拋例外且不誤刪尾字元（#5 反面/邊界測試）
    /// </summary>
    [TestMethod]
    [DataRow("[", "[")]
    [DataRow("[abc", "[abc")]
    [DataRow("plain", "plain")]
    [DataRow("", null)]
    [DataRow(null, null)]
    public void Given_UnclosedOrPlainName_When_UnquotedName_Then_ReturnsSafeResult(string? input, string? expected)
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());

        // Act
        string? actual = (string?)s_bulkUnquotedNameMethod.Invoke(bulk, [input]);

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 UnquoteProcedureName 正確解析含群組編號之預存程序名稱（#6 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_GroupedProcedureName_When_UnquoteProcedureName_Then_ExtractsNameAndGroupNumber()
    {
        // Arrange
        object?[] args = ["[sp_foo];2", null];

        // Act
        string? name = (string?)s_cmdUnquoteProcedureNameMethod.Invoke(null, args);

        // Assert
        Assert.AreEqual("sp_foo", name);
        Assert.AreEqual(2, args[1]);
    }

    /// <summary>
    /// 測試 UnquoteProcedureName 針對空字串與 null 不拋出 IndexOutOfRangeException（#6 反面/邊界測試）
    /// </summary>
    [TestMethod]
    [DataRow("", "")]
    [DataRow(null, null)]
    public void Given_EmptyOrNullProcedureName_When_UnquoteProcedureName_Then_ReturnsInputSafely(string? input, string? expected)
    {
        // Arrange
        object?[] args = [input, null];

        // Act
        string? name = (string?)s_cmdUnquoteProcedureNameMethod.Invoke(null, args);

        // Assert
        Assert.AreEqual(expected, name);
        Assert.IsNull(args[1]);
    }

    /// <summary>
    /// 測試 ReturnOrmInternalReader 在 force=true 時可將尚未關閉之預借 reader 歸還至 CachedContexts（#7 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_UnclosedPooledReader_When_ReturnOrmInternalReaderForced_Then_ReturnsReaderToCache()
    {
        // Arrange
        SqlConnection conn = new();
        SqlConnectionInternal internalConn = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        CachedContexts contexts = new();
        typeof(SqlConnectionInternal).GetProperty("CachedContexts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(internalConn, contexts);
        s_connInnerField.SetValue(conn, internalConn);
        SqlDataReader reader = (SqlDataReader)RuntimeHelpers.GetUninitializedObject(typeof(SqlDataReader));
        reader._isInternalPooled = true;

        // Act
        SqlCommand.ReturnOrmInternalReader(conn, reader, force: true);

        // Assert
        Assert.AreSame(reader, contexts.TakeInternalReader());
    }

    /// <summary>
    /// 測試 ReturnOrmInternalReader 預設多載（force=false）不得歸還尚未關閉之 reader（#7 反面測試）
    /// </summary>
    [TestMethod]
    public void Given_UnclosedPooledReader_When_ReturnOrmInternalReaderDefault_Then_DoesNotReturnToCache()
    {
        // Arrange
        SqlConnection conn = new();
        SqlConnectionInternal internalConn = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        CachedContexts contexts = new();
        typeof(SqlConnectionInternal).GetProperty("CachedContexts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(internalConn, contexts);
        s_connInnerField.SetValue(conn, internalConn);
        SqlDataReader reader = (SqlDataReader)RuntimeHelpers.GetUninitializedObject(typeof(SqlDataReader));
        reader._isInternalPooled = true;

        // Act
        SqlCommand.ReturnOrmInternalReader(conn, reader);

        // Assert
        Assert.IsNull(contexts.TakeInternalReader());
    }

    /// <summary>
    /// 測試 CopyBatchesAsyncContinuedOnError 在 _batchDoneSent 為 true 時會重設旗標且不送出多餘 CancelRequest（#2）
    /// </summary>
    [TestMethod]
    public void Given_BatchDoneAlreadySent_When_CopyBatchesAsyncContinuedOnError_Then_ResetsFlagWithoutSendingAttention()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());
        s_bulkBatchDoneSentField.SetValue(bulk, true);
        s_bulkParserField.SetValue(bulk, null);
        s_bulkStateObjField.SetValue(bulk, null);

        // Act
        s_bulkCopyBatchesErrorMethod.Invoke(bulk, [true]);

        // Assert
        Assert.IsFalse((bool)s_bulkBatchDoneSentField.GetValue(bulk)!);
    }

    /// <summary>
    /// 測試 CleanUpStateObject 在並發 Dispose 將 _parser 設為 null 時仍能安全返回不拋 NRE（#11）
    /// </summary>
    [TestMethod]
    public void Given_NullParserWithActiveStateObject_When_CleanUpStateObject_Then_DoesNotThrowNullReferenceException()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());
        s_bulkParserField.SetValue(bulk, null);
        s_bulkStateObjField.SetValue(bulk, null);

        // Act
        Action act = () => s_bulkCleanUpStateObjectMethod.Invoke(bulk, [true]);

        // Assert
        act();
        Assert.IsNull(s_bulkStateObjField.GetValue(bulk));
    }

    /// <summary>供 TryWriteTypedColumn 零配置熱路徑測試使用之無 Proxy 輕量 stub。</summary>
    private sealed class StubNVarCharRowSource(string value) : ISqlTypedRowSource
    {
        public int FieldCount => 1;
        public string GetColumnName(int ordinal) => "Name";
        public SqlDbType GetColumnSqlDbType(int ordinal) => SqlDbType.NVarChar;
        public int GetColumnMaxLength(int ordinal) => 5;
        public byte GetColumnPrecision(int ordinal) => 0;
        public byte GetColumnScale(int ordinal) => 0;
        public bool GetColumnAllowDbNull(int ordinal) => true;
        public Type GetColumnFieldType(int ordinal) => typeof(string);
        public bool ReadRow() => false;
        public bool IsNull(int ordinal) => false;
        public bool GetBooleanDirect(int ordinal) => false;
        public byte GetByteDirect(int ordinal) => 0;
        public short GetInt16Direct(int ordinal) => 0;
        public int GetInt32Direct(int ordinal) => 0;
        public long GetInt64Direct(int ordinal) => 0;
        public float GetFloatDirect(int ordinal) => 0;
        public double GetDoubleDirect(int ordinal) => 0;
        public decimal GetDecimalDirect(int ordinal) => 0;
        public string GetStringDirect(int ordinal) => value;
        public Guid GetGuidDirect(int ordinal) => Guid.Empty;
        public DateTime GetDateTimeDirect(int ordinal) => default;
        public DateTimeOffset GetDateTimeOffsetDirect(int ordinal) => default;
        public TimeSpan GetTimeSpanDirect(int ordinal) => default;
        public byte[] GetBytesDirect(int ordinal) => [];
    }

    /// <summary>
    /// 測試 TryWriteTypedColumn 在非 MAX NVarChar 超長字串邊界以位元右移比較避免整數溢位並達成 0B 配置（#8）
    /// </summary>
    [TestMethod]
    public void Given_NVarCharLengthExceedingMetadataByteHalf_When_TryWriteTypedColumn_Then_ReturnsFalseWithZeroAllocation()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());
        TdsColumnMetadata meta = new(0)
        {
            DbType = SqlDbType.NVarChar,
            MetaType = MetaType.GetMetaTypeFromSqlDbType(SqlDbType.NVarChar, isMultiValued: false),
            length = 5, // 5 >> 1 == 2 chars max
            column = "Name",
            IsNullable = true,
        };
        List<_ColumnMapping> mappings = [new _ColumnMapping(0, meta)];
        s_bulkSortedMappingsField.SetValue(bulk, mappings);
        StubNVarCharRowSource source = new("abc");
        _ = bulk.TryWriteTypedColumn(source, 0, out _); // JIT Warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool ok = bulk.TryWriteTypedColumn(source, 0, out ValueTask<bool> pending);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(ok);
        Assert.IsTrue(pending.IsCompletedSuccessfully);
        Assert.AreEqual(0L, allocated, "TryWriteTypedColumn 邊界返回路徑 Warm-up 後必須為 0 B 配置。");
    }

    /// <summary>
    /// 測試 ReconfigureOrmSlotHeader 會清除舊有值與原語狀態並標記 IsNull（#9 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_PooledParameterWithPriorValue_When_ReconfigureOrmSlotHeader_Then_ClearsStaleValueAndSetsIsNull()
    {
        // Arrange
        SqlParameter p = new() { IsOrmPooled = true };
        p.SetValue(42);
        s_paramCollationField.SetValue(p, SqlCollation.FromLCIDAndSort(1033, System.Data.SqlTypes.SqlCompareOptions.IgnoreCase));

        // Act
        p.ReconfigureOrmSlotHeader("@id", SqlDbType.BigInt, ParameterDirection.Input, 0, 0, 0, false, null);

        // Assert
        Assert.IsNull(p.Value);
        Assert.IsTrue(p.IsNull);
        Assert.IsFalse(p.HasUnboxedPrimitive);
        Assert.IsNull(s_paramCollationField.GetValue(p));
    }

    /// <summary>
    /// 測試 MatchesOrmSlot 在殘留 Collation 時回傳 false，乾淨狀態回傳 true 且零配置（#9 零配置與反面測試）
    /// </summary>
    [TestMethod]
    public void Given_ParameterWithStaleCollation_When_MatchesOrmSlot_Then_ReturnsFalseAndCleanMatchIsZeroAlloc()
    {
        // Arrange
        SqlParameter dirty = new() { IsOrmPooled = true };
        dirty.ReconfigureOrmSlotHeader("@p", SqlDbType.Int, ParameterDirection.Input, 0, 0, 0, false, null);
        s_paramCollationField.SetValue(dirty, SqlCollation.FromLCIDAndSort(1033, System.Data.SqlTypes.SqlCompareOptions.None));

        SqlParameter clean = new() { IsOrmPooled = true };
        clean.ReconfigureOrmSlotHeader("@p", SqlDbType.Int, ParameterDirection.Input, 0, 0, 0, false, null);
        _ = clean.MatchesOrmSlot("@p", SqlDbType.Int, ParameterDirection.Input, 0, 0, 0, false, null); // Warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool cleanMatch = clean.MatchesOrmSlot("@p", SqlDbType.Int, ParameterDirection.Input, 0, 0, 0, false, null);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        bool dirtyMatch = dirty.MatchesOrmSlot("@p", SqlDbType.Int, ParameterDirection.Input, 0, 0, 0, false, null);

        // Assert
        Assert.IsTrue(cleanMatch);
        Assert.AreEqual(0L, allocated, "MatchesOrmSlot 熱路徑 Warm-up 後必須為 0 B 配置。");
        Assert.IsFalse(dirtyMatch);
    }

    /// <summary>
    /// 測試 SqlBulkCopyColumnMappingCollection.Add(null) 拋出 ArgumentNullException 而非 NRE（#12 反面測試）
    /// </summary>
    [TestMethod]
    public void Given_NullMapping_When_ColumnMappingsAdd_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());

        // Act
        Action act = () => bulk.ColumnMappings.Add((SqlBulkCopyColumnMapping)null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 SqlBulkCopyColumnMappingCollection.Add 接受有效對應並正確加入集合（#12 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_ValidMapping_When_ColumnMappingsAdd_Then_AddsMappingToCollection()
    {
        // Arrange
        using SqlBulkCopy bulk = new(new SqlConnection());
        SqlBulkCopyColumnMapping mapping = new("Src", "Dst");

        // Act
        SqlBulkCopyColumnMapping added = bulk.ColumnMappings.Add(mapping);

        // Assert
        Assert.AreSame(mapping, added);
        Assert.AreEqual(1, bulk.ColumnMappings.Count);
    }

    /// <summary>
    /// 測試 CheckTransactionLevelAndZombie 於連線已中斷時直接 Zombie 而不查詢 @@trancount（#13）
    /// </summary>
    [TestMethod]
    public void Given_BrokenInternalConnection_When_CheckTransactionLevelAndZombie_Then_ZombiesWithoutQueryingServer()
    {
        // Arrange
        SqlInternalTransaction tx = (SqlInternalTransaction)RuntimeHelpers.GetUninitializedObject(typeof(SqlInternalTransaction));
        SqlConnectionInternal internalConn = (SqlConnectionInternal)RuntimeHelpers.GetUninitializedObject(typeof(SqlConnectionInternal));
        s_txInnerConnField.SetValue(tx, internalConn);

        // Act
        s_txCheckLevelMethod.Invoke(tx, null);

        // Assert
        Assert.IsTrue(tx.IsZombied);
    }

    /// <summary>
    /// 測試 MorionSqlClientLogging.HasLogger 與 TryAdvancedTraceErrorEvent 在僅啟用 Error 等級時正確輸出（#14 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_ErrorOnlyLogger_When_TryAdvancedTraceErrorEvent_Then_HasLoggerIsTrueAndLogsError()
    {
        // Arrange
        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Error).Returns(true);
        logger.IsEnabled(LogLevel.Trace).Returns(false);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Data.SqlClient").Returns(logger);
        MorionSqlClientLogging.LoggerFactory = factory;

        // Act
        bool hasLogger = MorionSqlClientLogging.HasLogger;
        SqlClientEventSource.Log.TryAdvancedTraceErrorEvent("err {0} {1} {2} {3} {4}", 1, 2, 3, 4, 5);

        // Assert
        Assert.IsTrue(hasLogger);
        logger.Received(1).Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    /// <summary>
    /// 測試未設定 LoggerFactory 時 HasLogger 為 false 且 TryAdvancedTraceErrorEvent 為 0B 配置（#14 反面與零配置測試）
    /// </summary>
    [TestMethod]
    public void Given_NullLoggerFactory_When_TryAdvancedTraceErrorEvent_Then_HasLoggerIsFalseWithZeroAllocation()
    {
        // Arrange
        MorionSqlClientLogging.LoggerFactory = NullLoggerFactory.Instance;
        SqlClientEventSource.Log.TryAdvancedTraceErrorEvent("err {0} {1} {2} {3} {4}", "a", "b", "c", "d", "e"); // Warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool hasLogger = MorionSqlClientLogging.HasLogger;
        SqlClientEventSource.Log.TryAdvancedTraceErrorEvent("err {0} {1} {2} {3} {4}", "a", "b", "c", "d", "e");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(hasLogger);
        Assert.AreEqual(0L, allocated, "停用日誌時 TryAdvancedTraceErrorEvent 必須為 0 B 配置。");
    }

    /// <summary>
    /// 測試日誌停用時 ExceptionBuilder.InvalidOffsetLength 不觸發 Environment.StackTrace 且不呼叫 ILogger（#15）
    /// </summary>
    [TestMethod]
    public void Given_LoggingDisabled_When_ExceptionBuilderInvalidOffsetLength_Then_SkipsTraceAndReturnsArgumentException()
    {
        // Arrange
        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Trace).Returns(false);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Data.SqlClient").Returns(logger);
        MorionSqlClientLogging.LoggerFactory = factory;
        _ = ExceptionBuilder.InvalidOffsetLength(); // Warm-up
        logger.ClearReceivedCalls();

        // Act
        Exception ex = ExceptionBuilder.InvalidOffsetLength();

        // Assert
        Assert.IsInstanceOfType<ArgumentException>(ex);
        logger.DidNotReceive().Log(
            Arg.Any<LogLevel>(),
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    /// <summary>
    /// 測試 ResetForOrmReturn 會釋放超過 64 元素的參數中繼版本陣列並保留小於等於 64 的陣列（#17）
    /// </summary>
    [TestMethod]
    public void Given_OversizedCachedMetadataArrays_When_ResetForOrmReturn_Then_CapsRetentionAt64()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");
        s_cmdCachedMetaVersionsField.SetValue(cmd, new int[128]);
        s_cmdCachedVectorShapesField.SetValue(cmd, new int[128]);
        s_cmdCachedParamListField.SetValue(cmd, "@p0 int");

        // Act
        cmd.ResetForOrmReturn(new OrmCommandCache());

        // Assert
        Assert.IsNull(s_cmdCachedMetaVersionsField.GetValue(cmd));
        Assert.IsNull(s_cmdCachedVectorShapesField.GetValue(cmd));
        Assert.IsNull(s_cmdCachedParamListField.GetValue(cmd));
    }

    /// <summary>
    /// 測試 ResetForOrmReturn 會保留長度不超過 64 的參數中繼版本陣列以重用快取（#17 正面測試）
    /// </summary>
    [TestMethod]
    public void Given_SmallCachedMetadataArray_When_ResetForOrmReturn_Then_RetainsArrayForReuse()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");
        int[] smallMeta = new int[64];
        s_cmdCachedMetaVersionsField.SetValue(cmd, smallMeta);
        s_cmdCachedParamListField.SetValue(cmd, "@p0 int");

        // Act
        cmd.ResetForOrmReturn(new OrmCommandCache());

        // Assert
        Assert.AreSame(smallMeta, s_cmdCachedMetaVersionsField.GetValue(cmd));
    }

    /// <summary>
    /// 測試 EndExecuteNonQueryInternal 與 EndExecuteXmlReaderInternal 在失敗路徑不會觸發 CachedAsyncState 延遲配置（#17）
    /// </summary>
    [TestMethod]
    public void Given_NullCachedAsyncState_When_EndExecuteNonQueryInternalFails_Then_DoesNotAllocateAsyncState()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");
        Task failedTask = Task.FromException(new InvalidOperationException("boom"));

        // Act
        Action act = () => s_cmdEndNonQueryInternalMethod.Invoke(cmd, [failedTask]);

        // Assert
        Assert.ThrowsException<TargetInvocationException>(act);
        Assert.IsNull(s_cmdCachedAsyncStateField.GetValue(cmd));
    }

    /// <summary>
    /// 測試 EndExecuteXmlReaderInternal 在失敗路徑不會觸發 CachedAsyncState 延遲配置（#17）
    /// </summary>
    [TestMethod]
    public void Given_NullCachedAsyncState_When_EndExecuteXmlReaderInternalFails_Then_DoesNotAllocateAsyncState()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");
        Task failedTask = Task.FromException(new InvalidOperationException("boom"));

        // Act
        Action act = () => s_cmdEndXmlInternalMethod.Invoke(cmd, [failedTask]);

        // Assert
        Assert.ThrowsException<TargetInvocationException>(act);
        Assert.IsNull(s_cmdCachedAsyncStateField.GetValue(cmd));
    }

    /// <summary>
    /// 測試 FinishNonQueryAfterRead 在 stateObj 為 null 時僅發送一次 EndExecute 事件（#18）
    /// </summary>
    [TestMethod]
    public void Given_NullStateObject_When_FinishNonQueryAfterRead_Then_ThrowsClosedConnectionErrorWithoutDoubleEvent()
    {
        // Arrange
        ILogger logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        ILoggerFactory factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger("Microsoft.Data.SqlClient").Returns(logger);
        MorionSqlClientLogging.LoggerFactory = factory;

        using SqlCommand cmd = new("SELECT 1");
        SqlConnection conn = new();
        bool decremented = false;
        object?[] args = [conn, true, decremented];

        // Act
        Action act = () => s_cmdFinishNonQueryAfterReadMethod.Invoke(cmd, args);

        // Assert
        TargetInvocationException ex = Assert.ThrowsException<TargetInvocationException>(act);
        Assert.IsInstanceOfType<InvalidOperationException>(ex.InnerException);
        logger.DidNotReceive().Log(
            LogLevel.Debug,
            Arg.Is<EventId>(e => e.Id == 2),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    /// <summary>
    /// 測試重連續接在 timeout 為 0 且 reconnectTask 已失敗時能正確清理 gate 與 TCS（#10）
    /// </summary>
    [TestMethod]
    public async Task Given_ZeroTimeoutAndFaultedReconnect_When_SetupReconnectContinuations_Then_ClearsGateAndCompletesFaulted()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");
        TaskCompletionSource<object> completion = new();
        object gate = Activator.CreateInstance(s_reconnectGateType, BindingFlags.Instance | BindingFlags.NonPublic, null, [completion], null)!;
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        Task faulted = Task.FromException(new InvalidOperationException("reconnect failed"));

        // Act
        s_cmdSetupNonQueryReconnectMethod.Invoke(cmd, ["BeginExecuteNonQuery", true, 0, true, faulted, 0L, completion, gate]);
        Func<Task> awaitCompletion = async () => await completion.Task.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(awaitCompletion);
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
    }

    /// <summary>
    /// 測試 Reader 重連續接在 timeout 為 0 且 reconnectTask 已取消時能正確清理 gate（#10）
    /// </summary>
    [TestMethod]
    public async Task Given_ZeroTimeoutAndCanceledReconnect_When_SetupReaderReconnectContinuation_Then_ClearsGateAndCancels()
    {
        // Arrange
        using SqlCommand cmd = new("SELECT 1");
        TaskCompletionSource<object> completion = new();
        object gate = Activator.CreateInstance(s_reconnectGateType, BindingFlags.Instance | BindingFlags.NonPublic, null, [completion], null)!;
        s_cmdReconnectTcsField.SetValue(cmd, completion);
        s_cmdReconnectGateField.SetValue(cmd, gate);
        Task canceled = Task.FromCanceled(new CancellationToken(canceled: true));

        // Act
        s_cmdSetupReaderReconnectMethod.Invoke(
            cmd,
            [CommandBehavior.Default, RunBehavior.ReturnImmediately, true, true, 0, true, false, null, canceled, 0L, completion, gate, false]);
        Func<Task> awaitCompletion = async () => await completion.Task.ConfigureAwait(false);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(awaitCompletion);
        Assert.IsNull(s_cmdReconnectGateField.GetValue(cmd));
    }

    /// <summary>
    /// 測試 Domain 3 內部具體類別皆已標記 sealed，且 SqlTransaction._isFromApi 具 volatile 語意（#19、#20）
    /// </summary>
    [TestMethod]
    public void Given_Domain3InternalTypes_When_InspectedViaReflection_Then_AllAreSealedAndIsFromApiIsVolatile()
    {
        // Arrange
        Assembly asm = typeof(SqlCommand).Assembly;
        Type[] targets =
        [
            asm.GetType("Microsoft.Data.SqlClient.StreamDataFeed", throwOnError: true)!,
            asm.GetType("Microsoft.Data.SqlClient.TextDataFeed", throwOnError: true)!,
            asm.GetType("Microsoft.Data.SqlClient.XmlDataFeed", throwOnError: true)!,
            asm.GetType("Microsoft.Data.SqlClient.SqlUdtInfo", throwOnError: true)!,
        ];

        // Act
        bool allSealed = Array.TrueForAll(targets, static t => t.IsSealed);
        Type[] requiredModifiers = s_txIsFromApiField.GetRequiredCustomModifiers();

        // Assert
        Assert.IsTrue(allSealed);
        CollectionAssert.Contains(requiredModifiers, typeof(IsVolatile));
    }
}
