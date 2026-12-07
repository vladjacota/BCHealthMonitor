using System.ComponentModel;
using BCHealthMonitor.Services;
using ModelContextProtocol.Server;

namespace BCHealthMonitor.Mcp;

/// <summary>
/// Scheduler control over MCP, registered only when Mcp:AllowControl is true. Same rules as the REST endpoints:
/// a change that needs a BC restart first returns its impact and a confirmation token; only a second call with the
/// token restarts BC (docs/plan/05-scheduler-control.md).
/// </summary>
[McpServerToolType]
public sealed class SchedulerControlTools(ISchedulerControlService scheduler)
{
    [McpServerTool(Name = "set_scheduler_override", Title = "Turn the task scheduler on or off",
        ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Turn the BC task scheduler on or off on this node, optionally for a limited time. " +
                 "EnableTaskScheduler only applies after a BC service restart, which disconnects every user on the node. " +
                 "Call WITHOUT confirmToken first: the answer says whether a restart is needed, how many client sessions " +
                 "it would disconnect, and gives a token. Only call again WITH that token after the user has agreed; that " +
                 "restarts BC immediately. Outcomes: Applied (no restart needed), ConfirmationRequired, Started, Rejected.")]
    public async Task<object> SetSchedulerOverride(
        [Description("true = scheduler on, false = scheduler off.")] bool enable,
        [Description("Optional: minutes until automatic business-hours control takes over again.")] int? durationMinutes = null,
        [Description("Token from the previous ConfirmationRequired answer; only after the user agreed to the BC restart.")] string? confirmToken = null)
    {
        if (durationMinutes is <= 0)
        {
            return new { outcome = "Rejected", message = "durationMinutes must be positive" };
        }

        var result = await scheduler.RequestChangeAsync(enable,
            durationMinutes is { } m ? TimeSpan.FromMinutes(m) : null, confirmToken);
        return new
        {
            outcome = result.Outcome.ToString(),
            message = result.Message,
            confirm_token = result.ConfirmToken,
            confirm_expires = result.ConfirmExpires,
            client_sessions = result.ClientSessions
        };
    }

    [McpServerTool(Name = "clear_scheduler_override", Title = "Back to automatic scheduler control",
        ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Remove a manual scheduler override and a halt on this node, so automatic business-hours control " +
                 "takes over again. With automatic restarts allowed, that control may restart BC (disconnecting every " +
                 "user on the node) at its next check, without a confirmation token: only call after the user agreed.")]
    public async Task<object> ClearSchedulerOverride()
    {
        await scheduler.ClearOverrideAsync();
        return new { success = true, message = "Override and halt cleared, returning to business hours logic" };
    }
}
