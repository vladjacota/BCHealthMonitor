namespace BCHealthMonitor.Services.Probing;

/// <summary>Pure rules of the probe tiers (unit-tested).</summary>
public static class ProbeRules
{
    /// <summary>
    /// Anonymous fast-tier URL: the instance's own $metadata. Instance-specific even when several instances share
    /// the port through http.sys (a stopped instance with a reserved URL answers 503, an unknown one 404).
    /// "localhost" becomes 127.0.0.1: a refused connection to "localhost" costs ~4 s (IPv6 + IPv4 retries).
    /// </summary>
    public static Uri FastUrl(string baseUrl) => Combine(baseUrl, "/ODataV4/$metadata", tenant: "");

    public const string DefaultDeepPath = "/ODataV4/Company";

    /// <summary>The 1.1.0 default, still written in upgraded appsettings.json files.</summary>
    public const string LegacyDefaultPath = "/ODataV4/$metadata";

    /// <summary>
    /// Deep-check path. Empty, or the 1.1.0 default $metadata (0.4-1.4 s per authenticated call, more on large
    /// LS Central databases), becomes the light /ODataV4/Company.
    /// </summary>
    public static string DeepPath(string configured) =>
        string.IsNullOrWhiteSpace(configured) || configured.Trim().Equals(LegacyDefaultPath, StringComparison.OrdinalIgnoreCase)
            ? DefaultDeepPath
            : configured.Trim();

    /// <summary>Authenticated deep-tier URL: BaseUrl + HealthEndpoint (+ ?tenant=).</summary>
    public static Uri DeepUrl(string baseUrl, string healthEndpoint, string tenant) =>
        Combine(baseUrl, DeepPath(healthEndpoint), tenant);

    /// <summary>A BC answer that means the configured tenant is wrong (multitenant instance, Probes:Tenant).</summary>
    /// <summary>
    /// Short reason from a BC error body, e.g. <c>{ "error": { "code": "...", "message": "Your program license has
    /// expired." } }</c>. Never throws: any other JSON shape or non-JSON text falls back to the raw body.
    /// </summary>
    public static string? ExtractBcErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var text = body;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                json.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == System.Text.Json.JsonValueKind.Object &&
                error.TryGetProperty("message", out var message) &&
                message.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                text = message.GetString() ?? body;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // not JSON: keep the raw text
        }

        text = string.Join(' ', text.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        text = WithoutCorrelationId(text);
        return text.Length > 160 ? text[..160] : text;
    }

    /// <summary>
    /// BC error text without its per-request CorrelationId, so repeated identical failures compare equal (logged once,
    /// not every 2 s; seen live: 35 warnings in 70 s while a tenant was mounting).
    /// </summary>
    public static string WithoutCorrelationId(string message) =>
        System.Text.RegularExpressions.Regex.Replace(message, @"\s*CorrelationId:\s*[0-9a-fA-F-]+\.?", "").Trim();

    public static bool IsTenantProblem(string detail) =>
        detail.Contains("tenant", StringComparison.OrdinalIgnoreCase) &&
        (detail.Contains("not mounted", StringComparison.OrdinalIgnoreCase) ||
         detail.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
         detail.Contains("not specified", StringComparison.OrdinalIgnoreCase));

    /// <summary>Fast tier: BC itself answered (401 = needs login, so the instance is up).</summary>
    public static bool BcAnswers(int? httpStatus) =>
        httpStatus is >= 200 and < 300 or 401 or 403;

    public static DeepOutcome ClassifyDeep(int? httpStatus) => httpStatus switch
    {
        >= 200 and < 300 => DeepOutcome.Pass,
        401 or 403 => DeepOutcome.PassUnverified,
        _ => DeepOutcome.Fail
    };

    /// <summary>
    /// Fast tier under load: a timeout is not a definitive "down" (BC may be slow but alive on every node at once).
    /// It only counts as down once it repeats; definitive answers (stopped, 503, 404, refused) count at once.
    /// </summary>
    public static FastResult ApplyTimeoutTolerance(FastResult current, FastResult? previous, int timeoutsBeforeDown)
    {
        if (!current.TimedOut)
        {
            return current with { ConsecutiveTimeouts = 0 };
        }

        var timeouts = (previous?.TimedOut == true ? previous.ConsecutiveTimeouts : 0) + 1;
        var stillAnswering = previous is { BcAnswers: true, ServiceRunning: true } && timeouts < Math.Max(1, timeoutsBeforeDown);
        return current with
        {
            ConsecutiveTimeouts = timeouts,
            BcAnswers = stillAnswering,
            Detail = stillAnswering ? $"BC answers slowly ({current.Detail}; {timeouts} timeout(s) in a row)" : current.Detail
        };
    }

    /// <summary>Deep tier cadence: slow while passing, fast while failing or before the first result.</summary>
    public static TimeSpan NextDeepDelay(DeepResult? last, TimeSpan passingInterval, TimeSpan fastInterval) =>
        last is { Outcome: not DeepOutcome.Fail } ? passingInterval : fastInterval;

    /// <summary>
    /// Capacity hysteresis: out when value >= threshold; once out, back in only when value &lt; threshold - margin
    /// (margin = marginPercent of threshold, at least 1). No threshold (null or &lt;= 0) = never out.
    /// </summary>
    public static bool Latch(bool currentlyOut, int value, int? threshold, int marginPercent)
    {
        if (threshold is not { } t || t <= 0)
        {
            return false;
        }

        // At least 1, but always below the threshold so an empty node can come back (threshold 1 -> margin 0).
        var margin = Math.Min(Math.Max(1, t * Math.Max(0, marginPercent) / 100), t - 1);
        return currentlyOut ? value >= t - margin : value >= t;
    }

    private static Uri Combine(string baseUrl, string path, string tenant)
    {
        var builder = new UriBuilder(baseUrl.TrimEnd('/') + "/" + path.TrimStart('/'));
        // Only for plain HTTP: with HTTPS the host name must match the service tier's certificate.
        if (builder.Scheme == Uri.UriSchemeHttp && builder.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            builder.Host = "127.0.0.1";
        }

        if (!string.IsNullOrWhiteSpace(tenant))
        {
            var query = builder.Query.TrimStart('?');
            builder.Query = (query.Length > 0 ? query + "&" : "") + "tenant=" + Uri.EscapeDataString(tenant.Trim());
        }

        return builder.Uri;
    }
}
