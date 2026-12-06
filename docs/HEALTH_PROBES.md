# Health probes for load balancers: practices, timing and targets

Analysis from 2026-12-06, the basis for roadmap step 09 (`docs/plan/09-probe-timeouts.md`).
Target load balancers: **HAProxy** and **NetScaler** (owner decision). Measurements were taken on the dev laptop
against real BC instances (NMD-DEV-TST running, BC170 stopped).

## 1. Practices the sources agree on

1. **Separate liveness from readiness.** Liveness = "the monitor process answers" (no dependencies). Readiness =
   "this node can serve BC traffic now". Load balancers use readiness.
2. **Readiness checks only critical dependencies, each with its own timeout.** A slow or optional dependency must
   not take a node out ("cascading failure from deep probes").
3. **Avoid correlated failure.** Checks that depend on something every node shares (SQL) or that every node hits at
   the same time (CPU, memory) can mark all nodes unhealthy at once. HAProxy and NetScaler do not fail open:
   that is a full outage caused by the health check.
4. **Answer from a background loop.** Run checks periodically, cache the result, return it instantly; size the
   staleness against the detection time you need.
5. **Status codes:** 200 = in rotation, 503 = out. "Degraded" stays 200 with a warning in the body (IETF draft
   `application/health+json`: pass / warn / fail).
6. **Probes don't authenticate:** keep the load-balancer endpoint anonymous and minimal; detailed diagnostics behind
   authentication or network restrictions.
7. **Startup gating:** not ready until BC really answers (no fixed delay).
8. **Graceful drain:** fail readiness first, wait until the load balancer has noticed, then restart or stop.
9. **Capacity-based removal needs hysteresis,** otherwise nodes flap around the threshold.
10. **Restrict access** to the load balancer and monitoring sources.

## 2. What the load balancers expect (vendor defaults)

| | HAProxy | NetScaler |
|--|--|--|
| Interval | `inter 2s` | `interval 5` s |
| Timeout | `timeout check`, defaults to `inter` = **2 s** | `resptimeout 2` s |
| Down after | `fall 3` failures | `retries 3` failures |
| Up after | `rise 2` successes | first success after `downTime` (re-probe wait for a DOWN service) |
| Time to mark a dead node down | ~6-8 s | ~15-17 s |
| Time to bring a node back | ~4 s | up to `downTime` + interval |

Other load balancers for reference: Kubernetes 1 s timeout; F5 5 s / 16 s; Azure LB 5-15 s; AWS ALB 30 s / 5 s x 2;
IIS ARR 30 s; Azure Application Gateway 30 s / 30 s x 3.

**Consequence: a health answer must arrive well within 2 s, and the fastest detection to match is ~6 s (HAProxy).**

## 3. What the checks cost (measured)

| Check | Typical | First call / worst |
|--|--|--|
| Windows service status | 1 ms | 49 ms |
| TCP connect to BC port (running) | 4 ms | 68 ms |
| Authenticated OData `Company` | 10 ms | 60 ms |
| Authenticated `$metadata` | 381 ms | 1.4 s |
| SQL per-node session query (pooled connection) | ~0 ms | 148 ms |
| WMI `Win32_Service` (service process start time) | 1.2 s | 2.4 s |
| Connect to a **stopped** BC via `localhost` (IPv6 + IPv4 retries) | **4.07 s** | 4.1 s |
| Connect to a stopped BC via `127.0.0.1` | 2.03 s | 2.1 s |
| SQL server unreachable (default 15 s connect timeout) | 1 ms (cached error) | **14.8 s** |

## 4. Monitor 1.2.0 against these limits

| Scenario | `/health/client` | `/health/details` | HTTP | Verdict |
|--|--|--|--|--|
| BC running | 20 ms (first 821 ms) | 82 ms | 200 | OK except the first call |
| BC stopped | **4.07 s** (first 12.9 s) | **18 s** | 504 | Both load balancers time out before the answer; probes pile up |
| SQL unreachable, BC healthy | **26 s** on the first call | | 200 | **Healthy nodes are marked down; SQL is shared, so the whole farm goes down** |

