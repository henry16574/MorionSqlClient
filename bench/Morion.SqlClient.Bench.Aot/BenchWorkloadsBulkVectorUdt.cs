using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
#if !OFFICIAL_SQLCLIENT
using Morion.SqlClient;
#endif

namespace Morion.SqlClient.Bench;

internal static class BenchWorkloadsBulkVectorUdt
{
    private static readonly float[] s_sampleVecFloats = [0.25f, -0.5f, 1.0f, 2.5f];
    internal static async Task RunAllAsync(string expCs, string ldbCs, List<BenchResult> sink)
    {
        List<BenchOrderRow> bulkRows = BenchDataFactory.BuildRows(20_000);
        List<BenchOrderRow> tvpRows = BenchDataFactory.BuildRows(1_000);

        sink.Add(await RunB6aBulkCopyReaderAsync(expCs, bulkRows).ConfigureAwait(false));
        sink.Add(await RunB6bBulkCopyRealWorldAsync(expCs, bulkRows).ConfigureAwait(false));
        sink.Add(await RunB7TvpAsync(expCs, tvpRows).ConfigureAwait(false));
        sink.Add(await RunB8Sql2025JsonVectorAsync(ldbCs).ConfigureAwait(false));
        sink.Add(await RunB9UdtAsync().ConfigureAwait(false));
    }

    private static async Task<BenchResult> RunB6aBulkCopyReaderAsync(string expCs, List<BenchOrderRow> rows)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        return await BenchStats.MeasureAsync(
            "B6a",
            "SqlBulkCopy 20k (DbDataReader)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 20_000,
            unitName: "rows/s",
            action: async () =>
            {
                await using var conn = new SqlConnection(poolCs);
                await conn.OpenAsync().ConfigureAwait(false);
                await using (var trunc = new SqlCommand("TRUNCATE TABLE dbo.BenchBulkTarget;", conn))
                    await trunc.ExecuteNonQueryAsync().ConfigureAwait(false);

                using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "dbo.BenchBulkTarget", BatchSize = 5000 })
                using (DbDataReader rdr = BenchDataFactory.CreateOrderReader(rows))
                {
                    await bulk.WriteToServerAsync(rdr).ConfigureAwait(false);
                }

