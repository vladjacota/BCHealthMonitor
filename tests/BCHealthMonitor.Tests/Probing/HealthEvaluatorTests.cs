using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services.Probing;

namespace BCHealthMonitor.Tests.Probing;

public class HealthEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    private static BCInstanceOptions Options() => new()
    {
        Thresholds = new ThresholdOptions
        {
            Cpu = new() { Warning = 70, Max = 85 },
            Memory = new() { Warning = 75, Max = 90 },
            ClientSessions = new() { Warning = 100, Max = 200 },
            WebServiceSessions = new() { Warning = 56, Max = 80 },
            TotalSessions = new() { Warning = 200, Max = 250 }
        }
    };

    private static FastResult Up(double secondsAgo = 1) => new(Now.AddSeconds(-secondsAgo), true, true, 4, "BC answers (HTTP 401)");
    private static DeepResult DeepPass() => new(Now.AddSeconds(-5), DeepOutcome.Pass, 0, 10, "HTTP 200");

    private static CapacityResult Capacity(SessionCounts sessions, double cpu = 20, double mem = 50,
        CapacityLatches? latches = null, double sqlSecondsAgo = 3, string? error = null) =>
        new(Now.AddSeconds(-3), sessions, sessions.Source == "sql" ? Now.AddSeconds(-sqlSecondsAgo) : Now.AddSeconds(-600),
            error, cpu, mem, 8000, 32000, latches ?? CapacityLatches.None);

    private static SessionCounts Sql(int client, int ws = 0) => SessionCounts.FromSql(client, ws, 0);

    [Fact]
    public void AllGood_Is200Pass()
    {
        var s = new HealthSnapshot(Up(), DeepPass(), Capacity(Sql(10)));

        var client = HealthEvaluator.Client(s, Now, Options());

        Assert.Equal(HealthStatus.Healthy, client.Status);
        Assert.Equal(200, client.GetHttpStatusCode());
        Assert.Equal("pass", client.Health);
        Assert.Equal(1000, client.DataAgeMs);
    }

    [Theory]
    [InlineData(false, true)]  // service stopped
    [InlineData(true, false)]  // service running, BC does not answer on its own URL
    public void BcDown_Is503_Never504(bool serviceRunning, bool bcAnswers)
    {
        var s = new HealthSnapshot(new FastResult(Now.AddSeconds(-1), serviceRunning, bcAnswers, 3, "down"), DeepPass(), Capacity(Sql(10)));

        foreach (var result in new[] { HealthEvaluator.Ready(s, Now, Options()), HealthEvaluator.Client(s, Now, Options()), HealthEvaluator.WebServices(s, Now, Options()) })
        {
            Assert.Equal(503, result.GetHttpStatusCode());
            Assert.Equal("fail", result.Health);
        }
    }

    [Fact]
    public void StaleFastResult_NotReady()
    {
        var s = new HealthSnapshot(Up(secondsAgo: 11), DeepPass(), Capacity(Sql(10)));

        var ready = HealthEvaluator.Ready(s, Now, Options());

        Assert.Equal(503, ready.GetHttpStatusCode());
        Assert.Contains("stale", ready.Checks["bc_health"].Message);
    }

    [Fact]
    public void FreshEnough_At10Seconds_StillReady()
    {
        var s = new HealthSnapshot(Up(secondsAgo: 10), DeepPass(), null);

        Assert.Equal(200, HealthEvaluator.Ready(s, Now, Options()).GetHttpStatusCode());
    }

    [Fact]
    public void DeepFailingTwice_NotReady_OnceIsTolerated()
    {
        var once = new HealthSnapshot(Up(), new DeepResult(Now, DeepOutcome.Fail, 1, 5, "HTTP 400: license expired"), null);
        var twice = once with { Deep = once.Deep! with { ConsecutiveFailures = 2 } };

        Assert.Equal(200, HealthEvaluator.Ready(once, Now, Options()).GetHttpStatusCode());
        var notReady = HealthEvaluator.Ready(twice, Now, Options());
        Assert.Equal(503, notReady.GetHttpStatusCode());
        Assert.Contains("license expired", notReady.Checks["bc_health"].Message);
    }

    [Fact]
    public void DeepNeverPassed_FirstFailure_NotReady()
    {
        // Startup gating: seen live with an expired license (READY for ~2 s before the second failure).
        var s = new HealthSnapshot(Up(), new DeepResult(Now, DeepOutcome.Fail, 1, 5, "HTTP 400: license expired", EverPassed: false), null);

        var ready = HealthEvaluator.Ready(s, Now, Options());

        Assert.Equal(503, ready.GetHttpStatusCode());
        Assert.Contains("has not served a request yet", ready.Checks["bc_health"].Message);
    }

    [Fact]
    public void DeepUnauthorized_StillReady_WithExplanation()
    {
        var s = new HealthSnapshot(Up(), new DeepResult(Now, DeepOutcome.PassUnverified, 0, 5, "HTTP 401"), null);

        var ready = HealthEvaluator.Ready(s, Now, Options());

        Assert.Equal(200, ready.GetHttpStatusCode());
        Assert.Contains("not a BC user", ready.Checks["bc_health"].Message);
    }

    [Fact]
    public void FastPass_NoDeepResultYet_NotReady()
    {
        // Keeps the metrics consistent with startup gating (the endpoint also says "Starting").
        var ready = HealthEvaluator.Ready(new HealthSnapshot(Up(), null, null), Now, Options());

        Assert.Equal(503, ready.GetHttpStatusCode());
        Assert.Contains("first deep check", ready.Checks["bc_health"].Message);
    }

    [Fact]
    public void DeepPassOlderThanItsBudget_NotReady()
    {
        // Deep loop stopped producing results (e.g. repeated exceptions): 2 x 30 s + 5 s = 65 s budget.
        var old = new DeepResult(Now.AddSeconds(-66), DeepOutcome.Pass, 0, 10, "HTTP 200");
        var withinBudget = old with { At = Now.AddSeconds(-64) };

        Assert.Equal(503, HealthEvaluator.Ready(new HealthSnapshot(Up(), old, null), Now, Options()).GetHttpStatusCode());
        Assert.Equal(200, HealthEvaluator.Ready(new HealthSnapshot(Up(), withinBudget, null), Now, Options()).GetHttpStatusCode());
    }

    [Fact]
    public void NoProbeYet_NotReady()
    {
        Assert.Equal(503, HealthEvaluator.Ready(HealthSnapshot.Empty, Now, Options()).GetHttpStatusCode());
    }

    [Theory]
    [InlineData(99, 50)]  // CPU over Max
    [InlineData(20, 97)]  // memory over Max (seen live: 90 % memory returned 503 in 1.1.0)
    public void ResourcePressure_WarnsOnly_NeverTakesNodeOut(double cpu, double mem)
    {
        var s = new HealthSnapshot(Up(), DeepPass(), Capacity(Sql(10), cpu, mem));

        var result = HealthEvaluator.Aggregate(s, Now, Options());

        Assert.Equal(200, result.GetHttpStatusCode());
        Assert.Equal("warn", result.Health);
    }

    [Fact]
    public void ClientCapacity_Latched_On_FreshSql_Is503()
    {
        var latches = CapacityLatches.None with { ClientOverMax = true, ClientProtection = true };
        var s = new HealthSnapshot(Up(), DeepPass(), Capacity(Sql(210), latches: latches));

        Assert.Equal(503, HealthEvaluator.Client(s, Now, Options()).GetHttpStatusCode());
        Assert.Equal(503, HealthEvaluator.WebServices(s, Now, Options()).GetHttpStatusCode());
        Assert.Equal(200, HealthEvaluator.Ready(s, Now, Options()).GetHttpStatusCode()); // ready ignores capacity
    }

    [Fact]
    public void SqlUnreachable_FallbackCounts_NeverTakeNodesOut()
    {
        // During a SQL outage every node falls back to the perf counter at once, which books all sessions as client.
        var fallback = SessionCounts.FromPerfCounter(500);
        var s = new HealthSnapshot(Up(), DeepPass(),
            Capacity(fallback, latches: CapacityLatches.None with { ClientOverMax = true }, error: "SQL: connect timeout"));

        var client = HealthEvaluator.Client(s, Now, Options());

        Assert.Equal(200, client.GetHttpStatusCode());
        Assert.Contains("not enforced", client.Checks["client_sessions"].Message);
        Assert.Equal(200, HealthEvaluator.WebServices(s, Now, Options()).GetHttpStatusCode());
    }

    [Fact]
    public void OldSqlCounts_NoLongerEnforced()
    {
        var latches = CapacityLatches.None with { ClientOverMax = true };
        var s = new HealthSnapshot(Up(), DeepPass(), Capacity(Sql(210), latches: latches, sqlSecondsAgo: 61));

        Assert.Equal(200, HealthEvaluator.Client(s, Now, Options()).GetHttpStatusCode());
    }

    [Fact]
    public void NoSessionCounts_Warns_DoesNotBlock()
    {
        var s = new HealthSnapshot(Up(), DeepPass(), null);

        var client = HealthEvaluator.Client(s, Now, Options());

        Assert.Equal(200, client.GetHttpStatusCode());
        Assert.Equal("warn", client.Health);
    }

    [Fact]
    public void NextLatches_ApplyHysteresisPerThreshold()
    {
        var t = Options().Thresholds;

        var at200 = HealthEvaluator.NextLatches(CapacityLatches.None, Sql(200), t, 10);
        Assert.True(at200.ClientOverMax);
        Assert.True(at200.ClientProtection); // protection at the Warning level (100)

        var at185 = HealthEvaluator.NextLatches(at200, Sql(185), t, 10);
        Assert.True(at185.ClientOverMax);    // above 200 - 20

        var at179 = HealthEvaluator.NextLatches(at185, Sql(179), t, 10);
        Assert.False(at179.ClientOverMax);
        Assert.True(at179.ClientProtection); // still above 100 - 10
    }
}
