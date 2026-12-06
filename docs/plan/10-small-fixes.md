# 10 - Status page + small fixes

**Status:** Todo (spike done 2026-12-06: `docs/STATUS_PAGE.md`)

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
