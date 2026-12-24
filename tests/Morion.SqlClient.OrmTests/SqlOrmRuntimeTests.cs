using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using NSubstitute;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="SqlRowMapperRegistry"/> 與 <see cref="SqlOrmRuntime"/> 之命令、連線、參數綁定與型別強制轉換邏輯。
/// </summary>
[TestClass]
public sealed partial class SqlOrmRuntimeTests
{
    /// <summary>測試用已註冊資料列型別。</summary>
    public sealed class RegisteredDummyRow
    {
        public int Id { get; set; }
    }

    /// <summary>測試用未註冊資料列型別。</summary>
    public sealed class UnregisteredDummyRow
    {
        public int Id { get; set; }
    }

    #region SqlRowMapperRegistry 分支測試

    /// <summary>驗證 Register 傳入 null materializer 時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullMaterializer_When_RegisterCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        ISqlRowMaterializer<RegisteredDummyRow> materializer = null!;

        // Act
        Action act = () => SqlRowMapperRegistry.Register(materializer);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證註冊 ISqlRowMaterializer 後，TryGet 應回傳 true 並取回同一實例。</summary>
    [TestMethod]
    public void Given_RegisteredMaterializer_When_TryGetCalled_Then_ReturnsTrueAndSameInstance()
    {
        // Arrange
        ISqlRowMaterializer<RegisteredDummyRow> materializer = Substitute.For<ISqlRowMaterializer<RegisteredDummyRow>>();
        SqlRowMapperRegistry.Register(materializer);

        // Act
        bool found = SqlRowMapperRegistry.TryGet(out ISqlRowMaterializer<RegisteredDummyRow>? resolved);

        // Assert
        Assert.IsTrue(found);
        Assert.AreSame(materializer, resolved);
    }

    /// <summary>驗證未註冊型別呼叫 TryGet 時，應回傳 false 且輸出 null。</summary>
    [TestMethod]
    public void Given_UnregisteredType_When_TryGetCalled_Then_ReturnsFalseAndNull()
    {
        // Arrange
        ISqlRowMaterializer<UnregisteredDummyRow>? resolved = null;

        // Act
        bool found = SqlRowMapperRegistry.TryGet(out resolved);

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(resolved);
    }

    /// <summary>驗證已註冊型別呼叫 GetRequired 時，應回傳已註冊之實例。</summary>
    [TestMethod]
    public void Given_RegisteredMaterializer_When_GetRequiredCalled_Then_ReturnsInstance()
    {
        // Arrange
        ISqlRowMaterializer<RegisteredDummyRow> materializer = Substitute.For<ISqlRowMaterializer<RegisteredDummyRow>>();
        SqlRowMapperRegistry.Register(materializer);

        // Act
        ISqlRowMaterializer<RegisteredDummyRow> resolved = SqlRowMapperRegistry.GetRequired<RegisteredDummyRow>();

        // Assert
        Assert.AreSame(materializer, resolved);
    }

    /// <summary>驗證未註冊型別呼叫 GetRequired 時，應拋出含提示訊息之 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_UnregisteredType_When_GetRequiredCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        const string expectedHint = "[SqlMap]";

        // Act
        Action act = () => SqlRowMapperRegistry.GetRequired<UnregisteredDummyRow>();

