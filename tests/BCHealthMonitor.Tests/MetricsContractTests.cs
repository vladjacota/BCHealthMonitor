using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BCHealthMonitor.Tests;

/// <summary>
/// The /metrics contract that dashboards and alerts depend on (names unchanged since 1.1.0). Step 11 moved the
/// metrics to System.Diagnostics.Metrics; this pins the exported text so that move can't rename anything.
/// </summary>
[Collection(WebHostCollection.Name)]
public class MetricsContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string> Families = new()
    {
        ["bc_health_cpu_percent"] = "gauge",
        ["bc_health_memory_percent"] = "gauge",
        ["bc_health_sessions_total"] = "gauge",
        ["bc_health_sessions_webclient"] = "gauge",
        ["bc_health_sessions_webservice"] = "gauge",
        ["bc_health_sessions_background"] = "gauge",
        ["bc_health_scheduler_enabled"] = "gauge",
        ["bc_health_scheduler_restart_pending"] = "gauge",
        ["bc_health_status"] = "gauge",
        ["bc_health_deep_check_failures"] = "gauge",
        ["bc_health_probe_latency_seconds"] = "histogram"
    };

    private static async Task<string> ScrapeAfterFirstRoundsAsync()
    {
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("BCInstance:SchedulerControl:Enabled", "false");
            b.UseSetting("Logging:FilePath", "");
            // Nothing listens here: the probe rounds fail fast but still record their latency and status.
            b.UseSetting("BCInstance:BaseUrl", "http://127.0.0.1:1/BC");
            b.UseSetting("BCInstance:SqlConnectionString", "");
        });
        var client = app.CreateClient();
        var text = "";
        for (var i = 0; i < 50; i++)
        {
            text = await client.GetStringAsync("/metrics", Ct);
            if (text.Contains("bc_health_probe_latency_seconds_bucket{tier=\"fast\"") && text.Contains("endpoint=\"aggregate\""))
            {
                break;
            }
            await Task.Delay(200, Ct);
        }
        return text;
    }

    [Fact]
    public async Task OurMetrics_KeepTheirNamesTypesLabelsAndBuckets()
    {
        var text = await ScrapeAfterFirstRoundsAsync();

        foreach (var (name, type) in Families)
        {
            Assert.Contains($"# TYPE {name} {type}\n", text);
        }
        foreach (var endpoint in new[] { "ready", "client", "webservices", "aggregate" })
        {
            Assert.Contains($"bc_health_status{{endpoint=\"{endpoint}\"}}", text);
        }

        // Exponential buckets 2 ms .. 4.096 s, as since 1.2.0 (histogram_quantile queries and le-based alerts).
        var buckets = text.Split('\n')
            .Where(l => l.StartsWith("bc_health_probe_latency_seconds_bucket{tier=\"fast\""))
            .Select(l => l[(l.IndexOf("le=\"", StringComparison.Ordinal) + 4)..l.IndexOf("\"}", StringComparison.Ordinal)])
            .ToList();
        var expected = Enumerable.Range(0, 12).Select(k => (0.002 * Math.Pow(2, k)).ToString(CultureInfo.InvariantCulture)).Append("+Inf");
        Assert.Equal(expected, buckets);
    }

    [Fact]
    public async Task Metrics_AreOursPlusBasicProcessMetrics_NotDotNetInternals()
    {
        // 1.2.0 exported 47 KB per scrape, mostly prometheus-net's default .NET internals (e.g. 32
        // private_internaldiagnostics families). Keep ours and the basic process_* metrics only.
        var text = await ScrapeAfterFirstRoundsAsync();

        Assert.Contains("# TYPE process_cpu_seconds_total counter", text);
        Assert.Contains("# TYPE process_working_set_bytes gauge", text);
        foreach (var noise in new[] { "private_internaldiagnostics", "microsoft_aspnetcore", "system_runtime", "system_net", "prometheus_net_metric" })
        {
            Assert.DoesNotContain(noise, text);
        }
        // The bridge's own gauge stays: all 11 bc_health instruments connected (a cheap wiring check).
        Assert.Contains("prometheus_net_meteradapter_instruments_connected 11", text);
        Assert.True(Encoding.UTF8.GetByteCount(text) < 8 * 1024, $"{Encoding.UTF8.GetByteCount(text)} bytes");
    }
}