## 4b. After step 09 (measured 2026-12-06)

| Scenario | p99 | HTTP |
|--|--|--|
| BC running | <= 27 ms | 200 |
| BC stopped | <= 6 ms | 503 |
| SQL unreachable, BC healthy | <= 20 ms | 200 |
| BC running, license expired | <= 35 ms | 503 (never ready) |

## 5. Targets (acceptance criteria for step 09)

1. **Request path:** p99 <= 100 ms, never above 500 ms, in every scenario (BC running, BC stopped, SQL down).
   Health requests do no I/O: they return the latest background result.
2. **Background checks in tiers:**

   | Tier | Checks | Interval | Per-check timeout | Effect |
   |--|--|--|--|--|
   | Fast | Service status + **anonymous** `GET <BaseUrl>/ODataV4/$metadata` on `127.0.0.1` (401 or 2xx = up) | 2 s | 1 s | Decides readiness |
   | Medium | SQL session counts, CPU, memory | 5 s | SQL connect 2 s, command 2 s | Capacity; a failure keeps the last value and never blocks readiness |
   | Deep | Authenticated `GET <BaseUrl><HealthEndpoint>` (default `/ODataV4/Company`) | 30 s while passing, 2 s while failing or before the first pass | 5 s | Two consecutive failures = not ready |

   Each tier runs in its own loop, so a slow deep check can never delay the fast tier.
3. **Staleness guard:** fast-tier result older than **10 s** -> readiness 503. The fast tier has no shared
   dependency, so this can only remove the node itself; 10 s (not 6 s) so a short CPU starvation on all nodes at once
   does not remove the farm, and it still fits NetScaler's ~15 s detection.
4. **Use `127.0.0.1`, not `localhost`,** and explicit connect timeouts everywhere.
5. **Cache the service start time** (WMI, 1.2 s); refresh only when the service process changes.
6. **CPU and memory are "warn" only** (200), shown on `/status` and in metrics; they never remove a node.
7. **Session capacity keeps 503, with hysteresis:** out at `Max`, back in below `Max` minus a margin.
8. **503 instead of 504** for every "out of rotation" answer; IETF-style `status: pass | warn | fail` in the body.
9. **Startup gating:** ready after the first successful fast-tier and deep-tier check (replaces the fixed delay).
10. **Drain:** `DrainSeconds` >= load balancer detection + monitor staleness + margin. HAProxy ~8 s, NetScaler
    ~17 s, + 3 s staleness -> **the 30 s default fits both**; document the formula.
11. **Detection end to end:** for a stopped service or an instance that stops serving its URL, the monitor adds at
    most ~3 s (2 s interval + 1 s timeout) to the load balancer's own detection: ~9-11 s on HAProxy, ~18-20 s on
    NetScaler. A BC that only *times out* (slow, alive) counts as down after 2 timeouts in a row (~5 s). A BC that
    answers but stops serving requests (deep check) is detected within ~34 s (30 s deep interval + 2 s retry).

12. **Capacity 503s only on SQL-sourced counts** (or the last good SQL value, at most 60 s old). The fallbacks
    (BC API, performance counter) count every session as a client session, and during a SQL outage every node falls
    back at the same moment: with them, capacity checks only warn.
13. **The restart executor never trusts an earlier result:** after the service is Running it probes BC directly
    until a fresh deep check passes.

### Verified before implementation (2026-12-06)

- **A TCP connect to the BC port is not instance-specific.** NMD-DEV-TST, DEV-VLD and LSCentral28-2 all serve OData
  on 9048 through http.sys, so the port answers while any of them runs. An anonymous request to the instance's own
  path is specific: running instance -> **401** (4 ms warm, 103 ms first); stopped instance whose URL is still
  reserved (LSC-43064) -> **503** from http.sys; unknown instance -> 404; nothing listening -> refused. The URL
  reservations are `http://+:9048/<instance>/`, so `127.0.0.1` works as host. The instance root (`/NMD-DEV-TST/`)
  answers 503 even when running: probe a real endpoint.
