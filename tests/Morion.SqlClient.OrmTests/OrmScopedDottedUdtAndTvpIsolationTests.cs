using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>測試具明確 dbo schema 且名稱含點之 UDT 佔位結構（第四輪隔離測試）。</summary>
public struct ScopedDboDottedPointUdt
{
    public int X;
}

/// <summary>測試無 schema 單段含點 UDT 名稱之佔位結構（第四輪隔離測試）。</summary>
public struct UnqualifiedDottedPointUdt
{
    public int X;
}

/// <summary>
/// 驗證第四輪審查修復之 ORM 執行期、UDT 跨 schema 隔離、Vector 驗證路徑與參數快取穩定性回歸測試。
/// </summary>
[TestClass]
public sealed class OrmScopedDottedUdtAndTvpIsolationTests
{
    private static SqlUdtRegistration<T> CreateUdtReg<T>(string sqlName) where T : struct
    {
        var baseReg = new SqlUdtRegistration(
            typeof(T),
            sqlName,
            typeof(T).AssemblyQualifiedName!,
            Microsoft.SqlServer.Server.Format.UserDefined,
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

    #region 參數快取與非 PLP 串流防禦（#1）

    /// <summary>驗證 Image 參數值為一般 byte[] 時，IsParamListStateStable 應回傳 true。</summary>
    [TestMethod]
    public void Given_ImageParameterWithByteArray_When_IsParamListStateStableCalled_Then_ReturnsTrue()
    {
        // Arrange
        var param = new SqlParameter("@p", SqlDbType.Image) { Value = new byte[] { 1, 2, 3 } };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsTrue(stable);
    }

    /// <summary>驗證 Image 參數值為 Stream 時，IsParamListStateStable 應回傳 false 以避免略過 FixStreamDataForNonPLP。</summary>
    [TestMethod]
    public void Given_ImageParameterWithStream_When_IsParamListStateStableCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        var param = new SqlParameter("@p", SqlDbType.Image) { Value = stream };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 Text 參數值為 TextReader 時，IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_TextParameterWithTextReader_When_IsParamListStateStableCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var reader = new StringReader("hello");
        var param = new SqlParameter("@p", SqlDbType.Text) { Value = reader };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 NText 參數值為 XmlReader 時，IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_NTextParameterWithXmlReader_When_IsParamListStateStableCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var sr = new StringReader("<root/>");
        using var xr = XmlReader.Create(sr);
        var param = new SqlParameter("@p", SqlDbType.NText) { Value = xr };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 Xml 參數值為一般 string 時，IsParamListStateStable 應回傳 true。</summary>
    [TestMethod]
    public void Given_XmlParameterWithString_When_IsParamListStateStableCalled_Then_ReturnsTrue()
    {
        // Arrange
        var param = new SqlParameter("@x", SqlDbType.Xml) { Value = "<root/>" };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsTrue(stable);
    }

    /// <summary>驗證 Xml 參數值為 Stream 時，IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_XmlParameterWithStream_When_IsParamListStateStableCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var stream = new MemoryStream(new byte[] { (byte)'<', (byte)'a', (byte)'/', (byte)'>' });
        var param = new SqlParameter("@x", SqlDbType.Xml) { Value = stream };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 Xml 參數值為 TextReader 時，IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_XmlParameterWithTextReader_When_IsParamListStateStableCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var reader = new StringReader("<a/>");
        var param = new SqlParameter("@x", SqlDbType.Xml) { Value = reader };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證 Xml 參數值為 XmlReader 時，IsParamListStateStable 應回傳 false。</summary>
    [TestMethod]
    public void Given_XmlParameterWithXmlReader_When_IsParamListStateStableCalled_Then_ReturnsFalse()
    {
        // Arrange
        using var sr = new StringReader("<a/>");
        using var xr = XmlReader.Create(sr);
        var param = new SqlParameter("@x", SqlDbType.Xml) { Value = xr };

        // Act
        bool stable = param.IsParamListStateStable();

        // Assert
        Assert.IsFalse(stable);
    }

    /// <summary>驗證已建立參數清單快取的 Image 命令改以 Stream 重複執行時，仍會執行 FixStreamDataForNonPLP 並正確傳送。</summary>
    [TestMethod]
    public async Task Given_CachedImageCommandReusedWithStream_When_Executed_Then_ReturnsStreamByteLength()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT DATALENGTH(@p)", conn);
        var param = new SqlParameter("@p", SqlDbType.Image) { Value = new byte[] { 1, 2, 3, 4 } };
        cmd.Parameters.Add(param);
        _ = await cmd.ExecuteScalarAsync();
        using var stream = new MemoryStream(new byte[] { 10, 20, 30, 40, 50, 60 });
        param.Value = stream;

        // Act
        object? length = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(6L, Convert.ToInt64(length, CultureInfo.InvariantCulture));
    }

    /// <summary>驗證已建立參數清單快取的 NText 命令改以 TextReader 重複執行時，仍會執行 FixStreamDataForNonPLP 並正確傳送。</summary>
    [TestMethod]
    public async Task Given_CachedNTextCommandReusedWithTextReader_When_Executed_Then_ReturnsReaderByteLength()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT DATALENGTH(@p)", conn);
        var param = new SqlParameter("@p", SqlDbType.NText) { Value = "hi" };
        cmd.Parameters.Add(param);
        _ = await cmd.ExecuteScalarAsync();
        using var reader = new StringReader("hello");
        param.Value = reader;

        // Act
        object? length = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(10L, Convert.ToInt64(length, CultureInfo.InvariantCulture));
    }

