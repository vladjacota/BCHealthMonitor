# 06 - Secure the control endpoints

**Status:** Todo (decided 2026-12-05: API key)

## Problem
`POST /scheduler/enable|disable` and `DELETE /scheduler/override` have no authentication. Kestrel listens on
`IPAddress.Any` and `install.ps1` opens the port in the firewall for every source.

## Decision needed (owner)
- **API key** header (simple, works from the LB/scripts) or **Windows authentication** (Negotiate; ties to AD groups).

**Decision (owner, 2026-12-05): API key.** Header `X-Api-Key`; key in config (`Server.ApiKey`), compared in
constant time; if no key is configured the control endpoints are disabled (fail closed), not open.
`install.ps1` can generate a random key on first install.

## Scope
- Auth on all state-changing endpoints; read-only `/health*`, `/metrics` stay anonymous.
- Config `Server.BindAddress` (default: all, to stay compatible), documented localhost option.
- `install.ps1`: optional `-AllowFrom` to restrict the firewall rule to LB/monitoring IPs.

## Acceptance criteria
- Unauthenticated POST returns 401; integration tests via `WebApplicationFactory`.
