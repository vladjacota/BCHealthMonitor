# 07 - One robust PowerShell runner

**Status:** Todo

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
