using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

namespace Morion.SqlClient.AndroidSmoke;

internal static class AndroidSmokeBulkVectorOrmScenarios
{
    internal static async Task RunLiveBulkVectorOrmAsync(string expressDbCs, string localDbCs, AndroidInMemorySerilogSink memSink, Action<string, bool> log)
    {
        await RunScenario10MarsAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario11BulkCopySourceGenAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario12TvpAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario13SqlXmlAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario14Sql2025JsonAndVectorAsync(localDbCs, log).ConfigureAwait(false);
        RunScenario15UdtSourceGen(log);
        await RunScenario16BuilderFactoryErrorsAndLoggingAsync(expressDbCs, memSink, log).ConfigureAwait(false);
        await RunScenario17OrmInterceptorsAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario18OrmSql2025JsonVectorAsync(localDbCs, log).ConfigureAwait(false);
    }

    private static void Require(bool condition, string message) => AndroidSmokeCoreTransportScenarios.Require(condition, message);

    private static async Task RunScenario10MarsAsync(string baseCs, Action<string, bool> log)
    {
        string cs = new SqlConnectionStringBuilder(baseCs) { MultipleActiveResultSets = true }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        int innerSum = 0;
        await using var outerCmd = new SqlCommand("SELECT Id FROM dbo.ScalarTest", conn);
        await using SqlDataReader outer = await outerCmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await outer.ReadAsync().ConfigureAwait(false))
        {
            await using var innerCmd = new SqlCommand("SELECT Val FROM dbo.TxLog", conn);
            await using SqlDataReader inner = await innerCmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await inner.ReadAsync().ConfigureAwait(false))
            {
                innerSum += inner.GetInt32(0);
            }
        }

        Require(innerSum == 100, "Scenario 10: MARS sum mismatch");
        log("[PASS 10] MARS (MultipleActiveResultSets=True) interleaved readers", false);
    }

    private static async Task RunScenario11BulkCopySourceGenAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        const string ddl = @"
            CREATE TABLE dbo.BulkItems (
                Id INT NOT NULL,
                ItemCode NVARCHAR(50) NOT NULL,
                Amount DECIMAL(18,4) NOT NULL,
                Note NVARCHAR(200) NULL,
                Flag BIT NOT NULL
            );";
        await using (var cmd = new SqlCommand(ddl, conn)) await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        var rows = new List<AndroidBulkItemRow>(1000);
        for (int i = 1; i <= 1000; i++)
        {
            rows.Add(new AndroidBulkItemRow
            {
                Id = i,
                Code = $"CODE-{i:D4}",
                Amount = i * 1.25m,
                Note = (i % 2 == 0) ? null : $"Note-{i}",
                Flag = (i % 3 == 0),
            });
        }

        using (var bulk = new SqlBulkCopy(conn) { BulkCopyTimeout = 30 })
        {
            await bulk.WriteToServerAsync(rows).ConfigureAwait(false);
        }

        await using var chk = new SqlCommand("SELECT COUNT(*), SUM(Amount), SUM(CASE WHEN Note IS NULL THEN 1 ELSE 0 END) FROM dbo.BulkItems", conn);
        await using SqlDataReader r = await chk.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 1000 && r.GetDecimal(1) == 625625.0000m && r.GetInt32(2) == 500, "Scenario 11: BulkCopy mismatch");
        log("[PASS 11] SqlBulkCopy + [SqlRowSource] SourceGen (1,000 rows)", false);
    }

    private static async Task RunScenario12TvpAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        const string ddlType = @"
            CREATE TYPE dbo.ItemTvp AS TABLE (
                Id INT NOT NULL,
                ItemCode NVARCHAR(50) NOT NULL,
                Amount DECIMAL(18,4) NOT NULL,
                Note NVARCHAR(200) NULL,
                Flag BIT NOT NULL
            );";
        const string ddlProc = @"
            CREATE PROCEDURE dbo.SumItemTvp @Rows dbo.ItemTvp READONLY AS
            SELECT COUNT(*), ISNULL(SUM(Amount), 0) FROM @Rows;";
        await using (var cmd = new SqlCommand(ddlType, conn)) await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        await using (var cmd = new SqlCommand(ddlProc, conn)) await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        var sample = new[]
        {
            new AndroidBulkItemRow { Id = 1, Code = "A", Amount = 10.5m, Note = "x", Flag = true },
            new AndroidBulkItemRow { Id = 2, Code = "B", Amount = 20.25m, Note = null, Flag = false },
        };

        await using (var p1 = new SqlCommand("dbo.SumItemTvp", conn) { CommandType = CommandType.StoredProcedure })
        {
            SqlParameter prm = p1.Parameters.Add("@Rows", SqlDbType.Structured);
            prm.TypeName = "dbo.ItemTvp";
            prm.Value = AndroidTvpHelper.ToSqlDataRecords(sample);
            await using SqlDataReader r = await p1.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 2 && r.GetDecimal(1) == 30.75m, "Scenario 12: SqlDataRecord TVP mismatch");
        }

        await using (var p2 = new SqlCommand("dbo.SumItemTvp", conn) { CommandType = CommandType.StoredProcedure })
        {
            SqlParameter prm = p2.Parameters.Add("@Rows", SqlDbType.Structured);
            prm.TypeName = "dbo.ItemTvp";
            using DbDataReader readerTvp = sample.ToSqlDataReader();
            prm.Value = readerTvp;
            await using SqlDataReader r = await p2.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 2 && r.GetDecimal(1) == 30.75m, "Scenario 12: DbDataReader TVP mismatch");
        }

        log("[PASS 12] TVP (IEnumerable<SqlDataRecord> AND [SqlRowSource] DbDataReader)", false);
    }

    private static async Task RunScenario13SqlXmlAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var cmd = new SqlCommand("SELECT @x", conn))
        {
            using var xr = XmlReader.Create(new StringReader("<root><k>123</k></root>"));
            cmd.Parameters.Add("@x", SqlDbType.Xml).Value = new SqlXml(xr);
            string? back = (string?)await cmd.ExecuteScalarAsync().ConfigureAwait(false);
            Require(back is not null && back.Contains("<k>123</k>", StringComparison.Ordinal), "Scenario 13: SqlXml param mismatch");
        }

        await using (var xcmd = new SqlCommand("SELECT Id, ItemCode FROM dbo.BulkItems WHERE Id <= 2 ORDER BY Id FOR XML PATH('Item'), ROOT('Items')", conn))
        {
            using XmlReader reader = await xcmd.ExecuteXmlReaderAsync().ConfigureAwait(false);
            reader.MoveToContent();
            string xml = reader.ReadOuterXml();
            Require(xml.Contains("<Items>", StringComparison.Ordinal) && xml.Contains("CODE-0002", StringComparison.Ordinal), "Scenario 13: ExecuteXmlReaderAsync mismatch");
        }

        log("[PASS 13] SqlXml parameter & ExecuteXmlReaderAsync", false);
    }

    private static async Task RunScenario14Sql2025JsonAndVectorAsync(string localDbCs, Action<string, bool> log)
    {
        string cs = new SqlConnectionStringBuilder(localDbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var ddl = new SqlCommand("CREATE TABLE dbo.AiDocs (Id INT IDENTITY(1,1) PRIMARY KEY, DocJson JSON NOT NULL, Emb VECTOR(3) NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await using (var ins = new SqlCommand("INSERT INTO dbo.AiDocs (DocJson, Emb) VALUES (@j, @v);", conn))
        {
            ins.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson("{\"kind\":\"android\",\"ok\":true}");
            ins.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(new float[] { 1.25f, -0.5f, 3.5f });
            await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await using (var sel = new SqlCommand("SELECT DocJson, Emb FROM dbo.AiDocs;", conn))
        await using (SqlDataReader r = await sel.ExecuteReaderAsync().ConfigureAwait(false))
        {
            Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 14: expected row");
            VerifyJsonAndVectorRow(r);
        }

        var halfVec = new SqlVector<Half>(new[] { (Half)1.0f, (Half)2.0f, (Half)(-0.5f) });
        var halfParam = new SqlParameter("@hv", SqlDbTypeExtensions.Vector) { Value = halfVec };
        Require(halfParam.Value is SqlVector<Half> hv && hv.Length == 3, "Scenario 14: SqlVector<Half> param mismatch");
        log("[PASS 14] SQL 2025 JSON + VECTOR(3) (SqlJson, TryGetJsonUtf8Span, TryCopyVector, SqlVector<Half> param)", false);
    }

    private static void VerifyJsonAndVectorRow(SqlDataReader r)
    {
        Span<float> vecBuf = stackalloc float[3];
        SqlJson outJson = r.GetSqlJson(0);
        SqlVector<float> outVec = r.GetSqlVector<float>(1);
        bool hasJson = r.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8);
        bool hasVec = r.TryCopyVector(1, vecBuf, out int dims);
        Require(!outJson.IsNull && outJson.Value.Contains("\"android\"", StringComparison.Ordinal), "Scenario 14: SqlJson mismatch");
        Require(hasJson && Encoding.UTF8.GetString(utf8).Contains("\"android\"", StringComparison.Ordinal), "Scenario 14: TryGetJsonUtf8Span mismatch");
        Require(!outVec.IsNull && outVec.Length == 3 && Math.Abs(outVec.Memory.Span[0] - 1.25f) < 1e-5f, "Scenario 14: SqlVector<float> mismatch");
        Require(hasVec && dims == 3 && Math.Abs(vecBuf[2] - 3.5f) < 1e-5f, "Scenario 14: TryCopyVector mismatch");
    }

    private static void RunScenario15UdtSourceGen(Action<string, bool> log)
    {
        Require(SqlUdtRegistry.TryGet(typeof(AndroidGeoPoint), out SqlUdtRegistration? gpReg) && gpReg is not null, "Scenario 15: GeoPoint not registered");
        Require(SqlUdtRegistry.TryGetByName("dbo.GeoPoint", out _), "Scenario 15: GeoPoint name lookup failed");
        Require(SqlUdtRegistry.TryGet(typeof(AndroidNativePair), out SqlUdtRegistration? npReg) && npReg is not null, "Scenario 15: NativePair not registered");

        var pt = new AndroidGeoPoint(10, -25);
        using var ms = new MemoryStream();
        gpReg!.Serialize(ms, pt);
        ms.Position = 0;
        var rt = (AndroidGeoPoint)gpReg.Deserialize(ms);
        Require(rt.X == 10 && rt.Y == -25 && ((AndroidGeoPoint)gpReg.GetNull()).IsNull, "Scenario 15: GeoPoint roundtrip mismatch");

        var pair = new AndroidNativePair { First = 77, Second = 12.5 };
        using var ms2 = new MemoryStream();
        npReg!.Serialize(ms2, pair);
        ms2.Position = 0;
        var rt2 = (AndroidNativePair)npReg.Deserialize(ms2);
        Require(rt2.First == 77 && Math.Abs(rt2.Second - 12.5) < 1e-12, "Scenario 15: NativePair roundtrip mismatch");

        log("[PASS 15] UDT SourceGen ([SqlUdt] IBinarySerialize + Format.Native + ModuleInitializer)", false);
    }

    private static async Task RunScenario16BuilderFactoryErrorsAndLoggingAsync(string cs, AndroidInMemorySerilogSink memSink, Action<string, bool> log)
    {
        var synBuilder = new SqlConnectionStringBuilder("Server=tcp:127.0.0.1,1433;Database=master;TrustServerCertificate=true;MultipleActiveResultSets=true;Connection Timeout=20");
        Require(synBuilder.TrustServerCertificate && synBuilder.MultipleActiveResultSets && synBuilder.ConnectTimeout == 20, "Scenario 16: CSB mismatch");

        DbProviderFactory factory = SqlClientFactory.Instance;
        Require(factory.CanCreateBatch && factory.CreateConnection() is SqlConnection && factory.CreateBatch() is SqlBatch, "Scenario 16: SqlClientFactory mismatch");

        await using var conn = new SqlConnection(cs);
        string? infoText = null;
        conn.InfoMessage += (_, e) => infoText = e.Message;
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var printCmd = new SqlCommand("PRINT N'Android info ping';", conn))
        {
            await printCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        Require(infoText is not null && infoText.Contains("Android info ping", StringComparison.Ordinal), "Scenario 16: InfoMessage did not fire");

        bool caught = false;
        try
        {
            await using var errCmd = new SqlCommand("THROW 51000, N'Android smoke error', 7;", conn);
            await errCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == 51000 && ex.State == 7)
        {
            caught = true;
        }

        Require(caught, "Scenario 16: expected SqlException(51000, state=7)");
        Require(memSink.Events.Count > 0 && memSink.SqlClientEventCount > 0, $"Scenario 16: expected Serilog events (sql={memSink.SqlClientEventCount}, total={memSink.Events.Count})");
        log($"[PASS 16] Builder, Factory, InfoMessage, SqlException, Serilog 4.3.0 (SqlClientEvents={memSink.SqlClientEventCount}, Total={memSink.Events.Count})", false);
    }

    private static async Task RunScenario17OrmInterceptorsAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        await conn.ExecuteAsync("CREATE TABLE dbo.OrmSmokeLog (Id INT IDENTITY(1,1) PRIMARY KEY, Title NVARCHAR(50) NOT NULL, Amount DECIMAL(18,4) NOT NULL);").ConfigureAwait(false);
        await conn.ExecuteAsync("CREATE PROCEDURE #OrmSumAndProduct @A INT, @B INT, @SumOut INT OUTPUT AS BEGIN SET @SumOut = @A + @B; RETURN @A * @B; END;").ConfigureAwait(false);

        long id1 = await conn.ExecuteScalarAsync<long>("INSERT INTO dbo.OrmSmokeLog (Title, Amount) VALUES (@title, @amt); SELECT SCOPE_IDENTITY();", new { title = "and-one", amt = 11.25m }).ConfigureAwait(false);
        Require(id1 == 1L, "Scenario 17: ExecuteScalarAsync mismatch");

        List<AndroidOrmItem> range = await conn.QueryAsync<AndroidOrmItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id BETWEEN @minId AND @maxId ORDER BY Id;",
            new { minId = 1, maxId = 5 }).ConfigureAwait(false);
        Require(range.Count == 5 && range[0].Code == "CODE-0001" && range[1].Note is null && range[2].Flag, "Scenario 17: QueryAsync range mismatch");

        List<AndroidOrmItem> inHit = await conn.QueryAsync<AndroidOrmItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id IN @Ids ORDER BY Id;",
            new { Ids = new[] { 1, 3, 5 } }).ConfigureAwait(false);
        Require(inHit.Count == 3 && inHit[2].Id == 5, "Scenario 17: IN @Ids non-empty mismatch");

        List<AndroidOrmItem> inEmpty = await conn.QueryAsync<AndroidOrmItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id IN @Ids ORDER BY Id;",
            new { Ids = Array.Empty<int>() }).ConfigureAwait(false);
        Require(inEmpty.Count == 0, "Scenario 17: IN @Ids empty mismatch");

        await using (SqlGridReader grid = await conn.QueryMultipleAsync(
            "SELECT COUNT(*) FROM dbo.BulkItems WHERE Id <= @maxId; SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id <= @maxId ORDER BY Id;",
            new { maxId = 3 }).ConfigureAwait(false))
        {
            int gridCount = await grid.ReadFirstAsync<int>().ConfigureAwait(false);
            List<AndroidOrmItem> gridRows = await grid.ReadAsync<AndroidOrmItem>().ConfigureAwait(false);
            Require(gridCount == 3 && gridRows.Count == 3 && gridRows[2].Code == "CODE-0003", "Scenario 17: GridReader mismatch");
        }

        int streamCount = 0;
        decimal streamSum = 0m;
        await foreach (AndroidOrmItem item in conn.QueryUnbufferedAsync<AndroidOrmItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id <= @maxId ORDER BY Id;",
            new { maxId = 10 }).ConfigureAwait(false))
        {
            streamCount++;
            streamSum += item.Amount;
        }

        Require(streamCount == 10 && streamSum == 68.7500m, "Scenario 17: QueryUnbufferedAsync mismatch");

        var dp = new SqlDynamicParameters();
        dp.Add("@A", 8);
        dp.Add("@B", 9);
        dp.Add("@SumOut", dbType: SqlDbType.Int, direction: ParameterDirection.Output);
        dp.Add("@RetVal", dbType: SqlDbType.Int, direction: ParameterDirection.ReturnValue);
        await conn.ExecuteAsync("#OrmSumAndProduct", dp, commandType: CommandType.StoredProcedure).ConfigureAwait(false);
        Require(dp.Get<int>("@SumOut") == 17 && dp.Get<int>("@RetVal") == 72, "Scenario 17: DynamicParams OUTPUT/ReturnValue mismatch");

        AndroidOrmItem? missing = await conn.QueryFirstOrDefaultAsync<AndroidOrmItem>("SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id = @id;", new { id = -999 }).ConfigureAwait(false);
        Require(missing is null, "Scenario 17: miss expected null");

        AndroidOrmInitItem? initHit = await conn.QueryFirstOrDefaultAsync<AndroidOrmInitItem>("SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id = @id;", new { id = 2 }).ConfigureAwait(false);
        Require(initHit is not null && initHit.Code == "CODE-0002" && initHit.Note is null, "Scenario 17: init DTO mismatch");

        AndroidScalarSummary summary = await conn.QuerySingleAsync<AndroidScalarSummary>("SELECT COUNT(*) AS [RowCount], SUM(Amount) AS TotalAmount FROM dbo.BulkItems WHERE Id <= @maxId;", new { maxId = 4 }).ConfigureAwait(false);
        Require(summary.RowCount == 4 && summary.TotalAmount == 12.5000m, "Scenario 17: QuerySingleAsync summary mismatch");

        log("[PASS 17] Micro-ORM SourceGen Interceptors (ExecuteScalar, Query, IN-list, GridReader, Unbuffered, DynamicParams, Single/FirstOrDefault)", false);
    }

    private static async Task RunScenario18OrmSql2025JsonVectorAsync(string localDbCs, Action<string, bool> log)
    {
        string cs = new SqlConnectionStringBuilder(localDbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        AndroidAiDocDto doc = await conn.QueryFirstAsync<AndroidAiDocDto>("SELECT DocJson, Emb FROM dbo.AiDocs;").ConfigureAwait(false);
        Require(!doc.DocJson.IsNull && doc.DocJson.Value.Contains("\"android\"", StringComparison.Ordinal), "Scenario 18: ORM SqlJson mismatch");
        Require(!doc.Emb.IsNull && doc.Emb.Length == 3 && Math.Abs(doc.Emb.Memory.Span[0] - 1.25f) < 1e-5f, "Scenario 18: ORM SqlVector<float> mismatch");
        log("[PASS 18] ORM Interceptor SQL 2025 LocalDB JSON + VECTOR(3) float32", false);
    }
}
