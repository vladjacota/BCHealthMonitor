# 04 - Per-node session counts

**Status:** In review (branch `feature/per-node-sessions`)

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

## Result (2026-12-05)
- `ActiveSessionQuery` builds the SQL: always `[Server Instance Name] = @instance AND [Server Computer Name] = @computer`,
  plus `[Server Instance ID] IN (@id0..)` with the IDs of this node's running instances (`[Server Instance].[Status] = 0`).
  If the instance is not registered as running, the count is 0 without querying sessions.
- New settings: `BCInstance:ApplicationDatabase` (multitenant; where `[Server Instance]` lives) and
  `BCInstance:ServerComputerName` (default: machine name). All values are SQL parameters.
- Status values observed: 0 = running instances; 1 = old stopped NMD-AL-DEV rows in `NMD_T_MASTER`. Tenant databases
  can keep a stale `[Server Instance]` copy, so the list is never read from a tenant database.
- 10 new test cases. Live results:

| Setup | Old query | New |
|--|--|--|
| DEV-VLD on NMD-AL-DEV (5 orphaned rows) | 5 | 0 |
| Name = NMD-AL-DEV (the orphans' own name, instance not running) | 5 | 0 |
| NMD-DEV-TST multitenant + ApplicationDatabase | all rows | 1 web service (= SQL) |
| NMD-DEV-TST multitenant, no ApplicationDatabase | all rows | 1 web service |
| NMD-DEV-TST with ServerComputerName = OTHERNODE | all rows | 0 |
