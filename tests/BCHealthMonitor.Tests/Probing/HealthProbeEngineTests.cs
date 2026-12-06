using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Tests.Probing;

public class HealthProbeEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class FakeProbe : IBcProbe
    {
        public int FastCalls;
        public FastResult? NextFast;
        public Queue<DeepOutcome> DeepOutcomes = new();
        public TaskCompletionSource? BlockDeep;

        public Task<FastResult> FastAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref FastCalls);
            return Task.FromResult(NextFast ?? new FastResult(DateTimeOffset.UtcNow, true, true, 3, "BC answers (HTTP 401)"));
        }

        public async Task<(DeepOutcome Outcome, long LatencyMs, string Detail)> DeepAsync(CancellationToken ct)
        {
            if (BlockDeep is { } block)
            {
                await block.Task.WaitAsync(ct);
            }
            var outcome = DeepOutcomes.Count > 0 ? DeepOutcomes.Dequeue() : DeepOutcome.Pass;
            return (outcome, 5, outcome == DeepOutcome.Fail ? "HTTP 400: Your program license has expired." : "HTTP 200");
        }
    }

    private sealed class FakeSessions : ISessionDataService
    {
        public SessionCounts Next = SessionCounts.FromSql(10, 2, 1);
        public Task<SessionCounts> GetSessionCountsAsync() => Task.FromResult(Next);
        public Task<int?> CountOtherRunningNodesAsync() => Task.FromResult<int?>(0);
    }

    private sealed class FakeSystem : ISystemMetricsService
    {
        public Task<double> GetCpuUsagePercentAsync() => Task.FromResult(20.0);
        public Task<double> GetMemoryUsagePercentAsync() => Task.FromResult(50.0);
        public Task<(long AvailableMB, long TotalMB)> GetMemoryInfoAsync() => Task.FromResult((16000L, 32000L));
    }

    private sealed class FakeScheduler : ISchedulerControlService
    {
        public int StateReads;
        public bool? IsSchedulerEnabled => true;
        public bool RestartPending => false;
        public SchedulerState GetCachedState() => new() { Configured = true, Effective = true };
        public Task<SchedulerState> GetStateAsync()
        {
            Interlocked.Increment(ref StateReads);
            return Task.FromResult(new SchedulerState { Configured = true, Effective = true });
        }
        public Task<SchedulerChangeResult> RequestChangeAsync(bool enable, TimeSpan? duration, string? confirmToken) => throw new NotSupportedException();
        public Task ClearOverrideAsync() => Task.CompletedTask;
    }

    private static FakeScheduler LastScheduler = new();

    /// <summary>Runs a hook just before an update reaches the real store: forces a specific interleaving of the tiers.</summary>
    private sealed class HookStore(HealthSnapshotStore inner) : IHealthSnapshotStore
    {
        public Func<Task>? BeforeNextUpdate;
        public HealthSnapshot Current => inner.Current;
        public HealthSnapshot Update(Func<HealthSnapshot, HealthSnapshot> change)
        {
            if (Interlocked.Exchange(ref BeforeNextUpdate, null) is { } hook)
            {
                hook().GetAwaiter().GetResult();
            }
            return inner.Update(change);
        }
    }

    private sealed class ListLogger : ILogger<HealthProbeEngine>
    {
        public readonly List<(LogLevel Level, string Message)> Entries = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static (HealthProbeEngine Engine, FakeProbe Probe, FakeSessions Sessions, HealthSnapshotStore Store, StartupStateService Startup) Create(
        Action<ProbeOptions>? configure = null, Func<HealthSnapshotStore, IHealthSnapshotStore>? wrapStore = null,
        ILogger<HealthProbeEngine>? logger = null)
    {
        var options = new HealthMonitorOptions();
        options.BCInstance.Thresholds.ClientSessions = new SessionThresholdOptions { Warning = 100, Max = 200 };
        configure?.Invoke(options.BCInstance.Probes);
        var probe = new FakeProbe();
        var sessions = new FakeSessions();
        var services = new ServiceCollection().AddScoped<ISessionDataService>(_ => sessions).BuildServiceProvider();
        var store = new HealthSnapshotStore();
        var startup = new StartupStateService();
        var scheduler = new FakeScheduler();
        LastScheduler = scheduler;
        var engine = new HealthProbeEngine(probe, services.GetRequiredService<IServiceScopeFactory>(), new FakeSystem(),
            wrapStore?.Invoke(store) ?? store, startup, scheduler, new DrainState(), Options.Create(options), TimeProvider.System,
            logger ?? NullLogger<HealthProbeEngine>.Instance);
        return (engine, probe, sessions, store, startup);
    }

    [Fact]
    public async Task DeepFailures_AreCounted_AndResetByAPass()
    {
        var (engine, probe, _, store, _) = Create();
        probe.DeepOutcomes = new Queue<DeepOutcome>([DeepOutcome.Fail, DeepOutcome.Fail, DeepOutcome.Pass]);

        await engine.RunDeepRoundAsync(Ct);
        Assert.Equal(1, store.Current.Deep!.ConsecutiveFailures);
        await engine.RunDeepRoundAsync(Ct);
        Assert.Equal(2, store.Current.Deep!.ConsecutiveFailures);
        Assert.Contains("license has expired", store.Current.Deep.Detail);
        await engine.RunDeepRoundAsync(Ct);
        Assert.Equal(0, store.Current.Deep!.ConsecutiveFailures);
    }

    [Fact]
    public async Task Deep_SkippedAndFailed_WhenServiceIsKnownDown()
    {
        var (engine, probe, _, store, startup) = Create();
        probe.NextFast = new FastResult(DateTimeOffset.UtcNow, false, false, 0, "Service MicrosoftDynamicsNavServer$BC170 is Stopped");
        probe.BlockDeep = new TaskCompletionSource(); // would hang if called

        await engine.RunFastRoundAsync(Ct);
        await engine.RunDeepRoundAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(DeepOutcome.Fail, store.Current.Deep!.Outcome);
        Assert.Contains("Stopped", store.Current.Deep.Detail);
        Assert.True(startup.IsStartupComplete); // a stopped instance doesn't delay startup
    }

    [Fact]
    public async Task ServiceStop_ClearsTheDeepPass_ARestartedServiceMustPassAgain()
    {
        var (engine, probe, _, store, _) = Create();
        await engine.RunFastRoundAsync(Ct);
        await engine.RunDeepRoundAsync(Ct);
        Assert.Equal(DeepOutcome.Pass, store.Current.Deep!.Outcome);

        probe.NextFast = new FastResult(DateTimeOffset.UtcNow, false, false, 0, "Service is Stopped");
        await engine.RunFastRoundAsync(Ct);
        Assert.Null(store.Current.Deep);

        probe.NextFast = null; // restarted; BC answers anonymously (401) but no deep pass yet
        await engine.RunFastRoundAsync(Ct);
        var ready = HealthEvaluator.Ready(store.Current, DateTimeOffset.UtcNow, new BCInstanceOptions());
        Assert.Equal(503, ready.GetHttpStatusCode());
    }

    [Fact]
    public async Task DeepResultInFlightAcrossAStop_IsDiscarded()
    {
        var (engine, probe, _, store, _) = Create();
        await engine.RunFastRoundAsync(Ct);
        probe.BlockDeep = new TaskCompletionSource();

        var deep = engine.RunDeepRoundAsync(Ct);                          // request sent to the old service
        probe.NextFast = new FastResult(DateTimeOffset.UtcNow, false, false, 0, "Service is Stopped");
        await engine.RunFastRoundAsync(Ct);                               // service stops meanwhile
        probe.BlockDeep.SetResult();                                      // old request completes late with a pass
        await deep;

        Assert.Null(store.Current.Deep);
    }

    [Fact]
    public async Task StopBetweenGenerationCheckAndPublish_DoesNotRepublishTheOldPass()
    {
        // Copilot review on PR #9: the stop lands after the generation check but before the deep result is stored.
        HookStore? hooked = null;
        var (engine, probe, _, store, _) = Create(wrapStore: s => hooked = new HookStore(s));
        await engine.RunFastRoundAsync(Ct);

        hooked!.BeforeNextUpdate = () =>
        {
            probe.NextFast = new FastResult(DateTimeOffset.UtcNow, false, false, 0, "Service is Stopped");
            return engine.RunFastRoundAsync(Ct);
        };
        await engine.RunDeepRoundAsync(Ct);

        Assert.False(store.Current.Fast!.ServiceRunning);
        Assert.Null(store.Current.Deep);
    }

    [Fact]
    public async Task DeepRoundStartingDuringStopInvalidation_CannotRepublishAnOldPass()
    {
        // Copilot review on PR #9 (3rd): a deep round starts after the stop was detected but before the stopped
        // snapshot is published, so it still sees "running"; its request completes after the invalidation.
        HookStore? hooked = null;
        var (engine, probe, _, store, _) = Create(wrapStore: s => hooked = new HookStore(s));
        await engine.RunFastRoundAsync(Ct);
        await engine.RunDeepRoundAsync(Ct);
        Assert.Equal(DeepOutcome.Pass, store.Current.Deep!.Outcome);

        probe.BlockDeep = new TaskCompletionSource();
        Task? deep = null;
        hooked!.BeforeNextUpdate = () =>
        {
            deep = engine.RunDeepRoundAsync(Ct); // captures state, then waits in its request
            return Task.CompletedTask;
        };
        probe.NextFast = new FastResult(DateTimeOffset.UtcNow, false, false, 0, "Service is Stopped");
        await engine.RunFastRoundAsync(Ct);     // the stop is published
        probe.BlockDeep.SetResult();            // the old request answers late with a pass
        await deep!;

        Assert.Null(store.Current.Deep);
        probe.NextFast = null;                  // restarted: anonymous 401 only
        await engine.RunFastRoundAsync(Ct);
        Assert.Equal(503, HealthEvaluator.Ready(store.Current, DateTimeOffset.UtcNow, new BCInstanceOptions()).GetHttpStatusCode());
    }

    [Fact]
    public async Task StableDowntime_LogsTheStoppedServiceOnce()
    {
        // Copilot review on PR #9: each stopped fast round clears Deep, which made every deep round log again.
        var logger = new ListLogger();
        var (engine, probe, _, _, _) = Create(logger: logger);
        probe.NextFast = new FastResult(DateTimeOffset.UtcNow, false, false, 0, "Service is Stopped");

        for (var i = 0; i < 5; i++)
        {
            await engine.RunFastRoundAsync(Ct);
            await engine.RunDeepRoundAsync(Ct);
        }

        Assert.Single(logger.Entries, e => e.Message.StartsWith("Deep check"));
    }

    [Fact]
    public async Task Medium_RefreshesSchedulerState_ForTheGauges()
    {
        var (engine, _, _, _, _) = Create();

        await engine.RunMediumRoundAsync(Ct);

        Assert.Equal(1, LastScheduler.StateReads);
    }

    [Fact]
    public async Task Startup_CompletesAfterFirstFastAndDeepResult()
    {
        var (engine, _, _, _, startup) = Create();

        await engine.RunFastRoundAsync(Ct);
        Assert.False(startup.IsStartupComplete);
        await engine.RunDeepRoundAsync(Ct);
        Assert.True(startup.IsStartupComplete);
    }

    [Fact]
    public async Task Medium_SqlCounts_MoveLatches_FallbackKeepsThemAndLastSqlTime()
    {
        var (engine, _, sessions, store, _) = Create();

        sessions.Next = SessionCounts.FromSql(210, 0, 0);
        await engine.RunMediumRoundAsync(Ct);
        var afterSql = store.Current.Capacity!;
        Assert.True(afterSql.Latches.ClientOverMax);
        Assert.NotNull(afterSql.SqlCountsAt);
        Assert.Null(afterSql.SessionError);

        // SQL down: the perf-counter fallback must not move the latches or refresh the SQL timestamp.
        sessions.Next = SessionCounts.FromPerfCounter(5);
        await engine.RunMediumRoundAsync(Ct);
        var afterFallback = store.Current.Capacity!;
        Assert.True(afterFallback.Latches.ClientOverMax);
        Assert.Equal(afterSql.SqlCountsAt, afterFallback.SqlCountsAt);
        Assert.Equal("perfcounter", afterFallback.Sessions!.Source);
        Assert.Contains("SQL counts unavailable", afterFallback.SessionError);
    }

    [Fact]
    public async Task Medium_NoSourceAtAll_KeepsLastGoodCounts()
    {
        var (engine, _, sessions, store, _) = Create();
        await engine.RunMediumRoundAsync(Ct);

        sessions.Next = SessionCounts.Empty("none", "All session data sources failed");
        await engine.RunMediumRoundAsync(Ct);

        Assert.Equal(10, store.Current.Capacity!.Sessions!.WebClient);
        Assert.Equal("All session data sources failed", store.Current.Capacity.SessionError);
    }

    [Fact]
    public async Task Tiers_AreIndependent_AHangingDeepCheckDoesNotStopTheFastTier()
    {
        var (engine, probe, _, store, _) = Create(p => { p.FastIntervalSeconds = 1; p.MediumIntervalSeconds = 60; });
        probe.BlockDeep = new TaskCompletionSource();

        await engine.StartAsync(Ct);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
            Assert.True(probe.FastCalls >= 2, $"fast rounds: {probe.FastCalls}");
            Assert.Null(store.Current.Deep); // still hanging
            Assert.NotNull(store.Current.Fast);
        }
        finally
        {
            probe.BlockDeep.TrySetResult();
            await engine.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RestartExecutorCheck_ProbesDirectly_NeverTrustsTheSnapshot()
    {
        // A pass from before a restart sits in the snapshot store; BC itself is still down.
        var store = new HealthSnapshotStore();
        store.Update(_ => new HealthSnapshot(
            new FastResult(DateTimeOffset.UtcNow, true, true, 3, "old pass"),
            new DeepResult(DateTimeOffset.UtcNow, DeepOutcome.Pass, 0, 5, "old pass"), null));
        var probe = new FakeProbe { NextFast = new FastResult(DateTimeOffset.UtcNow, true, false, 3, "HTTP 503 from http.sys") };
        var control = new BcServiceControl(Options.Create(new HealthMonitorOptions()), null!, null!, probe, null!,
            NullLogger<BcServiceControl>.Instance);

        Assert.False(await control.IsRespondingAsync(Ct));

        probe.NextFast = null;                                 // BC answers again...
        probe.DeepOutcomes.Enqueue(DeepOutcome.Fail);          // ...but cannot serve requests yet
        Assert.False(await control.IsRespondingAsync(Ct));

        Assert.True(await control.IsRespondingAsync(Ct));      // fresh pass
    }
}
