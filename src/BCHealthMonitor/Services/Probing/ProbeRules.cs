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

    /// <summary>Authenticated deep-tier URL: BaseUrl + HealthEndpoint (+ ?tenant=).</summary>
    public static Uri DeepUrl(string baseUrl, string healthEndpoint, string tenant) =>
        Combine(baseUrl, string.IsNullOrWhiteSpace(healthEndpoint) ? "/ODataV4/Company" : healthEndpoint, tenant);

    /// <summary>Fast tier: BC itself answered (401 = needs login, so the instance is up).</summary>
    public static bool BcAnswers(int? httpStatus) =>
        httpStatus is >= 200 and < 300 or 401 or 403;

    public static DeepOutcome ClassifyDeep(int? httpStatus) => httpStatus switch
    {
        >= 200 and < 300 => DeepOutcome.Pass,
        401 or 403 => DeepOutcome.PassUnverified,
        _ => DeepOutcome.Fail
    };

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

        var margin = Math.Max(1, t * Math.Max(0, marginPercent) / 100);
        return currentlyOut ? value >= t - margin : value >= t;
    }

    private static Uri Combine(string baseUrl, string path, string tenant)
    {
        var builder = new UriBuilder(baseUrl.TrimEnd('/') + "/" + path.TrimStart('/'));
        if (builder.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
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
