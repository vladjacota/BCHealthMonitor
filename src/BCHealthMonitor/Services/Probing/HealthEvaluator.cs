using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;

namespace BCHealthMonitor.Services.Probing;

/// <summary>
/// Turns the latest <see cref="HealthSnapshot"/> into endpoint answers. Pure (no I/O, unit-tested); rules from
/// docs/HEALTH_PROBES.md:
/// - BC readiness: service running + BC answers on its own URL (fast tier), deep check not failing repeatedly,
///   fast result not stale.
/// - CPU and memory only warn (200): a busy moment on every node must not take the whole farm out.
/// - Session capacity takes a node out (503) only on fresh SQL counts, with hysteresis (latches from the engine).
/// </summary>
public static class HealthEvaluator
{
    public static CheckResult Bc(HealthSnapshot snapshot, DateTimeOffset now, ProbeOptions probes)
    {
        if (snapshot.Fast is not { } fast)
        {
            return Fail("No probe result yet (starting)");
        }

        var age = now - fast.At;
        if (age > TimeSpan.FromSeconds(probes.StaleAfterSeconds))
        {
            return Fail($"Health data is stale ({age.TotalSeconds:0} s old): the monitor's probe loop is not running", fast.LatencyMs);
        }

        if (!fast.ServiceRunning)
        {
            return Fail(fast.Detail, fast.LatencyMs);
        }

        if (!fast.BcAnswers)
        {
            return Fail(fast.Detail, fast.LatencyMs);
        }

        if (snapshot.Deep is not { } current)
        {
            // Startup gating, also for the metrics (the endpoints additionally answer "Starting").
            return Fail("Waiting for the first deep check (authenticated request)", fast.LatencyMs);
        }

        var deepAge = now - current.At;
        if (deepAge > DeepMaxAge(probes))
        {
            // The deep loop stopped producing results (e.g. repeated exceptions): an old pass is no evidence.
            return Fail($"Deep check result is stale ({deepAge.TotalSeconds:0} s old): the deep probe loop is not completing", fast.LatencyMs);
        }

        if (snapshot.Deep is { Outcome: DeepOutcome.Fail, EverPassed: false } neverPassed)
        {
            // Startup gating: one tolerated failure is for a BC that was serving; this one never has.
            return Fail($"BC has not served a request yet: {neverPassed.Detail}", fast.LatencyMs);
        }

        if (snapshot.Deep is { Outcome: DeepOutcome.Fail } deep && deep.ConsecutiveFailures >= Math.Max(1, probes.DeepFailuresBeforeNotReady))
        {
            return Fail($"BC does not serve requests ({deep.ConsecutiveFailures} failed checks): {deep.Detail}", fast.LatencyMs);
        }

        var message = snapshot.Deep?.Outcome switch
        {
            DeepOutcome.PassUnverified => "BC answers; serving requests not verified (the monitor's account is not a BC user)",
            DeepOutcome.Fail => $"BC answers; last deep check failed: {snapshot.Deep.Detail}",
            _ => "BC answers"
        };
        return new CheckResult { Status = HealthStatus.Healthy, Message = message, LatencyMs = fast.LatencyMs, Source = "probe" };
    }

    /// <summary>Two deep intervals plus the timeout: one late or failed round is tolerated, a stopped loop is not.</summary>
    public static TimeSpan DeepMaxAge(ProbeOptions probes) =>
        TimeSpan.FromSeconds(2 * Math.Max(1, probes.DeepIntervalSeconds) + Math.Max(1, probes.DeepTimeoutSeconds));

    public static CheckResult Cpu(CapacityResult? capacity, ThresholdOptions thresholds) =>
        Resource(capacity?.CpuPercent, thresholds.Cpu);

    public static CheckResult Memory(CapacityResult? capacity, ThresholdOptions thresholds) =>
        Resource(capacity?.MemoryPercent, thresholds.Memory);

    public static CheckResult ClientSessions(CapacityResult? c, ThresholdOptions t, DateTimeOffset now, ProbeOptions p) =>
        Sessions(c, now, p, s => s.WebClient, c?.Latches.ClientOverMax ?? false, t.ClientSessions.Warning, t.ClientSessions.Max,
            "client sessions over Max");

    /// <summary>Web services are refused earlier (at the client Warning level) to keep capacity for client sessions.</summary>
    public static CheckResult ClientProtection(CapacityResult? c, ThresholdOptions t, DateTimeOffset now, ProbeOptions p)
    {
        var level = t.ClientSessions.Warning ?? t.ClientSessions.Max;
        return Sessions(c, now, p, s => s.WebClient, c?.Latches.ClientProtection ?? false, warning: null, level,
            "Protecting client session capacity");
    }

    public static CheckResult WebServiceSessions(CapacityResult? c, ThresholdOptions t, DateTimeOffset now, ProbeOptions p) =>
        Sessions(c, now, p, s => s.WebService, c?.Latches.WebServiceOverMax ?? false, t.WebServiceSessions.Warning,
            t.WebServiceSessions.Max, "web service sessions over Max");

    public static CheckResult TotalSessions(CapacityResult? c, ThresholdOptions t, DateTimeOffset now, ProbeOptions p) =>
        Sessions(c, now, p, s => s.Total, c?.Latches.TotalOverMax ?? false, t.TotalSessions.Warning, t.TotalSessions.Max,
            "total sessions over Max");

    /// <summary>
    /// Session capacity can take a node out only on fresh SQL counts: the fallback (or old counts) hits every node at
    /// the same moment.
    /// </summary>
    public static bool CapacityEnforced(CapacityResult? c, DateTimeOffset now, ProbeOptions p) =>
        c?.Sessions?.Source == "sql" && c.SqlCountsAt is { } at && now - at <= TimeSpan.FromSeconds(p.SessionCountsMaxAgeSeconds);

