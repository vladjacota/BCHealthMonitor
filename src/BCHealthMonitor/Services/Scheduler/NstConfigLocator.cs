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
