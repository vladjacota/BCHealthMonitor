# Status page: spike (2026-12-06)

Goal: an operator opens `/status` and knows within 5 seconds whether this node takes traffic and why not, and the
page loads as fast as the other monitor status pages we have. Basis for roadmap step 10.

## 1. Speed: measured against the other monitors

Same laptop, same harness (HttpClient, warm, 100 samples), both apps on .NET (U-NMD-HealthCheck on .NET 8).
NMD BCHealthSidecar's `/dashboard` was not measured: its source does not build as-is (missing
`System.ServiceProcess.ServiceController` reference); structurally it is the same kind of page (server-rendered
from in-memory state, meta refresh 10 s, no JavaScript).

| Page | p50 | p95 | p99 | Size |
|--|--|--|--|--|
| U-NMD-HealthCheck `/status` (JSON, in-memory) | 1.3 ms | 2.0 ms | 4.3 ms | 210 B |
| U-NMD-HealthCheck `/live` | 1.4 ms | 3.7 ms | 5.7 ms | 66 B |
| **BCHealthMonitor `/status` (HTML)** | **1.2 ms** | **2.7 ms** | **6.7 ms** | 5.8 KB |
| BCHealthMonitor `/health/details` (JSON) | 1.2 ms | 2.2 ms | 2.8 ms | 1.3 KB |
| BCHealthMonitor `/health/ready` | 1.0 ms | 2.0 ms | 2.9 ms | 227 B |

Warm, the pages are equally fast. **The real usage pattern is not warm:** the browser reloads every 10 s, and
`/status` still does I/O for the scheduler state (settings file every 5 s, WMI start time every 60 s).
Measured at a 10 s cadence for 2 minutes:

| Request | 1st after start | typical | once a minute |
|--|--|--|--|
| `/status` ms | **572** (cold code path) | 3-18 | **47, 139** (WMI refresh) |

U-NMD-HealthCheck answers from memory only, without such spikes. **To be as fast in every case, `/status` must do
no I/O and the page code must be warmed up at startup.**

## 2. Practices (what the page is for)

- Design for one audience: the operator deciding "is this node OK to take traffic, and if not, why?"
  ([AWS: building dashboards for operational visibility](https://aws.amazon.com/builders-library/building-dashboards-for-operational-visibility),
  [AWS Well-Architected OPS10-BP06](https://docs.aws.amazon.com/wellarchitected/latest/framework/ops_event_response_dashboards.html)).
- **Every element must support a decision or an action; extra widgets are noise**
  ([AWS OPS08-BP05](https://docs.aws.amazon.com/wellarchitected/latest/framework/ops_workload_observability_create_dashboards.html)).
- Identifiable within 5 seconds; color emphasizes the most important item
  ([VMware Aria Operations dashboard practices](https://docs.vmware.com/en/VMware-Aria-Operations/8.12/Best-Practices/GUID-7F62EB24-8820-4CA8-8279-ABE45076A5BE.html)).
  Color always comes with a text label (not color alone).
- Dashboards complement alerts, they don't replace them (same source): trends and history belong in Prometheus /
  Grafana, not on this page.
- Show how fresh the data is (the page answers from background probes).
- Small and self-contained: server-rendered HTML, inline CSS, no JavaScript, no external assets, `no-store`,
  meta refresh 10 s (same as the sidecar dashboard).

## 3. Content: keep and cut

Today the page shows CPU, memory (4 values), 5 session values, 7 scheduler values and every passing check, but not
the two things an operator opens it for: **is this node in each load-balancer pool, and if not, why**, and **how
fresh is the data**.

**Keep (each answers an operator question):**

| Section | Content | Question |
|--|--|--|
| Banner | READY / NOT READY + the reason; data age | Does this node take traffic? |
| Load balancer | Web client pool: IN / OUT + reason; Web services pool: IN / OUT + reason | Which pool, why out? |
| Capacity | Client sessions x / Max (Warning); web service sessions x / Max; "not enforced: counts from ..." when not SQL | How close to being taken out? |
| BC | BC version; deep check result and age | Is BC serving requests? |
| Scheduler | Running value (on / off / not verified); should be; restart pending; halted (only when set); operation in progress (only when set); reason | Is a restart pending or did automation stop? |
| Warnings | Only checks that are not passing (CPU and memory appear here only when over Warning) | What else needs a look? |
| Footer | Server, instance, monitor version, refresh 10 s | Where am I? |

**Cut (not needed or nice to have):**
- CPU and memory values while they pass; memory available / total MB (warn-only signals since step 09; trends are
  in Prometheus)
- Background and total session counts (no load-balancer decision uses them on this page)
- Session source when it is SQL (shown only when capacity is not enforced)
- "Business hours: yes/no" and "Override active: no" as separate rows (the scheduler reason says it)
- Uptime and check duration (`duration_ms`)
- The list of passing checks

## 4. Targets for step 10

- `/status` does **no I/O**: scheduler state comes from a background-maintained snapshot.
- Page code warmed up at startup: no cold first request.
- At a 10 s cadence for 2 minutes: **every** request <= 10 ms on the dev laptop (no 47 / 139 / 572 ms outliers);
  warm p99 <= U-NMD-HealthCheck `/status` + 2 ms.
- HTML <= 6 KB, no JavaScript, no external requests, every value HTML-encoded, `Cache-Control: no-store`.
- Status always as text + color.

## 5. Outcome (step 10)

Implemented as specified; measurements and what changed are in `docs/plan/10-small-fixes.md` ("Results"). In short,
on this spike's harness: no I/O on the page, warm-up at startup, every request <= 4.3 ms over 2 minutes at the 10 s
refresh including the first (U-NMD-HealthCheck in the same runs: 21-23 ms first), warm p99 0.7 ms, 2.2 KB.
