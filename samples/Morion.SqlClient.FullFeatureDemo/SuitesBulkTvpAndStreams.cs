extern alias OfficialClient;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;

namespace Morion.SqlClient.FullFeatureDemo;

internal static class SuitesBulkTvpAndStreams
{
    internal static async Task RunAsync(ComparisonReport rpt, string expressDbCs)
    {
        await RunSuite05SqlBatchAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite06MarsAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite07PoolingConcurrencyAsync(rpt, expressDbCs).ConfigureAwait(false);
        await RunSuite08BulkCopySourceGenAsync(rpt, expressDbCs).ConfigureAwait(false);
    }

    private static async Task RunSuite05SqlBatchAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("05", "SqlBatch & SqlBatchCommand Multi-Result Execution");
        bool failed = false;
        try
        {
            await using var aotConn = new SqlConnection(cs);
            await aotConn.OpenAsync().ConfigureAwait(false);
            await using var aotBatch = new SqlBatch(aotConn);
            var ac1 = new SqlBatchCommand("SELECT @p1 + 10"); ac1.Parameters.Add(new SqlParameter("@p1", 5));
            var ac2 = new SqlBatchCommand("SELECT UPPER(@p2)"); ac2.Parameters.Add(new SqlParameter("@p2", "aot"));
            var ac3 = new SqlBatchCommand("SELECT @p3 * 3"); ac3.Parameters.Add(new SqlParameter("@p3", 14));
            aotBatch.BatchCommands.Add(ac1); aotBatch.BatchCommands.Add(ac2); aotBatch.BatchCommands.Add(ac3);

            string[] aRes = new string[3];
            await using (SqlDataReader r = await aotBatch.ExecuteReaderAsync().ConfigureAwait(false))
            {
                await r.ReadAsync().ConfigureAwait(false); aRes[0] = r.GetInt32(0).ToString(CultureInfo.InvariantCulture);
                await r.NextResultAsync().ConfigureAwait(false); await r.ReadAsync().ConfigureAwait(false); aRes[1] = r.GetString(0);
                await r.NextResultAsync().ConfigureAwait(false); await r.ReadAsync().ConfigureAwait(false); aRes[2] = r.GetInt32(0).ToString(CultureInfo.InvariantCulture);
            }

            await using var offConn = new OfficialSql.SqlConnection(cs);
            await offConn.OpenAsync().ConfigureAwait(false);
            await using var offBatch = new OfficialSql.SqlBatch(offConn);
            var oc1 = new OfficialSql.SqlBatchCommand("SELECT @p1 + 10"); oc1.Parameters.Add(new OfficialSql.SqlParameter("@p1", 5));
            var oc2 = new OfficialSql.SqlBatchCommand("SELECT UPPER(@p2)"); oc2.Parameters.Add(new OfficialSql.SqlParameter("@p2", "aot"));
            var oc3 = new OfficialSql.SqlBatchCommand("SELECT @p3 * 3"); oc3.Parameters.Add(new OfficialSql.SqlParameter("@p3", 14));
            offBatch.BatchCommands.Add(oc1); offBatch.BatchCommands.Add(oc2); offBatch.BatchCommands.Add(oc3);

            string[] oRes = new string[3];
            await using (OfficialSql.SqlDataReader r = await offBatch.ExecuteReaderAsync().ConfigureAwait(false))
            {
                await r.ReadAsync().ConfigureAwait(false); oRes[0] = r.GetInt32(0).ToString(CultureInfo.InvariantCulture);
                await r.NextResultAsync().ConfigureAwait(false); await r.ReadAsync().ConfigureAwait(false); oRes[1] = r.GetString(0);
                await r.NextResultAsync().ConfigureAwait(false); await r.ReadAsync().ConfigureAwait(false); oRes[2] = r.GetInt32(0).ToString(CultureInfo.InvariantCulture);
            }

            rpt.CompareField("Batch.Result1", "15", aRes[0], oRes[0]);
            rpt.CompareField("Batch.Result2", "AOT", aRes[1], oRes[1]);
            rpt.CompareField("Batch.Result3", "42", aRes[2], oRes[2]);
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 05 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("05", "SqlBatch & SqlBatchCommand Multi-Result Execution", sw, failed);
        }
    }

    private static async Task RunSuite06MarsAsync(ComparisonReport rpt, string baseCs)
    {
        Stopwatch sw = rpt.BeginSuite("06", "MARS Interleaved Dual Readers on Single Connection");
        bool failed = false;
        try
        {
            string marsCs = new SqlConnectionStringBuilder(baseCs) { MultipleActiveResultSets = true }.ConnectionString;
            await using (var setup = new SqlConnection(baseCs))
            {
                await setup.OpenAsync().ConfigureAwait(false);
                const string ddl = @"
                    CREATE TABLE dbo.MarsHead (Id INT PRIMARY KEY);
                    CREATE TABLE dbo.MarsLine (HeadId INT NOT NULL, Amt INT NOT NULL);
                    INSERT INTO dbo.MarsHead VALUES (1),(2),(3);
                    INSERT INTO dbo.MarsLine VALUES (1,10),(1,20),(2,30),(3,40),(3,50);";
                await using var cmd = new SqlCommand(ddl, setup);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            int aotTotal = 0;
            await using (var aConn = new SqlConnection(marsCs))
            {
                await aConn.OpenAsync().ConfigureAwait(false);
                await using var hCmd = new SqlCommand("SELECT Id FROM dbo.MarsHead ORDER BY Id", aConn);
                await using SqlDataReader hr = await hCmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await hr.ReadAsync().ConfigureAwait(false))
                {
                    await using var lCmd = new SqlCommand("SELECT Amt FROM dbo.MarsLine WHERE HeadId=@h", aConn);
                    lCmd.Parameters.AddWithValue("@h", hr.GetInt32(0));
                    await using SqlDataReader lr = await lCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await lr.ReadAsync().ConfigureAwait(false)) aotTotal += lr.GetInt32(0);
                }
            }

            int offTotal = 0;
            await using (var oConn = new OfficialSql.SqlConnection(marsCs))
            {
                await oConn.OpenAsync().ConfigureAwait(false);
                await using var hCmd = new OfficialSql.SqlCommand("SELECT Id FROM dbo.MarsHead ORDER BY Id", oConn);
                await using OfficialSql.SqlDataReader hr = await hCmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await hr.ReadAsync().ConfigureAwait(false))
                {
                    await using var lCmd = new OfficialSql.SqlCommand("SELECT Amt FROM dbo.MarsLine WHERE HeadId=@h", oConn);
                    lCmd.Parameters.AddWithValue("@h", hr.GetInt32(0));
                    await using OfficialSql.SqlDataReader lr = await lCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await lr.ReadAsync().ConfigureAwait(false)) offTotal += lr.GetInt32(0);
                }
            }

            rpt.CompareField("MARS.NestedJoinSum", "150", aotTotal.ToString(CultureInfo.InvariantCulture), offTotal.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 06 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("06", "MARS Interleaved Dual Readers on Single Connection", sw, failed);
        }
    }

    private static async Task RunSuite07PoolingConcurrencyAsync(ComparisonReport rpt, string baseCs)
    {
        Stopwatch sw = rpt.BeginSuite("07", "Connection Pooling (16x Concurrency + ClearPool/ClearAllPools)");
        bool failed = false;
        try
        {
            string poolCs = new SqlConnectionStringBuilder(baseCs) { Pooling = true, MaxPoolSize = 12 }.ConnectionString;

            Task<int>[] aotTasks = Enumerable.Range(1, 16).Select(i => Task.Run(async () =>
            {
                await using var c = new SqlConnection(poolCs);
                await c.OpenAsync().ConfigureAwait(false);
                await using var cmd = new SqlCommand("SELECT @v * @v", c);
                cmd.Parameters.AddWithValue("@v", i);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
            })).ToArray();

            Task<int>[] offTasks = Enumerable.Range(1, 16).Select(i => Task.Run(async () =>
            {
                await using var c = new OfficialSql.SqlConnection(poolCs);
                await c.OpenAsync().ConfigureAwait(false);
                await using var cmd = new OfficialSql.SqlCommand("SELECT @v * @v", c);
                cmd.Parameters.AddWithValue("@v", i);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
            })).ToArray();

            int aotSum = (await Task.WhenAll(aotTasks).ConfigureAwait(false)).Sum();
            int offSum = (await Task.WhenAll(offTasks).ConfigureAwait(false)).Sum();

            await using (var c = new SqlConnection(poolCs)) { await c.OpenAsync().ConfigureAwait(false); SqlConnection.ClearPool(c); }
            await using (var c = new OfficialSql.SqlConnection(poolCs)) { await c.OpenAsync().ConfigureAwait(false); OfficialSql.SqlConnection.ClearPool(c); }
            SqlConnection.ClearAllPools();
            OfficialSql.SqlConnection.ClearAllPools();

            rpt.CompareField("Pooling.16xSumOfSquares", "1496", aotSum.ToString(CultureInfo.InvariantCulture), offSum.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 07 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("07", "Connection Pooling (16x Concurrency + ClearPool/ClearAllPools)", sw, failed);
        }
    }

    private static async Task RunSuite08BulkCopySourceGenAsync(ComparisonReport rpt, string cs)
    {
        Stopwatch sw = rpt.BeginSuite("08", "[SqlRowSource] SourceGen + SqlBulkCopy 2,000-Row Audit Comparison");
        bool failed = false;
        try
        {
            await using var aotConn = new SqlConnection(cs);
            await aotConn.OpenAsync().ConfigureAwait(false);
            const string ddl = @"
                CREATE TABLE dbo.DemoOrders (OrderId INT NOT NULL, OrderCode NVARCHAR(40) NOT NULL, TotalAmount DECIMAL(18,2) NOT NULL, Memo NVARCHAR(100) NULL, IsPaid BIT NOT NULL);
                CREATE TABLE dbo.DemoOrdersOff (OrderId INT NOT NULL, OrderCode NVARCHAR(40) NOT NULL, TotalAmount DECIMAL(18,2) NOT NULL, Memo NVARCHAR(100) NULL, IsPaid BIT NOT NULL);";
            await using (var cmd = new SqlCommand(ddl, aotConn))
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

            var rows = new List<DemoOrderRow>(2000);
            decimal expectedSum = 0m;
            int expectedNulls = 0;
            int expectedPaid = 0;
            for (int i = 1; i <= 2000; i++)
            {
                decimal amt = Math.Round(i * 1.35m, 2);
                string? memo = (i % 4 == 0) ? null : $"Memo-{i:D4}";
                bool paid = (i % 3 != 0);
                expectedSum += amt;
                if (memo is null) expectedNulls++;
                if (paid) expectedPaid++;
                rows.Add(new DemoOrderRow { OrderId = i, Code = $"ORD-{i:D5}", TotalAmount = amt, Memo = memo, IsPaid = paid });
            }

            using (var bulkAot = new SqlBulkCopy(aotConn) { BatchSize = 500 })
                await bulkAot.WriteToServerAsync(rows).ConfigureAwait(false);

            await using var offConn = new OfficialSql.SqlConnection(cs);
            await offConn.OpenAsync().ConfigureAwait(false);
            using (var bulkOff = new OfficialSql.SqlBulkCopy(offConn) { DestinationTableName = "dbo.DemoOrdersOff", BatchSize = 500 })
            using (DbDataReader rdrOff = rows.ToSqlDataReader())
                await bulkOff.WriteToServerAsync(rdrOff).ConfigureAwait(false);

            const string aggSql = "SELECT COUNT(*), SUM(TotalAmount), SUM(CASE WHEN Memo IS NULL THEN 1 ELSE 0 END), SUM(CASE WHEN IsPaid = 1 THEN 1 ELSE 0 END), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM ";
            await using var aAgg = new SqlCommand(aggSql + "dbo.DemoOrders", aotConn);
            await using var oAgg = new OfficialSql.SqlCommand(aggSql + "dbo.DemoOrdersOff", offConn);
            await using SqlDataReader ar = await aAgg.ExecuteReaderAsync().ConfigureAwait(false);
            await using OfficialSql.SqlDataReader or = await oAgg.ExecuteReaderAsync().ConfigureAwait(false);
            await ar.ReadAsync().ConfigureAwait(false);
            await or.ReadAsync().ConfigureAwait(false);

            rpt.CompareField("Bulk2000.RowCount", "2000", ar.GetInt32(0).ToString(CultureInfo.InvariantCulture), or.GetInt32(0).ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("Bulk2000.SumTotalAmount", expectedSum.ToString("0.00", CultureInfo.InvariantCulture), ar.GetDecimal(1).ToString("0.00", CultureInfo.InvariantCulture), or.GetDecimal(1).ToString("0.00", CultureInfo.InvariantCulture));
            rpt.CompareField("Bulk2000.NullMemoCount", expectedNulls.ToString(CultureInfo.InvariantCulture), ar.GetInt32(2).ToString(CultureInfo.InvariantCulture), or.GetInt32(2).ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("Bulk2000.IsPaidCount", expectedPaid.ToString(CultureInfo.InvariantCulture), ar.GetInt32(3).ToString(CultureInfo.InvariantCulture), or.GetInt32(3).ToString(CultureInfo.InvariantCulture));
            rpt.CompareField("Bulk2000.TableBinaryChecksum", or.GetInt32(4).ToString(CultureInfo.InvariantCulture), ar.GetInt32(4).ToString(CultureInfo.InvariantCulture), or.GetInt32(4).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            failed = true;
            rpt.Info($"Suite 08 Exception: {ex}");
        }
        finally
        {
            rpt.EndSuite("08", "[SqlRowSource] SourceGen + SqlBulkCopy 2,000-Row Audit Comparison", sw, failed);
        }
    }
}
