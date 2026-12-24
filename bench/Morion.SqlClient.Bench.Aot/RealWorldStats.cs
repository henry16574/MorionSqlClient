using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Morion.SqlClient.Bench;

internal sealed record RealWorldResult(
    string Id,
    string Name,
    double TotalMs,
    double Throughput,
    string Unit,
    double P50Us,
    double P95Us,
    double P99Us,
    double P999Us,
    double AllocKb,
    int Gen0,
    int Gen1,
    int Gen2,
    double GcPauseMs,
    int PeakThreadPoolThreads,
    double PeakWorkingSetMb,
    long Checksum);

internal static class RealWorldStats
{
    internal static void TrackPeakTp(ref int peakTp)
    {
        int current = ThreadPool.ThreadCount;
        int observed = Volatile.Read(ref peakTp);
        while (current > observed)
        {
            int prev = Interlocked.CompareExchange(ref peakTp, current, observed);
            if (prev == observed)
            {
                break;
            }
            observed = prev;
        }
    }

    internal static async Task<RealWorldResult> MeasureSteadyStateAsync(
        string id,
        string name,
        int opCount,
        string unitName,
        Func<double[], Func<int>, Task<long>> action,
        Func<Task>? beforeWindow = null)
    {
        var warmupLat = new double[opCount];
        int warmupPeak = 0;
        if (beforeWindow is not null)
        {
            await beforeWindow().ConfigureAwait(false);
        }
        _ = await action(warmupLat, () =>
        {
            TrackPeakTp(ref warmupPeak);
            return warmupPeak;
        }).ConfigureAwait(false);

        if (beforeWindow is not null)
        {
            await beforeWindow().ConfigureAwait(false);
        }

        // Single pre-window GC only; zero GC inside the measured steady-state window.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var latUs = new double[opCount];
        int peakTp = ThreadPool.ThreadCount;
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long checksum = await action(latUs, () =>
        {
            TrackPeakTp(ref peakTp);
            return peakTp;
        }).ConfigureAwait(false);

        double totalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        TimeSpan pauseAfter = GC.GetTotalPauseDuration();
        int gen0 = Math.Max(0, GC.CollectionCount(0) - gen0Before);
        int gen1 = Math.Max(0, GC.CollectionCount(1) - gen1Before);
        int gen2 = Math.Max(0, GC.CollectionCount(2) - gen2Before);
        TrackPeakTp(ref peakTp);

        double[] sorted = latUs.OrderBy(static x => x).ToArray();
        double p50 = ComputePercentile(sorted, 0.50);
        double p95 = ComputePercentile(sorted, 0.95);
        double p99 = ComputePercentile(sorted, 0.99);
        double p999 = ComputePercentile(sorted, 0.999);
        double throughput = totalMs > 0 ? opCount / (totalMs / 1000.0) : 0;
        double allocKb = Math.Max(0, allocAfter - allocBefore) / 1024.0;
        double gcPauseMs = Math.Max(0, (pauseAfter - pauseBefore).TotalMilliseconds);

        using var proc = Process.GetCurrentProcess();
        double peakWsMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);

        return new RealWorldResult(
            id,
            name,
            totalMs,
            throughput,
            unitName,
            p50,
            p95,
            p99,
            p999,
            allocKb,
            gen0,
            gen1,
            gen2,
            gcPauseMs,
            peakTp,
            peakWsMb,
            checksum);
    }

    private static double ComputePercentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        double idx = (sorted.Length - 1) * p;
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }

    internal static void WriteTsv(string path, IReadOnlyList<RealWorldResult> results)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var sw = new StreamWriter(path, append: false, System.Text.Encoding.UTF8);
        sw.WriteLine("Id\tName\tTotalMs\tThroughput\tUnit\tP50Us\tP95Us\tP99Us\tP999Us\tAllocKb\tGen0\tGen1\tGen2\tGcPauseMs\tPeakTpThreads\tPeakWorkingSetMb\tChecksum");
        foreach (RealWorldResult r in results)
        {
            sw.WriteLine(string.Join('\t',
                r.Id,
                r.Name,
                r.TotalMs.ToString("F3", CultureInfo.InvariantCulture),
                r.Throughput.ToString("F2", CultureInfo.InvariantCulture),
                r.Unit,
                r.P50Us.ToString("F1", CultureInfo.InvariantCulture),
                r.P95Us.ToString("F1", CultureInfo.InvariantCulture),
                r.P99Us.ToString("F1", CultureInfo.InvariantCulture),
                r.P999Us.ToString("F1", CultureInfo.InvariantCulture),
                r.AllocKb.ToString("F2", CultureInfo.InvariantCulture),
                r.Gen0.ToString(CultureInfo.InvariantCulture),
                r.Gen1.ToString(CultureInfo.InvariantCulture),
                r.Gen2.ToString(CultureInfo.InvariantCulture),
                r.GcPauseMs.ToString("F3", CultureInfo.InvariantCulture),
                r.PeakThreadPoolThreads.ToString(CultureInfo.InvariantCulture),
                r.PeakWorkingSetMb.ToString("F2", CultureInfo.InvariantCulture),
                r.Checksum.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