- **The deep check does not pile up BC sessions.** 10 authenticated `Company` requests 5 s apart through one
  connection, plus 3 on new connections: `[Active Session]` kept **one** web-service session for the caller (reused
  or replaced). The deep check adds at most one web-service session.
- **Without a BC user the deep check sees 401.** `install.ps1` defaults to LocalSystem; unless that identity is a
  BC user, the deep check can only prove "BC answers" (treated as pass with a warning, logged at startup), not
  "BC serves requests" - so detecting an expired license needs the service account to be a BC user.

## 6. Load balancer configuration (examples, check against your version's documentation)

### HAProxy

```haproxy
backend bc_webclient
    option httpchk GET /health/ready
    http-check expect status 200
    default-server inter 2s fall 3 rise 2
    server bc1 10.0.1.11:443 check port 5080 ssl verify none
    server bc2 10.0.1.12:443 check port 5080 ssl verify none
```

Use `/health/webservices` (with its capacity protection) for the web-service backend. HAProxy's `agent-check`
(the node reports `ready`, `drain`, `maint` or a weight %) is a possible later improvement for capacity handling.

### NetScaler

```
add lb monitor mon_bchm_ready HTTP -respCode 200 -httpRequest "GET /health/ready" -destPort 5080 -interval 5 -resptimeout 2 -retries 3
bind service svc_bc1_webclient -monitorName mon_bchm_ready
```

Leave `resptimeout` at 2 s or more; keep `interval` greater than `resptimeout` (NetScaler requires it).

## Sources

- Microsoft: [Health Endpoint Monitoring pattern](https://learn.microsoft.com/azure/architecture/patterns/health-endpoint-monitoring),
  [Health checks in ASP.NET Core](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks),
  [Azure Load Balancer probes](https://learn.microsoft.com/azure/load-balancer/load-balancer-custom-probe-overview),
  [Application Gateway probes](https://learn.microsoft.com/azure/application-gateway/application-gateway-probe-overview),
  [IIS ARR health test](https://learn.microsoft.com/iis/extensions/configuring-application-request-routing-arr/http-load-balancing-using-application-request-routing)
- HAProxy: [Health checks](https://www.haproxy.com/documentation/haproxy-configuration-tutorials/reliability/health-checks/),
  [Enabling health checks](https://haproxy.com/blog/how-to-enable-health-checks-in-haproxy),
  [GitLab HAProxy control plane (agent-check, drain)](https://handbook.gitlab.com/handbook/engineering/architecture/design-documents/haproxy_control_plane/)
- NetScaler: [Monitor parameters](https://docs.netscaler.com/en-us/citrix-adc/current-release/load-balancing/load-balancing-configure-monitors/configuring-monitoring-parameters.html),
  [HTTP monitor flapping](https://support.citrix.com/external/article/207195/netscaler-http-monitor-fluctuates-betwee.html)
- AWS: [Builders' Library: implementing health checks](https://aws.amazon.com/builders-library/implementing-health-checks/),
  [ALB target group health checks](https://docs.aws.amazon.com/elasticloadbalancing/latest/application/target-group-health-checks.html),
  [ECS connection draining](https://docs.aws.amazon.com/AmazonECS/latest/bestpracticesguide/load-balancer-connection-draining.html)
- [Kubernetes probes](https://kubernetes.io/docs/concepts/workloads/pods/probes/),
  [F5 monitors](https://techdocs.f5.com/en-us/bigip-15-1-0/big-ip-local-traffic-manager-monitors-reference/monitors-concepts.html),
  [IETF draft: health check response format](https://datatracker.ietf.org/doc/html/draft-inadarei-api-health-check)
