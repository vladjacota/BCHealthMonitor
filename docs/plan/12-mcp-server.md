# 12 - MCP server

**Status:** Done (PR #13, review follow-up PR #14; investigation: `docs/MCP_SERVER.md`)

## Goal
Let AI agents (Claude Code, Copilot, BC agents) ask an on-premises node "how is BC doing?". Microsoft's BC MCP
server and Admin Center MCP only cover BC online, so on-prem has a gap.

## Scope
- Official C# MCP SDK (`ModelContextProtocol.AspNetCore`; check current docs via Context7 before starting),
  Streamable HTTP transport on the existing Kestrel host at `/mcp`.
- Read-only tools by default: `get_health`, `get_sessions`, `get_system_metrics`, `get_scheduler_state`,
  `get_recent_log_errors`.
- Control tools (`set_scheduler_override`) only when enabled in config and behind step 06 auth.

## Depends on
06 (auth), 07 (runner), 09 (timeouts).

## Decisions (owner, 2026-12-07, after the investigation in `docs/MCP_SERVER.md`)
- **Access:** every `/mcp` call needs the `X-Api-Key` header (`Server:ApiKey`); without a configured key `/mcp` is
  off (fail closed, like the control endpoints). `Mcp:Enabled` defaults to false.
- **Tools:** `get_node_status`, `get_capacity`, `get_bc_status`, `get_scheduler_state`, `get_recent_problems`,
  `get_configuration` (no secrets), all read-only.
- **Control:** `set_scheduler_override` / `clear_scheduler_override` built now, offered only when
  `Mcp:AllowControl` is true; same two-step confirmation as `POST /scheduler/enable|disable`.

## Results (2026-12-07)
- `ModelContextProtocol.AspNetCore` 2.4.1 (stable, net10.0), Streamable HTTP, stateless, on the existing Kestrel
  host at `/mcp`. API checked by reflection before coding (tool annotations, `MapMcp` returns an endpoint builder,
  the client accepts an `HttpClient`).
- `Mcp:Enabled` (default false) and `Mcp:AllowControl` (default false). The API key check is the one the control
  endpoints use (`ApiKeyFilter.Reject`): 403 without a configured key, 401 for a missing or wrong key.
- `NodeTools`: the six read-only tools, `ReadOnly = true`. They reuse `EndpointAnswer` (the node headline moved
  there as `NodeState()`, shared with the status page), `HealthEvaluator`, `GetCachedState()`; no I/O.
  `get_recent_problems` reads `RecentProblems`, an in-memory Serilog sink of the last 200 warnings and errors.
  `get_configuration` shows only the SQL server and database names, `api_key_set`, `otlp_headers_set` (single database: the
  connection string's own database, as `database`; multitenant: the tenant list).
- `SchedulerControlTools`: `set_scheduler_override` (`Destructive = true`, two-step token flow through
  `RequestChangeAsync`, same as the REST endpoints) and `clear_scheduler_override` (`Destructive = true` too, after
  review: it also lifts a halt, so automatic control may restart BC without a token). `get_node_status` lists
  `not_passing` straight from `HealthEvaluator` (all seven checks, including total sessions), so it still explains
  the node while starting or draining.
- Tests (`McpServerTests`, the SDK's own MCP client in-process): off by default (404); 403 / 401 without a valid key;
  six read-only tools marked read-only, eight with control and both control tools marked destructive; `get_node_status`
  pools match the HTTP codes of `/health/client` and `/health/webservices`; `get_configuration` never contains the
  SQL password, OTLP header or API key; recent problems newest first with the exception; the two-step override.
- Live (NMD-DEV-TST, real MCP client): tools listed with `readOnlyHint`, READY, both pools IN, SQL counts enforced,
  memory warning shown; 6-13 ms per tool call.
- Code review after the merge (PR #14), each with a test that failed first:
  - The SDK logged three Information lines per tool call: `ModelContextProtocol` is now at Warning, like `Microsoft`.
  - Bad API keys (no key needed to send them) logged one warning each, so a burst pushed every real problem out of
    `get_recent_problems`: `RejectedKeyLog` keeps it to one warning a minute with the count of the rest (also for
    the control endpoints).
  - `not_passing` entries carry `affects_pools`; total sessions, CPU and memory say they are information only.
  - The "capacity enforced" rule is one function, `HealthEvaluator.CapacityEnforced`, used by the evaluator and
    `get_capacity`.
