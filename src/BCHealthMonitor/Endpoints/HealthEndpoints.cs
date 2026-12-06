using BCHealthMonitor.Models;
using BCHealthMonitor.Services;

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

        // GET /health/ready - this node can take BC traffic (BC answers; not draining; capacity not included)
        group.MapGet("/ready", async (IHealthCheckService healthService, IDrainState drain) =>
        {
            if (!healthService.IsStartupComplete)
            {
                return Results.Json(
                    new { status = "Starting", health = "fail", message = "Waiting for the first fast and deep probe results" },
                    statusCode: 503);
            }

            if (drain.Reason is { } drainReason)
            {
                return Results.Json(new { status = "Draining", health = "fail", message = drainReason }, statusCode: 503);
            }

            var result = await healthService.CheckReadyAsync();
            return Results.Json(result, statusCode: result.GetHttpStatusCode());
        })
        .WithName("GetReadiness")
        .WithSummary("Readiness for load balancers: BC answers on its own URL and serves requests")
        .Produces<HealthResult>(200)
        .Produces<HealthResult>(503);

        // GET /health - Aggregate health
        group.MapGet("/", async (IHealthCheckService healthService, IDrainState drain) =>
        {
            if (!healthService.IsStartupComplete)
            {
                return Results.Json(
                    new { status = "Starting", health = "fail", message = "Waiting for the first fast and deep probe results" },
                    statusCode: 503);
            }

            if (drain.Reason is { } drainReason)
            {
                // A BC restart is about to happen or running: take this node out of the load balancer.
                return Results.Json(new { status = "Draining", message = drainReason }, statusCode: 503);
            }

            var result = await healthService.CheckAggregateHealthAsync();
            return Results.Json(result, statusCode: result.GetHttpStatusCode());
        })
        .WithName("GetAggregateHealth")
        .WithSummary("Get aggregate health status")
        .Produces<HealthResult>(200)
        .Produces<HealthResult>(503);

        // GET /health/client - Client health for load balancer
        group.MapGet("/client", async (IHealthCheckService healthService, IDrainState drain) =>
        {
            if (!healthService.IsStartupComplete)
            {
                return Results.Json(
                    new { status = "Starting", health = "fail", message = "Waiting for the first fast and deep probe results" },
                    statusCode: 503);
            }

            if (drain.Reason is { } drainReason)
            {
                // A BC restart is about to happen or running: take this node out of the load balancer.
                return Results.Json(new { status = "Draining", message = drainReason }, statusCode: 503);
            }

            var result = await healthService.CheckClientHealthAsync();
            return Results.Json(result, statusCode: result.GetHttpStatusCode());
        })
        .WithName("GetClientHealth")
        .WithSummary("Get client health status for load balancer (Web Client sessions)")
        .Produces<HealthResult>(200)
        .Produces<HealthResult>(503);

        // GET /health/webservices - Web services health for load balancer
        group.MapGet("/webservices", async (IHealthCheckService healthService, IDrainState drain) =>
        {
            if (!healthService.IsStartupComplete)
            {
                return Results.Json(
                    new { status = "Starting", health = "fail", message = "Waiting for the first fast and deep probe results" },
                    statusCode: 503);
            }

            if (drain.Reason is { } drainReason)
            {
                // A BC restart is about to happen or running: take this node out of the load balancer.
                return Results.Json(new { status = "Draining", message = drainReason }, statusCode: 503);
            }

            var result = await healthService.CheckWebServicesHealthAsync();
            return Results.Json(result, statusCode: result.GetHttpStatusCode());
        })
        .WithName("GetWebServicesHealth")
        .WithSummary("Get web services health status for load balancer (OData/SOAP/API)")
        .Produces<HealthResult>(200)
        .Produces<HealthResult>(503);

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
}
