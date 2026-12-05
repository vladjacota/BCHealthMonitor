using BCHealthMonitor.Configuration;

namespace BCHealthMonitor.Services;

public sealed record NavAdminScript(string Text);

/// <summary>
/// Scripts for the BC/NAV management cmdlets, shared by every service that needs them.
/// Values (instance name, module paths, setting value) are never part of the script text: they arrive as
/// $env:BCHM_* parameters through <see cref="IPowerShellRunner"/>, so names with quotes or $(...) are just data.
/// Scripts exit non-zero on failure ($ErrorActionPreference = 'Stop').
/// </summary>
public static class NavAdminScripts
{
    public static bool IsLSUpdateService(BCInstallationOptions install) =>
        install.Type.Equals("LSUpdateService", StringComparison.OrdinalIgnoreCase);

    /// <param name="adminToolPath">Resolved NavAdminTool.ps1 path (Standard installs), see <see cref="ResolveAdminToolPath"/>.</param>
    public static Dictionary<string, string> Parameters(
        BCInstallationOptions install, string instance, string adminToolPath, string? value = null)
    {
        var parameters = new Dictionary<string, string>
        {
            ["Instance"] = instance,
            ["AdminToolPath"] = adminToolPath,
            ["GocModulePath"] = install.GocModulePath ?? ""
        };
        if (value != null)
        {
            parameters["Value"] = value;
        }
        return parameters;
    }

    public const string StandardInstallRoot = @"C:\Program Files\Microsoft Dynamics 365 Business Central";

    /// <summary>
    /// NavAdminTool.ps1 for Standard installs: explicit AdminToolPath, else the configured Version folder, else the
    /// newest version folder (then <paramref name="autoDetectedVersion"/> is set). Known limitation, fixed in
    /// docs/plan step 08: the newest folder is not necessarily the monitored instance's version.
    /// </summary>
    public static string ResolveAdminToolPath(BCInstallationOptions install, out string? autoDetectedVersion)
    {
        autoDetectedVersion = null;
        if (!string.IsNullOrEmpty(install.AdminToolPath))
        {
            return install.AdminToolPath;
        }

        var version = install.Version;
        if (string.IsNullOrEmpty(version) && Directory.Exists(StandardInstallRoot))
        {
            version = Directory.GetDirectories(StandardInstallRoot)
                .Select(Path.GetFileName)
                .Where(n => int.TryParse(n, out _))
                .OrderByDescending(n => int.Parse(n!))
                .FirstOrDefault();
            autoDetectedVersion = version;
        }

        return Path.Combine(StandardInstallRoot, string.IsNullOrEmpty(version) ? "240" : version, "Service", "NavAdminTool.ps1");
    }

    public static NavAdminScript GetSchedulerState(BCInstallationOptions install) => new(Prelude(install) + """
        $config = Get-NAVServerConfiguration -ServerInstance $env:BCHM_Instance -KeyName 'EnableTaskScheduler'
        $config.Value
        """);

    /// <summary>
    /// Writes the settings file only. -ApplyTo All/Memory fails for EnableTaskScheduler ("Setting EnableTaskScheduler
    /// does not support dynamic updating", seen in all 19 failed writes of the 1.1.0 production logs); the value
    /// takes effect at the restart that follows.
    /// </summary>
    public static NavAdminScript SetSchedulerState(BCInstallationOptions install) => new(Prelude(install) + """
        Set-NAVServerConfiguration -ServerInstance $env:BCHM_Instance -KeyName 'EnableTaskScheduler' -KeyValue $env:BCHM_Value -ApplyTo ConfigFile -Force
        """);

    public static NavAdminScript DiscoverServiceName(BCInstallationOptions install) => new(Prelude(install) + """
        $instance = Get-NAVServerInstance $env:BCHM_Instance
        $instance.ServerInstance
        """);

    private static string Prelude(BCInstallationOptions install) => IsLSUpdateService(install)
        ? """
          $ErrorActionPreference = 'Stop'
          if ($env:BCHM_GocModulePath) { Import-Module $env:BCHM_GocModulePath }
          $BcServer = Get-GocInstalledPackage -Id 'bc-server' -InstanceName $env:BCHM_Instance
          if (!$BcServer) { throw "Instance '$($env:BCHM_Instance)' does not exist or is not a Business Central instance." }
          if ([version]$BcServer.Version -lt [version]'24.0.0.0') {
              Import-Module (Join-Path $BcServer.Info.ServerDir 'Microsoft.Dynamics.Nav.Management.dll') -Global
          } else {
              Import-Module (Join-Path (Join-Path $BcServer.Info.ServerDir 'Management') 'Microsoft.Dynamics.Nav.Management.dll') -NoClobber -Global
          }

          """
        : """
          $ErrorActionPreference = 'Stop'
          Import-Module $env:BCHM_AdminToolPath

          """;
}
