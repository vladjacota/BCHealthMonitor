namespace BCHealthMonitor.Services.Scheduler;

/// <summary>What the monitor can see about the BC scheduler setting right now.</summary>
/// <param name="Configured">EnableTaskScheduler in the settings file; null if it could not be read.</param>
/// <param name="Effective">Value the running service tier uses: equals Configured when the service started after the
/// file was last written; null when unknown (file changed after start, or start time not readable).</param>
/// <param name="ClientSessions">This node's client sessions; null if unknown.</param>
/// <param name="OtherRunningNodes">Other running nodes of the same instance; null if unknown.</param>
public sealed record SchedulerObservation(bool? Configured, bool? Effective, int? ClientSessions, int? OtherRunningNodes);

public sealed record PersistedOverride(bool Enable, DateTimeOffset CreatedUtc, DateTimeOffset? ExpiresUtc)
{
    public bool IsExpired(DateTimeOffset now) => ExpiresUtc is { } e && now >= e;
}

public sealed record RestartInProgress(DateTimeOffset StartedUtc, bool Value, string Trigger);

public sealed record PersistedSchedulerState
{
    public PersistedOverride? Override { get; init; }
    public List<DateTimeOffset> Restarts { get; init; } = [];
    public RestartInProgress? InProgress { get; init; }
    /// <summary>Automatic control stopped after a failure; cleared with DELETE /scheduler/override.</summary>
    public string? Halted { get; init; }

    public int RestartsInLast24h(DateTimeOffset now) => Restarts.Count(r => now - r < TimeSpan.FromHours(24));
}

public enum PlanKind
{
    /// <summary>Nothing to do (in sync, or control disabled).</summary>
    Nothing,
    /// <summary>Restart now (writing the setting first if <see cref="SchedulerPlan.WriteNeeded"/>).</summary>
    Restart,
    /// <summary>A change is needed but not allowed now (reason says why).</summary>
    Blocked
}

public sealed record SchedulerPlan(PlanKind Kind, bool Desired, bool WriteNeeded, string Reason);
