using System.Security.Cryptography;
using System.Text;
using BCHealthMonitor.Configuration;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Endpoints;

/// <summary>
/// Protects state-changing endpoints with the <c>X-Api-Key</c> header (Server:ApiKey).
/// Fails closed: without a configured key the endpoints are disabled (403), never open.
/// </summary>
public sealed class ApiKeyFilter : IEndpointFilter
{
    public const string HeaderName = "X-Api-Key";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        Reject(context.HttpContext, "Control endpoints") ?? await next(context);

    /// <summary>
    /// The answer for a request without a valid key (403 when no key is configured, 401 when missing or wrong), or
    /// null when the key matches. Shared by the control endpoints and /mcp.
    /// </summary>
    public static IResult? Reject(HttpContext http, string what)
    {
        var configured = http.RequestServices.GetRequiredService<IOptions<HealthMonitorOptions>>().Value.Server.ApiKey;

        if (string.IsNullOrEmpty(configured))
        {
            return Results.Json(
                new { error = $"{what} are disabled", hint = "Set Server:ApiKey in appsettings.json to enable them" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var presented = http.Request.Headers[HeaderName].ToString();
        if (!Matches(configured, presented))
        {
            // At most one warning a minute: anyone on the network can send bad keys, and each warning would push a
            // real problem out of get_recent_problems (and grow the log file).
            if (http.RequestServices.GetRequiredService<RejectedKeyLog>().ShouldLog(out var suppressed))
            {
                http.RequestServices.GetRequiredService<ILogger<ApiKeyFilter>>().LogWarning(
                    "Rejected {Method} {Path} from {Remote}: missing or wrong {Header} ({Suppressed} more rejected since the last warning)",
                    http.Request.Method, http.Request.Path, http.Connection.RemoteIpAddress, HeaderName, suppressed);
            }
            return Results.Json(new { error = $"Missing or invalid {HeaderName} header" },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return null;
    }

    /// <summary>Constant-time comparison (hashes first, so length differences don't leak either).</summary>
    public static bool Matches(string configured, string presented)
    {
        if (string.IsNullOrEmpty(configured) || string.IsNullOrEmpty(presented))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(configured)),
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)));
    }
}
