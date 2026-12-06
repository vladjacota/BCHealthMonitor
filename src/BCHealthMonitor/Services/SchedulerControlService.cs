using System.Security.Cryptography;
using System.Text;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services;

public interface ISchedulerControlService
{
    /// <summary>Reads the settings file (cached 5 s) and the service start time (cached 60 s).</summary>
    Task<SchedulerState> GetStateAsync();

    /// <summary>
    /// No I/O: the same state from memory, with the setting last read by <see cref="GetStateAsync"/> (the medium probe
    /// tier calls it every 5 s). For the status page and /health/details.
    /// </summary>
    SchedulerState GetCachedState();

    /// <summary>
    /// Manual change. If a BC restart is needed, the first call only returns a confirmation token (with the client
    /// session count); calling again with that token starts the restart immediately.
    /// </summary>
    Task<SchedulerChangeResult> RequestChangeAsync(bool enable, TimeSpan? duration, string? confirmToken);

    /// <summary>Clears the manual override and a halt; automatic control resumes.</summary>
    Task ClearOverrideAsync();

    /// <summary>Best known scheduler value; null if unknown.</summary>
    bool? IsSchedulerEnabled { get; }

    /// <summary>A BC restart is needed to reach the desired scheduler state (from the last state read).</summary>
    bool RestartPending { get; }
}

public class SchedulerControlService : ISchedulerControlService
{
    private sealed record PendingConfirmation(string Token, bool Enable, TimeSpan? Duration, DateTimeOffset Expires);

    private readonly ILogger<SchedulerControlService> _logger;
    private readonly SchedulerControlOptions _options;
    private readonly IBcServiceControl _bc;
    private readonly ISchedulerStateStore _store;
    private readonly RestartExecutor _executor;
    private readonly IDrainState _drain;
    private readonly TimeProvider _time;
    private readonly SchedulerLoopStatus _loopStatus;
    private readonly object _pendingGate = new();
    private PendingConfirmation? _pending;
    private volatile SchedulerState? _last;

    public SchedulerControlService(
        ILogger<SchedulerControlService> logger,
        IOptions<HealthMonitorOptions> options,
        IBcServiceControl bc,
        ISchedulerStateStore store,
        RestartExecutor executor,
        IDrainState drain,
        TimeProvider time,
        SchedulerLoopStatus loopStatus)
    {
        _loopStatus = loopStatus;
        _logger = logger;
        _options = options.Value.BCInstance.SchedulerControl;
        _bc = bc;
        _store = store;
        _executor = executor;
        _drain = drain;
        _time = time;
    }

    public bool? IsSchedulerEnabled => _last is { } s ? (s.Effective ?? s.Configured) : null;
    public bool RestartPending => _last?.RestartPending ?? false;

    public async Task<SchedulerState> GetStateAsync()
    {
        var now = _time.GetUtcNow();
        var state = Compose(now, await ReadSettingCachedAsync(now));
        _last = state;
        return state;
    }

    public SchedulerState GetCachedState() =>
        Compose(_time.GetUtcNow(), Volatile.Read(ref _settingCache)?.Setting ?? new SchedulerSetting(null, null, "Not read yet"));

    private SchedulerState Compose(DateTimeOffset now, SchedulerSetting setting)
    {
        var persisted = _store.Current;
        // Sessions are not read here (status calls must stay cheap); the plan reason may therefore say "unknown".
        var plan = SchedulerPlanner.PlanAutomatic(now, _options, persisted,
            new SchedulerObservation(setting.Configured, setting.Effective, ClientSessions: null, OtherRunningNodes: null));
        var activeOverride = persisted.Override is { } o && !o.IsExpired(now) ? o : null;

        return new SchedulerState
        {
            Enabled = setting.Effective ?? setting.Configured ?? false,
            Configured = setting.Configured,
            Effective = setting.Effective,
            Desired = plan.Desired,
            RestartPending = plan.Kind != PlanKind.Nothing && setting.Configured != null,
            IsBusinessHours = _options.BusinessHours.IsBusinessHours(now.UtcDateTime),
            ControlEnabled = _options.Enabled,
            AllowRestart = _options.AllowRestart,
            OverrideActive = activeOverride != null,
            OverrideExpires = activeOverride?.ExpiresUtc?.UtcDateTime,
            OverrideType = activeOverride switch
            {
                null => null,
                { Enable: true, ExpiresUtc: null } => SchedulerOverrideType.ManualEnable,
                { Enable: true } => SchedulerOverrideType.TemporaryEnable,
                { ExpiresUtc: null } => SchedulerOverrideType.ManualDisable,
                _ => SchedulerOverrideType.TemporaryDisable
            },
            Reason = _executor.CurrentOperation
                     ?? (persisted.Halted is { } h ? $"Halted: {h}. Check BC, then clear with DELETE /scheduler/override" : null)
                     ?? (activeOverride != null ? $"Manual override ({(activeOverride.Enable ? "on" : "off")}): " : "")
                        + (_options.Enabled && _loopStatus.LastReason is { } loopReason ? loopReason : plan.Reason),
            Halted = persisted.Halted,
            Operation = _executor.CurrentOperation ?? _drain.Reason,
            RestartsLast24h = persisted.RestartsInLast24h(now),
            LastRestart = persisted.Restarts.Count > 0 ? persisted.Restarts.Max().UtcDateTime : null,
            SettingDetail = setting.Detail,
            LastChecked = now.UtcDateTime,
            LastOperationSuccess = persisted.Halted == null,
            LastError = persisted.Halted
        };
    }