    /// <summary>Capacity latches for fresh SQL counts (called by the medium tier).</summary>
    public static CapacityLatches NextLatches(CapacityLatches current, SessionCounts sql, ThresholdOptions t, int marginPercent) => new(
        ProbeRules.Latch(current.ClientOverMax, sql.WebClient, t.ClientSessions.Max, marginPercent),
        ProbeRules.Latch(current.ClientProtection, sql.WebClient, t.ClientSessions.Warning ?? t.ClientSessions.Max, marginPercent),
        ProbeRules.Latch(current.WebServiceOverMax, sql.WebService, t.WebServiceSessions.Max, marginPercent),
        ProbeRules.Latch(current.TotalOverMax, sql.Total, t.TotalSessions.Max, marginPercent));

    /// <summary>/health/ready: can this node take BC traffic? BC only, no capacity.</summary>
    public static HealthResult Ready(HealthSnapshot s, DateTimeOffset now, BCInstanceOptions o) =>
        Compose(s, now, ("bc_health", Bc(s, now, o.Probes)));

    public static HealthResult Aggregate(HealthSnapshot s, DateTimeOffset now, BCInstanceOptions o) =>
        Compose(s, now,
            ("bc_health", Bc(s, now, o.Probes)),
            ("cpu", Cpu(s.Capacity, o.Thresholds)),
            ("memory", Memory(s.Capacity, o.Thresholds)));

    public static HealthResult Client(HealthSnapshot s, DateTimeOffset now, BCInstanceOptions o) =>
        Compose(s, now,
            ("bc_health", Bc(s, now, o.Probes)),
            ("cpu", Cpu(s.Capacity, o.Thresholds)),
            ("memory", Memory(s.Capacity, o.Thresholds)),
            ("client_sessions", ClientSessions(s.Capacity, o.Thresholds, now, o.Probes)));

    public static HealthResult WebServices(HealthSnapshot s, DateTimeOffset now, BCInstanceOptions o) =>
        Compose(s, now,
            ("bc_health", Bc(s, now, o.Probes)),
            ("cpu", Cpu(s.Capacity, o.Thresholds)),
            ("memory", Memory(s.Capacity, o.Thresholds)),
            ("client_protection", ClientProtection(s.Capacity, o.Thresholds, now, o.Probes)),
            ("webservice_sessions", WebServiceSessions(s.Capacity, o.Thresholds, now, o.Probes)));

    public static HealthStatus Overall(IEnumerable<CheckResult> checks)
    {
        var list = checks.ToList();
        if (list.Any(c => c.Status is HealthStatus.Unhealthy or HealthStatus.Unreachable)) return HealthStatus.Unhealthy;
        if (list.Any(c => c.Status == HealthStatus.Degraded)) return HealthStatus.Degraded;
        return HealthStatus.Healthy;
    }

    public static HealthResult Compose(HealthSnapshot s, DateTimeOffset now, params (string Name, CheckResult Check)[] checks)
    {
        var result = new HealthResult
        {
            Timestamp = now.UtcDateTime,
            DataAgeMs = s.Fast is { } f ? (long)(now - f.At).TotalMilliseconds : null
        };
        foreach (var (name, check) in checks)
        {
            result.Checks[name] = check;
        }
        result.Status = Overall(result.Checks.Values);
        return result;
    }

    private static CheckResult Resource(double? value, ResourceThreshold t)
    {
        if (value is not { } v)
        {
            return new CheckResult { Status = HealthStatus.Healthy, Message = "Not measured yet" };
        }

        // Warn only, never 503: CPU or memory pressure tends to hit all nodes at once (see docs/HEALTH_PROBES.md).
        var status = v >= t.Warning ? HealthStatus.Degraded : HealthStatus.Healthy;
        return new CheckResult
        {
            Status = status,
            Value = v,
            Warning = t.Warning,
            Max = t.Max,
            Message = v >= t.Max ? "Over Max (warning only: resource pressure does not take the node out)" : null
        };
    }

    private static CheckResult Sessions(CapacityResult? c, DateTimeOffset now, ProbeOptions p, Func<SessionCounts, int> value,
        bool latched, int? warning, int max, string overMessage)
    {
        if (c?.Sessions is not { } sessions)
        {
            return new CheckResult { Status = HealthStatus.Degraded, Message = c?.SessionError ?? "Session counts not available yet" };
        }

        var v = value(sessions);
        var enforced = CapacityEnforced(c, now, p);
        var result = new CheckResult { Value = v, Warning = warning, Max = max, Source = sessions.Source };

        if (!enforced)
        {
            // Fallback or old counts: every node falls back at the same moment, so never take nodes out on them.
            var high = v >= max || (warning is { } w0 && v >= w0);
            result.Status = high ? HealthStatus.Degraded : HealthStatus.Healthy;
            result.Message = $"Capacity not enforced: counts from {sessions.Source}" + (c.SessionError != null ? $" ({c.SessionError})" : "");
            return result;
        }

        if (latched)
        {
            result.Status = HealthStatus.Unhealthy;
            result.Message = overMessage;
        }
        else
        {
            result.Status = warning is { } w && v >= w ? HealthStatus.Degraded : HealthStatus.Healthy;
        }
        return result;
    }

    private static CheckResult Fail(string message, long? latencyMs = null) =>
        new() { Status = HealthStatus.Unhealthy, Message = message, LatencyMs = latencyMs, Source = "probe" };
}
