# 10 - Status page + small fixes

**Status:** Todo

## Items
- Status page: use configured thresholds (not hard-coded) and HTML-encode every value.
- Cached `HealthResult` objects are mutated after caching.
- Business-hours timezone fallback ignores `Days`.
- Memory metric fallback path.
- `Logging.ApplicationInsights` options are unused - remove or implement (step 11 may replace).
- `SchedulerControl.Enabled` defaults to `true`; safer default is `false`.

## Acceptance criteria
- Each fix has a test where practical.
