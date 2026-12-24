using System.Collections.Concurrent;
using System.Threading;
using Serilog.Core;
using Serilog.Events;

namespace Morion.SqlClient.AotSmoke;

internal sealed class InMemorySerilogSink : ILogEventSink
{
    private int _sqlClientCount;

    internal ConcurrentQueue<string> Events { get; } = new();
    internal int SqlClientEventCount => Volatile.Read(ref _sqlClientCount);

    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? src) &&
            src.ToString().Contains("Microsoft.Data.SqlClient"))
        {
            Interlocked.Increment(ref _sqlClientCount);
        }

        Events.Enqueue($"[{logEvent.Level}] {logEvent.RenderMessage()}");
    }
}
