using System.Net;
using System.Text;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Endpoints;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BCHealthMonitor.Tests;

public class StatusPageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private const string Evil = "<script>alert(1)</script>";

    internal static BCInstanceOptions Options(string name = "NMD-DEV-TST") => new()
    {
        Name = name,
        Thresholds = new ThresholdOptions
        {
            Cpu = new() { Warning = 70, Max = 85 },
            Memory = new() { Warning = 75, Max = 90 },
            ClientSessions = new() { Warning = 100, Max = 200 },
            WebServiceSessions = new() { Warning = 56, Max = 80 },
            TotalSessions = new() { Warning = 200, Max = 250 }
        }
    };

    internal static HealthSnapshot Healthy(int clientSessions = 12, double cpu = 20, double memory = 50, CapacityLatches? latches = null,
        string source = "sql", string? sessionError = null) => new(
        new FastResult(Now.AddSeconds(-1.5), true, true, 4, "BC answers (HTTP 401)"),
        new DeepResult(Now.AddSeconds(-12), DeepOutcome.Pass, 0, 15, "HTTP 200"),
        new CapacityResult(Now.AddSeconds(-2),
            source == "sql" ? SessionCounts.FromSql(clientSessions, 3, 1) : SessionCounts.FromPerfCounter(clientSessions),
            source == "sql" ? Now.AddSeconds(-2) : null, sessionError, cpu, memory, 8000, 32000, latches ?? CapacityLatches.None));

    private static StatusPageInput Input(HealthSnapshot snapshot, BCInstanceOptions? options = null, bool startupComplete = true,
        string? drain = null, SchedulerState? scheduler = null, string server = "BCNODE1", string version = "1.2.0.0", string? bc = "27.0.38460.0") =>
        new(snapshot, Now, options ?? Options(), startupComplete, drain,
            scheduler ?? new SchedulerState { Configured = false, Effective = false, Desired = false, ControlEnabled = true, Reason = "Scheduler off as intended" },
            server, version, bc);

    [Fact]
    public void Healthy_ShowsReady_BothPoolsIn_AndDataAge()
    {
        var html = StatusPage.Render(Input(Healthy()));

        Assert.Contains("<b>READY</b>BC answers", html);
        Assert.Contains("data 1.5 s old", html);
        Assert.Contains("<th>Web client pool</th><td class=\"s ok\">IN</td>", html);
        Assert.Contains("<th>Web services pool</th><td class=\"s ok\">IN</td>", html);
        Assert.Contains("12 / 200", html);
        Assert.Contains("27.0.38460.0", html);
        Assert.DoesNotContain("<h2>Warnings</h2>", html); // only shown when something is not passing
    }

    [Fact]
    public void CutItems_AreGone()
    {
        var html = StatusPage.Render(Input(Healthy()));

        foreach (var cut in new[] { "Uptime", "Background", "Memory Available", "Memory Total", "Business Hours", "Override Active", "ms)</span>", "Health Checks" })
        {
            Assert.DoesNotContain(cut, html);
        }
    }

    [Fact]
    public void StartingAndDraining_AreNamed_NotJustNotReady()
    {
        var starting = StatusPage.Render(Input(HealthSnapshot.Empty, startupComplete: false));
        Assert.Contains("<b>STARTING</b>", starting);
        Assert.Contains("no data yet", starting);

        var draining = StatusPage.Render(Input(Healthy(), drain: "BC restart: turning scheduler off"));
        Assert.Contains("<b>DRAINING</b>BC restart: turning scheduler off", draining);
        Assert.Contains("<td class=\"s bad\">OUT</td><td>Draining: BC restart: turning scheduler off</td>", draining);
    }

    [Fact]
    public void ClientCapacityLatched_ClientPoolOut_WithReason_ReadyStaysReady()
    {
        var latches = CapacityLatches.None with { ClientOverMax = true, ClientProtection = true };
        var html = StatusPage.Render(Input(Healthy(clientSessions: 210, latches: latches)));

        Assert.Contains("<b>READY</b>", html);
        Assert.Contains("<th>Web client pool</th><td class=\"s bad\">OUT</td><td>Unhealthy: client sessions over Max</td>", html);
        Assert.Contains("<th>Web services pool</th><td class=\"s bad\">OUT</td><td>Unhealthy: Protecting client session capacity</td>", html);
    }

    [Fact]
    public void FallbackCounts_SayCapacityIsNotEnforced()
    {
        var html = StatusPage.Render(Input(Healthy(clientSessions: 500, source: "perfcounter", sessionError: "SQL counts unavailable, using perfcounter")));

        Assert.Contains("<th>Web client pool</th><td class=\"s ok\">IN</td>", html);
        Assert.Contains("Capacity not enforced: counts from perfcounter", html);
    }

    [Fact]
    public void Scheduler_UnverifiedRunningValue_IsNotShownAsOff()
    {
        var html = StatusPage.Render(Input(Healthy(), scheduler: new SchedulerState
        {
            Configured = true, Effective = null, Desired = false, ControlEnabled = true, RestartPending = true, Reason = "Pending"
        }));

        Assert.Contains("<th>Running</th><td class=\"s \">on</td><td>configured value; the running value is not verified</td>", html);
        Assert.Contains("<th>Restart pending</th><td class=\"s warn\">yes</td>", html);
    }

    [Fact]
    public void ResourcePressure_AppearsUnderWarnings_Only()
    {
        var html = StatusPage.Render(Input(Healthy(cpu: 91, memory: 50)));

        Assert.Contains("<h2>Warnings</h2>", html);
        Assert.Contains("CPU 91% (warning 70%, max 85%)", html);
        Assert.DoesNotContain("Memory 50", html);
    }

    /// <summary>Worst case: every section filled, every optional row shown, long BC error texts.</summary>
    private static StatusPageInput WorstCase(string text)
    {
        var detail = (text + " " + new string('x', 160))[..160];
        var snapshot = new HealthSnapshot(
            new FastResult(Now.AddSeconds(-1), true, false, 1000, detail),
            new DeepResult(Now.AddSeconds(-3), DeepOutcome.Fail, 3, 5000, detail),
            new CapacityResult(Now, SessionCounts.FromPerfCounter(999), null, detail, 99, 99, 100, 32000, CapacityLatches.None));
        return Input(snapshot, Options(text), server: text, version: text, bc: text, scheduler: new SchedulerState
        {
            Configured = true, Effective = null, Desired = false, ControlEnabled = true, RestartPending = true, OverrideActive = true,
            Halted = detail, Operation = detail, Reason = detail
        });
    }

    [Fact]
    public void EveryDynamicValue_IsHtmlEncoded()
    {
        foreach (var input in new[] { WorstCase(Evil), WorstCase(Evil) with { DrainReason = Evil }, WorstCase(Evil) with { StartupComplete = false } })
        {
            var html = StatusPage.Render(input);

            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("&lt;script&gt;", html);
        }
    }

    [Fact]
    public void Page_IsSmall_NoJavaScript_NoExternalRequests()
    {
        var html = StatusPage.Render(WorstCase("NMD-DEV-TST"));

        Assert.True(Encoding.UTF8.GetByteCount(html) <= 6 * 1024, $"{Encoding.UTF8.GetByteCount(html)} bytes");
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=", html);
        Assert.DoesNotContain("href=", html);
        Assert.DoesNotContain("url(", html);
        Assert.Contains("http-equiv=\"refresh\" content=\"10\"", html);
    }

    [Theory]
    [InlineData(false, null, false)]                       // starting
    [InlineData(true, "BC restart", false)]                // draining
    [InlineData(true, null, true)]                         // BC down
    public void Pools_MatchTheEndpointAnswers(bool startupComplete, string? drain, bool bcDown)
    {
        var snapshot = bcDown ? Healthy() with { Fast = new FastResult(Now.AddSeconds(-1), false, false, 0, "Service is Stopped") } : Healthy();
        var html = StatusPage.Render(Input(snapshot, startupComplete: startupComplete, drain: drain));

        foreach (var (name, endpoint) in new[] { ("Web client pool", LbEndpoint.Client), ("Web services pool", LbEndpoint.WebServices) })
        {
            var answer = EndpointAnswer.For(endpoint, snapshot, Now, Options(), startupComplete, drain);
            Assert.Equal(503, answer.StatusCode);
            Assert.Contains($"<th>{name}</th><td class=\"s bad\">OUT</td>", html);
        }
    }
}

