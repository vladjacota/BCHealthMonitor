using System.Diagnostics;
using System.Management;
using System.ServiceProcess;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

namespace BCHealthMonitor.Services.Scheduler;

/// <summary>The real <see cref="IBcServiceControl"/>: settings file, NAV cmdlets, Windows service, BC probe.</summary>
public sealed class BcServiceControl : IBcServiceControl
{
    private static readonly TimeSpan ServiceStatusTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PowerShellTimeout = TimeSpan.FromSeconds(120);

    private readonly HealthMonitorOptions _options;
    private readonly IPowerShellRunner _powerShell;
    private readonly IServiceScopeFactory _scopes;
    private readonly BCHealthMonitor.Services.Probing.IBcProbe _probe;
    private readonly object _startGate = new();
    private (DateTime CheckedUtc, bool Running, DateTime? StartedUtc)? _startCache;
    private readonly ILogger<BcServiceControl> _logger;
    private readonly IBcInstanceInfo _instance;

    public BcServiceControl(IOptions<HealthMonitorOptions> options, IPowerShellRunner powerShell, IServiceScopeFactory scopes,
        BCHealthMonitor.Services.Probing.IBcProbe probe, IBcInstanceInfo instance, ILogger<BcServiceControl> logger)
    {
        _options = options.Value;
        _powerShell = powerShell;
        _scopes = scopes;
        _probe = probe;
        _instance = instance;
        _logger = logger;
    }

    private string ServiceName => _instance.Get().ServiceName;

    public Task<SchedulerSetting> ReadSettingAsync(CancellationToken cancellationToken)
    {
        try
        {
            var installation = _instance.Get();
            if (installation.ExePath is not { } exePath)
            {
                return Task.FromResult(new SchedulerSetting(null, null, $"Service {ServiceName} not found"));
            }

            var mainConfig = installation.ConfigPath ?? FirstExisting(
                Path.ChangeExtension(exePath, ".dll.config"), exePath + ".config");
            if (mainConfig == null || !File.Exists(mainConfig))
            {
                return Task.FromResult(new SchedulerSetting(null, null, $"Config file for {ServiceName} not found"));
            }

            var settingsFile = NstConfigLocator.ResolveSettingsFile(mainConfig, File.ReadAllText(mainConfig));
            var configured = NstConfigLocator.ReadEnableTaskScheduler(File.ReadAllText(settingsFile));
            var writtenUtc = File.GetLastWriteTimeUtc(settingsFile);

            var (running, startedUtc) = CachedServiceProcessStart();
            bool? effective = !running
                ? configured                         // stopped: the next start uses the file
                : startedUtc is { } start && start > writtenUtc ? configured : null;

            var detail = $"{settingsFile} (written {writtenUtc:u}); service {(running ? $"started {startedUtc?.ToString("u") ?? "at an unknown time"}" : "stopped")}";
            return Task.FromResult(new SchedulerSetting(configured, effective, detail));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Could not read EnableTaskScheduler for {Service}", ServiceName);
            return Task.FromResult(new SchedulerSetting(null, null, ex.Message));
        }
    }

