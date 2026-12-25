using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>第五輪測試用之編譯期註冊值型別 UDT（實作 INullable 與 Null 哨兵）。</summary>
[SqlUdt(Format = Format.Native, SqlName = "dbo.Round5AttrPointUdt")]
public struct Round5AttrPointUdt : INullable
{
    public int X;
    public int Y;
    public byte IsNullFlag;

    public bool IsNull => IsNullFlag != 0;

    public static Round5AttrPointUdt Null => new() { IsNullFlag = 1 };
}

/// <summary>第五輪測試用之執行期強型別註冊值型別 UDT。</summary>
public struct Round5RegisteredPointUdt : INullable
{
    public int X;
    public int Y;
    private bool _isNull;

    public bool IsNull => _isNull;

    public static Round5RegisteredPointUdt Null => new() { _isNull = true };
}

/// <summary>第五輪測試用之僅透過非泛型 SqlUdtRegistration 註冊之值型別 UDT。</summary>
public struct Round5UntypedOnlyUdt : INullable
{
    public int Code;
    private bool _isNull;

    public bool IsNull => _isNull;

    public static Round5UntypedOnlyUdt Null => new() { _isNull = true };
}

/// <summary>第五輪測試用之具 IsNull=true 靜態哨兵實例之參考型別 UDT。</summary>
public sealed class Round5RegisteredClassSentinelUdt : INullable
{
    private readonly bool _isNull;

    public Round5RegisteredClassSentinelUdt()
    {
    }

    private Round5RegisteredClassSentinelUdt(bool isNull) => _isNull = isNull;

    public string? Tag { get; init; }

    public bool IsNull => _isNull;

    public static Round5RegisteredClassSentinelUdt Null { get; } = new(isNull: true);
}

/// <summary>第五輪測試用之無 INullable 哨兵（預設空值為 CLR null）之參考型別 UDT。</summary>
public sealed class Round5RegisteredClassClrNullUdt
{
    public string? Label { get; init; }
}

/// <summary>第五輪測試用之未註冊自訂 INullable 結構（不得被誤判為已知純量）。</summary>
public struct Round5UnregisteredNullableStruct : INullable
{
    public int Value;
    private bool _isNull;

    public bool IsNull => _isNull;

    public static Round5UnregisteredNullableStruct Null => new() { _isNull = true };
}

/// <summary>第五輪測試用之一般雙段名稱 UDT（供 ANSI 雙引號查詢驗證）。</summary>
public struct Round5AnsiSchemaPointUdt
{
    public int X;
}

/// <summary>第五輪測試用之以 ANSI 雙引號雙段名稱註冊之 UDT。</summary>
public struct Round5DoubleQuotedRegUdt
{
    public int X;
}

/// <summary>第五輪測試用之單段含字面點號雙引號名稱 UDT。</summary>
public struct Round5DottedQuotedUdt
{
    public int X;
}

/// <summary>第五輪測試用之含雙引號跳脫字元（""）名稱之 UDT。</summary>
public struct Round5EscapedQuoteUdt
{
    public int X;
}

/// <summary>第五輪測試用之雙引號識別碼內含逗號之 UDT。</summary>
public struct Round5CommaQuotedUdt
{
    public int X;
}

/// <summary>第五輪測試用之雙引號跨 Schema 隔離防禦 UDT。</summary>
public struct Round5CrossSchemaIsolatedUdt
{
    public int X;
}

/// <summary>
/// 驗證第五輪審查修復之融合 ORM Reader 同步完成 writeTask 清理、UDT/SqlTypes 空值哨兵、
/// 丟棄命令參數解綁與非輸入參數防複製、ANSI 雙引號 UDT 識別碼解析及 ZeroAlloc 實體欄位索引回歸測試。
/// </summary>
[TestClass]
public sealed class OrmUdtAuditRound5Tests
{
    private static SqlUdtRegistration<T> CreateStructUdtReg<T>(string sqlName, Func<T>? getNull = null) where T : struct
    {
        Func<T> nullFactory = getNull ?? (static () => default);
        var baseReg = new SqlUdtRegistration(
            typeof(T),
            sqlName,
            typeof(T).AssemblyQualifiedName!,
            Format.UserDefined,
            16,
            isFixedLength: false,
            isByteOrdered: false,
            () => nullFactory(),
            static (_, _) => { },
            static _ => default(T),
            static _ => 4);
        return new SqlUdtRegistration<T>(
            baseReg,
            nullFactory,
            static (Stream _, in T _) => { },
            static _ => default(T),
            static (in T _) => 4,
            static _ => default(T),
            static (in T _, Span<byte> _, out int bw) => { bw = 0; return false; });
    }

