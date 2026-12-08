namespace BCHealthMonitor.Configuration;

/// <summary>
/// Strategy for checking BC service availability
/// </summary>
public enum HealthCheckStrategy
{
    /// <summary>
    /// Auto-fallback chain: HTTP → TCP (if configured) → Service → PerfCounter
    /// Returns first successful check or last failure
    /// </summary>
    Auto,
    
    /// <summary>
    /// HTTP endpoint check only (OData/API metadata)
    /// </summary>
    Http,
    
    /// <summary>
    /// TCP port connectivity check only (requires TcpPort configured)
    /// </summary>
    Tcp,
    
    /// <summary>
    /// Windows Service status check only
    /// </summary>
    Service,
    
    /// <summary>
    /// BC Performance Counter check only (proves BC is processing)
    /// </summary>
    PerfCounter,
    
    /// <summary>
    /// Combined deep health: HTTP + Service + PerfCounter must ALL pass
    /// </summary>
    Combined
}

public class HealthMonitorOptions
{
    public ServerOptions Server { get; set; } = new();
    public BCInstanceOptions BCInstance { get; set; } = new();
    public LoggingOptions Logging { get; set; } = new();
    public TelemetryOptions Telemetry { get; set; } = new();
    public McpOptions Mcp { get; set; } = new();
}

/// <summary>MCP server at /mcp for AI agents (docs/MCP_SERVER.md). Every call needs the X-Api-Key header.</summary>
public class McpOptions
{
    /// <summary>Map /mcp at all. Default off.</summary>
    public bool Enabled { get; set; }

    /// <summary>Also offer the scheduler control tools (two-step confirmation before a BC restart). Default off.</summary>
    public bool AllowControl { get; set; }
}

/// <summary>Optional OpenTelemetry (OTLP) export of the metrics and logs, e.g. to an OpenTelemetry Collector,
/// Grafana or Azure Monitor. /metrics (Prometheus) works without it.</summary>
public class TelemetryOptions
{
    /// <summary>OTLP endpoint, e.g. http://otel-collector:4317 (grpc) or http://otel-collector:4318 (http/protobuf).
    /// Empty (default) = no OTLP export.</summary>
    public string OtlpEndpoint { get; set; } = "";

    /// <summary>"grpc" (default) or "http/protobuf".</summary>
    public string OtlpProtocol { get; set; } = "grpc";

    /// <summary>Extra headers, e.g. "Authorization=Basic xyz" (comma-separated key=value pairs).</summary>
    public string OtlpHeaders { get; set; } = "";

    /// <summary>How often metrics are pushed.</summary>
    public int ExportIntervalSeconds { get; set; } = 30;

    /// <summary>Also send the logs (everything that goes to the log file) over OTLP.</summary>
    public bool ExportLogs { get; set; } = true;

    public bool OtlpEnabled => !string.IsNullOrWhiteSpace(OtlpEndpoint);
    public bool IsHttpProtobuf => OtlpProtocol.Trim().Equals("http/protobuf", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="OtlpHeaders"/> as a dictionary ("a=1,b=2"); entries without '=' are ignored. Keys and values are
    /// percent-decoded, as the OpenTelemetry SDK does for the metrics, so both signals send the same header.
    /// </summary>
    public Dictionary<string, string> HeaderDictionary() => OtlpHeaders
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(pair => pair.Split('=', 2, StringSplitOptions.TrimEntries))
        .Where(kv => kv.Length == 2 && kv[0].Length > 0)
        .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => Uri.UnescapeDataString(kv[1]));
}

public class ServerOptions
{
    public int Port { get; set; } = 5080;
    public int CacheDurationSeconds { get; set; } = 5;
    public int StartupDelaySeconds { get; set; } = 20;

    /// <summary>
    /// Address Kestrel listens on: "*" (default, all addresses), "localhost", or an IP address.
    /// </summary>
    public string BindAddress { get; set; } = "*";

    /// <summary>
    /// Key required in the X-Api-Key header for state-changing endpoints (POST/DELETE /scheduler/...).
    /// Empty = those endpoints are disabled. Read-only endpoints never need it.
    /// </summary>
    public string ApiKey { get; set; } = "";
}

