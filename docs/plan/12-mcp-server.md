# 12 - MCP server

**Status:** Todo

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
