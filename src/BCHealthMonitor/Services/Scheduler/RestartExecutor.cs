using BCHealthMonitor.Configuration;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services.Scheduler;

public enum RestartOutcome { Succeeded, AbortedSessions, Failed, Busy }

public sealed record RestartResult(RestartOutcome Outcome, string Message);

/// <summary>
/// Runs one BC restart in the agreed order: drain -> (check sessions) -> write setting -> restart -> wait until BC
/// answers -> undrain. Only one at a time. Any failure halts automatic control until a person clears it.
/// </summary>
public sealed class RestartExecutor
{
    private readonly IBcServiceControl _bc;
    private readonly ISchedulerStateStore _store;
    private readonly IDrainState _drain;
    private readonly TimeProvider _time;
    private readonly SchedulerControlOptions _options;
    private readonly ILogger<RestartExecutor> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Delay between "is BC answering?" probes. Settable for tests.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    public RestartExecutor(IBcServiceControl bc, ISchedulerStateStore store, IDrainState drain, TimeProvider time,
        IOptions<HealthMonitorOptions> options, ILogger<RestartExecutor> logger)
    {
        _bc = bc;
        _store = store;
        _drain = drain;
        _time = time;
        _options = options.Value.BCInstance.SchedulerControl;
        _logger = logger;
    }

    public string? CurrentOperation { get; private set; }

    /// <summary>
    /// Called once at startup: a restart record left behind means the monitor stopped mid-restart. Never redo it;
    /// halt so a person checks BC.
    /// </summary>
    public void RecoverAfterMonitorRestart()
    {
        if (_store.Current.InProgress is { } p)
        {
            _logger.LogError("Monitor restarted while a BC restart (started {Started}, {Trigger}) was in progress; halting automatic control",
                p.StartedUtc, p.Trigger);
            _store.Update(s => s with
            {
                InProgress = null,
                Halted = $"monitor restarted during a BC restart started {p.StartedUtc:u}"
            });
        }
    }

    public async Task<RestartResult> ExecuteAsync(bool value, bool write, bool enforceSessionLimit, string trigger,
        CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return new(RestartOutcome.Busy, "Another BC restart is already in progress");
        }

        var onOff = value ? "on" : "off";
        try
        {
            CurrentOperation = $"Turning scheduler {onOff} ({trigger})";
            _logger.LogWarning("BC restart started: scheduler {OnOff}, write={Write}, trigger={Trigger}", onOff, write, trigger);
            _store.Update(s => s with { InProgress = new RestartInProgress(_time.GetUtcNow(), value, trigger) });

            _drain.Start($"BC restart: turning scheduler {onOff}");
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _options.DrainSeconds)), cancellationToken);

            if (enforceSessionLimit)
            {
                var sessions = await _bc.GetClientSessionsAsync(cancellationToken);
                if (sessions is null || sessions > _options.MaxClientSessionsForRestart)
                {
                    // Abort without writing: a written-but-unapplied value would take effect at a random later restart.
                    _logger.LogInformation("BC restart aborted: {Sessions} client sessions after draining", sessions?.ToString() ?? "unknown");
                    _store.Update(s => s with { InProgress = null });
                    return new(RestartOutcome.AbortedSessions,
                        $"Aborted before any change: {sessions?.ToString() ?? "unknown"} client sessions after draining");
                }
            }

            if (write)
            {
                var written = await _bc.WriteSchedulerSettingAsync(value, cancellationToken);
                if (!written.Success)
                {
                    return Halt($"writing EnableTaskScheduler failed: {written.Message}");
                }
            }

            _store.Update(s => s with { Restarts = [.. s.Restarts, _time.GetUtcNow()] });
            var restarted = await _bc.RestartServiceAsync(cancellationToken);
            if (!restarted.Success)
            {
                return Halt($"restarting the BC service failed: {restarted.Message}");
            }

            var deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(_options.RestartTimeoutSeconds);
            while (!await _bc.IsRespondingAsync(cancellationToken))
            {
                if (_time.GetUtcNow() >= deadline)
                {
                    return Halt($"BC did not answer within {_options.RestartTimeoutSeconds}s after the restart");
                }
                await Task.Delay(PollInterval, cancellationToken);
            }

            _store.Update(s => s with { InProgress = null });
            _logger.LogWarning("BC restart finished: scheduler is now {OnOff}", onOff);
            return new(RestartOutcome.Succeeded, $"BC restarted; scheduler is now {onOff}");
        }
        finally
        {
            _drain.Stop();
            CurrentOperation = null;
            _gate.Release();
        }
    }

    private RestartResult Halt(string reason)
    {
        _logger.LogError("BC restart failed, halting automatic scheduler control: {Reason}", reason);
        _store.Update(s => s with { InProgress = null, Halted = reason });
        return new(RestartOutcome.Failed, reason);
    }
}