public class BCInstanceOptions
{
    public string Name { get; set; } = "BC";
    public string BaseUrl { get; set; } = "http://localhost:7048/BC";
    
    /// <summary>
    /// Path (relative to BaseUrl) of the deep check: an authenticated request that proves BC serves requests.
    /// Default /ODataV4/Company (light). /ODataV4/$metadata also works but costs ~0.4-1.4 s per call.
    /// </summary>
    public string HealthEndpoint { get; set; } = "/ODataV4/Company";

    /// <summary>No effect since 1.2.0 (probes are fixed tiers, see Probes and docs/HEALTH_PROBES.md).</summary>
    public HealthCheckStrategy Strategy { get; set; } = HealthCheckStrategy.Auto;

    /// <summary>No effect since 1.2.0: a TCP connect is not instance-specific when instances share a port.</summary>
    public int? TcpPort { get; set; }

    /// <summary>
    /// Windows service name, with or without the MicrosoftDynamicsNavServer$ prefix. Empty = derived from Name.
    /// </summary>
    public string ServiceName { get; set; } = "";

    /// <summary>No effect since 1.2.0; see Probes for the per-tier timeouts.</summary>
    public int HealthCheckTimeoutSeconds { get; set; } = 5;

    /// <summary>Background probe tiers, timeouts and capacity rules (docs/HEALTH_PROBES.md).</summary>
    public ProbeOptions Probes { get; set; } = new();
    
    public string SqlConnectionString { get; set; } = "";
    public List<string> TenantDatabases { get; set; } = new();

    /// <summary>
    /// Multitenant only: the application database, which holds [Server Instance]. Substituted for {database} in
    /// SqlConnectionString. When empty in a multitenant setup, sessions are filtered by instance name + computer
    /// only (orphaned rows of crashed instances with the same name are then still counted).
    /// </summary>
    public string ApplicationDatabase { get; set; } = "";

    /// <summary>
    /// Value of [Server Computer Name] for this node's sessions. Default: this machine's name.
    /// </summary>
    public string ServerComputerName { get; set; } = "";
    public ThresholdOptions Thresholds { get; set; } = new();
    public SchedulerControlOptions SchedulerControl { get; set; } = new();
    public BCInstallationOptions Installation { get; set; } = new();
}

public class BCInstallationOptions
{
    /// <summary>
    /// Installation type: "Standard" or "LSUpdateService"
    /// </summary>
    public string Type { get; set; } = "Standard";
    
    /// <summary>
    /// For Standard installation: BC version folder name (e.g., "240", "270")
    /// If empty, will try to auto-detect
    /// </summary>
    public string Version { get; set; } = "";
    
    /// <summary>
    /// For Standard installation: Custom path to NavAdminTool.ps1
    /// If empty, uses default: C:\Program Files\Microsoft Dynamics 365 Business Central\{Version}\Service\NavAdminTool.ps1
    /// </summary>
    public string AdminToolPath { get; set; } = "";
    
    /// <summary>
    /// For LSUpdateService: Path to GoCurrentServer module (usually auto-loaded)
    /// </summary>
    public string GocModulePath { get; set; } = "";
}

public class ThresholdOptions
{
    /// <summary>
    /// CPU usage thresholds. Warning triggers Degraded, Max triggers Unhealthy.
    /// </summary>
    public ResourceThreshold Cpu { get; set; } = new() { Warning = 70, Max = 85 };
    
    /// <summary>
    /// Memory usage thresholds. Warning triggers Degraded, Max triggers Unhealthy.
    /// </summary>
    public ResourceThreshold Memory { get; set; } = new() { Warning = 75, Max = 90 };
    
    public SessionThresholdOptions ClientSessions { get; set; } = new() { Warning = 100, Max = 200 };
    public SessionThresholdOptions WebServiceSessions { get; set; } = new() { Warning = 56, Max = 80 };
    public SessionThresholdOptions TotalSessions { get; set; } = new() { Warning = 200, Max = 250 };
}

