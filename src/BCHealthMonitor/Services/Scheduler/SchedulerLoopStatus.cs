namespace BCHealthMonitor.Services.Scheduler;

/// <summary>Last decision of the background loop (which sees real session counts), shown on /scheduler and /status.</summary>
public sealed class SchedulerLoopStatus
{
    private volatile string? _reason;
    public string? LastReason => _reason;
    public DateTimeOffset? At { get; private set; }

    public void Set(string reason, DateTimeOffset at)
    {
        _reason = reason;
        At = at;
    }
}
