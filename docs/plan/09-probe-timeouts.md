# 09 - Probe timeouts suitable for a load balancer

**Status:** Todo

## Problem
A `/status` refresh took ~20 s against a stopped instance: probes run sequentially, and a refused localhost
connection is retried by Windows for ~2 s each. SQL has no explicit connect/command timeout.

## Scope
- Run independent checks in parallel; overall budget per request (config, default ~3 s).
- `Connect Timeout` / `CommandTimeout` for SQL, `SocketsHttpHandler.ConnectTimeout` for HTTP.
- Serve last cached result when the budget is exceeded, flagged as stale.

- "BC answers" is weak today: `Auto` falls back to "Windows service running" when HTTP fails (seen 2026-12-05:
  `$metadata` returns 401 without credentials, and an instance with an expired license still counts as up). The
  restart executor waits on this check, so give it a real readiness probe (authenticated request or TCP on the
  client services port).

## Acceptance criteria
- `/health` answers within the budget with the BC service stopped.
