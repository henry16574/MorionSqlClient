using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Serilog;

namespace Morion.SqlClient.Bench;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: --setup <expCs> <ldbCs> | --realworld-setup <expCs> <ldbCs> | --cold-start <expCs> | --bench <expCs> <ldbCs> <tsvOut> <label> | --realworld <expCs> <ldbCs> <tsvOut> <label>");
            return 2;
        }

        string mode = args[0];
        if (mode == "--cold-start" && args.Length >= 2)
        {
            long t0 = Stopwatch.GetTimestamp();
            await using var conn = new SqlConnection(args[1]);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = new SqlCommand("SELECT 1", conn);
            _ = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            using var proc = Process.GetCurrentProcess();
            double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            Console.WriteLine($"COLD_OK {ms.ToString("F2", CultureInfo.InvariantCulture)} {wsMb.ToString("F2", CultureInfo.InvariantCulture)}");
            return 0;
        }

        if (mode == "--setup" && args.Length >= 3)
        {
            await SetupDatabaseAsync(args[1], args[2]).ConfigureAwait(false);
            Console.WriteLine("SETUP_OK");
            return 0;
        }

        if (mode == "--realworld-setup" && args.Length >= 3)
        {
            await RealWorldSetup.SetupExtraTablesAsync(args[1], args[2]).ConfigureAwait(false);
            Console.WriteLine("RW_SETUP_OK");
            return 0;
        }

        if (mode == "--realworld" && args.Length >= 5)
        {
            string expCs = args[1];
            string ldbCs = args[2];
            string tsvOut = args[3];
            string label = args[4];

            using var logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
                .CreateLogger();

            var results = new List<RealWorldResult>(10);
            await RealWorldWorkloadsConcurrency.RunAllAsync(expCs, results).ConfigureAwait(false);
            await RealWorldWorkloadsData.RunAllAsync(expCs, ldbCs, results).ConfigureAwait(false);
            RealWorldStats.WriteTsv(tsvOut, results);

            Console.WriteLine($"RW_OK [{label}] wrote {results.Count} workloads -> {tsvOut}");
            return 0;
        }

        if (mode == "--bench" && args.Length >= 5)
        {
            string expCs = args[1];
            string ldbCs = args[2];
            string tsvOut = args[3];
            string label = args[4];

            using var logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
                .CreateLogger();

            var results = new List<BenchResult>(12);
            await BenchWorkloadsCoreQueries.RunAllAsync(expCs, results).ConfigureAwait(false);
            await BenchWorkloadsBulkVectorUdt.RunAllAsync(expCs, ldbCs, results).ConfigureAwait(false);
            await BenchWorkloadsOrm.RunAllAsync(expCs, results).ConfigureAwait(false);
            BenchStats.WriteTsv(tsvOut, results);

            Console.WriteLine($"BENCH_OK [{label}] wrote {results.Count} workloads -> {tsvOut}");
            return 0;
        }

        if (mode == "--mono8" && args.Length >= 4)
        {
            string expCs = args[1];
            string tsvOut = args[2];
            string label = args[3];
            int tileCount = args.Length >= 5 && int.TryParse(args[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
                ? n
                : 50_000;
            await Mono8TileBench.RunAsync(expCs, tsvOut, label, tileCount).ConfigureAwait(false);
            return 0;
        }

        Console.Error.WriteLine("Invalid arguments.");
        return 2;
    }

    private static async Task SetupDatabaseAsync(string expCs, string ldbCs)
    {
        await using (var conn = new SqlConnection(expCs))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            const string ddl = @"
                CREATE TABLE dbo.BenchSeed (
                    OrderId INT NOT NULL PRIMARY KEY,
                    OrderCode NVARCHAR(40) NOT NULL,
                    TotalAmount DECIMAL(18,2) NOT NULL,
                    CreatedAt DATETIME2(7) NOT NULL,
                    IsPaid BIT NOT NULL,
                    Memo NVARCHAR(100) NULL
                );
                CREATE TABLE dbo.BenchBulkTarget (
                    OrderId INT NOT NULL,
                    OrderCode NVARCHAR(40) NOT NULL,
                    TotalAmount DECIMAL(18,2) NOT NULL,
                    CreatedAt DATETIME2(7) NOT NULL,
                    IsPaid BIT NOT NULL,
                    Memo NVARCHAR(100) NULL
                );
                CREATE TYPE dbo.BenchTvpType AS TABLE (
                    OrderId INT NOT NULL,
                    OrderCode NVARCHAR(40) NOT NULL,
                    TotalAmount DECIMAL(18,2) NOT NULL,
                    CreatedAt DATETIME2(7) NOT NULL,
                    IsPaid BIT NOT NULL,
                    Memo NVARCHAR(100) NULL
                );";
            await using (var cmd = new SqlCommand(ddl, conn))
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

            const string procDdl = @"
                CREATE PROCEDURE dbo.usp_BenchTvpSum @Rows dbo.BenchTvpType READONLY
                AS
                SELECT COUNT(*), CAST(ISNULL(SUM(TotalAmount * 100), 0) AS BIGINT) FROM @Rows;";
            await using (var cmd = new SqlCommand(procDdl, conn))
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

            List<BenchOrderRow> seed = BenchDataFactory.BuildRows(5_000);
            using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "dbo.BenchSeed", BatchSize = 5000 };
            using var rdr = BenchDataFactory.CreateOrderReader(seed);
            await bulk.WriteToServerAsync(rdr).ConfigureAwait(false);
        }

#if !OFFICIAL_SQLCLIENT
        string vecLdbCs = new SqlConnectionStringBuilder(ldbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
#else
        string vecLdbCs = ldbCs;
#endif
        await using (var lconn = new SqlConnection(vecLdbCs))
        {
            await lconn.OpenAsync().ConfigureAwait(false);
            await using (var ddl = new SqlCommand("CREATE TABLE dbo.BenchAi (Id INT NOT NULL PRIMARY KEY, DocJson JSON NOT NULL, Emb VECTOR(3) NOT NULL);", lconn))
                await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

            for (int i = 1; i <= 10; i++)
            {
                await using var ins = new SqlCommand("INSERT INTO dbo.BenchAi VALUES (@id, @j, @v);", lconn);
                ins.Parameters.AddWithValue("@id", i);
                ins.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson($"{{\"id\":{i},\"kind\":\"bench\"}}");
                ins.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(new float[] { i * 0.1f, 1.0f, 0.5f });
                await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
    }
}