        // Assert
        InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(act);
        StringAssert.Contains(ex.Message, expectedHint);
    }

    #endregion

    #region CreateCommand、EnsureOpen 與 DisposeTvpReaders 測試

    /// <summary>驗證 CreateCommand 應正確設定 SQL、CommandTimeout 與 CommandType。</summary>
    [TestMethod]
    public void Given_CommandOptions_When_CreateCommandCalled_Then_ConfiguresSqlCommand()
    {
        // Arrange
        using var conn = new SqlConnection();

        // Act
        using SqlCommand cmd = SqlOrmRuntime.CreateCommand(conn, "dbo.MyProc", null, 45, CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual("dbo.MyProc", cmd.CommandText);
        Assert.AreEqual(45, cmd.CommandTimeout);
        Assert.AreEqual(CommandType.StoredProcedure, cmd.CommandType);
    }

    /// <summary>驗證 CreateCommand 傳入 null 連線時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullConnection_When_CreateCommandCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        SqlConnection conn = null!;

        // Act
        Action act = () => SqlOrmRuntime.CreateCommand(conn, "SELECT 1", null, null, null);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 CreateCommand 傳入 null SQL 時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullSql_When_CreateCommandCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        using var conn = new SqlConnection();

        // Act
        Action act = () => SqlOrmRuntime.CreateCommand(conn, null!, null, null, null);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 EnsureOpen 傳入 null 連線時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullConnection_When_EnsureOpenCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        SqlConnection conn = null!;

        // Act
        Action act = () => SqlOrmRuntime.EnsureOpen(conn);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 EnsureOpenAsync 傳入 null 連線時，應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public async Task Given_NullConnection_When_EnsureOpenAsyncCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        SqlConnection conn = null!;

        // Act
        Func<Task> act = async () => await SqlOrmRuntime.EnsureOpenAsync(conn, CancellationToken.None);

        // Assert
        await Assert.ThrowsExceptionAsync<ArgumentNullException>(act);
    }

    /// <summary>驗證 DisposeTvpReaders 應釋放清單中所有 DbDataReader 實例。</summary>
    [TestMethod]
    public void Given_TvpReaderList_When_DisposeTvpReadersCalled_Then_DisposesAllReaders()
    {
        // Arrange
        DbDataReader r1 = Substitute.For<DbDataReader>();
        DbDataReader r2 = Substitute.For<DbDataReader>();
        var list = new List<DbDataReader> { r1, r2 };

        // Act
        SqlOrmRuntime.DisposeTvpReaders(list);

        // Assert
        r1.Received(1).Dispose();
        r2.Received(1).Dispose();
    }

    #endregion

    #region BindFallbackParameters 全分支測試

    /// <summary>驗證 BindFallbackParameters 遇到 null 時應安全略過而不新增參數。</summary>
    [TestMethod]
    public void Given_NullParam_When_BindFallbackParametersCalled_Then_AddsNoParameters()
    {
        // Arrange
        using var cmd = new SqlCommand();

        // Act
        SqlOrmRuntime.BindFallbackParameters(cmd, null);

        // Assert
        Assert.AreEqual(0, cmd.Parameters.Count);
    }

    /// <summary>驗證 BindFallbackParameters 遇到 SqlDynamicParameters 時應正確綁定參數。</summary>
    [TestMethod]
    public void Given_SqlDynamicParameters_When_BindFallbackParametersCalled_Then_AppliesAllEntries()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var dp = new SqlDynamicParameters().Add("Id", 7);

        // Act
        SqlOrmRuntime.BindFallbackParameters(cmd, dp);

        // Assert
        Assert.AreEqual(1, cmd.Parameters.Count);
        Assert.AreEqual(7, cmd.Parameters[0].Value);
    }

    /// <summary>驗證 BindFallbackParameters 遇到未掛載之 SqlParameter 時應直接加入集合。</summary>
    [TestMethod]
    public void Given_UnparentedSqlParameter_When_BindFallbackParametersCalled_Then_AddsSameInstance()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var p = new SqlParameter("@A", 123);

        // Act
        SqlOrmRuntime.BindFallbackParameters(cmd, p);

        // Assert
        Assert.AreSame(p, cmd.Parameters[0]);
    }

    /// <summary>驗證 BindFallbackParameters 遇到已屬於其他命令之 SqlParameter 時應複製後加入。</summary>
    [TestMethod]
    public void Given_AlreadyParentedSqlParameter_When_BindFallbackParametersCalled_Then_ClonesParameter()
    {
        // Arrange
        using var owner = new SqlCommand();
        using var target = new SqlCommand();
        var p = new SqlParameter("@A", 123);
        owner.Parameters.Add(p);

        // Act
        SqlOrmRuntime.BindFallbackParameters(target, p);

        // Assert
        Assert.AreEqual(1, target.Parameters.Count);
        Assert.AreNotSame(p, target.Parameters[0]);
        Assert.AreEqual(123, target.Parameters[0].Value);
    }

    /// <summary>驗證 BindFallbackParameters 遇到 IEnumerable&lt;SqlParameter&gt; 時應略過 null 元素並綁定其餘參數。</summary>
    [TestMethod]
    public void Given_SqlParameterEnumerable_When_BindFallbackParametersCalled_Then_BindsNonNullItems()
    {
        // Arrange
        using var cmd = new SqlCommand();
        SqlParameter[] items = { new("@X", 1), null!, new("@Y", "ok") };

        // Act
        SqlOrmRuntime.BindFallbackParameters(cmd, items);

        // Assert
        Assert.AreEqual(2, cmd.Parameters.Count);
        Assert.AreEqual("@X", cmd.Parameters[0].ParameterName);
        Assert.AreEqual("@Y", cmd.Parameters[1].ParameterName);
    }

    /// <summary>驗證 BindFallbackParameters 遇到 IReadOnlyDictionary 時應依值推斷型別並綁定。</summary>
    [TestMethod]
    public void Given_ReadOnlyDictionary_When_BindFallbackParametersCalled_Then_BindsInferredParameters()
    {
        // Arrange
        using var cmd = new SqlCommand();
        IReadOnlyDictionary<string, object?> dict = new Dictionary<string, object?> { ["Count"] = 5, ["Tag"] = null };

        // Act
        SqlOrmRuntime.BindFallbackParameters(cmd, dict);

        // Assert
        Assert.AreEqual(2, cmd.Parameters.Count);
        Assert.AreEqual(5, cmd.Parameters["@Count"].Value);
        Assert.AreEqual(DBNull.Value, cmd.Parameters["@Tag"].Value);
    }

    /// <summary>驗證 BindFallbackParameters 遇到純 IEnumerable&lt;KeyValuePair&gt; 時應依序推斷綁定。</summary>
    [TestMethod]
    public void Given_KeyValuePairEnumerable_When_BindFallbackParametersCalled_Then_BindsInferredParameters()
    {
        // Arrange
        using var cmd = new SqlCommand();
        IEnumerable<KeyValuePair<string, object?>> kvps = new[]
        {
            new KeyValuePair<string, object?>("K1", 99L)
        };

        // Act
        SqlOrmRuntime.BindFallbackParameters(cmd, kvps);

        // Assert
        Assert.AreEqual(1, cmd.Parameters.Count);
        Assert.AreEqual(SqlDbType.BigInt, cmd.Parameters[0].SqlDbType);
    }

    /// <summary>驗證 BindFallbackParameters 遇到未支援的參數物件型別時應拋出 NotSupportedException。</summary>
    [TestMethod]
    public void Given_UnsupportedObject_When_BindFallbackParametersCalled_Then_ThrowsNotSupportedException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        object unsupported = new Version(1, 0);

        // Act
        Action act = () => SqlOrmRuntime.BindFallbackParameters(cmd, unsupported);

        // Assert
        Assert.ThrowsException<NotSupportedException>(act);
    }

    #endregion
}
