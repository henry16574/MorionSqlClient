using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

/// <summary>表示用於測試執行期 null 參數修剪與命令集區重用之參數模型。</summary>
public sealed class OrmPoolingFilterParam
{
    public int Id { get; set; }
    public string? Tag { get; set; }
}

/// <summary>
/// 驗證 OPT-3 連線層級 <see cref="SqlCommand"/> 與參數插槽集區重用、退縮修剪、呼叫端參數隔離及 <c>_cachedParamList</c> 失效機制。
/// </summary>
[TestClass]
public sealed class OrmCommandPoolingTests
{
    /// <summary>驗證歸還的 SqlCommand 與集區化參數插槽於同一連線再次租借時應重用相同實例並修剪多餘插槽。</summary>
    [TestMethod]
    public void Given_ReturnedOrmCommandWithThreeSlots_When_RentedWithOneSlot_Then_ReusesCommandAndTrimsExtras()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(conn, "SELECT @A, @B, @C", null, null, null, expectSlotBinding: true);
        SqlOrmRuntime.SetParam(cmd1, 0, "@A", 1);
        SqlOrmRuntime.SetParam(cmd1, 1, "@B", 2);
        SqlOrmRuntime.SetParam(cmd1, 2, "@C", 3);
        SqlOrmRuntime.ReturnCommand(conn, cmd1);

        // Act
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(conn, "SELECT @X", null, null, null, expectSlotBinding: true);
        SqlParameter p0 = SqlOrmRuntime.SetParam(cmd2, 0, "@X", 99);
        SqlOrmRuntime.TrimParameters(cmd2, 1);

