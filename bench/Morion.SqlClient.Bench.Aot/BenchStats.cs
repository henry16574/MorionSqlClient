using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Morion.SqlClient.Bench;

internal sealed record BenchResult(
    string Id,
    string Name,
    double MedianMs,
    double MeanMs,
    double P95Ms,
    double Throughput,
    string Unit,
    double AllocKbPerRun,
    double PeakWorkingSetMb,
    long Checksum);

internal static class BenchStats
{
    internal static async Task<BenchResult> MeasureAsync(
        string id,
        string name,
        int warmup,
        int rounds,
        long unitsPerRound,
        string unitName,
        Func<Task<long>> action)
    {
        for (int i = 0; i < warmup; i++)
        {
            await action().ConfigureAwait(false);
        }

        var latencies = new double[rounds];
        var allocKbs = new double[rounds];
        long expectedChecksum = 0;

        for (int r = 0; r < rounds; r++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            long t0 = Stopwatch.GetTimestamp();
            long checksum = await action().ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            long allocAfter = GC.GetTotalAllocatedBytes(precise: true);

            if (r == 0)
            {
                expectedChecksum = checksum;
            }
            else if (checksum != expectedChecksum)
            {
                throw new InvalidOperationException($"Checksum drift in {id}: round 0={expectedChecksum}, round {r}={checksum}");
            }

            latencies[r] = elapsedMs;
            allocKbs[r] = Math.Max(0, allocAfter - allocBefore) / 1024.0;
        }

        double[] sorted = latencies.OrderBy(x => x).ToArray();
        double median = ComputePercentile(sorted, 0.50);
        double mean = sorted.Average();
        double p95 = ComputePercentile(sorted, 0.95);
        double medianAllocKb = ComputePercentile(allocKbs.OrderBy(x => x).ToArray(), 0.50);
        double throughput = median > 0 ? unitsPerRound / (median / 1000.0) : 0;

        using var proc = Process.GetCurrentProcess();
        double peakMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);

        return new BenchResult(id, name, median, mean, p95, throughput, unitName, medianAllocKb, peakMb, expectedChecksum);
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

    internal static void WriteTsv(string path, IReadOnlyList<BenchResult> results)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var sw = new StreamWriter(path, append: false, System.Text.Encoding.UTF8);
        sw.WriteLine("Id\tName\tMedianMs\tMeanMs\tP95Ms\tThroughput\tUnit\tAllocKbPerRun\tPeakWorkingSetMb\tChecksum");
        foreach (BenchResult r in results)
        {
            sw.WriteLine(string.Join('\t',
                r.Id,
                r.Name,
                r.MedianMs.ToString("F3", CultureInfo.InvariantCulture),
                r.MeanMs.ToString("F3", CultureInfo.InvariantCulture),
                r.P95Ms.ToString("F3", CultureInfo.InvariantCulture),
                r.Throughput.ToString("F2", CultureInfo.InvariantCulture),
                r.Unit,
                r.AllocKbPerRun.ToString("F2", CultureInfo.InvariantCulture),
                r.PeakWorkingSetMb.ToString("F2", CultureInfo.InvariantCulture),
                r.Checksum.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
