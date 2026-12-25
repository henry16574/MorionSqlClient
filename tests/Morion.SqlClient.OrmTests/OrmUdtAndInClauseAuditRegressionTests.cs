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

/// <summary>供測試 ulong 基底高位元列舉之列舉型別。</summary>
public enum HighBitUlongFlags : ulong
{
    None = 0UL,
    HighBit = 1UL << 63,
    AllBits = ulong.MaxValue,
}

/// <summary>供測試四段名稱解析之模擬 UDT。</summary>
public struct AuditFourPartUdt { public int X; }

/// <summary>供測試含逗號之括號 SQL 名稱模擬 UDT。</summary>
public struct AuditCommaNameUdt { public int X; }

/// <summary>供測試重複註冊清除舊 SQL 名稱之模擬 UDT。</summary>
public struct AuditReregisterUdt { public int X; }

/// <summary>供測試併發泛型註冊與讀取之模擬 UDT。</summary>
public struct AuditConcurrentTypedUdt { public int X; }

/// <summary>供測試 DisposeTvpReaders 隔離單一 Reader 例外之模擬 DataReader。</summary>
internal sealed class TrackingDisposeReader : DbDataReader
{
    private readonly bool _throwOnDispose;
    public bool Disposed { get; private set; }
    public TrackingDisposeReader(bool throwOnDispose) => _throwOnDispose = throwOnDispose;
    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        if (_throwOnDispose) throw new InvalidOperationException("Simulated reader dispose error.");
    }
    public override int Depth => 0;
    public override int FieldCount => 0;
    public override bool HasRows => false;
    public override bool IsClosed => Disposed;
    public override int RecordsAffected => 0;
    public override object this[int ordinal] => throw new NotSupportedException();
    public override object this[string name] => throw new NotSupportedException();
    public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
    public override byte GetByte(int ordinal) => throw new NotSupportedException();
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override char GetChar(int ordinal) => throw new NotSupportedException();
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();
    public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
    public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
    public override double GetDouble(int ordinal) => throw new NotSupportedException();
    public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
    public override Type GetFieldType(int ordinal) => throw new NotSupportedException();
    public override float GetFloat(int ordinal) => throw new NotSupportedException();
    public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
    public override short GetInt16(int ordinal) => throw new NotSupportedException();
    public override int GetInt32(int ordinal) => throw new NotSupportedException();
    public override long GetInt64(int ordinal) => throw new NotSupportedException();
    public override string GetName(int ordinal) => throw new NotSupportedException();
    public override int GetOrdinal(string name) => throw new NotSupportedException();
    public override string GetString(int ordinal) => throw new NotSupportedException();
    public override object GetValue(int ordinal) => throw new NotSupportedException();
    public override int GetValues(object[] values) => throw new NotSupportedException();
    public override bool IsDBNull(int ordinal) => throw new NotSupportedException();
    public override bool NextResult() => false;
    public override bool Read() => false;
}

/// <summary>
/// 驗證 ORM 執行期、IN 子句展開、ulong 列舉、TimeOnly 轉換、SqlDynamicParameters、Unbuffered OUTPUT 與 SqlUdtRegistry 修復之回歸測試。
/// </summary>
[TestClass]
public sealed class OrmUdtAndInClauseAuditRegressionTests
{
    private static SqlUdtRegistration CreateDummyRegistration(Type type, string sqlName)
        => new(
            type, sqlName, type.AssemblyQualifiedName ?? type.FullName!, Format.Native, 4, true, false,
            () => Activator.CreateInstance(type)!,
            (_, _) => { },
            _ => Activator.CreateInstance(type)!,
            _ => 4,
            _ => new byte[4],
            _ => Activator.CreateInstance(type)!);

    private static SqlUdtRegistration<T> CreateDummyTypedRegistration<T>(string sqlName) where T : struct
        => new(
            CreateDummyRegistration(typeof(T), sqlName),
            static () => default,
            static (Stream _, in T _) => { },
            static (Stream _) => default,
            static (in T _) => 4,
            static (ReadOnlySpan<byte> _) => default,
            static (in T _, Span<byte> _, out int written) => { written = 4; return true; });

    #region SqlUdtRegistry（H13, M6, M10）

    /// <summary>驗證傳入不同命名空間與組件的 AQN 名稱時不得降級比對短名稱而誤配其他型別。</summary>
    [TestMethod]
    public void Given_MismatchedNamespaceAndAssemblyAqn_When_TryGetByNameCalled_Then_ReturnsFalseWithoutCrossTypeMismatch()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        string foreignAqn = "ForeignNamespace.TestUserTagUdt, ForeignAssembly, Version=1.0.0.0";