        // Assert
        Assert.AreSame(cmd1, cmd2);
        Assert.AreEqual(1, cmd2.Parameters.Count);
        Assert.AreEqual("@X", p0.ParameterName);
        Assert.AreEqual(99, p0.Value);
    }

    /// <summary>驗證先前綁定 3 個插槽的集區化命令於 expectSlotBinding 為 false 租借時應自動清空殘留參數。</summary>
    [TestMethod]
    public void Given_ReturnedOrmCommandWithThreeSlots_When_RentedWithoutSlotBinding_Then_TrimsAllParameters()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(conn, "SELECT @A, @B, @C", null, null, null, expectSlotBinding: true);
        SqlOrmRuntime.SetParam(cmd1, 0, "@A", 1);
        SqlOrmRuntime.SetParam(cmd1, 1, "@B", 2);
        SqlOrmRuntime.SetParam(cmd1, 2, "@C", 3);
        SqlOrmRuntime.ReturnCommand(conn, cmd1);

        // Act
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(conn, "SELECT 1", null, null, null, expectSlotBinding: false);

        // Assert
        Assert.AreSame(cmd1, cmd2);
        Assert.AreEqual(0, cmd2.Parameters.Count);
    }

    /// <summary>驗證同一 LocalDB 連線由 3 參數查詢縮減為 1 參數查詢時能正確修剪殘留插槽並回傳正確結果。</summary>
    [TestMethod]
    public async Task Given_ThreeParamQueryOnLocalDb_When_ReusedWithOneParamQuery_Then_TrimsExtraSlotsAndReturnsCorrectValue()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        _ = await conn.ExecuteScalarAsync<int>("SELECT @A + @B + @C", new { A = 1, B = 2, C = 3 });

        // Act
        int result = await conn.ExecuteScalarAsync<int>("SELECT @X * 2", new { X = 21 });

        // Assert
        Assert.AreEqual(42, result);
    }

    /// <summary>驗證同一 LocalDB 連線先執行具參數查詢後再傳入執行期 null 參數物件時應修剪為 0 參數並正常執行。</summary>
    [TestMethod]
    public async Task Given_ParameterizedQueryOnLocalDb_When_FollowedByRuntimeNullParam_Then_ExecutesWithZeroParameters()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        _ = await conn.ExecuteScalarAsync<int>("SELECT @Id", new OrmPoolingFilterParam { Id = 10, Tag = "prev" });
        OrmPoolingFilterParam? nullParam = null;

        // Act
        int result = await conn.ExecuteScalarAsync<int>("SELECT 77", nullParam);

        // Assert
        Assert.AreEqual(77, result);
    }

    /// <summary>驗證同一 LocalDB 連線執行具參數查詢後再執行無參數查詢應正常執行無殘留參數錯誤。</summary>
    [TestMethod]
    public async Task Given_ParameterizedQueryOnLocalDb_When_FollowedByZeroParamQuery_Then_ExecutesCleanly()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        _ = await conn.ExecuteScalarAsync<int>("SELECT @A + @B", new { A = 5, B = 6 });

        // Act
        int result = await conn.ExecuteScalarAsync<int>("SELECT 123");

        // Assert
        Assert.AreEqual(123, result);
    }

    /// <summary>驗證呼叫端傳入之 SqlParameter 於命令歸還集區並重用後絕不會被保留、納入集區或竄改狀態。</summary>
    [TestMethod]
    public void Given_CallerOwnedSqlParameter_When_CommandReturnedAndReused_Then_CallerParameterIsDetachedAndUntouched()
    {
        // Arrange
        using var conn = new SqlConnection();
        var callerParam = new SqlParameter("@Mine", 123);
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(conn, "SELECT @Mine", null, null, null, expectSlotBinding: false);
        SqlOrmRuntime.BindSingleSqlParameter(cmd1, callerParam);
        SqlOrmRuntime.ReturnCommand(conn, cmd1);

        // Act
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(conn, "SELECT @Pooled", null, null, null, expectSlotBinding: true);
        SqlParameter pooledSlot = SqlOrmRuntime.SetParam(cmd2, 0, "@Pooled", 999);

        // Assert
        Assert.AreNotSame(callerParam, pooledSlot);
        Assert.IsFalse(callerParam.IsOrmPooled);
        Assert.IsTrue(pooledSlot.IsOrmPooled);
        Assert.AreEqual("@Mine", callerParam.ParameterName);
        Assert.AreEqual(123, callerParam.Value);
        Assert.IsNull(callerParam.CompareExchangeParent(null, null));
    }

    /// <summary>驗證 LocalDB 連線上使用呼叫端 SqlParameter、IEnumerable&lt;SqlParameter&gt; 與 SqlDynamicParameters 後續重用不會污染呼叫端物件。</summary>
    [TestMethod]
    public async Task Given_CallerSqlParametersAndDynamicBagOnLocalDb_When_ConnectionReused_Then_CallerObjectsRemainUntouched()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        var single = new SqlParameter("@Single", 15);
        SqlParameter[] pair = { new("@P1", 10), new("@P2", 20) };
        var dp = new SqlDynamicParameters().Add("Tag", "keep-me");
        _ = await conn.ExecuteScalarAsync<int>("SELECT @Single", single);
        _ = await conn.ExecuteScalarAsync<int>("SELECT @P1 + @P2", pair);
        _ = await conn.ExecuteScalarAsync<string>("SELECT @Tag", dp);

        // Act
        int next = await conn.ExecuteScalarAsync<int>("SELECT @A + @B", new { A = 7, B = 8 });

        // Assert
        Assert.AreEqual(15, next);
        Assert.AreEqual("@Single", single.ParameterName);
        Assert.AreEqual(15, single.Value);
        Assert.AreEqual(10, pair[0].Value);
        Assert.AreEqual("keep-me", dp.Get<string>("Tag"));
        Assert.IsNull(single.CompareExchangeParent(null, null));
    }

    /// <summary>驗證 TVP (Structured) 參數插槽不會被集區化或於後續命令重用。</summary>
    [TestMethod]
    public void Given_TvpParameterSlot_When_CommandReturnedAndReused_Then_TvpParameterIsNeverPooled()
    {
        // Arrange
        using var conn = new SqlConnection();
        List<DbDataReader>? readers = null;
        DbDataReader tvpReader = Substitute.For<DbDataReader>();
        SqlCommand cmd1 = SqlOrmRuntime.RentCommand(conn, "SELECT * FROM @Rows", null, null, null, expectSlotBinding: true);
        SqlParameter tvpSlot = SqlOrmRuntime.SetTvpParam(cmd1, 0, "@Rows", "dbo.MyTvp", tvpReader, ref readers);
        SqlOrmRuntime.ReturnCommand(conn, cmd1);

        // Act
        SqlCommand cmd2 = SqlOrmRuntime.RentCommand(conn, "SELECT @Val", null, null, null, expectSlotBinding: true);
        SqlParameter nextSlot = SqlOrmRuntime.SetParam(cmd2, 0, "@Val", 7);

        // Assert
        Assert.AreNotSame(tvpSlot, nextSlot);
        Assert.IsFalse(tvpSlot.IsOrmPooled);
        Assert.IsTrue(nextSlot.IsOrmPooled);
        Assert.AreEqual(SqlDbType.Int, nextSlot.SqlDbType);
        SqlOrmRuntime.DisposeTvpReaders(readers);
    }

    /// <summary>驗證 NVarChar 插槽由短字串切換為超過 4000 字元字串時會遞增 MetadataVersion 並將 Size 設為 -1。</summary>
    [TestMethod]
    public void Given_PooledNVarChar4000Slot_When_ReboundWithOver4000Chars_Then_IncrementsMetadataVersionAndSetsMaxSize()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd = SqlOrmRuntime.RentCommand(conn, "SELECT @S", null, null, null, expectSlotBinding: true);
        SqlParameter pShort = SqlOrmRuntime.SetParam(cmd, 0, "@S", new string('a', 100));
        int versionBefore = pShort.MetadataVersion;

        // Act
        SqlParameter pLong = SqlOrmRuntime.SetParam(cmd, 0, "@S", new string('b', 4500));

        // Assert
        Assert.AreSame(pShort, pLong);
        Assert.AreEqual(-1, pLong.Size);
        Assert.IsTrue(pLong.MetadataVersion > versionBefore);
    }

    /// <summary>驗證 VarBinary 插槽由 8000 位元組以內切換為超過 8000 位元組時會遞增 MetadataVersion 並將 Size 設為 -1。</summary>
    [TestMethod]
    public void Given_PooledVarBinary8000Slot_When_ReboundWithOver8000Bytes_Then_IncrementsMetadataVersionAndSetsMaxSize()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd = SqlOrmRuntime.RentCommand(conn, "SELECT @B", null, null, null, expectSlotBinding: true);
        SqlParameter pShort = SqlOrmRuntime.SetParam(cmd, 0, "@B", new byte[64]);
        int versionBefore = pShort.MetadataVersion;

        // Act
        SqlParameter pLong = SqlOrmRuntime.SetParam(cmd, 0, "@B", new byte[8500]);

        // Assert
        Assert.AreSame(pShort, pLong);
        Assert.AreEqual(-1, pLong.Size);
        Assert.IsTrue(pLong.MetadataVersion > versionBefore);
    }

    /// <summary>驗證 NVarChar(4000) 參數直接被變更為超過 4000 字元的值時 IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_NVarChar4000Param_When_ValueExceedsSize_Then_IsParamListStateStableReturnsFalse()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd = SqlOrmRuntime.RentCommand(conn, "SELECT @S", null, null, null, expectSlotBinding: true);
        SqlParameter p = SqlOrmRuntime.SetParam(cmd, 0, "@S", "short");
        p.SetOrmValueFast(new string('x', 4001));

        // Act
        bool stable = p.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 VarBinary(8000) 參數直接被變更為超過 8000 位元組時 IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_VarBinary8000Param_When_ValueExceedsSize_Then_IsParamListStateStableReturnsFalse()
    {
        // Arrange
        using var conn = new SqlConnection();
        SqlCommand cmd = SqlOrmRuntime.RentCommand(conn, "SELECT @B", null, null, null, expectSlotBinding: true);
        SqlParameter p = SqlOrmRuntime.SetParam(cmd, 0, "@B", new byte[16]);
        p.SetOrmValueFast(new byte[8001]);

        // Act
        bool stable = p.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 LocalDB 同一連線重用命令時，NVarChar 由 4000 字元以內跨越至超過 4000 字元應正確失效參數清單快取而不截斷。</summary>
    [TestMethod]
    public async Task Given_ReusedCommandOnLocalDb_When_NVarCharCrosses4000Chars_Then_RoundtripsFullStringWithoutTruncation()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT CAST(LEN(@S) AS INT) AS Len, @S AS Echo";
        _ = await conn.QueryFirstAsync<(int Len, string Echo)>(sql, new { S = new string('a', 32) });
        string longText = new('z', 5200);

        // Act
        (int Len, string Echo) actual = await conn.QueryFirstAsync<(int Len, string Echo)>(sql, new { S = longText });

        // Assert
        Assert.AreEqual(5200, actual.Len);
        Assert.AreEqual(longText, actual.Echo);
    }

    /// <summary>驗證 LocalDB 同一連線重用命令時，VarBinary 由 8000 位元組以內跨越至超過 8000 位元組應正確失效參數清單快取而不截斷。</summary>
    [TestMethod]
    public async Task Given_ReusedCommandOnLocalDb_When_VarBinaryCrosses8000Bytes_Then_RoundtripsFullPayloadWithoutTruncation()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        const string sql = "SELECT CAST(DATALENGTH(@B) AS INT) AS Len, @B AS Echo";
        _ = await conn.QueryFirstAsync<(int Len, byte[] Echo)>(sql, new { B = new byte[32] });
        byte[] longBytes = new byte[9100];
        longBytes[0] = 0x5A;
        longBytes[9099] = 0xC3;

        // Act
        (int Len, byte[] Echo) actual = await conn.QueryFirstAsync<(int Len, byte[] Echo)>(sql, new { B = longBytes });

        // Assert
        Assert.AreEqual(9100, actual.Len);
        CollectionAssert.AreEqual(longBytes, actual.Echo);
    }
}
