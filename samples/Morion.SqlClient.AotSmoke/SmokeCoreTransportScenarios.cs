using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient.AotSmoke;

internal static class SmokeCoreTransportScenarios
{
    internal static async Task RunAllAsync(string expressDbCs, string expressDbName, string localDbCs)
    {
        await RunScenario1DirectNamedPipesAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario2LoopbackTcpBridgeAsync(expressDbCs, expressDbName).ConfigureAwait(false);
        await RunScenario3LocalDbAsync(localDbCs).ConfigureAwait(false);
        await RunScenario4ConnectionPoolingAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario5CoreCrudAndScalarsAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario6SqlBatchAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario7LocalTransactionAsync(expressDbCs).ConfigureAwait(false);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static async Task RunScenario1DirectNamedPipesAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT @@VERSION, CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), SUSER_SNAME()", conn);
        await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 1: expected version row");
        string ver = r.GetString(0);
        string edition = r.GetString(1);
        string user = r.GetString(2);
        Require(ver.Contains("SQL Server", StringComparison.OrdinalIgnoreCase), "Scenario 1: expected SQL Server version");
        Console.WriteLine($"[PASS 01] Direct NP + SSPI + TLS: Edition='{edition}', User='{user}'");
    }

    private static async Task RunScenario2LoopbackTcpBridgeAsync(string expressDbCs, string dbName)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MORION_TEST_EXPRESS_SERVER")))
        {
            await using var conn = new SqlConnection(expressDbCs);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = new SqlCommand("SELECT 42 AS Answer, DB_NAME() AS DbName", conn);
            await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 2: expected TCP row");
            Require(r.GetInt32(0) == 42 && r.GetString(1) == dbName, "Scenario 2: TCP payload mismatch");
            Console.WriteLine("[PASS 02] SniTcpHandle Direct TCP (custom MORION_TEST_EXPRESS_SERVER)");
            return;
        }

        await using var bridge = new TcpToNamedPipeBridge(@"sql\query");
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:127.0.0.1,{bridge.Port}",
            InitialCatalog = dbName,
            IntegratedSecurity = true,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectTimeout = 15,
        };
        await using var bridgeConn = new SqlConnection(csb.ConnectionString);
        await bridgeConn.OpenAsync().ConfigureAwait(false);
        await using var bridgeCmd = new SqlCommand("SELECT 42 AS Answer, DB_NAME() AS DbName", bridgeConn);
        await using SqlDataReader bridgeReader = await bridgeCmd.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await bridgeReader.ReadAsync().ConfigureAwait(false), "Scenario 2: expected TCP bridge row");
        Require(bridgeReader.GetInt32(0) == 42 && bridgeReader.GetString(1) == dbName, "Scenario 2: TCP bridge payload mismatch");
        Console.WriteLine($"[PASS 02] SniTcpHandle Loopback Bridge + TLS + SSPI on port {bridge.Port}");
    }

    private static async Task RunScenario3LocalDbAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), DB_NAME()", conn);
        await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 3: expected LocalDB row");
        string pv = r.GetString(0);
        Require(pv.StartsWith("17.", StringComparison.Ordinal), $"Scenario 3: expected SQL Server 2025 (17.x), got '{pv}'");
        Console.WriteLine($"[PASS 03] SQL Server 2025 LocalDB: ProductVersion={pv}, DB={r.GetString(1)}");
    }

    private static async Task RunScenario4ConnectionPoolingAsync(string baseCs)
    {
        var csb = new SqlConnectionStringBuilder(baseCs) { Pooling = true, MaxPoolSize = 10 };
        var tasks = new List<Task<int>>();
        for (int i = 0; i < 8; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var conn = new SqlConnection(csb.ConnectionString);
                await conn.OpenAsync().ConfigureAwait(false);
                await using var cmd = new SqlCommand("SELECT @v", conn);
                cmd.Parameters.AddWithValue("@v", idx);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
            }));
        }
        int[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (int i = 0; i < 8; i++) Require(results[i] == i, $"Scenario 4: task {i} mismatch");

        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            SqlConnection.ClearPool(conn);
        }
        SqlConnection.ClearAllPools();
        Console.WriteLine("[PASS 04] Connection Pooling (concurrent 8x + ClearPool + ClearAllPools)");
    }

    private static async Task RunScenario5CoreCrudAndScalarsAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        const string ddlTable = @"
            CREATE TABLE dbo.ScalarTest (
                Id INT IDENTITY(1,1) PRIMARY KEY,
                CBit BIT NOT NULL, CTiny TINYINT NOT NULL, CSmall SMALLINT NOT NULL,
                CInt INT NOT NULL, CBig BIGINT NOT NULL, CReal REAL NOT NULL,
                CFloat FLOAT NOT NULL, CDec DECIMAL(18,4) NOT NULL, CMoney MONEY NOT NULL,
                CGuid UNIQUEIDENTIFIER NOT NULL, CDate DATE NOT NULL, CTime TIME(7) NOT NULL,
                CDt2 DATETIME2(7) NOT NULL, CDto DATETIMEOFFSET(7) NOT NULL,
                CVar VARCHAR(50) NOT NULL, CNVar NVARCHAR(100) NOT NULL,
                CMax NVARCHAR(MAX) NULL, CBin VARBINARY(MAX) NOT NULL
            );";
        const string ddlProc = @"
            CREATE PROCEDURE dbo.EchoAndSum
                @A INT, @B INT, @SumOut INT OUTPUT
            AS
            BEGIN
                SET @SumOut = @A + @B;
                RETURN @A * @B;
            END;";
        await using (var cmd = new SqlCommand(ddlTable, conn))
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        await using (var cmd = new SqlCommand(ddlProc, conn))
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        var guid = Guid.NewGuid();
        var dOnly = new DateOnly(2026, 11, 20);
        var tOnly = new TimeOnly(9, 30, 45, 123);
        var dt2 = new DateTime(2026, 11, 20, 9, 30, 45, DateTimeKind.Unspecified);
        var dto = new DateTimeOffset(2026, 11, 20, 9, 30, 45, TimeSpan.FromHours(8));
        byte[] binData = { 1, 2, 3, 254, 255 };

        await using (var ins = new SqlCommand(@"
            INSERT INTO dbo.ScalarTest (CBit,CTiny,CSmall,CInt,CBig,CReal,CFloat,CDec,CMoney,CGuid,CDate,CTime,CDt2,CDto,CVar,CNVar,CMax,CBin)
            OUTPUT INSERTED.Id
            VALUES (@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,@p12,@p13,@p14,@p15,@p16,@p17,@p18)", conn))
        {
            ins.Parameters.Add("@p1", SqlDbType.Bit).Value = true;
            ins.Parameters.Add("@p2", SqlDbType.TinyInt).Value = (byte)200;
            ins.Parameters.Add("@p3", SqlDbType.SmallInt).Value = (short)-1234;
            ins.Parameters.Add("@p4", SqlDbType.Int).Value = 987654;
            ins.Parameters.Add("@p5", SqlDbType.BigInt).Value = 9_000_000_000_001L;
            ins.Parameters.Add("@p6", SqlDbType.Real).Value = 1.5f;
            ins.Parameters.Add("@p7", SqlDbType.Float).Value = 3.14159265;
            var pDec = ins.Parameters.Add("@p8", SqlDbType.Decimal); pDec.Precision = 18; pDec.Scale = 4; pDec.Value = 12345.6789m;
            ins.Parameters.Add("@p9", SqlDbType.Money).Value = 99.95m;
            ins.Parameters.Add("@p10", SqlDbType.UniqueIdentifier).Value = guid;
            ins.Parameters.Add("@p11", SqlDbType.Date).Value = dOnly;
            ins.Parameters.Add("@p12", SqlDbType.Time).Value = tOnly;
            ins.Parameters.Add("@p13", SqlDbType.DateTime2).Value = dt2;
            ins.Parameters.Add("@p14", SqlDbType.DateTimeOffset).Value = dto;
            ins.Parameters.Add("@p15", SqlDbType.VarChar, 50).Value = "ascii-val";
            ins.Parameters.Add("@p16", SqlDbType.NVarChar, 100).Value = "蝜?銝剜?皜祈岫";
            ins.Parameters.Add("@p17", SqlDbType.NVarChar, -1).Value = DBNull.Value;
            ins.Parameters.Add("@p18", SqlDbType.VarBinary, -1).Value = binData;
            object? idObj = await ins.ExecuteScalarAsync().ConfigureAwait(false);
            Require(Convert.ToInt32(idObj) == 1, "Scenario 5: expected inserted Id=1");
        }

        await using (var prep = new SqlCommand("SELECT @a + 1, LEN(@b)", conn))
        {
            prep.Parameters.Add("@a", SqlDbType.Int).Value = 41;
            prep.Parameters.Add("@b", SqlDbType.NVarChar, 50).Value = "prepared";
            await prep.PrepareAsync().ConfigureAwait(false);
            await using SqlDataReader pr = await prep.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await pr.ReadAsync().ConfigureAwait(false) && pr.GetInt32(0) == 42 && pr.GetInt32(1) == 8, "Scenario 5: prepared query mismatch");
        }

        await using (var sel = new SqlCommand("SELECT CBit,CTiny,CSmall,CInt,CBig,CReal,CFloat,CDec,CMoney,CGuid,CDate,CTime,CDt2,CDto,CVar,CNVar,CMax,CBin FROM dbo.ScalarTest", conn))
        await using (SqlDataReader r = await sel.ExecuteReaderAsync().ConfigureAwait(false))
        {
            Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 5: expected scalar row");
            Require(r.GetBoolean(0) && r.GetByte(1) == 200 && r.GetInt16(2) == -1234, "Scenario 5: int types mismatch");
            Require(r.GetInt32(3) == 987654 && r.GetInt64(4) == 9_000_000_000_001L, "Scenario 5: int32/64 mismatch");
            Require(Math.Abs(r.GetFloat(5) - 1.5f) < 0.0001f && Math.Abs(r.GetDouble(6) - 3.14159265) < 1e-8, "Scenario 5: float mismatch");
            Require(r.GetDecimal(7) == 12345.6789m && r.GetDecimal(8) == 99.95m, "Scenario 5: decimal/money mismatch");
            Require(r.GetGuid(9) == guid, "Scenario 5: guid mismatch");
            Require(r.GetFieldValue<DateOnly>(10) == dOnly && r.GetFieldValue<TimeOnly>(11) == tOnly, "Scenario 5: DateOnly/TimeOnly mismatch");
            Require(r.GetDateTime(12) == dt2 && r.GetDateTimeOffset(13) == dto, "Scenario 5: DateTime2/Dto mismatch");
            Require(r.GetString(14) == "ascii-val" && r.GetString(15) == "蝜?銝剜?皜祈岫", "Scenario 5: string mismatch");
            Require(r.IsDBNull(16) && ((byte[])r.GetValue(17)).Length == 5, "Scenario 5: DBNull/varbinary mismatch");
        }

        await using (var proc = new SqlCommand("dbo.EchoAndSum", conn) { CommandType = CommandType.StoredProcedure })
        {
            proc.Parameters.AddWithValue("@A", 6);
            proc.Parameters.AddWithValue("@B", 7);
            var outP = proc.Parameters.Add("@SumOut", SqlDbType.Int); outP.Direction = ParameterDirection.Output;
            var retP = proc.Parameters.Add("@Ret", SqlDbType.Int); retP.Direction = ParameterDirection.ReturnValue;
            await proc.ExecuteNonQueryAsync().ConfigureAwait(false);
            Require((int)outP.Value == 13 && (int)retP.Value == 42, "Scenario 5: stored proc OUTPUT/ReturnValue mismatch");
        }

        Console.WriteLine("[PASS 05] Core ADO.NET CRUD, PrepareAsync, all scalar types, Proc OUTPUT & ReturnValue");
    }

    private static async Task RunScenario6SqlBatchAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var batch = new SqlBatch(conn);
        var c1 = new SqlBatchCommand("SELECT @x + 10");
        c1.Parameters.Add(new SqlParameter("@x", 5));
        var c2 = new SqlBatchCommand("SELECT @y + 20");
        c2.Parameters.Add(new SqlParameter("@y", 30));
        batch.BatchCommands.Add(c1);
        batch.BatchCommands.Add(c2);

        await using SqlDataReader r = await batch.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 15, "Scenario 6: first batch result mismatch");
        Require(await r.NextResultAsync().ConfigureAwait(false) && await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 50, "Scenario 6: second batch result mismatch");
        Console.WriteLine("[PASS 06] SqlBatch & SqlBatchCommand multi-result execution");
    }

    private static async Task RunScenario7LocalTransactionAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using (var ddl = new SqlCommand("CREATE TABLE dbo.TxLog (Val INT NOT NULL);", conn))
            await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

        await using (SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false))
        {
            await using var cmd = new SqlCommand("INSERT INTO dbo.TxLog VALUES (@v)", conn, tx);
            cmd.Parameters.AddWithValue("@v", 100);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            tx.Save("sp1");
            cmd.Parameters["@v"].Value = 200;
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            tx.Rollback("sp1");
            await tx.CommitAsync().ConfigureAwait(false);
        }

        await using (SqlTransaction tx2 = (SqlTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false))
        {
            await using var cmd = new SqlCommand("INSERT INTO dbo.TxLog VALUES (300)", conn, tx2);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            await tx2.RollbackAsync().ConfigureAwait(false);
        }

        await using (var chk = new SqlCommand("SELECT COUNT(*), SUM(Val) FROM dbo.TxLog", conn))
        await using (SqlDataReader r = await chk.ExecuteReaderAsync().ConfigureAwait(false))
        {
            Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 1 && r.GetInt32(1) == 100, "Scenario 7: transaction savepoint/rollback mismatch");
        }
        Console.WriteLine("[PASS 07] Local SqlTransaction (CommitAsync, Savepoint, RollbackAsync)");
    }
}
