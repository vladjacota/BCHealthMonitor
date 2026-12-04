# 11 - OpenTelemetry + built-in health checks

**Status:** Todo

## Goal
Use platform building blocks instead of custom ones.
- `Microsoft.Extensions.Diagnostics.HealthChecks` with `/live` (process up) and `/ready` (BC usable) alongside the
  existing endpoints, which keep their contract for the load balancer.
- OpenTelemetry metrics + traces + logs; Prometheus exporter keeps `/metrics` working, OTLP optional
  (Azure Monitor / Grafana).

## Acceptance criteria
- Existing LB probes unchanged; existing metric names kept or mapped and documented.