    public async Task<SchedulerChangeResult> RequestChangeAsync(bool enable, TimeSpan? duration, string? confirmToken)
    {
        var now = _time.GetUtcNow();
        var onOff = enable ? "on" : "off";
        var observed = await _bc.ObserveAsync(CancellationToken.None);
        var plan = SchedulerPlanner.PlanManual(now, _options, _store.Current, observed, enable);

        switch (plan.Kind)
        {
            case PlanKind.Nothing:
                SetOverride(enable, duration, now);
                _logger.LogInformation("Scheduler override {OnOff} recorded; no BC restart needed ({Reason})", onOff, plan.Reason);
                return new(SchedulerChangeOutcome.Applied, $"Override recorded; no BC restart needed. {plan.Reason}");

            case PlanKind.Blocked:
                return new(SchedulerChangeOutcome.Rejected, plan.Reason);
        }

        if (string.IsNullOrEmpty(confirmToken))
        {
            var pending = new PendingConfirmation(
                Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                enable, duration, now.AddMinutes(Math.Max(1, _options.ConfirmationMinutes)));
            lock (_pendingGate) { _pending = pending; }

            var sessions = observed.ClientSessions?.ToString() ?? "an unknown number of";
            return new(SchedulerChangeOutcome.ConfirmationRequired,
                $"Turning the scheduler {onOff} needs a BC service restart now. {sessions} client sessions will be " +
                $"disconnected. Repeat the same request with ?confirm={pending.Token} before {pending.Expires:HH:mm:ss} UTC to restart.",
                pending.Token, pending.Expires.UtcDateTime, observed.ClientSessions);
        }

        PendingConfirmation? confirmed;
        lock (_pendingGate)
        {
            confirmed = _pending is { } p && p.Enable == enable && p.Expires > now && TokenMatches(p.Token, confirmToken) ? p : null;
            if (confirmed != null)
            {
                _pending = null;
            }
        }

        if (confirmed == null)
        {
            return new(SchedulerChangeOutcome.Rejected,
                "Invalid or expired confirmation token (or it was issued for the other action). Request a new one.");
        }

        // Record the override first so the automatic loop does not work against the manual change.
        SetOverride(enable, confirmed.Duration, now);
        _logger.LogWarning("Confirmed manual scheduler change to {OnOff}: restarting BC now", onOff);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _executor.ExecuteAsync(enable, plan.WriteNeeded, enforceSessionLimit: false, "manual", CancellationToken.None);
                _logger.LogInformation("Manual BC restart finished: {Outcome} - {Message}", result.Outcome, result.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Manual BC restart failed unexpectedly");
            }
        });

        return new(SchedulerChangeOutcome.Started,
            $"BC restart started to turn the scheduler {onOff}. Follow progress with GET /scheduler.");
    }

    private static readonly TimeSpan SettingCacheFor = TimeSpan.FromSeconds(5);
    private sealed record CachedSetting(DateTimeOffset At, SchedulerSetting Setting);

    /// <summary>One immutable object, published atomically (this singleton serves concurrent requests).</summary>
    private CachedSetting? _settingCache;

    /// <summary>Status and details pages call this often; the setting only changes with a restart or a write.</summary>
    private async Task<SchedulerSetting> ReadSettingCachedAsync(DateTimeOffset now)
    {
        if (_executor.CurrentOperation == null && Volatile.Read(ref _settingCache) is { } c && now - c.At < SettingCacheFor)
        {
            return c.Setting;
        }

        var setting = await _bc.ReadSettingAsync(CancellationToken.None);
        Volatile.Write(ref _settingCache, new CachedSetting(now, setting));
        return setting;
    }

    public Task ClearOverrideAsync()
    {
        _logger.LogInformation("Clearing scheduler override and halt state");
        _store.Update(s => s with { Override = null, Halted = null });
        return Task.CompletedTask;
    }

    private void SetOverride(bool enable, TimeSpan? duration, DateTimeOffset now) =>
        _store.Update(s => s with { Override = new PersistedOverride(enable, now, duration is { } d ? now + d : null) });

    private static bool TokenMatches(string expected, string presented) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(presented));
}