        // Act
        bool found = SqlUdtRegistry.TryGetByName(foreignAqn, out SqlUdtRegistration? reg);

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(reg);
    }

    /// <summary>驗證四段式 SQL UDT 名稱（server.db.schema.type）可正確解析已註冊之 schema.type。</summary>
    [TestMethod]
    public void Given_FourPartSqlUdtName_When_TryGetByNameCalled_Then_ResolvesRegisteredSchemaQualifiedType()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateDummyRegistration(typeof(AuditFourPartUdt), "geo.AuditFourPartAlias"));

        // Act
        bool found = SqlUdtRegistry.TryGetByName("LinkedSrv.AppDb.geo.AuditFourPartAlias", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(AuditFourPartUdt), reg.ClrType);
    }

    /// <summary>驗證方括號內含逗號之 SQL UDT 名稱（[dbo].[My,CommaType]）不會被誤判為組件限定名稱。</summary>
    [TestMethod]
    public void Given_BracketedSqlUdtNameContainingComma_When_TryGetByNameCalled_Then_ResolvesCorrectly()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateDummyRegistration(typeof(AuditCommaNameUdt), "dbo.My,CommaType"));

        // Act
        bool found = SqlUdtRegistry.TryGetByName("[dbo].[My,CommaType]", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(AuditCommaNameUdt), reg.ClrType);
    }

    /// <summary>驗證同一 CLR 型別以新 SqlName 重新註冊時應自動清除舊 SqlName 的過期索引。</summary>
    [TestMethod]
    public void Given_ReregisteredClrUdtWithNewSqlName_When_LookingUpOldSqlName_Then_OldNameIsPurged()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateDummyRegistration(typeof(AuditReregisterUdt), "dbo.OldAuditUdtName"));

        // Act
        SqlUdtRegistry.Register(CreateDummyRegistration(typeof(AuditReregisterUdt), "dbo.NewAuditUdtName"));
        bool oldFound = SqlUdtRegistry.TryGetByName("dbo.OldAuditUdtName", out _);
        bool newFound = SqlUdtRegistry.TryGetByName("dbo.NewAuditUdtName", out SqlUdtRegistration? newReg);

        // Assert
        Assert.IsFalse(oldFound);
        Assert.IsTrue(newFound);
        Assert.AreEqual(typeof(AuditReregisterUdt), newReg?.ClrType);
    }

    /// <summary>驗證 SqlUdtRegistration&lt;T&gt; 建構子遇到不符的底層 ClrType 時應立即拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_MismatchedUntypedClrType_When_ConstructingGenericUdtRegistration_Then_ThrowsArgumentException()
    {
        // Arrange
        SqlUdtRegistration wrongUntyped = CreateDummyRegistration(typeof(AuditFourPartUdt), "dbo.WrongTyped");

        // Act
        Action act = () => _ = new SqlUdtRegistration<AuditCommaNameUdt>(
            wrongUntyped,
            static () => default,
            static (Stream _, in AuditCommaNameUdt _) => { },
            static (Stream _) => default,
            static (in AuditCommaNameUdt _) => 4,
            static (ReadOnlySpan<byte> _) => default,
            static (in AuditCommaNameUdt _, Span<byte> _, out int written) => { written = 4; return true; });

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證併發呼叫 Register&lt;T&gt; 與 TryGetTyped&lt;T&gt; 時，泛型註冊快取永遠不會被清空為 null。</summary>
    [TestMethod]
    public void Given_ConcurrentTypedRegistrationAndLookup_When_ExecutedInParallel_Then_TryGetTypedNeverReturnsNull()
    {
        // Arrange
        SqlUdtRegistration<AuditConcurrentTypedUdt> reg = CreateDummyTypedRegistration<AuditConcurrentTypedUdt>("dbo.AuditConcurrentTyped");
        SqlUdtRegistry.Register(reg);
        int nullCount = 0;

        // Act
        Parallel.Invoke(
            () =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    SqlUdtRegistry.Register(reg);
                }
            },
            () =>
            {
                for (int i = 0; i < 4000; i++)
                {
                    if (!SqlUdtRegistry.TryGetTyped<AuditConcurrentTypedUdt>(out _))
                    {
                        Interlocked.Increment(ref nullCount);
                    }
                }
            });

        // Assert
        Assert.AreEqual(0, nullCount);
    }

    /// <summary>驗證 SqlUdtAttribute.MaxByteSize 預設值為 0（表示由產生器依 Format 自動決定大小）。</summary>
    [TestMethod]
    public void Given_DefaultSqlUdtAttribute_When_InspectingMaxByteSize_Then_DefaultsToZero()
    {
        // Arrange
        var attr = new SqlUdtAttribute();

        // Act
        int maxByteSize = attr.MaxByteSize;

        // Assert
        Assert.AreEqual(0, maxByteSize);
    }

    /// <summary>驗證 ReusableMemoryReadStream.Read 面對負數 offset 或超界 count 時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InvalidReadBufferArguments_When_ReadingFromReusableUdtReaderStream_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        BinaryReader reader = SqlUdtReusableCodecs.RentReader(new byte[] { 1, 2, 3, 4 });
        try
        {
            byte[] dest = new byte[4];

            // Act
#pragma warning disable CA2022 // 刻意測試 Read(byte[], int, int) 緩衝區邊界驗證
            Action negOffsetAct = () => _ = reader.BaseStream.Read(dest, -1, 2);
            Action overflowCountAct = () => _ = reader.BaseStream.Read(dest, 2, 5);
#pragma warning restore CA2022

            // Assert
            Assert.ThrowsException<ArgumentOutOfRangeException>(negOffsetAct);
            Assert.ThrowsException<ArgumentOutOfRangeException>(overflowCountAct);
        }
        finally
        {
            SqlUdtReusableCodecs.ReturnReader(reader);
        }
    }

    #endregion

    #region IN 子句展開與 ulong Enum（H14, M5）

    /// <summary>驗證 NOT IN (/* comment */ @Ids) 遇空集合時不產生雙重括號純量子查詢，且 SQL Server 實測正確回傳全部資料列。</summary>
    [TestMethod]
    public async Task Given_NotInWithBlockCommentAndEmptyList_When_ExecutedOnSqlServer_Then_ReturnsAllRowsInsteadOfZero()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT COUNT(*) FROM (VALUES (1), (2), (3)) AS T(Id) WHERE T.Id NOT IN (/* keep all */ @Ids)",
            conn);
        SqlOrmRuntime.ExpandInClause(cmd, "@Ids", Array.Empty<int>());

        // Act
        int count = Convert.ToInt32(await cmd.ExecuteScalarAsync());

        // Assert
        Assert.AreEqual(3, count);
        StringAssert.Contains(cmd.CommandText, "NOT IN (/* keep all */ SELECT NULL WHERE 1=0)");
    }

    /// <summary>驗證單行註解以 CR (\r) 結尾且內含左括號時，ExpandInClause 不會誤判為已具外層括號。</summary>
    [TestMethod]
    public void Given_CrTerminatedLineCommentContainingOpenParen_When_ExpandingInClause_Then_EmitsOuterParentheses()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN -- (\r @Ids");

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "@Ids", new[] { 10, 20 });

        // Assert
        StringAssert.Contains(cmd.CommandText, "(@Ids_0, @Ids_1)");
    }

    /// <summary>驗證當命令已綁定 @Ids_0 或 SQL 含 DECLARE @Ids_0 時，ExpandInClause 自動切換不衝突前綴並成功執行。</summary>
    [TestMethod]
    public async Task Given_CollidingBoundParameterAndDeclareVariable_When_ExpandingInClause_Then_PicksCollisionFreePrefix()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("DECLARE @Ids_0 INT = 999; SELECT COUNT(*) FROM (VALUES (1), (2), (999)) AS T(Id) WHERE T.Id IN (@Ids) AND @Ids_0 = 999", conn);
        cmd.Parameters.AddWithValue("@Other", 1);

        // Act
        SqlOrmRuntime.ExpandInClause(cmd, "@Ids", new[] { 1, 2 });
        int count = Convert.ToInt32(await cmd.ExecuteScalarAsync());

        // Assert
        Assert.AreEqual(2, count);
        Assert.IsFalse(cmd.Parameters.Contains("@Ids_0"));
    }

    /// <summary>驗證文字命令（sp_executesql）展開 IN 子句超過 2098 個參數時應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_TextCommandWith2099InValues_When_ExpandingInClause_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var cmd = new SqlCommand("SELECT * FROM T WHERE Id IN (@Ids)") { CommandType = CommandType.Text };
        int[] tooMany = new int[2099];

        // Act
        Action act = () => SqlOrmRuntime.ExpandInClause(cmd, "@Ids", tooMany);

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, "2098");
    }

    /// <summary>驗證 ulong 基底高位元列舉（> long.MaxValue）於 SQL Server 透過 ORM 讀取時不拋出 OverflowException。</summary>
    [TestMethod]
    public async Task Given_HighBitUlongEnumFromSqlDecimal_When_QueriedViaOrm_Then_RoundtripsWithoutOverflow()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string sql = $"SELECT CAST({(decimal)HighBitUlongFlags.HighBit} AS DECIMAL(20, 0))";

        // Act
        HighBitUlongFlags scalarResult = await conn.ExecuteScalarAsync<HighBitUlongFlags>(sql);
        List<HighBitUlongFlags> listResult = await conn.QueryAsync<HighBitUlongFlags>(sql);

        // Assert
        Assert.AreEqual(HighBitUlongFlags.HighBit, scalarResult);
        Assert.AreEqual(1, listResult.Count);
        Assert.AreEqual(HighBitUlongFlags.HighBit, listResult[0]);
    }

    #endregion

    #region TimeOnly、DynamicParameters、Unbuffered OUTPUT 與 TVP 清理（M4, M6, M10）

    /// <summary>驗證 CoerceParameterValue 將 TimeOnly 對應至 DateTime 與 SmallDateTime 時使用 SQL 合法基準日 1900-01-01。</summary>
    [TestMethod]
    public void Given_TimeOnlyWithLegacyDateTimeSqlDbTypes_When_Coerced_Then_Uses1900BaseDate()
    {
        // Arrange
        var t = new TimeOnly(14, 30, 0);
        var expected = new DateTime(1900, 1, 1, 14, 30, 0);

        // Act
        object? dtCoerced = SqlOrmRuntime.CoerceParameterValue(t, SqlDbType.DateTime);
        object? smallDtCoerced = SqlOrmRuntime.CoerceParameterValue(t, SqlDbType.SmallDateTime);

        // Assert
        Assert.AreEqual(expected, dtCoerced);
        Assert.AreEqual(expected, smallDtCoerced);
    }

    /// <summary>驗證 ConvertScalar&lt;TimeOnly&gt; 面對 DateTimeOffset 輸入時可正確擷取時間部分。</summary>
    [TestMethod]
    public void Given_DateTimeOffsetValue_When_ConvertScalarToTimeOnly_Then_ReturnsExpectedTimeOnly()
    {
        // Arrange
        var dto = new DateTimeOffset(2026, 5, 10, 9, 45, 12, TimeSpan.FromHours(8));

        // Act
        TimeOnly result = SqlOrmRuntime.ConvertScalar<TimeOnly>(dto);

        // Assert
        Assert.AreEqual(new TimeOnly(9, 45, 12), result);
    }

    /// <summary>驗證 SqlDynamicParameters 自動辨識已註冊 UDT 值並設定 SqlDbType.Udt 與 UdtTypeName。</summary>
    [TestMethod]
    public void Given_RegisteredUdtValueInDynamicParameters_When_AppliedToCommand_Then_ConfiguresUdtParameter()
    {
        // Arrange
        SqlUdtRegistration reg = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        var dp = new SqlDynamicParameters();
        dp.Add("@tag", new TestUserTagUdt { Code = 1, Label = "abc" });
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);

        // Assert
        SqlParameter p = cmd.Parameters["@tag"];
        Assert.AreEqual(SqlDbType.Udt, p.SqlDbType);
        Assert.AreEqual(reg.SqlName, p.UdtTypeName);
    }

    /// <summary>驗證 SqlDynamicParameters 傳入僅含 "@" 或空白之參數名時應拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_BareAtSignParameterName_When_AddingToSqlDynamicParameters_Then_ThrowsArgumentException()
    {
        // Arrange
        var dp = new SqlDynamicParameters();

        // Act
        Action act = () => dp.Add("  @  ", 1);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 QueryUnbufferedAsync 在 await foreach 提早 break 後，釋放列舉器時仍會回讀 OUTPUT 參數。</summary>
    [TestMethod]
    public async Task Given_UnbufferedQueryWithOutputParam_When_BreakingEarlyFromLoop_Then_ReadsBackOutputParameterOnDispose()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var dp = new SqlDynamicParameters();
        dp.Add("@outVal", dbType: SqlDbType.Int, direction: ParameterDirection.Output);

        // Act
        int first = 0;
        await foreach (int row in conn.QueryUnbufferedAsync<int>("SELECT 10 UNION ALL SELECT 20 UNION ALL SELECT 30; SET @outVal = 777;", dp))
        {
            first = row;
            break;
        }

        // Assert
        Assert.AreEqual(10, first);
        Assert.AreEqual(777, dp.Get<int>("@outVal"));
    }

    /// <summary>驗證 DisposeTvpReaders 當首個 Reader 拋出例外時仍隔離錯誤並確保後續 Reader 完整釋放。</summary>
    [TestMethod]
    public void Given_TvpReadersWhereFirstThrowsOnDispose_When_DisposeTvpReadersCalled_Then_StillDisposesSubsequentReaders()
    {
        // Arrange
        var r1 = new TrackingDisposeReader(throwOnDispose: true);
        var r2 = new TrackingDisposeReader(throwOnDispose: false);
        var list = new List<DbDataReader> { r1, r2 };

        // Act
        SqlOrmRuntime.DisposeTvpReaders(list);

        // Assert
        Assert.IsTrue(r1.Disposed);
        Assert.IsTrue(r2.Disposed);
    }

    #endregion
}
