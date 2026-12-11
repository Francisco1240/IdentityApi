using System.Collections.Concurrent;
using Serilog.Core;
using Serilog.Events;

namespace WebApi.IntegrationTests;

public sealed class CaptureSink : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();
    public LogEvent[] Events => _events.ToArray();
    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);
}
