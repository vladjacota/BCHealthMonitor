# 06 - Secure the control endpoints

**Status:** In review (branch `feature/endpoint-security`)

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

## Result (2026-12-05)
- `ApiKeyFilter` on `POST /scheduler/enable`, `POST /scheduler/disable`, `DELETE /scheduler/override`:
  no key configured -> 403 (disabled), missing/wrong key -> 401 (logged with remote address), correct -> handler.
  SHA-256 + `CryptographicOperations.FixedTimeEquals`. Startup logs a warning when no key is set.
- `Server:BindAddress`: `*` (default, unchanged behaviour), `localhost`, or an IP.
- `install.ps1`: generates a 64-hex-char key on first install (shown once), `-ApiKey` to set one, restricts the
  settings file ACL to Administrators, SYSTEM and the service account, `-AllowFrom` limits the firewall rule.
  `upgrade.ps1` keeps the existing settings, so upgraded servers have control endpoints disabled until a key is set
  (documented in README).
- 19 integration tests via `WebApplicationFactory` with a fake scheduler (nothing touches BC).
- Live: 403 without configured key; 401 without/with wrong key; 200 with key (against a non-existent instance
  name); `GET` endpoints open; `BindAddress=localhost` listens on 127.0.0.1 and ::1 only.
