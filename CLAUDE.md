# BCHealthMonitor

Windows Service (ASP.NET Core minimal API, .NET 10, single-file self-contained exe) that sits next to a
Business Central / NAV service tier and reports its health to a load balancer, Prometheus and a status page.
It can also turn the BC task scheduler on/off around business hours.

## Layout

- `src/BCHealthMonitor/` - the service
  - `Program.cs` - host, Serilog, Kestrel, DI, endpoint mapping
  - `Configuration/HealthMonitorOptions.cs` - every setting (bound from `appsettings.json`)
  - `Services/Probing/` - `HealthProbeEngine` (fast / medium / deep probe tiers in the background),
    `HealthEvaluator` (pure rules), `EndpointAnswer` (the one decision shared by the load-balancer endpoints, the
    status gauges and the status page), `HealthMetrics` (meter `bc_health`) + `MetricsExport` (/metrics via
    prometheus-net with the 1.1.0 names - `MetricsContractTests` pins them; optional OTLP via `Telemetry:*`)
  - `Services/` - `HealthCheckService` (answers from the probe snapshot), `SessionDataService` (SQL -> perf counter
    fallback), `SchedulerControlService` + `SchedulerBackgroundService` (scheduler control with BC
    restarts), `SystemMetricsService` (CPU/memory)
  - `Mcp/` - MCP server at `/mcp` (`NodeTools` read-only, `SchedulerControlTools` only with `Mcp:AllowControl`),
    behind `Server:ApiKey`; tools reuse `EndpointAnswer` / `HealthEvaluator` so they say what the LB sees
  - `Endpoints/` - `/health*`, `/scheduler*`, `/metrics`, `/status` (`StatusPage` renders it). `/health*` and
    `/status` do no I/O (memory only; keep it that way). `GET /scheduler` does read the settings file on purpose
    (`GetStateAsync`, cached 5 s).
- `tests/BCHealthMonitor.Tests/` - xUnit tests
- `scripts/` - `install.ps1`, `upgrade.ps1`, `uninstall.ps1` (deployment on the BC server)
- `docs/plan/` - the improvement roadmap; **read `docs/plan/README.md` before starting work**
- `docs/HEALTH_PROBES.md` - load-balancer probe practices, measured check costs and the speed targets
  (target load balancers: HAProxy and NetScaler)
- `docs/STATUS_PAGE.md` - status page spike: speed vs the other monitors, what to show and what to cut

## Commands

The user works in **cmd.exe** - give them cmd syntax (`cd /d`, `&&`), not PowerShell `;`.

```
dotnet build -c Release
dotnet test -c Release
dotnet publish src\BCHealthMonitor -c Release -o artifacts\publish
```

Run locally without the exe (see Defender note):

```
dotnet src\BCHealthMonitor\bin\Release\net10.0-windows\win-x64\BCHealthMonitor.dll --Server:Port=5099
```

Settings can be overridden on the command line, e.g. `--BCInstance:Name=DEV-VLD`. Local test instance on the
dev laptop: `DEV-VLD` (single tenant, LS Update Service install, OData `http://localhost:9048/DEV-VLD`,
database `NMD-AL-DEV` on `localhost`).

## Rules

- Windows-only by design (`net10.0-windows`). Don't add cross-platform abstractions.
- Build must stay at **0 warnings**. CI builds with `-warnaserror`.
- Bug fixes start with a failing test that shows the bug.
- One roadmap step = one branch = one PR. Update the step's **Status** in `docs/plan/` in the same PR.
- Never call `Set-NAVServerConfiguration`, restart a BC service, or enable/disable the scheduler against a
  real instance without asking the user first.
- An IT-managed Defender ASR rule may block freshly built unsigned exes ("Access is denied"). Don't try to
  bypass it; run the `.dll` with `dotnet` instead, or retry later.
- BC facts verified so far (don't re-derive):
  - `EnableTaskScheduler` is **not** dynamically updatable: `Set-NAVServerConfiguration -ApplyTo All` fails with
    "does not support dynamic updating" (all 19 failed writes in the 1.1.0 logs). Use `-ApplyTo ConfigFile` + restart.
  - The instance's `CustomSettings.config` (via service ImagePath) is readable **without** admin rights; the NST
    process start time and the NAV management cmdlets need admin rights.
  - `[Active Session].[Client Type]` = `Microsoft.Dynamics.Nav.Types.ClientType` (2 = web service, 7 = web client),
    not `NavClientType`. See `docs/CLIENT_TYPE_ENUM.md`.
  - `[Server Instance].[Status]`: 0 = running, 1 = stopped. Multitenant: `[Active Session]` is in the tenant DB,
    the authoritative `[Server Instance]` in the application DB (tenant DBs can hold a stale copy).
  - The BC MCP server / Admin Center MCP are BC online only.
- Tests that start the app in-process (`WebApplicationFactory`) go in the `WebHost` collection (Serilog's global
  bootstrap logger can't be frozen by two hosts at once).
