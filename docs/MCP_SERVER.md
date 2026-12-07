# MCP server: investigation (2026-12-07)

Goal: let AI agents (Claude Code, GitHub Copilot, BC agents) ask an on-prem BC node "how are you doing, and why?"
through the Model Context Protocol. Basis for roadmap step 12.

## 1. What other monitoring MCP servers offer

| Server | Typical tools | Notes |
|--|--|--|
| Microsoft BC Admin Center MCP (preview) | Admin Center API: environments, updates, installed apps | **BC online only.** Leaves out endpoints that could disrupt an environment by accident (delete, rename, uninstall app) [1] |
| BC environment MCP | BC API pages, read-only by default | Business data, not operations; online only [1] |
| Community `d365bc-admin-mcp` | Admin Center plus `get_active_sessions`, `kill_active_sessions` | Online only; session control shown as a separate, risky group [1] |
| Grafana (`mcp-grafana`) | `query_prometheus`, metric and label discovery, `list_incidents`, alert rules | Write tools (alert rules) need write permissions; tool groups switched on with `--enabled-tools` [2] |
| Prometheus MCP | `execute_query`, `execute_range_query`, `list_metrics`, `get_targets`, `health_check` | Generic query access [3] |
| Datadog | `search_datadog_monitors`, `search_datadog_incidents`, logs, metrics, hosts | Each call checks read/write permission; guidance: grant read only unless writes are needed [4] |
| Dynatrace | `list_problems` (last 12 h), vulnerabilities, DQL queries | Problem-first: "what is wrong now" [5] |
| New Relic, Azure Monitor | NRQL / KQL queries, alerting, incident response, resource health | Query languages over a central store [5] |

**Patterns worth copying**
1. **Problem-first tools.** The most-used tools answer "what is wrong now and why" (Dynatrace `list_problems`,
   Datadog monitors and incidents), not raw counters.
2. **Read-only by default, writes opt-in.** Write tools need an explicit permission or switch (Datadog, Grafana);
   Microsoft leaves out disruptive operations entirely.
3. **Tool annotations.** `readOnlyHint: true` lets clients auto-approve; tools without hints are treated as
   destructive, and most clients ask the user before running those [6].
4. **Small, intent-named tools** with structured answers, rather than one generic "query" tool, when there's no
   query language behind them.

**What doesn't fit us:** query-language tools (PromQL, KQL, DQL) belong to central stores. Our node already
exports to Prometheus and OTLP (step 11); history and trends are there. The monitor's MCP answers about **this
node now**, and explains its own decisions.

## 2. The gap we fill

Microsoft's MCP servers cover BC online only. On-prem, an agent has no way to ask a BC node whether it's in the
load balancer pool and why not, whether BC serves requests, how close it is to capacity, or what the scheduler
is about to do. The monitor already knows all of this in memory (steps 09 and 10).

## 3. Proposed tools

Read-only, `readOnlyHint: true`, answered from memory like `/status` (no I/O), except the log tool:

| Tool | Answers | Source |
|--|--|--|
| `get_node_status` | READY / NOT READY / STARTING / DRAINING with reason and data age; web client and web services pool IN / OUT with reason; what isn't passing | `EndpointAnswer` (the same decision the load balancer sees) |
| `get_capacity` | Client, web service and total sessions vs Warning / Max; source (SQL or perf counter) and whether capacity is enforced; CPU, memory | Probe snapshot |
| `get_bc_status` | Service running, BC answers (fast probe), deep check result, failures in a row, age, latency; BC version | Probe snapshot |
| `get_scheduler_state` | Running value (or "not verified"), should be, restart pending, halted, override, restarts in 24 h, reason | `GetCachedState()` |
| `get_recent_problems` | Warnings and errors from the monitor's log (last N, or since a time) | Log file (bounded read) |
| `get_configuration` | Instance, BaseUrl, thresholds, probe intervals, scheduler hours (no secrets: no API key, no connection string, no OTLP headers) | Options |

Control (only if switched on, and behind `Server:ApiKey`; no `readOnlyHint`, `destructiveHint: true`):

| Tool | Does |
|--|--|
| `set_scheduler_override` | Same two-step flow as `POST /scheduler/enable|disable`: the first call returns the impact (client sessions that a BC restart would disconnect) and a token; a second call with the token restarts |
| `clear_scheduler_override` | Same as `DELETE /scheduler/override`; also destructive, since lifting a halt lets automatic control restart BC without a token |

Left out on purpose: restarting BC directly, killing sessions, arbitrary queries (same reasoning as Microsoft
leaving disruptive Admin Center operations out).

## 4. Technical shape

- Official C# SDK, `ModelContextProtocol.AspNetCore` 2.4.1 (stable, targets net10.0) [7]. Streamable HTTP on the
  existing Kestrel host at `/mcp`. Stateless (the v2 default): every tool is a single request/response.
- `Mcp:Enabled` (default **false**): nothing is mapped unless switched on.
- Tools reuse the pure pieces from steps 09 and 10 (`EndpointAnswer`, `HealthEvaluator`, `GetCachedState`), so an
  agent sees exactly what the load balancer, `/status` and `/metrics` see.
- Fleet: one MCP server per node; an agent lists several nodes in its client config. A farm-wide view is out of scope.

## 5. Outcome (step 12)

Built as proposed, with the owner's choices: API key for all of `/mcp`, all six read-only tools, control tools off
by default. Details and evidence: `docs/plan/12-mcp-server.md` ("Results").

Sources:
[1] [BC Admin Center API MCP](https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/administration/administration-center-api-mcp),
[BC MCP overview](https://learn.microsoft.com/en-us/dynamics365/business-central/dev-itpro/ai/mcp-overview),
[d365bc-admin-mcp](https://lobehub.com/mcp/demiliani-d365bcadminmcp);
[2] [Grafana MCP tools](https://grafana.com/docs/grafana/latest/developer-resources/mcp/reference/mcp-tools-table/);
[3] [prometheus-mcp-server](https://github.com/pab1it0/prometheus-mcp-server);
[4] [Datadog MCP tools](https://docs.datadoghq.com/mcp_server/tools/);
[5] [Dynatrace MCP](https://www.dynatrace.com/hub/detail/dynatrace-mcp-server/),
[New Relic MCP tools](https://docs.newrelic.com/docs/agentic-ai/mcp/tool-reference/),
[Azure MCP: Azure Monitor](https://learn.microsoft.com/en-us/azure/developer/azure-mcp-server/tools/azure-monitor);
[6] [MCP blog: tool annotations](https://blog.modelcontextprotocol.io/posts/2026-03-16-tool-annotations/);
[7] [MCP C# SDK v2](https://devblogs.microsoft.com/dotnet/announcing-v20-of-the-official-mcp-csharp-sdk/),
[ModelContextProtocol.AspNetCore on NuGet](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore).
