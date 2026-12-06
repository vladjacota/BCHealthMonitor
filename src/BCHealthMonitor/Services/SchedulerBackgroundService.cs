using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services;

/// <summary>
/// Level-triggered reconcile loop: every minute, compare what the scheduler should be with what BC runs, and restart
/// BC when the rules in <see cref="SchedulerPlanner"/> allow it. Blocked reasons are logged only when they change.
/// </summary>
public class SchedulerBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly ILogger<SchedulerBackgroundService> _logger;
    private readonly HealthMonitorOptions _options;
    private readonly IBcServiceControl _bc;
    private readonly ISchedulerStateStore _store;
    private readonly RestartExecutor _executor;
    private readonly TimeProvider _time;
    private readonly SchedulerLoopStatus _loopStatus;

    public SchedulerBackgroundService(
        ILogger<SchedulerBackgroundService> logger,
        IOptions<HealthMonitorOptions> options,
        IBcServiceControl bc,
        ISchedulerStateStore store,
        RestartExecutor executor,
        TimeProvider time,
        SchedulerLoopStatus loopStatus)
    {
        _loopStatus = loopStatus;
        _logger = logger;
        _options = options.Value;
        _bc = bc;
        _store = store;
        _executor = executor;
        _time = time;
    }

    private static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _executor.RecoverAfterMonitorRestart();

        var control = _options.BCInstance.SchedulerControl;
        if (control.AllowRestart && !IsElevated())
        {
            // Seen live: without admin rights the first restart only fails (and halts) at the write step.
            _logger.LogWarning("SchedulerControl:AllowRestart is true, but the monitor is not running with administrator rights: " +
                               "writing EnableTaskScheduler and restarting BC will fail with access denied");
        }
        if (!control.Enabled)
        {
            _logger.LogInformation("Scheduler control is disabled in configuration");
            return;
        }

        _logger.LogInformation(
            "Scheduler control started. Business hours {Start}-{End} ({Days}, {Timezone}); off {Lead} min before start; AllowRestart={AllowRestart}",
            control.BusinessHours.Start, control.BusinessHours.End, string.Join(",", control.BusinessHours.Days),
            control.BusinessHours.Timezone, control.DisableLeadMinutes, control.AllowRestart);

        await Task.Delay(TimeSpan.FromSeconds(_options.Server.StartupDelaySeconds + 5), stoppingToken);

        string? lastReason = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = _time.GetUtcNow();
                if (_store.Current.Override is { } o && o.IsExpired(now))
                {
                    _logger.LogInformation("Scheduler override expired; back to business-hours control");
                    _store.Update(s => s with { Override = null });
                }

                var observed = await _bc.ObserveAsync(stoppingToken);
                var plan = SchedulerPlanner.PlanAutomatic(now, control, _store.Current, observed);
                _loopStatus.Set(plan.Reason, now);

                if (plan.Reason != lastReason)
                {
                    var level = plan.Kind == PlanKind.Blocked ? LogLevel.Warning : LogLevel.Information;
                    _logger.Log(level, "Scheduler: {Reason}", plan.Reason);
                    lastReason = plan.Reason;
                }

                if (plan.Kind == PlanKind.Restart)
                {
                    var result = await _executor.ExecuteAsync(plan.Desired, plan.WriteNeeded, enforceSessionLimit: true, "automatic", stoppingToken);
                    _logger.LogInformation("Automatic BC restart: {Outcome} - {Message}", result.Outcome, result.Message);
                    lastReason = null;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in scheduler control loop");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }
}
