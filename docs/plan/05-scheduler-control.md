# 05 - Scheduler control that actually works

**Status:** Todo - needs decision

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

## Scope (after decision)
- Level-triggered reconcile loop with retry/backoff; unknown state is "unknown", not "true".
- Persist overrides (small JSON file next to the exe) with expiry.
- Skip all scheduler work when disabled.

## Acceptance criteria
- Tests for the reconcile logic using a fake controller (no PowerShell).
- Live check on DEV-VLD only with owner approval.
