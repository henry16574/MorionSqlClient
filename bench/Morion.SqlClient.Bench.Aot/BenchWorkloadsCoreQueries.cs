using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient.Bench;

internal static class BenchWorkloadsCoreQueries
{
    internal static async Task RunAllAsync(string expCs, List<BenchResult> sink)
    {
        sink.Add(await RunB1ConnectionStringParseAsync().ConfigureAwait(false));
        sink.Add(await RunB2PooledOpenScalarAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunB3PointLookupAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunB4Stream5000RowsAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunB5SqlBatchAsync(expCs).ConfigureAwait(false));
    }

    private static Task<BenchResult> RunB1ConnectionStringParseAsync()
    {
        const string cs = "Server=np:\\\\.\\pipe\\sql\\query;Database=BenchDb;Trusted_Connection=yes;TrustServerCertificate=true;MultipleActiveResultSets=true;Connection Timeout=15;Max Pool Size=64;App=MorionSqlBench";
        return BenchStats.MeasureAsync(
            "B1",
            "ConnStrBuilder.Parse (20,000x)",
            warmup: 2,
            rounds: 9,
            unitsPerRound: 20_000,
            unitName: "ops/s",
            action: () =>
            {
                long sum = 0;
                for (int i = 0; i < 20_000; i++)
                {
                    var b = new SqlConnectionStringBuilder(cs);
                    sum += b.ConnectTimeout + b.MaxPoolSize + (b.MultipleActiveResultSets ? 1 : 0);
                }
                return Task.FromResult(sum);
            });
    }

    private static async Task<BenchResult> RunB2PooledOpenScalarAsync(string expCs)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true, MaxPoolSize = 32 }.ConnectionString;
        return await BenchStats.MeasureAsync(
            "B2",
            "Pooled Open+Scalar (500x)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 500,
            unitName: "ops/s",
            action: async () =>
            {
                long sum = 0;
                for (int i = 0; i < 500; i++)
                {
                    await using var conn = new SqlConnection(poolCs);
                    await conn.OpenAsync().ConfigureAwait(false);
                    await using var cmd = new SqlCommand("SELECT 1", conn);
                    sum += Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static async Task<BenchResult> RunB3PointLookupAsync(string expCs)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(poolCs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT OrderId, OrderCode, TotalAmount, IsPaid, Memo FROM dbo.BenchSeed WHERE OrderId = @id", conn);
        SqlParameter pId = cmd.Parameters.Add("@id", SqlDbType.Int);

        return await BenchStats.MeasureAsync(
            "B3",
            "Parameterized PointLookup (500x)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 500,
            unitName: "q/s",
            action: async () =>
            {
                long sum = 0;
                for (int i = 1; i <= 500; i++)
                {
                    pId.Value = (i * 9) % 5000 + 1;
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow).ConfigureAwait(false);
                    if (await r.ReadAsync().ConfigureAwait(false))
                    {
                        sum += r.GetInt32(0);
                        sum += r.GetString(1).Length;
                        sum += (long)(r.GetDecimal(2) * 100m);
                        if (r.GetBoolean(3)) sum += 1;
                        if (!r.IsDBNull(4)) sum += r.GetString(4).Length;
                    }
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static async Task<BenchResult> RunB4Stream5000RowsAsync(string expCs)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(poolCs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT OrderId, OrderCode, TotalAmount, CreatedAt, IsPaid, Memo FROM dbo.BenchSeed", conn);

        return await BenchStats.MeasureAsync(
            "B4",
            "DataReader Stream (5k x 20 = 100k rows)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 100_000,
            unitName: "rows/s",
            action: async () =>
            {
                long sum = 0;
                for (int iter = 0; iter < 20; iter++)
                {
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await r.ReadAsync().ConfigureAwait(false))
                    {
                        sum += r.GetInt32(0);
                        sum += r.GetString(1).Length;
                        sum += (long)(r.GetDecimal(2) * 100m);
                        sum += r.GetDateTime(3).Minute;
                        if (r.GetBoolean(4)) sum += 1;
                        if (!r.IsDBNull(5)) sum += r.GetString(5).Length;
                    }
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static async Task<BenchResult> RunB5SqlBatchAsync(string expCs)
    {
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(poolCs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await BenchStats.MeasureAsync(
            "B5",
            "SqlBatch 10-Cmds (100x = 1,000 cmds)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 1_000,
            unitName: "cmds/s",
            action: async () =>
            {
                long sum = 0;
                for (int iter = 0; iter < 100; iter++)
                {
                    await using var batch = new SqlBatch(conn);
                    for (int k = 0; k < 10; k++)
                    {
                        var bc = new SqlBatchCommand("SELECT @v + 1");
                        bc.Parameters.Add(new SqlParameter("@v", k + iter));
                        batch.BatchCommands.Add(bc);
                    }
                    await using SqlDataReader r = await batch.ExecuteReaderAsync().ConfigureAwait(false);
                    do
                    {
                        if (await r.ReadAsync().ConfigureAwait(false)) sum += r.GetInt32(0);
                    }
                    while (await r.NextResultAsync().ConfigureAwait(false));
                }
                return sum;
            }).ConfigureAwait(false);
    }
}
