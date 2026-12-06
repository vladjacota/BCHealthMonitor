using BCHealthMonitor.Models;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;

namespace BCHealthMonitor.Endpoints;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/health")
            .WithTags("Health");

        // GET /health/live - the monitor process answers (no dependencies)
        group.MapGet("/live", () => Results.Json(new { status = "pass" }))
            .WithName("GetLiveness")
            .WithSummary("Liveness: the health monitor process is up (checks nothing else)")
            .Produces(200);

        // Load-balancer endpoints: one decision (starting, draining, evaluator) shared with the status page and gauges.
        MapLoadBalancer(group, "/ready", LbEndpoint.Ready, "GetReadiness",
            "Readiness for load balancers: BC answers on its own URL and serves requests");
        MapLoadBalancer(group, "/", LbEndpoint.Aggregate, "GetAggregateHealth", "Get aggregate health status");
        MapLoadBalancer(group, "/client", LbEndpoint.Client, "GetClientHealth",
            "Get client health status for load balancer (Web Client sessions)");
        MapLoadBalancer(group, "/webservices", LbEndpoint.WebServices, "GetWebServicesHealth",
            "Get web services health status for load balancer (OData/SOAP/API)");

        // GET /health/scheduler - Scheduler health
        group.MapGet("/scheduler", async (IHealthCheckService healthService) =>
        {
            if (!healthService.IsStartupComplete)
            {
                return Results.Json(
                    new { status = "Starting", health = "fail", message = "Waiting for the first fast and deep probe results" },
                    statusCode: 503);
            }

            var result = await healthService.CheckSchedulerHealthAsync();
            return Results.Json(result, statusCode: result.GetHttpStatusCode());
        })
        .WithName("GetSchedulerHealth")
        .WithSummary("Get scheduler health status")
        .Produces<HealthResult>(200)
        .Produces<HealthResult>(503);

        // GET /health/details - Detailed health for troubleshooting
        group.MapGet("/details", async (IHealthCheckService healthService) =>
        {
            if (!healthService.IsStartupComplete)
            {
                return Results.Json(
                    new { status = "Starting", health = "fail", message = "Waiting for the first fast and deep probe results" },
                    statusCode: 503);
            }

            var result = await healthService.GetDetailedHealthAsync();
            return Results.Json(result, statusCode: result.GetHttpStatusCode());
        })
        .WithName("GetDetailedHealth")
        .WithSummary("Get detailed health status for troubleshooting")
        .Produces<DetailedHealthResult>(200)
        .Produces<DetailedHealthResult>(503);
    }

    private static void MapLoadBalancer(RouteGroupBuilder group, string pattern, LbEndpoint endpoint, string name, string summary) =>
        group.MapGet(pattern, (IHealthSnapshotStore store, IHealthCheckService health, IDrainState drain, TimeProvider time,
                Microsoft.Extensions.Options.IOptions<BCHealthMonitor.Configuration.HealthMonitorOptions> options) =>
            {
                var answer = EndpointAnswer.For(endpoint, store.Current, time.GetUtcNow(), options.Value.BCInstance,
                    health.IsStartupComplete, drain.Reason);
                return answer.Result is { } result
                    ? Results.Json(result, statusCode: answer.StatusCode)
                    : Results.Json(new { status = answer.State, health = "fail", message = answer.Reason }, statusCode: answer.StatusCode);
            })
            .WithName(name)
            .WithSummary(summary)
            .Produces<HealthResult>(200)
            .Produces<HealthResult>(503);
}