    public async Task<SchedulerObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        var setting = await ReadSettingAsync(cancellationToken);
        var sessions = await GetClientSessionsAsync(cancellationToken);
        int? others = null;
        if (_options.BCInstance.SchedulerControl.RequiredOtherRunningNodes > 0)
        {
            using var scope = _scopes.CreateScope();
            others = await scope.ServiceProvider.GetRequiredService<ISessionDataService>().CountOtherRunningNodesAsync();
        }
        return new SchedulerObservation(setting.Configured, setting.Effective, sessions, others);
    }

    public async Task<int?> GetClientSessionsAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var counts = await scope.ServiceProvider.GetRequiredService<ISessionDataService>().GetSessionCountsAsync();
        return counts.IsValid ? counts.WebClient : null;
    }

    public async Task<ControlResult> WriteSchedulerSettingAsync(bool value, CancellationToken cancellationToken)
    {
        var install = _options.BCInstance.Installation;
        var installation = _instance.Get();
        if (!NavAdminScripts.IsLSUpdateService(install) && installation.AdminToolPath == null)
        {
            return ControlResult.Fail(installation.AdminToolSource);
        }

        var adminToolPath = installation.AdminToolPath ?? "";
        var result = await _powerShell.RunAsync(
            NavAdminScripts.SetSchedulerState(install).Text,
            NavAdminScripts.Parameters(install, _options.BCInstance.Name, adminToolPath, value ? "true" : "false"),
            PowerShellTimeout,
            cancellationToken);

        if (result.Success)
        {
            return ControlResult.Ok($"EnableTaskScheduler set to {value}");
        }

        var firstError = result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        _logger.LogWarning("Set-NAVServerConfiguration failed (exit {ExitCode}, timed out {TimedOut}). stderr: {StdErr}",
            result.ExitCode, result.TimedOut, result.StdErr.Trim());
        return result switch
        {
            { AccessDenied: true } => ControlResult.Fail($"access denied (the monitor needs local admin rights): {firstError}", accessDenied: true),
            { TimedOut: true } => ControlResult.Fail($"Set-NAVServerConfiguration timed out after {PowerShellTimeout.TotalSeconds}s"),
            _ => ControlResult.Fail($"Set-NAVServerConfiguration failed (exit {result.ExitCode}): {firstError}")
        };
    }

    public Task<ControlResult> RestartServiceAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        lock (_startGate)
        {
            _startCache = null;
        }

        try
        {
            using var service = new ServiceController(ServiceName);
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                _logger.LogWarning("Stopping {Service}", ServiceName);
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceStatusTimeout);
            }

            _logger.LogWarning("Starting {Service}", ServiceName);
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, ServiceStatusTimeout);
            return ControlResult.Ok($"{ServiceName} restarted");
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return ControlResult.Fail($"{ServiceName} did not change state within {ServiceStatusTimeout.TotalMinutes} minutes");
        }
        catch (InvalidOperationException ex)
        {
            var denied = ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 };
            return ControlResult.Fail($"{ServiceName}: {ex.InnerException?.Message ?? ex.Message}", denied);
        }
    }, cancellationToken);

    /// <summary>
    /// Probes BC directly (never the background snapshot, which may hold a pass from before the restart): BC answers
    /// on its own URL and the authenticated deep check does not fail.
    /// </summary>
    public async Task<bool> IsRespondingAsync(CancellationToken cancellationToken)
    {
        var fast = await _probe.FastAsync(cancellationToken);
        if (!fast.ServiceRunning || !fast.BcAnswers)
        {
            return false;
        }

        var (outcome, _, _) = await _probe.DeepAsync(cancellationToken);
        return outcome != BCHealthMonitor.Services.Probing.DeepOutcome.Fail;
    }

    /// <summary>
    /// The WMI lookup costs ~1.2 s and the start time only changes when the service restarts: cache it for 60 s,
    /// re-read at once when the service status no longer matches, and drop it on our own restarts.
    /// </summary>
    private (bool Running, DateTime? StartedUtc) CachedServiceProcessStart()
    {
        bool runningNow;
        try
        {
            using var service = new ServiceController(ServiceName);
            runningNow = service.Status == ServiceControllerStatus.Running;
        }
        catch (InvalidOperationException)
        {
            runningNow = false;
        }

        lock (_startGate)
        {
            if (_startCache is { } c && c.Running == runningNow && DateTime.UtcNow - c.CheckedUtc < TimeSpan.FromSeconds(60))
            {
                return (c.Running, c.StartedUtc);
            }
        }

        var fresh = ServiceProcessStart();
        lock (_startGate)
        {
            _startCache = (DateTime.UtcNow, fresh.Running, fresh.StartedUtc);
        }
        return fresh;
    }

    private (bool Running, DateTime? StartedUtc) ServiceProcessStart()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId, State FROM Win32_Service WHERE Name = '{ServiceName.Replace("'", "\\'")}'");
            foreach (var service in searcher.Get())
            {
                var pid = Convert.ToInt32(service["ProcessId"]);
                if (pid == 0 || !string.Equals(service["State"] as string, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, null);
                }

                try
                {
                    using var process = Process.GetProcessById(pid);
                    return (true, process.StartTime.ToUniversalTime());
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
                {
                    return (true, null); // not allowed to read another account's process (needs admin)
                }
            }
        }
        catch (ManagementException ex)
        {
            _logger.LogDebug(ex, "WMI query for {Service} failed", ServiceName);
        }
        return (true, null);
    }

    private static string? FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists);
}
