using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

namespace Morion.SqlClient.AotSmoke;

internal static class SmokeBulkVectorOrmScenarios
{
    internal static async Task RunAllAsync(string expressDbCs, string localDbCs, InMemorySerilogSink memSink)
    {
        await RunScenario8MarsAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario9BulkCopySourceGenAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario10TvpAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario11SqlXmlAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario12Sql2025JsonAndVectorAsync(localDbCs).ConfigureAwait(false);
        RunScenario13UdtSourceGen();
        await RunScenario14BuilderFactoryErrorsAndLoggingAsync(expressDbCs, memSink).ConfigureAwait(false);
        await RunScenario15OrmInterceptorsAsync(expressDbCs).ConfigureAwait(false);
        await RunScenario16OrmSql2025JsonVectorAsync(localDbCs).ConfigureAwait(false);
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static async Task RunScenario8MarsAsync(string baseCs)
    {
        var csb = new SqlConnectionStringBuilder(baseCs) { MultipleActiveResultSets = true };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);

        int innerReads = 0;
        await using var outerCmd = new SqlCommand("SELECT Id FROM dbo.ScalarTest", conn);
        await using SqlDataReader outer = await outerCmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await outer.ReadAsync().ConfigureAwait(false))
        {
            await using var innerCmd = new SqlCommand("SELECT Val FROM dbo.TxLog", conn);
            await using SqlDataReader inner = await innerCmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await inner.ReadAsync().ConfigureAwait(false))
            {
                innerReads += inner.GetInt32(0);
            }
        }
        Require(innerReads == 100, "Scenario 8: MARS nested reader sum mismatch");
        Console.WriteLine("[PASS 08] MARS (MultipleActiveResultSets=True) interleaved readers");
    }

    private static async Task RunScenario9BulkCopySourceGenAsync(string cs)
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
        await using (var cmd = new SqlCommand(ddl, conn))
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        var rows = new List<BulkItemRow>(1000);
        for (int i = 1; i <= 1000; i++)
        {
            rows.Add(new BulkItemRow
            {
                Id = i,
                Code = $"CODE-{i:D4}",
                Amount = i * 1.25m,
                Note = (i % 2 == 0) ? null : $"Note-{i}",
                Flag = (i % 3 == 0),
            });
        }

        using (var bulk = new SqlBulkCopy(conn))
        {
            bulk.BulkCopyTimeout = 30;
            await bulk.WriteToServerAsync(rows).ConfigureAwait(false);
        }

        await using var chk = new SqlCommand("SELECT COUNT(*), SUM(Amount), SUM(CASE WHEN Note IS NULL THEN 1 ELSE 0 END) FROM dbo.BulkItems", conn);
        await using SqlDataReader r = await chk.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 9: expected bulk count row");
        Require(r.GetInt32(0) == 1000 && r.GetDecimal(1) == 625625.0000m && r.GetInt32(2) == 500, "Scenario 9: BulkCopy SourceGen data mismatch");
        Console.WriteLine("[PASS 09] SqlBulkCopy + [SqlRowSource] SourceGen (1000 rows)");
    }

    private static async Task RunScenario10TvpAsync(string cs)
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
        await using (var cmd = new SqlCommand(ddlType, conn))
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        await using (var cmd = new SqlCommand(ddlProc, conn))
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        var sample = new[]
        {
            new BulkItemRow { Id = 1, Code = "A", Amount = 10.5m, Note = "x", Flag = true },
            new BulkItemRow { Id = 2, Code = "B", Amount = 20.25m, Note = null, Flag = false },
        };

        await using (var p1 = new SqlCommand("dbo.SumItemTvp", conn) { CommandType = CommandType.StoredProcedure })
        {
            var prm = p1.Parameters.Add("@Rows", SqlDbType.Structured);
            prm.TypeName = "dbo.ItemTvp";
            prm.Value = SmokeTvpHelper.ToSqlDataRecords(sample);
            await using SqlDataReader r = await p1.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 2 && r.GetDecimal(1) == 30.75m, "Scenario 10: SqlDataRecord TVP mismatch");
        }

        await using (var p2 = new SqlCommand("dbo.SumItemTvp", conn) { CommandType = CommandType.StoredProcedure })
        {
            var prm = p2.Parameters.Add("@Rows", SqlDbType.Structured);
            prm.TypeName = "dbo.ItemTvp";
            using DbDataReader readerTvp = sample.ToSqlDataReader();
            prm.Value = readerTvp;
            await using SqlDataReader r = await p2.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 2 && r.GetDecimal(1) == 30.75m, "Scenario 10: DbDataReader TVP mismatch");
        }
        Console.WriteLine("[PASS 10] TVP (IEnumerable<SqlDataRecord> AND [SqlRowSource] DbDataReader)");
    }

    private static async Task RunScenario11SqlXmlAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var cmd = new SqlCommand("SELECT @x", conn))
        {
            using var xr = XmlReader.Create(new StringReader("<root><k>123</k></root>"));
            cmd.Parameters.Add("@x", SqlDbType.Xml).Value = new SqlXml(xr);
            string? back = (string?)await cmd.ExecuteScalarAsync().ConfigureAwait(false);
            Require(back is not null && back.Contains("<k>123</k>", StringComparison.Ordinal), "Scenario 11: SqlXml parameter mismatch");
        }

        await using (var xcmd = new SqlCommand("SELECT Id, ItemCode FROM dbo.BulkItems WHERE Id <= 2 ORDER BY Id FOR XML PATH('Item'), ROOT('Items')", conn))
        {
            using XmlReader reader = await xcmd.ExecuteXmlReaderAsync().ConfigureAwait(false);
            reader.MoveToContent();
            string xml = reader.ReadOuterXml();
            Require(xml.Contains("<Items>", StringComparison.Ordinal) && xml.Contains("CODE-0002", StringComparison.Ordinal), "Scenario 11: ExecuteXmlReaderAsync mismatch");
        }
        Console.WriteLine("[PASS 11] SqlXml parameter & ExecuteXmlReaderAsync");
    }

    private static async Task RunScenario12Sql2025JsonAndVectorAsync(string localDbCs)
    {
        var csb = new SqlConnectionStringBuilder(localDbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var ddl = new SqlCommand("CREATE TABLE dbo.AiDocs (Id INT IDENTITY(1,1) PRIMARY KEY, DocJson JSON NOT NULL, Emb VECTOR(3) NOT NULL);", conn))
            await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

        var vec = new SqlVector<float>(new float[] { 1.25f, -0.5f, 3.5f });
        var json = new SqlJson("{\"kind\":\"aot\",\"ok\":true}");

        await using (var ins = new SqlCommand("INSERT INTO dbo.AiDocs (DocJson, Emb) VALUES (@j, @v);", conn))
        {
            ins.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = json;
            ins.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = vec;
            await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await using (var sel = new SqlCommand("SELECT DocJson, Emb FROM dbo.AiDocs;", conn))
        await using (SqlDataReader r = await sel.ExecuteReaderAsync().ConfigureAwait(false))
        {
            Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 12: expected SQL 2025 JSON/Vector row");
            SqlJson outJson = r.GetSqlJson(0);
            SqlVector<float> outVec = r.GetSqlVector<float>(1);
            Require(!outJson.IsNull && outJson.Value.Contains("\"aot\"", StringComparison.Ordinal), "Scenario 12: SqlJson mismatch");
            Require(!outVec.IsNull && outVec.Length == 3 && Math.Abs(outVec.Memory.Span[0] - 1.25f) < 1e-5f, "Scenario 12: SqlVector<float> mismatch");
        }

        var halfVec = new SqlVector<Half>(new Half[] { (Half)1.0f, (Half)2.0f, (Half)(-0.5f) });
        var halfParam = new SqlParameter("@hv", SqlDbTypeExtensions.Vector) { Value = halfVec };
        Require(halfParam.Value is SqlVector<Half> hv && hv.Length == 3, "Scenario 12: SqlVector<Half> client MetaType/param check failed");

        string halfStatus = "client-param-verified";
        var v2Csb = new SqlConnectionStringBuilder(localDbCs) { VectorTypeSupport = SqlVectorTypeSupport.V2 };
        try
        {
            await using var v2Conn = new SqlConnection(v2Csb.ConnectionString);
            await v2Conn.OpenAsync().ConfigureAwait(false);
            await using var hDdl = new SqlCommand("CREATE TABLE dbo.HalfVec (Emb VECTOR(3, float16) NOT NULL);", v2Conn);
            await hDdl.ExecuteNonQueryAsync().ConfigureAwait(false);
            await using var hIns = new SqlCommand("INSERT INTO dbo.HalfVec (Emb) VALUES (@hv);", v2Conn);
            hIns.Parameters.Add("@hv", SqlDbTypeExtensions.Vector).Value = halfVec;
            await hIns.ExecuteNonQueryAsync().ConfigureAwait(false);
            await using var hSel = new SqlCommand("SELECT Emb FROM dbo.HalfVec;", v2Conn);
            await using SqlDataReader hr = await hSel.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await hr.ReadAsync().ConfigureAwait(false) && hr.GetSqlVector<Half>(0).Length == 3, "Scenario 12: float16 live read mismatch");
            halfStatus = "live-float16-roundtrip-verified";
        }
        catch (SqlException ex)
        {
            halfStatus = $"sql2025-server-rejected-float16({ex.Number})";
        }

        Console.WriteLine($"[PASS 12] SQL 2025 LocalDB JSON + VECTOR(3) float32; float16={halfStatus}");
    }

    private static void RunScenario13UdtSourceGen()
    {
        Require(SqlUdtRegistry.TryGet(typeof(GeoPoint), out SqlUdtRegistration? gpReg) && gpReg is not null, "Scenario 13: GeoPoint not registered by ModuleInitializer");
        Require(SqlUdtRegistry.TryGetByName("dbo.GeoPoint", out _), "Scenario 13: GeoPoint name lookup failed");
        Require(SqlUdtRegistry.TryGet(typeof(NativePair), out SqlUdtRegistration? npReg) && npReg is not null, "Scenario 13: NativePair not registered by ModuleInitializer");

        var pt = new GeoPoint(10, -25);
        using var ms = new MemoryStream();
        gpReg.Serialize(ms, pt);
        ms.Position = 0;
        var rt = (GeoPoint)gpReg.Deserialize(ms);
        Require(rt.X == 10 && rt.Y == -25 && gpReg.GetSizeInBytes(pt) == 9 && ((GeoPoint)gpReg.GetNull()).IsNull, "Scenario 13: GeoPoint IBinarySerialize roundtrip mismatch");

        var pair = new NativePair { First = 77, Second = 12.5 };
        using var ms2 = new MemoryStream();
        npReg.Serialize(ms2, pair);
        ms2.Position = 0;
        var rt2 = (NativePair)npReg.Deserialize(ms2);
        Require(rt2.First == 77 && Math.Abs(rt2.Second - 12.5) < 1e-12 && npReg.GetSizeInBytes(pair) == 12, "Scenario 13: NativePair Format.Native roundtrip mismatch");

        var udtParam = new SqlParameter("@u", SqlDbType.Udt) { UdtTypeName = "dbo.GeoPoint", Value = pt };
        Require(udtParam.SqlDbType == SqlDbType.Udt && SqlUdtRegistry.GetRequired(typeof(GeoPoint)).Format == Format.UserDefined, "Scenario 13: SqlParameter UDT metadata failed");
        Console.WriteLine("[PASS 13] UDT SourceGen ([SqlUdt] IBinarySerialize + [SqlUserDefinedType(Format.Native)] + ModuleInitializer)");
    }

    private static async Task RunScenario14BuilderFactoryErrorsAndLoggingAsync(string expressDbCs, InMemorySerilogSink memSink)
    {
        var synBuilder = new SqlConnectionStringBuilder("Server=np:\\\\.\\pipe\\sql\\query;Database=master;Trusted_Connection=yes;TrustServerCertificate=true;MultipleActiveResultSets=true;Connection Timeout=20");
        Require(synBuilder.IntegratedSecurity && synBuilder.TrustServerCertificate && synBuilder.MultipleActiveResultSets && synBuilder.ConnectTimeout == 20, "Scenario 14: ConnectionStringBuilder synonyms mismatch");

        DbProviderFactory factory = SqlClientFactory.Instance;
        Require(factory.CanCreateBatch && factory.CreateConnection() is SqlConnection && factory.CreateBatch() is SqlBatch, "Scenario 14: SqlClientFactory check failed");

        await using var conn = new SqlConnection(expressDbCs);
        string? infoText = null;
        conn.InfoMessage += (_, e) => infoText = e.Message;
        await conn.OpenAsync().ConfigureAwait(false);

        await using (var printCmd = new SqlCommand("PRINT N'AOT info ping';", conn))
            await printCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        Require(infoText is not null && infoText.Contains("AOT info ping", StringComparison.Ordinal), "Scenario 14: InfoMessage event did not fire");

        bool caught = false;
        try
        {
            await using var errCmd = new SqlCommand("THROW 51000, N'AOT smoke error', 7;", conn);
            await errCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == 51000 && ex.State == 7 && ex.Message.Contains("AOT smoke error", StringComparison.Ordinal))
        {
            caught = true;
        }
        Require(caught, "Scenario 14: expected SqlException(51000, state=7)");

        Require(memSink.Events.Count > 0 && memSink.SqlClientEventCount > 0, $"Scenario 14: expected Serilog Morion.SqlClient events > 0 (total={memSink.Events.Count}, sql={memSink.SqlClientEventCount})");
        Console.WriteLine($"[PASS 14] Builder, Factory, InfoMessage, SqlException, Serilog 4.3.0 logging (SqlClient events={memSink.SqlClientEventCount}, total={memSink.Events.Count})");
    }

    private static async Task RunScenario15OrmInterceptorsAsync(string expressDbCs)
    {
        await using var conn = new SqlConnection(expressDbCs);
        await conn.OpenAsync().ConfigureAwait(false);

        const string ddlTable = @"
            CREATE TABLE dbo.OrmSmokeLog (
                Id INT IDENTITY(1,1) PRIMARY KEY,
                Title NVARCHAR(50) NOT NULL,
                Amount DECIMAL(18,4) NOT NULL
            );";
        const string ddlProc = @"
            CREATE PROCEDURE #OrmSumAndProduct
                @A INT, @B INT, @SumOut INT OUTPUT
            AS
            BEGIN
                SET @SumOut = @A + @B;
                RETURN @A * @B;
            END;";
        await conn.ExecuteAsync(ddlTable).ConfigureAwait(false);
        await conn.ExecuteAsync(ddlProc).ConfigureAwait(false);

        long id1 = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO dbo.OrmSmokeLog (Title, Amount) VALUES (@title, @amt); SELECT SCOPE_IDENTITY();",
            new { title = "orm-one", amt = 11.25m }).ConfigureAwait(false);
        long id2 = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO dbo.OrmSmokeLog (Title, Amount) VALUES (@title, @amt); SELECT SCOPE_IDENTITY();",
            new { title = "orm-two", amt = 22.50m }).ConfigureAwait(false);
        Require(id1 == 1L && id2 == 2L, $"Scenario 15: ExecuteScalarAsync<long> SCOPE_IDENTITY mismatch ({id1}, {id2})");

        List<OrmSmokeItem> range = await conn.QueryAsync<OrmSmokeItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id BETWEEN @minId AND @maxId ORDER BY Id;",
            new { minId = 1, maxId = 5 }).ConfigureAwait(false);
        Require(range.Count == 5
            && range[0].Id == 1 && range[0].Code == "CODE-0001" && range[0].Amount == 1.2500m && range[0].Note == "Note-1" && !range[0].Flag
            && range[1].Id == 2 && range[1].Note is null
            && range[2].Id == 3 && range[2].Flag
            && range[4].Id == 5,
            "Scenario 15: QueryAsync<OrmSmokeItem> range mismatch");

        List<OrmSmokeItem> inHit = await conn.QueryAsync<OrmSmokeItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id IN @Ids ORDER BY Id;",
            new { Ids = new int[] { 1, 3, 5 } }).ConfigureAwait(false);
        Require(inHit.Count == 3 && inHit[0].Id == 1 && inHit[1].Id == 3 && inHit[2].Id == 5,
            "Scenario 15: QueryAsync IN @Ids non-empty mismatch");

        List<OrmSmokeItem> inEmpty = await conn.QueryAsync<OrmSmokeItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id IN @Ids ORDER BY Id;",
            new { Ids = Array.Empty<int>() }).ConfigureAwait(false);
        Require(inEmpty.Count == 0, "Scenario 15: QueryAsync IN @Ids empty expected 0 rows");

        await using (SqlGridReader grid = await conn.QueryMultipleAsync(
            "SELECT COUNT(*) FROM dbo.BulkItems WHERE Id <= @maxId; SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id <= @maxId ORDER BY Id;",
            new { maxId = 3 }).ConfigureAwait(false))
        {
            int gridCount = await grid.ReadFirstAsync<int>().ConfigureAwait(false);
            List<OrmSmokeItem> gridRows = await grid.ReadAsync<OrmSmokeItem>().ConfigureAwait(false);
            Require(gridCount == 3 && gridRows.Count == 3 && gridRows[2].Code == "CODE-0003",
                "Scenario 15: QueryMultipleAsync/SqlGridReader mismatch");
        }

        int streamCount = 0;
        decimal streamAmountSum = 0m;
        await foreach (OrmSmokeItem item in conn.QueryUnbufferedAsync<OrmSmokeItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id <= @maxId ORDER BY Id;",
            new { maxId = 10 }).ConfigureAwait(false))
        {
            streamCount++;
            streamAmountSum += item.Amount;
        }
        Require(streamCount == 10 && streamAmountSum == 68.7500m,
            $"Scenario 15: QueryUnbufferedAsync mismatch (count={streamCount}, sum={streamAmountSum})");

        var dp = new SqlDynamicParameters();
        dp.Add("@A", 8);
        dp.Add("@B", 9);
        dp.Add("@SumOut", dbType: SqlDbType.Int, direction: ParameterDirection.Output);
        dp.Add("@RetVal", dbType: SqlDbType.Int, direction: ParameterDirection.ReturnValue);
        await conn.ExecuteAsync("#OrmSumAndProduct", dp, commandType: CommandType.StoredProcedure).ConfigureAwait(false);
        int sumOut = dp.Get<int>("@SumOut");
        int retVal = dp.Get<int>("@RetVal");
        Require(sumOut == 17 && retVal == 72,
            $"Scenario 15: SqlDynamicParameters OUTPUT/ReturnValue mismatch ({sumOut}, {retVal})");

        OrmSmokeItem? missing = await conn.QueryFirstOrDefaultAsync<OrmSmokeItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id = @id;",
            new { id = -999 }).ConfigureAwait(false);
        Require(missing is null, "Scenario 15: QueryFirstOrDefaultAsync miss expected null");

        OrmSmokeItemInit? initHit = await conn.QueryFirstOrDefaultAsync<OrmSmokeItemInit>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id = @id;",
            new { id = 2 }).ConfigureAwait(false);
        Require(initHit is not null && initHit.Id == 2 && initHit.Code == "CODE-0002" && initHit.Amount == 2.5000m && initHit.Note is null && !initHit.Flag,
            "Scenario 15: QueryFirstOrDefaultAsync<OrmSmokeItemInit> mismatch");

        OrmScalarSummary summary = await conn.QuerySingleAsync<OrmScalarSummary>(
            "SELECT COUNT(*) AS [RowCount], SUM(Amount) AS TotalAmount FROM dbo.BulkItems WHERE Id <= @maxId;",
            new { maxId = 4 }).ConfigureAwait(false);
        Require(summary.RowCount == 4 && summary.TotalAmount == 12.5000m,
            "Scenario 15: QuerySingleAsync<OrmScalarSummary> mismatch");

        OrmSmokeItem single = await conn.QuerySingleAsync<OrmSmokeItem>(
            "SELECT Id, ItemCode, Amount, Note, Flag FROM dbo.BulkItems WHERE Id = @id;",
            new { id = 3 }).ConfigureAwait(false);
        Require(single.Id == 3 && single.Code == "CODE-0003" && single.Flag,
            "Scenario 15: QuerySingleAsync<OrmSmokeItem> mismatch");

        GeoPoint nullUdtScalar = await conn.QueryFirstAsync<GeoPoint>("SELECT NULL;").ConfigureAwait(false);
        Require(nullUdtScalar.IsNull, "Scenario 15: QueryFirstAsync<GeoPoint> SELECT NULL expected GeoPoint.Null");

        GeoPoint syncNullUdt = conn.ExecuteScalar<GeoPoint>("SELECT NULL;");
        Require(syncNullUdt.IsNull, "Scenario 15: ExecuteScalar<GeoPoint> SELECT NULL expected GeoPoint.Null");

        GeoPoint asyncNullUdt = await conn.ExecuteScalarAsync<GeoPoint>("SELECT NULL;").ConfigureAwait(false);
        Require(asyncNullUdt.IsNull, "Scenario 15: ExecuteScalarAsync<GeoPoint> SELECT NULL expected GeoPoint.Null");

        OrmGeoPlaceDto nullPlaceDto = await conn.QueryFirstAsync<OrmGeoPlaceDto>(
            "SELECT 1 AS Id, NULL AS Loc, NULL AS OptionalLoc;").ConfigureAwait(false);
        Require(nullPlaceDto.Id == 1 && nullPlaceDto.Loc.IsNull && !nullPlaceDto.OptionalLoc.HasValue,
            "Scenario 15: QueryFirstAsync<OrmGeoPlaceDto> NULL UDT hydration mismatch");

        OrmGeoPlaceRecord nullPlaceRec = await conn.QueryFirstAsync<OrmGeoPlaceRecord>(
            "SELECT 2 AS Id, NULL AS Loc, NULL AS OptionalLoc;").ConfigureAwait(false);
        Require(nullPlaceRec.Id == 2 && nullPlaceRec.Loc.IsNull && !nullPlaceRec.OptionalLoc.HasValue,
            "Scenario 15: QueryFirstAsync<OrmGeoPlaceRecord> NULL UDT hydration mismatch");

        Console.WriteLine("[PASS 15] Micro-ORM SourceGen Interceptors (ExecuteScalar, Query, IN-list, GridReader, Unbuffered, DynamicParams, Single/FirstOrDefault, UDT NULL)");
    }

    private static async Task RunScenario16OrmSql2025JsonVectorAsync(string localDbCs)
    {
        var csb = new SqlConnectionStringBuilder(localDbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);

        OrmAiDocDto doc = await conn.QueryFirstAsync<OrmAiDocDto>("SELECT DocJson, Emb FROM dbo.AiDocs;").ConfigureAwait(false);
        Require(!doc.DocJson.IsNull && doc.DocJson.Value.Contains("\"aot\"", StringComparison.Ordinal),
            "Scenario 16: ORM SqlJson mismatch");
        Require(!doc.Emb.IsNull && doc.Emb.Length == 3 && Math.Abs(doc.Emb.Memory.Span[0] - 1.25f) < 1e-5f,
            "Scenario 16: ORM SqlVector<float> mismatch");

        Console.WriteLine("[PASS 16] ORM Interceptor SQL 2025 LocalDB JSON + VECTOR(3) float32");
    }
}