    #endregion

    #region TVP 保留 CLR null（#2）

    /// <summary>驗證 SetTvpParam 傳入 null reader 時保留 CLR null 且通過 SqlParameter.Validate 而不拋例外。</summary>
    [TestMethod]
    public void Given_NullReader_When_SetTvpParamCalled_Then_PreservesClrNullAndPassesValidate()
    {
        // Arrange
        using var cmd = new SqlCommand();
        List<DbDataReader>? tvpReaders = null;

        // Act
        SqlParameter p = SqlOrmRuntime.SetTvpParam(cmd, 0, "@Items", "dbo.ScopedItemTvp", null, ref tvpReaders);
        p.Validate(0, isCommandProc: false);

        // Assert
        Assert.IsNull(p.Value);
        Assert.AreEqual(SqlDbType.Structured, p.SqlDbType);
        Assert.AreEqual("dbo.ScopedItemTvp", p.TypeName);
        Assert.IsNull(tvpReaders);
    }

    /// <summary>驗證 AddTvpParam 傳入 null reader 時保留 CLR null 且通過 SqlParameter.Validate 而不拋例外。</summary>
    [TestMethod]
    public void Given_NullReader_When_AddTvpParamCalled_Then_PreservesClrNullAndPassesValidate()
    {
        // Arrange
        using var cmd = new SqlCommand();
        List<DbDataReader>? tvpReaders = null;

        // Act
        SqlParameter p = SqlOrmRuntime.AddTvpParam(cmd, "@Items", "dbo.ScopedItemTvp", null, ref tvpReaders);
        p.Validate(0, isCommandProc: false);

        // Assert
        Assert.IsNull(p.Value);
        Assert.AreEqual(SqlDbType.Structured, p.SqlDbType);
        Assert.AreEqual("dbo.ScopedItemTvp", p.TypeName);
        Assert.IsNull(tvpReaders);
    }

    /// <summary>驗證 CoerceParameterValue 對 SqlDbType.Structured 與 CLR null 應回傳 null 而非 DBNull.Value。</summary>
    [TestMethod]
    public void Given_NullValueWithStructuredDbType_When_CoerceParameterValueCalled_Then_ReturnsClrNull()
    {
        // Arrange
        object? value = null;

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(value, SqlDbType.Structured);

        // Assert
        Assert.IsNull(coerced);
    }

