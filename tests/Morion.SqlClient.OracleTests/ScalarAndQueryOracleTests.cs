extern alias OfficialClient;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;

namespace Morion.SqlClient.OracleTests;

/// <summary>
/// 驗證純量型別、中繼資料、預存程序、批次命令、交易、MARS 與錯誤事件與官方套件之一致性。
/// </summary>
[TestClass]
public sealed class ScalarAndQueryOracleTests
{
    /// <summary>
    /// 驗證多型別參數化查詢之 <c>GetFieldType</c>、<c>GetDataTypeName</c>、<c>IsDBNull</c> 與架構表與官方一致。
    /// </summary>
    [TestMethod]
    public async Task Given_AllScalarTypes_When_QueriedWithBothClients_Then_ValuesAndMetadataMatchOfficial()
    {
        // Arrange
        var guid = Guid.NewGuid();
        var dt = new DateTime(2026, 11, 20, 9, 45, 30, DateTimeKind.Unspecified);
        var dto = new DateTimeOffset(2026, 11, 20, 9, 45, 30, TimeSpan.FromHours(8));
        byte[] bin = { 0x0A, 0x0B, 0x0C, 0xFF };
        const string sql = @"
            SELECT
                CAST(1 AS bit) AS CBit,
                CAST(200 AS tinyint) AS CTiny,
                CAST(-320 AS smallint) AS CSmall,
                CAST(42 AS int) AS CInt,
                CAST(9000000000 AS bigint) AS CBig,
                CAST(1.5 AS real) AS CReal,
                CAST(3.25 AS float) AS CFloat,
                CAST(1234.5678 AS decimal(18,4)) AS CDec,
                @guid AS CGuid,
                @dt AS CDt,
                @dto AS CDto,
                N'中文AOT' AS CNVar,
                @bin AS CBin,
                CAST(NULL AS nvarchar(10)) AS CNull";

        // Act
        (object[] aotVals, Type?[] aotTypes, string[] aotNames, Type?[] aotSchemaTypes) = await ExecuteScalarRowAotAsync(sql, guid, dt, dto, bin);
        (object[] offVals, Type?[] offTypes, string[] offNames, Type?[] offSchemaTypes) = await ExecuteScalarRowOfficialAsync(sql, guid, dt, dto, bin);

        // Assert
        Assert.AreEqual(offVals.Length, aotVals.Length);
        for (int i = 0; i < offVals.Length; i++)
        {
            Assert.AreEqual(offTypes[i], aotTypes[i], $"FieldType mismatch at {i}");
            Assert.AreEqual(offNames[i], aotNames[i], $"DataTypeName mismatch at {i}");
            Assert.AreEqual(offSchemaTypes[i], aotSchemaTypes[i], $"SchemaTable DataType mismatch at {i}");
            if (offVals[i] is byte[] ob && aotVals[i] is byte[] ab)
            {
                CollectionAssert.AreEqual(ob, ab);
            }
            else
            {
                Assert.AreEqual(offVals[i], aotVals[i], $"Value mismatch at {i}");
            }
        }
    }

