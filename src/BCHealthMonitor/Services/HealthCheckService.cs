using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services.Probing;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services;

public interface IHealthCheckService
{
    Task<HealthResult> CheckReadyAsync();
    Task<HealthResult> CheckClientHealthAsync();
    Task<HealthResult> CheckWebServicesHealthAsync();
    Task<HealthResult> CheckSchedulerHealthAsync();
    Task<HealthResult> CheckAggregateHealthAsync();
    Task<DetailedHealthResult> GetDetailedHealthAsync();
    bool IsStartupComplete { get; }
}

/// <summary>
/// Answers health requests from the latest background probe results (<see cref="HealthProbeEngine"/>).
/// No I/O at all: the scheduler state comes from memory (<see cref="ISchedulerControlService.GetCachedState"/>), kept
/// fresh by the medium probe tier.
/// </summary>
public class HealthCheckService : IHealthCheckService
{
    private readonly HealthMonitorOptions _options;
    private readonly IHealthSnapshotStore _store;
    private readonly ISchedulerControlService _schedulerService;
    private readonly IStartupStateService _startupState;
    private readonly IBcInstanceInfo _instance;
    private readonly TimeProvider _time;

    public HealthCheckService(
        IOptions<HealthMonitorOptions> options,
        IHealthSnapshotStore store,
        ISchedulerControlService schedulerService,
        IStartupStateService startupState,
        IBcInstanceInfo instance,
        TimeProvider time)
    {
        _options = options.Value;
        _store = store;
        _schedulerService = schedulerService;
        _startupState = startupState;
        _instance = instance;
        _time = time;
    }

    public bool IsStartupComplete => _startupState.IsStartupComplete;

    private BCInstanceOptions Bc => _options.BCInstance;

    public Task<HealthResult> CheckReadyAsync() =>
        Task.FromResult(HealthEvaluator.Ready(_store.Current, _time.GetUtcNow(), Bc));

    public Task<HealthResult> CheckClientHealthAsync() =>
        Task.FromResult(HealthEvaluator.Client(_store.Current, _time.GetUtcNow(), Bc));

    public Task<HealthResult> CheckWebServicesHealthAsync() =>
        Task.FromResult(HealthEvaluator.WebServices(_store.Current, _time.GetUtcNow(), Bc));

    public Task<HealthResult> CheckAggregateHealthAsync() =>
        Task.FromResult(HealthEvaluator.Aggregate(_store.Current, _time.GetUtcNow(), Bc));

    public Task<HealthResult> CheckSchedulerHealthAsync()
    {
        var snapshot = _store.Current;
        var now = _time.GetUtcNow();
        var state = _schedulerService.GetCachedState();

        // Unchanged 1.1.0 semantics: "healthy" when the scheduler runs outside business hours.
        var schedulerCheck = new CheckResult
        {
            Status = state.Enabled && !state.IsBusinessHours ? HealthStatus.Healthy : HealthStatus.Unhealthy,
            Message = state.Reason
        };

        return Task.FromResult(HealthEvaluator.Compose(snapshot, now,
            ("bc_health", HealthEvaluator.Bc(snapshot, now, Bc.Probes)),
            ("cpu", HealthEvaluator.Cpu(snapshot.Capacity, Bc.Thresholds)),
            ("memory", HealthEvaluator.Memory(snapshot.Capacity, Bc.Thresholds)),
            ("scheduler", schedulerCheck),
            ("total_sessions", HealthEvaluator.TotalSessions(snapshot.Capacity, Bc.Thresholds, now, Bc.Probes))));
    }

    public Task<DetailedHealthResult> GetDetailedHealthAsync()
    {
        var snapshot = _store.Current;
        var now = _time.GetUtcNow();
        var capacity = snapshot.Capacity;
        var state = _schedulerService.GetCachedState();

        var result = new DetailedHealthResult
        {
            Timestamp = now.UtcDateTime,
            DataAgeMs = snapshot.Fast is { } f ? (long)(now - f.At).TotalMilliseconds : null,
            InstanceName = Bc.Name,
            ServerName = Environment.MachineName,
            Uptime = (now.UtcDateTime - _startupState.StartTime).ToString(@"d\.hh\:mm\:ss"),
            Version = MonitorVersion,
            BcVersion = _instance.Cached?.Version?.ToString(),
            System = capacity == null ? null : new SystemDetails
            {
                CpuPercent = capacity.CpuPercent,
                MemoryPercent = capacity.MemoryPercent,
                MemoryAvailableMB = capacity.MemoryAvailableMB,
                MemoryTotalMB = capacity.MemoryTotalMB
            },
            Sessions = capacity?.Sessions is not { } s ? null : new SessionDetails
            {
                WebClient = s.WebClient,
                WebService = s.WebService,
                Background = s.Background,
                Total = s.Total,
                Source = s.Source
            },
            Scheduler = new SchedulerDetails
            {
                Enabled = state.Enabled,
                IsBusinessHours = state.IsBusinessHours,
                OverrideActive = state.OverrideActive,
                OverrideExpires = state.OverrideExpires,
                Reason = state.Reason,
                RestartPending = state.RestartPending,
                Halted = state.Halted,
                Operation = state.Operation
            }
        };

        result.Checks["bc_health"] = HealthEvaluator.Bc(snapshot, now, Bc.Probes);
        if (snapshot.Deep is { } deep)
        {
            result.Checks["bc_deep_check"] = new CheckResult
            {
                Status = deep.Outcome == DeepOutcome.Fail ? HealthStatus.Degraded : HealthStatus.Healthy,
                Message = $"{deep.Outcome}: {deep.Detail} ({(long)(now - deep.At).TotalSeconds} s ago)",
                LatencyMs = deep.LatencyMs,
                Source = "probe"
            };
        }
        result.Checks["cpu"] = HealthEvaluator.Cpu(capacity, Bc.Thresholds);
        result.Checks["memory"] = HealthEvaluator.Memory(capacity, Bc.Thresholds);
        result.Checks["client_sessions"] = HealthEvaluator.ClientSessions(capacity, Bc.Thresholds, now, Bc.Probes);
        result.Checks["webservice_sessions"] = HealthEvaluator.WebServiceSessions(capacity, Bc.Thresholds, now, Bc.Probes);
        result.Checks["total_sessions"] = HealthEvaluator.TotalSessions(capacity, Bc.Thresholds, now, Bc.Probes);
        result.Checks["scheduler"] = new CheckResult { Status = HealthStatus.Healthy, Message = state.Reason };
        result.Status = HealthEvaluator.Overall(result.Checks.Values);
        return Task.FromResult(result);
    }

    public static readonly string MonitorVersion = typeof(HealthCheckService).Assembly.GetName().Version?.ToString() ?? "unknown";
}
