namespace BCHealthMonitor.Models;

public class SchedulerState
{
    /// <summary>Best known value: the running value if verified, else the configured value; false if unknown.</summary>
    public bool Enabled { get; set; }
    /// <summary>EnableTaskScheduler in the BC settings file (null = unreadable).</summary>
    public bool? Configured { get; set; }
    /// <summary>Value the running BC service uses (null = not verified, e.g. file changed after the service started).</summary>
    public bool? Effective { get; set; }
    /// <summary>What the scheduler should be now (business hours with lead, or an active override).</summary>
    public bool Desired { get; set; }
    /// <summary>A BC restart is needed to reach <see cref="Desired"/>.</summary>
    public bool RestartPending { get; set; }
    public bool IsBusinessHours { get; set; }
    public bool ControlEnabled { get; set; }
    public bool AllowRestart { get; set; }
    public bool OverrideActive { get; set; }
    public DateTime? OverrideExpires { get; set; }
    public SchedulerOverrideType? OverrideType { get; set; }
    public DateTime? NextScheduledChange { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>Set when automatic control stopped after a failure; clear with DELETE /scheduler/override.</summary>
    public string? Halted { get; set; }
    /// <summary>A BC restart currently running.</summary>
    public string? Operation { get; set; }
    public int RestartsLast24h { get; set; }
    public DateTime? LastRestart { get; set; }
    public string? SettingDetail { get; set; }
    public DateTime LastChecked { get; set; } = DateTime.UtcNow;
    public bool LastOperationSuccess { get; set; } = true;
    public string? LastError { get; set; }
}

public enum SchedulerOverrideType
{
    ManualEnable,
    ManualDisable,
    TemporaryEnable,
    TemporaryDisable
}

public enum SchedulerChangeOutcome
{
    /// <summary>No restart needed; the override was recorded.</summary>
    Applied,
    /// <summary>A BC restart is needed; repeat the request with the confirmation token.</summary>
    ConfirmationRequired,
    /// <summary>Confirmed: the BC restart started in the background.</summary>
    Started,
    /// <summary>Not allowed now (reason in the message).</summary>
    Rejected
}

public sealed record SchedulerChangeResult(
    SchedulerChangeOutcome Outcome,
    string Message,
    string? ConfirmToken = null,
    DateTime? ConfirmExpires = null,
    int? ClientSessions = null);
