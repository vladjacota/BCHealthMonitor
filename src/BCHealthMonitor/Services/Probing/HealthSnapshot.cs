using BCHealthMonitor.Models;

namespace BCHealthMonitor.Services.Probing;

/// <summary>Fast tier: is the instance's service running, and does BC itself answer on its own URL?</summary>
/// <param name="TimedOut">The request got no answer within the fast timeout (not a definitive "down").</param>
/// <param name="ConsecutiveTimeouts">Timeouts in a row, see <see cref="ProbeRules.ApplyTimeoutTolerance"/>.</param>
public sealed record FastResult(DateTimeOffset At, bool ServiceRunning, bool BcAnswers, long LatencyMs, string Detail,
    bool TimedOut = false, int ConsecutiveTimeouts = 0);

public enum DeepOutcome
{
    /// <summary>2xx: BC served an authenticated request.</summary>
    Pass,
    /// <summary>401/403: BC answers, but the monitor's account is not a BC user, so serving requests is not verified.</summary>
    PassUnverified,
    /// <summary>Anything else (400 e.g. expired license, 5xx, timeout, refused).</summary>
    Fail
}

/// <param name="EverPassed">The deep check passed at least once since the monitor started (startup gating).</param>
public sealed record DeepResult(DateTimeOffset At, DeepOutcome Outcome, int ConsecutiveFailures, long LatencyMs, string Detail,
    bool EverPassed = true);

/// <summary>Capacity latches with hysteresis: true = this threshold currently takes the node out.</summary>
public sealed record CapacityLatches(bool ClientOverMax, bool ClientProtection, bool WebServiceOverMax, bool TotalOverMax)
{
    public static readonly CapacityLatches None = new(false, false, false, false);
}

/// <summary>Medium tier: session counts (last good value), CPU and memory.</summary>
/// <param name="Sessions">Last good session counts (any source); null if none yet.</param>
/// <param name="SqlCountsAt">When SQL last delivered counts; capacity is only enforced on fresh SQL counts.</param>
/// <param name="SessionError">Why the latest attempt did not deliver SQL counts; null if it did.</param>
public sealed record CapacityResult(
    DateTimeOffset At,
    SessionCounts? Sessions,
    DateTimeOffset? SqlCountsAt,
    string? SessionError,
    double CpuPercent,
    double MemoryPercent,
    long MemoryAvailableMB,
    long MemoryTotalMB,
    CapacityLatches Latches);

/// <summary>The latest background results. Immutable; replaced as a whole by each tier.</summary>
/// <param name="ServiceGeneration">
/// Incremented in the same update that publishes a stopped service (and clears <see cref="Deep"/>). A deep round
/// reads it together with <see cref="Fast"/> and publishes only if it is unchanged: an answer from a previous service
/// lifetime can never be stored, whatever the interleaving of the tiers.
/// </param>
public sealed record HealthSnapshot(FastResult? Fast, DeepResult? Deep, CapacityResult? Capacity, int ServiceGeneration = 0)
{
    public static readonly HealthSnapshot Empty = new(null, null, null);

    /// <summary>Startup ends when the fast and the deep tier have each produced a result.</summary>
    public bool StartupComplete => Fast != null && Deep != null;
}