    /// <summary>
    /// 驗證預存程序之 <c>Output</c> 參數與 <c>ReturnValue</c> 行為與官方套件完全一致。
    /// </summary>
    [TestMethod]
    public async Task Given_StoredProcedureWithOutputAndReturn_When_Executed_Then_ResultsMatchOfficial()
    {
        // Arrange
        string procName = "dbo.OracleProc_" + Guid.NewGuid().ToString("N")[..8];
        await using (var setup = new SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await setup.OpenAsync();
            await using var ddl = new SqlCommand($@"
                CREATE PROCEDURE {procName} @X INT, @Y INT, @Sum INT OUTPUT
                AS BEGIN SET @Sum = @X + @Y; RETURN @X * @Y; END;", setup);
            await ddl.ExecuteNonQueryAsync();
        }

        // Act
        (int aotSum, int aotRet) = await ExecProcAotAsync(procName, 8, 9);
        (int offSum, int offRet) = await ExecProcOfficialAsync(procName, 8, 9);

        // Assert
        Assert.AreEqual(offSum, aotSum);
        Assert.AreEqual(offRet, aotRet);
    }

    /// <summary>
    /// 驗證 <see cref="SqlBatch"/> 多重結果集、<see cref="SqlTransaction"/> 儲存點與 MARS 行為與官方一致。
    /// </summary>
    [TestMethod]
    public async Task Given_BatchTransactionAndMars_When_Executed_Then_OutcomesMatchOfficial()
    {
        // Arrange
        var marsCs = new SqlConnectionStringBuilder(OracleTestFixture.ExpressConnectionString) { MultipleActiveResultSets = true }.ConnectionString;

        // Act
        (int aotB1, int aotB2, int aotTxSum, int aotMars) = await RunBatchTxMarsAotAsync(marsCs);
        (int offB1, int offB2, int offTxSum, int offMars) = await RunBatchTxMarsOfficialAsync(marsCs);

        // Assert
        Assert.AreEqual(offB1, aotB1);
        Assert.AreEqual(offB2, aotB2);
        Assert.AreEqual(offTxSum, aotTxSum);
        Assert.AreEqual(offMars, aotMars);
    }

    /// <summary>
    /// 驗證伺服器端拋出 <c>THROW</c> 例外之錯誤編號、狀態與 <c>InfoMessage</c> 事件與官方完全一致。
    /// </summary>
    [TestMethod]
    public async Task Given_ServerThrowAndPrint_When_Executed_Then_ErrorAndInfoMessageMatchOfficial()
    {
        // Arrange
        const string printSql = "PRINT N'OraclePing';";
        const string throwSql = "THROW 52100, N'OracleErr', 3;";

        // Act
        (int aotNum, byte aotState, string aotInfo) = await RunErrorAndInfoAotAsync(printSql, throwSql);
        (int offNum, byte offState, string offInfo) = await RunErrorAndInfoOfficialAsync(printSql, throwSql);

        // Assert
        Assert.AreEqual(offNum, aotNum);
        Assert.AreEqual(offState, aotState);
        Assert.AreEqual(offInfo, aotInfo);
    }

    private static async Task<(object[], Type?[], string[], Type?[])> ExecuteScalarRowAotAsync(string sql, Guid g, DateTime dt, DateTimeOffset dto, byte[] bin)
    {
        await using var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@guid", g);
        cmd.Parameters.AddWithValue("@dt", dt);
        cmd.Parameters.AddWithValue("@dto", dto);
        cmd.Parameters.AddWithValue("@bin", bin);
        await using SqlDataReader r = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await r.ReadAsync());
        DataTable? st = r.GetSchemaTable();
        return ReadRowAndMeta(r, st!);
    }

    private static async Task<(object[], Type?[], string[], Type?[])> ExecuteScalarRowOfficialAsync(string sql, Guid g, DateTime dt, DateTimeOffset dto, byte[] bin)
    {
        await using var conn = new OfficialSql.SqlConnection(OracleTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new OfficialSql.SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@guid", g);
        cmd.Parameters.AddWithValue("@dt", dt);
        cmd.Parameters.AddWithValue("@dto", dto);
        cmd.Parameters.AddWithValue("@bin", bin);
        await using OfficialSql.SqlDataReader r = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await r.ReadAsync());
        DataTable? st = r.GetSchemaTable();
        return ReadRowAndMeta(r, st!);
    }

    private static (object[], Type?[], string[], Type?[]) ReadRowAndMeta(DbDataReader r, DataTable st)
    {
        int n = r.FieldCount;
        object[] vals = new object[n];
        Type?[] types = new Type?[n];
        string[] names = new string[n];
        Type?[] stTypes = new Type?[n];
        r.GetValues(vals);
        for (int i = 0; i < n; i++)
        {
            types[i] = r.GetFieldType(i);
            names[i] = r.GetDataTypeName(i);
            stTypes[i] = st.Rows[i][SchemaTableColumn.DataType] as Type;
        }
        return (vals, types, names, stTypes);
    }

