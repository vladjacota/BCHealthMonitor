namespace BCHealthMonitor.Configuration;

/// <summary>
/// Background health probes. Health endpoints never do I/O; they answer from the latest results of these tiers.
/// Defaults derive from HAProxy (2 s / 2 s / fall 3) and NetScaler (5 s / 2 s / retries 3), see docs/HEALTH_PROBES.md.
/// </summary>
public class ProbeOptions
{
    /// <summary>Fast tier (decides readiness): service status + anonymous request to the instance's $metadata.</summary>
    public int FastIntervalSeconds { get; set; } = 2;

    /// <summary>Timeout of the fast tier's HTTP request.</summary>
    public int FastTimeoutMs { get; set; } = 1000;

    /// <summary>
    /// Fast-tier timeouts in a row before "BC does not answer". A slow-but-alive BC under peak load must not drop
    /// every node in one round; definitive answers (stopped, 503, 404, refused) count at once.
    /// </summary>
    public int FastTimeoutsBeforeDown { get; set; } = 2;

    /// <summary>
    /// Accept any TLS certificate for the probes (HTTPS BaseUrl with a self-signed or untrusted service-tier
    /// certificate). Default false: a certificate problem makes the node not ready, with the reason shown.
    /// </summary>
    public bool AcceptAnyServerCertificate { get; set; } = false;

    /// <summary>Medium tier: SQL session counts, CPU, memory.</summary>
    public int MediumIntervalSeconds { get; set; } = 5;

    /// <summary>SQL connect timeout for the session queries (SqlClient's default is 15 s).</summary>
    public int SqlConnectTimeoutSeconds { get; set; } = 2;

    /// <summary>SQL command timeout for the session queries.</summary>
    public int SqlCommandTimeoutSeconds { get; set; } = 2;

    /// <summary>Deep tier interval while it passes. While failing, and before the first pass, it runs at the fast interval.</summary>
    public int DeepIntervalSeconds { get; set; } = 30;

    /// <summary>Timeout of the deep tier's authenticated request.</summary>
    public int DeepTimeoutSeconds { get; set; } = 5;

    /// <summary>Consecutive deep-check failures before the node is not ready.</summary>
    public int DeepFailuresBeforeNotReady { get; set; } = 2;

    /// <summary>Fast-tier result older than this -> not ready (a stuck monitor removes only its own node).</summary>
    public int StaleAfterSeconds { get; set; } = 10;

    /// <summary>SQL session counts older than this no longer enforce capacity (503); they only warn.</summary>
    public int SessionCountsMaxAgeSeconds { get; set; } = 60;

    /// <summary>
    /// Hysteresis for capacity: a node taken out at a threshold comes back only below threshold minus this percentage
    /// (at least 1 session), so it doesn't flap around the threshold.
    /// </summary>
    public int RecoveryMarginPercent { get; set; } = 10;

    /// <summary>Optional BC tenant for the deep check (multitenant instances), e.g. "default" or "master".</summary>
    public string Tenant { get; set; } = "";
}
