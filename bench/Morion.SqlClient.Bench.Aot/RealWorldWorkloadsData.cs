using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
#if !OFFICIAL_SQLCLIENT
using Morion.SqlClient;
#endif

namespace Morion.SqlClient.Bench;

internal static class RealWorldWorkloadsData
{
    internal static async Task RunAllAsync(string expCs, string ldbCs, List<RealWorldResult> sink)
    {
        sink.Add(await RunW5MasterDetailAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW6DynamicInIdsAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW7MarsConcurrentAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW8JsonVector1536Async(ldbCs).ConfigureAwait(false));
        sink.Add(await RunW9StructAggregateAsync(expCs).ConfigureAwait(false));
    }

    private static async Task<RealWorldResult> RunW5MasterDetailAsync(string expCs)
    {
        const int iterations = 200;
        const string sql = @"
            SELECT CustomerId, Name, Region, CreditLimit FROM dbo.RwCustomers WHERE CustomerId = @id;
            SELECT OrderId, CustomerId, Amount, Status FROM dbo.RwOrders WHERE CustomerId = @id ORDER BY OrderId;";
        string cs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W5",
            "Master-Detail MultiResult (200x)",
            iterations,
            "q/s",
            action: async (latUs, sampleTp) =>
            {
                long sum = 0;
                for (int i = 0; i < iterations; i++)
                {
                    int cid = (i % 200) + 1;
                    long t0 = Stopwatch.GetTimestamp();
#if !OFFICIAL_SQLCLIENT
                    await using SqlGridReader grid = await conn.QueryMultipleAsync(sql, new { id = cid }).ConfigureAwait(false);
                    RwCustomerRow? cust = await grid.ReadFirstOrDefaultAsync<RwCustomerRow>().ConfigureAwait(false);
                    if (cust is not null)
                    {
                        sum += cust.CustomerId + cust.Name.Length + cust.Region.Length + (long)(cust.CreditLimit * 100m);
                    }
                    List<RwOrderLineRow> orders = await grid.ReadAsync<RwOrderLineRow>().ConfigureAwait(false);
                    for (int k = 0; k < orders.Count; k++)
                    {
                        RwOrderLineRow o = orders[k];
                        sum += o.OrderId + o.CustomerId + (long)(o.Amount * 100m) + o.Status;
                    }
#else
                    await using var cmd = new SqlCommand(sql, conn);
                    cmd.Parameters.Add("@id", SqlDbType.Int).Value = cid;
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    if (await r.ReadAsync().ConfigureAwait(false))
                    {
                        sum += r.GetInt32(0) + r.GetString(1).Length + r.GetString(2).Length + (long)(r.GetDecimal(3) * 100m);
                    }
                    if (await r.NextResultAsync().ConfigureAwait(false))
                    {
                        while (await r.ReadAsync().ConfigureAwait(false))
                        {
                            sum += r.GetInt32(0) + r.GetInt32(1) + (long)(r.GetDecimal(2) * 100m) + r.GetInt32(3);
                        }
                    }
#endif
                    latUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    sampleTp();
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static async Task<RealWorldResult> RunW6DynamicInIdsAsync(string expCs)
    {
        const int rounds = 50;
        int[][] idSets =
        {
            BuildIds(10),
            BuildIds(100),
            BuildIds(200),
        };
        int totalOps = rounds * idSets.Length;
        string cs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W6",
            "Dynamic IN @Ids 10/100/200 (150q)",
            totalOps,
            "q/s",
            action: async (latUs, sampleTp) =>
            {
                long sum = 0;
                int opIdx = 0;
                for (int r = 0; r < rounds; r++)
                {
                    for (int s = 0; s < idSets.Length; s++)
                    {
                        int[] ids = idSets[s];
                        long t0 = Stopwatch.GetTimestamp();
#if !OFFICIAL_SQLCLIENT
                        List<RwCustomerRow> rows = await conn.QueryAsync<RwCustomerRow>(
                            "SELECT CustomerId, Name, Region, CreditLimit FROM dbo.RwCustomers WHERE CustomerId IN @Ids",
                            new { Ids = ids }).ConfigureAwait(false);
                        for (int k = 0; k < rows.Count; k++)
                        {
                            RwCustomerRow c = rows[k];
                            sum += c.CustomerId + c.Name.Length + c.Region.Length + (long)(c.CreditLimit * 100m);
                        }
#else
                        var paramNames = new string[ids.Length];
                        for (int p = 0; p < ids.Length; p++)
                        {
                            paramNames[p] = "@p" + p;
                        }
                        string dynSql = "SELECT CustomerId, Name, Region, CreditLimit FROM dbo.RwCustomers WHERE CustomerId IN (" + string.Join(',', paramNames) + ")";
                        await using var cmd = new SqlCommand(dynSql, conn);
                        for (int p = 0; p < ids.Length; p++)
                        {
                            cmd.Parameters.Add(paramNames[p], SqlDbType.Int).Value = ids[p];
                        }
                        await using SqlDataReader rdr = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                        while (await rdr.ReadAsync().ConfigureAwait(false))
                        {
                            sum += rdr.GetInt32(0) + rdr.GetString(1).Length + rdr.GetString(2).Length + (long)(rdr.GetDecimal(3) * 100m);
                        }
#endif
                        latUs[opIdx++] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                        sampleTp();
                    }
                }
                return sum;
            }).ConfigureAwait(false);
    }

    private static int[] BuildIds(int count)
    {
        var arr = new int[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = i + 1;
        }
        return arr;
    }

    private static async Task<RealWorldResult> RunW7MarsConcurrentAsync(string expCs)
    {
        const int workers = 4;
        const int itersPerWorker = 20;
        const int totalOps = workers * itersPerWorker;
        string cs = new SqlConnectionStringBuilder(expCs)
        {
            Pooling = true,
            MultipleActiveResultSets = true,
        }.ConnectionString;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W7",
            "MARS 4xReader+Scalar (80 ops)",
            totalOps,
            "ops/s",
            action: async (latUs, sampleTp) =>
            {
                long checksum = 0;
                var tasks = new Task[workers];
                for (int w = 0; w < workers; w++)
                {
                    int workerId = w;
                    tasks[w] = Task.Run(async () =>
                    {
                        long localSum = 0;
                        int baseIdx = workerId * itersPerWorker;
                        for (int iter = 0; iter < itersPerWorker; iter++)
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            await using var cmd = new SqlCommand("SELECT Id, Payload FROM dbo.RwMarsData ORDER BY Id;", conn);
                            await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                            int rows = 0;
                            while (await r.ReadAsync().ConfigureAwait(false))
                            {
                                localSum += r.GetInt32(0) + r.GetString(1).Length;
                                rows++;
                                if (rows == 50)
                                {
                                    await using var scalarCmd = new SqlCommand("SELECT @v;", conn);
                                    scalarCmd.Parameters.Add("@v", SqlDbType.Int).Value = workerId * 100 + iter;
                                    object? val = await scalarCmd.ExecuteScalarAsync().ConfigureAwait(false);
                                    localSum += Convert.ToInt32(val, System.Globalization.CultureInfo.InvariantCulture);
                                }
                            }
                            latUs[baseIdx + iter] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            sampleTp();
                        }
                        Interlocked.Add(ref checksum, localSum);
                    });
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return checksum;
            }).ConfigureAwait(false);
    }

    private static async Task<RealWorldResult> RunW8JsonVector1536Async(string ldbCs)
    {
        const int iterations = 100;
#if !OFFICIAL_SQLCLIENT
        string vecCs = new SqlConnectionStringBuilder(ldbCs) { Pooling = true, VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
#else
        string vecCs = new SqlConnectionStringBuilder(ldbCs) { Pooling = true }.ConnectionString;
#endif
        await using var conn = new SqlConnection(vecCs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT Id, DocJson, Emb FROM dbo.RwAi1536 ORDER BY Id;", conn);

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W8",
            "SQL2025 2KB JSON+VEC(1536) (100x)",
            iterations,
            "q/s",
            action: async (latUs, sampleTp) =>
            {
                long sum = 0;
#if !OFFICIAL_SQLCLIENT
                float[] vecBuf = new float[1536];
#endif
                for (int i = 0; i < iterations; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await r.ReadAsync().ConfigureAwait(false))
                    {
                        sum += r.GetInt32(0);
#if !OFFICIAL_SQLCLIENT
                        if (r.TryGetJsonUtf8Span(1, out ReadOnlySpan<byte> utf8Json))
                        {
                            sum += SumJsonIntegersUtf8(utf8Json);
                        }
                        else
                        {
                            sum += SumJsonIntegersString(r.GetSqlJson(1).Value);
                        }
                        if (r.TryCopyVector(2, vecBuf.AsSpan(), out int written) && written == 1536)
                        {
                            sum += SampleVectorChecksum(vecBuf.AsSpan(0, written));
                        }
#else
                        string json = r.GetString(1);
                        sum += SumJsonIntegersString(json);
                        SqlVector<float> v = r.GetSqlVector<float>(2);
                        sum += SampleVectorChecksum(v.Memory.Span);
#endif
                    }
                    latUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    sampleTp();
                }
                return sum;
            }).ConfigureAwait(false);
    }

#if !OFFICIAL_SQLCLIENT
    private static long SumJsonIntegersUtf8(ReadOnlySpan<byte> utf8Json)
    {
        long total = 0;
        var reader = new Utf8JsonReader(utf8Json);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long v))
            {
                total += v;
            }
        }
        return total;
    }
