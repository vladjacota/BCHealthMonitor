using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Endpoints;

public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this WebApplication app)
    {
        // No I/O: every value comes from memory (probe snapshot, cached scheduler state, cached BC version).
        app.MapGet("/status", (HttpContext http, IServiceProvider services) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Content(StatusPage.Render(BuildInput(services)), "text/html; charset=utf-8");
        })
        .WithTags("Status")
        .WithName("GetStatusPage")
        .WithSummary("Human-readable status page")
        .ExcludeFromDescription();
    }

    public static StatusPageInput BuildInput(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<HealthMonitorOptions>>().Value.BCInstance;
        return new StatusPageInput(
            services.GetRequiredService<IHealthSnapshotStore>().Current,
            services.GetRequiredService<TimeProvider>().GetUtcNow(),
            options,
            services.GetRequiredService<IStartupStateService>().IsStartupComplete,
            services.GetRequiredService<IDrainState>().Reason,
            services.GetRequiredService<ISchedulerControlService>().GetCachedState(),
            Environment.MachineName,
            HealthCheckService.MonitorVersion,
            services.GetRequiredService<IBcInstanceInfo>().Cached?.Version?.ToString());
    }
}
