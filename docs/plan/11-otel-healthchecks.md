# 11 - OpenTelemetry + built-in health checks

**Status:** In review (PR #12)

## Goal (original)
Use platform building blocks instead of custom ones: `Microsoft.Extensions.Diagnostics.HealthChecks`, and
OpenTelemetry metrics + traces + logs with `/metrics` kept working and OTLP optional.

## Findings (2026-12-07)
- `/metrics` exported **47 KB / 416 lines** per scrape: only 11 of ~85 metric families were ours. prometheus-net 8
  exports every .NET meter and event counter by default (32 `private_internaldiagnostics` families alone).
- OpenTelemetry's Prometheus exporter (`OpenTelemetry.Exporter.Prometheus.AspNetCore`) is still **beta**
  (1.21.0-beta.1) and renames metrics (unit suffixes): it would break dashboards and alerts. The OTLP exporter
  (1.21.0) and `Serilog.Sinks.OpenTelemetry` (4.3.0) are stable.
- prometheus-net's `MeterAdapter` exports a .NET `Meter` instrument as `<meter name>_<instrument name>`; histogram
  buckets come from `ResolveHistogramBuckets`; it does **not** bridge the synchronous `Gauge<T>` (.NET 9), only
  observable gauges. Verified with a throwaway program before changing code.

## Decisions (owner, 2026-12-07)
- **Standard meters, keep names:** record the metrics with `System.Diagnostics.Metrics` (meter `bc_health`), keep
  `/metrics` on prometheus-net with the exact 1.1.0 names, labels and buckets, cut the .NET internals, add optional
  OTLP export (off by default).
- **No `Microsoft.Extensions.Diagnostics.HealthChecks`:** `/health/live` and `/health/ready` already answer from
  memory in ~1 ms and HAProxy / NetScaler use them; the library would be a second, slower way to say the same.
- **No traces:** a few small requests per probe round; logs and the latency histogram cover them.

## Results
- `HealthMetrics` is a `Meter` (`bc_health`) with observable gauges and a histogram; call sites unchanged.
- `MetricsExport`: prometheus-net bridges only the `bc_health` meter (plus basic `process_*` metrics);
  `/metrics` is **6.4 KB / 112 lines** (was 47 KB / 416 lines). The bridge's own
  `prometheus_net_meteradapter_instruments_connected` (= 11) stays as a wiring check.
- OTLP (`Telemetry:OtlpEndpoint`, `OtlpProtocol` grpc | http/protobuf, `OtlpHeaders`, `ExportIntervalSeconds`,
  `ExportLogs`): metrics through the OpenTelemetry SDK, logs through Serilog's OpenTelemetry sink; resource
  attributes `service.name`, `service.instance.id`, `host.name`, `bc.instance`. Nothing is loaded when the
  endpoint is empty.
- Tests: `MetricsContractTests` pins the 11 names, types, the 4 `endpoint` labels and the 12 histogram buckets
  (written first, passed on the old code, still passes); the noise test failed on the old code.
  `OtlpExportTests` runs a fake OTLP receiver and checks that metrics (`/v1/metrics`) and logs (`/v1/logs`) arrive
  with the configured header, and that no `MeterProvider` exists without an endpoint.
- Single-file publish still works (113 MB exe).

## Acceptance criteria
- Existing LB probes unchanged; existing metric names kept or mapped and documented. **Met:** names, labels and
  buckets unchanged (contract test); help texts gain a type suffix such as "(ObservableGauge`1)", which queries
  don't use.
