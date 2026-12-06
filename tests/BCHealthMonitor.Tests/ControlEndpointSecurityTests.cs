using System.Net;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BCHealthMonitor.Tests;

[Collection(WebHostCollection.Name)]
public class ControlEndpointSecurityTests
{
    private const string Key = "test-key-0123456789abcdef";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeScheduler : ISchedulerControlService
    {
        public int Changes;
        public bool? IsSchedulerEnabled => false;
        public bool RestartPending => false;
        public Task<SchedulerState> GetStateAsync() => Task.FromResult(new SchedulerState { Reason = "fake" });
        public SchedulerState GetCachedState() => new() { Reason = "fake" };
        public Task<SchedulerChangeResult> RequestChangeAsync(bool enable, TimeSpan? duration, string? confirmToken)
        {
            Changes++;
            return Task.FromResult(new SchedulerChangeResult(SchedulerChangeOutcome.Applied, "fake"));
        }
        public Task ClearOverrideAsync() { Changes++; return Task.CompletedTask; }
    }

    private static (WebApplicationFactory<Program> App, FakeScheduler Scheduler) Create(string? apiKey)
    {
        var scheduler = new FakeScheduler();
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("BCInstance:SchedulerControl:Enabled", "false");
            b.UseSetting("Logging:FilePath", "");
            b.UseSetting("Server:ApiKey", apiKey ?? "");
            b.ConfigureTestServices(s => s.AddSingleton<ISchedulerControlService>(scheduler));
        });
        return (app, scheduler);
    }

    public static TheoryData<string, string> ControlEndpoints => new()
    {
        { "POST", "/scheduler/enable" },
        { "POST", "/scheduler/disable" },
        { "DELETE", "/scheduler/override" },
    };

    private static HttpRequestMessage Request(string method, string path, string? key)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (key != null)
        {
            request.Headers.Add("X-Api-Key", key);
        }
        return request;
    }

    [Theory]
    [MemberData(nameof(ControlEndpoints))]
    public async Task ControlEndpoint_WithoutKeyHeader_Returns401(string method, string path)
    {
        var (app, scheduler) = Create(Key);
        using var _ = app;

        var response = await app.CreateClient().SendAsync(Request(method, path, key: null), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, scheduler.Changes);
    }

    [Theory]
    [MemberData(nameof(ControlEndpoints))]
    public async Task ControlEndpoint_WithWrongKey_Returns401(string method, string path)
    {
        var (app, scheduler) = Create(Key);
        using var _ = app;

        var response = await app.CreateClient().SendAsync(Request(method, path, "wrong"), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, scheduler.Changes);
    }

    [Theory]
    [MemberData(nameof(ControlEndpoints))]
    public async Task ControlEndpoint_WithCorrectKey_IsAllowed(string method, string path)
    {
        var (app, scheduler) = Create(Key);
        using var _ = app;

        var response = await app.CreateClient().SendAsync(Request(method, path, Key), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, scheduler.Changes);
    }

    [Theory]
    [MemberData(nameof(ControlEndpoints))]
    public async Task ControlEndpoint_NoKeyConfigured_IsDisabled(string method, string path)
    {
        // Fail closed: without a configured key the control endpoints are off, not open.
        var (app, scheduler) = Create(apiKey: null);
        using var _ = app;

        var response = await app.CreateClient().SendAsync(Request(method, path, "anything"), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, scheduler.Changes);
    }

    [Theory]
    [InlineData("/scheduler")]
    [InlineData("/metrics")]
    public async Task ReadOnlyEndpoints_StayAnonymous(string path)
    {
        var (app, _) = Create(Key);
        using var __ = app;

        var response = await app.CreateClient().GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("secret", "secret", true)]
    [InlineData("secret", "Secret", false)]
    [InlineData("secret", "secret2", false)]
    [InlineData("secret", "", false)]
    [InlineData("", "", false)]
    public void ApiKeyMatches(string configured, string presented, bool expected)
    {
        Assert.Equal(expected, BCHealthMonitor.Endpoints.ApiKeyFilter.Matches(configured, presented));
    }
}
