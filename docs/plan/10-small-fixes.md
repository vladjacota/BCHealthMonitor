# 10 - Status page + small fixes

**Status:** In review (spike: `docs/STATUS_PAGE.md`)

## Status page (from the spike)
- **Speed:** `/status` and `/health/details` do no I/O. The scheduler state they show comes from a snapshot the
  background keeps fresh (today the page still reads the settings file every 5 s and WMI every 60 s: 47-139 ms
  spikes). Warm the page code at startup (first request measured at 572 ms).
- **Content:** operator-first layout from `docs/STATUS_PAGE.md` section 3: READY / NOT READY + reason and data
  age; web client and web services pool IN / OUT + reason; capacity vs Max; BC version and deep check; scheduler
  (running value, should be, restart pending, halted, operation); only non-passing checks; footer. Cut everything in
  the "Cut" list.
- HTML-encode every value; thresholds from configuration; `Cache-Control: no-store`; status as text + color.
- Optionally restrict `/status` and `/health/details` (they show server, instance and session counts): setting
  `Server:DetailsAccess` = `Anyone` (default, unchanged) | `ApiKey` | `Localhost`.

## Small fixes
- Business-hours timezone fallback ignores `Days` (only reachable with an invalid time zone, which step 05 already
  blocks for restarts; fix it anyway so the displayed "business hours" is right).
- Memory metric fallback path (`SystemMetricsService` estimates from the monitor's own working set when the
  performance counter is missing: that is not machine memory).
- `Logging.ApplicationInsights` options are unused: remove (step 11 brings OpenTelemetry).
- Already done elsewhere: "cached `HealthResult` objects mutated after caching" (cache removed in step 09);
  `SchedulerControl.Enabled` default `false` (step 05).

## Acceptance criteria
- At a 10 s cadence for 2 minutes, every `/status` request <= 10 ms on the dev laptop; warm p99 <= U-NMD-HealthCheck
  `/status` p99 + 2 ms (measured 4.3 ms); first request after startup not slower than the rest.
- Page <= 6 KB, no JavaScript, no external requests; a test asserts every dynamic value is HTML-encoded.
- The page shows pool IN / OUT with the reason, and data age; the "Cut" items are gone.
- Each small fix has a test where practical.

## Results (2026-12-07)

**What changed**
- `/status`, `/health/details` and `/health/scheduler` do no I/O. The scheduler state comes from
  `ISchedulerControlService.GetCachedState()` (the setting the medium probe tier reads every 5 s), the BC version from
  `IBcInstanceInfo.Cached`.
- One decision for "is this node in the pool": `EndpointAnswer.For` (starting, then draining, then the evaluator) is
  used by the load-balancer endpoints, the `bc_health_status` gauges and the page, so the page can't disagree with
  what HAProxy / NetScaler see.
- New page (`Endpoints/StatusPage.cs`, pure): banner READY / NOT READY / STARTING / DRAINING + reason + data age;
  web client and web services pool IN / OUT + reason; client and web service sessions vs Max (and "not enforced"
  on fallback counts); BC version and deep check; scheduler (running value, "not verified" when unknown, should
  be, restart pending, halted, in progress, reason); warnings only for what is not passing; footer. Everything in
  the "Cut" list is gone. `Cache-Control: no-store`.
- Warm-up: once Kestrel listens and startup completed (waits up to 30 s), the monitor calls `/status`,
  `/health/details`, `/health/ready` and `/metrics` 40 times each over loopback (tiered JIT optimizes a method after
  ~30 calls), logged as "Pages warmed up ... in N ms" (0.8-1.6 s, in the background).
- `IBcInstanceInfo.Cached` and `SchedulerStateStore.Current` are lock-free reads, so the page never waits for the
  5-minute registry refresh or a state-file write.
- Small fixes: business-hours fallback (unknown time zone) now honours `Days`; memory comes from
  `GlobalMemoryStatusEx` (machine memory; the 1.1.0 fallback used the monitor's own working set and a made-up
  16 GB total); `Logging:ApplicationInsights` removed (unknown keys in installed configs are ignored).
- Found by the owner while checking the page (no SQL configured, all sources failed): the performance-counter
  fallback never worked on BC 27 on-prem. It only looked for "Microsoft Dynamics 365 Business Central" counter
  sets; BC 27 registers "Microsoft Dynamics NAV" with lower-case instance names. Now tried as well (case-insensitive
  instance match). When every source fails, the message names each source's reason instead of "All session data
  sources failed". The BC API fallback (`/api/microsoft/runtime/v1.0/sessions`) answers 404 on on-prem BC (the
  endpoint does not exist there); removed in PR "Sessions: remove the BC API fallback", the chain is now SQL ->
  performance counter.
- Content root is the exe's folder: run as `dotnet src\...\BCHealthMonitor.dll` from the repo root (the command in
  `CLAUDE.md`), the monitor silently ignored its `appsettings.json` (looked in the current directory). As a Windows
  service it already used the exe's folder. An explicit `--contentRoot` still wins.
- Not done (optional, owner said to drop nice-to-haves): `Server:DetailsAccess`.

**Measured (dev laptop, NMD-DEV-TST, the spike's harness: one HttpClient with keep-alive, total time per request)**

Both monitors started together, first request 12 s after start, then every 10 s for 2 minutes (13 requests each),
two runs. The client and both connections were opened first with `/live` / `/health/live`.

| `/status` | before (spike) | after, run 1 | after, run 2 | U-NMD-HealthCheck, same runs |
|--|--|--|--|--|
| first request | 572 ms | 1.6 ms | 2.0 ms | 22.6 / 21.1 ms |
| max over 2 min | 139 ms (WMI refresh) | 4.3 ms | 4.2 ms | 22.6 / 21.1 ms |
| requests > 10 ms | at least 3 of 13 | 0 | 0 | 2 / 1 |
| warm p99 (100 in a row) | 6.7 ms | 0.7 ms | | 1.4-1.6 ms |
| page size | 5.8 KB | 2.2 KB (worst case in tests < 6 KB) | | |

Server time alone (curl, connect -> first byte, a new curl process per request): first request 2.3-4.7 ms, max
4.7 ms over 2 minutes. With a new TCP connection per request the total varies 2-29 ms for **both** monitors on this
laptop (the loopback connect alone takes 2-21 ms); a browser reuses its keep-alive connection across refreshes.
