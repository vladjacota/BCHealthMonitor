# 09 - Fast, truthful probes for HAProxy and NetScaler

**Status:** In review (PR #9)

Analysis, measurements and sources: **`docs/HEALTH_PROBES.md`**. Owner decisions (2026-12-06): tiered design and
targets approved; deep check = authenticated `Company` request every 30 s; target load balancers HAProxy and
NetScaler.

## Problem (measured)
- Health checks run inside the request. BC stopped: `/health/client` 4.07 s (first 12.9 s), `/health/details`
  18 s. Both target load balancers time out at 2 s.
- **SQL unreachable while BC is healthy: first probe 26 s -> healthy nodes are marked down; SQL is shared, so the
  whole farm can go down.**
- A refused connection to `localhost` costs 4.07 s (IPv6 + IPv4 retries); `127.0.0.1` 2.03 s.
- SQL uses the default 15 s connect timeout. The WMI start-time lookup costs 1.2 s per call.
- "BC answers" falls back to "Windows service running" (`$metadata` gets 401), so an expired license or a
  half-started BC counts as up. The restart executor (step 05) waits on this check.
- CPU > 85 % or memory > 90 % returns 503 on every node at the same time (seen live at 90 % memory).
- "Unreachable" returns 504; startup is a fixed 20 s delay.

## Scope
1. **Background health engine** with three tiers (interval / per-check timeout):
   - Fast, 2 s / 1 s: Windows service status + **anonymous** `GET <BaseUrl>/ODataV4/$metadata` on `127.0.0.1`
     (401/2xx = up; 503/404/refused/timeout = down). A TCP connect is not instance-specific (shared port 9048).
   - Medium, 5 s: SQL session counts (connect timeout 2 s, command timeout 2 s), CPU, memory. Failure keeps the last
     value, marked stale; never blocks readiness.
   - Deep, 30 s while passing (2 s while failing or before the first pass) / 5 s: authenticated
     `GET <BaseUrl><HealthEndpoint>` (default `/ODataV4/Company`, optional `?tenant=`). 2xx pass; 401/403 pass with
     a warning (no BC user); anything else fails. Two consecutive failures -> not ready.
   - Each tier runs in its own loop; Prometheus gauges are updated per round, not per request.
2. **Endpoints answer from the latest result** with no I/O: `/health/live` (process up), `/health/ready` (new),
   and the existing `/health`, `/health/client`, `/health/webservices`, `/health/details`, `/status` keep their
   contracts. Every answer carries the result's age.
3. **Staleness guard:** fast tier older than 10 s -> `/health/ready` and the load-balancer endpoints answer 503.
4. **Status semantics:** 503 for every "out of rotation" answer (no 504); CPU/memory are warn-only (200);
   session capacity keeps 503 with hysteresis (out at `Max`, back in below `Max` - `RecoveryMargin`), **only on
   SQL-sourced counts** (or the last good SQL value <= 60 s old); fallback counts only warn.
   Body includes IETF-style `status: pass | warn | fail`.
5. **Startup gating** replaces `StartupDelaySeconds`: ready after the first good fast-tier and deep-tier check
   (setting kept as an upper bound for compatibility).
6. **Cache the BC service process start time** (WMI) per service process id.
7. **`RestartExecutor` probes BC directly after the service is Running** and waits for a fresh pass; it never
   reuses an earlier snapshot.
8. **Docs:** README section for HAProxy and NetScaler with the config examples from `docs/HEALTH_PROBES.md`, and
   the `DrainSeconds` formula (30 s default fits both).
9. `BCAvailabilityService` is removed: the `Strategy` and `TcpPort` settings no longer have an effect (README and
   PR note). Verified: the deep check keeps at most one BC web-service session (see `docs/HEALTH_PROBES.md`).

## Acceptance criteria
- **p99 <= 100 ms, never > 500 ms** for `/health/ready`, `/health/client`, `/health/webservices` in all three
  scenarios: BC running, BC stopped, SQL unreachable (measured with `measure-endpoints`-style runs, 50+ samples).
- SQL unreachable + BC healthy -> load-balancer endpoints stay **200**.
- BC stopped -> **503 within <= 3 s** of the stop (fast tier), never 504.
- An expired-license or half-started BC -> **at startup** never ready (deep check must pass once); **a BC that was
  serving and then fails** -> not ready within ~34 s (the first failure is seen up to 30 s later, the second 2 s
  after it). Both only **when the service account is a BC user**; without one, only "BC answers" is verified.
- SQL unreachable with non-zero client sessions -> capacity checks warn, endpoints stay 200.
- CPU/memory over threshold -> 200 with `warn`.
- Session count oscillating around `Max` does not flap (hysteresis test).
- Restart executor (step 05) only undrains after the deep check passes.
- Unit tests for the tier scheduler (fake time), hysteresis, staleness guard and status mapping; integration tests
  for the endpoints; CI green.

## Out of scope (possible follow-ups)
- HAProxy `agent-check` responder (ready / drain / maint / weight %) for capacity-based weighting.
- Locking `/health/details` and `/status` behind the API key (step 10).

## Result (2026-12-06)
- `Services/Probing/`: `HealthProbeEngine` (three independent loops; one fast round before the loops start),
  `BcProbe`, `HealthEvaluator` and `ProbeRules` (pure, unit-tested), `HealthSnapshotStore`, `HealthMetrics`.
  `HealthCheckService` answers from the snapshot. `BCAvailabilityService` and `CacheService` removed.
- Startup gating: never ready before the deep check has passed once (seen live: an expired-license instance was
  READY for ~2 s before this rule).
- Deep check skipped (fails at once) when the fast tier knows the service is down: startup 11.6 s -> 5.3 s.
- Session-source problems logged on change, not every round.
- 23 new tests (206 total).

**Measured (60 samples each, monitor running as a normal process on the dev laptop):**

| Scenario | p50 | p99 | Answer |
|--|--|--|--|
| BC running (NMD-DEV-TST) | ~1 ms | <= 27 ms | 200 pass |
| BC stopped (BC170) | ~1 ms | <= 6 ms | 503 fail (1.2.0 before: 504 after 4-18 s) |
| SQL unreachable, BC healthy | ~1 ms | <= 20 ms | **200** (before: 26 s, node marked down) |
| BC running, license expired (LSCentral28-2) | ~2 ms | <= 35 ms | 503, never ready: "BC has not served a request yet: HTTP 400: Your program license has expired." |

Review fixes: upgrade guardrails (`upgrade.ps1` waits for `/health/ready` and prints the reason; README "Upgrading
to 1.2.0"; tenant problems logged as an error naming `Probes:Tenant`; legacy `$metadata` deep path mapped to
`Company`), HTTPS (no `localhost` rewrite; TLS reason shown; `AcceptAnyServerCertificate`), fast-tier timeout
tolerance (`FastTimeoutsBeforeDown` = 2; definitive answers count at once), serialized READY/NOT READY logging.

**Live stop/start test (2026-12-06, NMD-DEV-TST, owner's OK, `sc stop` / `sc start`):**

| Time | Event |
|--|--|
| 14:30:20.614 | service StopPending |
| 14:30:22.730 | `/health/ready` 503 "Service ... is Stopped": **2.1 s** after the stop began (target <= 3 s) |
| 14:31:06.151 | service Running, but BC answers "HTTP 503: The tenant 'master' is not accessible" (still mounting): **not ready** |
| 14:32:20.381 | first deep-check pass -> READY (74 s after "Running") |

Found and fixed: each BC error carries a new CorrelationId, so the "log on change" check logged 35 warnings in
70 s; the CorrelationId is now stripped.

Also observed: the laptop was suspended for ~9.5 min; on wake the first answer was 503 "Health data is stale (571 s
old)" and the node was ready again 1.7 s later (staleness guard working as designed).
