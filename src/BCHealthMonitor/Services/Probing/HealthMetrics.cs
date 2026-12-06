using Prometheus;

namespace BCHealthMonitor.Services.Probing;

/// <summary>Prometheus gauges, updated per probe round (not per request). Names unchanged from 1.1.0.</summary>
public static class HealthMetrics
{
    public static readonly Gauge CpuPercent = Metrics.CreateGauge("bc_health_cpu_percent", "CPU usage percentage");
    public static readonly Gauge MemoryPercent = Metrics.CreateGauge("bc_health_memory_percent", "Memory usage percentage");
    public static readonly Gauge SessionsTotal = Metrics.CreateGauge("bc_health_sessions_total", "Total active sessions");
    public static readonly Gauge SessionsWebClient = Metrics.CreateGauge("bc_health_sessions_webclient", "Web client sessions");
    public static readonly Gauge SessionsWebService = Metrics.CreateGauge("bc_health_sessions_webservice", "Web service sessions");
    public static readonly Gauge SessionsBackground = Metrics.CreateGauge("bc_health_sessions_background", "Background sessions");
    public static readonly Gauge SchedulerEnabled = Metrics.CreateGauge("bc_health_scheduler_enabled", "Task scheduler enabled (1=yes, 0=no, -1=unknown)");
    public static readonly Gauge SchedulerRestartPending = Metrics.CreateGauge("bc_health_scheduler_restart_pending", "A BC restart is needed to reach the desired scheduler state (1=yes): alert if it stays 1 for hours");
    public static readonly Gauge Status = Metrics.CreateGauge("bc_health_status", "Endpoint status (1=in rotation, 0=out)", "endpoint");
    public static readonly Gauge DeepConsecutiveFailures = Metrics.CreateGauge("bc_health_deep_check_failures", "Consecutive failed deep checks (authenticated BC request)");
    public static readonly Histogram ProbeLatency = Metrics.CreateHistogram("bc_health_probe_latency_seconds", "Probe latency by tier", new HistogramConfiguration
    {
        LabelNames = ["tier"],
        Buckets = Histogram.ExponentialBuckets(0.002, 2, 12)
    });
}
