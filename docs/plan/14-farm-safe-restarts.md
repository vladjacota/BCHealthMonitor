# 14 - Farm-safe automatic restarts

**Status:** Todo

## Goal
With scheduler control and `AllowRestart` on every node of a farm, at most one node restarts its BC service at
a time, and a node never restarts when that would leave too few nodes serving.

## Evidence
- Owner (2026-12-08): assume the monitor will run on farms.
- Step 05, point 7: automatic restarts are not farm-safe. All nodes share the business-hours boundaries, so they
  all decide to restart at the same moment. The `RequiredOtherRunningNodes` check (`SchedulerPlanner.cs:142`,
  `BcServiceControl.cs:80`) reads `[Server Instance]` and races: every node sees the others still running and
  all of them go ahead. Today the only protection is a note to enable `AllowRestart` on one node at a time.
- The monitor already reads `[Server Instance]` from the database (the application DB when multitenant), so every
  node of a farm can reach one shared SQL database.

## Decision (owner, 2026-12-08): A - SQL application lock
Options considered:
- **A - SQL application lock (recommended).** Before a restart, the node takes `sp_getapplock` (session owned,
  resource e.g. `BCHealthMonitor:restart`) in the shared database, holds it until BC is back and answering (or the
  restart timeout passes), then releases it. If the monitor dies, SQL releases the lock with the connection. Each node
  re-checks `RequiredOtherRunningNodes` **after** getting the lock, so the check no longer races.
  Needs: SQL configured on every node; the login only needs `public` in that database.
- **B - Per-node offset.** Each node waits a configured number of minutes after the boundary (node 1: 0, node 2: 5,
  ...). No SQL needed, but it is easy to get wrong (two nodes with the same offset), and a slow restart overlaps
  the next node anyway.
- In both cases: what to do when SQL is not configured but `RequiredOtherRunningNodes > 0` (proposal: refuse
  automatic restarts and show why on `/status` and `get_scheduler_state`).

## Scope
- The turn-taking mechanism, honoured by automatic restarts and by confirmed manual overrides
  (`POST /scheduler/enable|disable`, MCP `set_scheduler_override`).
- Waiting for the lock is a planner state ("waiting for node X to finish"), visible on `/status`, `/scheduler`,
  `get_scheduler_state` and in the log; no restart storm and no busy loop.
- Lock wait limit: give up after a configured time and try again on the next reconcile; never restart outside the
  window in which the restart is still needed.
- Docs: `HEALTH_PROBES.md` / README farm section, `appsettings.example.json`.

## Acceptance criteria
- Unit tests: two planners deciding at the same moment never both restart; a node that cannot get the lock
  waits and reports it; a lock released by a dead monitor lets the next node go ahead.
- Integration test against local SQL (`localhost`): two lock holders cannot overlap.
- Live: two monitors on the dev laptop pointed at the same database (second instance on another port, `DEV-VLD`
  and a second instance or a stub), both crossing the boundary at once: the restarts happen one after the other.
  **Ask the owner before any restart of a real instance.**

## Depends on
05 (scheduler control), 13 (validation of the new settings).
