using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace BCHealthMonitor.Tests.Scheduler;

public class RestartExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class FakeBc : IBcServiceControl
    {
        public readonly List<string> Calls = [];
        public int? Sessions = 0;
        public ControlResult WriteResult = ControlResult.Ok();
        public ControlResult RestartResult = ControlResult.Ok();
        public int RespondAfterProbes = 1; // int.MaxValue = never
        public IDrainState? Drain;
        public bool DrainingDuringRestart;
        private int _probes;

        public Task<SchedulerSetting> ReadSettingAsync(CancellationToken ct) => Task.FromResult(new SchedulerSetting(true, true, "fake"));
        public Task<SchedulerObservation> ObserveAsync(CancellationToken ct) =>
            Task.FromResult(new SchedulerObservation(true, true, Sessions, 0));
        public Task<int?> GetClientSessionsAsync(CancellationToken ct) { Calls.Add("sessions"); return Task.FromResult(Sessions); }
        public Task<ControlResult> WriteSchedulerSettingAsync(bool value, CancellationToken ct) { Calls.Add($"write:{value}"); return Task.FromResult(WriteResult); }
        public Task<ControlResult> RestartServiceAsync(CancellationToken ct)
        {
            Calls.Add("restart");
            DrainingDuringRestart = Drain?.IsDraining ?? false;
            return Task.FromResult(RestartResult);
        }
        public Task<bool> IsRespondingAsync(CancellationToken ct) { _probes++; return Task.FromResult(_probes >= RespondAfterProbes); }
    }

    private static (RestartExecutor Executor, FakeBc Bc, SchedulerStateStore Store, DrainState Drain) Create(
        Action<SchedulerControlOptions>? configure = null, FakeBc? bc = null, SchedulerStateStore? store = null)
    {
        var options = new HealthMonitorOptions();
        var sc = options.BCInstance.SchedulerControl;
        sc.DrainSeconds = 0;
        sc.RestartTimeoutSeconds = 600;
        configure?.Invoke(sc);
        bc ??= new FakeBc();
        var drain = new DrainState();
        bc.Drain = drain;
        store ??= new SchedulerStateStore((string?)null, NullLogger<SchedulerStateStore>.Instance);
        // Every clock read moves 30 s on, so "wait until BC answers" reaches its deadline without real waiting.
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 5, 45, 0, TimeSpan.Zero)) { AutoAdvanceAmount = TimeSpan.FromSeconds(30) };
        var executor = new RestartExecutor(bc, store, drain, time, Options.Create(options), NullLogger<RestartExecutor>.Instance)
        {
            PollInterval = TimeSpan.Zero
        };
        return (executor, bc, store, drain);
    }

    [Fact]
    public async Task HappyPath_DrainsWritesRestartsAndUndrains()
    {
        var (executor, bc, store, drain) = Create();

        var result = await executor.ExecuteAsync(false, write: true, enforceSessionLimit: true, "test", Ct);

        Assert.Equal(RestartOutcome.Succeeded, result.Outcome);
        Assert.Equal(["sessions", "write:False", "restart"], bc.Calls);
        Assert.True(bc.DrainingDuringRestart);
        Assert.False(drain.IsDraining);
        Assert.Null(store.Current.InProgress);
        Assert.Single(store.Current.Restarts);
        Assert.Null(store.Current.Halted);
    }

    [Fact]
    public async Task SessionsDoNotDrain_AbortsWithoutWriting()
    {
        var (executor, bc, store, drain) = Create(bc: new FakeBc { Sessions = 2 });

        var result = await executor.ExecuteAsync(false, write: true, enforceSessionLimit: true, "test", Ct);

        Assert.Equal(RestartOutcome.AbortedSessions, result.Outcome);
        Assert.DoesNotContain(bc.Calls, c => c.StartsWith("write") || c == "restart");
        Assert.False(drain.IsDraining);
        Assert.Null(store.Current.InProgress);
        Assert.Null(store.Current.Halted);
    }

    [Fact]
    public async Task ManualRestart_DoesNotCheckSessions()
    {
        var (executor, bc, _, _) = Create(bc: new FakeBc { Sessions = 40 });

        var result = await executor.ExecuteAsync(true, write: true, enforceSessionLimit: false, "manual", Ct);

        Assert.Equal(RestartOutcome.Succeeded, result.Outcome);
        Assert.Equal(["write:True", "restart"], bc.Calls);
    }

    [Fact]
    public async Task WriteAccessDenied_HaltsWithoutRestart()
    {
        var (executor, bc, store, drain) = Create(bc: new FakeBc { WriteResult = ControlResult.Fail("access denied", accessDenied: true) });

        var result = await executor.ExecuteAsync(false, write: true, enforceSessionLimit: true, "test", Ct);

        Assert.Equal(RestartOutcome.Failed, result.Outcome);
        Assert.DoesNotContain("restart", bc.Calls);
        Assert.Contains("access denied", store.Current.Halted);
        Assert.False(drain.IsDraining);
    }

    [Fact]
    public async Task BcNeverComesBack_HaltsAfterTimeout()
    {
        var (executor, _, store, drain) = Create(bc: new FakeBc { RespondAfterProbes = int.MaxValue });

        var result = await executor.ExecuteAsync(false, write: true, enforceSessionLimit: true, "test", Ct);

        Assert.Equal(RestartOutcome.Failed, result.Outcome);
        Assert.Contains("did not answer", store.Current.Halted);
        Assert.Null(store.Current.InProgress);
        Assert.False(drain.IsDraining);
    }

    [Fact]
    public async Task RestartFails_Halts()
    {
        var (executor, _, store, _) = Create(bc: new FakeBc { RestartResult = ControlResult.Fail("service did not stop") });

        var result = await executor.ExecuteAsync(false, write: false, enforceSessionLimit: false, "test", Ct);

        Assert.Equal(RestartOutcome.Failed, result.Outcome);
        Assert.Contains("service did not stop", store.Current.Halted);
    }

    [Fact]
    public async Task SecondConcurrentRestart_IsRejected()
    {
        var bc = new SlowBc();
        var slowExecutor = CreateWith(bc);

        var first = slowExecutor.ExecuteAsync(false, false, false, "first", Ct);
        await bc.RestartStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var second = await slowExecutor.ExecuteAsync(false, false, false, "second", Ct);
        bc.Release.SetResult();
        await first;

        Assert.Equal(RestartOutcome.Busy, second.Outcome);
    }

    [Fact]
    public void MonitorRestartedMidOperation_HaltsAndNeverRedoes()
    {
        var store = new SchedulerStateStore((string?)null, NullLogger<SchedulerStateStore>.Instance);
        store.Update(s => s with { InProgress = new RestartInProgress(DateTimeOffset.UtcNow, false, "auto") });
        var (executor, bc, _, _) = Create(store: store);

        executor.RecoverAfterMonitorRestart();

        Assert.Null(store.Current.InProgress);
        Assert.Contains("monitor restarted", store.Current.Halted);
        Assert.Empty(bc.Calls);
    }

    [Fact]
    public void StateStore_PersistsAcrossInstances_AndCorruptFileStartsHalted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bchm-state-{Guid.NewGuid():N}.json");
        try
        {
            var first = new SchedulerStateStore(path, NullLogger<SchedulerStateStore>.Instance);
            first.Update(s => s with { Override = new PersistedOverride(true, DateTimeOffset.UtcNow, null) });

            var second = new SchedulerStateStore(path, NullLogger<SchedulerStateStore>.Instance);
            Assert.True(second.Current.Override!.Enable);

            File.WriteAllText(path, "{ not json");
            var third = new SchedulerStateStore(path, NullLogger<SchedulerStateStore>.Instance);
            Assert.NotNull(third.Current.Halted);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class SlowBc : IBcServiceControl
    {
        public readonly TaskCompletionSource RestartStarted = new();
        public readonly TaskCompletionSource Release = new();
        public Task<SchedulerSetting> ReadSettingAsync(CancellationToken ct) => Task.FromResult(new SchedulerSetting(true, true, "fake"));
        public Task<SchedulerObservation> ObserveAsync(CancellationToken ct) => Task.FromResult(new SchedulerObservation(true, true, 0, 0));
        public Task<int?> GetClientSessionsAsync(CancellationToken ct) => Task.FromResult<int?>(0);
        public Task<ControlResult> WriteSchedulerSettingAsync(bool value, CancellationToken ct) => Task.FromResult(ControlResult.Ok());
        public async Task<ControlResult> RestartServiceAsync(CancellationToken ct)
        {
            RestartStarted.SetResult();
            await Release.Task;
            return ControlResult.Ok();
        }
        public Task<bool> IsRespondingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private static RestartExecutor CreateWith(IBcServiceControl bc)
    {
        var options = new HealthMonitorOptions();
        options.BCInstance.SchedulerControl.DrainSeconds = 0;
        return new RestartExecutor(bc, new SchedulerStateStore((string?)null, NullLogger<SchedulerStateStore>.Instance),
            new DrainState(), TimeProvider.System, Options.Create(options), NullLogger<RestartExecutor>.Instance);
    }
}
