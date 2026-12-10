# 15 - Release 1.2.0 and first deployment

**Status:** Todo

## Goal
1.2.0 is tagged, has upgrade notes, and runs on a test farm, so the next steps are driven by real use and not only
by the dev laptop.

## Evidence
- `BCHealthMonitor.csproj` says `1.2.0`; there is no git tag and no changelog. Steps 01-12 landed since 1.1.0.
- Owner (2026-12-08): 1.2.0 is not deployed anywhere.
- Breaking changes since 1.1.0 an operator must know about (at least): scheduler control is off by default
  (`SchedulerControl:Enabled`); control endpoints and `/mcp` need `Server:ApiKey`; `/metrics` reworked (names kept,
  see `MetricsContractTests`); new `Probes:*` settings; the BC API session fallback is gone (#11).

## Scope
- `CHANGELOG.md`: 1.2.0 changes since 1.1.0, grouped by what an operator does about them.
- Upgrade notes: settings to add or review when coming from 1.1.0; what `upgrade.ps1` keeps.
- CI: a tag `v*` publishes the single-file exe as a GitHub release asset.
- Deployment to a test farm (owner picks the servers) with `install.ps1`: load balancer pointed at
  `/health/client` and `/health/webservices`; `/status` and the MCP tools checked on each node.
- Findings from the deployment become fixes or new steps.

## Acceptance criteria
- Tag `v1.2.0` with the exe attached, built by CI.
- Every breaking change in the changelog has an upgrade action.
- On the test farm: every node READY, IN both pools; stopping one BC service takes that node OUT of the pool
  within the times in `HEALTH_PROBES.md`, and back IN after it starts. Evidence in the PR.

## Depends on
13 and 14, unconditionally: 1.2.0 will run on farms (owner, 2026-12-08), so it does not ship before farm-safe
restarts land.
