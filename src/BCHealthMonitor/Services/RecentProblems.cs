using Serilog.Core;
using Serilog.Events;

namespace BCHealthMonitor.Services;

/// <summary>One warning or error the monitor logged.</summary>
public sealed record LoggedProblem(DateTimeOffset At, string Level, string Message, string? Exception);

/// <summary>
/// The last warnings and errors in memory (Serilog sink), for the MCP tool get_recent_problems: no log file
/// reading, works with file logging off. Lost on a monitor restart; the log file keeps the full history.
/// </summary>
public sealed class RecentProblems : ILogEventSink
{
    public const int Capacity = 200;
    public static readonly RecentProblems Instance = new();

    private readonly object _gate = new();
    private readonly Queue<LoggedProblem> _items = new();

    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Level < LogEventLevel.Warning)
        {
            return;
        }

        var problem = new LoggedProblem(logEvent.Timestamp, logEvent.Level.ToString(), logEvent.RenderMessage(),
            logEvent.Exception is { } ex ? $"{ex.GetType().Name}: {ex.Message}" : null);
        lock (_gate)
        {
            _items.Enqueue(problem);
            while (_items.Count > Capacity)
            {
                _items.Dequeue();
            }
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<LoggedProblem> Latest(int max, DateTimeOffset? since = null)
    {
        lock (_gate)
        {
            return _items.Reverse()
                .Where(p => since == null || p.At >= since)
                .Take(Math.Clamp(max, 1, Capacity))
                .ToList();
        }
    }
}