    /// <summary>驗證 CoerceParameterValue 對 SqlDbType.Structured 與明確傳入的 DBNull.Value 仍保留 DBNull.Value。</summary>
    [TestMethod]
    public void Given_ExplicitDbNullWithStructuredDbType_When_CoerceParameterValueCalled_Then_PreservesDbNull()
    {
        // Arrange
        object value = DBNull.Value;

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(value, SqlDbType.Structured);

        // Assert
        Assert.AreEqual(DBNull.Value, coerced);
    }

    /// <summary>驗證 CoerceParameterValue 對非 TVP 型別與 CLR null 仍維持轉換為 DBNull.Value。</summary>
    [TestMethod]
    public void Given_NullValueWithNonStructuredDbType_When_CoerceParameterValueCalled_Then_ReturnsDbNull()
    {
        // Arrange
        object? value = null;

        // Act
        object? coerced = SqlOrmRuntime.CoerceParameterValue(value, SqlDbType.NVarChar);

        // Assert
        Assert.AreEqual(DBNull.Value, coerced);
    }

    /// <summary>驗證 SqlDynamicParameters 綁定 null 的 Structured TVP 參數時保留 CLR null 並通過 Validate。</summary>
    [TestMethod]
    public void Given_NullTvpInDynamicParameters_When_AppliedToCommand_Then_PreservesClrNullAndPassesValidate()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Items", null, SqlDbType.Structured, typeName: "dbo.ScopedItemTvp");
        using var cmd = new SqlCommand();

        // Act
        dp.ApplyTo(cmd);
        cmd.Parameters[0].Validate(0, isCommandProc: false);

