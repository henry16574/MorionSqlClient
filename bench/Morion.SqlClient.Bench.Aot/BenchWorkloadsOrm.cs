using System.Collections.Generic;
#if OFFICIAL_SQLCLIENT
using System.Data;
#endif
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
#if !OFFICIAL_SQLCLIENT
using Morion.SqlClient;
#endif

namespace Morion.SqlClient.Bench;

internal static class BenchWorkloadsOrm
{
    internal static async Task RunAllAsync(string expCs, List<BenchResult> sink)
    {
        sink.Add(await RunB10aOrmPointLookupAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunB10bOrmStream5000RowsAsync(expCs).ConfigureAwait(false));
    }

    private static long AccumulateRow(BenchOrderRow row)
    {
        return row.OrderId
            + row.Code.Length
            + (long)(row.TotalAmount * 100m)
            + row.CreatedAt.Minute
            + (row.IsPaid ? 1 : 0)
            + (row.Memo?.Length ?? 0);
    }

    private static async Task<BenchResult> RunB10aOrmPointLookupAsync(string expCs)
    {
        const string sql = "SELECT OrderId, OrderCode, TotalAmount, CreatedAt, IsPaid, Memo FROM dbo.BenchSeed WHERE OrderId = @id";
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(poolCs);
        await conn.OpenAsync().ConfigureAwait(false);

#if !OFFICIAL_SQLCLIENT
        return await BenchStats.MeasureAsync(
            "B10a",
            "ORM PointLookup (500x)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 500,
            unitName: "q/s",
            action: async () =>
            {
                long sum = 0;
                for (int i = 1; i <= 500; i++)
                {
                    int id = (i * 9) % 5000 + 1;
                    BenchOrderRow? row = await conn.QueryFirstOrDefaultAsync<BenchOrderRow>(sql, new { id }).ConfigureAwait(false);
                    if (row is not null)
                    {
                        sum += AccumulateRow(row);
                    }
                }
                return sum;
            }).ConfigureAwait(false);
#else
        await using var cmd = new SqlCommand(sql, conn);
        SqlParameter pId = cmd.Parameters.Add("@id", SqlDbType.Int);

        return await BenchStats.MeasureAsync(
            "B10a",
            "ORM PointLookup (500x)",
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
                        var row = new BenchOrderRow
                        {
                            OrderId = r.GetInt32(0),
                            Code = r.GetString(1),
                            TotalAmount = r.GetDecimal(2),
                            CreatedAt = r.GetDateTime(3),
                            IsPaid = r.GetBoolean(4),
                            Memo = r.IsDBNull(5) ? null : r.GetString(5),
                        };
                        sum += AccumulateRow(row);
                    }
                }
                return sum;
            }).ConfigureAwait(false);
#endif
    }

    private static async Task<BenchResult> RunB10bOrmStream5000RowsAsync(string expCs)
    {
        const string sql = "SELECT OrderId, OrderCode, TotalAmount, CreatedAt, IsPaid, Memo FROM dbo.BenchSeed";
        string poolCs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(poolCs);
        await conn.OpenAsync().ConfigureAwait(false);

#if !OFFICIAL_SQLCLIENT
        return await BenchStats.MeasureAsync(
            "B10b",
            "ORM Stream (5k x 20 = 100k rows)",
            warmup: 1,
            rounds: 5,
            unitsPerRound: 100_000,
            unitName: "rows/s",
            action: async () =>
            {
                long sum = 0;
                for (int iter = 0; iter < 20; iter++)
                {
                    await foreach (BenchOrderRow row in conn.QueryUnbufferedAsync<BenchOrderRow>(sql).ConfigureAwait(false))
                    {
                        sum += AccumulateRow(row);
                    }
                }
                return sum;
            }).ConfigureAwait(false);
#else
        await using var cmd = new SqlCommand(sql, conn);

        return await BenchStats.MeasureAsync(
            "B10b",
            "ORM Stream (5k x 20 = 100k rows)",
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
                        var row = new BenchOrderRow
                        {
                            OrderId = r.GetInt32(0),
                            Code = r.GetString(1),
                            TotalAmount = r.GetDecimal(2),
                            CreatedAt = r.GetDateTime(3),
                            IsPaid = r.GetBoolean(4),
                            Memo = r.IsDBNull(5) ? null : r.GetString(5),
                        };
                        sum += AccumulateRow(row);
                    }
                }
                return sum;
            }).ConfigureAwait(false);
#endif
    }
}
