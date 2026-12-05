# 07 - One robust PowerShell runner

**Status:** In review (branch `feature/powershell-runner`)

## Problem
`RunPowerShellAsync` is duplicated in `BCAvailabilityService` and `SchedulerControlService`.
- Reads stdout to the end, then stderr: can deadlock when stderr fills its buffer.
- The scheduler copy waits forever (`WaitForExitAsync()` without timeout); the other uses a blocking
  `WaitForExit(10000)` inside `Task.Run`.
- Instance names are interpolated into script text without escaping.

## Scope
- `IPowerShellRunner` service: concurrent stdout/stderr read, timeout + kill tree, cancellation, structured result
  (exit code, stdout, stderr, timed out).
- Pass values as arguments or escape single quotes; never interpolate raw config into script text.
- Both services use it; tests with a fake runner.

## Acceptance criteria
- A script that writes >64 KB to stderr finishes; a hanging script is killed at the timeout.

## Result (2026-12-05)
- `PowerShellRunner` (`IPowerShellRunner`, singleton): script via a unique temp file (UTF-8 BOM, always deleted;
  the old code leaked an empty `.tmp` per call), stdout/stderr read concurrently, timeout kills the process tree,
  caller cancellation propagates, result = exit code + stdout + stderr + `TimedOut` + `AccessDenied`.
- Parameters travel as environment variables `BCHM_<name>`; scripts read `$env:BCHM_Instance` etc. Config values
  never appear in script text (tested with a hostile instance name).
- `NavAdminScripts`: the scheduler get/set and service discovery scripts for Standard and LS Update Service
  installs, plus admin-tool path resolution, shared by `SchedulerControlService` and `BCAvailabilityService`.
  Success is the exit code, no more "SUCCESS" string matching.
- 15 new tests (63 total) run real `powershell.exe`: deadlock (>64 KB stderr), timeout kill, injection, cancel.
- Live (NMD-DEV-TST, non-admin): one clear warning "access denied: the service account needs local admin rights".
- Not verified live: the admin path (needs an elevated run). Service discovery now reads
  `Get-NAVServerInstance ... .ServerInstance` (the old `.Name` property does not exist, so discovery always fell back).
