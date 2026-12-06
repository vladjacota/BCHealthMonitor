using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services.Probing;

/// <summary>
/// Runs the three probe tiers in independent loops (a slow deep check can never delay the fast tier) and publishes
/// the results to <see cref="IHealthSnapshotStore"/>. Health endpoints only read that snapshot.
/// </summary>
public sealed class HealthProbeEngine : BackgroundService
{
    private readonly IBcProbe _probe;
    private readonly IServiceScopeFactory _scopes;
    private readonly ISystemMetricsService _system;
    private readonly IHealthSnapshotStore _store;
    private readonly IStartupStateService _startup;
    private readonly ISchedulerControlService _scheduler;
    private readonly IDrainState _drain;
    private readonly BCInstanceOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<HealthProbeEngine> _logger;
    private readonly object _roundGate = new();
    private bool? _lastReady;
    private bool _warnedUnverified;
    /// <summary>Deep outcome last considered for logging (deep loop only).</summary>
    private (DeepOutcome Outcome, string Detail)? _lastLoggedDeep;

    public HealthProbeEngine(IBcProbe probe, IServiceScopeFactory scopes, ISystemMetricsService system, IHealthSnapshotStore store,
        IStartupStateService startup, ISchedulerControlService scheduler, IDrainState drain, IOptions<HealthMonitorOptions> options,
        TimeProvider time, ILogger<HealthProbeEngine> logger)
    {
        _drain = drain;
        _probe = probe;
        _scopes = scopes;
        _system = system;
        _store = store;
        _startup = startup;
        _scheduler = scheduler;
        _options = options.Value.BCInstance;
        _time = time;
        _logger = logger;
    }

