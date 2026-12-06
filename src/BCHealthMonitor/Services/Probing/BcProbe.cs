using System.Diagnostics;
using System.ServiceProcess;
using BCHealthMonitor.Configuration;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services.Probing;

public interface IBcProbe
{
    /// <summary>Service status + anonymous request to the instance's own $metadata (401 = BC answers).</summary>
    Task<FastResult> FastAsync(CancellationToken cancellationToken);

    /// <summary>Authenticated request to BaseUrl + HealthEndpoint. Returns the raw outcome; the engine counts failures.</summary>
    Task<(DeepOutcome Outcome, long LatencyMs, string Detail)> DeepAsync(CancellationToken cancellationToken);
}

public sealed class BcProbe : IBcProbe
{
    public const string AnonymousClient = "BCProbeAnonymous";
    public const string AuthenticatedClient = "BCProbeAuthenticated";

    private readonly IHttpClientFactory _http;
    private readonly IBcInstanceInfo _instance;
    private readonly BCInstanceOptions _options;
    private readonly TimeProvider _time;

    public BcProbe(IHttpClientFactory http, IBcInstanceInfo instance, IOptions<HealthMonitorOptions> options, TimeProvider time)
    {
        _http = http;
        _instance = instance;
        _options = options.Value.BCInstance;
        _time = time;
    }

    public async Task<FastResult> FastAsync(CancellationToken cancellationToken)
    {
        var serviceName = _instance.Get().ServiceName;
        string status;
        try
        {
            using var service = new ServiceController(serviceName);
            status = service.Status.ToString();
        }
        catch (InvalidOperationException)
        {
            return new FastResult(_time.GetUtcNow(), false, false, 0, $"Service {serviceName} not found");
        }

        if (status != nameof(ServiceControllerStatus.Running))
        {
            return new FastResult(_time.GetUtcNow(), false, false, 0, $"Service {serviceName} is {status}");
        }

        var url = ProbeRules.FastUrl(_options.BaseUrl);
        var (code, latency, error, timedOut) = await GetAsync(AnonymousClient, url, TimeSpan.FromMilliseconds(_options.Probes.FastTimeoutMs), cancellationToken);
        var answers = ProbeRules.BcAnswers(code);
        var detail = answers
            ? $"BC answers (HTTP {code})"
            : code switch
            {
                503 => $"BC does not serve its URL (HTTP 503 from http.sys: instance stopping, starting or not listening) - {url}",
                404 => $"Unknown instance path (HTTP 404): check BCInstance:BaseUrl - {url}",
                null => $"No answer from BC: {error} - {url}",
                _ => $"Unexpected HTTP {code} - {url}"
            };
        return new FastResult(_time.GetUtcNow(), true, answers, latency, detail, timedOut);
    }

    public async Task<(DeepOutcome Outcome, long LatencyMs, string Detail)> DeepAsync(CancellationToken cancellationToken)
    {
        var url = ProbeRules.DeepUrl(_options.BaseUrl, _options.HealthEndpoint, _options.Probes.Tenant);
        var (code, latency, error, _) = await GetAsync(AuthenticatedClient, url, TimeSpan.FromSeconds(_options.Probes.DeepTimeoutSeconds), cancellationToken,
            readErrorBody: true);
        var outcome = ProbeRules.ClassifyDeep(code);
        var detail = code is { } c ? $"HTTP {c}{(error != null ? $": {error}" : "")}" : $"No answer: {error}";
        return (outcome, latency, detail);
    }

    /// <param name="readErrorBody">
    /// Deep check only. The fast check decides on the status code alone: waiting for a body could turn a definitive
    /// 503/404 into a "timeout", which the timeout tolerance would then forgive.
    /// </param>
    private async Task<(int? Code, long LatencyMs, string? Error, bool TimedOut)> GetAsync(string clientName, Uri url, TimeSpan timeout,
        CancellationToken cancellationToken, bool readErrorBody = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        var sw = Stopwatch.StartNew();
        int? code = null;
        try
        {
            using var response = await _http.CreateClient(clientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            code = (int)response.StatusCode;
            string? reason = null;
            if (readErrorBody && !response.IsSuccessStatusCode && code != 401)
            {
                // BC puts the reason in the body (e.g. "Your program license has expired."); keep it short.
                try
                {
                    reason = ProbeRules.ExtractBcErrorMessage(await response.Content.ReadAsStringAsync(cts.Token));
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    reason = "(error body not received in time)"; // the status code still counts
                }
            }
            return (code, sw.ElapsedMilliseconds, reason, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, sw.ElapsedMilliseconds, $"timed out after {timeout.TotalMilliseconds:0} ms", true);
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException tls)
        {
            return (null, sw.ElapsedMilliseconds,
                $"TLS: {tls.Message} (the BaseUrl host must match the service tier's certificate; or set Probes:AcceptAnyServerCertificate)", false);
        }
        catch (HttpRequestException ex)
        {
            return (null, sw.ElapsedMilliseconds, ex.InnerException?.Message ?? ex.Message, false);
        }
    }

}
