namespace BCHealthMonitor.Services.Scheduler;

public sealed record ControlResult(bool Success, string Message, bool AccessDenied = false)
{
    public static ControlResult Ok(string message = "OK") => new(true, message);
    public static ControlResult Fail(string message, bool accessDenied = false) => new(false, message, accessDenied);
}

/// <summary>Everything the scheduler control does to or reads from BC; faked in tests.</summary>
/// <summary>Configured = settings file value; Effective = value the running service uses (null = unknown).</summary>
public sealed record SchedulerSetting(bool? Configured, bool? Effective, string Detail);

public interface IBcServiceControl
{
    /// <summary>Cheap: reads the settings file and service start time. No SQL, no PowerShell.</summary>
    Task<SchedulerSetting> ReadSettingAsync(CancellationToken cancellationToken);
    /// <summary>Setting plus client sessions and (when the farm check is on) other running nodes.</summary>
    Task<SchedulerObservation> ObserveAsync(CancellationToken cancellationToken);
    Task<int?> GetClientSessionsAsync(CancellationToken cancellationToken);
    /// <summary>Writes EnableTaskScheduler (Set-NAVServerConfiguration). Does not restart.</summary>
    Task<ControlResult> WriteSchedulerSettingAsync(bool value, CancellationToken cancellationToken);
    /// <summary>Stops and starts the BC Windows service.</summary>
    Task<ControlResult> RestartServiceAsync(CancellationToken cancellationToken);
    /// <summary>True when BC answers its health probe.</summary>
    Task<bool> IsRespondingAsync(CancellationToken cancellationToken);
}