    private static async Task<(int, int)> ExecProcAotAsync(string procName, int x, int y)
    {
        await using var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(procName, conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@X", x);
        cmd.Parameters.AddWithValue("@Y", y);
        SqlParameter s = cmd.Parameters.Add("@Sum", SqlDbType.Int); s.Direction = ParameterDirection.Output;
        SqlParameter ret = cmd.Parameters.Add("@Ret", SqlDbType.Int); ret.Direction = ParameterDirection.ReturnValue;
        await cmd.ExecuteNonQueryAsync();
        return ((int)s.Value, (int)ret.Value);
    }

    private static async Task<(int, int)> ExecProcOfficialAsync(string procName, int x, int y)
    {
        await using var conn = new OfficialSql.SqlConnection(OracleTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var cmd = new OfficialSql.SqlCommand(procName, conn) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@X", x);
        cmd.Parameters.AddWithValue("@Y", y);
        var s = cmd.Parameters.Add("@Sum", SqlDbType.Int); s.Direction = ParameterDirection.Output;
        var ret = cmd.Parameters.Add("@Ret", SqlDbType.Int); ret.Direction = ParameterDirection.ReturnValue;
        await cmd.ExecuteNonQueryAsync();
        return ((int)s.Value, (int)ret.Value);
    }

    private static async Task<(int, int, int, int)> RunBatchTxMarsAotAsync(string marsCs)
    {
        await using var conn = new SqlConnection(marsCs);
        await conn.OpenAsync();
        await using var batch = new SqlBatch(conn);
        var c1 = new SqlBatchCommand("SELECT @a + 1"); c1.Parameters.Add(new SqlParameter("@a", 10));
        var c2 = new SqlBatchCommand("SELECT @b + 2"); c2.Parameters.Add(new SqlParameter("@b", 20));
        batch.BatchCommands.Add(c1); batch.BatchCommands.Add(c2);
        int b1, b2;
        await using (SqlDataReader r = await batch.ExecuteReaderAsync())
        {
            Assert.IsTrue(await r.ReadAsync()); b1 = r.GetInt32(0);
            Assert.IsTrue(await r.NextResultAsync() && await r.ReadAsync()); b2 = r.GetInt32(0);
        }

        await using var ddl = new SqlCommand("CREATE TABLE #T (V INT NOT NULL);", conn);
        await ddl.ExecuteNonQueryAsync();
        await using (SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync())
        {
            await using var cmd = new SqlCommand("INSERT INTO #T VALUES (10);", conn, tx);
            await cmd.ExecuteNonQueryAsync();
            tx.Save("s1");
            cmd.CommandText = "INSERT INTO #T VALUES (99);";
            await cmd.ExecuteNonQueryAsync();
            tx.Rollback("s1");
            await tx.CommitAsync();
        }
        int txSum;
        await using (var sumCmd = new SqlCommand("SELECT SUM(V) FROM #T", conn))
            txSum = Convert.ToInt32(await sumCmd.ExecuteScalarAsync());

        int marsTotal = 0;
        await using var outer = new SqlCommand("SELECT 1 UNION ALL SELECT 2", conn);
        await using SqlDataReader rOuter = await outer.ExecuteReaderAsync();
        while (await rOuter.ReadAsync())
        {
            await using var inner = new SqlCommand("SELECT V FROM #T", conn);
            await using SqlDataReader rInner = await inner.ExecuteReaderAsync();
            while (await rInner.ReadAsync()) marsTotal += rInner.GetInt32(0);
        }
        return (b1, b2, txSum, marsTotal);
    }

    private static async Task<(int, int, int, int)> RunBatchTxMarsOfficialAsync(string marsCs)
    {
        await using var conn = new OfficialSql.SqlConnection(marsCs);
        await conn.OpenAsync();
        await using var batch = new OfficialSql.SqlBatch(conn);
        var c1 = new OfficialSql.SqlBatchCommand("SELECT @a + 1"); c1.Parameters.Add(new OfficialSql.SqlParameter("@a", 10));
        var c2 = new OfficialSql.SqlBatchCommand("SELECT @b + 2"); c2.Parameters.Add(new OfficialSql.SqlParameter("@b", 20));
        batch.BatchCommands.Add(c1); batch.BatchCommands.Add(c2);
        int b1, b2;
        await using (OfficialSql.SqlDataReader r = await batch.ExecuteReaderAsync())
        {
            Assert.IsTrue(await r.ReadAsync()); b1 = r.GetInt32(0);
            Assert.IsTrue(await r.NextResultAsync() && await r.ReadAsync()); b2 = r.GetInt32(0);
        }

        await using var ddl = new OfficialSql.SqlCommand("CREATE TABLE #T (V INT NOT NULL);", conn);
        await ddl.ExecuteNonQueryAsync();
        await using (var tx = (OfficialSql.SqlTransaction)await conn.BeginTransactionAsync())
        {
            await using var cmd = new OfficialSql.SqlCommand("INSERT INTO #T VALUES (10);", conn, tx);
            await cmd.ExecuteNonQueryAsync();
            tx.Save("s1");
            cmd.CommandText = "INSERT INTO #T VALUES (99);";
            await cmd.ExecuteNonQueryAsync();
            tx.Rollback("s1");
            await tx.CommitAsync();
        }
        int txSum;
        await using (var sumCmd = new OfficialSql.SqlCommand("SELECT SUM(V) FROM #T", conn))
            txSum = Convert.ToInt32(await sumCmd.ExecuteScalarAsync());

        int marsTotal = 0;
        await using var outer = new OfficialSql.SqlCommand("SELECT 1 UNION ALL SELECT 2", conn);
        await using OfficialSql.SqlDataReader rOuter = await outer.ExecuteReaderAsync();
        while (await rOuter.ReadAsync())
        {
            await using var inner = new OfficialSql.SqlCommand("SELECT V FROM #T", conn);
            await using OfficialSql.SqlDataReader rInner = await inner.ExecuteReaderAsync();
            while (await rInner.ReadAsync()) marsTotal += rInner.GetInt32(0);
        }
        return (b1, b2, txSum, marsTotal);
    }

    private static async Task<(int, byte, string)> RunErrorAndInfoAotAsync(string printSql, string throwSql)
    {
        string info = string.Empty;
        await using var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString);
        conn.InfoMessage += (_, e) => info = e.Message;
        await conn.OpenAsync();
        await using (var p = new SqlCommand(printSql, conn)) await p.ExecuteNonQueryAsync();
        try
        {
            await using var t = new SqlCommand(throwSql, conn);
            await t.ExecuteNonQueryAsync();
            throw new AssertFailedException("Expected SqlException");
        }
        catch (SqlException ex)
        {
            return (ex.Number, ex.State, info);
        }
    }

    private static async Task<(int, byte, string)> RunErrorAndInfoOfficialAsync(string printSql, string throwSql)
    {
        string info = string.Empty;
        await using var conn = new OfficialSql.SqlConnection(OracleTestFixture.ExpressConnectionString);
        conn.InfoMessage += (_, e) => info = e.Message;
        await conn.OpenAsync();
        await using (var p = new OfficialSql.SqlCommand(printSql, conn)) await p.ExecuteNonQueryAsync();
        try
        {
            await using var t = new OfficialSql.SqlCommand(throwSql, conn);
            await t.ExecuteNonQueryAsync();
            throw new AssertFailedException("Expected Official SqlException");
        }
        catch (OfficialSql.SqlException ex)
        {
            return (ex.Number, ex.State, info);
        }
    }
}