        // Assert
        Assert.IsNull(cmd.Parameters[0].Value);
        Assert.AreEqual(SqlDbType.Structured, cmd.Parameters[0].SqlDbType);
    }

    /// <summary>驗證 SqlDynamicParameters 明確傳入 DBNull.Value 作為 Structured TVP 時，Validate 仍會拋出 NotSupportedException。</summary>
    [TestMethod]
    public void Given_ExplicitDbNullTvpInDynamicParameters_When_Validated_Then_ThrowsNotSupportedException()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Items", DBNull.Value, SqlDbType.Structured, typeName: "dbo.ScopedItemTvp");
        using var cmd = new SqlCommand();
        dp.ApplyTo(cmd);

        // Act
        Action act = () => cmd.Parameters[0].Validate(0, isCommandProc: false);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SetTypedParam 綁定 null 的 Structured TVP 參數時保留 CLR null 並通過 Validate。</summary>
    [TestMethod]
    public void Given_NullTvpInSetTypedParam_When_Called_Then_PreservesClrNullAndPassesValidate()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlParameter p = SqlOrmRuntime.SetTypedParam(cmd, 0, "@Items", null, SqlDbType.Structured, typeName: "dbo.ScopedItemTvp");
        p.Validate(0, isCommandProc: false);

        // Assert
        Assert.IsNull(p.Value);
        Assert.AreEqual(SqlDbType.Structured, p.SqlDbType);
    }

    #endregion

    #region UDT 跨 schema 隔離與無括號含點名稱解析（#3）

    /// <summary>驗證註冊於 [dbo].[sales.ScopedSqlPoint] 之 UDT 不會被無括號查詢 sales.ScopedSqlPoint 跨 schema 誤配。</summary>
    [TestMethod]
    public void Given_SchemaQualifiedDottedUdt_When_TryGetByNameWithUnbracketedDottedName_Then_DoesNotCrossMatch()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateUdtReg<ScopedDboDottedPointUdt>("[dbo].[sales.ScopedSqlPoint]"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("sales.ScopedSqlPoint", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsFalse(matched);
        Assert.IsNull(reg);
    }

    /// <summary>驗證註冊於 [dbo].[sales.ScopedSqlPoint] 之 UDT 以相符 schema 查詢 dbo.[sales.ScopedSqlPoint] 時可正確命中。</summary>
    [TestMethod]
    public void Given_SchemaQualifiedDottedUdt_When_TryGetByNameWithMatchingSchema_Then_MatchesRegisteredUdt()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateUdtReg<ScopedDboDottedPointUdt>("[dbo].[sales.ScopedSqlPoint]"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("dbo.[sales.ScopedSqlPoint]", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(ScopedDboDottedPointUdt), reg.ClrType);
    }

    /// <summary>驗證無 schema 之單段含點 UDT [Geo.ScopedSqlPoint] 以無括號名稱 Geo.ScopedSqlPoint 查詢時仍可正確命中。</summary>
    [TestMethod]
    public void Given_SchemaLessDottedUdt_When_TryGetByNameWithUnbracketedDottedName_Then_StillMatches()
    {
        // Arrange
        SqlUdtRegistry.Register(CreateUdtReg<UnqualifiedDottedPointUdt>("[Geo.ScopedSqlPoint]"));

        // Act
        bool matched = SqlUdtRegistry.TryGetByName("Geo.ScopedSqlPoint", out SqlUdtRegistration? reg);

        // Assert
        Assert.IsTrue(matched);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(UnqualifiedDottedPointUdt), reg.ClrType);
    }

    #endregion

    #region Vector 備援路徑與快路徑型別驗證一致性（#4）

    /// <summary>驗證 SequentialAccess 下讀取 NULL VECTOR(3) 呼叫 TryCopyVector&lt;Half&gt; 應拋出 NotSupportedException（與快路徑一致）。</summary>
    [TestMethod]
    public async Task Given_NullVector3WithSequentialAccess_When_TryCopyVectorHalfCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var dest = new Half[3];

        // Act
        Action act = () => reader.TryCopyVector<Half>(0, dest.AsSpan(), out _);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SequentialAccess 下讀取 NULL VECTOR(3) 呼叫 TryCopyVector&lt;int&gt; 應拋出 NotSupportedException。</summary>
    [TestMethod]
    public async Task Given_NullVector3WithSequentialAccess_When_TryCopyVectorIntCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var dest = new int[3];

        // Act
        Action act = () => reader.TryCopyVector<int>(0, dest.AsSpan(), out _);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SequentialAccess 下讀取非 NULL VECTOR(3) 呼叫 TryCopyVector&lt;int&gt; 應拋出 NotSupportedException 而非 InvalidCastException。</summary>
    [TestMethod]
    public async Task Given_NonNullVector3WithSequentialAccess_When_TryCopyVectorIntCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST('[1,2,3]' AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var dest = new int[3];

        // Act
        Action act = () => reader.TryCopyVector<int>(0, dest.AsSpan(), out _);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SequentialAccess 下讀取 NULL VECTOR(3) 呼叫合法的 TryCopyVector&lt;float&gt; 應回傳 false 且寫入 0 筆。</summary>
    [TestMethod]
    public async Task Given_NullVector3WithSequentialAccess_When_TryCopyVectorFloatCalled_Then_ReturnsFalseWithZeroWritten()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());
        var dest = new float[3];

        // Act
        bool hasValue = reader.TryCopyVector<float>(0, dest.AsSpan(), out int written);

        // Assert
        Assert.IsFalse(hasValue);
        Assert.AreEqual(0, written);
    }

    /// <summary>驗證快路徑讀取 NULL VECTOR(3) 呼叫 TryGetOrmVector&lt;Half&gt; 應於判斷 IsNull 前即拋出 NotSupportedException。</summary>
    [TestMethod]
    public async Task Given_NullVector3OnFastPath_When_TryGetOrmVectorHalfCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => reader.TryGetOrmVector<Half>(0, out _);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SequentialAccess 備援路徑讀取 NULL VECTOR(3) 呼叫 TryGetOrmVector&lt;Half&gt; 應拋出 NotSupportedException。</summary>
    [TestMethod]
    public async Task Given_NullVector3WithSequentialAccess_When_TryGetOrmVectorHalfCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => reader.TryGetOrmVector<Half>(0, out _);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SequentialAccess 下讀取 NULL VECTOR(3) 呼叫 GetOrmVector&lt;Half&gt; 應拋出 NotSupportedException。</summary>
    [TestMethod]
    public async Task Given_NullVector3WithSequentialAccess_When_GetOrmVectorHalfCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        Action act = () => reader.GetOrmVector<Half>(0);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    /// <summary>驗證 SequentialAccess 下讀取 NULL VECTOR(3) 呼叫 ReadScalarFromReader&lt;SqlVector&lt;float&gt;&gt; 單次讀取回傳保留維度之 null 向量。</summary>
    [TestMethod]
    public async Task Given_NullVector3WithSequentialAccess_When_ReadScalarFromReaderFloatVectorCalled_Then_ReturnsServerNullVector()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(3))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        SqlVector<float> result = SqlOrmRuntime.ReadScalarFromReader<SqlVector<float>>(reader, 0);

        // Assert
        Assert.IsTrue(result.IsNull);
        Assert.AreEqual(3, result.Length);
    }

    /// <summary>驗證透過 ORM QueryFirstOrDefaultAsync&lt;SqlVector&lt;Half&gt;?&gt; 查詢 NULL VECTOR(3) 時拒絕非法縮窄轉換並拋出 NotSupportedException。</summary>
    [TestMethod]
    public async Task Given_NullVector3_When_QueryFirstOrDefaultNullableHalfVector_Then_ThrowsNotSupportedException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();

        // Act
        Func<Task> act = async () => await conn.QueryFirstOrDefaultAsync<SqlVector<Half>?>("SELECT CAST(NULL AS VECTOR(3))");

        // Assert
        await Assert.ThrowsExceptionAsync<NotSupportedException>(act);
    }

    /// <summary>驗證未定型 SELECT NULL（SQL INT）以 QueryFirstOrDefaultAsync&lt;SqlVector&lt;float&gt;?&gt; 查詢仍相容回傳 null。</summary>
    [TestMethod]
    public async Task Given_UntypedSelectNull_When_QueryFirstOrDefaultNullableFloatVector_Then_ReturnsNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        SqlVector<float>? result = await conn.QueryFirstOrDefaultAsync<SqlVector<float>?>("SELECT NULL");

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 SequentialAccess 下對未定型 SELECT NULL 呼叫 TryGetOrmVector&lt;float&gt; 仍相容回傳 false。</summary>
    [TestMethod]
    public async Task Given_UntypedSelectNullWithSequentialAccess_When_TryGetOrmVectorFloatCalled_Then_ReturnsFalse()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT NULL", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        bool hasValue = reader.TryGetOrmVector<float>(0, out SqlVector<float> vector);

        // Assert
        Assert.IsFalse(hasValue);
        Assert.IsTrue(vector.IsNull);
    }

    #endregion

    #region ConvertScalar<string> 展開 SqlVector（#5）

    /// <summary>驗證 ConvertScalar&lt;string&gt; 遇到非 null SqlVector&lt;float&gt; 時透過 GetString() 回傳 JSON 陣列字串而非型別名稱。</summary>
    [TestMethod]
    public void Given_NonNullFloatVector_When_ConvertScalarStringCalled_Then_ReturnsJsonArrayString()
    {
        // Arrange
        var vector = new SqlVector<float>(new float[] { 1f, 2f, 3f });

        // Act
        string? result = SqlOrmRuntime.ConvertScalar<string>(vector);

        // Assert
        Assert.AreEqual("[1,2,3]", result);
    }

    /// <summary>驗證 ConvertScalar&lt;string&gt; 遇到非 null SqlVector&lt;Half&gt; 時透過 GetString() 回傳 JSON 陣列字串。</summary>
    [TestMethod]
    public void Given_NonNullHalfVector_When_ConvertScalarStringCalled_Then_ReturnsJsonArrayString()
    {
        // Arrange
        var vector = new SqlVector<Half>(new Half[] { (Half)1.5f, (Half)(-2.5f) });

        // Act
        string? result = SqlOrmRuntime.ConvertScalar<string>(vector);

        // Assert
        Assert.AreEqual("[1.5,-2.5]", result);
    }

    /// <summary>驗證 ConvertScalar&lt;string&gt; 遇到 SqlVector&lt;float&gt;.Null 時應回傳 null。</summary>
    [TestMethod]
    public void Given_NullFloatVectorSentinel_When_ConvertScalarStringCalled_Then_ReturnsNull()
    {
        // Arrange
        SqlVector<float>? nullVector = SqlVector<float>.Null;

        // Act
        string? result = SqlOrmRuntime.ConvertScalar<string>(nullVector);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 ConvertScalar&lt;string&gt; 遇到 SqlVector&lt;float&gt;.CreateNull(3) 時應回傳 null。</summary>
    [TestMethod]
    public void Given_CreateNullFloatVector_When_ConvertScalarStringCalled_Then_ReturnsNull()
    {
        // Arrange
        SqlVector<float> nullVector = SqlVector<float>.CreateNull(3);

        // Act
        string? result = SqlOrmRuntime.ConvertScalar<string>(nullVector);

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 SqlDynamicParameters.Get&lt;string&gt; 讀取向量項目時應回傳 JSON 陣列字串。</summary>
    [TestMethod]
    public void Given_VectorEntryInDynamicParameters_When_GetStringCalled_Then_ReturnsJsonArrayString()
    {
        // Arrange
        var dp = new SqlDynamicParameters().AddVector("@v", new float[] { 4f, 5f });

        // Act
        string? result = dp.Get<string>("@v");

        // Assert
        Assert.AreEqual("[4,5]", result);
    }

    /// <summary>驗證透過 ExecuteScalarAsync&lt;string&gt; 讀取 SQL 2025 VECTOR 欄位時回傳 JSON 陣列字串。</summary>
    [TestMethod]
    public async Task Given_Sql2025VectorColumn_When_ExecuteScalarStringCalled_Then_ReturnsJsonArrayString()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025VectorConnectionString);
        await conn.OpenAsync();

        // Act
        string? result = await conn.ExecuteScalarAsync<string>("SELECT CAST('[1,2,3]' AS VECTOR(3))");

        // Assert
        Assert.AreEqual("[1,2,3]", result);
    }

    #endregion

    #region SqlDynamicParameters.TryGet 邊界防禦（#6）

    /// <summary>驗證 TryGet&lt;int&gt; 傳入單一 "@" 時應安全回傳 false 且不拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_BareAtSignName_When_TryGetCalled_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Id", 42);

        // Act
        bool found = dp.TryGet<int>("@", out int value);

        // Assert
        Assert.IsFalse(found);
        Assert.AreEqual(0, value);
    }

    /// <summary>驗證 TryGet&lt;int&gt; 傳入含前後空白之 " @ " 時應安全回傳 false 且不拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_WhitespacePaddedAtSignName_When_TryGetCalled_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Id", 42);

        // Act
        bool found = dp.TryGet<int>(" @ ", out int value);

        // Assert
        Assert.IsFalse(found);
        Assert.AreEqual(0, value);
    }

    /// <summary>驗證 TryGet&lt;int&gt; 傳入 null 名稱時應安全回傳 false。</summary>
    [TestMethod]
    public void Given_NullName_When_TryGetCalled_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Id", 42);

        // Act
        bool found = dp.TryGet<int>(null!, out int value);

        // Assert
        Assert.IsFalse(found);
        Assert.AreEqual(0, value);
    }

    /// <summary>驗證 TryGet&lt;int&gt; 傳入純空白字串時應安全回傳 false。</summary>
    [TestMethod]
    public void Given_WhitespaceName_When_TryGetCalled_Then_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Id", 42);

        // Act
        bool found = dp.TryGet<int>("   ", out int value);

        // Assert
        Assert.IsFalse(found);
        Assert.AreEqual(0, value);
    }

    /// <summary>驗證 TryGet&lt;int&gt; 傳入前後含空白之有效參數名稱 " @Id " 時應回傳 true 並取回正確值。</summary>
    [TestMethod]
    public void Given_ExistingParameterWithPadding_When_TryGetCalled_Then_ReturnsTrueAndValue()
    {
        // Arrange
        var dp = new SqlDynamicParameters().Add("@Id", 42);

        // Act
        bool found = dp.TryGet<int>(" @Id ", out int value);

        // Assert
        Assert.IsTrue(found);
        Assert.AreEqual(42, value);
    }

    #endregion
}