                await using var chk = new SqlCommand("SELECT COUNT(*), CAST(SUM(TotalAmount * 100) AS BIGINT) FROM dbo.BenchBulkTarget;", conn);
                await using SqlDataReader cr = await chk.ExecuteReaderAsync().ConfigureAwait(false);
                await cr.ReadAsync().ConfigureAwait(false);
                return cr.GetInt32(0) + cr.GetInt64(1);
            }).ConfigureAwait(false);
    }

    private static async Task<BenchResult> RunB6bBulkCopyRealWorldAsync(string expCs, List<BenchOrderRow> rows)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        return await BenchStats.MeasureAsync(
            "B6b",
            "SqlBulkCopy 20k (SrcGen vs DataTable)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 20_000,
            unitName: "rows/s",
            action: async () =>
            {
                await using var conn = new SqlConnection(poolCs);
                await conn.OpenAsync().ConfigureAwait(false);
                await using (var trunc = new SqlCommand("TRUNCATE TABLE dbo.BenchBulkTarget;", conn))
                    await trunc.ExecuteNonQueryAsync().ConfigureAwait(false);

                using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "dbo.BenchBulkTarget", BatchSize = 5000 })
                {
#if !OFFICIAL_SQLCLIENT
                    await bulk.WriteToServerAsync(rows).ConfigureAwait(false);
#else
                    using DataTable dt = BenchDataFactory.BuildOrderDataTable(rows);
                    await bulk.WriteToServerAsync(dt).ConfigureAwait(false);
#endif
                }

                await using var chk = new SqlCommand("SELECT COUNT(*), CAST(SUM(TotalAmount * 100) AS BIGINT) FROM dbo.BenchBulkTarget;", conn);
                await using SqlDataReader cr = await chk.ExecuteReaderAsync().ConfigureAwait(false);
                await cr.ReadAsync().ConfigureAwait(false);
                return cr.GetInt32(0) + cr.GetInt64(1);
            }).ConfigureAwait(false);
    }

    private static async Task<BenchResult> RunB7TvpAsync(string expCs, List<BenchOrderRow> tvpRows)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        List<SqlDataRecord> tvpRecords = BenchDataFactory.BuildTvpRecords(tvpRows);
        await using var conn = new SqlConnection(poolCs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await BenchStats.MeasureAsync(
            "B7",
            "TVP SqlDataRecord (1k x 10 = 10k rows)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 10_000,
            unitName: "rows/s",
            action: async () =>
            {
                long sum = 0;
                for (int i = 0; i < 10; i++)
                {
                    await using var cmd = new SqlCommand("dbo.usp_BenchTvpSum", conn) { CommandType = CommandType.StoredProcedure };
                    SqlParameter p = cmd.Parameters.Add("@Rows", SqlDbType.Structured);
                    p.TypeName = "dbo.BenchTvpType";
                    p.Value = tvpRecords;
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    if (await r.ReadAsync().ConfigureAwait(false))
                    {
                        sum += r.GetInt32(0);
                        sum += r.GetInt64(1);
                    }
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static async Task<BenchResult> RunB8Sql2025JsonVectorAsync(string ldbCs)
    {
#if !OFFICIAL_SQLCLIENT
        string vecCs = new SqlConnectionStringBuilder(ldbCs) { Pooling = true, VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
#else
        string vecCs = new SqlConnectionStringBuilder(ldbCs) { Pooling = true }.ConnectionString;
#endif
        await using var conn = new SqlConnection(vecCs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT DocJson, Emb, VECTOR_DISTANCE('cosine', Emb, @qv) FROM dbo.BenchAi WHERE Id = @id;", conn);
        SqlParameter pId = cmd.Parameters.Add("@id", SqlDbType.Int);
        SqlParameter pQv = cmd.Parameters.Add("@qv", SqlDbTypeExtensions.Vector);
        pQv.Value = new SqlVector<float>(new float[] { 0.0f, 1.0f, 0.0f });

        return await BenchStats.MeasureAsync(
            "B8",
            "SQL 2025 JSON+VECTOR(3) (200x)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 200,
            unitName: "q/s",
            action: async () =>
            {
                long sum = 0;
                for (int i = 1; i <= 200; i++)
                {
                    pId.Value = (i % 10) + 1;
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow).ConfigureAwait(false);
                    if (await r.ReadAsync().ConfigureAwait(false))
                    {
                        SqlJson j = r.GetSqlJson(0);
                        SqlVector<float> v = r.GetSqlVector<float>(1);
                        double dist = r.GetDouble(2);
                        sum += j.Value.Length + v.Length + (long)Math.Round(dist * 10000.0);
                    }
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static Task<BenchResult> RunB9UdtAsync()
    {
#if !OFFICIAL_SQLCLIENT
        SqlUdtRegistration<BenchGeoUdt> geoReg = SqlUdtRegistry.GetRequiredTyped<BenchGeoUdt>();
        SqlUdtRegistration<BenchNativePair> nativeReg = SqlUdtRegistry.GetRequiredTyped<BenchNativePair>();
        return BenchStats.MeasureAsync(
            "B9",
            "SourceGen UDT Roundtrip (100,000x)",
            warmup: 2,
            rounds: 7,
            unitsPerRound: 100_000,
            unitName: "ops/s",
            action: () =>
            {
                long sum = 0;
                using var ms = new MemoryStream(64);
                var geo = new BenchGeoUdt { Lat = 25.033, Lon = 121.565, Alt = 12 };
                var pair = new BenchNativePair { Sequence = 7, Cents = 9900 };
                for (int i = 0; i < 100_000; i++)
                {
                    ms.SetLength(0);
                    ms.Position = 0;
                    geoReg.Serialize(ms, in geo);
                    ms.Position = 0;
                    BenchGeoUdt g2 = geoReg.Deserialize(ms);

                    ms.SetLength(0);
                    ms.Position = 0;
                    nativeReg.Serialize(ms, in pair);
                    ms.Position = 0;
                    BenchNativePair p2 = nativeReg.Deserialize(ms);

                    sum += g2.Alt + p2.Sequence;
                }
                return Task.FromResult(sum);
            });
#else
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        double peakMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
        return Task.FromResult(new BenchResult("B9", "SourceGen UDT Roundtrip (100,000x)", -1, -1, -1, 0, "ops/s", 0, peakMb, 0));
#endif
    }
}
