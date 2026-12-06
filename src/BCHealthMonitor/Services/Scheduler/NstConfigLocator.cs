using System.Xml.Linq;

namespace BCHealthMonitor.Services.Scheduler;

public readonly record struct NstImagePath(string ExePath, string? ConfigPath);

/// <summary>
/// Finds and reads a BC service tier's settings file without admin rights or PowerShell:
/// service ImagePath (registry) -> main .config -> appSettings file="..." -> CustomSettings.config.
/// </summary>
public static class NstConfigLocator
{
    public const string ServicePrefix = "MicrosoftDynamicsNavServer$";

    public static string ServiceName(string instanceName, string configuredServiceName)
    {
        var name = string.IsNullOrWhiteSpace(configuredServiceName) ? instanceName : configuredServiceName.Trim();
        return name.StartsWith(ServicePrefix, StringComparison.OrdinalIgnoreCase) ? name : ServicePrefix + name;
    }

    /// <summary>
    /// Parses e.g. <c>"C:\...\Microsoft.Dynamics.Nav.Server.exe" $BC280 /config "C:\...\Microsoft.Dynamics.Nav.Server.dll.config"</c>
    /// (Standard) or <c>... $X config "C:\...\X.config"</c> (LS Update Service).
    /// </summary>
    public static NstImagePath ParseImagePath(string imagePath)
    {
        var tokens = Tokenize(imagePath);
        var exe = tokens.Count > 0 ? tokens[0] : "";
        string? config = null;
        for (var i = 1; i < tokens.Count - 1; i++)
        {
            if (tokens[i].Equals("config", StringComparison.OrdinalIgnoreCase) ||
                tokens[i].Equals("/config", StringComparison.OrdinalIgnoreCase))
            {
                config = tokens[i + 1];
                break;
            }
        }
        return new NstImagePath(exe, config);
    }

    /// <summary>The file holding the settings: the appSettings file="..." target, or the main file itself.</summary>
    public static string ResolveSettingsFile(string mainConfigPath, string mainConfigXml)
    {
        var file = XDocument.Parse(mainConfigXml).Root?.Element("appSettings")?.Attribute("file")?.Value;
        if (string.IsNullOrWhiteSpace(file))
        {
            return mainConfigPath;
        }
        return Path.IsPathRooted(file) ? file : Path.Combine(Path.GetDirectoryName(mainConfigPath)!, file);
    }

    public static bool? ReadEnableTaskScheduler(string settingsXml)
    {
        var root = XDocument.Parse(settingsXml).Root;
        var appSettings = root?.Name.LocalName == "appSettings" ? root : root?.Element("appSettings");
        var value = appSettings?.Elements("add")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("key"), "EnableTaskScheduler", StringComparison.OrdinalIgnoreCase))
            ?.Attribute("value")?.Value;
        return bool.TryParse(value, out var b) ? b : null;
    }

    /// <summary>
    /// NavAdminTool.ps1 for this instance: explicit Installation:AdminToolPath, else the one next to the instance's own
    /// server exe, else the configured Installation:Version folder. Never guesses a version: 1.1.0 took the newest
    /// installed folder, which caused "27.0 tool vs 28.0 instance" errors.
    /// </summary>
    public static (string? Path, string Source) ResolveAdminToolPath(
        BCHealthMonitor.Configuration.BCInstallationOptions install, string? exePath, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(install.AdminToolPath))
        {
            return (install.AdminToolPath, "Installation:AdminToolPath");
        }

        if (!string.IsNullOrEmpty(exePath) && System.IO.Path.GetDirectoryName(exePath) is { } dir)
        {
            var own = System.IO.Path.Combine(dir, "NavAdminTool.ps1");
            if (exists(own))
            {
                return (own, "the instance's own Service folder");
            }
        }

        if (!string.IsNullOrWhiteSpace(install.Version))
        {
            var byVersion = System.IO.Path.Combine(
                @"C:\Program Files\Microsoft Dynamics 365 Business Central", install.Version.Trim(), "Service", "NavAdminTool.ps1");
            if (exists(byVersion))
            {
                return (byVersion, "Installation:Version");
            }
        }

        return (null, $"NavAdminTool.ps1 not found next to {exePath ?? "the instance's server exe"}; set Installation:AdminToolPath");
    }

    /// <summary>Parses a file version like "28.0.46665.0"; null when missing or invalid.</summary>
    public static Version? ParseVersion(string? fileVersion) =>
        Version.TryParse(fileVersion?.Trim(), out var v) ? v : null;

    private static List<string> Tokenize(string commandLine)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}
