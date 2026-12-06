using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace BCHealthMonitor.Endpoints;

/// <summary>
/// Requests to each page once Kestrel listens and startup completed, so the first real request is not a cold one
/// (measured: first /status 116 ms cold vs 1-5 ms warm; docs/STATUS_PAGE.md). Best effort: failures are logged at
/// debug and change nothing.
/// </summary>
public static class WarmUp
{
    public static readonly string[] Paths = ["/status", "/health/details", "/health/ready", "/metrics"];

    /// <summary>
    /// Calls per path: .NET recompiles a method with full optimization after ~30 calls (tiered JIT); one call only
    /// leaves the unoptimized first version (measured: first real /status 8-21 ms after one warm-up call).
    /// </summary>
    private const int CallsPerPath = 40;

    public static void Register(WebApplication app) =>
        app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => RunAsync(app)));

    private static async Task RunAsync(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WarmUp));
        if (LocalUrl(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses) is not { } baseUrl)
        {
            return; // in-process test server: nothing listens
        }

        // Before startup completes the health endpoints answer a short "Starting"; wait (up to 30 s) so the warm-up
        // runs the real result serialization too. /status renders the same code either way.
        var startup = app.Services.GetRequiredService<BCHealthMonitor.Services.IStartupStateService>();
        for (var waited = 0; !startup.IsStartupComplete && waited < 300 && !app.Lifetime.ApplicationStopping.IsCancellationRequested; waited++)
        {
            await Task.Delay(100, app.Lifetime.ApplicationStopping).ContinueWith(_ => { });
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var client = new HttpClient { BaseAddress = baseUrl, Timeout = TimeSpan.FromSeconds(10) };
        foreach (var path in Paths)
        {
            try
            {
                for (var i = 0; i < CallsPerPath; i++)
                {
                    using var response = await client.GetAsync(path);
                    await response.Content.ReadAsByteArrayAsync();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                logger.LogDebug(ex, "Warm-up request to {Path} failed", path);
            }
        }
        logger.LogInformation("Pages warmed up via {Url} in {Ms:0} ms", baseUrl,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <summary>A loopback URL for a wildcard binding ("http://0.0.0.0:5080", "http://[::]:5080"), else the address itself.</summary>
    public static Uri? LocalUrl(IEnumerable<string>? addresses)
    {
        if (addresses?.FirstOrDefault() is not { } address)
        {
            return null;
        }

        var builder = new UriBuilder(address.Replace("://+", "://127.0.0.1").Replace("://*", "://127.0.0.1"));
        if (builder.Host is "0.0.0.0" or "[::]" or "::")
        {
            builder.Host = "127.0.0.1";
        }
        return builder.Uri;
    }
}