/// <summary>
/// Threshold configuration with warning (Degraded) and max (Unhealthy) levels
/// </summary>
public class ResourceThreshold
{
    /// <summary>
    /// Warning threshold - triggers Degraded status (still returns 200 OK)
    /// </summary>
    public int Warning { get; set; }
    
    /// <summary>
    /// Maximum threshold - triggers Unhealthy status (returns 503)
    /// </summary>
    public int Max { get; set; }
}

public class SessionThresholdOptions
{
    /// <summary>
    /// Warning threshold - triggers Degraded status and blocks new web service connections
    /// </summary>
    public int? Warning { get; set; }
    
    /// <summary>
    /// Maximum threshold - triggers Unhealthy status
    /// </summary>
    public int Max { get; set; }
}

public class SchedulerControlOptions
{
    /// <summary>
    /// Turns business-hours scheduler control on. Default false (since 1.2.0): an upgraded or new install never
    /// starts changing BC on its own.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// EnableTaskScheduler only takes effect after a BC service restart. The monitor restarts the BC service only
    /// when this is true (automatic and confirmed manual changes). Default false.
    /// </summary>
    public bool AllowRestart { get; set; } = false;

    public BusinessHoursOptions BusinessHours { get; set; } = new();

    /// <summary>The scheduler is switched off this many minutes before business hours start (users arrive at Start).</summary>
    public int DisableLeadMinutes { get; set; } = 30;

    /// <summary>Automatic restarts only happen when client sessions are at or below this number (after draining).</summary>
    public int MaxClientSessionsForRestart { get; set; } = 0;

    /// <summary>Seconds the node reports "Draining" (503) to the load balancer before the restart.</summary>
    public int DrainSeconds { get; set; } = 30;

    /// <summary>How long to wait for BC to answer again after the restart before halting automatic control.</summary>
    public int RestartTimeoutSeconds { get; set; } = 600;

    /// <summary>At most this many BC restarts by the monitor in any 24 hours.</summary>
    public int MaxRestartsPerDay { get; set; } = 4;

    /// <summary>
    /// Farm safety: refuse to restart unless at least this many other nodes of the same instance are registered as
    /// running in [Server Instance]. 0 = no check (single node). Restart windows of nodes must not overlap.
    /// </summary>
    public int RequiredOtherRunningNodes { get; set; } = 0;

    /// <summary>How long a manual change confirmation token stays valid.</summary>
    public int ConfirmationMinutes { get; set; } = 5;

    /// <summary>Where overrides, the restart log and halt state are kept. Default: scheduler-state.json next to the exe.</summary>
    public string StateFile { get; set; } = "";
}

public class BusinessHoursOptions
{
    public string Start { get; set; } = "08:00";
    public string End { get; set; } = "20:00";
    /// <summary>Default when none are configured; configured days replace it (see OptionsRegistration).</summary>
    public List<string> Days { get; set; } = new() { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
    public string Timezone { get; set; } = "Europe/Bucharest";

    public TimeOnly StartTime => TimeOnly.Parse(Start);
    public TimeOnly EndTime => TimeOnly.Parse(End);

    /// <summary>False when <see cref="Timezone"/> is not a known Windows/IANA zone; restarts are then refused.</summary>
    public bool TimezoneIsValid
    {
        get
        {
            try { TimeZoneInfo.FindSystemTimeZoneById(Timezone); return true; }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return false; }
        }
    }

    public bool IsBusinessHours(DateTime utcNow)
    {
        DateTime localTime;
        try
        {
            localTime = TimeZoneInfo.ConvertTimeFromUtc(utcNow, TimeZoneInfo.FindSystemTimeZoneById(Timezone));
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            // Unknown zone: the machine's local time (restarts are refused anyway, see TimezoneIsValid), same Days rule.
            localTime = utcNow.ToLocalTime();
        }

        var currentDay = localTime.DayOfWeek.ToString()[..3];
        if (!Days.Contains(currentDay, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var currentTime = TimeOnly.FromDateTime(localTime);
        return currentTime >= StartTime && currentTime < EndTime;
    }
}

public class LoggingOptions
{
    public bool EventLog { get; set; } = false;
    public string FilePath { get; set; } = @"C:\Logs\BCHealthMonitor\";
}
