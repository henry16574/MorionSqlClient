using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>表示測試用訂單狀態列舉。</summary>
public enum OrmOrderStatus
{
    Pending = 1,
    Paid = 2,
    Shipped = 3
}

/// <summary>表示基本 CRUD 與查詢測試使用的產品對應模型。</summary>
[SqlMap]
public sealed class OrmProductRow
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public OrmOrderStatus Status { get; set; }
    public string? Note { get; set; }
}

/// <summary>表示強型別產品新增參數模型。</summary>
public sealed class OrmProductInsertParam
{
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public OrmOrderStatus Status { get; set; }
    public string? Note { get; set; }
}

/// <summary>表示含 Output 與 ReturnValue 之預存程序參數模型。</summary>
public sealed class OrmProcOutParam
{
    public int A { get; set; }
    public int B { get; set; }

    [SqlParam("SumOut", Direction = ParameterDirection.Output)]
    public int SumOut { get; set; }

    [SqlParam("RetVal", Direction = ParameterDirection.ReturnValue)]
    public int RetVal { get; set; }
}

/// <summary>
/// 驗證即時 SQL Server (SQL 2022 Express 與 SQL 2025 LocalDB) 下編譯期攔截器之 CRUD、純量、單筆/多筆/串流查詢與參數綁定。
/// </summary>
[TestClass]
public sealed class OrmLiveQueryAndCrudTests
{
    private static async Task<string> CreateSeededTableAsync(SqlConnection conn)
    {
        string table = "dbo." + OrmTestFixture.UniqueName("OrmProd");
        await conn.ExecuteAsync($@"
            CREATE TABLE {table} (
                Id INT IDENTITY(1,1) PRIMARY KEY,
                Name NVARCHAR(100) NOT NULL,
                Price DECIMAL(18,2) NOT NULL,
                Status INT NOT NULL,
                Note NVARCHAR(100) NULL
            );
            INSERT INTO {table} (Name, Price, Status, Note) VALUES
                (N'Alpha', 10.50, 1, N'first'),
                (N'Beta', 20.00, 2, NULL),
                (N'Gamma', 30.25, 3, N'last');").ConfigureAwait(false);
        return table;
    }

    /// <summary>驗證 ExecuteAsync 使用強型別參數新增資料並於未預先開啟的連線上自動開關連線。</summary>
    [TestMethod]
    public async Task Given_ClosedConnectionAndInsertParam_When_ExecuteAsyncCalled_Then_InsertsRowAndClosesConnection()
    {
        // Arrange
        await using var setup = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(setup);
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        var param = new OrmProductInsertParam { Name = "Delta", Price = 45.75m, Status = OrmOrderStatus.Paid, Note = "new" };

        // Act
        int affected = await conn.ExecuteAsync(
            $"INSERT INTO {table} (Name, Price, Status, Note) VALUES (@Name, @Price, @Status, @Note)",
            param);

        // Assert
        Assert.AreEqual(1, affected);
        Assert.AreEqual(ConnectionState.Closed, conn.State);
    }

    /// <summary>驗證同步 Execute 搭配 SqlTransaction 回滾時應撤銷異動並維持連線開啟。</summary>
    [TestMethod]
    public async Task Given_OpenConnectionAndTransaction_When_ExecuteSyncRolledBack_Then_RevertsInsert()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        string table = await CreateSeededTableAsync(conn);

        // Act
        int affected;
        await using (SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync())
        {
            affected = conn.Execute(
                $"INSERT INTO {table} (Name, Price, Status, Note) VALUES (@Name, @Price, @Status, @Note)",
                new { Name = "Temp", Price = 1.00m, Status = 1, Note = (string?)null },
                transaction: tx);
            await tx.RollbackAsync();
        }
        int totalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table}");

