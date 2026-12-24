using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient.Bench;

internal static class RealWorldWorkloadsConcurrency
{
    internal static async Task RunAllAsync(string expCs, List<RealWorldResult> sink)
    {
        sink.Add(await RunW1aPoolSaturationAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW1bPoolBurstAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW2TcpTlsAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW3ConcurrentAsyncTxAsync(expCs).ConfigureAwait(false));
        sink.Add(await RunW4SqlBatchAsync(expCs).ConfigureAwait(false));
    }

    private static Task<RealWorldResult> RunW1aPoolSaturationAsync(string expCs)
    {
        const int workers = 32;
        const int opsPerWorker = 25;
        const int totalOps = workers * opsPerWorker;
        const string sql = "SELECT OrderId, TotalAmount FROM dbo.BenchSeed WHERE OrderId = @id;";
        string cs = new SqlConnectionStringBuilder(expCs)
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 16,
        }.ConnectionString;

        return RealWorldStats.MeasureSteadyStateAsync(
            "W1a",
            "Pool Saturation (32x25, Max=16)",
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
                        int baseIdx = workerId * opsPerWorker;
                        for (int s = 0; s < opsPerWorker; s++)
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            await using var conn = new SqlConnection(cs);
                            await conn.OpenAsync().ConfigureAwait(false);
                            await using var cmd = new SqlCommand(sql, conn);
                            cmd.Parameters.Add("@id", SqlDbType.Int).Value = ((workerId * 37 + s * 13) % 5000) + 1;
                            await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow).ConfigureAwait(false);
                            if (await r.ReadAsync().ConfigureAwait(false))
                            {
                                localSum += r.GetInt32(0) + (long)(r.GetDecimal(1) * 100m);
                            }
                            latUs[baseIdx + s] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            sampleTp();
                        }
                        Interlocked.Add(ref checksum, localSum);
                    });
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return checksum;
            });
    }

    private static Task<RealWorldResult> RunW1bPoolBurstAsync(string expCs)
    {
        const int workers = 64;
        const int opsPerWorker = 25;
        const int totalOps = workers * opsPerWorker;
        const string sql = "SELECT OrderId, TotalAmount FROM dbo.BenchSeed WHERE OrderId = @id;";
        string cs = new SqlConnectionStringBuilder(expCs)
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 64,
        }.ConnectionString;

        return RealWorldStats.MeasureSteadyStateAsync(
            "W1b",
            "Pool Burst (64x25, Max=64)",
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
                        int baseIdx = workerId * opsPerWorker;
                        for (int s = 0; s < opsPerWorker; s++)
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            await using var conn = new SqlConnection(cs);
                            await conn.OpenAsync().ConfigureAwait(false);
                            await using var cmd = new SqlCommand(sql, conn);
                            cmd.Parameters.Add("@id", SqlDbType.Int).Value = ((workerId * 41 + s * 17) % 5000) + 1;
                            await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow).ConfigureAwait(false);
                            if (await r.ReadAsync().ConfigureAwait(false))
                            {
                                localSum += r.GetInt32(0) + (long)(r.GetDecimal(1) * 100m);
                            }
                            latUs[baseIdx + s] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            sampleTp();
                        }
                        Interlocked.Add(ref checksum, localSum);
                    });
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return checksum;
            },
            beforeWindow: static () =>
            {
                SqlConnection.ClearAllPools();
                return Task.CompletedTask;
            });
    }

    private static async Task<RealWorldResult> RunW2TcpTlsAsync(string expCs)
    {
        const int workers = 16;
        const int opsPerWorker = 25;
        const int totalOps = workers * opsPerWorker;
        const string sql = "SELECT OrderId, TotalAmount FROM dbo.BenchSeed WHERE OrderId = @id;";
        string dbName = new SqlConnectionStringBuilder(expCs).InitialCatalog;

        await using BenchTcpBridge bridge = BenchTcpBridge.Start(@"sql\query");
        string cs = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:127.0.0.1,{bridge.Port}",
            InitialCatalog = dbName,
            IntegratedSecurity = true,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 16,
        }.ConnectionString;

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W2",
            "TCP+TLS Mandatory (16x25)",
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
                        int baseIdx = workerId * opsPerWorker;
                        for (int s = 0; s < opsPerWorker; s++)
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            await using var conn = new SqlConnection(cs);
                            await conn.OpenAsync().ConfigureAwait(false);
                            await using var cmd = new SqlCommand(sql, conn);
                            cmd.Parameters.Add("@id", SqlDbType.Int).Value = ((workerId * 29 + s * 11) % 5000) + 1;
                            await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow).ConfigureAwait(false);
                            if (await r.ReadAsync().ConfigureAwait(false))
                            {
                                localSum += r.GetInt32(0) + (long)(r.GetDecimal(1) * 100m);
                            }
                            latUs[baseIdx + s] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            sampleTp();
                        }
                        Interlocked.Add(ref checksum, localSum);
                    });
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return checksum;
            }).ConfigureAwait(false);
    }

    private static Task<RealWorldResult> RunW3ConcurrentAsyncTxAsync(string expCs)
    {
        const int workers = 32;
        const int txPerWorker = 15;
        const int totalOps = workers * txPerWorker;
        const string insSql = "INSERT INTO dbo.RwTxLog (WorkerId, SeqNo, Amount, Note) VALUES (@w, @s, @a, @n);";
        string cs = new SqlConnectionStringBuilder(expCs)
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 32,
        }.ConnectionString;

        return RealWorldStats.MeasureSteadyStateAsync(
            "W3",
            "Async Tx 80/20 (32x15=480 tx)",
            totalOps,
            "tx/s",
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
                        int baseIdx = workerId * txPerWorker;
                        for (int s = 0; s < txPerWorker; s++)
                        {
                            bool commit = (s % 5 != 0);
                            long t0 = Stopwatch.GetTimestamp();
                            await using var conn = new SqlConnection(cs);
                            await conn.OpenAsync().ConfigureAwait(false);
                            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);
                            await using var cmd = new SqlCommand(insSql, conn, tx);
                            cmd.Parameters.Add("@w", SqlDbType.Int).Value = workerId;
                            cmd.Parameters.Add("@s", SqlDbType.Int).Value = s;
                            cmd.Parameters.Add("@a", SqlDbType.Decimal).Value = Math.Round((workerId + 1) * 3.25m + s, 2);
                            cmd.Parameters.Add("@n", SqlDbType.NVarChar, 60).Value = commit ? "COMMIT" : "ROLLBACK";
                            int affected = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                            if (commit)
                            {
                                await tx.CommitAsync().ConfigureAwait(false);
                            }
                            else
                            {
                                await tx.RollbackAsync().ConfigureAwait(false);
                            }
                            localSum += (workerId + 1) * 100L + s + (commit ? 10 : 1) + affected;
                            latUs[baseIdx + s] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            sampleTp();
                        }
                        Interlocked.Add(ref checksum, localSum);
                    });
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return checksum;
            },
            beforeWindow: async () =>
            {
                await using var conn = new SqlConnection(expCs);
                await conn.OpenAsync().ConfigureAwait(false);
                await using var cmd = new SqlCommand("TRUNCATE TABLE dbo.RwTxLog;", conn);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            });
    }

    private static async Task<RealWorldResult> RunW4SqlBatchAsync(string expCs)
    {
        const int batches = 20;
        const int cmdsPerBatch = 50;
        string cs = new SqlConnectionStringBuilder(expCs) { Pooling = true }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        return await RealWorldStats.MeasureSteadyStateAsync(
            "W4",
            "SqlBatch (50 cmds x 20 = 1000)",
            batches,
            "batch/s",
            action: async (latUs, sampleTp) =>
            {
                long checksum = 0;
                for (int b = 0; b < batches; b++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await using var batch = new SqlBatch(conn);
                    for (int k = 0; k < cmdsPerBatch; k++)
                    {
                        var bc = new SqlBatchCommand("INSERT INTO dbo.RwBatchTarget (BatchKey, SeqNo, Val) VALUES (@bk, @seq, @val);");
                        bc.Parameters.Add(new SqlParameter("@bk", SqlDbType.Int) { Value = b });
                        bc.Parameters.Add(new SqlParameter("@seq", SqlDbType.Int) { Value = k });
                        bc.Parameters.Add(new SqlParameter("@val", SqlDbType.Int) { Value = b * 100 + k });
                        batch.BatchCommands.Add(bc);
                    }
                    int affected = await batch.ExecuteNonQueryAsync().ConfigureAwait(false);
                    checksum += affected + b;
                    latUs[b] = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    sampleTp();
                }
                return checksum;
            },
            beforeWindow: async () =>
            {
                await using var tr = new SqlCommand("TRUNCATE TABLE dbo.RwBatchTarget;", conn);
                await tr.ExecuteNonQueryAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
    }
}
