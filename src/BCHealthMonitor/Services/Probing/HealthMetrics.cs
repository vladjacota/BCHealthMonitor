using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace BCHealthMonitor.Services.Probing;

/// <summary>
/// The monitor's metrics, on .NET's standard <see cref="Meter"/> API (meter <c>bc_health</c>), updated per probe
/// round (not per request). Exported on /metrics by prometheus-net with the 1.1.0 names (meter name + "_" +
/// instrument name, see <see cref="MetricsExport"/>) and, when configured, over OTLP.
/// Gauges are observable: prometheus-net 8.2 does not bridge the synchronous <c>Gauge&lt;T&gt;</c> (added in .NET 9).
/// </summary>
public static class HealthMetrics
{
    public const string MeterName = "bc_health";
    public static readonly Meter Meter = new(MeterName);

    /// <summary>2 ms .. 4.096 s, unchanged since 1.2.0 (histogram_quantile queries, le-based alerts).</summary>
    public static readonly double[] ProbeLatencyBuckets = Prometheus.Histogram.ExponentialBuckets(0.002, 2, 12);

    public static readonly GaugeValue CpuPercent = new(Meter, "cpu_percent", "CPU usage percentage");
    public static readonly GaugeValue MemoryPercent = new(Meter, "memory_percent", "Memory usage percentage");
    public static readonly GaugeValue SessionsTotal = new(Meter, "sessions_total", "Total active sessions");
    public static readonly GaugeValue SessionsWebClient = new(Meter, "sessions_webclient", "Web client sessions");
    public static readonly GaugeValue SessionsWebService = new(Meter, "sessions_webservice", "Web service sessions");
    public static readonly GaugeValue SessionsBackground = new(Meter, "sessions_background", "Background sessions");
    public static readonly GaugeValue SchedulerEnabled = new(Meter, "scheduler_enabled", "Task scheduler enabled (1=yes, 0=no, -1=unknown)");
    public static readonly GaugeValue SchedulerRestartPending = new(Meter, "scheduler_restart_pending",
        "A BC restart is needed to reach the desired scheduler state (1=yes): alert if it stays 1 for hours");
    public static readonly LabeledGauge Status = new(Meter, "status", "Endpoint status (1=in rotation, 0=out)", "endpoint");
    public static readonly GaugeValue DeepConsecutiveFailures = new(Meter, "deep_check_failures",
        "Consecutive failed deep checks (authenticated BC request)");
    public static readonly LabeledHistogram ProbeLatency = new(Meter, "probe_latency_seconds", "Probe latency by tier", "tier");
}

/// <summary>A gauge holding its last value; observed at export time.</summary>
public sealed class GaugeValue
{
    private double _value;

    public GaugeValue(Meter meter, string name, string description) =>
        meter.CreateObservableGauge(name, () => Volatile.Read(ref _value), description: description);

    public void Set(double value) => Volatile.Write(ref _value, value);

    public double Value => Volatile.Read(ref _value);
}

/// <summary>A gauge with one label (e.g. <c>endpoint</c>); each label value keeps its last value.</summary>
public sealed class LabeledGauge
{
    private readonly ConcurrentDictionary<string, double> _values = new();

    public LabeledGauge(Meter meter, string name, string description, string labelName) =>
        meter.CreateObservableGauge(name,
            () => _values.Select(v => new Measurement<double>(v.Value, new KeyValuePair<string, object?>(labelName, v.Key))),
            description: description);

    public Child WithLabels(string labelValue) => new(this, labelValue);

    public readonly struct Child(LabeledGauge gauge, string labelValue)
    {
        public void Set(double value) => gauge._values[labelValue] = value;
    }
}

/// <summary>A histogram with one label (e.g. <c>tier</c>).</summary>
public sealed class LabeledHistogram
{
    private readonly Histogram<double> _histogram;
    private readonly string _labelName;

    public LabeledHistogram(Meter meter, string name, string description, string labelName)
    {
        _histogram = meter.CreateHistogram(name, unit: "s", description: description,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = HealthMetrics.ProbeLatencyBuckets });
        _labelName = labelName;
    }

    public Child WithLabels(string labelValue) => new(this, labelValue);

    public readonly struct Child(LabeledHistogram histogram, string labelValue)
    {
        public void Observe(double seconds) =>
            histogram._histogram.Record(seconds, new KeyValuePair<string, object?>(histogram._labelName, labelValue));
    }
}