[Collection(WebHostCollection.Name)]
public class StatusPageEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StatusPage_AgreesWithTheLoadBalancerEndpoints_AndIsNotCached()
    {
        // Client capacity latched on fresh SQL counts: client pool out, web services out (protection), ready in.
        var store = new HealthSnapshotStore();
        var startup = new StartupStateService();
        startup.MarkStartupComplete();
        var latches = CapacityLatches.None with { ClientOverMax = true, ClientProtection = true };

        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("BCInstance:SchedulerControl:Enabled", "false");
            b.UseSetting("Logging:FilePath", "");
            b.UseSetting("BCInstance:Thresholds:ClientSessions:Warning", "100");
            b.UseSetting("BCInstance:Thresholds:ClientSessions:Max", "200");
            b.ConfigureTestServices(s =>
            {
                s.Remove(s.Single(d => d.ImplementationType == typeof(HealthProbeEngine))); // the test sets the snapshot
                s.AddSingleton<IHealthSnapshotStore>(store);
                s.AddSingleton<IStartupStateService>(startup);
            });
        });
        var client = app.CreateClient();
        store.Update(_ => StatusPageTests.Healthy(clientSessions: 210, latches: latches) with
        {
            Fast = new FastResult(DateTimeOffset.UtcNow, true, true, 4, "BC answers (HTTP 401)"),
            Deep = new DeepResult(DateTimeOffset.UtcNow, DeepOutcome.Pass, 0, 15, "HTTP 200"),
            Capacity = StatusPageTests.Healthy(clientSessions: 210, latches: latches).Capacity! with { SqlCountsAt = DateTimeOffset.UtcNow }
        });

        var page = await client.GetAsync("/status", Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);

        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        foreach (var (path, row) in new[] { ("/health/ready", (string?)null), ("/health/client", "Web client pool"), ("/health/webservices", "Web services pool") })
        {
            var code = (int)(await client.GetAsync(path, Ct)).StatusCode;
            if (row == null)
            {
                Assert.Equal(200, code);
                Assert.Contains("<b>READY</b>", html);
            }
            else
            {
                Assert.Equal(503, code);
                Assert.Contains($"<th>{row}</th><td class=\"s bad\">OUT</td>", html);
            }
        }
    }
}

public class WarmUpTests
{
    [Theory]
    [InlineData("http://0.0.0.0:5080", "http://127.0.0.1:5080/")]
    [InlineData("http://[::]:5080", "http://127.0.0.1:5080/")]
    [InlineData("http://localhost:5080", "http://localhost:5080/")]
    [InlineData("http://10.1.2.3:5080", "http://10.1.2.3:5080/")]   // Server:BindAddress = a specific IP
    public void LocalUrl_UsesLoopbackForWildcardBindings(string address, string expected)
    {
        Assert.Equal(expected, WarmUp.LocalUrl([address])!.ToString());
    }

    [Fact]
    public void LocalUrl_NoAddress_NoWarmUp()
    {
        Assert.Null(WarmUp.LocalUrl([]));
        Assert.Null(WarmUp.LocalUrl(null));
    }
}
