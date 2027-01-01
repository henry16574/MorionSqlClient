extern alias OfficialClient;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;

namespace Morion.SqlClient.FullFeatureDemo;

internal static class SuitesCoreTransportAndTx
{
    internal static async Task RunAsync(ComparisonReport rpt, string expressDbCs, string expressDbName, string localDbCs, bool useTcpBridge = true)
    {
        await RunSuite01TransportAndBuilderAsync(rpt, expressDbCs, expressDbName, localDbCs, useTcpBridge).ConfigureAwait(false);
        await RunSuite02AllScalarTypesAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite03PreparedAndStoredProcAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite04TransactionsAsync(rpt, expressDbCs).ConfigureAwait(false);
    }

    private static async Task RunSuite01TransportAndBuilderAsync(ComparisonReport rpt, string expressDbCs, string expressDbName, string localDbCs, bool useTcpBridge)
    {
        Stopwatch sw = rpt.BeginSuite("01", "Transport (NP / TCP-Bridge / LocalDB 2025), SSPI & Builder Parity");
        bool failed = false;
        try
        {
            await using (var aotConn = new SqlConnection(expressDbCs))
            await using (var offConn = new OfficialSql.SqlConnection(expressDbCs))
            {
                await aotConn.OpenAsync().ConfigureAwait(false);
                await offConn.OpenAsync().ConfigureAwait(false);
                await using var aotCmd = new SqlCommand("SELECT DB_NAME(), SUSER_SNAME(), CONVERT(nvarchar(64), SERVERPROPERTY('Edition'))", aotConn);
                await using var offCmd = new OfficialSql.SqlCommand("SELECT DB_NAME(), SUSER_SNAME(), CONVERT(nvarchar(64), SERVERPROPERTY('Edition'))", offConn);
                await using SqlDataReader ar = await aotCmd.ExecuteReaderAsync().ConfigureAwait(false);
                await using OfficialSql.SqlDataReader or = await offCmd.ExecuteReaderAsync().ConfigureAwait(false);
                if (await ar.ReadAsync().ConfigureAwait(false) && await or.ReadAsync().ConfigureAwait(false))
                {
                    rpt.CompareField("NP.DbName", expressDbName, ar.GetString(0), or.GetString(0));
                    rpt.CompareField("NP.SuserSname", or.GetString(1), ar.GetString(1), or.GetString(1));
                    rpt.CompareField("NP.Edition", or.GetString(2), ar.GetString(2), or.GetString(2));
                }
            }

            if (useTcpBridge)
            {
                await using (var bridge = new DemoTcpPipeBridge(@"sql\query"))
                {
                    string tcpCs = $"Server=tcp:127.0.0.1,{bridge.Port};Initial Catalog={expressDbName};Integrated Security=True;Encrypt=Optional;TrustServerCertificate=True;Pooling=False;";
                    await using var aotTcp = new SqlConnection(tcpCs);
                    await using var offTcp = new OfficialSql.SqlConnection(tcpCs);
                    await aotTcp.OpenAsync().ConfigureAwait(false);
                    await offTcp.OpenAsync().ConfigureAwait(false);
                    await using var aotCmd = new SqlCommand("SELECT 777 AS TcpOk", aotTcp);
                    await using var offCmd = new OfficialSql.SqlCommand("SELECT 777 AS TcpOk", offTcp);
                    string? aVal = Convert.ToString(await aotCmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                    string? oVal = Convert.ToString(await offCmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                    rpt.CompareField("SniTcpHandle.BridgeResult", "777", aVal, oVal);
                }
            }
            else
            {
                await using var aotTcp = new SqlConnection(expressDbCs);
                await using var offTcp = new OfficialSql.SqlConnection(expressDbCs);
                await aotTcp.OpenAsync().ConfigureAwait(false);
                await offTcp.OpenAsync().ConfigureAwait(false);
                await using var aotCmd = new SqlCommand("SELECT 777 AS TcpOk", aotTcp);
                await using var offCmd = new OfficialSql.SqlCommand("SELECT 777 AS TcpOk", offTcp);
                string? aVal = Convert.ToString(await aotCmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                string? oVal = Convert.ToString(await offCmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                rpt.CompareField("SniTcpHandle.DirectTcpResult", "777", aVal, oVal);
            }

            await using (var aotLdb = new SqlConnection(localDbCs))
            await using (var offLdb = new OfficialSql.SqlConnection(localDbCs))
            {
                await aotLdb.OpenAsync().ConfigureAwait(false);
                await offLdb.OpenAsync().ConfigureAwait(false);
                await using var aCmd = new SqlCommand("SELECT LEFT(CONVERT(nvarchar(32), SERVERPROPERTY('ProductVersion')), 4)", aotLdb);
                await using var oCmd = new OfficialSql.SqlCommand("SELECT LEFT(CONVERT(nvarchar(32), SERVERPROPERTY('ProductVersion')), 4)", offLdb);
                string? aVer = Convert.ToString(await aCmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                string? oVer = Convert.ToString(await oCmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
                rpt.CompareField("LocalDB2025.MajorMinor", "17.0", aVer, oVer);
            }

            const string rawCs = "Server=np:\\\\.\\pipe\\sql\\query;Database=SalesDb;Trusted_Connection=yes;TrustServerCertificate=true;MultipleActiveResultSets=true;Connection Timeout=22;Max Pool Size=40;App=RuriDemo";
            var aotCsb = new SqlConnectionStringBuilder(rawCs);
            var offCsb = new OfficialSql.SqlConnectionStringBuilder(rawCs);
            rpt.CompareField("CSB.DataSource", offCsb.DataSource, aotCsb.DataSource, offCsb.DataSource);
            rpt.CompareField("CSB.InitialCatalog", "SalesDb", aotCsb.InitialCatalog, offCsb.InitialCatalog);
            rpt.CompareField("CSB.MARS", "True", aotCsb.MultipleActiveResultSets.ToString(), offCsb.MultipleActiveResultSets.ToString());
            rpt.CompareField("CSB.ConnectTimeout", "22", aotCsb.ConnectTimeout.ToString(CultureInfo.InvariantCulture), offCsb.ConnectTimeout.ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("CSB.ApplicationName", "RuriDemo", aotCsb.ApplicationName, offCsb.ApplicationName);
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 01 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("01", "Transport (NP / TCP-Bridge / LocalDB 2025), SSPI & Builder Parity", sw, failed);
        }
    }

    private static async Task RunSuite02AllScalarTypesAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("02", "All Scalar SQL Types Roundtrip & Column Metadata Comparison");
        bool failed = false;
        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync().ConfigureAwait(false);
            const string ddl = @"
                CREATE TABLE dbo.DemoScalars (
                    Tag NVARCHAR(16) PRIMARY KEY,
                    VBit BIT NOT NULL, VTiny TINYINT NOT NULL, VSmall SMALLINT NOT NULL,
                    VInt INT NOT NULL, VBig BIGINT NOT NULL, VReal REAL NOT NULL,
                    VFloat FLOAT NOT NULL, VDec DECIMAL(18,4) NOT NULL, VMoney MONEY NOT NULL,
                    VGuid UNIQUEIDENTIFIER NOT NULL, VDate DATE NOT NULL, VTime TIME(7) NOT NULL,
                    VDt2 DATETIME2(7) NOT NULL, VDto DATETIMEOFFSET(7) NOT NULL,
                    VVar VARCHAR(40) NOT NULL, VNVar NVARCHAR(80) NOT NULL,
                    VMax NVARCHAR(MAX) NULL, VBin VARBINARY(MAX) NOT NULL
                );";
            await using (var cmd = new SqlCommand(ddl, conn))
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

            var guid = Guid.Parse("11223344-5566-7788-99AA-BBCCDDEEFF00");
            var dOnly = new DateOnly(2026, 11, 20);
            var tOnly = new TimeOnly(12, 34, 56, 789);
            var dt2 = new DateTime(2026, 11, 20, 12, 34, 56, DateTimeKind.Unspecified);
            var dto = new DateTimeOffset(2026, 11, 20, 12, 34, 56, TimeSpan.FromHours(8));
            byte[] bin = { 0xDE, 0xAD, 0xBE, 0xEF };

            static void AddScalarParams(DbParameterCollection ps, bool isAot, string tag, Guid guid, DateOnly dOnly, TimeOnly tOnly, DateTime dt2, DateTimeOffset dto, byte[] bin)
            {
                void Add(string name, SqlDbType dbType, object val, int size = 0, byte prec = 0, byte scale = 0)
                {
                    if (isAot)
                    {
                        var p = new SqlParameter(name, dbType) { Value = val };
                        if (size != 0) p.Size = size;
                        if (prec != 0) p.Precision = prec;
                        if (scale != 0) p.Scale = scale;
                        ps.Add(p);
                    }
                    else
                    {
                        var p = new OfficialSql.SqlParameter(name, dbType) { Value = val };
                        if (size != 0) p.Size = size;
                        if (prec != 0) p.Precision = prec;
                        if (scale != 0) p.Scale = scale;
                        ps.Add(p);
                    }
                }

                Add("@Tag", SqlDbType.NVarChar, tag, 16);
                Add("@Bit", SqlDbType.Bit, true);
                Add("@Tiny", SqlDbType.TinyInt, (byte)251);
                Add("@Small", SqlDbType.SmallInt, (short)-32100);
                Add("@Int", SqlDbType.Int, 20261120);
                Add("@Big", SqlDbType.BigInt, 9_000_123_456_789L);
                Add("@Real", SqlDbType.Real, 12.5f);
                Add("@Float", SqlDbType.Float, 987654.321012);
                Add("@Dec", SqlDbType.Decimal, 123456.7890m, 0, 18, 4);
                Add("@Money", SqlDbType.Money, 888.25m);
                Add("@Guid", SqlDbType.UniqueIdentifier, guid);
                Add("@Date", SqlDbType.Date, dOnly);
                Add("@Time", SqlDbType.Time, tOnly);
                Add("@Dt2", SqlDbType.DateTime2, dt2);
                Add("@Dto", SqlDbType.DateTimeOffset, dto);
                Add("@Var", SqlDbType.VarChar, "ASCII-AOT-TEST", 40);
                Add("@NVar", SqlDbType.NVarChar, "蝜?銝剜?皜祈岫-MorionSqlClient", 80);
                Add("@Max", SqlDbType.NVarChar, DBNull.Value, -1);
                Add("@Bin", SqlDbType.VarBinary, bin, -1);
            }

            const string insSql = @"INSERT INTO dbo.DemoScalars VALUES (@Tag,@Bit,@Tiny,@Small,@Int,@Big,@Real,@Float,@Dec,@Money,@Guid,@Date,@Time,@Dt2,@Dto,@Var,@NVar,@Max,@Bin)";

            await using (var insAot = new SqlCommand(insSql, conn))
            {
                AddScalarParams(insAot.Parameters, true, "AOT", guid, dOnly, tOnly, dt2, dto, bin);
                await insAot.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await using (var offConn = new OfficialSql.SqlConnection(cs))
            {
                await offConn.OpenAsync().ConfigureAwait(false);
                await using var insOff = new OfficialSql.SqlCommand(insSql, offConn);
                AddScalarParams(insOff.Parameters, false, "OFF", guid, dOnly, tOnly, dt2, dto, bin);
                await insOff.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            const string selSql = "SELECT VBit,VTiny,VSmall,VInt,VBig,VReal,VFloat,VDec,VMoney,VGuid,VDate,VTime,VDt2,VDto,VVar,VNVar,VMax,VBin FROM dbo.DemoScalars WHERE Tag=@Tag";
            await using var selAot = new SqlCommand(selSql, conn);
            selAot.Parameters.AddWithValue("@Tag", "AOT");
            await using var offConn2 = new OfficialSql.SqlConnection(cs);
            await offConn2.OpenAsync().ConfigureAwait(false);
            await using var selOff = new OfficialSql.SqlCommand(selSql, offConn2);
            selOff.Parameters.AddWithValue("@Tag", "OFF");

            await using SqlDataReader ar = await selAot.ExecuteReaderAsync().ConfigureAwait(false);
            await using OfficialSql.SqlDataReader or = await selOff.ExecuteReaderAsync().ConfigureAwait(false);
            await ar.ReadAsync().ConfigureAwait(false);
            await or.ReadAsync().ConfigureAwait(false);

            string[] expectedStr =
            {
                "True", "251", "-32100", "20261120", "9000123456789",
                "12.5", "987654.321012", "123456.7890", "888.2500", guid.ToString(),
                "2026-11-20", "12:34:56.7890000", "2026-11-20 12:34:56.000", "2026-11-20T12:34:56+08:00",
                "ASCII-AOT-TEST", "蝜?銝剜?皜祈岫-MorionSqlClient", "<DBNull>", "DEADBEEF"
            };

            static string FormatCol(DbDataReader r, int i)
            {
                if (r.IsDBNull(i)) return "<DBNull>";
                object v = r.GetValue(i);
                return v switch
                {
                    byte[] b => Convert.ToHexString(b),
                    DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    DateTimeOffset d => d.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                    TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
                    IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                    _ => v.ToString() ?? string.Empty,
                };
            }

            for (int i = 0; i < ar.FieldCount; i++)
            {
                string colName = ar.GetName(i);
                string aVal = i == 10 ? ar.GetFieldValue<DateOnly>(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : FormatCol(ar, i);
                string oVal = i == 10 ? or.GetFieldValue<DateOnly>(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : FormatCol(or, i);
                rpt.CompareField($"Val.{colName} ({ar.GetDataTypeName(i)})", expectedStr[i], aVal, oVal);
                rpt.CompareField($"Type.{colName}", or.GetFieldType(i).Name, ar.GetFieldType(i).Name, or.GetFieldType(i).Name);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 02 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("02", "All Scalar SQL Types Roundtrip & Column Metadata Comparison", sw, failed);
        }
    }

    private static async Task RunSuite03PreparedAndStoredProcAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("03", "PrepareAsync & Stored Procedure (OUTPUT + ReturnValue + ResultSet)");
        bool failed = false;
        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync().ConfigureAwait(false);
            const string procSql = @"
                CREATE PROCEDURE dbo.usp_ComputeDiscount
                    @Price DECIMAL(18,2), @Rate INT, @Discounted DECIMAL(18,2) OUTPUT
                AS
                BEGIN
                    SET @Discounted = ROUND(@Price * (100 - @Rate) / 100.0, 2);
                    SELECT @Price AS OrigPrice, @Discounted AS FinalPrice;
                    RETURN @Rate + 1000;
                END;";
            await using (var ddl = new SqlCommand(procSql, conn))
                await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

            await using var prepAot = new SqlCommand("SELECT @a * 10 + LEN(@s)", conn);
            prepAot.Parameters.Add("@a", SqlDbType.Int).Value = 12;
            prepAot.Parameters.Add("@s", SqlDbType.NVarChar, 30).Value = "Morion";
            await prepAot.PrepareAsync().ConfigureAwait(false);
            string? aPrep = Convert.ToString(await prepAot.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);

            await using var offConn = new OfficialSql.SqlConnection(cs);
            await offConn.OpenAsync().ConfigureAwait(false);
            await using var prepOff = new OfficialSql.SqlCommand("SELECT @a * 10 + LEN(@s)", offConn);
            prepOff.Parameters.Add("@a", SqlDbType.Int).Value = 12;
            prepOff.Parameters.Add("@s", SqlDbType.NVarChar, 30).Value = "Morion";
            await prepOff.PrepareAsync().ConfigureAwait(false);
            string? oPrep = Convert.ToString(await prepOff.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
            rpt.CompareField("PrepareAsync.Scalar", "126", aPrep, oPrep);

            await using var spAot = new SqlCommand("dbo.usp_ComputeDiscount", conn) { CommandType = CommandType.StoredProcedure };
            spAot.Parameters.AddWithValue("@Price", 250.00m);
            spAot.Parameters.AddWithValue("@Rate", 20);
            var spAotOut = spAot.Parameters.Add("@Discounted", SqlDbType.Decimal); spAotOut.Precision = 18; spAotOut.Scale = 2; spAotOut.Direction = ParameterDirection.Output;
            var spAotRet = spAot.Parameters.Add("@Ret", SqlDbType.Int); spAotRet.Direction = ParameterDirection.ReturnValue;
            string aRowFinal = "";
            await using (SqlDataReader r = await spAot.ExecuteReaderAsync().ConfigureAwait(false))
            {
                if (await r.ReadAsync().ConfigureAwait(false))
                    aRowFinal = r.GetDecimal(1).ToString(CultureInfo.InvariantCulture);
            }

            await using var spOff = new OfficialSql.SqlCommand("dbo.usp_ComputeDiscount", offConn) { CommandType = CommandType.StoredProcedure };
            spOff.Parameters.AddWithValue("@Price", 250.00m);
            spOff.Parameters.AddWithValue("@Rate", 20);
            var spOffOut = spOff.Parameters.Add("@Discounted", SqlDbType.Decimal); spOffOut.Precision = 18; spOffOut.Scale = 2; spOffOut.Direction = ParameterDirection.Output;
            var spOffRet = spOff.Parameters.Add("@Ret", SqlDbType.Int); spOffRet.Direction = ParameterDirection.ReturnValue;
            string oRowFinal = "";
            await using (OfficialSql.SqlDataReader r = await spOff.ExecuteReaderAsync().ConfigureAwait(false))
            {
                if (await r.ReadAsync().ConfigureAwait(false))
                    oRowFinal = r.GetDecimal(1).ToString(CultureInfo.InvariantCulture);
            }

            rpt.CompareField("Proc.ResultSet.FinalPrice", "200.00", aRowFinal, oRowFinal);
            rpt.CompareField("Proc.Output.Discounted", "200.00", Convert.ToDecimal(spAotOut.Value, CultureInfo.InvariantCulture).ToString("0.00", CultureInfo.InvariantCulture), Convert.ToDecimal(spOffOut.Value, CultureInfo.InvariantCulture).ToString("0.00", CultureInfo.InvariantCulture));
            rpt.CompareField("Proc.ReturnValue", "1020", Convert.ToString(spAotRet.Value, CultureInfo.InvariantCulture), Convert.ToString(spOffRet.Value, CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 03 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("03", "PrepareAsync & Stored Procedure (OUTPUT + ReturnValue + ResultSet)", sw, failed);
        }
    }

    private static async Task RunSuite04TransactionsAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("04", "Local SqlTransaction (CommitAsync / Savepoint / Rollback)");
        bool failed = false;
        try
        {
            await using var aotConn = new SqlConnection(cs);
            await aotConn.OpenAsync().ConfigureAwait(false);
            await using (var ddl = new SqlCommand("CREATE TABLE dbo.TxLedgerAot (Acct NVARCHAR(20) PRIMARY KEY, Bal INT NOT NULL); CREATE TABLE dbo.TxLedgerOff (Acct NVARCHAR(20) PRIMARY KEY, Bal INT NOT NULL);", aotConn))
                await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

            await using (SqlTransaction tx = (SqlTransaction)await aotConn.BeginTransactionAsync().ConfigureAwait(false))
            {
                await using var cmd = new SqlCommand("INSERT INTO dbo.TxLedgerAot VALUES ('A', 1000)", aotConn, tx);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                tx.Save("before_bonus");
                cmd.CommandText = "UPDATE dbo.TxLedgerAot SET Bal = Bal + 500 WHERE Acct = 'A'";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                tx.Rollback("before_bonus");
                cmd.CommandText = "UPDATE dbo.TxLedgerAot SET Bal = Bal + 250 WHERE Acct = 'A'";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                await tx.CommitAsync().ConfigureAwait(false);
            }
            await using (SqlTransaction tx2 = (SqlTransaction)await aotConn.BeginTransactionAsync().ConfigureAwait(false))
            {
                await using var cmd = new SqlCommand("INSERT INTO dbo.TxLedgerAot VALUES ('B', 9999)", aotConn, tx2);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                await tx2.RollbackAsync().ConfigureAwait(false);
            }

            await using var offConn = new OfficialSql.SqlConnection(cs);
            await offConn.OpenAsync().ConfigureAwait(false);
            await using (var tx = (OfficialSql.SqlTransaction)await offConn.BeginTransactionAsync().ConfigureAwait(false))
            {
                await using var cmd = new OfficialSql.SqlCommand("INSERT INTO dbo.TxLedgerOff VALUES ('A', 1000)", offConn, tx);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                tx.Save("before_bonus");
                cmd.CommandText = "UPDATE dbo.TxLedgerOff SET Bal = Bal + 500 WHERE Acct = 'A'";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                tx.Rollback("before_bonus");
                cmd.CommandText = "UPDATE dbo.TxLedgerOff SET Bal = Bal + 250 WHERE Acct = 'A'";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                await tx.CommitAsync().ConfigureAwait(false);
            }
            await using (var tx2 = (OfficialSql.SqlTransaction)await offConn.BeginTransactionAsync().ConfigureAwait(false))
            {
                await using var cmd = new OfficialSql.SqlCommand("INSERT INTO dbo.TxLedgerOff VALUES ('B', 9999)", offConn, tx2);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                await tx2.RollbackAsync().ConfigureAwait(false);
            }

            await using var aChk = new SqlCommand("SELECT COUNT(*), SUM(Bal) FROM dbo.TxLedgerAot", aotConn);
            await using var oChk = new OfficialSql.SqlCommand("SELECT COUNT(*), SUM(Bal) FROM dbo.TxLedgerOff", offConn);
            await using SqlDataReader ar = await aChk.ExecuteReaderAsync().ConfigureAwait(false);
            await using OfficialSql.SqlDataReader or = await oChk.ExecuteReaderAsync().ConfigureAwait(false);
            await ar.ReadAsync().ConfigureAwait(false);
            await or.ReadAsync().ConfigureAwait(false);

            rpt.CompareField("Tx.CommittedRowCount", "1", ar.GetInt32(0).ToString(CultureInfo.InvariantCulture), or.GetInt32(0).ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("Tx.AccountAFinalBalance", "1250", ar.GetInt32(1).ToString(CultureInfo.InvariantCulture), or.GetInt32(1).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 04 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("04", "Local SqlTransaction (CommitAsync / Savepoint / Rollback)", sw, failed);
        }
    }
}
