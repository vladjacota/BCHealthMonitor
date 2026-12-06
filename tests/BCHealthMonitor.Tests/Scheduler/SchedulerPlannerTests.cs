using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services.Scheduler;

namespace BCHealthMonitor.Tests.Scheduler;

public class SchedulerPlannerTests
{
    // Business hours Mon-Sat 08:00-20:00 Europe/Bucharest (UTC+2 in winter); lead 30 min.
    private static SchedulerControlOptions Options(bool allowRestart = true) => new()
    {
        Enabled = true,
        AllowRestart = allowRestart,
        DisableLeadMinutes = 30,
        MaxClientSessionsForRestart = 0,
        MaxRestartsPerDay = 4,
        BusinessHours = new BusinessHoursOptions
        {
            Start = "08:00", End = "20:00", Timezone = "Europe/Bucharest",
            Days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]
        }
    };

    // Monday 2026-12-07, local = UTC+2
    private static DateTimeOffset Local(int hour, int minute = 0, int day = 7) =>
        new DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(2));

    private static readonly PersistedSchedulerState Empty = new();

    private static SchedulerObservation Obs(bool? configured, bool? effective, int? sessions = 0, int? others = 0) =>
        new(configured, effective, sessions, others);

    [Theory]
    [InlineData(7, 0, true)]    // night: on
    [InlineData(7, 29, true)]   // before the lead
    [InlineData(7, 30, false)]  // lead starts: off
    [InlineData(12, 0, false)]  // business hours: off
    [InlineData(19, 59, false)]
    [InlineData(20, 0, true)]   // end: on again (no lead at the end)
    public void Desired_FollowsBusinessHoursWithLead(int hour, int minute, bool expected)
    {
        Assert.Equal(expected, SchedulerPlanner.Desired(Local(hour, minute), Options(), Empty));
    }

    [Fact]
    public void Desired_Sunday_On()
    {
        Assert.True(SchedulerPlanner.Desired(Local(12, 0, day: 6), Options(), Empty)); // 2026-12-06 is a Sunday
    }

    [Fact]
    public void Desired_ActiveOverrideWins_ExpiredOverrideIgnored()
    {
        var now = Local(12);
        var active = Empty with { Override = new PersistedOverride(true, now.AddMinutes(-5), now.AddHours(1)) };
        var expired = Empty with { Override = new PersistedOverride(true, now.AddHours(-2), now.AddMinutes(-1)) };

        Assert.True(SchedulerPlanner.Desired(now, Options(), active));
        Assert.False(SchedulerPlanner.Desired(now, Options(), expired));
    }

    [Fact]
    public void InSync_DoesNothing()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(12), Options(), Empty, Obs(false, false));

        Assert.Equal(PlanKind.Nothing, plan.Kind);
    }

    [Fact]
    public void ControlDisabled_DoesNothing()
    {
        var options = Options();
        options.Enabled = false;

        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), options, Empty, Obs(true, true));

        Assert.Equal(PlanKind.Nothing, plan.Kind);
    }

    [Fact]
    public void LeadWindow_NoSessions_RestartsWithWrite()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), Options(), Empty, Obs(true, true));

        Assert.Equal(PlanKind.Restart, plan.Kind);
        Assert.False(plan.Desired);
        Assert.True(plan.WriteNeeded);
    }

    [Fact]
    public void ConfiguredRightButNotApplied_RestartsWithoutWrite()
    {
        // Someone wrote the value but BC was not restarted: only a restart is needed.
        var plan = SchedulerPlanner.PlanAutomatic(Local(21), Options(), Empty, Obs(configured: true, effective: false));

        Assert.Equal(PlanKind.Restart, plan.Kind);
        Assert.False(plan.WriteNeeded);
    }

    [Fact]
    public void EffectiveUnknown_ConfiguredRight_DoesNotRestart()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(21), Options(), Empty, Obs(configured: true, effective: null));

        Assert.Equal(PlanKind.Nothing, plan.Kind);
    }

    [Fact]
    public void MissedWindow_NeverRestartsDuringBusinessHours()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(8, 5), Options(), Empty, Obs(true, true));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
        Assert.Contains("business hours", plan.Reason);
    }

    [Fact]
    public void SessionsAboveThreshold_Blocked()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), Options(), Empty, Obs(true, true, sessions: 3));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
        Assert.Contains("client sessions", plan.Reason);
    }

    [Fact]
    public void SessionsUnknown_Blocked()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), Options(), Empty, Obs(true, true, sessions: null));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
    }

    [Fact]
    public void AllowRestartOff_Blocked()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), Options(allowRestart: false), Empty, Obs(true, true));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
        Assert.Contains("AllowRestart", plan.Reason);
    }

    [Fact]
    public void Halted_Blocked()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), Options(), Empty with { Halted = "BC did not come back" }, Obs(true, true));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
        Assert.Contains("halted", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MaxRestartsPerDay_Blocked()
    {
        var now = Local(7, 45);
        var state = Empty with { Restarts = [now.AddHours(-1), now.AddHours(-2), now.AddHours(-3), now.AddHours(-4)] };

        var plan = SchedulerPlanner.PlanAutomatic(now, Options(), state, Obs(true, true));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
        Assert.Contains("restarts", plan.Reason);
    }

    [Fact]
    public void OldRestartsDoNotCount()
    {
        var now = Local(7, 45);
        var state = Empty with { Restarts = [now.AddHours(-25), now.AddHours(-26), now.AddHours(-27), now.AddHours(-28)] };

        Assert.Equal(PlanKind.Restart, SchedulerPlanner.PlanAutomatic(now, Options(), state, Obs(true, true)).Kind);
    }

    [Fact]
    public void FarmCheck_OtherNodeDown_Blocked()
    {
        var options = Options();
        options.RequiredOtherRunningNodes = 1;

        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), options, Empty, Obs(true, true, others: 0));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
        Assert.Contains("nodes", plan.Reason);
    }

    [Fact]
    public void InvalidTimezone_BlocksRestarts()
    {
        var options = Options();
        options.BusinessHours.Timezone = "Europe/Bucharestt";

        // Regression (failed on the UTC CI runner only): the fallback to machine-local time made this look
        // "in sync", so the guard was never reached. Check both an in-sync and an out-of-sync observation.
        foreach (var obs in new[] { Obs(true, true), Obs(false, false) })
        {
            var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), options, Empty, obs);

            Assert.Equal(PlanKind.Blocked, plan.Kind);
            Assert.Contains("time zone", plan.Reason);
        }
    }

    [Fact]
    public void ConfiguredUnreadable_Blocked()
    {
        var plan = SchedulerPlanner.PlanAutomatic(Local(7, 45), Options(), Empty, Obs(null, null));

        Assert.Equal(PlanKind.Blocked, plan.Kind);
    }

    [Fact]
    public void DstSpringForward_LeadStillComputedInLocalTime()
    {
        // 2027-03-28: Europe/Bucharest switches 03:00 -> 04:00 (UTC+3 after). Sunday is not a business day,
        // so check Monday 2027-03-29 07:30 local = 04:30 UTC.
        var monday0730 = new DateTimeOffset(2027, 3, 29, 4, 30, 0, TimeSpan.Zero);
        var monday0729 = monday0730.AddMinutes(-1);

        Assert.False(SchedulerPlanner.Desired(monday0730, Options(), Empty));
        Assert.True(SchedulerPlanner.Desired(monday0729, Options(), Empty));
    }

    [Fact]
    public void Manual_RestartNeeded_IgnoresSessionsAndBusinessHours()
    {
        var plan = SchedulerPlanner.PlanManual(Local(12), Options(), Empty, Obs(false, false, sessions: 25), requested: true);

        Assert.Equal(PlanKind.Restart, plan.Kind);
        Assert.True(plan.WriteNeeded);
    }

    [Fact]
    public void Manual_AlreadyEffective_NoRestart()
    {
        var plan = SchedulerPlanner.PlanManual(Local(12), Options(), Empty, Obs(true, true), requested: true);

        Assert.Equal(PlanKind.Nothing, plan.Kind);
    }

    [Fact]
    public void Manual_StillHonoursGuards()
    {
        var now = Local(12);
        Assert.Equal(PlanKind.Blocked, SchedulerPlanner.PlanManual(now, Options(allowRestart: false), Empty, Obs(false, false), true).Kind);
        Assert.Equal(PlanKind.Blocked, SchedulerPlanner.PlanManual(now, Options(), Empty with { Halted = "x" }, Obs(false, false), true).Kind);
        var full = Empty with { Restarts = [now, now, now, now] };
        Assert.Equal(PlanKind.Blocked, SchedulerPlanner.PlanManual(now, Options(), full, Obs(false, false), true).Kind);
    }
}
