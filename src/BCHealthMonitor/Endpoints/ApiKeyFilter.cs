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

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var configured = http.RequestServices.GetRequiredService<IOptions<HealthMonitorOptions>>().Value.Server.ApiKey;

        if (string.IsNullOrEmpty(configured))
        {
            return Results.Json(
                new { error = "Control endpoints are disabled", hint = "Set Server:ApiKey in appsettings.json to enable them" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var presented = http.Request.Headers[HeaderName].ToString();
        if (!Matches(configured, presented))
        {
            http.RequestServices.GetRequiredService<ILogger<ApiKeyFilter>>().LogWarning(
                "Rejected {Method} {Path} from {Remote}: missing or wrong {Header}",
                http.Request.Method, http.Request.Path, http.Connection.RemoteIpAddress, HeaderName);
            return Results.Json(new { error = $"Missing or invalid {HeaderName} header" },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return await next(context);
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
