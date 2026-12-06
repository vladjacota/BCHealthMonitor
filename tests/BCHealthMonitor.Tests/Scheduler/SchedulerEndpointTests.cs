using System.Net;
using System.Text.Json;
using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BCHealthMonitor.Tests.Scheduler;

[Collection(WebHostCollection.Name)]
public class SchedulerEndpointTests
{
    private const string Key = "endpoint-test-key";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedScheduler(SchedulerChangeResult result) : ISchedulerControlService
    {
        public bool? IsSchedulerEnabled => null;
        public bool RestartPending => false;
        public Task<SchedulerState> GetStateAsync() => Task.FromResult(new SchedulerState());
        public SchedulerState GetCachedState() => new();
        public Task<SchedulerChangeResult> RequestChangeAsync(bool enable, TimeSpan? duration, string? confirmToken) => Task.FromResult(result);
        public Task ClearOverrideAsync() => Task.CompletedTask;
    }

    private static WebApplicationFactory<Program> App(ISchedulerControlService scheduler, IDrainState? drain = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("BCInstance:SchedulerControl:Enabled", "false");
            b.UseSetting("Logging:FilePath", "");
            b.UseSetting("Server:ApiKey", Key);
            b.UseSetting("Server:StartupDelaySeconds", "0");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton(scheduler);
                if (drain != null) s.AddSingleton(drain);
            });
        });

    [Theory]
    [InlineData(SchedulerChangeOutcome.Applied, HttpStatusCode.OK)]
    [InlineData(SchedulerChangeOutcome.ConfirmationRequired, HttpStatusCode.PreconditionRequired)]
    [InlineData(SchedulerChangeOutcome.Started, HttpStatusCode.Accepted)]
    [InlineData(SchedulerChangeOutcome.Rejected, HttpStatusCode.Conflict)]
    public async Task ChangeOutcome_MapsToStatusCode(SchedulerChangeOutcome outcome, HttpStatusCode expected)
    {
        using var app = App(new ScriptedScheduler(new SchedulerChangeResult(outcome, "msg", outcome == SchedulerChangeOutcome.ConfirmationRequired ? "tok123" : null)));
        var request = new HttpRequestMessage(HttpMethod.Post, "/scheduler/disable");
        request.Headers.Add("X-Api-Key", Key);

        var response = await app.CreateClient().SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
        if (outcome == SchedulerChangeOutcome.ConfirmationRequired)
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal("tok123", json.RootElement.GetProperty("confirm_token").GetString());
        }
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/health/client")]
    [InlineData("/health/webservices")]
    public async Task Draining_LoadBalancerEndpointsAnswer503(string path)
    {
        var drain = new DrainState();
        drain.Start("BC restart: turning scheduler off");
        using var app = App(new ScriptedScheduler(new SchedulerChangeResult(SchedulerChangeOutcome.Applied, "")), drain);
        var client = app.CreateClient();
        // Startup delay is 0 but marked complete on a background task; give it a moment.
        HttpResponseMessage response;
        var tries = 0;
        do
        {
            response = await client.GetAsync(path, Ct);
            if (response.Content.Headers.ContentLength > 0 && (await response.Content.ReadAsStringAsync(Ct)).Contains("Draining")) break;
            await Task.Delay(200, Ct);
        } while (++tries < 25);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Draining", await response.Content.ReadAsStringAsync(Ct));
    }
}
