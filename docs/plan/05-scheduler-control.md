# 05 - Scheduler control that actually works

**Status:** In review (PR #7)

## Problem
- `EnableTaskScheduler` is **not dynamically updatable** (Microsoft docs): `Set-NAVServerConfiguration` changes the
  config but the running NST keeps its old value until restart. Today's toggle therefore has no effect.
  Production logs (Jan-Feb 2026) show 1,695 PowerShell warnings and 19 failed set operations.
- `SchedulerControlService._lastKnownState` defaults to `true` and failed reads are cached as if valid.
- Reconciliation is edge-triggered (only on a business-hours transition) with no retry.
- Manual overrides (`/scheduler/enable|disable`) live in memory and are lost on restart.
- `GetDetailedHealthAsync` runs the PowerShell state query even when `SchedulerControl.Enabled=false`.

## Decision needed (owner)
- **A. Planned restart:** set the value and restart the NST in a quiet window (needs drain + LB awareness).
- **B. Job-queue hold:** leave the setting alone; put Job Queue Entries on hold / ready via BC API or SQL.
- **C. Monitoring only:** report scheduler state, stop trying to change it.

**Decision (owner, 2026-12-05): A - planned restart.** Design notes for the implementer:
- Change `EnableTaskScheduler` with `Set-NAVServerConfiguration`, then restart the NST only inside a configured
  restart window, and only when client sessions are at or below a threshold (default 0).
- Before restarting, make the node report unhealthy to the load balancer (drain), wait a configurable time, then
  restart; report healthy again only after BC answers.
- Never restart from a web request; only from the background reconcile loop. Log every restart decision.
- Live tests that restart a BC service need the owner's explicit OK each time (see `CLAUDE.md`).

## Safety rules (agreed 2026-12-05, the code is held to these)
1. **Order:** needs step 07 (runner with timeouts) and step 06 (API key) merged first.
2. **Upgrade safety:** new opt-in `SchedulerControl.AllowRestart` (default `false`); `SchedulerControl.Enabled`
   default becomes `false`. Dropping the new exe on a server must never start restarting BC.
3. **Timing:** users arrive when business hours start, so the "disable" restart happens in a window *before*
   `BusinessHours.Start` (configurable lead, e.g. 30 min). Missed window: skip, log, show "pending" on `/status`;
   never restart late into business hours.
4. **Write + restart together:** drain -> wait until client sessions <= threshold -> write `EnableTaskScheduler` ->
   restart -> wait until BC answers -> undrain. If the threshold is not reached before the window ends, abort
   *without writing* (a written-but-unapplied value would take effect at the next random restart).
5. **Configured vs effective:** model the state as configured / effective (pending restart) / unknown; never
   default to `true`. Verify whether `Get-NAVServerConfiguration` returns the file or the running value; compare
   `CustomSettings.config` write time with the NST process start time.
6. **Permissions:** access denied is a terminal state (no retry storm; production logged 1,695 warnings), shown on
   `/status`. Check which account `install.ps1` uses and that it may stop/start the NST.
7. **Farms:** automatic restarts are **not farm-safe yet** (all nodes share the boundaries; the
   `RequiredOtherRunningNodes` check races). Documented: enable `AllowRestart` on one node at a time. Follow-up:
   per-node offset or a lease (e.g. a SQL app lock) so only one node restarts at a time.
8. **Loop guards:** max restarts per day; persisted "restart in progress" record so a monitor restart mid-operation
   cannot restart BC twice; if BC does not come back within a timeout, stop automatic control, report Unhealthy,
   no retry.
9. **Manual overrides (owner decision 2026-12-05): warn, confirm, restart immediately.** A `POST
   /scheduler/enable|disable` (API key) does not change anything; it answers that a BC restart is needed, with the
   current client session count and a short-lived confirmation token bound to that action. Repeating the request with
   the token restarts immediately (no waiting for sessions): drain -> write -> restart -> wait until BC answers ->
   undrain. The loop guards (rule 8) and the farm check (rule 7) still apply.
10. **Tests:** pure reconciler with a fake controller and `FakeTimeProvider`: missed window, sessions never drain,
    BC never returns, access denied, monitor restart mid-operation, override expiry, DST change in Europe/Bucharest.

## Scope (after decision)
- Level-triggered reconcile loop with retry/backoff; unknown state is "unknown", not "true".
- Persist overrides (small JSON file next to the exe) with expiry.
- Skip all scheduler work when disabled.

## Acceptance criteria
- Tests for the reconcile logic using a fake controller (no PowerShell).
- Live check on DEV-VLD only with owner approval.

## Result (2026-12-05, branch `feature/scheduler-restart`)
- `Services/Scheduler/`: `SchedulerPlanner` (pure rules), `RestartExecutor` (drain -> sessions -> write -> restart
  -> wait -> undrain, one at a time, halts on any failure), `SchedulerStateStore` (override, restart log, in-progress
  record, halt; JSON with atomic replace; unreadable file starts halted), `BcServiceControl` (real BC),
  `NstConfigLocator` (ImagePath -> settings file, no admin needed), `DrainState`.
- Reading the setting no longer uses PowerShell (no more access-denied warning storm); effective value = configured
  value when the service started after the file was written, else "not verified".
- Manual change: 428 + token (with client session count) -> confirm -> 202, restart now. 200 when no restart is
  needed, 409 when refused.
- Defaults: `Enabled=false`, `AllowRestart=false`; version 1.2.0. `bc_health_scheduler_enabled` = -1 when unknown.
- Tests: 64 new (146 total). Planner: lead window, missed window, sessions, limits, halt, farm, DST (Mar 2027),
  override expiry. Executor: abort without write, access denied, BC never returns, restart fails, concurrency,
  monitor restart mid-operation, state persistence. Service: confirm flow, token single-use/expiry/mismatch.
  Endpoints: status code mapping, 503 Draining.
- Live (NMD-DEV-TST, AllowRestart=false, non-admin): state read from `CustomSettings.config`; disable refused
  with the AllowRestart reason; enable (already on) recorded as override only.
- **Live restart test (2026-12-06, LSCentral28-2, owner's OK, elevated monitor, `AllowRestart=true`):**
  - Non-elevated first attempt: 428 -> confirm -> 202 -> drain (503) -> write failed "access denied" -> **halted,
    no restart, file untouched**, drain released after ~20 s. Failure path verified.
  - Elevated: off: 428 -> 202 -> 503 Draining -> file `false` -> service StartPending -> Running -> 200 after 84 s;
    configured = effective = `false` (verified via service start time), restart recorded.
  - Back on the same way in 78 s; override cleared; instance restored (`true`, effective `true`).
  - Follow-ups added: startup warning when `AllowRestart` is on without admin rights; PowerShell stderr logged
    on a failed write.
