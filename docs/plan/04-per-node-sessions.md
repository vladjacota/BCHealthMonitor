# 04 - Per-node session counts

**Status:** Todo

## Problem
`[Active Session]` holds sessions of **all** service tiers that share the database. The query has no filter, so
on a load-balanced farm every node reports the farm total and the load balancer takes all nodes out together.

## Scope
- Filter by `[Server Instance Name] = @instance` and `[Server Computer Name] = @computer` (parameters, not string
  concatenation). Default computer = `Environment.MachineName`; allow override in config for odd setups.
- Keep the multitenant path (`TenantDatabases` + `{database}` placeholder) working.
- Test the SQL text/parameters through a small seam; verify live on DEV-VLD.

## Acceptance criteria
- Two instances on the same database report only their own sessions.
- No SQL built by string concatenation.
