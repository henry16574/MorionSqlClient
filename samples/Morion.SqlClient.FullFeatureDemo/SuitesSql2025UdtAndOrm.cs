extern alias OfficialClient;

using System;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;
using OfficialExt = OfficialClient::Microsoft.Data;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;
using OfficialTypes = OfficialClient::Microsoft.Data.SqlTypes;

namespace Morion.SqlClient.FullFeatureDemo;

internal static class SuitesSql2025UdtAndOrm
{
    internal static async Task RunAsync(ComparisonReport rpt, string expressDbCs, string localDbCs)
    {
        await RunSuite09TvpAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite10XmlAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite11Sql2025JsonAndVectorAsync(rpt, localDbCs).ConfigureAwait(false);
        await RunSuite12UdtErrorsAndSerilogAsync(rpt, expressDbCs).ConfigureAwait(false);
    }

    private static async Task RunSuite09TvpAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("09", "TVP (SqlDataRecord & [SqlRowSource] DbDataReader) Parity");
        bool failed = false;
        try
        {
            await using var aotConn = new SqlConnection(cs);
            await aotConn.OpenAsync().ConfigureAwait(false);
            await using (var c1 = new SqlCommand("CREATE TYPE dbo.OrderLineTvp AS TABLE (OrderId INT NOT NULL, OrderCode NVARCHAR(40) NOT NULL, TotalAmount DECIMAL(18,2) NOT NULL, Memo NVARCHAR(100) NULL, IsPaid BIT NOT NULL);", aotConn))
                await c1.ExecuteNonQueryAsync().ConfigureAwait(false);
            await using (var c2 = new SqlCommand("CREATE PROCEDURE dbo.usp_AggregateOrderLines @Rows dbo.OrderLineTvp READONLY AS SELECT COUNT(*), SUM(TotalAmount), SUM(CASE WHEN IsPaid = 1 THEN 1 ELSE 0 END) FROM @Rows;", aotConn))
                await c2.ExecuteNonQueryAsync().ConfigureAwait(false);

            var input = new[]
            {
                new DemoOrderRow { OrderId = 10, Code = "T-01", TotalAmount = 100.25m, Memo = "First", IsPaid = true },
                new DemoOrderRow { OrderId = 20, Code = "T-02", TotalAmount = 200.50m, Memo = null, IsPaid = false },
                new DemoOrderRow { OrderId = 30, Code = "T-03", TotalAmount = 49.25m, Memo = "Last", IsPaid = true },
            };

            await using var offConn = new OfficialSql.SqlConnection(cs);
            await offConn.OpenAsync().ConfigureAwait(false);

            static async Task<(int, decimal, int)> ExecTvpAsync(bool useAot, SqlConnection? ac, OfficialSql.SqlConnection? oc, object tvpVal)
            {
                if (useAot)
                {
                    await using var cmd = new SqlCommand("dbo.usp_AggregateOrderLines", ac!) { CommandType = CommandType.StoredProcedure };
                    var p = cmd.Parameters.Add("@Rows", SqlDbType.Structured); p.TypeName = "dbo.OrderLineTvp"; p.Value = tvpVal;
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    await r.ReadAsync().ConfigureAwait(false);
                    return (r.GetInt32(0), r.GetDecimal(1), r.GetInt32(2));
                }
                else
                {
                    await using var cmd = new OfficialSql.SqlCommand("dbo.usp_AggregateOrderLines", oc!) { CommandType = CommandType.StoredProcedure };
                    var p = cmd.Parameters.Add("@Rows", SqlDbType.Structured); p.TypeName = "dbo.OrderLineTvp"; p.Value = tvpVal;
                    await using OfficialSql.SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    await r.ReadAsync().ConfigureAwait(false);
                    return (r.GetInt32(0), r.GetDecimal(1), r.GetInt32(2));
                }
            }

            (int ac1, decimal as1, int ap1) = await ExecTvpAsync(true, aotConn, null, DemoTvpFactory.CreateAotTvpRecords(input)).ConfigureAwait(false);
            (int oc1, decimal os1, int op1) = await ExecTvpAsync(false, null, offConn, DemoTvpFactory.CreateOfficialTvpRecords(input)).ConfigureAwait(false);
            rpt.CompareField("TVP.Record.Count", "3", ac1.ToString(CultureInfo.InvariantCulture), oc1.ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("TVP.Record.Sum", "350.00", as1.ToString("0.00", CultureInfo.InvariantCulture), os1.ToString("0.00", CultureInfo.InvariantCulture));
            rpt.CompareField("TVP.Record.PaidCount", "2", ap1.ToString(CultureInfo.InvariantCulture), op1.ToString(CultureInfo.InvariantCulture));

            using DbDataReader ardr = input.ToSqlDataReader();
            using DbDataReader ordr = input.ToSqlDataReader();
            (int ac2, decimal as2, int ap2) = await ExecTvpAsync(true, aotConn, null, ardr).ConfigureAwait(false);
            (int oc2, decimal os2, int op2) = await ExecTvpAsync(false, null, offConn, ordr).ConfigureAwait(false);
            rpt.CompareField("TVP.DbReader.Count", "3", ac2.ToString(CultureInfo.InvariantCulture), oc2.ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("TVP.DbReader.Sum", "350.00", as2.ToString("0.00", CultureInfo.InvariantCulture), os2.ToString("0.00", CultureInfo.InvariantCulture));
            rpt.CompareField("TVP.DbReader.PaidCount", "2", ap2.ToString(CultureInfo.InvariantCulture), op2.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 09 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("09", "TVP (SqlDataRecord & [SqlRowSource] DbDataReader) Parity", sw, failed);
        }
    }

    private static async Task RunSuite10XmlAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("10", "SqlXml Parameter & ExecuteXmlReaderAsync Parity");
        bool failed = false;
        try
        {
            const string inputXml = "<Order><Id>101</Id><Tag>RuriAOT</Tag></Order>";
            const string forXmlQuery = "SELECT 1 AS Id, N'ItemA' AS Code UNION ALL SELECT 2, N'ItemB' FOR XML PATH('Row'), ROOT('Rows')";

            await using var aotConn = new SqlConnection(cs);
            await aotConn.OpenAsync().ConfigureAwait(false);
            await using var offConn = new OfficialSql.SqlConnection(cs);
            await offConn.OpenAsync().ConfigureAwait(false);

            await using var aCmd = new SqlCommand("SELECT @x", aotConn);
            using var axr = XmlReader.Create(new StringReader(inputXml));
            aCmd.Parameters.Add("@x", SqlDbType.Xml).Value = new SqlXml(axr);
            string? aParamXml = (string?)await aCmd.ExecuteScalarAsync().ConfigureAwait(false);

            await using var oCmd = new OfficialSql.SqlCommand("SELECT @x", offConn);
            using var oxr = XmlReader.Create(new StringReader(inputXml));
            oCmd.Parameters.Add("@x", SqlDbType.Xml).Value = new SqlXml(oxr);
            string? oParamXml = (string?)await oCmd.ExecuteScalarAsync().ConfigureAwait(false);
            rpt.CompareField("Xml.ParamRoundtrip", inputXml, aParamXml, oParamXml);

            await using var aForCmd = new SqlCommand(forXmlQuery, aotConn);
            using XmlReader ar = await aForCmd.ExecuteXmlReaderAsync().ConfigureAwait(false);
            ar.MoveToContent();
            string aOutXml = ar.ReadOuterXml();

            await using var oForCmd = new OfficialSql.SqlCommand(forXmlQuery, offConn);
            using XmlReader or = await oForCmd.ExecuteXmlReaderAsync().ConfigureAwait(false);
            or.MoveToContent();
            string oOutXml = or.ReadOuterXml();
            rpt.CompareField("Xml.ExecuteXmlReader", oOutXml, aOutXml, oOutXml);
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 10 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("10", "SqlXml Parameter & ExecuteXmlReaderAsync Parity", sw, failed);
        }
    }

    private static async Task RunSuite11Sql2025JsonAndVectorAsync(ComparisonReport rpt, string localDbCs)
    {
        Stopwatch sw = rpt.BeginSuite("11", "SQL Server 2025 Native JSON, VECTOR(3) & VECTOR_DISTANCE");
        bool failed = false;
        try
        {
            string aotVecCs = new SqlConnectionStringBuilder(localDbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
            await using var aotConn = new SqlConnection(aotVecCs);
            await aotConn.OpenAsync().ConfigureAwait(false);
            await using (var ddl = new SqlCommand("CREATE TABLE dbo.DemoAi (Id INT PRIMARY KEY, DocJson JSON NOT NULL, Emb VECTOR(3) NOT NULL);", aotConn))
                await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

            float[] v1 = { 1.0f, 0.0f, 0.0f };
            float[] qv = { 0.0f, 1.0f, 0.0f };
            const string jsonDoc = "{\"provider\":\"Morion.SqlClient\",\"ver\":1}";

            await using (var insA = new SqlCommand("INSERT INTO dbo.DemoAi VALUES (1, @j, @v);", aotConn))
            {
                insA.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson(jsonDoc);
                insA.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(v1);
                await insA.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await using var offConn = new OfficialSql.SqlConnection(localDbCs);
            await offConn.OpenAsync().ConfigureAwait(false);
            await using (var insO = new OfficialSql.SqlCommand("INSERT INTO dbo.DemoAi VALUES (2, @j, @v);", offConn))
            {
                insO.Parameters.Add("@j", OfficialExt.SqlDbTypeExtensions.Json).Value = new OfficialTypes.SqlJson(jsonDoc);
                insO.Parameters.Add("@v", OfficialExt.SqlDbTypeExtensions.Vector).Value = new OfficialTypes.SqlVector<float>(v1);
                await insO.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            const string qSql = "SELECT DocJson, Emb, VECTOR_DISTANCE('cosine', Emb, @qv) FROM dbo.DemoAi WHERE Id = @id;";
            await using var selA = new SqlCommand(qSql, aotConn);
            selA.Parameters.AddWithValue("@id", 1);
            selA.Parameters.Add("@qv", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(qv);
            await using var selO = new OfficialSql.SqlCommand(qSql, offConn);
            selO.Parameters.AddWithValue("@id", 2);
            selO.Parameters.Add("@qv", OfficialExt.SqlDbTypeExtensions.Vector).Value = new OfficialTypes.SqlVector<float>(qv);

            await using SqlDataReader ar = await selA.ExecuteReaderAsync().ConfigureAwait(false);
            await using OfficialSql.SqlDataReader or = await selO.ExecuteReaderAsync().ConfigureAwait(false);
            await ar.ReadAsync().ConfigureAwait(false);
            await or.ReadAsync().ConfigureAwait(false);

            string aVecStr = string.Join(",", ar.GetSqlVector<float>(1).Memory.ToArray().Select(f => f.ToString("0.0", CultureInfo.InvariantCulture)));
            string oVecStr = string.Join(",", or.GetSqlVector<float>(1).Memory.ToArray().Select(f => f.ToString("0.0", CultureInfo.InvariantCulture)));
            rpt.CompareField("Sql2025.Json", jsonDoc, ar.GetSqlJson(0).Value, or.GetSqlJson(0).Value);
            rpt.CompareField("Sql2025.Vector3", "1.0,0.0,0.0", aVecStr, oVecStr);
            rpt.CompareField("Sql2025.CosineDistance", "1.0000", ar.GetDouble(2).ToString("0.0000", CultureInfo.InvariantCulture), or.GetDouble(2).ToString("0.0000", CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 11 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("11", "SQL Server 2025 Native JSON, VECTOR(3) & VECTOR_DISTANCE", sw, failed);
        }
    }

    private static async Task RunSuite12UdtErrorsAndSerilogAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("12", "SourceGen UDT, SqlException/InfoMessage & Serilog 4.3.0 Audit");
        bool failed = false;
        try
        {
            bool hasGeo = SqlUdtRegistry.TryGet(typeof(GeoCoordUdt), out SqlUdtRegistration? geoReg);
            bool hasMoney = SqlUdtRegistry.TryGetByName("dbo.MoneyStampNative", out SqlUdtRegistration? moneyReg);
            rpt.CompareAotOnly("UDT.GeoCoord.Registered", "True", hasGeo.ToString());
            rpt.CompareAotOnly("UDT.MoneyNative.Registered", "True", hasMoney.ToString());

            var coord = new GeoCoordUdt(25.0330, 121.5654, 15);
            using (var ms = new MemoryStream())
            {
                geoReg!.Serialize(ms, coord);
                byte[] bytes = ms.ToArray();
                ms.Position = 0;
                var rt = (GeoCoordUdt)geoReg.Deserialize(ms);
                rpt.CompareAotOnly("UDT.GeoCoord.SizeBytes", "21", bytes.Length.ToString(CultureInfo.InvariantCulture));
                rpt.CompareAotOnly("UDT.GeoCoord.LatLonAlt", "25.033,121.5654,15", $"{rt.Latitude.ToString(CultureInfo.InvariantCulture)},{rt.Longitude.ToString(CultureInfo.InvariantCulture)},{rt.Altitude}");
            }

            var stamp = new MoneyStampNative { Sequence = 99, AmountCents = 880050L };
            using (var ms = new MemoryStream())
            {
                moneyReg!.Serialize(ms, stamp);
                ms.Position = 0;
                var rt = (MoneyStampNative)moneyReg.Deserialize(ms);
                rpt.CompareAotOnly("UDT.MoneyNative.Roundtrip", "99:880050", $"{rt.Sequence}:{rt.AmountCents}");
            }

            string aotInfo = "", offInfo = "";
            int aotErr = 0, offErr = 0;
            byte aotState = 0, offState = 0;
            await using (var ac = new SqlConnection(cs))
            {
                ac.InfoMessage += (_, e) => aotInfo = e.Message;
                await ac.OpenAsync().ConfigureAwait(false);
                await using (var p = new SqlCommand("PRINT N'DemoInfoPing';", ac)) await p.ExecuteNonQueryAsync().ConfigureAwait(false);
                try { await using var t = new SqlCommand("THROW 53000, N'DemoSqlErr', 9;", ac); await t.ExecuteNonQueryAsync().ConfigureAwait(false); }
                catch (SqlException ex) { aotErr = ex.Number; aotState = ex.State; }
            }
            await using (var oc = new OfficialSql.SqlConnection(cs))
            {
                oc.InfoMessage += (_, e) => offInfo = e.Message;
                await oc.OpenAsync().ConfigureAwait(false);
                await using (var p = new OfficialSql.SqlCommand("PRINT N'DemoInfoPing';", oc)) await p.ExecuteNonQueryAsync().ConfigureAwait(false);
                try { await using var t = new OfficialSql.SqlCommand("THROW 53000, N'DemoSqlErr', 9;", oc); await t.ExecuteNonQueryAsync().ConfigureAwait(false); }
                catch (OfficialSql.SqlException ex) { offErr = ex.Number; offState = ex.State; }
            }
            rpt.CompareField("Event.InfoMessage", "DemoInfoPing", aotInfo, offInfo);
            rpt.CompareField("SqlException.Number", "53000", aotErr.ToString(CultureInfo.InvariantCulture), offErr.ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("SqlException.State", "9", aotState.ToString(CultureInfo.InvariantCulture), offState.ToString(CultureInfo.InvariantCulture));
            rpt.CompareAotOnly("Serilog.SqlClientEvents>0", "True", (rpt.DriverTrace.SqlClientEventCount > 0).ToString());
            rpt.LogDriverTraceSamples();
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 12 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("12", "SourceGen UDT, SqlException/InfoMessage & Serilog 4.3.0 Audit", sw, failed);
        }
    }
}
