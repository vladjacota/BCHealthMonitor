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

    [Theory]
    // http/protobuf: the monitor adds the signal paths. grpc (the default): HTTP/2 without TLS, gRPC service paths.
    [InlineData("http/protobuf", "/v1/metrics", "/v1/logs")]
    [InlineData("grpc", "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export",
        "/opentelemetry.proto.collector.logs.v1.LogsService/Export")]
    public async Task Endpoint_SendsMetricsAndLogs_WithHeaders(string protocol, string metricsPath, string logsPath)
    {
        // A fake OTLP receiver: records the path and Authorization header of every export request (the answer
        // doesn't need to be valid OTLP; only the arrival is checked).
        var received = new ConcurrentQueue<(string Path, string Auth)>();
        var receiverBuilder = WebApplication.CreateSlimBuilder();
        receiverBuilder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, listen =>
            listen.Protocols = protocol == "grpc"
                ? Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2
                : Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1));
        await using var receiver = receiverBuilder.Build();
        receiver.MapPost("/{**path}", (HttpRequest request) =>
        {
            received.Enqueue((request.Path.Value ?? "", request.Headers.Authorization.ToString()));
            return Results.Ok();
        });
        await receiver.StartAsync(Ct);
        var endpoint = receiver.Urls.Single();

        // Copilot review on PR #12: a machine-level OTLP variable must not redirect the logs away from the configured
        // collector (the metrics ignore it), and percent-encoded headers must reach both signals decoded.
        const string logsEndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";
        var previous = Environment.GetEnvironmentVariable(logsEndpointVariable);
        Environment.SetEnvironmentVariable(logsEndpointVariable, "http://127.0.0.1:1/elsewhere");
        try
        {
            using var app = Monitor(new()
            {
                ["Telemetry:OtlpEndpoint"] = endpoint,
                ["Telemetry:OtlpProtocol"] = protocol,
                ["Telemetry:OtlpHeaders"] = "Authorization=Bearer%20test-token",
                ["Telemetry:ExportIntervalSeconds"] = "1"
            });
            _ = app.CreateClient(); // starts the host: probes run, metrics and logs flow

            for (var i = 0; i < 100 && !(received.Any(r => r.Path == metricsPath) && received.Any(r => r.Path == logsPath)); i++)
            {
                await Task.Delay(200, Ct);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(logsEndpointVariable, previous);
        }

        Assert.True(received.Any(r => r.Path == metricsPath && r.Auth == "Bearer test-token"),
            $"no metrics export; received: {string.Join(", ", received.Select(r => r.Path).Distinct())}");
        Assert.True(received.Any(r => r.Path == logsPath && r.Auth == "Bearer test-token"),
            $"no logs export; received: {string.Join(", ", received.Select(r => r.Path).Distinct())}");
        await receiver.StopAsync(Ct);
    }

    [Theory]
    [InlineData("http/protobuf", "/v1/metrics", "/v1/logs")]
    [InlineData("grpc", "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export",
        "/opentelemetry.proto.collector.logs.v1.LogsService/Export")]
    public async Task NoConfiguredHeaders_NoHeadersFromTheEnvironment(string protocol, string metricsPath, string logsPath)
    {
        // Copilot review on PR #12: with Telemetry:OtlpHeaders empty, the metrics exporter took OTEL_EXPORTER_OTLP_HEADERS
        // from the machine and could send someone else's token to the configured collector.
        var received = new ConcurrentQueue<(string Path, string Auth)>();
        var receiverBuilder = WebApplication.CreateSlimBuilder();
        receiverBuilder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, listen =>
            listen.Protocols = protocol == "grpc"
                ? Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2
                : Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1));
        await using var receiver = receiverBuilder.Build();
        receiver.MapPost("/{**path}", (HttpRequest request) =>
        {
            received.Enqueue((request.Path.Value ?? "", request.Headers.Authorization.ToString()));
            return Results.Ok();
        });
        await receiver.StartAsync(Ct);

        const string headersVariable = "OTEL_EXPORTER_OTLP_HEADERS";
        var previous = Environment.GetEnvironmentVariable(headersVariable);
        Environment.SetEnvironmentVariable(headersVariable, "Authorization=Bearer env-secret");
        try
        {
            using var app = Monitor(new()
            {
                ["Telemetry:OtlpEndpoint"] = receiver.Urls.Single(),
                ["Telemetry:OtlpProtocol"] = protocol,
                ["Telemetry:ExportIntervalSeconds"] = "1"
            });
            _ = app.CreateClient();

            for (var i = 0; i < 100 && !(received.Any(r => r.Path == metricsPath) && received.Any(r => r.Path == logsPath)); i++)
            {
                await Task.Delay(200, Ct);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(headersVariable, previous);
        }

        Assert.Contains(received, r => r.Path == metricsPath);
        Assert.Contains(received, r => r.Path == logsPath);
        Assert.All(received, r => Assert.Equal("", r.Auth));
        await receiver.StopAsync(Ct);
    }

    [Theory]
    [InlineData("Authorization=Basic abc, X-Scope=team1", 2)]
    [InlineData("", 0)]
    [InlineData("garbage,=x,a=b=c", 1)]
    [InlineData("Authorization=Basic%20abc", 1)]   // percent-encoded, decoded like the OpenTelemetry SDK does
    public void Headers_ParseKeyValuePairs(string headers, int count)
    {
        var parsed = new TelemetryOptions { OtlpHeaders = headers }.HeaderDictionary();

        Assert.Equal(count, parsed.Count);
        if (headers.StartsWith("Authorization", StringComparison.Ordinal))
        {
            Assert.Equal("Basic abc", parsed["Authorization"]);
        }
    }
}
