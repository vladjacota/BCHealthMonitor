using System.Net;
using System.Text;
using System.Text.Json;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BCHealthMonitor.Tests;

[Collection(WebHostCollection.Name)]
public class McpServerTests
{
    private const string Key = "mcp-test-key";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedScheduler : ISchedulerControlService
    {
        public readonly List<(bool Enable, TimeSpan? Duration, string? Token)> Calls = [];
        public bool Cleared;
        public bool? IsSchedulerEnabled => true;
        public bool RestartPending => false;
        public Task<SchedulerState> GetStateAsync() => Task.FromResult(GetCachedState());
        public SchedulerState GetCachedState() => new() { Configured = true, Effective = null, Desired = false, ControlEnabled = true, RestartPending = true, Reason = "Pending: off at 07:30" };
        public Task<SchedulerChangeResult> RequestChangeAsync(bool enable, TimeSpan? duration, string? confirmToken)
        {
            Calls.Add((enable, duration, confirmToken));
            return Task.FromResult(confirmToken == null
                ? new SchedulerChangeResult(SchedulerChangeOutcome.ConfirmationRequired, "needs a restart", "tok123", DateTime.UtcNow.AddMinutes(5), 7)
                : new SchedulerChangeResult(SchedulerChangeOutcome.Started, "restart started"));
        }
        public Task ClearOverrideAsync() { Cleared = true; return Task.CompletedTask; }
    }