        // Assert
        Assert.AreEqual(1, affected);
        Assert.AreEqual(3, totalCount);
        Assert.AreEqual(ConnectionState.Open, conn.State);
    }

    /// <summary>驗證 ExecuteScalarAsync&lt;int&gt; 正確回傳純量整數統計。</summary>
    [TestMethod]
    public async Task Given_SeededTable_When_ExecuteScalarAsyncIntCalled_Then_ReturnsRowCount()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        int count = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table}");

        // Assert
        Assert.AreEqual(3, count);
    }

    /// <summary>驗證 ExecuteScalarAsync&lt;OrmOrderStatus&gt; 正確轉換整數結果為強型別列舉。</summary>
    [TestMethod]
    public async Task Given_EnumQuery_When_ExecuteScalarAsyncEnumCalled_Then_ReturnsEnumMember()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        OrmOrderStatus status = await conn.ExecuteScalarAsync<OrmOrderStatus>($"SELECT Status FROM {table} WHERE Name = N'Gamma'");

        // Assert
        Assert.AreEqual(OrmOrderStatus.Shipped, status);
    }

    /// <summary>驗證同步 ExecuteScalar&lt;int?&gt; 面對 SQL NULL 時應回傳 null。</summary>
    [TestMethod]
    public async Task Given_NullResult_When_ExecuteScalarSyncNullableIntCalled_Then_ReturnsNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();

        // Act
        int? result = conn.ExecuteScalar<int?>("SELECT CAST(NULL AS INT)");

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>驗證 QueryAsync&lt;OrmProductRow&gt; 搭配匿名型別參數可正確具體化資料列。</summary>
    [TestMethod]
    public async Task Given_AnonymousParam_When_QueryAsyncCalled_Then_ReturnsMappedProducts()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        List<OrmProductRow> rows = await conn.QueryAsync<OrmProductRow>(
            $"SELECT Id, Name, Price, Status, Note FROM {table} WHERE Price >= @MinPrice ORDER BY Id",
            new { MinPrice = 20.00m });

        // Assert
        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual("Beta", rows[0].Name);
        Assert.IsNull(rows[0].Note);
        Assert.AreEqual(OrmOrderStatus.Shipped, rows[1].Status);
    }

    /// <summary>驗證同步 Query&lt;OrmProductRow&gt; 於 SQL 2025 LocalDB 上正常運作。</summary>
    [TestMethod]
    public async Task Given_LocalDbSeededTable_When_QuerySyncCalled_Then_ReturnsAllRows()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        List<OrmProductRow> rows = conn.Query<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} ORDER BY Id");

        // Assert
        Assert.AreEqual(3, rows.Count);
        Assert.AreEqual("Alpha", rows[0].Name);
        Assert.AreEqual(10.50m, rows[0].Price);
    }

    /// <summary>驗證 QueryUnbufferedAsync&lt;OrmProductRow&gt; 以非緩衝串流逐筆列舉結果。</summary>
    [TestMethod]
    public async Task Given_SeededTable_When_QueryUnbufferedAsyncCalled_Then_StreamsAllRowsInOrder()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);
        var names = new List<string>();

        // Act
        await foreach (OrmProductRow item in conn.QueryUnbufferedAsync<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} ORDER BY Id"))
        {
            names.Add(item.Name);
        }

        // Assert
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Gamma" }, names);
    }

    /// <summary>驗證 QueryFirstAsync&lt;OrmProductRow&gt; 回傳第一筆符合資料。</summary>
    [TestMethod]
    public async Task Given_MultipleRows_When_QueryFirstAsyncCalled_Then_ReturnsFirstRow()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        OrmProductRow row = await conn.QueryFirstAsync<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} ORDER BY Id");

        // Assert
        Assert.AreEqual("Alpha", row.Name);
    }

    /// <summary>驗證 QueryFirstAsync 於查無資料時應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_EmptyResult_When_QueryFirstAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        Func<Task> act = async () => await conn.QueryFirstAsync<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} WHERE Id = -1");

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>驗證 QueryFirstOrDefaultAsync 於查無資料時應回傳 null。</summary>
    [TestMethod]
    public async Task Given_EmptyResult_When_QueryFirstOrDefaultAsyncCalled_Then_ReturnsNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        OrmProductRow? row = await conn.QueryFirstOrDefaultAsync<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} WHERE Id = -1");

        // Assert
        Assert.IsNull(row);
    }

    /// <summary>驗證同步 QueryFirstOrDefault 於查無資料時應回傳 null。</summary>
    [TestMethod]
    public async Task Given_EmptyResult_When_QueryFirstOrDefaultSyncCalled_Then_ReturnsNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        OrmProductRow? row = conn.QueryFirstOrDefault<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} WHERE Id = -1");

        // Assert
        Assert.IsNull(row);
    }

    /// <summary>驗證 QuerySingleAsync 於僅有一筆符合資料時正確回傳該列。</summary>
    [TestMethod]
    public async Task Given_SingleMatchingRow_When_QuerySingleAsyncCalled_Then_ReturnsRow()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        OrmProductRow row = await conn.QuerySingleAsync<OrmProductRow>(
            $"SELECT Id, Name, Price, Status, Note FROM {table} WHERE Name = @Name",
            new { Name = "Beta" });

        // Assert
        Assert.AreEqual("Beta", row.Name);
        Assert.AreEqual(20.00m, row.Price);
    }

    /// <summary>驗證 QuerySingleAsync 於超過一筆資料時應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_MultipleRows_When_QuerySingleAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        Func<Task> act = async () => await conn.QuerySingleAsync<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table}");

        // Assert
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(act);
    }

    /// <summary>驗證 QuerySingleOrDefaultAsync 於查無資料時應回傳 null。</summary>
    [TestMethod]
    public async Task Given_EmptyResult_When_QuerySingleOrDefaultAsyncCalled_Then_ReturnsNull()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        OrmProductRow? row = await conn.QuerySingleOrDefaultAsync<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table} WHERE Id = -1");

        // Assert
        Assert.IsNull(row);
    }

    /// <summary>驗證同步 QuerySingleOrDefault 於超過一筆資料時應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_MultipleRows_When_QuerySingleOrDefaultSyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        Action act = () => conn.QuerySingleOrDefault<OrmProductRow>($"SELECT Id, Name, Price, Status, Note FROM {table}");

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證匿名型別內含 IEnumerable&lt;int&gt; 時應自動展開 IN 子句並過濾資料。</summary>
    [TestMethod]
    public async Task Given_InClauseIntArray_When_QueryAsyncCalled_Then_FiltersMatchingIds()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        List<string> names = await conn.QueryAsync<string>(
            $"SELECT Name FROM {table} WHERE Id IN @Ids ORDER BY Id",
            new { Ids = new[] { 1, 3 } });

        // Assert
        CollectionAssert.AreEqual(new[] { "Alpha", "Gamma" }, names);
    }

    /// <summary>驗證空陣列 IN 子句展開為安全空集合條件並回傳 0 筆結果。</summary>
    [TestMethod]
    public async Task Given_EmptyInClauseArray_When_QueryAsyncCalled_Then_ReturnsEmptyList()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        List<int> ids = await conn.QueryAsync<int>(
            $"SELECT Id FROM {table} WHERE Id IN @Ids",
            new { Ids = Array.Empty<int>() });

        // Assert
        Assert.AreEqual(0, ids.Count);
    }

    /// <summary>驗證 ValueTuple 同時作為查詢參數與具名結果元組時可零反射往返。</summary>
    [TestMethod]
    public async Task Given_ValueTupleParamAndResult_When_QueryFirstAsyncCalled_Then_MapsTupleRoundtrip()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string table = await CreateSeededTableAsync(conn);

        // Act
        (int Id, string Name, decimal Price) row = await conn.QueryFirstAsync<(int Id, string Name, decimal Price)>(
            $"SELECT Id, Name, Price FROM {table} WHERE Id = @Id AND Name = @Name",
            (Id: 2, Name: "Beta"));

        // Assert
        Assert.AreEqual(2, row.Id);
        Assert.AreEqual("Beta", row.Name);
        Assert.AreEqual(20.00m, row.Price);
    }

    /// <summary>驗證傳入 Dictionary&lt;string, object?&gt; 作為參數時應正確綁定並執行。</summary>
    [TestMethod]
    public async Task Given_DictionaryParam_When_ExecuteScalarAsyncCalled_Then_BindsValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        var param = new Dictionary<string, object?> { ["X"] = 15, ["Y"] = 27 };

        // Act
        int sum = await conn.ExecuteScalarAsync<int>("SELECT @X + @Y", param);

        // Assert
        Assert.AreEqual(42, sum);
    }

    /// <summary>驗證傳入 SqlParameter[] 與單一 SqlParameter 時皆可正確綁定。</summary>
    [TestMethod]
    public async Task Given_SqlParameterArray_When_ExecuteScalarAsyncCalled_Then_BindsParameters()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        SqlParameter[] parameters = { new("@A", 11), new("@B", 22) };

        // Act
        int sum = await conn.ExecuteScalarAsync<int>("SELECT @A + @B", parameters);

        // Assert
        Assert.AreEqual(33, sum);
    }

    /// <summary>驗證預存程序搭配強型別參數類別之 Output 與 ReturnValue 應自動回寫至屬性。</summary>
    [TestMethod]
    public async Task Given_StoredProcWithTypedOutParam_When_ExecuteAsyncCalled_Then_ReadsBackOutputAndReturn()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string proc = "dbo." + OrmTestFixture.UniqueName("AddProc");
        await conn.ExecuteAsync($"CREATE PROCEDURE {proc} @A INT, @B INT, @SumOut INT OUTPUT AS BEGIN SET @SumOut = @A + @B; RETURN @A * @B; END;");
        var param = new OrmProcOutParam { A = 6, B = 7 };

        // Act
        await conn.ExecuteAsync(proc, param, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(13, param.SumOut);
        Assert.AreEqual(42, param.RetVal);
    }

    /// <summary>驗證預存程序搭配 SqlDynamicParameters 應正確回寫字串與整數 Output 參數。</summary>
    [TestMethod]
    public async Task Given_StoredProcWithDynamicParameters_When_ExecuteAsyncCalled_Then_ReadsBackTypedOutputs()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        string proc = "dbo." + OrmTestFixture.UniqueName("EchoProc");
        await conn.ExecuteAsync($"CREATE PROCEDURE {proc} @InOut INT OUTPUT, @Msg NVARCHAR(50) OUTPUT AS BEGIN SET @InOut = @InOut * 2; SET @Msg = N'ok-aot'; RETURN 99; END;");
        var dp = new SqlDynamicParameters()
            .Add("InOut", 21, SqlDbType.Int, ParameterDirection.InputOutput)
            .Add("Msg", null, SqlDbType.NVarChar, ParameterDirection.Output, size: 50)
            .Add("Ret", null, SqlDbType.Int, ParameterDirection.ReturnValue);

        // Act
        await conn.ExecuteAsync(proc, dp, commandType: CommandType.StoredProcedure);

        // Assert
        Assert.AreEqual(42, dp.Get<int>("InOut"));
        Assert.AreEqual("ok-aot", dp.Get<string>("Msg"));
        Assert.AreEqual(99, dp.Get<int>("Ret"));
    }
}
