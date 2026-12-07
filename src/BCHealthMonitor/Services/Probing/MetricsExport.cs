using BCHealthMonitor.Configuration;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Prometheus;

namespace BCHealthMonitor.Services.Probing;

/// <summary>Where the <see cref="HealthMetrics"/> go: /metrics (always) and OTLP (when configured).</summary>
public static class MetricsExport
{
    private static readonly Lazy<IDisposable> PrometheusBridge = new(() =>
    {
        // Our meter plus basic process metrics only. prometheus-net 8 otherwise also exports every .NET meter and
        // event counter (1.2.0: 47 KB per scrape, 32 "private_internaldiagnostics" families).
        Metrics.SuppressDefaultMetrics(new SuppressDefaultMetricOptions
        {
            SuppressProcessMetrics = false,
            SuppressDebugMetrics = true,
            SuppressEventCounters = true,
            SuppressMeters = true
        });
        return MeterAdapter.StartListening(new MeterAdapterOptions
        {
            // Exported as "<meter>_<instrument>", i.e. bc_health_cpu_percent: the 1.1.0 names.
            InstrumentFilterPredicate = instrument => instrument.Meter.Name == HealthMetrics.MeterName,
            ResolveHistogramBuckets = _ => HealthMetrics.ProbeLatencyBuckets,
            MetricsExpireAfter = TimeSpan.FromDays(1) // the maximum; observable gauges are re-read on every scrape
        });
    });

    /// <summary>Once per process (the test host starts the app several times).</summary>
    public static void StartPrometheusBridge() => _ = PrometheusBridge.Value;

    /// <summary>OTLP metrics when <c>Telemetry:OtlpEndpoint</c> is set; nothing otherwise.</summary>
    public static void AddOtlp(IServiceCollection services, TelemetryOptions telemetry, string instanceName)
    {
        if (!telemetry.OtlpEnabled)
        {
            return;
        }

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService("BCHealthMonitor", serviceVersion: typeof(MetricsExport).Assembly.GetName().Version?.ToString(),
                    serviceInstanceId: Environment.MachineName)
                .AddAttributes([new("bc.instance", instanceName), new("host.name", Environment.MachineName)]))
            .WithMetrics(metrics => metrics
                .AddMeter(HealthMetrics.MeterName)
                .AddOtlpExporter((exporter, reader) =>
                {
                    Configure(exporter, telemetry, "/v1/metrics");
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds =
                        Math.Max(1, telemetry.ExportIntervalSeconds) * 1000;
                }));
    }

    public static void Configure(OtlpExporterOptions exporter, TelemetryOptions telemetry, string httpPath)
    {
        exporter.Protocol = telemetry.IsHttpProtobuf ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
        // With http/protobuf the exporter posts to the endpoint as given: add the signal path.
        exporter.Endpoint = telemetry.IsHttpProtobuf
            ? new Uri(telemetry.OtlpEndpoint.TrimEnd('/') + httpPath)
            : new Uri(telemetry.OtlpEndpoint);
        // Always set: left alone, the SDK keeps headers from OTEL_EXPORTER_OTLP_HEADERS, which could send a token meant
        // for another system to this collector (the logs ignore the environment too).
        exporter.Headers = string.IsNullOrWhiteSpace(telemetry.OtlpHeaders) ? null : telemetry.OtlpHeaders;
    }
}