#endif

    private static long SumJsonIntegersString(string json)
    {
        long total = 0;
        using JsonDocument doc = JsonDocument.Parse(json);
        SumJsonElement(doc.RootElement, ref total);
        return total;
    }

    private static void SumJsonElement(JsonElement el, ref long total)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Number:
                if (el.TryGetInt64(out long v)) total += v;
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in el.EnumerateArray())
                {
                    SumJsonElement(item, ref total);
                }
                break;
            case JsonValueKind.Object:
                foreach (JsonProperty prop in el.EnumerateObject())
                {
                    SumJsonElement(prop.Value, ref total);
                }
                break;
        }
    }

    private static long SampleVectorChecksum(ReadOnlySpan<float> vec)
    {
        if (vec.Length < 1536) return vec.Length;
        return vec.Length
            + (long)Math.Round(vec[0] * 1000.0)
            + (long)Math.Round(vec[127] * 1000.0)
            + (long)Math.Round(vec[511] * 1000.0)
            + (long)Math.Round(vec[1023] * 1000.0)
            + (long)Math.Round(vec[1535] * 1000.0);
    }

    private static async Task<RealWorldResult> RunW9StructAggregateAsync(string expCs)
    {
        const int iterations = 20;
        const string sql = "SELECT OrderId, TotalAmount, IsPaid FROM dbo.BenchSeed;";
        string cs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W9",
            "Struct Aggregate 100k rows (20x)",
            iterations,
            "scan/s",
            action: async (latUs, sampleTp) =>
            {
                long total = 0;
                for (int i = 0; i < iterations; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
#if !OFFICIAL_SQLCLIENT
                    long iterSum = await conn.QueryAggregateAsync<OrderMetricRow, long>(
                        sql,
                        seed: 0L,
                        static (acc, row) => acc + row.OrderId + (long)(row.TotalAmount * 100m) + (row.IsPaid ? 1 : 0)).ConfigureAwait(false);
#else
                    long iterSum = 0;
                    await using var cmd = new SqlCommand(sql, conn);
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult).ConfigureAwait(false);
                    while (await r.ReadAsync().ConfigureAwait(false))
                    {
                        var row = new OrderMetricRow(r.GetInt32(0), r.GetDecimal(1), r.GetBoolean(2));
                        iterSum += row.OrderId + (long)(row.TotalAmount * 100m) + (row.IsPaid ? 1 : 0);
                    }
#endif
                    total += iterSum;
                    latUs[i] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    sampleTp();
                }
                return total;
            }).ConfigureAwait(false);
    }
}
