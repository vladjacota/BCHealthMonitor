# BC Health Monitor

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/platform-Windows-lightgrey.svg)](https://www.microsoft.com/windows)

A Windows Service that provides health monitoring and task scheduler control for Microsoft Dynamics 365 Business Central on-premise installations.

## Overview

BC Health Monitor enables load balancer integration and proactive monitoring for BC on-premise environments. Since Business Central on-premise has no native `/health` endpoint, this service provides multiple strategies to detect BC availability and exposes standardized health endpoints for infrastructure integration.

## Features

- **Health Endpoints** for load balancer integration
  - `/health/client` - Web Client session health
  - `/health/webservices` - OData/SOAP/API health (with client protection)
  - `/health/scheduler` - Task scheduler availability
  - `/health` - Aggregate health
  - `/health/details` - Detailed diagnostics

- **Multi-Strategy BC Availability Checking**
  - Auto-fallback chain: HTTP → TCP → Service → PerfCounter
  - Configurable strategies for different environments
  - Automatic service discovery

- **Task Scheduler Control**
  - Automatic enable/disable based on business hours
  - Manual override with optional duration
  - REST API for remote control

- **Monitoring**
  - `/metrics` - Prometheus-format metrics
  - `/mcp` - optional MCP server for AI agents (read-only tools; scheduler control opt-in), behind the API key
  - `/status` - status page for operators (auto-refresh 10 s): READY / NOT READY with the reason and data age,
    web client and web services pool IN / OUT with the reason, session capacity, BC version and deep check,
    scheduler, and only the checks that are not passing. Answers from memory (no I/O), ~2 KB, no JavaScript
  - Windows Event Log integration
  - File logging with rotation

## Health Status Levels

| Status | HTTP | `health` | Meaning |
|--------|------|----------|---------|
| **Healthy** | `200` | `pass` | In rotation |
| **Degraded** | `200` | `warn` | In rotation, something to look at (CPU, memory, session warning level) |
| **Unhealthy** | `503` | `fail` | Out of rotation |

Every answer is **503 when out of rotation, never 504**, and carries `data_age_ms`: endpoints answer from
background probes (see [How the checks work](#how-the-checks-work)), typically in 1-30 ms.

## Health Check Logic

### How the checks work

The monitor probes in the background, in three independent tiers; endpoints never wait on BC or SQL.
Rationale and measurements: [`docs/HEALTH_PROBES.md`](docs/HEALTH_PROBES.md).

| Tier | Every | Checks |
|------|-------|--------|
| Fast | 2 s | Windows service running + anonymous `GET <BaseUrl>/ODataV4/$metadata` (401/2xx = BC answers). Instance-specific even when instances share a port. |
| Medium | 5 s | SQL session counts (2 s timeouts), CPU, memory |
| Deep | 30 s while passing, 2 s while failing | Authenticated `GET <BaseUrl><HealthEndpoint>` (default `/ODataV4/Company`): proves BC serves requests (e.g. catches an expired license) |

A node is **ready** when the fast tier is fresh (< 10 s), the service runs, BC answers, and the deep check has
passed at least once and has not failed twice in a row. The deep check needs the monitor's account to be a BC
user; otherwise BC answers 401 and only "BC answers" is verified (logged at startup).

### `/health/ready` (recommended for load balancers)

Ready = BC answers and serves requests (above), not draining. No capacity rules. `503` while starting.

### `/health/client` (web client load balancer)

`503` when not ready, or when **client sessions reached `Max`** (back in only below `Max` minus
`RecoveryMarginPercent`, so it does not flap). `200` + `warn` for CPU/memory over Warning, sessions over Warning.

### `/health/webservices` (API load balancer)

`503` when not ready, when **client sessions reached Warning** (protects POS/client capacity) or **web service
sessions reached `Max`**, both with hysteresis.

**Capacity only takes a node out on fresh SQL counts.** When SQL is unreachable, every node falls back to other
sources at the same moment, so capacity then only warns: a SQL outage never takes healthy nodes out. **CPU and
memory never take a node out** (they hit all nodes at once); they show as `warn` and in metrics.

### `/health/scheduler` (for monitoring)

`200` when the scheduler runs outside business hours; `503` otherwise or when BC is not ready.

### `/health/live`

`200` while the monitor process answers. Checks nothing else.

## Configuration

Edit `appsettings.json`:

```json
{
  "Server": {
    "Port": 5080,
    "BindAddress": "*",
    "ApiKey": ""
  },
  "BCInstance": {
    "Name": "BC",
    "BaseUrl": "http://localhost:7048/BC",
    "HealthEndpoint": "/ODataV4/Company",
    "ServiceName": "",
    "SqlConnectionString": "Server=localhost;Database={database};Integrated Security=true;TrustServerCertificate=true",
    "TenantDatabases": ["Tenant1", "Tenant2"],
    "ApplicationDatabase": "AppDb",
    "ServerComputerName": "",
    "Thresholds": {
      "Cpu": { "Warning": 70, "Max": 85 },
      "Memory": { "Warning": 75, "Max": 90 },
      "ClientSessions": {
        "Warning": 100,
        "Max": 200
      },
      "WebServiceSessions": {
        "Warning": 56,
        "Max": 80
      },
      "TotalSessions": {
        "Warning": 200,
        "Max": 250
      }
    },
    "Installation": {
      "Type": "Standard",
      "Version": "",
      "AdminToolPath": "",
      "GocModulePath": ""
    },
    "SchedulerControl": {
      "Enabled": false,
      "AllowRestart": false,
      "BusinessHours": {
        "Start": "08:00",
        "End": "20:00",
        "Days": ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat"],
        "Timezone": "Europe/Bucharest"
      },
      "DisableLeadMinutes": 30,
      "MaxClientSessionsForRestart": 0,
      "DrainSeconds": 30,
      "RestartTimeoutSeconds": 600,
      "MaxRestartsPerDay": 4,
      "RequiredOtherRunningNodes": 0,
      "ConfirmationMinutes": 5,
      "StateFile": ""
    }
  },
  "Logging": {
    "EventLog": false,
    "FilePath": "C:\\Logs\\BCHealthMonitor\\"
  }
}
```

### Threshold Configuration

| Resource | Warning (Degraded) | Max (Unhealthy) | Notes |
|----------|-------------------|-----------------|-------|
| CPU | 70% | 85% | Early warning before saturation |
| Memory | 75% | 90% | Memory pressure indication |
| Client Sessions | 100 | 200 | Warning also blocks web service traffic |
| WebService Sessions | 56 (~70%) | 80 | Warning before blocking |
| Total Sessions | 200 (80%) | 250 | Global session pressure |

### Probe settings

```json
"BCInstance": {
  "BaseUrl": "http://localhost:9048/NMD-DEV-TST",
  "HealthEndpoint": "/ODataV4/Company",
  "Probes": {
    "FastIntervalSeconds": 2,
    "FastTimeoutMs": 1000,
    "FastTimeoutsBeforeDown": 2,
    "AcceptAnyServerCertificate": false,
    "MediumIntervalSeconds": 5,
    "SqlConnectTimeoutSeconds": 2,
    "SqlCommandTimeoutSeconds": 2,
    "DeepIntervalSeconds": 30,
    "DeepTimeoutSeconds": 5,
    "DeepFailuresBeforeNotReady": 2,
    "StaleAfterSeconds": 10,
    "SessionCountsMaxAgeSeconds": 60,
    "RecoveryMarginPercent": 10,
    "Tenant": ""
  }
}
```

- **BaseUrl**: the instance's OData base URL. `localhost` is probed as `127.0.0.1` (a refused `localhost`
  connection costs ~4 s on Windows).
- **HealthEndpoint**: deep-check path. The 1.1.0 default `/ODataV4/$metadata` (0.4-1.4 s per authenticated call) is
  replaced by `/ODataV4/Company` automatically; set another path to override.
- **FastTimeoutsBeforeDown**: a slow-but-alive BC (fast check timing out) only counts as down after this many
  timeouts in a row, so peak load on all nodes does not drop the farm. Stopped/503/404/refused count at once.
- **HTTPS BaseUrl**: the host name must match the service tier's certificate (`localhost` is only rewritten to
  `127.0.0.1` for plain HTTP). With a self-signed or untrusted certificate set `AcceptAnyServerCertificate: true`.
- **Probes:Tenant**: tenant for the deep check on multitenant instances (e.g. `default`).
- **No longer used since 1.2.0:** `Strategy`, `TcpPort`, `HealthCheckTimeoutSeconds`, `Server:CacheDurationSeconds`,
  and `Server:StartupDelaySeconds` for health (startup ends after the first fast and deep results). A warning is
  logged when `Strategy`/`TcpPort` are set.
- **ServiceName**: Windows service name, with or without the `MicrosoftDynamicsNavServer$` prefix. If empty, `MicrosoftDynamicsNavServer$<Name>`

### BC Installation Types

```json
"Installation": {
  "Type": "Standard",
  "Version": "",
  "AdminToolPath": "",
  "GocModulePath": ""
}
```

| Type | Description |
|------|-------------|
| `Standard` | Standard BC installation with NavAdminTool.ps1 |
| `LSUpdateService` | LS Update Service installation with GoCurrentServer module |

- **The instance itself is the source of truth:** the monitor reads the service's registry entry (no admin rights) and
  uses that instance's own `Microsoft.Dynamics.Nav.Server.exe` folder. Its file version is shown as `bc_version` on
  `/health/details` and the status page, and logged at startup.
- **AdminToolPath**: NavAdminTool.ps1 to use (Standard only). If empty: the one next to the instance's own server exe.
- **Version**: only a fallback when NavAdminTool.ps1 is not next to the server exe: the version folder under
  `C:\Program Files\Microsoft Dynamics 365 Business Central` (e.g. "250"). The monitor never guesses the newest
  installed version (1.1.0 did, and failed with "27.0 tool vs 28.0 instance").
- **GocModulePath**: Path to GoCurrentServer module for LSUpdateService installations.

### Configuration Notes

- **HealthEndpoint**: Use `/ODataV4/$metadata` (always available, no auth needed) or another OData/API endpoint
- **SqlConnectionString**: Use `{database}` placeholder - it will be replaced with each tenant database name
- **ApplicationDatabase** (multitenant only): the application database, which holds the list of running server
  instances. With it, leftover session rows of crashed or deleted instances are ignored. Leave empty for single tenant
- **ServerComputerName**: the computer name BC records for this node's sessions. Default: this machine's name
- **Warning threshold**: When ClientSessions exceed this value, `/health/webservices` returns 503 to protect POS capacity
- **Business Hours**: Scheduler is off during these hours (see [How scheduler control works](#how-scheduler-control-works))
- **BindAddress**: `*` (all addresses, default), `localhost`, or one IP address
- **ApiKey**: required in the `X-Api-Key` header for the scheduler control endpoints; empty disables them.
  Treat it as a secret: `install.ps1` limits the settings file to administrators and the service account
- **StartupDelaySeconds**: Wait time before health checks become active (allows BC to start)

## Upgrading to 1.2.0

Readiness now really checks BC: 1.1.0 fell back to "Windows service running", which hid configuration problems.
`upgrade.ps1` keeps your `appsettings.json`, so check these **before** upgrading, and **upgrade one node at a time**:

1. **Multitenant instances:** set `BCInstance:Probes:Tenant` to a mounted tenant (e.g. `default`). Without it the
   deep check gets "The tenant 'default' is not mounted or does not exist" and the node is not ready (logged as an
   error naming the setting).
2. **HTTPS BaseUrl:** the host must match the service tier's certificate, or set `Probes:AcceptAnyServerCertificate`.
3. **Account:** the deep check runs as the monitor's service account. If it is not a BC user, BC answers 401: the
   node is still ready, but an expired license or a BC that cannot serve requests is not detected (logged warning).
4. **Scheduler control:** `SchedulerControl:Enabled` and `AllowRestart` default to `false` (see scheduler section).
5. **API key:** set `Server:ApiKey` to re-enable the control endpoints.

`upgrade.ps1` waits up to 90 s for `/health/ready` and stops with the reason if the node is not ready. Fix that
before upgrading the next node. Settings no longer used: `Strategy`, `TcpPort`, `HealthCheckTimeoutSeconds`,
`Server:CacheDurationSeconds`, `Server:StartupDelaySeconds` (for health), `Logging:ApplicationInsights`.

**Metrics:** all `bc_health_*` names, labels and buckets are unchanged. The .NET-internal families that prometheus-net
exported by default (`microsoft_aspnetcore_*`, `system_runtime_*`, `system_net_*`, `private_internaldiagnostics_*`,
`prometheus_net_*` debug metrics) are no longer exported; `process_*`, `dotnet_collection_count_total`,
`dotnet_total_memory_bytes` and `prometheus_net_meteradapter_instruments_connected` remain.

## Session Data Sources

The service tries multiple sources in order:

1. **SQL** (fastest, full breakdown by session type). Counts only this node's sessions: rows whose
   `Server Instance Name` and `Server Computer Name` match this instance, and whose server instance is registered
   as running. Other service tiers sharing the database are not counted. Type mapping: `docs/CLIENT_TYPE_ENUM.md`
2. **Performance Counters** (total count only, no type breakdown)

## Installation

### Build

```powershell
dotnet publish -c Release -r win-x64 --self-contained
```

### Install as Windows Service

```powershell
# Create service
sc.exe create BCHealthMonitor `
    binPath="C:\Services\BCHealthMonitor\BCHealthMonitor.exe" `
    start=auto `
    obj="DOMAIN\BCServiceAccount"

# Set description
sc.exe description BCHealthMonitor "Business Central Health Monitor"

# Start service
sc.exe start BCHealthMonitor
```

### Firewall Rule

```powershell
New-NetFirewallRule -DisplayName "BC Health Monitor" `
    -Direction Inbound `
    -Protocol TCP `
    -LocalPort 5080 `
    -Action Allow
```

## API Reference

### Health Endpoints

```bash
GET http://localhost:5080/health/ready         # readiness for load balancers (BC answers and serves requests)
GET http://localhost:5080/health/live          # the monitor process answers
GET http://localhost:5080/health/client        # web client load balancer (readiness + client capacity)
GET http://localhost:5080/health/webservices   # API load balancer (readiness + client protection + WS capacity)
GET http://localhost:5080/health               # readiness + CPU/memory (warn only)
GET http://localhost:5080/health/scheduler     # scheduler state
GET http://localhost:5080/health/details       # everything, for troubleshooting
```

### Scheduler Control

Changing endpoints (`POST`, `DELETE`) need the `X-Api-Key` header with the value of `Server:ApiKey`.
If no key is configured they return 403 (disabled); a missing or wrong key returns 401. `GET` needs no key.
`install.ps1` generates a key on first install. After `upgrade.ps1` from 1.1.0, set `Server:ApiKey` yourself
in `appsettings.json` to re-enable the control endpoints.

```cmd
curl -X POST -H "X-Api-Key: <key>" "http://localhost:5080/scheduler/disable?duration=30m"
```

```bash
# Get current state (configured / effective / desired, restart pending, halt, restarts in 24 h)
GET http://localhost:5080/scheduler

# Turn on / off, permanently or for a duration (needs a confirmed BC restart, see below)
POST http://localhost:5080/scheduler/enable
POST http://localhost:5080/scheduler/enable?duration=2h
POST http://localhost:5080/scheduler/disable?duration=30m

# Clear the override AND a halt; automatic business-hours control resumes
DELETE http://localhost:5080/scheduler/override
```

`EnableTaskScheduler` only takes effect when the BC service restarts, so a manual change is two calls:

1. `POST /scheduler/disable` -> **428** with `confirm_token`, the number of client sessions that will be disconnected,
   and an expiry (`ConfirmationMinutes`, default 5). Nothing has changed yet.
2. `POST /scheduler/disable?confirm=<token>` -> **202**: BC restarts now (drain, write, restart, wait until BC
   answers). Follow progress with `GET /scheduler`.

Other answers: **200** no restart needed (override recorded), **409** refused (reason in `message`: e.g.
`AllowRestart` is false, halted, daily restart limit, farm check).

### How scheduler control works

The BC setting `EnableTaskScheduler` is not dynamically updatable: BC reads it at service start. The monitor
therefore restarts the BC service to change it, and only when `SchedulerControl:AllowRestart` is `true`.

- **Desired state:** off during business hours and `DisableLeadMinutes` before they start (users arrive at `Start`),
  on otherwise. An active manual override wins.
- **Automatic restarts** happen only outside business hours and only when this node has at most
  `MaxClientSessionsForRestart` client sessions. A missed window (users still connected) is skipped and shown as
  pending; BC is never restarted during business hours by the automatic loop.
- **Every restart:** health endpoints answer 503 "Draining" (`DrainSeconds`), sessions are re-checked (automatic
  only), `EnableTaskScheduler` is written, the service is restarted, the monitor waits until BC answers
  (`RestartTimeoutSeconds`), then reports healthy again. If the session check fails, nothing is written.
- **Guards:** at most `MaxRestartsPerDay` restarts in 24 h; one restart at a time. Any failure (access denied, BC
  not coming back, monitor restarted mid-restart) **halts** automatic control until `DELETE /scheduler/override`.
- **Farms: automatic restarts are not farm-safe yet.** All nodes use the same business-hours boundaries, so they would
  restart in the same minute. Set `AllowRestart` to `true` on one node at a time. `RequiredOtherRunningNodes` is only
  a coarse check (two nodes checking in the same minute both still see each other as running).
- **Watch for "restart pending":** the evening switch-on needs `MaxClientSessionsForRestart` (default 0) client
  sessions. Terminals that stay logged in overnight keep the scheduler off, so job queue entries don't run. Alert on
  `bc_health_scheduler_restart_pending == 1` for more than an hour.
- **Restart budget:** a temporary override (`?duration=`) costs two restarts (on, and back at expiry). A confirmed
  manual restart still drains for `DrainSeconds` first.
- **State** (override, restart log, halt) is kept in `scheduler-state.json` next to the exe (`StateFile`).
- The current value is read from the instance's `CustomSettings.config` (no PowerShell). Writing uses
  `Set-NAVServerConfiguration`, and restarting uses the Windows service, so the monitor's service account needs
  local admin rights for control (not for monitoring).

**Upgrading from 1.1.0:** `Enabled` now defaults to `false` and `AllowRestart` to `false`. A server whose
`appsettings.json` still says `"Enabled": true` keeps monitoring the schedule and logs "restart needed ... but
AllowRestart is false" instead of changing anything, until you set `AllowRestart` to `true`.

### Duration Format

- `30m` - 30 minutes
- `2h` - 2 hours
- `1d` - 1 day
- `2h30m` - 2 hours 30 minutes

### Monitoring

```bash
# Prometheus metrics
GET http://localhost:5080/metrics

# Status page (HTML)
GET http://localhost:5080/status
```

## Sample Response

```json
{
  "status": "Healthy",
  "timestamp": "2024-01-15T14:30:00Z",
  "duration_ms": 45,
  "cached": false,
  "checks": {
    "bc_health": {
      "status": "Healthy",
      "latency_ms": 12,
      "message": "HTTP 200 OK",
      "source": "http"
    },
    "cpu": {
      "status": "Healthy",
      "value": 34.5,
      "warning": 70,
      "max": 85
    },
    "memory": {
      "status": "Degraded",
      "value": 78.0,
      "warning": 75,
      "max": 90
    },
    "client_sessions": {
      "status": "Healthy",
      "value": 45,
      "warning": 100,
      "max": 200,
      "source": "sql"
    }
  }
}
```

### Detailed Health Response

`/health/details` returns additional information:

```json
{
  "status": "Healthy",
  "instance_name": "BC",
  "server_name": "BCSERVER01",
  "uptime": "2.14:30:45",
  "version": "1.0.0",
  "sessions": {
    "web_client": 45,
    "web_service": 12,
    "background": 8,
    "total": 65,
    "source": "sql"
  },
  "scheduler": {
    "enabled": false,
    "is_business_hours": true,
    "override_active": false,
    "reason": "Business hours: scheduler disabled"
  },
  "system": {
    "cpu_percent": 34.5,
    "memory_percent": 62.0,
    "memory_available_mb": 8192,
    "memory_total_mb": 16384
  },
  "checks": { ... }
}
```

## Prometheus Metrics

| Metric | Description |
|--------|-------------|
| `bc_health_cpu_percent` | CPU usage percentage |
| `bc_health_memory_percent` | Memory usage percentage |
| `bc_health_sessions_total` | Total active sessions |
| `bc_health_sessions_webclient` | Web client sessions |
| `bc_health_sessions_webservice` | Web service sessions |
| `bc_health_sessions_background` | Background/Job Queue sessions |
| `bc_health_scheduler_enabled` | Scheduler state (1=enabled, 0=disabled, -1=unknown) |
| `bc_health_scheduler_restart_pending` | A BC restart is needed to reach the desired scheduler state |
| `bc_health_status` | Per endpoint (`ready`, `client`, `webservices`, `aggregate`): 1 = in rotation, 0 = out |
| `bc_health_deep_check_failures` | Consecutive failed deep checks |
| `bc_health_probe_latency_seconds` | Probe latency histogram by tier (`fast`, `medium`, `deep`) |

Plus the basic `process_*` metrics (CPU seconds, working set, handles, threads, start time),
`dotnet_collection_count_total`, `dotnet_total_memory_bytes`, and `prometheus_net_meteradapter_instruments_connected`
(11 = all `bc_health` metrics wired). Since 1.2.0 the
metrics are recorded with .NET's standard `Meter` API (meter `bc_health`); the names, labels and histogram buckets
above are unchanged, and .NET's internal metrics are no longer exported (a scrape is ~6 KB instead of ~47 KB).

### OpenTelemetry (OTLP), optional

To send the same metrics and the logs to an OpenTelemetry Collector, Grafana or another OTLP backend, set:

```json
"Telemetry": {
  "OtlpEndpoint": "http://otel-collector:4317",
  "OtlpProtocol": "grpc",
  "OtlpHeaders": "",
  "ExportIntervalSeconds": 30,
  "ExportLogs": true
}
```

- `OtlpEndpoint` empty (default) = no OTLP export; `/metrics` works either way.
- `OtlpProtocol`: `grpc` (usually port 4317) or `http/protobuf` (usually port 4318; the monitor adds `/v1/metrics`
  and `/v1/logs`).
- `OtlpHeaders`: comma-separated `key=value` pairs, e.g. `Authorization=Basic xyz` for Grafana Cloud.
- Resource attributes: `service.name=BCHealthMonitor`, `service.instance.id` and `host.name` = the server,
  `bc.instance` = `BCInstance:Name`.
- No traces: the monitor makes a few small requests per probe round; the logs and the latency histogram cover them.

## MCP server for AI agents (optional)

AI agents (Claude Code, GitHub Copilot, other MCP clients) can ask a node how it is doing through the Model Context
Protocol at `/mcp` (Streamable HTTP). Microsoft's BC MCP servers cover BC online only; this covers an on-prem node.
Investigation and design: [`docs/MCP_SERVER.md`](docs/MCP_SERVER.md).

```json
"Mcp": { "Enabled": true, "AllowControl": false }
```

- Off by default. Every call needs the `X-Api-Key` header (`Server:ApiKey`); without a configured key every call
  is refused (403). The key travels in a header: use HTTPS (a reverse proxy) or keep `/mcp` on a trusted network.
- Read-only tools (marked `readOnlyHint`, so clients can run them without asking):

  | Tool | Answers |
  |--|--|
  | `get_node_status` | READY / NOT READY / STARTING / DRAINING with the reason; web client and web services pool IN / OUT with the reason; data age; what is not passing, with the pools each check can take the node out of |
  | `get_capacity` | Sessions vs Warning / Max, source (SQL or performance counter) and whether capacity is enforced; CPU, memory |
  | `get_bc_status` | Fast probe and deep check: result, detail, failures in a row, age, latency; BC version |
  | `get_scheduler_state` | Running value (or "not verified"), should be, restart pending, halted, override, restarts in 24 h, reason |
  | `get_recent_problems` | The last warnings and errors (kept in memory since the monitor started) |
  | `get_configuration` | Effective settings; never the API key, the SQL connection string (only server and databases) or OTLP headers |

- With `AllowControl: true` also `set_scheduler_override` (marked destructive; same two-step confirmation as
  `POST /scheduler/enable|disable`: the first call returns the client sessions a BC restart would disconnect and a
  token, only a second call with the token restarts BC) and `clear_scheduler_override` (also marked destructive: it
  lifts a halt too, so automatic control may restart BC at its next check, without a token).
  **Where the human gate is:** the token goes back to the agent, so it confirms the restart's impact, not the
  user's consent; the consent is the MCP client's approval prompt for destructive tools. With `AllowControl` on,
  never set your client to "always allow" either control tool. A change that needs no BC restart (the running
  value already matches) is applied on the first call, without a token.
- There are deliberately no tools to restart BC directly, kill sessions or run queries.

Connect a client (one entry per node), for example Claude Code:

```
claude mcp add --transport http bc-node1 http://bcnode1:5080/mcp --header "X-Api-Key: <key>"
```

or VS Code / GitHub Copilot (`.vscode/mcp.json`):

```json
{ "servers": { "bc-node1": { "type": "http", "url": "http://bcnode1:5080/mcp", "headers": { "X-Api-Key": "<key>" } } } }
```

## Load Balancer Configuration

Probe `/health/client` for the web client pool and `/health/webservices` for the web service pool (or
`/health/ready` when you do not want capacity rules). Any status code other than 200 means "out".
Details and sources: [`docs/HEALTH_PROBES.md`](docs/HEALTH_PROBES.md). Check the examples against your version's
documentation.

### HAProxy

```haproxy
backend bc_webclient
    option httpchk GET /health/client
    http-check expect status 200
    default-server inter 2s fall 3 rise 2
    server bc1 10.0.1.11:443 check port 5080 ssl verify none
    server bc2 10.0.1.12:443 check port 5080 ssl verify none
```

Marks a node down after ~6-8 s, up after ~4 s.

### NetScaler

```
add lb monitor mon_bchm_client HTTP -respCode 200 -httpRequest "GET /health/client" -destPort 5080 -interval 5 -resptimeout 2 -retries 3
bind service svc_bc1_webclient -monitorName mon_bchm_client
```

Marks a node down after ~15-17 s. Keep `interval` > `resptimeout` (NetScaler requires it).

### Drain time

Before a scheduler restart the node answers 503 "Draining" for `SchedulerControl:DrainSeconds`. It must cover the
load balancer's detection time plus up to 3 s of monitor staleness: HAProxy ~8 s, NetScaler ~17 s, so the
**30 s default fits both**. Other load balancers: interval x failures + timeout + 3 s (+ margin).

## Troubleshooting

### Service won't start

1. Check Windows Event Log: Application → BCHealthMonitor
2. Verify service account has:
   - BC Admin rights (for scheduler control)
   - SQL read access (for session queries)
   - Log folder write access

### Node not ready (503)

1. `GET /health/details`: `bc_health` and `bc_deep_check` say why (service stopped, HTTP 503 from http.sys,
   unknown path 404, deep check `HTTP 400: Your program license has expired.`, stale data)
2. Check `BCInstance:BaseUrl` points at this instance (`http://localhost:<ODataPort>/<Instance>`)
3. Deep check failing with 401 only means the monitor's account is not a BC user; that is a warning, not a failure

### Session counts showing 0

1. Check SQL connection string
2. Verify tenant database names in `TenantDatabases` array
3. Check service account SQL permissions
4. If using empty TenantDatabases, ensure Performance Counters are accessible

### Scheduler control not working

1. `GET /scheduler`: read `reason`, `halted`, `restartPending` and `settingDetail`
2. `AllowRestart` must be `true` for any change; `Enabled` must be `true` for automatic control
3. Halted: fix the cause shown, then `DELETE /scheduler/override` (with the API key)
4. Verify local admin rights for the service account (writing the setting, restarting the service)
5. Check Installation.Type matches your BC installation ("Standard" or "LSUpdateService")
6. For Standard: Verify NavAdminTool.ps1 exists at expected path; for LSUpdateService: GoCurrentServer module

## Alerting Integration

### Prometheus Alertmanager

```yaml
groups:
- name: bc-health
  rules:
  - alert: BCDegraded
    expr: bc_health_status{endpoint="client"} == 1 and bc_health_cpu_percent > 70
    for: 5m
    labels:
      severity: warning
    annotations:
      summary: "BC resources approaching limits"
      
  - alert: BCUnhealthy
    expr: bc_health_status{endpoint="client"} == 0
    for: 1m
    labels:
      severity: critical
    annotations:
      summary: "BC health check failing"
```

### External Monitoring

Poll health endpoints and parse JSON response:
- **`health: "pass"` / `"warn"`** (HTTP 200) → in rotation; `warn` deserves a look
- **`health: "fail"`** (HTTP 503) → out of rotation; `checks.bc_health.message` says why
- **`data_age_ms` growing past ~10000** → the monitor's probe loop is stuck (readiness turns 503 by itself)

## Contributing

Contributions are welcome! Please feel free to submit a Pull Request.

## License

This project is licensed under the MIT License - see the [LICENSE](LICENSE) file for details.
