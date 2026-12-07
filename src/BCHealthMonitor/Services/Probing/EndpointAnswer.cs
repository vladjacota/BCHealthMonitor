using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;

namespace BCHealthMonitor.Services.Probing;

/// <summary>The load-balancer endpoints whose answer the status page and the metrics mirror.</summary>
public enum LbEndpoint
{
    Ready,
    Aggregate,
    Client,
    WebServices
}

/// <summary>What a load-balancer endpoint answers. <see cref="Result"/> is null while starting or draining.</summary>
public sealed record EndpointAnswer(int StatusCode, string State, string Reason, HealthResult? Result)
{
    public bool InRotation => StatusCode == 200;

    /// <summary>
    /// The node's headline from the /health/ready answer, as the status page and the MCP tools show it:
    /// STARTING, DRAINING, READY or NOT READY, with the reason.
    /// </summary>
    public (string State, string Reason) NodeState() =>
    (
        State switch
        {
            "Starting" => "STARTING",
            "Draining" => "DRAINING",
            _ => InRotation ? "READY" : "NOT READY"
        },
        Result?.Checks.GetValueOrDefault("bc_health")?.Message ?? Reason
    );

    /// <summary>
    /// The one decision used by the endpoints, the status gauges and the status page: starting, then draining, then
    /// the evaluator. Pure.
    /// </summary>
    public static EndpointAnswer For(LbEndpoint endpoint, HealthSnapshot snapshot, DateTimeOffset now, BCInstanceOptions options,
        bool startupComplete, string? drainReason)
    {
        if (!startupComplete)
        {
            return new(503, "Starting", "Waiting for the first fast and deep probe results", null);
        }

        if (drainReason is { } drain)
        {
            return new(503, "Draining", drain, null);
        }

        var result = endpoint switch
        {
            LbEndpoint.Ready => HealthEvaluator.Ready(snapshot, now, options),
            LbEndpoint.Client => HealthEvaluator.Client(snapshot, now, options),
            LbEndpoint.WebServices => HealthEvaluator.WebServices(snapshot, now, options),
            _ => HealthEvaluator.Aggregate(snapshot, now, options)
        };
        var failing = result.Checks.Values.FirstOrDefault(c => c.Status is HealthStatus.Unhealthy or HealthStatus.Unreachable);
        return new(result.GetHttpStatusCode(), result.Status.ToString(), failing?.Message ?? "", result);
    }
}
