using BCHealthMonitor.Models;
using BCHealthMonitor.Services;

namespace BCHealthMonitor.Endpoints;

public static class SchedulerEndpoints
{
    public static void MapSchedulerEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/scheduler")
            .WithTags("Scheduler");

        // GET /scheduler - Get scheduler state
        group.MapGet("/", async (ISchedulerControlService schedulerService) =>
        {
            var state = await schedulerService.GetStateAsync();
            return Results.Json(state);
        })
        .WithName("GetSchedulerState")
        .WithSummary("Get current scheduler state")
        .Produces<SchedulerState>(200);

        // POST /scheduler/enable|disable - manual change. EnableTaskScheduler only applies after a BC restart:
        // without ?confirm the answer is 428 with a token; repeating with ?confirm=<token> restarts BC now.
        group.MapPost("/enable", (ISchedulerControlService scheduler, string? duration, string? confirm) =>
                ChangeAsync(scheduler, true, duration, confirm))
            .AddEndpointFilter<ApiKeyFilter>()
            .WithName("EnableScheduler")
            .WithSummary("Turn the task scheduler on (with optional duration); needs a confirmed BC restart")
            .Produces(200).Produces(202).Produces(400).Produces(409).Produces(428);

        group.MapPost("/disable", (ISchedulerControlService scheduler, string? duration, string? confirm) =>
                ChangeAsync(scheduler, false, duration, confirm))
            .AddEndpointFilter<ApiKeyFilter>()
            .WithName("DisableScheduler")
            .WithSummary("Turn the task scheduler off (with optional duration); needs a confirmed BC restart")
            .Produces(200).Produces(202).Produces(400).Produces(409).Produces(428);

        // DELETE /scheduler/override - Clear override, return to business hours logic
        group.MapDelete("/override", async (ISchedulerControlService schedulerService) =>
        {
            await schedulerService.ClearOverrideAsync();
            var state = await schedulerService.GetStateAsync();
            
            return Results.Json(new
            {
                success = true,
                message = "Override and halt cleared, returning to business hours logic",
                state
            });
        })
        .AddEndpointFilter<ApiKeyFilter>()
        .WithName("ClearSchedulerOverride")
        .WithSummary("Clear manual override and return to automatic business hours control")
        .Produces(200);
    }

    private static async Task<IResult> ChangeAsync(ISchedulerControlService scheduler, bool enable, string? duration, string? confirm)
    {
        TimeSpan? span = null;
        if (!string.IsNullOrEmpty(duration))
        {
            span = ParseDuration(duration);
            if (span == null)
            {
                return Results.BadRequest(new { error = "Invalid duration format", hint = "Use formats like: 30m, 1h, 2h30m, 1d" });
            }
        }

        var result = await scheduler.RequestChangeAsync(enable, span, confirm);
        var body = new
        {
            outcome = result.Outcome.ToString(),
            message = result.Message,
            confirm_token = result.ConfirmToken,
            confirm_expires = result.ConfirmExpires,
            client_sessions = result.ClientSessions
        };

        return result.Outcome switch
        {
            SchedulerChangeOutcome.Applied => Results.Json(body, statusCode: StatusCodes.Status200OK),
            SchedulerChangeOutcome.ConfirmationRequired => Results.Json(body, statusCode: StatusCodes.Status428PreconditionRequired),
            SchedulerChangeOutcome.Started => Results.Json(body, statusCode: StatusCodes.Status202Accepted),
            _ => Results.Json(body, statusCode: StatusCodes.Status409Conflict)
        };
    }

    private static TimeSpan? ParseDuration(string duration)
    {
        if (string.IsNullOrWhiteSpace(duration))
            return null;

        duration = duration.Trim().ToLower();
        
        // Try simple formats first: 30m, 1h, 2d
        if (duration.EndsWith("m") && int.TryParse(duration[..^1], out var minutes))
            return TimeSpan.FromMinutes(minutes);
        
        if (duration.EndsWith("h") && int.TryParse(duration[..^1], out var hours))
            return TimeSpan.FromHours(hours);
        
        if (duration.EndsWith("d") && int.TryParse(duration[..^1], out var days))
            return TimeSpan.FromDays(days);

        // Try compound format: 2h30m
        var totalMinutes = 0;
        var current = "";
        
        foreach (var c in duration)
        {
            if (char.IsDigit(c))
            {
                current += c;
            }
            else if (c == 'h' && int.TryParse(current, out var h))
            {
                totalMinutes += h * 60;
                current = "";
            }
            else if (c == 'm' && int.TryParse(current, out var m))
            {
                totalMinutes += m;
                current = "";
            }
            else if (c == 'd' && int.TryParse(current, out var d))
            {
                totalMinutes += d * 24 * 60;
                current = "";
            }
        }

        return totalMinutes > 0 ? TimeSpan.FromMinutes(totalMinutes) : null;
    }
}