    private static SqlUdtRegistration<T> CreateClassUdtReg<T>(string sqlName, Func<T> getNull) where T : class
    {
        var baseReg = new SqlUdtRegistration(
            typeof(T),
            sqlName,
            typeof(T).AssemblyQualifiedName!,
            Format.UserDefined,
            64,
            isFixedLength: false,
            isByteOrdered: false,
            () => getNull()!,
            static (_, _) => { },
            _ => getNull()!,
            static _ => 8);
        return new SqlUdtRegistration<T>(
            baseReg,
            getNull,
            static (Stream _, in T _) => { },
            _ => getNull(),
            static (in T _) => 8,
            _ => getNull(),
            static (in T _, Span<byte> _, out int bw) => { bw = 0; return false; });
    }

    #region 融合 ORM Reader TryStartOrmReaderFast 同步完成 writeTask 清理（#1）

    /// <summary>驗證已開啟連線上傳送多封包大參數且伺服器延遲回應時，QueryAsync 不會重複註冊活動結果或拋出 MARS 例外。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPayloadAndServerDelay_When_QueryAsyncCalledOnOpenConnection_Then_CompletesWithoutDuplicateActiveResult()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string payload = new('A', 24_000);

        // Act
        List<int> rows = await conn.QueryAsync<int>(
            "WAITFOR DELAY '00:00:00.02'; SELECT CAST(LEN(@Payload) AS INT);",
            new { Payload = payload });

