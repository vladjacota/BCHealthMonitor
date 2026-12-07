using System.ComponentModel;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace BCHealthMonitor.Mcp;

/// <summary>
/// Read-only MCP tools: what this BC node is doing now and why (docs/MCP_SERVER.md). All but
/// <see cref="GetRecentProblems"/> answer from the same in-memory state as the load-balancer endpoints and /status.
/// </summary>
[McpServerToolType]
public sealed class NodeTools(
    IHealthSnapshotStore store,
    IOptions<HealthMonitorOptions> options,
    IStartupStateService startup,
    IDrainState drain,
    ISchedulerControlService scheduler,
    IBcInstanceInfo instance,
    TimeProvider time)
{
    private BCInstanceOptions Bc => options.Value.BCInstance;

    private EndpointAnswer Answer(LbEndpoint endpoint, HealthSnapshot snapshot, DateTimeOffset now) =>
        EndpointAnswer.For(endpoint, snapshot, now, Bc, startup.IsStartupComplete, drain.Reason);

    [McpServerTool(Name = "get_node_status", Title = "Node status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Is this Business Central node taking traffic, and if not, why? Returns READY / NOT READY / STARTING / " +
                 "DRAINING with the reason, whether it is IN or OUT of the web client and web services load-balancer " +
                 "pools (with the reason), how old the probe data is, and every check that is not passing. " +
                 "Same decision the load balancer sees on /health/*.")]
    public object GetNodeStatus()
    {
        var snapshot = store.Current;
        var now = time.GetUtcNow();
        var (state, reason) = Answer(LbEndpoint.Ready, snapshot, now).NodeState();

        object Pool(string name, string path, LbEndpoint endpoint)
        {
            var answer = Answer(endpoint, snapshot, now);
            return new { pool = name, endpoint = path, @in = answer.InRotation, http_status = answer.StatusCode, reason = answer.InRotation ? null : $"{answer.State}: {answer.Reason}" };
        }

        // Diagnostics straight from the evaluator, not from the endpoint answers: those carry no checks while starting
        // or draining, and no endpoint uses total sessions.
        var c = snapshot.Capacity;
        var t = Bc.Thresholds;
        // affects_pools: which pools the check can take the node out of (as HealthEvaluator composes them).
        string[] both = ["web client", "web services"], client = ["web client"], webServices = ["web services"], none = [];
        var notPassing = new (string Name, CheckResult Check, string[] Pools)[]
            {
                ("bc_health", HealthEvaluator.Bc(snapshot, now, Bc.Probes), both),
                ("cpu", HealthEvaluator.Cpu(c, t), none),
                ("memory", HealthEvaluator.Memory(c, t), none),
                ("client_sessions", HealthEvaluator.ClientSessions(c, t, now, Bc.Probes), client),
                ("client_protection", HealthEvaluator.ClientProtection(c, t, now, Bc.Probes), webServices),
                ("webservice_sessions", HealthEvaluator.WebServiceSessions(c, t, now, Bc.Probes), webServices),
                ("total_sessions", HealthEvaluator.TotalSessions(c, t, now, Bc.Probes), none)
            }
            .Where(x => x.Check.Status != HealthStatus.Healthy)
            .Select(x => new
            {
                check = x.Name,
                status = x.Check.Status.ToString(),
                message = x.Check.Message,
                value = x.Check.Value,
                warning = x.Check.Warning,
                max = x.Check.Max,
                affects_pools = x.Pools,
                note = x.Pools.Length == 0 ? "information only: this check never takes the node out of a pool" : null
            })
            .ToList();

        return new
        {
            instance = Bc.Name,
            server = Environment.MachineName,
            state,
            reason,
            data_age_seconds = snapshot.Fast is { } f ? Math.Round((now - f.At).TotalSeconds, 1) : (double?)null,
            pools = new[]
            {
                Pool("web client", "/health/client", LbEndpoint.Client),
                Pool("web services", "/health/webservices", LbEndpoint.WebServices)
            },
            not_passing = notPassing,
            checked_at = now
        };
    }

    [McpServerTool(Name = "get_capacity", Title = "Session capacity", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("How close is this node to being taken out of a pool for capacity? Client, web service and total " +
                 "sessions against their Warning and Max thresholds, where the counts come from (SQL, or the performance " +
                 "counter fallback, which only warns), and CPU and memory (warn-only).")]
    public object GetCapacity()
    {
        var snapshot = store.Current;
        var now = time.GetUtcNow();
        var c = snapshot.Capacity;
        var t = Bc.Thresholds;

        static object Check(CheckResult r) => new { value = r.Value, warning = r.Warning, max = r.Max, status = r.Status.ToString(), message = r.Message };

        return new
        {
            source = c?.Sessions?.Source,
            capacity_enforced = HealthEvaluator.CapacityEnforced(c, now, Bc.Probes),
            sql_counts_age_seconds = c?.SqlCountsAt is { } sqlAt ? Math.Round((now - sqlAt).TotalSeconds, 1) : (double?)null,
            session_error = c?.SessionError,
            client_sessions = Check(HealthEvaluator.ClientSessions(c, t, now, Bc.Probes)),
            web_service_sessions = Check(HealthEvaluator.WebServiceSessions(c, t, now, Bc.Probes)),
            total_sessions = Check(HealthEvaluator.TotalSessions(c, t, now, Bc.Probes)),
            background_sessions = c?.Sessions?.Background,
            cpu_percent = Check(HealthEvaluator.Cpu(c, t)),
            memory_percent = Check(HealthEvaluator.Memory(c, t)),
            note = "Capacity takes a node out (HTTP 503) only on fresh SQL counts; CPU and memory only warn."
        };
    }

    [McpServerTool(Name = "get_bc_status", Title = "Business Central status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Is the Business Central service tier running and serving requests? The fast probe (service state and " +
                 "an anonymous request to the instance's own URL, every 2 s) and the deep check (an authenticated request, " +
                 "every 30 s while passing): result, detail, consecutive failures, age and latency; plus the BC version.")]
    public object GetBcStatus()
    {
        var snapshot = store.Current;
        var now = time.GetUtcNow();
        return new
        {
            bc_version = instance.Cached?.Version?.ToString(),
            service_name = instance.Cached?.ServiceName,
            base_url = Bc.BaseUrl,
            verdict = HealthEvaluator.Bc(snapshot, now, Bc.Probes).Message,
            fast = snapshot.Fast is not { } f ? null : new
            {
                service_running = f.ServiceRunning,
                bc_answers = f.BcAnswers,
                detail = f.Detail,
                latency_ms = f.LatencyMs,
                consecutive_timeouts = f.ConsecutiveTimeouts,
                age_seconds = Math.Round((now - f.At).TotalSeconds, 1)
            },
            deep = snapshot.Deep is not { } d ? null : new
            {
                outcome = d.Outcome.ToString(),
                detail = d.Detail,
                consecutive_failures = d.ConsecutiveFailures,
                ever_passed = d.EverPassed,
                latency_ms = d.LatencyMs,
                age_seconds = Math.Round((now - d.At).TotalSeconds, 1)
            }
        };
    }

    [McpServerTool(Name = "get_scheduler_state", Title = "Task scheduler state", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The BC task scheduler on this node: the value the running service uses (or that it is not verified), " +
                 "what it should be (business hours or an override), whether a BC restart is pending to get there, " +
                 "whether automatic control is halted, a restart in progress, restarts in the last 24 hours, and the reason.")]
    public object GetSchedulerState()
    {
        var s = scheduler.GetCachedState();
        return new
        {
            running = s.Effective is { } e ? (e ? "on" : "off") : s.Configured is { } c ? $"{(c ? "on" : "off")} (configured value; running value not verified)" : "unknown",
            should_be = s.Desired ? "on" : "off",
            restart_pending = s.RestartPending,
            control_enabled = s.ControlEnabled,
            allow_restart = s.AllowRestart,
            is_business_hours = s.IsBusinessHours,
            override_active = s.OverrideActive,
            override_type = s.OverrideType?.ToString(),
            override_expires = s.OverrideExpires,
            halted = s.Halted,
            operation_in_progress = s.Operation,
            restarts_last_24h = s.RestartsLast24h,
            last_restart = s.LastRestart,
            reason = s.Reason
        };
    }

    [McpServerTool(Name = "get_recent_problems", Title = "Recent warnings and errors", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The monitor's most recent warnings and errors, newest first (kept in memory since the monitor started; " +
                 "the log file has the full history). Explains why the node went out of rotation, why a restart was " +
                 "blocked, which session source failed, and so on.")]
    public object GetRecentProblems(
        [Description("How many entries to return (1-200, default 20).")] int max = 20,
        [Description("Only entries from the last N minutes (default: all kept).")] int? sinceMinutes = null)
    {
        var since = sinceMinutes is { } m ? time.GetUtcNow().AddMinutes(-Math.Max(0, m)) : (DateTimeOffset?)null;
        var problems = RecentProblems.Instance.Latest(max, since)
            .Select(p => new { at = p.At, level = p.Level, message = p.Message, exception = p.Exception })
            .ToList();
        return new { count = problems.Count, problems };
    }

    [McpServerTool(Name = "get_configuration", Title = "Monitor configuration", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The monitor's effective settings for this node: instance and URL, probe intervals and timeouts, " +
                 "session/CPU/memory thresholds, scheduler business hours and restart rules. Never includes secrets " +
                 "(API key, SQL connection string, OTLP headers).")]
    public object GetConfiguration()
    {
        var o = options.Value;
        var sc = Bc.SchedulerControl;
        return new
        {
            instance = Bc.Name,
            base_url = Bc.BaseUrl,
            deep_check_path = ProbeRules.DeepPath(Bc.HealthEndpoint),
            tenant = Bc.Probes.Tenant,
            sql = SqlSummary(Bc.SqlConnectionString, Bc.TenantDatabases, Bc.ApplicationDatabase),
            probes = Bc.Probes,
            thresholds = Bc.Thresholds,
            scheduler_control = new
            {
                sc.Enabled,
                sc.AllowRestart,
                business_hours = new { sc.BusinessHours.Start, sc.BusinessHours.End, sc.BusinessHours.Days, sc.BusinessHours.Timezone },
                sc.DisableLeadMinutes,
                sc.MaxClientSessionsForRestart,
                sc.MaxRestartsPerDay,
                sc.RequiredOtherRunningNodes
            },
            server = new { o.Server.Port, o.Server.BindAddress, api_key_set = !string.IsNullOrEmpty(o.Server.ApiKey) },
            mcp = new { o.Mcp.Enabled, o.Mcp.AllowControl },
            telemetry = new { otlp_endpoint = o.Telemetry.OtlpEndpoint, o.Telemetry.OtlpProtocol, otlp_headers_set = !string.IsNullOrWhiteSpace(o.Telemetry.OtlpHeaders) }
        };
    }

    /// <summary>Server and databases only: a connection string can hold a password.</summary>
    public static object SqlSummary(string connectionString, IReadOnlyCollection<string>? tenantDatabases, string applicationDatabase)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new { configured = false };
        }

        string? server, database;
        try
        {
            var parsed = new SqlConnectionStringBuilder(connectionString.Replace("{database}", "x", StringComparison.OrdinalIgnoreCase));
            server = parsed.DataSource;
            // Single database (no tenant list): the connection string's own database is the one queried.
            var placeholder = connectionString.Contains("{database}", StringComparison.OrdinalIgnoreCase);
            database = tenantDatabases is { Count: > 0 } || placeholder || string.IsNullOrEmpty(parsed.InitialCatalog) ? null : parsed.InitialCatalog;
        }
        catch (ArgumentException)
        {
            server = database = null; // malformed: say so without echoing it
        }

        return new { configured = true, server, database, tenant_databases = tenantDatabases, application_database = applicationDatabase };
    }
}
