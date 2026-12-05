# 04 - Per-node session counts

**Status:** In progress (branch `feature/per-node-sessions`)

## Problem
`[Active Session]` holds sessions of **all** service tiers that share the database. The query has no filter, so
on a load-balanced farm every node reports the farm total and the load balancer takes all nodes out together.

**Seen live (2026-12-04, database NMD-AL-DEV):** `[Active Session]` held 5 rows (Client Type 2) from
2026-03-04 for Server Instance ID 5778 (old `NMD-AL-DEV` instance). That ID is no longer in `[Server Instance]`;
the only registered instance is 7824 `DEV-VLD`. The current query counts those 5 orphans as live sessions forever.

**Multitenant (seen on NMD-DEV-TST):** `[Active Session]` is in the tenant database (`NMD_T_MASTER`) but
`[Server Instance]` is in the application database (`NMD_APP_DEV`), so the instance filter cannot be a single
same-database join. Option: read running instance IDs from the app database first, then filter by
`[Server Instance ID] IN (...)` in each tenant query.

## Scope
- Join `[Server Instance]` and only count sessions whose instance is registered and running (`Status` = Started, which DEV-VLD shows as 0; confirm the other values),
  in addition to the node filter below. This also removes orphaned rows left by crashed or deleted instances.
- Filter by `[Server Instance Name] = @instance` and `[Server Computer Name] = @computer` (parameters, not string
  concatenation). Default computer = `Environment.MachineName`; allow override in config for odd setups.
- Keep the multitenant path (`TenantDatabases` + `{database}` placeholder) working.
- Test the SQL text/parameters through a small seam; verify live on DEV-VLD.

## Acceptance criteria
- Two instances on the same database report only their own sessions.
- No SQL built by string concatenation.