    private ProbeOptions Probes => _options.Probes;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Health probes: fast every {Fast}s (timeout {FastTimeout} ms), medium every {Medium}s, deep every {Deep}s while passing (timeout {DeepTimeout}s), stale after {Stale}s",
            Probes.FastIntervalSeconds, Probes.FastTimeoutMs, Probes.MediumIntervalSeconds, Probes.DeepIntervalSeconds,
            Probes.DeepTimeoutSeconds, Probes.StaleAfterSeconds);

        // Until the first medium round has read the scheduler state, it is unknown (not "off").
        HealthMetrics.SchedulerEnabled.Set(-1);

        // One fast round first: the deep tier skips its (slow) request when the service is known to be down.
        try
        {
            await RunFastRoundAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "First fast probe round failed");
        }

        await Task.WhenAll(
            LoopAsync("fast", RunFastRoundAsync, () => Seconds(Probes.FastIntervalSeconds), stoppingToken),
            LoopAsync("deep", RunDeepRoundAsync,
                () => ProbeRules.NextDeepDelay(_store.Current.Deep, Seconds(Probes.DeepIntervalSeconds), Seconds(Probes.FastIntervalSeconds)),
                stoppingToken),
            LoopAsync("medium", RunMediumRoundAsync, () => Seconds(Probes.MediumIntervalSeconds), stoppingToken));
    }

    public async Task RunFastRoundAsync(CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var raw = await _probe.FastAsync(cancellationToken);
        HealthMetrics.ProbeLatency.WithLabels("fast").Observe(_time.GetElapsedTime(started).TotalSeconds);

        // A stopped service voids the deep result of its lifetime: a restarted service must prove itself again. The
        // generation moves in the same atomic update, so no deep round can see "running" with the new generation.
        _store.Update(s => s with
        {
            Fast = ProbeRules.ApplyTimeoutTolerance(raw, s.Fast, Probes.FastTimeoutsBeforeDown),
            Deep = raw.ServiceRunning ? s.Deep : null,
            ServiceGeneration = raw.ServiceRunning ? s.ServiceGeneration : s.ServiceGeneration + 1
        });
        AfterRound();
    }

    public async Task RunDeepRoundAsync(CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        // Generation and service state from one snapshot (see HealthSnapshot.ServiceGeneration).
        var before = _store.Current;
        var generation = before.ServiceGeneration;
        // No point waiting for a timeout when the fast tier already knows the service is down.
        var (outcome, latency, detail) = before.Fast is { ServiceRunning: false } fast
            ? (DeepOutcome.Fail, 0L, fast.Detail)
            : await _probe.DeepAsync(cancellationToken);
        HealthMetrics.ProbeLatency.WithLabels("deep").Observe(_time.GetElapsedTime(started).TotalSeconds);

        // Checked inside the store's lock: a stop published after our capture changed the generation (result discarded);
        // a stop published after this update clears Deep itself.
        var discarded = false;
        var snapshot = _store.Update(s =>
        {
            if (s.ServiceGeneration != generation)
            {
                discarded = true;
                return s;
            }

            var failures = outcome == DeepOutcome.Fail ? (s.Deep?.ConsecutiveFailures ?? 0) + 1 : 0;
            var everPassed = outcome != DeepOutcome.Fail || (s.Deep?.EverPassed ?? false);
            return s with { Deep = new DeepResult(_time.GetUtcNow(), outcome, failures, latency, detail, everPassed) };
        });
        if (discarded)
        {
            // The service stopped while this request was in flight: its answer belongs to the old service lifetime.
            _logger.LogDebug("Discarding deep check result from before a service stop ({Outcome})", outcome);
            return;
        }
        HealthMetrics.DeepConsecutiveFailures.Set(snapshot.Deep!.ConsecutiveFailures);

        // Change-only logging tracks what was last logged, not the snapshot: a stopped service clears Deep every fast
        // round, which would otherwise log the same warning on every deep round (~30 per minute).
        var changed = _lastLoggedDeep is not { } last || last.Outcome != outcome || last.Detail != detail && outcome == DeepOutcome.Fail;
        _lastLoggedDeep = (outcome, detail);

        if (outcome == DeepOutcome.PassUnverified && !_warnedUnverified)
        {
            _warnedUnverified = true;
            _logger.LogWarning(
                "Deep check got {Detail}: the monitor's account is not a BC user, so only 'BC answers' is verified, not 'BC serves requests' " +
                "(an expired license would not be detected). Run the monitor under an account that is a BC user to enable it.", detail);
        }
        else if (changed)
        {
            if (outcome == DeepOutcome.Fail && ProbeRules.IsTenantProblem(detail))
            {
                _logger.LogError("Deep check: {Detail}. This is a multitenant instance: set BCInstance:Probes:Tenant to a mounted tenant (currently '{Tenant}')",
                    detail, Probes.Tenant);
            }
            else
            {
                _logger.Log(outcome == DeepOutcome.Fail ? LogLevel.Warning : LogLevel.Information, "Deep check: {Outcome} ({Detail})", outcome, detail);
            }
        }

        AfterRound();
    }

    public async Task RunMediumRoundAsync(CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        SessionCounts counts;
        using (var scope = _scopes.CreateScope())
        {
            counts = await scope.ServiceProvider.GetRequiredService<ISessionDataService>().GetSessionCountsAsync();
        }
        var cpu = await _system.GetCpuUsagePercentAsync();
        var (available, total) = await _system.GetMemoryInfoAsync();
        var memory = total > 0 ? Math.Round((double)(total - available) / total * 100, 1) : 0;
        HealthMetrics.ProbeLatency.WithLabels("medium").Observe(_time.GetElapsedTime(started).TotalSeconds);

        var now = _time.GetUtcNow();
        var previousError = _store.Current.Capacity?.SessionError;
        var updated = _store.Update(s =>
        {
            var previous = s.Capacity;
            var fromSql = counts.IsValid && counts.Source == "sql";
            var latches = fromSql
                ? HealthEvaluator.NextLatches(previous?.Latches ?? CapacityLatches.None, counts, _options.Thresholds, Probes.RecoveryMarginPercent)
                : previous?.Latches ?? CapacityLatches.None;
            return s with
            {
                Capacity = new CapacityResult(
                    now,
                    counts.IsValid ? counts : previous?.Sessions,
                    fromSql ? now : previous?.SqlCountsAt,
                    fromSql ? null : counts.IsValid ? $"SQL counts unavailable, using {counts.Source}" : counts.ErrorMessage ?? "no session source available",
                    cpu, memory, available, total, latches)
            };
        });

        var error = updated.Capacity!.SessionError;
        if (error != previousError)
        {
            if (error != null)
            {
                _logger.LogWarning("Session counts: {Error}; capacity checks only warn until SQL counts are back", error);
            }
            else if (previousError != null)
            {
                _logger.LogInformation("Session counts from SQL again; capacity checks enforced");
            }
        }

        // Scheduler gauges: the state is otherwise only refreshed when someone opens the status page.
        try
        {
            var schedulerState = await _scheduler.GetStateAsync();
            HealthMetrics.SchedulerEnabled.Set((schedulerState.Effective ?? schedulerState.Configured) switch { true => 1, false => 0, null => -1 });
            HealthMetrics.SchedulerRestartPending.Set(schedulerState.RestartPending ? 1 : 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh scheduler state for the metrics");
        }

        HealthMetrics.CpuPercent.Set(cpu);
        HealthMetrics.MemoryPercent.Set(memory);
        if (counts.IsValid)
        {
            HealthMetrics.SessionsWebClient.Set(counts.WebClient);
            HealthMetrics.SessionsWebService.Set(counts.WebService);
            HealthMetrics.SessionsBackground.Set(counts.Background);
            HealthMetrics.SessionsTotal.Set(counts.Total);
        }
        AfterRound();
    }

    private void AfterRound()
    {
        // Called from three loops: serialize so READY/NOT READY transitions are logged exactly once.
        lock (_roundGate)
        {
            AfterRoundLocked();
        }
    }

    private void AfterRoundLocked()
    {
        var snapshot = _store.Current;
        var now = _time.GetUtcNow();

        if (snapshot.StartupComplete && !_startup.IsStartupComplete)
        {
            _startup.MarkStartupComplete();
            _logger.LogInformation("Startup complete: first fast and deep probe results available");
        }

        // The same decision as the endpoints (starting, draining, evaluator), so the gauges say what the LB sees.
        EndpointAnswer Answer(LbEndpoint e) => EndpointAnswer.For(e, snapshot, now, _options, _startup.IsStartupComplete, _drain.Reason);
        HealthMetrics.Status.WithLabels("ready").Set(Answer(LbEndpoint.Ready).InRotation ? 1 : 0);
        HealthMetrics.Status.WithLabels("client").Set(Answer(LbEndpoint.Client).InRotation ? 1 : 0);
        HealthMetrics.Status.WithLabels("webservices").Set(Answer(LbEndpoint.WebServices).InRotation ? 1 : 0);
        HealthMetrics.Status.WithLabels("aggregate").Set(Answer(LbEndpoint.Aggregate).InRotation ? 1 : 0);

        // Transitions of the BC readiness itself (draining is logged by the restart executor).
        var ready = HealthEvaluator.Ready(snapshot, now, _options);
        var isReady = ready.GetHttpStatusCode() == 200;
        if (snapshot.StartupComplete && _lastReady != isReady)
        {
            _lastReady = isReady;
            _logger.Log(isReady ? LogLevel.Information : LogLevel.Warning,
                "Node is now {State}: {Reason}", isReady ? "READY" : "NOT READY", ready.Checks["bc_health"].Message);
        }
    }

    private async Task LoopAsync(string tier, Func<CancellationToken, Task> round, Func<TimeSpan> nextDelay, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await round(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A failing round must not stop the loop; the staleness guard covers a loop that stops producing.
                _logger.LogError(ex, "Health probe round failed ({Tier} tier)", tier);
            }

            try
            {
                await Task.Delay(nextDelay(), _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static TimeSpan Seconds(int value) => TimeSpan.FromSeconds(Math.Max(1, value));
}
