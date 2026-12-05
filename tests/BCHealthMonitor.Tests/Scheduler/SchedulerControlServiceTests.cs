using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace BCHealthMonitor.Tests.Scheduler;

public class SchedulerControlServiceTests
{
    private sealed class Bc : IBcServiceControl
    {
        public bool Configured;
        public bool? Effective; // null = same as Configured
        public int Sessions = 7;
        public readonly List<string> Calls = [];
        public readonly TaskCompletionSource Restarted = new();
        public Task<SchedulerSetting> ReadSettingAsync(CancellationToken ct) => Task.FromResult(new SchedulerSetting(Configured, Effective ?? Configured, "fake"));
        public Task<SchedulerObservation> ObserveAsync(CancellationToken ct) => Task.FromResult(new SchedulerObservation(Configured, Effective ?? Configured, Sessions, 0));
        public Task<int?> GetClientSessionsAsync(CancellationToken ct) => Task.FromResult<int?>(Sessions);
        public Task<ControlResult> WriteSchedulerSettingAsync(bool value, CancellationToken ct) { Calls.Add($"write:{value}"); Configured = value; return Task.FromResult(ControlResult.Ok()); }
        public Task<ControlResult> RestartServiceAsync(CancellationToken ct) { Calls.Add("restart"); Restarted.TrySetResult(); return Task.FromResult(ControlResult.Ok()); }
        public Task<bool> IsRespondingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private static (SchedulerControlService Service, Bc Bc, SchedulerStateStore Store, FakeTimeProvider Time) Create(bool allowRestart = true)
    {
        var options = new HealthMonitorOptions();
        options.BCInstance.SchedulerControl.AllowRestart = allowRestart;
        options.BCInstance.SchedulerControl.DrainSeconds = 0;
        var bc = new Bc();
        var store = new SchedulerStateStore((string?)null, NullLogger<SchedulerStateStore>.Instance);
        var drain = new DrainState();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var executor = new RestartExecutor(bc, store, drain, time, Options.Create(options), NullLogger<RestartExecutor>.Instance) { PollInterval = TimeSpan.Zero };
        var service = new SchedulerControlService(NullLogger<SchedulerControlService>.Instance, Options.Create(options), bc, store, executor, drain, time, new SchedulerLoopStatus());
        return (service, bc, store, time);
    }

    [Fact]
    public async Task FirstRequest_OnlyAsksForConfirmation_AndChangesNothing()
    {
        var (service, bc, store, _) = Create();

        var result = await service.RequestChangeAsync(true, null, null);

        Assert.Equal(SchedulerChangeOutcome.ConfirmationRequired, result.Outcome);
        Assert.NotNull(result.ConfirmToken);
        Assert.Equal(7, result.ClientSessions);
        Assert.Contains("restart", result.Message);
        Assert.Empty(bc.Calls);
        Assert.Null(store.Current.Override);
    }

    [Fact]
    public async Task ConfirmedRequest_RestartsImmediately()
    {
        var (service, bc, store, _) = Create();
        var ask = await service.RequestChangeAsync(true, TimeSpan.FromHours(2), null);

        var result = await service.RequestChangeAsync(true, TimeSpan.FromHours(2), ask.ConfirmToken);
        await bc.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(SchedulerChangeOutcome.Started, result.Outcome);
        Assert.Equal(["write:True", "restart"], bc.Calls); // sessions (7) were not a reason to wait
        Assert.True(store.Current.Override!.Enable);
        Assert.NotNull(store.Current.Override.ExpiresUtc);
    }

    [Fact]
    public async Task WrongOrExpiredOrMismatchedToken_IsRejected()
    {
        var (service, bc, _, time) = Create();
        bc.Effective = true; // configured off but running on: both directions need a restart

        var ask = await service.RequestChangeAsync(true, null, null);
        Assert.Equal(SchedulerChangeOutcome.Rejected, (await service.RequestChangeAsync(true, null, "not-the-token")).Outcome);
        Assert.Equal(SchedulerChangeOutcome.Rejected, (await service.RequestChangeAsync(false, null, ask.ConfirmToken)).Outcome);

        var again = await service.RequestChangeAsync(true, null, null);
        time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(SchedulerChangeOutcome.Rejected, (await service.RequestChangeAsync(true, null, again.ConfirmToken)).Outcome);

        Assert.Empty(bc.Calls);
    }

    [Fact]
    public async Task TokenIsSingleUse()
    {
        var (service, bc, _, _) = Create();
        var ask = await service.RequestChangeAsync(true, null, null);
        await service.RequestChangeAsync(true, null, ask.ConfirmToken);
        await bc.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        bc.Configured = false; // pretend it needs a restart again
        var reuse = await service.RequestChangeAsync(true, null, ask.ConfirmToken);

        Assert.Equal(SchedulerChangeOutcome.Rejected, reuse.Outcome);
    }

    [Fact]
    public async Task NoRestartNeeded_RecordsOverrideOnly()
    {
        var (service, bc, store, _) = Create();
        bc.Configured = true;

        var result = await service.RequestChangeAsync(true, null, null);

        Assert.Equal(SchedulerChangeOutcome.Applied, result.Outcome);
        Assert.Empty(bc.Calls);
        Assert.True(store.Current.Override!.Enable);
    }

    [Fact]
    public async Task AllowRestartOff_Rejected()
    {
        var (service, bc, _, _) = Create(allowRestart: false);

        var result = await service.RequestChangeAsync(true, null, null);

        Assert.Equal(SchedulerChangeOutcome.Rejected, result.Outcome);
        Assert.Contains("AllowRestart", result.Message);
        Assert.Empty(bc.Calls);
    }

    [Fact]
    public async Task ClearOverride_AlsoClearsHalt()
    {
        var (service, _, store, _) = Create();
        store.Update(s => s with { Halted = "BC did not come back", Override = new PersistedOverride(true, DateTimeOffset.UtcNow, null) });

        await service.ClearOverrideAsync();

        Assert.Null(store.Current.Halted);
        Assert.Null(store.Current.Override);
    }

    [Fact]
    public async Task Halt_IsVisibleEvenWhenInSync()
    {
        var (service, _, store, _) = Create(); // in sync: business hours, configured off
        store.Update(s => s with { Halted = "BC did not answer within 600s" });

        var state = await service.GetStateAsync();

        Assert.Equal("BC did not answer within 600s", state.Halted);
        Assert.StartsWith("Halted:", state.Reason);
    }

    [Fact]
    public async Task State_ReportsConfiguredEffectiveAndPending()
    {
        var (service, _, _, _) = Create(); // Monday 12:00 local: business hours, desired off; configured off

        var state = await service.GetStateAsync();

        Assert.False(state.Configured);
        Assert.False(state.Desired);
        Assert.False(state.RestartPending);
        Assert.True(state.IsBusinessHours);
        Assert.False(service.IsSchedulerEnabled);
    }
}
