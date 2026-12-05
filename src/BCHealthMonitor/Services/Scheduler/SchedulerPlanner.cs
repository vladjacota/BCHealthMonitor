using BCHealthMonitor.Configuration;

namespace BCHealthMonitor.Services.Scheduler;

/// <summary>
/// Pure decision logic for the BC task scheduler (no I/O, fully unit-tested). See docs/plan/05-scheduler-control.md
/// for the rules: EnableTaskScheduler only applies after a BC restart, so every change is a restart decision.
/// </summary>
public static class SchedulerPlanner
{
    /// <summary>
    /// The scheduler should be off during business hours and from <c>DisableLeadMinutes</c> before they start
    /// (so the restart happens before users arrive). An active manual override wins.
    /// </summary>
    public static bool Desired(DateTimeOffset now, SchedulerControlOptions options, PersistedSchedulerState state)
    {
        if (state.Override is { } o && !o.IsExpired(now))
        {
            return o.Enable;
        }

        var hours = options.BusinessHours;
        var lead = TimeSpan.FromMinutes(Math.Max(0, options.DisableLeadMinutes));
        var businessNowOrSoon = hours.IsBusinessHours(now.UtcDateTime) || hours.IsBusinessHours((now + lead).UtcDateTime);
        return !businessNowOrSoon;
    }

    public static SchedulerPlan PlanAutomatic(
        DateTimeOffset now, SchedulerControlOptions options, PersistedSchedulerState state, SchedulerObservation observed)
    {
        var desired = Desired(now, options, state);

        if (!options.Enabled)
        {
            return new(PlanKind.Nothing, desired, false, "Scheduler control is disabled in configuration");
        }

        // An unknown time zone makes IsBusinessHours fall back to the machine's local time (and ignore Days), so
        // the desired state itself can't be trusted: stop before deciding anything.
        if (!options.BusinessHours.TimezoneIsValid)
        {
            return new(PlanKind.Blocked, desired, false,
                $"BusinessHours:Timezone '{options.BusinessHours.Timezone}' is not a known time zone; automatic control stopped until it is fixed");
        }

        if (NeedsChange(desired, observed) is not { } write)
        {
            return observed.Configured == null
                ? new(PlanKind.Blocked, desired, false, "Cannot read EnableTaskScheduler from the BC settings file")
                : new(PlanKind.Nothing, desired, false, InSyncReason(desired, observed));
        }

        if (CommonGuards(now, options, state, observed, desired, write) is { } blocked)
        {
            return blocked;
        }

        if (options.BusinessHours.IsBusinessHours(now.UtcDateTime))
        {
            return new(PlanKind.Blocked, desired, write,
                $"Pending: scheduler should be {OnOff(desired)}, but BC is not restarted during business hours");
        }

        if (observed.ClientSessions is not { } sessions)
        {
            return new(PlanKind.Blocked, desired, write, "Waiting: client session count unknown");
        }

        if (sessions > options.MaxClientSessionsForRestart)
        {
            return new(PlanKind.Blocked, desired, write,
                $"Waiting: {sessions} client sessions (restart at <= {options.MaxClientSessionsForRestart})");
        }

        return new(PlanKind.Restart, desired, write, $"Restarting BC to turn the scheduler {OnOff(desired)}");
    }

    /// <summary>
    /// A confirmed manual change: ignores business hours and session counts (the caller saw the session count and
    /// confirmed), but keeps AllowRestart, halt, daily limit and farm guards.
    /// </summary>
    public static SchedulerPlan PlanManual(
        DateTimeOffset now, SchedulerControlOptions options, PersistedSchedulerState state, SchedulerObservation observed,
        bool requested)
    {
        if (NeedsChange(requested, observed) is not { } write)
        {
            return observed.Configured == null
                ? new(PlanKind.Blocked, requested, false, "Cannot read EnableTaskScheduler from the BC settings file")
                : new(PlanKind.Nothing, requested, false, InSyncReason(requested, observed));
        }

        return CommonGuards(now, options, state, observed, requested, write)
               ?? new(PlanKind.Restart, requested, write, $"Restarting BC to turn the scheduler {OnOff(requested)} (manual)");
    }

    /// <summary>null = no change needed; otherwise whether the settings file must be written before restarting.</summary>
    private static bool? NeedsChange(bool desired, SchedulerObservation observed)
    {
        if (observed.Configured is not { } configured)
        {
            return null;
        }

        if (configured != desired)
        {
            return true;
        }

        // Configured right; restart only if we know the running service uses the other value.
        return observed.Effective is { } effective && effective != desired ? false : null;
    }

    private static SchedulerPlan? CommonGuards(
        DateTimeOffset now, SchedulerControlOptions options, PersistedSchedulerState state, SchedulerObservation observed,
        bool desired, bool write)
    {
        if (state.Halted is { } halted)
        {
            return new(PlanKind.Blocked, desired, write,
                $"Halted: {halted}. Check BC, then clear with DELETE /scheduler/override");
        }

        if (!options.BusinessHours.TimezoneIsValid)
        {
            return new(PlanKind.Blocked, desired, write,
                $"BusinessHours:Timezone '{options.BusinessHours.Timezone}' is not a known time zone; no restarts until it is fixed");
        }

        if (!options.AllowRestart)
        {
            return new(PlanKind.Blocked, desired, write,
                $"Restart needed to turn the scheduler {OnOff(desired)}, but SchedulerControl:AllowRestart is false");
        }

        if (state.RestartsInLast24h(now) >= options.MaxRestartsPerDay)
        {
            return new(PlanKind.Blocked, desired, write,
                $"Limit reached: {options.MaxRestartsPerDay} restarts in 24 hours");
        }

        if (options.RequiredOtherRunningNodes > 0 && (observed.OtherRunningNodes ?? 0) < options.RequiredOtherRunningNodes)
        {
            return new(PlanKind.Blocked, desired, write,
                $"Farm check: {observed.OtherRunningNodes?.ToString() ?? "unknown"} other running nodes, " +
                $"{options.RequiredOtherRunningNodes} required");
        }

        return null;
    }

    private static string InSyncReason(bool desired, SchedulerObservation observed) => observed.Effective == null
        ? $"Scheduler configured {OnOff(desired)} (running value not verified)"
        : $"Scheduler {OnOff(desired)} as intended";

    private static string OnOff(bool value) => value ? "on" : "off";
}