        // Assert
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(24_000, rows[0]);
    }

    /// <summary>驗證已開啟連線上傳送多封包大參數且伺服器延遲回應時，QueryFirstOrDefaultAsync 可正常完成並回傳預期純量。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPayloadAndServerDelay_When_QueryFirstOrDefaultAsyncCalledOnOpenConnection_Then_ReturnsExpectedScalar()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string payload = new('B', 24_000);

        // Act
        int length = await conn.QueryFirstOrDefaultAsync<int>(
            "WAITFOR DELAY '00:00:00.02'; SELECT CAST(LEN(@Payload) AS INT);",
            new { Payload = payload });

        // Assert
        Assert.AreEqual(24_000, length);
    }

    /// <summary>驗證已開啟連線上傳送多封包大參數且伺服器延遲回應時，QueryIntoAsync(Memory) 零配置路徑可正常寫入結果。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPayloadAndServerDelay_When_QueryIntoAsyncMemoryCalledOnOpenConnection_Then_WritesExpectedCountAndValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string payload = new('C', 24_000);
        int[] buffer = new int[2];

        // Act
        int written = await conn.QueryIntoAsync<int>(
            "WAITFOR DELAY '00:00:00.02'; SELECT CAST(LEN(@Payload) AS INT);",
            buffer.AsMemory(),
            new { Payload = payload });

        // Assert
        Assert.AreEqual(1, written);
        Assert.AreEqual(24_000, buffer[0]);
    }

    /// <summary>驗證已開啟連線上傳送多封包大參數且伺服器延遲回應時，QueryEachAsync 可正常串流回呼每一列。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPayloadAndServerDelay_When_QueryEachAsyncCalledOnOpenConnection_Then_InvokesCallbackWithExpectedRow()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string payload = new('D', 24_000);
        var captured = new List<int>(1);

        // Act
        int count = await conn.QueryEachAsync<int, List<int>>(
            "WAITFOR DELAY '00:00:00.02'; SELECT CAST(LEN(@Payload) AS INT);",
            captured,
            static (item, list) => list.Add(item),
            new { Payload = payload });

        // Assert
        Assert.AreEqual(1, count);
        Assert.AreEqual(24_000, captured[0]);
    }

    /// <summary>驗證已開啟連線上傳送多封包大參數且伺服器延遲回應時，QueryUnbufferedAsync 非緩衝串流可正常列舉完成。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPayloadAndServerDelay_When_QueryUnbufferedAsyncEnumeratedOnOpenConnection_Then_StreamsExpectedRow()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string payload = new('E', 24_000);
        var items = new List<int>(1);

        // Act
        await foreach (int value in conn.QueryUnbufferedAsync<int>(
            "WAITFOR DELAY '00:00:00.02'; SELECT CAST(LEN(@Payload) AS INT);",
            new { Payload = payload }))
        {
            items.Add(value);
        }

        // Assert
        Assert.AreEqual(1, items.Count);
        Assert.AreEqual(24_000, items[0]);
    }

    /// <summary>驗證直接呼叫 TryStartOrmReaderFast 進入讀取階段時，任何同步完成的 writeTask 皆已清為 null 且不會留下殘留參考。</summary>
    [TestMethod]
    public async Task Given_MultiPacketPayloadAndServerDelay_When_TryStartOrmReaderFastEntersReadStage_Then_ClearsSynchronouslyCompletedWriteTaskToNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        SqlCommand cmd = SqlOrmRuntime.RentCommand(
            conn,
            "WAITFOR DELAY '00:00:00.02'; SELECT CAST(LEN(@Payload) AS INT);",
            transaction: null,
            commandTimeout: null,
            commandType: CommandType.Text,
            expectSlotBinding: true);
        SqlOrmRuntime.SetParam(cmd, 0, "@Payload", new string('F', 24_000));
        SqlOrmRuntime.TrimParameters(cmd, 1);

        // Act
        bool started = cmd.TryStartOrmReaderFast(
            CommandBehavior.SingleResult,
            CancellationToken.None,
            out SqlDataReader? reader,
            out ValueTask<bool> readVt,
            out Task? writeTask,
            out CancellationTokenRegistration reg,
            out bool completedSync);
        bool enteredReadStageWithNonNullWriteTask = conn.AsyncCommandInProgress && writeTask is not null;
        int actualLength;
        try
        {
            if (!completedSync)
            {
                if (writeTask is not null)
                {
                    reader = await cmd.CompleteOrmReaderAfterWriteInternalAsync(conn, reader!, writeTask, reg);
                }
                else
                {
                    bool decremented = false;
                    try
                    {
                        _ = await readVt;
                        reader = cmd.CompleteOrmReaderAfterReadCore(conn, ref decremented);
                        cmd.FinishOrmReaderCleanup(conn, reg);
                    }
                    catch
                    {
                        cmd.AbortOrmReaderOnError(conn, reader!, reg, decremented);
                        throw;
                    }
                }
            }

            _ = await reader!.ReadAsync();
            actualLength = reader.GetInt32(0);
            await reader.DisposeAsync();
            SqlCommand.ReturnOrmInternalReader(conn, reader);
        }
        finally
        {
            SqlOrmRuntime.ReturnCommand(conn, cmd);
        }

        // Assert
        Assert.IsTrue(started);
        Assert.IsFalse(enteredReadStageWithNonNullWriteTask);
        Assert.AreEqual(24_000, actualLength);
    }

    #endregion

    #region SqlOrmRuntime.NullScalarValue 與 IsKnownScalarType 防禦（#2 & #74/#75）

    /// <summary>驗證 ConvertScalar 對已註冊之非可空值型別 UDT 傳入 DBNull.Value 時回傳 IsNull=true 之 Null 哨兵而非 default。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForRegisteredValueTypeUdt_Then_ReturnsNullSentinelWithIsNullTrue()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg("dbo.Round5RegisteredPointUdt", static () => Round5RegisteredPointUdt.Null));

        // Act
        Round5RegisteredPointUdt result = SqlOrmRuntime.ConvertScalar<Round5RegisteredPointUdt>(DBNull.Value);

        // Assert
        Assert.IsTrue(result.IsNull);
    }

    /// <summary>驗證攔截路徑下 ExecuteScalarAsync&lt;Round5AttrPointUdt&gt; 查詢 SQL NULL 時回傳 IsNull=true 之型別 Null 哨兵。</summary>
    [TestMethod]
    public async Task Given_SelectNull_When_ExecuteScalarAsyncCalledForInterceptedValueTypeUdt_Then_ReturnsNullSentinelWithIsNullTrue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        Round5AttrPointUdt result = await conn.ExecuteScalarAsync<Round5AttrPointUdt>("SELECT NULL");

        // Assert
        Assert.IsTrue(result.IsNull);
    }

    /// <summary>驗證退回路徑（[MorionSqlAot(false)]）下 ExecuteScalarAsync 查詢 SQL NULL 時亦回傳值型別 UDT 之 Null 哨兵。</summary>
    [TestMethod]
    [MorionSqlAot(false)]
    public async Task Given_SelectNullWithAotDisabled_When_ExecuteScalarAsyncCalledForRegisteredValueTypeUdt_Then_ReturnsNullSentinelWithIsNullTrue()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg("dbo.Round5RegisteredPointUdt", static () => Round5RegisteredPointUdt.Null));
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        Round5RegisteredPointUdt result = await conn.ExecuteScalarAsync<Round5RegisteredPointUdt>("SELECT NULL");

        // Assert
        Assert.IsTrue(result.IsNull);
    }

    /// <summary>驗證可空包裝 Nullable&lt;UDT&gt; 傳入 DBNull.Value 時仍回傳 HasValue=false 之 null。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForNullableRegisteredValueTypeUdt_Then_ReturnsNullNullable()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg("dbo.Round5RegisteredPointUdt", static () => Round5RegisteredPointUdt.Null));

        // Act
        Round5RegisteredPointUdt? result = SqlOrmRuntime.ConvertScalar<Round5RegisteredPointUdt?>(DBNull.Value);

        // Assert
        Assert.IsFalse(result.HasValue);
    }

    /// <summary>驗證僅以非泛型 SqlUdtRegistration 註冊之值型別 UDT 於收到 DBNull.Value 時可透過 GetNull() 備援回傳 Null 哨兵。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForUntypedOnlyRegisteredValueTypeUdt_Then_ReturnsNullSentinelViaUntypedFallback()
    {
        // Arrange
        var untypedOnly = new SqlUdtRegistration(
            typeof(Round5UntypedOnlyUdt),
            "dbo.Round5UntypedOnlyUdt",
            typeof(Round5UntypedOnlyUdt).AssemblyQualifiedName!,
            Format.UserDefined,
            16,
            isFixedLength: false,
            isByteOrdered: false,
            static () => Round5UntypedOnlyUdt.Null,
            static (_, _) => { },
            static _ => default(Round5UntypedOnlyUdt),
            static _ => 4);
        SqlUdtRegistry.Register(untypedOnly);

        // Act
        Round5UntypedOnlyUdt result = SqlOrmRuntime.ConvertScalar<Round5UntypedOnlyUdt>(DBNull.Value);

        // Assert
        Assert.IsTrue(result.IsNull);
    }

    /// <summary>驗證已註冊且具備 IsNull=true 靜態哨兵之參考型別（class）UDT 於收到 DBNull.Value 時回傳該哨兵實例。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForRegisteredClassUdtWithNullSentinel_Then_ReturnsSentinelInstance()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateClassUdtReg("dbo.Round5ClassSentinelUdt", static () => Round5RegisteredClassSentinelUdt.Null));

        // Act
        Round5RegisteredClassSentinelUdt result = SqlOrmRuntime.ConvertScalar<Round5RegisteredClassSentinelUdt>(DBNull.Value);

        // Assert
        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsNull);
        Assert.AreSame(Round5RegisteredClassSentinelUdt.Null, result);
    }

    /// <summary>驗證已註冊但無 INullable 哨兵之參考型別（class）UDT 於收到 DBNull.Value 時維持回傳 CLR null。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForRegisteredClassUdtWithoutNullSentinel_Then_ReturnsClrNull()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateClassUdtReg<Round5RegisteredClassClrNullUdt>("dbo.Round5ClassClrNullUdt", static () => null!));

        // Act
        Round5RegisteredClassClrNullUdt? result = SqlOrmRuntime.ConvertScalar<Round5RegisteredClassClrNullUdt?>(DBNull.Value);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 ConvertScalar 對 SqlChars 與 SqlBytes 遇 DBNull.Value 時分別回傳 SqlChars.Null 與 SqlBytes.Null（而非 CLR null）。</summary>
    [TestMethod]
    public void Given_DbNullValue_When_ConvertScalarCalledForSqlCharsAndSqlBytes_Then_ReturnsValidNullSentinels()
    {
        // Arrange
        object rawNull = DBNull.Value;

        // Act
        SqlChars nullChars = SqlOrmRuntime.ConvertScalar<SqlChars>(rawNull);
        SqlBytes nullBytes = SqlOrmRuntime.ConvertScalar<SqlBytes>(rawNull);

        // Assert
        Assert.IsNotNull(nullChars);
        Assert.IsTrue(nullChars.IsNull);
        Assert.IsNotNull(nullBytes);
        Assert.IsTrue(nullBytes.IsNull);
    }

    /// <summary>驗證未註冊之自訂 INullable 結構不會被 IsKnownScalarType 誤判為純量，且 TryReadWithMapperOrScalar 會快速拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_UnregisteredCustomINullableStruct_When_IsKnownScalarTypeAndTryReadWithMapperChecked_Then_RejectsAsUnknownScalar()
    {
        // Arrange
        bool isScalar = SqlOrmRuntime.IsKnownScalarType<Round5UnregisteredNullableStruct>();

        // Act
        Action act = () => _ = SqlOrmRuntime.TryReadWithMapperOrScalar<Round5UnregisteredNullableStruct>(out _);

        // Assert
        Assert.IsFalse(isScalar);
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 SqlInt32 不會因實作 INullable 被誤判為 ORM 純量，避免退回查詢於裝箱 int 上觸發 InvalidCastException。</summary>
    [TestMethod]
    public void Given_SqlInt32Struct_When_IsKnownScalarTypeChecked_Then_ReturnsFalseWithoutMisclassifyingAsOrmScalar()
    {
        // Arrange
        Type targetType = typeof(SqlInt32);

        // Act
        bool isScalar = SqlOrmRuntime.IsKnownScalarType<SqlInt32>();

        // Assert
        Assert.AreEqual(typeof(SqlInt32), targetType);
        Assert.IsFalse(isScalar);
    }

    #endregion

    #region 丟棄 ORM 命令解除綁定呼叫端 SqlParameter 與非輸入參數父集合防禦（#3）

    /// <summary>驗證於 SqlGridReader.Dispose 前先關閉連線導致命令無法回池時，仍會解除呼叫端 Output SqlParameter 之父集合綁定以供後續重用。</summary>
    [TestMethod]
    public async Task Given_ConnectionClosedBeforeGridReaderDispose_When_Disposed_Then_DetachesCallerOutputParameterForReuse()
    {
        // Arrange
        var outputParam = new SqlParameter("@Out", SqlDbType.Int) { Direction = ParameterDirection.Output };
        await using (var conn1 = new SqlConnection(OrmTestFixture.ExpressConnectionString))
        {
            await conn1.OpenAsync();
            SqlGridReader grid = await conn1.QueryMultipleAsync("SELECT 1; SET @Out = 19;", outputParam);
            conn1.Close();
            grid.Dispose();
        }

        await using var conn2 = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn2.OpenAsync();

        // Act
        _ = await conn2.ExecuteAsync("SET @Out = 42;", outputParam);

        // Assert
        Assert.AreEqual(42, outputParam.Value);
    }

    /// <summary>驗證 SqlOrmRuntime.ReturnCommand 傳入 null 連線而丟棄命令時，會先解除呼叫端 SqlParameter 之 _parent 綁定。</summary>
    [TestMethod]
    public void Given_NullConnectionPassedToReturnCommand_When_CommandDropped_Then_DetachesCallerParameterParent()
    {
        // Arrange
        var callerParam = new SqlParameter("@P", SqlDbType.Int) { Value = 10 };
        var droppedCmd = new SqlCommand("SELECT @P");
        droppedCmd.Parameters.Add(callerParam);
        using var nextCmd = new SqlCommand("SELECT @P");

        // Act
        SqlOrmRuntime.ReturnCommand(connection: null, droppedCmd);
        nextCmd.Parameters.Add(callerParam);

        // Assert
        Assert.AreEqual(1, nextCmd.Parameters.Count);
        Assert.AreSame(callerParam, nextCmd.Parameters[0]);
    }

    /// <summary>驗證掛載 StatementCompleted 事件而無法回池（!CanReturnToOrmPool）之 ORM 命令被丟棄時，會解除呼叫端 SqlParameter 父集合綁定。</summary>
    [TestMethod]
    public void Given_NonPoolableOrmCommandWithStatementCompletedHandler_When_ReturnedToConnection_Then_DetachesCallerParameterParent()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand rented = SqlOrmRuntime.RentCommand(conn, "SELECT @P", null, null, null);
        rented.StatementCompleted += static (_, _) => { };
        var callerParam = new SqlParameter("@P", SqlDbType.Int) { Value = 77 };
        SqlOrmRuntime.BindSingleSqlParameter(rented, callerParam);
        using var nextCmd = new SqlCommand("SELECT @P");

        // Act
        SqlOrmRuntime.ReturnCommand(conn, rented);
        nextCmd.Parameters.Add(callerParam);

        // Assert
        Assert.AreSame(callerParam, nextCmd.Parameters[0]);
    }

    /// <summary>驗證當 OrmCommandCache 單槽已滿而丟棄第二個歸還命令時，仍會排空並解除呼叫端 SqlParameter 父集合綁定。</summary>
    [TestMethod]
    public void Given_PopulatedOrmCommandCacheSlot_When_SecondCommandReturned_Then_DrainsAndDetachesCallerParameterParent()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(conn, "SELECT 1", null, null, null);
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(conn, "SELECT @P", null, null, null);
        var callerParam = new SqlParameter("@P", SqlDbType.Int) { Value = 88 };
        SqlOrmRuntime.BindSingleSqlParameter(cmd2, callerParam);
        SqlOrmRuntime.ReturnCommand(conn, cmd1);
        using var nextCmd = new SqlCommand("SELECT @P");

        // Act
        SqlOrmRuntime.ReturnCommand(conn, cmd2);
        nextCmd.Parameters.Add(callerParam);

        // Assert
        Assert.AreSame(callerParam, nextCmd.Parameters[0]);
    }

    /// <summary>驗證已隸屬其他命令之 Input SqlParameter 傳入 BindSingleSqlParameter 時仍維持自動複製相容行為。</summary>
    [TestMethod]
    public void Given_AlreadyParentedInputSqlParameter_When_BindSingleSqlParameterCalled_Then_ClonesParameterWithoutMutatingOriginalParent()
    {
        // Arrange
        using var ownerCmd = new SqlCommand("SELECT @In");
        var inputParam = new SqlParameter("@In", SqlDbType.Int)
        {
            Direction = ParameterDirection.Input,
            Value = 123,
        };
        ownerCmd.Parameters.Add(inputParam);
        using var targetCmd = new SqlCommand("SELECT @In");

        // Act
        SqlOrmRuntime.BindSingleSqlParameter(targetCmd, inputParam);

        // Assert
        Assert.AreEqual(1, targetCmd.Parameters.Count);
        Assert.AreNotSame(inputParam, targetCmd.Parameters[0]);
        Assert.AreEqual(123, targetCmd.Parameters[0].Value);
    }

    /// <summary>驗證已隸屬其他命令之 Output SqlParameter 傳入 BindSingleSqlParameter 時應拋出 ArgumentException 而非靜默複製導致遺失輸出值。</summary>
    [TestMethod]
    public void Given_AlreadyParentedOutputSqlParameter_When_BindSingleSqlParameterCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        using var ownerCmd = new SqlCommand("SET @Out = 1");
        var outputParam = new SqlParameter("@Out", SqlDbType.Int) { Direction = ParameterDirection.Output };
        ownerCmd.Parameters.Add(outputParam);
        using var targetCmd = new SqlCommand("SET @Out = 2");

        // Act
        Action act = () => SqlOrmRuntime.BindSingleSqlParameter(targetCmd, outputParam);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證已隸屬其他命令之 InputOutput 與 ReturnValue SqlParameter 透過 BindSqlParameters 綁定時亦拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_AlreadyParentedInputOutputAndReturnValueParameters_When_BindSqlParametersCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        using var ownerCmd = new SqlCommand("dbo.SomeProc");
        var ioParam = new SqlParameter("@Io", SqlDbType.Int) { Direction = ParameterDirection.InputOutput, Value = 5 };
        var retParam = new SqlParameter("@Ret", SqlDbType.Int) { Direction = ParameterDirection.ReturnValue };
        ownerCmd.Parameters.Add(ioParam);
        ownerCmd.Parameters.Add(retParam);
        using var targetCmd1 = new SqlCommand("dbo.SomeProc");
        using var targetCmd2 = new SqlCommand("dbo.SomeProc");

        // Act
        Action actIo = () => SqlOrmRuntime.BindSqlParameters(targetCmd1, new[] { ioParam });
        Action actRet = () => SqlOrmRuntime.BindSqlParameters(targetCmd2, new[] { retParam });

        // Assert
        Assert.ThrowsException<ArgumentException>(actIo);
        Assert.ThrowsException<ArgumentException>(actRet);
    }

    #endregion

    #region SqlUdtRegistry ANSI 雙引號識別碼解析與跨 Schema 隔離（#4）

    /// <summary>驗證以一般 dbo.Round5Point 註冊之 UDT 可透過 ANSI 雙引號格式 "dbo"."Round5Point" 正確查得。</summary>
    [TestMethod]
    public void Given_UnquotedTwoPartUdt_When_TryGetByNameCalledWithAnsiDoubleQuotes_Then_MatchesRegisteredUdt()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5AnsiSchemaPointUdt>("dbo.Round5Point"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("\"dbo\".\"Round5Point\"", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(Round5AnsiSchemaPointUdt), reg.ClrType);
    }

    /// <summary>驗證以 ANSI 雙引號格式 "dbo"."Round5DoubleQuotedReg" 註冊之 UDT 可正規化為標準鍵並供 TDS TryGetBySchemaAndName 命中。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedTwoPartRegistration_When_TryGetBySchemaAndNameCalledFromTds_Then_MatchesCanonicalEntry()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5DoubleQuotedRegUdt>("\"dbo\".\"Round5DoubleQuotedReg\""));

        // Act
        bool matched = SqlUdtRegistry.TryGetBySchemaAndName("dbo", "Round5DoubleQuotedReg", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual("[dbo].[Round5DoubleQuotedReg]", reg.NormalizedSqlName);
        Assert.AreEqual(typeof(Round5DoubleQuotedRegUdt), reg.ClrType);
    }

    /// <summary>驗證以雙引號包覆字面點號之單段名稱 "Geo.Round5Quoted" 不會被誤切為 schema，且可由方括號或無 schema 回退查得。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedSinglePartWithLiteralDot_When_LookedUpByBracketedOrSchemaLessFallback_Then_MatchesRegisteredUdt()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5DottedQuotedUdt>("\"Geo.Round5Quoted\""));

        // Act
        bool byBrackets = SqlUdtRegistry.TryGetByName("[Geo.Round5Quoted]", out SqlUdtRegistration? reg1);
        bool byTdsFallback = SqlUdtRegistry.TryGetBySchemaAndName("dbo", "Geo.Round5Quoted", out SqlUdtRegistration? reg2);

        // Assert
        Assert.IsTrue(byBrackets);
        Assert.IsTrue(byTdsFallback);
        Assert.IsNotNull(reg1);
        Assert.IsNull(reg1.NormalizedSqlSchema);
        Assert.AreEqual("Geo.Round5Quoted", reg1.NormalizedSqlShortName);
        Assert.AreSame(reg1, reg2);
    }

    /// <summary>驗證雙引號識別碼內之雙重雙引號跳脫（""）可正確反跳脫並正規化為方括號格式。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedIdentifierWithEscapedDoubleQuotes_When_LookedUp_Then_UnquotesAndNormalizesCorrectly()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5EscapedQuoteUdt>("\"dbo\".\"Round5\"\"Escaped\""));

        // Act
        bool byBracket = SqlUdtRegistry.TryGetByName("[dbo].[Round5\"Escaped]", out SqlUdtRegistration? reg1);
        bool byTds = SqlUdtRegistry.TryGetBySchemaAndName("dbo", "Round5\"Escaped", out SqlUdtRegistration? reg2);

        // Assert
        Assert.IsTrue(byBracket);
        Assert.IsTrue(byTds);
        Assert.IsNotNull(reg1);
        Assert.AreEqual("Round5\"Escaped", reg1.NormalizedSqlShortName);
        Assert.AreSame(reg1, reg2);
    }

    /// <summary>驗證雙引號識別碼內含逗號時不會被誤判為組件限定 CLR 型別名稱，且支援三段式雙引號名稱解析。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedIdentifierContainingComma_When_LookedUpAsThreePartName_Then_DoesNotMisparseAsAssemblyQualified()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5CommaQuotedUdt>("[dbo].[Round5,CommaType]"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("\"CatalogDb\".\"dbo\".\"Round5,CommaType\"", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(Round5CommaQuotedUdt), reg.ClrType);
    }

    /// <summary>驗證 SqlDynamicParameters 傳入 ANSI 雙引號 UDT typeName 時可正確識別為 SqlDbType.Udt 而非誤設為 TVP TypeName。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedUdtNameInDynamicParameters_When_AppliedToCommand_Then_ConfiguresSqlDbTypeUdt()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5AnsiSchemaPointUdt>("dbo.Round5Point"));
        var dp = new SqlDynamicParameters().Add("@Point", null, typeName: "\"dbo\".\"Round5Point\"");
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.Udt, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual("\"dbo\".\"Round5Point\"", cmd.Parameters[0].UdtTypeName);
        Assert.AreEqual(string.Empty, cmd.Parameters[0].TypeName);
    }

    /// <summary>驗證註冊於 "dbo"."sales.Round5IsolatedPoint" 之 UDT 不會被無引號查詢 sales.Round5IsolatedPoint 跨 Schema 誤配。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedDottedTypeUnderDboSchema_When_LookedUpWithUnquotedDottedName_Then_EnforcesCrossSchemaIsolation()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5CrossSchemaIsolatedUdt>("\"dbo\".\"sales.Round5IsolatedPoint\""));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("sales.Round5IsolatedPoint", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsFalse(matched);
        Assert.IsNull(reg);
    }

    /// <summary>驗證註冊於 dbo.Round5Point 之 UDT 以不同雙引號 Schema（"sales"."Round5Point"）查詢時嚴格回傳 false。</summary>
    [TestMethod]
    public void Given_AnsiDoubleQuotedDottedTypeUnderDboSchema_When_LookedUpUnderDifferentQuotedSchema_Then_ReturnsFalse()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateStructUdtReg<Round5AnsiSchemaPointUdt>("dbo.Round5Point"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("\"sales\".\"Round5Point\"", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsFalse(matched);
        Assert.IsNull(reg);
    }

    #endregion

    #region SqlDataReader.ZeroAllocApi 實體欄位索引與 TryCopyVector 型別驗證（#5）

    /// <summary>驗證預設緩衝模式下對 SELECT NULL 呼叫不支援型別 TryCopyVector&lt;int&gt; 時拋出 NotSupportedException 而非 InvalidCastException。</summary>
    [TestMethod]
    public async Task Given_BufferedUntypedSelectNull_When_TryCopyVectorIntCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT NULL", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();

        // Act
        Action act = () =>
        {
            Span<int> dest = stackalloc int[1];
            _ = reader.TryCopyVector(0, dest, out _);
        };

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證預設緩衝模式下對非向量欄位 SELECT 1 呼叫不支援型別 TryCopyVector&lt;int&gt; 時拋出 NotSupportedException 而非 InvalidCastException。</summary>
    [TestMethod]
    public async Task Given_BufferedSelectIntConstant_When_TryCopyVectorIntCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        _ = await reader.ReadAsync();

        // Act
        Action act = () =>
        {
            Span<int> dest = stackalloc int[1];
            _ = reader.TryCopyVector(0, dest, out _);
        };

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證直接對非向量 SqlBuffer 呼叫 TryCopyVectorDirect&lt;int&gt; 時拋出 NotSupportedException。</summary>
    [TestMethod]
    public void Given_NonVectorSqlBuffer_When_TryCopyVectorDirectIntCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        var buffer = new SqlBuffer { Int32 = 7 };

        // Act
        Action act = () =>
        {
            Span<int> dest = stackalloc int[1];
            _ = buffer.TryCopyVectorDirect(dest, out _);
        };

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 CommandBehavior.KeyInfo 含隱藏主鍵欄位（VisibleFieldCount &lt; FieldCount）時，TryGetStringSpan 仍可透過實體欄位索引零複製讀取。</summary>
    [TestMethod]
    public async Task Given_KeyInfoReaderWithHiddenKeyColumn_When_TryGetStringSpanCalledForVisibleAndHiddenPhysicalOrdinals_Then_ReturnsBufferedSpans()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setup = new SqlCommand(
            "CREATE TABLE #Round5KeyInfoStrings (Id NVARCHAR(32) PRIMARY KEY, Label NVARCHAR(64) NOT NULL); " +
            "INSERT INTO #Round5KeyInfoStrings (Id, Label) VALUES (N'HiddenKey_01', N'VisibleText_01');",
            conn))
        {
            _ = await setup.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("SELECT Label FROM #Round5KeyInfoStrings", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.KeyInfo);
        _ = await reader.ReadAsync();

        // Act
        int visibleCount = reader.VisibleFieldCount;
        int totalCount = reader.FieldCount;
        bool ormPrepared = reader.TryPrepareOrmColumn(0, out _);
        bool gotVisible = reader.TryGetStringSpan(0, out ReadOnlySpan<char> visibleSpan);
        string visibleText = visibleSpan.ToString();
        bool gotHidden = reader.TryGetStringSpan(1, out ReadOnlySpan<char> hiddenSpan);
        string hiddenText = hiddenSpan.ToString();

        // Assert
        Assert.AreEqual(1, visibleCount);
        Assert.AreEqual(2, totalCount);
        Assert.IsFalse(ormPrepared);
        Assert.IsTrue(gotVisible);
        Assert.AreEqual("VisibleText_01", visibleText);
        Assert.IsTrue(gotHidden);
        Assert.AreEqual("HiddenKey_01", hiddenText);
    }

    /// <summary>驗證 CommandBehavior.KeyInfo 含隱藏主鍵欄位時，GetChars(int, long, Span&lt;char&gt;) 可直接從緩衝字串切片複製。</summary>
    [TestMethod]
    public async Task Given_KeyInfoReaderWithHiddenKeyColumn_When_GetCharsSpanCalled_Then_CopiesBufferedCharactersDirectly()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setup = new SqlCommand(
            "CREATE TABLE #Round5KeyInfoChars (Id INT PRIMARY KEY, Name NVARCHAR(64) NOT NULL); " +
            "INSERT INTO #Round5KeyInfoChars (Id, Name) VALUES (1, N'MorionSpanSlice');",
            conn))
        {
            _ = await setup.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("SELECT Name FROM #Round5KeyInfoChars WHERE Id = 1", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.KeyInfo);
        _ = await reader.ReadAsync();
        char[] dest = new char[4];

        // Act
        int copied = reader.GetChars(0, 6, dest.AsSpan());

        // Assert
        Assert.AreEqual(1, reader.VisibleFieldCount);
        Assert.AreEqual(2, reader.FieldCount);
        Assert.AreEqual(4, copied);
        Assert.AreEqual("Span", new string(dest, 0, copied));
    }

    /// <summary>驗證 CommandBehavior.KeyInfo 含隱藏主鍵欄位時，TryCopyVector&lt;float&gt; 仍可透過實體欄位索引於快路徑直接複製向量元素。</summary>
    [TestMethod]
    public async Task Given_KeyInfoVectorReaderWithHiddenKeyColumn_When_TryCopyVectorFloatCalled_Then_CopiesElementsViaPhysicalOrdinal()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using (var setup = new SqlCommand(
            "CREATE TABLE #Round5KeyInfoVec (Id INT PRIMARY KEY, Emb VECTOR(3) NOT NULL); " +
            "INSERT INTO #Round5KeyInfoVec (Id, Emb) VALUES (1, CAST('[1.5,2.5,3.5]' AS VECTOR(3)));",
            conn))
        {
            _ = await setup.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("SELECT Emb FROM #Round5KeyInfoVec WHERE Id = 1", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.KeyInfo);
        _ = await reader.ReadAsync();
        float[] dest = new float[3];

        // Act
        bool copied = reader.TryCopyVector<float>(0, dest.AsSpan(), out int written);

        // Assert
        Assert.AreEqual(1, reader.VisibleFieldCount);
        Assert.AreEqual(2, reader.FieldCount);
        Assert.IsTrue(copied);
        Assert.AreEqual(3, written);
        Assert.AreEqual(1.5f, dest[0]);
        Assert.AreEqual(2.5f, dest[1]);
        Assert.AreEqual(3.5f, dest[2]);
    }

    #endregion
}
