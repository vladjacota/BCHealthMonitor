using System.Collections.Concurrent;
using BCHealthMonitor.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace BCHealthMonitor.Tests;

[Collection(WebHostCollection.Name)]
public class OtlpExportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplicationFactory<Program> Monitor(Dictionary<string, string> settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("BCInstance:SchedulerControl:Enabled", "false");
            b.UseSetting("Logging:FilePath", "");
            b.UseSetting("BCInstance:BaseUrl", "http://127.0.0.1:1/BC");
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });

    [Fact]
    public void NoEndpoint_NoOpenTelemetry()
    {
        using var app = Monitor([]);

        Assert.Null(app.Services.GetService<MeterProvider>());
    }

    [Fact]
    public async Task Endpoint_SendsMetricsAndLogs_OverHttpProtobuf_WithHeaders()
    {
        // A fake OTLP receiver: records the path and Authorization header of every export request.
        var received = new ConcurrentQueue<(string Path, string Auth)>();
        var receiverBuilder = WebApplication.CreateSlimBuilder();
        receiverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var receiver = receiverBuilder.Build();
        receiver.MapPost("/{**path}", (HttpRequest request) =>
        {
            received.Enqueue((request.Path.Value ?? "", request.Headers.Authorization.ToString()));
            return Results.Ok();
        });
        await receiver.StartAsync(Ct);
        var endpoint = receiver.Urls.Single();

        using var app = Monitor(new()
        {
            ["Telemetry:OtlpEndpoint"] = endpoint,
            ["Telemetry:OtlpProtocol"] = "http/protobuf",
            ["Telemetry:OtlpHeaders"] = "Authorization=Bearer test-token",
            ["Telemetry:ExportIntervalSeconds"] = "1"
        });
        _ = app.CreateClient(); // starts the host: probes run, metrics and logs flow

        for (var i = 0; i < 100 && !(received.Any(r => r.Path == "/v1/metrics") && received.Any(r => r.Path == "/v1/logs")); i++)
        {
            await Task.Delay(200, Ct);
        }

        Assert.Contains(received, r => r.Path == "/v1/metrics" && r.Auth == "Bearer test-token");
        Assert.Contains(received, r => r.Path == "/v1/logs" && r.Auth == "Bearer test-token");
        await receiver.StopAsync(Ct);
    }

    [Theory]
    [InlineData("Authorization=Basic abc, X-Scope=team1", 2)]
    [InlineData("", 0)]
    [InlineData("garbage,=x,a=b=c", 1)]
    public void Headers_ParseKeyValuePairs(string headers, int count)
    {
        var parsed = new TelemetryOptions { OtlpHeaders = headers }.HeaderDictionary();

        Assert.Equal(count, parsed.Count);
        if (headers.StartsWith("Authorization"))
        {
            Assert.Equal("Basic abc", parsed["Authorization"]);
        }
    }
}
