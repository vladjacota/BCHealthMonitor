using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services.Probing;

namespace BCHealthMonitor.Tests;

public class CapacityEnforcedTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly ProbeOptions Probes = new();

    private static CapacityResult Capacity(SessionCounts sessions, DateTimeOffset? sqlAt) =>
        new(Now, sessions, sqlAt, null, 20, 50, 8000, 32000, CapacityLatches.None);

    [Fact]
    public void OnlyFreshSqlCounts_AreEnforced()
    {
        Assert.True(HealthEvaluator.CapacityEnforced(Capacity(SessionCounts.FromSql(1, 1, 1), Now), Now, Probes));
        Assert.False(HealthEvaluator.CapacityEnforced(
            Capacity(SessionCounts.FromSql(1, 1, 1), Now.AddSeconds(-Probes.SessionCountsMaxAgeSeconds - 1)), Now, Probes));
        Assert.False(HealthEvaluator.CapacityEnforced(Capacity(SessionCounts.FromSql(1, 1, 1), null), Now, Probes));
        Assert.False(HealthEvaluator.CapacityEnforced(Capacity(SessionCounts.FromPerfCounter(3), Now), Now, Probes));
        Assert.False(HealthEvaluator.CapacityEnforced(null, Now, Probes));
    }
}
