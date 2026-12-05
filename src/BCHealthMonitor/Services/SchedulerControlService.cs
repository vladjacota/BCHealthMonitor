using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services;

public interface ISchedulerControlService
{
    Task<SchedulerState> GetStateAsync();
    Task<bool> EnableAsync(TimeSpan? duration = null);
    Task<bool> DisableAsync(TimeSpan? duration = null);
    Task ClearOverrideAsync();
    bool IsSchedulerEnabled { get; }
}

public class SchedulerControlService : ISchedulerControlService
{
    private readonly ILogger<SchedulerControlService> _logger;
    private readonly HealthMonitorOptions _options;
    private readonly string _instanceName;
    private readonly string _installationType;
    
    private SchedulerOverride? _currentOverride;
    private bool _lastKnownState = true;
    private DateTime _lastStateCheck = DateTime.MinValue;
    private readonly TimeSpan _stateCacheDuration = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IPowerShellRunner _powerShell;
    private static readonly TimeSpan PowerShellTimeout = TimeSpan.FromSeconds(60);

    public bool IsSchedulerEnabled => _lastKnownState;

    public SchedulerControlService(
        ILogger<SchedulerControlService> logger,
        IOptions<HealthMonitorOptions> options,
        IPowerShellRunner powerShell)
    {
        _logger = logger;
        _powerShell = powerShell;
        _options = options.Value;
        _instanceName = _options.BCInstance.Name;
        _installationType = _options.BCInstance.Installation.Type;
        
        _logger.LogInformation("Scheduler control initialized for instance '{Instance}' using {InstallationType} installation",
            _instanceName, _installationType);
    }

    public async Task<SchedulerState> GetStateAsync()
    {
        await _lock.WaitAsync();
        try
        {
            // Check if override has expired
            if (_currentOverride?.IsExpired == true)
            {
                _logger.LogInformation("Scheduler override expired, reverting to business hours logic");
                _currentOverride = null;
            }

            var isBusinessHours = _options.BCInstance.SchedulerControl.BusinessHours.IsBusinessHours(DateTime.UtcNow);
            var enabled = await GetCurrentSchedulerStateAsync();

            var state = new SchedulerState
            {
                Enabled = enabled,
                IsBusinessHours = isBusinessHours,
                OverrideActive = _currentOverride != null,
                OverrideExpires = _currentOverride?.ExpiresAt,
                OverrideType = _currentOverride != null 
                    ? (_currentOverride.Enable 
                        ? (_currentOverride.Duration.HasValue ? SchedulerOverrideType.TemporaryEnable : SchedulerOverrideType.ManualEnable)
                        : (_currentOverride.Duration.HasValue ? SchedulerOverrideType.TemporaryDisable : SchedulerOverrideType.ManualDisable))
                    : null,
                LastChecked = DateTime.UtcNow
            };

            // Determine reason
            if (_currentOverride != null)
            {
                state.Reason = _currentOverride.Enable 
                    ? "Manual override: enabled" 
                    : "Manual override: disabled";
            }
            else if (isBusinessHours)
            {
                state.Reason = "Business hours: scheduler disabled";
            }
            else
            {
                state.Reason = "Off hours: scheduler enabled";
            }

            return state;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> EnableAsync(TimeSpan? duration = null)
    {
        await _lock.WaitAsync();
        try
        {
            _logger.LogInformation("Enabling scheduler{Duration}", 
                duration.HasValue ? $" for {duration.Value}" : " (permanent override)");

            var success = await SetSchedulerStateAsync(true);
            
            if (success)
            {
                _currentOverride = new SchedulerOverride
                {
                    Enable = true,
                    Duration = duration
                };
            }

            return success;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DisableAsync(TimeSpan? duration = null)
    {
        await _lock.WaitAsync();
        try
        {
            _logger.LogInformation("Disabling scheduler{Duration}", 
                duration.HasValue ? $" for {duration.Value}" : " (permanent override)");

            var success = await SetSchedulerStateAsync(false);
            
            if (success)
            {
                _currentOverride = new SchedulerOverride
                {
                    Enable = false,
                    Duration = duration
                };
            }

            return success;
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task ClearOverrideAsync()
    {
        _logger.LogInformation("Clearing scheduler override");
        _currentOverride = null;
        return Task.CompletedTask;
    }

    private async Task<bool> GetCurrentSchedulerStateAsync()
    {
        // Return cached state if still valid (avoids expensive PowerShell calls)
        if (DateTime.UtcNow - _lastStateCheck < _stateCacheDuration)
        {
            _logger.LogDebug("Using cached scheduler state: {State}", _lastKnownState);
            return _lastKnownState;
        }

        var result = await RunNavAdminAsync(NavAdminScripts.GetSchedulerState(_options.BCInstance.Installation));
        if (!result.Success)
        {
            _logger.LogWarning("Failed to get scheduler state from BC ({Reason}), using last known state: {State}",
                Describe(result), _lastKnownState);
            return _lastKnownState;
        }

        _lastKnownState = result.StdOut.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        _lastStateCheck = DateTime.UtcNow;
        return _lastKnownState;
    }

    private async Task<bool> SetSchedulerStateAsync(bool enabled)
    {
        var result = await RunNavAdminAsync(
            NavAdminScripts.SetSchedulerState(_options.BCInstance.Installation),
            value: enabled ? "true" : "false");

        if (!result.Success)
        {
            _logger.LogError("Failed to set scheduler state to {Enabled} ({Reason})", enabled, Describe(result));
            return false;
        }

        _lastKnownState = enabled;
        _lastStateCheck = DateTime.UtcNow; // Update cache timestamp
        _logger.LogInformation("Scheduler state changed to: {Enabled}", enabled);
        return true;
    }

    private Task<PowerShellResult> RunNavAdminAsync(NavAdminScript script, string? value = null)
    {
        var adminToolPath = NavAdminScripts.ResolveAdminToolPath(_options.BCInstance.Installation, out var detected);
        if (detected != null && !NavAdminScripts.IsLSUpdateService(_options.BCInstance.Installation))
        {
            _logger.LogDebug("Auto-detected BC version: {Version}", detected);
        }

        return _powerShell.RunAsync(
            script.Text,
            NavAdminScripts.Parameters(_options.BCInstance.Installation, _instanceName, adminToolPath, value),
            PowerShellTimeout);
    }

    private static string Describe(PowerShellResult result) => result switch
    {
        { TimedOut: true } => "timed out",
        { AccessDenied: true } => "access denied: the service account needs local admin rights for NAV management cmdlets",
        _ => $"exit code {result.ExitCode}: {FirstLine(result.StdErr)}"
    };

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
}