    private static WebApplicationFactory<Program> App(Dictionary<string, string?> settings, Action<IServiceCollection>? services = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("BCInstance:SchedulerControl:Enabled", "false");
            b.UseSetting("Logging:FilePath", "");
            b.UseSetting("BCInstance:BaseUrl", "http://127.0.0.1:1/BC");
            foreach (var (k, v) in settings)
            {
                b.UseSetting(k, v);
            }
            if (services != null)
            {
                b.ConfigureTestServices(services);
            }
        });

    private static Dictionary<string, string?> Enabled(bool control = false) => new()
    {
        ["Mcp:Enabled"] = "true",
        ["Mcp:AllowControl"] = control ? "true" : "false",
        ["Server:ApiKey"] = Key
    };

    private static async Task<McpClient> ConnectAsync(WebApplicationFactory<Program> app, string key = Key)
    {
        var http = app.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = key }
        }, http, NullLoggerFactory.Instance, ownsHttpClient: false);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(tool, args ?? [], cancellationToken: Ct);
        Assert.NotEqual(true, result.IsError);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> RawInitializeAsync(HttpClient http, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (key != null)
        {
            request.Headers.Add("X-Api-Key", key);
        }
        return http.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Disabled_ByDefault()
    {
        using var app = App(new() { ["Server:ApiKey"] = Key });

        var response = await RawInitializeAsync(app.CreateClient(), Key);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("", null, HttpStatusCode.Forbidden)]          // no key configured: fail closed
    [InlineData(Key, null, HttpStatusCode.Unauthorized)]      // key missing
    [InlineData(Key, "wrong", HttpStatusCode.Unauthorized)]   // key wrong
    public async Task EveryCall_NeedsTheApiKey(string configured, string? presented, HttpStatusCode expected)
    {
        using var app = App(new() { ["Mcp:Enabled"] = "true", ["Server:ApiKey"] = configured });

        var response = await RawInitializeAsync(app.CreateClient(), presented);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task ReadOnlyTools_ByDefault_MarkedReadOnly()
    {
        using var app = App(Enabled());
        await using var client = await ConnectAsync(app);

        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        Assert.Equal(
            ["get_bc_status", "get_capacity", "get_configuration", "get_node_status", "get_recent_problems", "get_scheduler_state"],
            tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint, t.Name));
        // Explicitly not destructive: some clients prompt on destructiveHint even when readOnlyHint is set.
        Assert.All(tools, t => Assert.False(t.ProtocolTool.Annotations?.DestructiveHint ?? true, t.Name));
    }

    [Fact]
    public async Task ControlTools_OnlyWhenAllowed_MarkedDestructive()
    {
        using var app = App(Enabled(control: true));
        await using var client = await ConnectAsync(app);

        var tools = (await client.ListToolsAsync(cancellationToken: Ct)).ToDictionary(t => t.Name);

        Assert.Equal(8, tools.Count);
        Assert.True(tools["set_scheduler_override"].ProtocolTool.Annotations?.DestructiveHint);
        Assert.False(tools["set_scheduler_override"].ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.False(tools["clear_scheduler_override"].ProtocolTool.Annotations?.ReadOnlyHint);
        // Clearing also lifts a halt, so automatic control may restart BC next: clients must ask first.
        Assert.True(tools["clear_scheduler_override"].ProtocolTool.Annotations?.DestructiveHint);
    }

    [Fact]
    public async Task NodeStatus_WhileDraining_StillListsFailingChecks_IncludingTotalSessions()
    {
        var store = new HealthSnapshotStore();
        var startup = new StartupStateService();
        startup.MarkStartupComplete();
        var drain = new DrainState();
        drain.Start("BC restart for the task scheduler");
        var settings = Enabled();
        settings["BCInstance:Thresholds:TotalSessions:Warning"] = "100";
        settings["BCInstance:Thresholds:TotalSessions:Max"] = "200";
        using var app = App(settings, s =>
        {
            s.Remove(s.Single(d => d.ImplementationType == typeof(HealthProbeEngine)));
            s.AddSingleton<IHealthSnapshotStore>(store);
            s.AddSingleton<IStartupStateService>(startup);
            s.AddSingleton<IDrainState>(drain);
        });
        var now = DateTimeOffset.UtcNow;
        store.Update(_ => new HealthSnapshot(
            new FastResult(now, true, true, 4, "BC answers (HTTP 401)"),
            new DeepResult(now, DeepOutcome.Fail, 3, 15, "HTTP 500"),
            new CapacityResult(now, SessionCounts.FromSql(10, 3, 240), now, null, 20, 50, 8000, 32000,
                CapacityLatches.None with { TotalOverMax = true })));
        await using var client = await ConnectAsync(app);

        var status = await CallAsync(client, "get_node_status");

        Assert.Equal("DRAINING", status.GetProperty("state").GetString());
        var notPassing = status.GetProperty("not_passing").EnumerateArray().Select(c => c.GetProperty("check").GetString()).ToList();
        Assert.Contains("bc_health", notPassing);
        Assert.Contains("total_sessions", notPassing);

        // Total sessions over Max shows as Unhealthy but takes no pool out: say so, or an agent reads "READY" and
        // "Unhealthy" as a contradiction.
        var checks = status.GetProperty("not_passing").EnumerateArray().ToDictionary(c => c.GetProperty("check").GetString()!);
        Assert.Empty(checks["total_sessions"].GetProperty("affects_pools").EnumerateArray());
        Assert.Contains("information only", checks["total_sessions"].GetProperty("note").GetString());
        Assert.Equal(["web client", "web services"],
            checks["bc_health"].GetProperty("affects_pools").EnumerateArray().Select(p => p.GetString()));
    }

    [Fact]
    public async Task ToolCalls_DoNotFillTheLogFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bchm-mcp-" + Guid.NewGuid().ToString("N"));
        var settings = Enabled();
        settings["Logging:FilePath"] = dir;
        using var app = App(settings);
        await using var client = await ConnectAsync(app);

        await CallAsync(client, "get_node_status");
        await CallAsync(client, "get_configuration");

        var log = string.Concat(Directory.GetFiles(dir).Select(f =>
        {
            using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(stream).ReadToEnd();
        }));
        Assert.Contains("MCP server at /mcp", log); // the file is written at all
        Assert.DoesNotContain("tools/call", log);
        Assert.DoesNotContain("get_node_status", log);
    }

    [Fact]
    public async Task RejectedKeys_CannotPushRealProblemsOutOfRecentProblems()
    {
        using var app = App(Enabled());
        var http = app.CreateClient();
        var marker = Guid.NewGuid().ToString("N");
        app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("McpTest").LogWarning("real problem {Marker}", marker);

        for (var i = 0; i < RecentProblems.Capacity + 50; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await RawInitializeAsync(http, "wrong")).StatusCode);
        }

        Assert.Contains(RecentProblems.Instance.Latest(RecentProblems.Capacity), p => p.Message.Contains(marker));
    }

    [Fact]
    public async Task NodeStatus_AgreesWithTheLoadBalancerEndpoints()
    {
        // Client capacity latched on fresh SQL counts: client and web services pools out, node ready.
        var store = new HealthSnapshotStore();
        var startup = new StartupStateService();
        startup.MarkStartupComplete();
        var latches = CapacityLatches.None with { ClientOverMax = true, ClientProtection = true };
        var settings = Enabled();
        settings["BCInstance:Thresholds:ClientSessions:Warning"] = "100";
        settings["BCInstance:Thresholds:ClientSessions:Max"] = "200";
        using var app = App(settings, s =>
        {
            s.Remove(s.Single(d => d.ImplementationType == typeof(HealthProbeEngine)));
            s.AddSingleton<IHealthSnapshotStore>(store);
            s.AddSingleton<IStartupStateService>(startup);
        });
        var now = DateTimeOffset.UtcNow;
        store.Update(_ => new HealthSnapshot(
            new FastResult(now, true, true, 4, "BC answers (HTTP 401)"),
            new DeepResult(now, DeepOutcome.Pass, 0, 15, "HTTP 200"),
            new CapacityResult(now, SessionCounts.FromSql(210, 3, 1), now, null, 20, 50, 8000, 32000, latches)));
        await using var client = await ConnectAsync(app);

        var status = await CallAsync(client, "get_node_status");
        var http = app.CreateClient();

        Assert.Equal("READY", status.GetProperty("state").GetString());
        Assert.Equal(200, (int)(await http.GetAsync("/health/ready", Ct)).StatusCode);
        foreach (var pool in status.GetProperty("pools").EnumerateArray())
        {
            var code = (int)(await http.GetAsync(pool.GetProperty("endpoint").GetString(), Ct)).StatusCode;
            Assert.Equal(code, pool.GetProperty("http_status").GetInt32());
            Assert.False(pool.GetProperty("in").GetBoolean());
        }
        Assert.Contains("client sessions over Max", status.GetProperty("pools")[0].GetProperty("reason").GetString());

        var capacity = await CallAsync(client, "get_capacity");
        Assert.True(capacity.GetProperty("capacity_enforced").GetBoolean());
        Assert.Equal(210, capacity.GetProperty("client_sessions").GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task Configuration_NeverContainsSecrets()
    {
        var settings = Enabled();
        settings["BCInstance:SqlConnectionString"] = "Server=sql01;Database={database};User Id=bc;Password=SuperSecret1;TrustServerCertificate=true";
        settings["Telemetry:OtlpHeaders"] = "Authorization=Bearer OtlpSecret2";
        using var app = App(settings);
        await using var client = await ConnectAsync(app);

        var config = (await CallAsync(client, "get_configuration")).GetRawText();

        Assert.DoesNotContain("SuperSecret1", config);
        Assert.DoesNotContain("OtlpSecret2", config);
        Assert.DoesNotContain(Key, config);
        Assert.Contains("\"server\":\"sql01\"", config);
        Assert.Contains("\"api_key_set\":true", config);
    }

    [Theory]
    // Single database: the one SessionDataService queries is only in the connection string.
    [InlineData("Server=sql01;Database=BC-Prod;User Id=bc;Password=Secret3", new string[0], "\"database\":\"BC-Prod\"")]
    // Multitenant: {database} is a placeholder; the tenant list says what is queried.
    [InlineData("Server=sql01;Database={database};Password=Secret3", new[] { "T1", "T2" }, "\"tenant_databases\":[\"T1\",\"T2\"]")]
    public void SqlSummary_NamesTheQueriedDatabases_WithoutCredentials(string connectionString, string[] tenants, string expected)
    {
        var json = JsonSerializer.Serialize(BCHealthMonitor.Mcp.NodeTools.SqlSummary(connectionString, tenants, ""));

        Assert.Contains(expected, json);
        Assert.Contains("\"server\":\"sql01\"", json);
        Assert.DoesNotContain("Secret3", json);
        Assert.DoesNotContain("{database}", json);
    }

    [Fact]
    public async Task RecentProblems_ReturnsLoggedWarnings_NewestFirst()
    {
        using var app = App(Enabled());
        await using var client = await ConnectAsync(app);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("McpTest");
        var marker = Guid.NewGuid().ToString("N");
        logger.LogInformation("info {Marker} is not a problem", marker);
        logger.LogWarning("first {Marker}", marker);
        logger.LogError(new InvalidOperationException("boom"), "second {Marker}", marker);

        var result = await CallAsync(client, "get_recent_problems", new() { ["max"] = 200 });
        var mine = result.GetProperty("problems").EnumerateArray()
            .Where(p => p.GetProperty("message").GetString()!.Contains(marker)).ToList();

        Assert.Equal(2, mine.Count);
        Assert.StartsWith("second", mine[0].GetProperty("message").GetString());
        Assert.Equal("Error", mine[0].GetProperty("level").GetString());
        Assert.Contains("boom", mine[0].GetProperty("exception").GetString());
    }

    [Fact]
    public async Task SetSchedulerOverride_TwoSteps_LikeTheRestApi()
    {
        var scheduler = new ScriptedScheduler();
        using var app = App(Enabled(control: true), s => s.AddSingleton<ISchedulerControlService>(scheduler));
        await using var client = await ConnectAsync(app);

        var first = await CallAsync(client, "set_scheduler_override", new() { ["enable"] = false, ["durationMinutes"] = 60 });
        Assert.Equal("ConfirmationRequired", first.GetProperty("outcome").GetString());
        Assert.Equal("tok123", first.GetProperty("confirm_token").GetString());
        Assert.Equal(7, first.GetProperty("client_sessions").GetInt32());

        var second = await CallAsync(client, "set_scheduler_override", new() { ["enable"] = false, ["confirmToken"] = "tok123" });
        Assert.Equal("Started", second.GetProperty("outcome").GetString());
        Assert.Equal([(false, (TimeSpan?)TimeSpan.FromMinutes(60), (string?)null), (false, null, "tok123")], scheduler.Calls);

        await CallAsync(client, "clear_scheduler_override");
        Assert.True(scheduler.Cleared);
    }
}
