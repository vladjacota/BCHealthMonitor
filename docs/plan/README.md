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
| 04 | [Per-node session counts](04-per-node-sessions.md) | Done | #4 |
| 05 | [Scheduler control that actually works](05-scheduler-control.md) | Done | #7 |
| 06 | [Secure the control endpoints](06-endpoint-security.md) | Done | #6 |
| 07 | [One robust PowerShell runner](07-powershell-runner.md) | Done | #5 |
| 08 | [Version detection + ServiceName](08-version-servicename.md) | Done | #8 |
| 09 | [Fast, truthful probes (HAProxy, NetScaler)](09-probe-timeouts.md) | Done | #9 |
| 10 | [Status page + small fixes](10-small-fixes.md) | Done | #10, #11 |
| 11 | [OpenTelemetry + built-in health checks](11-otel-healthchecks.md) | Done | #12 |
| 12 | [MCP server](12-mcp-server.md) | Done | #13, #14 |
| 13 | [Validate the configuration at startup](13-config-validation.md) | Todo | |
| 14 | [Farm-safe automatic restarts](14-farm-safe-restarts.md) | Todo | |
| 15 | [Release 1.2.0 and first deployment](15-release-1.2.0.md) | Todo | |
| 16 | [Ideas from the successor projects (spike)](16-successor-ideas.md) | Todo | |

Statuses: Todo, Todo - needs decision, In progress, In review, Done.

**Order (2026-12-08):** 13 -> 14 -> 15; 16 any time. 1.2.0 is not deployed anywhere yet and will run on
farms, so validation and farm-safe restarts go in before the first deployment.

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

- Merging with the successor projects (`U-NMD-HealthCheck`, `NMD BCHealthSidecar`). Owner (2026-12-08): no merge;
  only take ideas from them (step 16).
