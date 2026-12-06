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

    /// <param name="adminToolPath">NavAdminTool.ps1 of this instance (Standard installs), see <see cref="BcInstallation"/>.</param>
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

    /// <summary>
    /// Writes the settings file only. -ApplyTo All/Memory fails for EnableTaskScheduler ("Setting EnableTaskScheduler
    /// does not support dynamic updating", seen in all 19 failed writes of the 1.1.0 production logs); the value
    /// takes effect at the restart that follows.
    /// </summary>
    public static NavAdminScript SetSchedulerState(BCInstallationOptions install) => new(Prelude(install) + """
        Set-NAVServerConfiguration -ServerInstance $env:BCHM_Instance -KeyName 'EnableTaskScheduler' -KeyValue $env:BCHM_Value -ApplyTo ConfigFile -Force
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
