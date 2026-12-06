using System.Diagnostics;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

namespace BCHealthMonitor.Services;

/// <summary>What the monitor knows about the BC instance's installation, from its Windows service registration.</summary>
/// <param name="ServiceName">Always with the MicrosoftDynamicsNavServer$ prefix.</param>
/// <param name="ExePath">Microsoft.Dynamics.Nav.Server.exe of this instance; null if the service is not registered.</param>
/// <param name="Version">File version of that exe (e.g. 28.0.46665.0); null if unknown.</param>
/// <param name="AdminToolPath">NavAdminTool.ps1 for Standard installs; null if not found.</param>
/// <param name="AdminToolSource">Where AdminToolPath came from, or why it is missing.</param>
public sealed record BcInstallation(
    string ServiceName,
    string? ExePath,
    string? ConfigPath,
    Version? Version,
    string? AdminToolPath,
    string AdminToolSource);

public interface IBcInstanceInfo
{
    /// <summary>Cached for a few minutes; an upgrade changes the service's ImagePath.</summary>
    BcInstallation Get();

    /// <summary>The last value read, without refreshing it (no I/O); null before the first <see cref="Get"/>.</summary>
    BcInstallation? Cached { get; }
}

/// <summary>
/// Reads the instance's service ImagePath from the registry (no admin rights, no PowerShell) and derives the service
/// name, server exe, BC version and admin tool from it.
/// </summary>
public sealed class BcInstanceInfo : IBcInstanceInfo
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly HealthMonitorOptions _options;
    private readonly ILogger<BcInstanceInfo> _logger;
    private readonly object _gate = new();
    private BcInstallation? _cached;
    private DateTime _cachedAt;

    public BcInstanceInfo(IOptions<HealthMonitorOptions> options, ILogger<BcInstanceInfo> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Lock-free: <see cref="Get"/> holds the lock while it reads the registry and the exe's version.</summary>
    public BcInstallation? Cached => Volatile.Read(ref _cached);

    public BcInstallation Get()
    {
        lock (_gate)
        {
            if (_cached != null && DateTime.UtcNow - _cachedAt < CacheFor)
            {
                return _cached;
            }

            var previous = _cached;
            Volatile.Write(ref _cached, Read());
            _cachedAt = DateTime.UtcNow;

            if (previous == null || previous.Version != _cached.Version || previous.ExePath != _cached.ExePath)
            {
                _logger.LogInformation(
                    "BC instance {Instance}: service {Service}, version {Version}, server {Exe}, admin tool {AdminTool} ({Source})",
                    _options.BCInstance.Name, _cached.ServiceName, _cached.Version?.ToString() ?? "unknown",
                    _cached.ExePath ?? "not registered", _cached.AdminToolPath ?? "-", _cached.AdminToolSource);
            }

            return _cached;
        }
    }

    private BcInstallation Read()
    {
        var install = _options.BCInstance.Installation;
        var serviceName = NstConfigLocator.ServiceName(_options.BCInstance.Name, _options.BCInstance.ServiceName);

        NstImagePath? image = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            if (key?.GetValue("ImagePath") is string imagePath)
            {
                image = NstConfigLocator.ParseImagePath(imagePath);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogWarning(ex, "Could not read the registry entry of service {Service}", serviceName);
        }

        Version? version = null;
        if (image?.ExePath is { } exe && File.Exists(exe))
        {
            version = NstConfigLocator.ParseVersion(FileVersionInfo.GetVersionInfo(exe).FileVersion);
        }

        var (adminTool, source) = NavAdminScripts.IsLSUpdateService(install)
            ? (null, "not needed (LS Update Service install)")
            : NstConfigLocator.ResolveAdminToolPath(install, image?.ExePath, File.Exists);

        return new BcInstallation(serviceName, image?.ExePath, image?.ConfigPath, version, adminTool, source);
    }
}
