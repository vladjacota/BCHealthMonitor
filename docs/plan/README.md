# Improvement roadmap

Started 2026-12-04 from a full code review. Each step below has its own file with: goal, evidence, scope,
acceptance criteria, how to verify, and decisions that need the owner. A step file must be enough for an agent
(or a person) to pick the work up without the original conversation.

## Status

| #  | Step | Status | Branch / PR |
|----|------|--------|-------------|
| 01 | [.NET 10 upgrade](01-net10.md) | Done | #1 |
| 02 | [Tests, CI, CLAUDE.md](02-tests-ci.md) | Done | #2 |
| 03 | [Fix Client Type mapping](03-client-type-mapping.md) | Done | #3 |
| 04 | [Per-node session counts](04-per-node-sessions.md) | In review | `feature/per-node-sessions` |
| 05 | [Scheduler control that actually works](05-scheduler-control.md) | Todo (A: planned restart) | |
| 06 | [Secure the control endpoints](06-endpoint-security.md) | In review | `feature/endpoint-security` |
| 07 | [One robust PowerShell runner](07-powershell-runner.md) | In review | `feature/powershell-runner` |
| 08 | [Version detection + ServiceName](08-version-servicename.md) | Todo | |
| 09 | [Probe timeouts](09-probe-timeouts.md) | Todo | |
| 10 | [Status page + small fixes](10-small-fixes.md) | Todo | |
| 11 | [OpenTelemetry + built-in health checks](11-otel-healthchecks.md) | Todo | |
| 12 | [MCP server](12-mcp-server.md) | Todo | |

Statuses: Todo, Todo - needs decision, In progress, In review, Done.

**Order (changed 2026-12-05):** 07 -> 06 -> 05, then 08 onwards. Step 05 restarts BC services, so it needs the
PowerShell runner with timeouts (07) and authenticated control endpoints (06) first.

## How we work (per step)

1. Branch from `master` (or from the previous step's branch while its PR is open): `feature/<step-slug>`.
2. Read the step file. If it has an open **Decision**, ask the owner before coding.
3. For bugs: write a failing test first, then fix. Keep the build at 0 warnings.
4. Verify locally: `dotnet test`, then run against `DEV-VLD` (see `CLAUDE.md`). Paste the evidence
   (log lines, endpoint output) into the PR.
5. The owner runs the exe and checks `/status`.
6. Set the step's **Status** here and in its file, commit, push, open a PR. The owner merges.

## Out of scope for now

- Merging with the successor projects (`U-NMD-HealthCheck`, `NMD BCHealthSidecar`). Decide after step 05
  whether fixes get ported there.
