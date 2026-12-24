using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Morion.SqlClient.FullFeatureDemo;

internal sealed class InMemoryTraceSink : ILogEventSink
{
    private int _totalCount;
    private int _sqlClientCount;
    private readonly ConcurrentQueue<string> _samples = new();

    internal int TotalCount => Volatile.Read(ref _totalCount);
    internal int SqlClientEventCount => Volatile.Read(ref _sqlClientCount);

    internal IReadOnlyList<string> GetSamples() => _samples.ToArray();

    public void Emit(LogEvent logEvent)
    {
        Interlocked.Increment(ref _totalCount);
        if (logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? src) &&
            src.ToString().Contains("Microsoft.Data.SqlClient", StringComparison.Ordinal))
        {
            int idx = Interlocked.Increment(ref _sqlClientCount);
            if (idx <= 12)
            {
                string msg = logEvent.RenderMessage();
                if (msg.Length > 140) msg = msg[..137] + "...";
                _samples.Enqueue($"[{logEvent.Timestamp:HH:mm:ss.fff} {logEvent.Level}] {msg}");
            }
        }
    }
}

internal sealed record SuiteSummary(string Id, string Title, bool Passed, long ElapsedMs, int Comparisons);

internal sealed class ComparisonReport
{
    private readonly ILogger _log;
    private readonly InMemoryTraceSink _driverTrace;
    private readonly string _latestLogPath;
    private readonly string _timestampedLogPath;
    private readonly List<SuiteSummary> _suites = new();
    private int _suiteStartComparisons;

    internal int TotalComparisons { get; private set; }
    internal int PassedComparisons { get; private set; }
    internal int FailedComparisons { get; private set; }
    internal int FailedSuites { get; private set; }

    internal ComparisonReport(ILogger reportLogger, InMemoryTraceSink driverTrace, string latestLogPath, string timestampedLogPath)
    {
        _log = reportLogger;
        _driverTrace = driverTrace;
        _latestLogPath = latestLogPath;
        _timestampedLogPath = timestampedLogPath;
    }

    internal InMemoryTraceSink DriverTrace => _driverTrace;

    internal void Info(string message) => _log.Information("{Message}", message);

    internal Stopwatch BeginSuite(string id, string title)
    {
        _suiteStartComparisons = TotalComparisons;
        _log.Information("================================================================================");
        _log.Information("[SUITE {Id}] {Title}", id, title);
        _log.Information("{Field,-34} | {Expected,-26} | {Aot,-26} | {Official,-26} | {Status}",
            "Field / Metric", "Expected", "Morion.SqlClient", "Official 7.1.2", "Result");
        _log.Information("-----------------------------------+----------------------------+----------------------------+----------------------------+--------");
        return Stopwatch.StartNew();
    }

    internal void EndSuite(string id, string title, Stopwatch sw, bool failed = false)
    {
        sw.Stop();
        int count = TotalComparisons - _suiteStartComparisons;
        if (failed) FailedSuites++;
        _suites.Add(new SuiteSummary(id, title, !failed, sw.ElapsedMilliseconds, count));
        _log.Information("[{Outcome}] SUITE {Id} finished in {ElapsedMs} ms ({Count} comparisons)",
            failed ? "FAIL" : "PASS", id, sw.ElapsedMilliseconds, count);
    }

    internal void CompareField(string fieldName, string? expected, string? aotValue, string? officialValue)
    {
        TotalComparisons++;
        string exp = expected ?? "<null>";
        string aot = aotValue ?? "<null>";
        string off = officialValue ?? "<null>";
        bool match = string.Equals(exp, aot, StringComparison.Ordinal) &&
                     string.Equals(exp, off, StringComparison.Ordinal);

        RecordOutcome(match);
        _log.Information("{Field,-34} | {Expected,-26} | {Aot,-26} | {Official,-26} | [{Status}]",
            Truncate(fieldName, 34), Truncate(exp, 26), Truncate(aot, 26), Truncate(off, 26), match ? "MATCH" : "DIFF");

        if (!match)
        {
            _log.Error("Mismatch on {Field}: Expected='{Expected}', Morion.SqlClient='{Aot}', Official='{Official}'",
                fieldName, exp, aot, off);
        }
    }

    internal void CompareAotOnly(string fieldName, string? expected, string? aotValue)
    {
        TotalComparisons++;
        string exp = expected ?? "<null>";
        string aot = aotValue ?? "<null>";
        bool match = string.Equals(exp, aot, StringComparison.Ordinal);

        RecordOutcome(match);
        _log.Information("{Field,-34} | {Expected,-26} | {Aot,-26} | {Official,-26} | [{Status}]",
            Truncate(fieldName, 34), Truncate(exp, 26), Truncate(aot, 26), "(AOT-only)", match ? "MATCH" : "DIFF");

        if (!match)
        {
            _log.Error("AOT mismatch on {Field}: Expected='{Expected}', Morion.SqlClient='{Aot}'",
                fieldName, exp, aot);
        }
    }

    internal void CompareTrue(string fieldName, bool aotOk, bool offOk, string detail)
    {
        CompareField(fieldName, "True", aotOk.ToString(), offOk.ToString());
        if (!string.IsNullOrEmpty(detail))
        {
            _log.Information("  -> Detail: {Detail}", detail);
        }
    }

    internal void LogDriverTraceSamples()
    {
        _log.Information("--- Driver Internal Serilog Samples (Total SqlClient events={Count}) ---", _driverTrace.SqlClientEventCount);
        foreach (string line in _driverTrace.GetSamples())
        {
            _log.Information("  {TraceLine}", line);
        }
    }

    internal void PrintFinalScorecard()
    {
        _log.Information("================================================================================");
        _log.Information("FINAL FULL-FEATURE VERIFICATION SCORECARD");
        _log.Information("--------------------------------------------------------------------------------");
        foreach (SuiteSummary s in _suites)
        {
            _log.Information("  [{Status}] {Id} {Title,-52} {Comparisons,3} checks  {ElapsedMs,5} ms",
                s.Passed ? "PASS" : "FAIL", s.Id, Truncate(s.Title, 52), s.Comparisons, s.ElapsedMs);
        }
        _log.Information("--------------------------------------------------------------------------------");
        _log.Information("Suites: {PassedSuites}/{TotalSuites} passed | Field Comparisons: {Passed}/{Total} MATCH, {Failed} DIFF",
            _suites.Count - FailedSuites, _suites.Count, PassedComparisons, TotalComparisons, FailedComparisons);
        _log.Information("Serilog 4.3.0 Internal SqlClient Events Captured: {SqlEvents}",
            _driverTrace.SqlClientEventCount.ToString(CultureInfo.InvariantCulture));
        _log.Information("Latest Log File     : {Path}", _latestLogPath);
        _log.Information("Timestamped Log File: {Path}", _timestampedLogPath);
        _log.Information("================================================================================");
    }

    private void RecordOutcome(bool match)
    {
        if (match) PassedComparisons++;
        else FailedComparisons++;
    }

    private static string Truncate(string value, int maxLen)
    {
        string singleLine = value.Replace("\r", " ").Replace("\n", " ");
        return singleLine.Length <= maxLen ? singleLine : singleLine[..(maxLen - 3)] + "...";
    }
}
