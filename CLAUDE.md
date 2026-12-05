# BCHealthMonitor

Windows Service (ASP.NET Core minimal API, .NET 10, single-file self-contained exe) that sits next to a
Business Central / NAV service tier and reports its health to a load balancer, Prometheus and a status page.
It can also turn the BC task scheduler on/off around business hours.

## Layout

- `src/BCHealthMonitor/` - the service
  - `Program.cs` - host, Serilog, Kestrel, DI, endpoint mapping
  - `Configuration/HealthMonitorOptions.cs` - every setting (bound from `appsettings.json`)
  - `Services/` - `HealthCheckService` (aggregates checks), `BCAvailabilityService` (HTTP/TCP/service/perf-counter
    probes), `SessionDataService` (SQL -> BC API -> perf counter fallback), `SchedulerControlService` +
    `SchedulerBackgroundService` (PowerShell NavAdminTool), `SystemMetricsService` (CPU/memory)
  - `Endpoints/` - `/health*`, `/scheduler*`, `/metrics`, `/status`
- `tests/BCHealthMonitor.Tests/` - xUnit tests
- `scripts/` - `install.ps1`, `upgrade.ps1`, `uninstall.ps1` (deployment on the BC server)
- `docs/plan/` - the improvement roadmap; **read `docs/plan/README.md` before starting work**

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
- BC facts verified so far (don't re-derive): `EnableTaskScheduler` is **not** dynamically updatable (needs an
  NST restart). The BC MCP server / Admin Center MCP are BC online only.
