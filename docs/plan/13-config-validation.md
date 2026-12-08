# 13 - Validate the configuration at startup

**Status:** Todo

## Goal
A wrong setting stops the service at startup with a clear message, instead of being accepted without any error
and changing behaviour unnoticed.

## Evidence
- PR #15: the binder appended configured `Days` to the default list, so Saturday counted as a business day for a
  Mon-Fri configuration. Nothing reported it; it was found by reading `get_configuration` over MCP.
- `BusinessHoursOptions.IsBusinessHours` compares the first 3 letters of the day name with `Days`, so
  `"Days": ["Monday"]` never matches: no business day at all, no error.
- There is no options validation in the code today (no `Validate` / `ValidateOnStart`).
- 1.2.0 is not deployed anywhere yet (owner, 2026-12-08), so making a bad configuration fatal now costs nothing.

## Scope
- `ValidateOnStart` on `HealthMonitorOptions`, registered in `OptionsRegistration.AddHealthMonitorOptions`
  (from PR #15), with an `IValidateOptions<HealthMonitorOptions>` that returns every failure at once.
- Rules (at least):
  - `BusinessHours.Days`: each value one of `Mon`..`Sun` (case-insensitive), no duplicates.
  - `BusinessHours.Start` / `End`: parse as `HH:mm`; `Start` < `End`.
  - `BusinessHours.Timezone`: a known Windows or IANA zone **when scheduler control is enabled** (today an unknown
    zone only makes the planner refuse to act at run time).
  - Every threshold pair (CPU, memory, client / web service / total sessions): `0 < Warning < Max`.
  - Probe intervals and timeouts > 0; fast timeout < fast interval.
  - `Server.Port` 1-65535.
  - `SchedulerControl.AllowRestart` without `Enabled`: warning only (it has no effect).
- The failure is logged through the Serilog bootstrap logger (so it reaches the log file and the Windows event
  log when running as a service), then the process exits non-zero.
- Fix the stale comment at `SchedulerPlanner.cs:38` ("ignore Days"; step 10 changed the fallback to honour Days).

## Acceptance criteria
- Every rule above has a test that fails without it.
- The shipped `appsettings.json`, `appsettings.Development.json` and `scripts/appsettings.example.json` pass.
- A service started with `Days: ["Monday"]` exits within 5 s, and the log names the setting and the allowed values.
- Build at 0 warnings.

## How to verify
`dotnet test`; run the dll with `--BCInstance:SchedulerControl:BusinessHours:Days:0=Monday` and read the log.

## Depends on
PR #15 (`OptionsRegistration`).
