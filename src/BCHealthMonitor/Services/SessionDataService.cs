using System.Net.Http.Headers;
using System.Text.Json;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BCHealthMonitor.Services;

public interface ISessionDataService
{
    Task<SessionCounts> GetSessionCountsAsync();

    /// <summary>Other nodes of this instance registered as running; null when it can't be determined.</summary>
    Task<int?> CountOtherRunningNodesAsync();
}

public class SessionDataService : ISessionDataService
{
    private readonly ILogger<SessionDataService> _logger;
    private readonly HealthMonitorOptions _options;
    private readonly HttpClient _httpClient;
    private readonly string _instanceName;

    public SessionDataService(
        ILogger<SessionDataService> logger,
        IOptions<HealthMonitorOptions> options,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _options = options.Value;
        _httpClient = httpClientFactory.CreateClient("BCApi");
        _instanceName = _options.BCInstance.Name;
    }

    public async Task<SessionCounts> GetSessionCountsAsync()
    {
        // Try SQL first (fastest, most detailed)
        var sql = await TryGetFromSqlAsync();
        if (sql.IsValid)
        {
            _logger.LogDebug("Session counts from SQL: {Total} total ({WebClient} web client, {WebService} web service, {Background} background)",
                sql.Total, sql.WebClient, sql.WebService, sql.Background);
            return sql;
        }

        // Fallback to BC API
        var api = await TryGetFromApiAsync();
        if (api.IsValid)
        {
            _logger.LogDebug("Session counts from API: {Total} total ({WebClient} web client, {WebService} web service, {Background} background)",
                api.Total, api.WebClient, api.WebService, api.Background);
            return api;
        }

        // Last resort: Performance counters (total only)
        var perf = await TryGetFromPerfCounterAsync();
        if (perf.IsValid)
        {
            _logger.LogDebug("Session counts from PerfCounter: {Total} total (type breakdown unavailable)", perf.Total);
            return perf;
        }

        var failed = AllFailed(sql, api, perf);
        _logger.LogDebug("{Error}", failed.ErrorMessage); // the probe engine logs changes, not every round
        return failed;
    }

    /// <summary>No source delivered: say why for each one (the status page and the log show this text).</summary>
    public static SessionCounts AllFailed(SessionCounts sql, SessionCounts api, SessionCounts perf)
    {
        static string Reason(SessionCounts c)
        {
            var text = (c.ErrorMessage ?? "failed").ReplaceLineEndings(" ");
            return text.Length > 120 ? text[..120] + "..." : text;
        }

        return SessionCounts.Empty("none",
            $"No session source: SQL: {Reason(sql)}; BC API: {Reason(api)}; performance counter: {Reason(perf)}");
    }

    private async Task<SessionCounts> TryGetFromSqlAsync()
    {
        if (string.IsNullOrEmpty(_options.BCInstance.SqlConnectionString))
        {
            return SessionCounts.Empty("sql", "No SQL connection string configured");
        }

        try
        {
            var computer = ActiveSessionQuery.ResolveComputerName(
                _options.BCInstance.ServerComputerName, Environment.MachineName);

            // IDs of this node's running instances; null when the list can't be read (multitenant without
            // ApplicationDatabase), in which case we filter by name + computer only.
            var runningIds = await GetRunningInstanceIdsAsync(computer);
            var countSql = ActiveSessionQuery.BuildCountSql(runningIds?.Count);
            if (countSql == null)
            {
                _logger.LogDebug("Instance {Instance} on {Computer} is not registered as running; 0 sessions",
                    _instanceName, computer);
                return SessionCounts.FromSql(0, 0, 0);
            }

            // Determine which databases to query
            IEnumerable<string?> databasesToQuery = _options.BCInstance.TenantDatabases != null && _options.BCInstance.TenantDatabases.Count > 0
                ? _options.BCInstance.TenantDatabases.Cast<string?>()
                : new List<string?> { null }; // null means use connection string as-is (single database)

            // Query all tenant databases in parallel
            var tasks = databasesToQuery.Select(tenantDb => QueryTenantDatabaseAsync(tenantDb, countSql, computer, runningIds)).ToList();
            var results = await Task.WhenAll(tasks);

            // Aggregate results from all tenants
            var webClient = results.Sum(r => r.webClient);
            var webService = results.Sum(r => r.webService);
            var background = results.Sum(r => r.background);

            return SessionCounts.FromSql(webClient, webService, background);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get session counts from SQL");
            return SessionCounts.Empty("sql", ex.Message);
        }
    }

    public async Task<int?> CountOtherRunningNodesAsync()
    {
        if (string.IsNullOrEmpty(_options.BCInstance.SqlConnectionString))
        {
            return null;
        }

        var target = ActiveSessionQuery.ResolveInstanceListDatabase(
            _options.BCInstance.TenantDatabases ?? [], _options.BCInstance.ApplicationDatabase);
        if (target.Source == InstanceListSource.Unavailable)
        {
            return null;
        }

        try
        {
            await using var connection = new SqlConnection(BuildConnectionString(target.Database));
            await connection.OpenAsync();
            await using var command = new SqlCommand(ActiveSessionQuery.OtherRunningNodesSql, connection) { CommandTimeout = CommandTimeout };
            command.Parameters.AddWithValue("@instance", _instanceName);
            command.Parameters.AddWithValue("@computer",
                ActiveSessionQuery.ResolveComputerName(_options.BCInstance.ServerComputerName, Environment.MachineName));
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not count other running nodes");
            return null;
        }
    }

    /// <summary>
    /// Connection string for one database, with the probe connect timeout (SqlClient's default is 15 s, which made a
    /// SQL outage block health answers for 15-26 s).
    /// </summary>
    private string BuildConnectionString(string? database)
    {
        var raw = database != null
            ? _options.BCInstance.SqlConnectionString.Replace("{database}", database, StringComparison.OrdinalIgnoreCase)
            : _options.BCInstance.SqlConnectionString;
        return new SqlConnectionStringBuilder(raw) { ConnectTimeout = Math.Max(1, _options.BCInstance.Probes.SqlConnectTimeoutSeconds) }
            .ConnectionString;
    }

    private int CommandTimeout => Math.Max(1, _options.BCInstance.Probes.SqlCommandTimeoutSeconds);

    private async Task<IReadOnlyList<int>?> GetRunningInstanceIdsAsync(string computer)
    {
        var target = ActiveSessionQuery.ResolveInstanceListDatabase(
            _options.BCInstance.TenantDatabases ?? [], _options.BCInstance.ApplicationDatabase);

        if (target.Source == InstanceListSource.Unavailable)
        {
            _logger.LogDebug("Multitenant without BCInstance:ApplicationDatabase; filtering sessions by name and computer only");
            return null;
        }

        await using var connection = new SqlConnection(BuildConnectionString(target.Database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(ActiveSessionQuery.RunningInstanceIdsSql, connection) { CommandTimeout = CommandTimeout };
        command.Parameters.AddWithValue("@instance", _instanceName);
        command.Parameters.AddWithValue("@computer", computer);

        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt32(0));
        }
        return ids;
    }

    private async Task<(int webClient, int webService, int background)> QueryTenantDatabaseAsync(
        string? tenantDb, string countSql, string computer, IReadOnlyList<int>? runningIds)
    {
        var webClient = 0;
        var webService = 0;
        var background = 0;

        await using var connection = new SqlConnection(BuildConnectionString(tenantDb));
        await connection.OpenAsync();

        _logger.LogDebug("Querying Active Session table in database: {Database}",
            tenantDb ?? connection.Database);

        await using var command = new SqlCommand(countSql, connection) { CommandTimeout = CommandTimeout };
        command.Parameters.AddWithValue("@instance", _instanceName);
        command.Parameters.AddWithValue("@computer", computer);
        if (runningIds != null)
        {
            for (var i = 0; i < runningIds.Count; i++)
            {
                command.Parameters.AddWithValue($"@id{i}", runningIds[i]);
            }
        }

        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var clientType = Convert.ToInt32(reader.GetValue(0));
            var count = reader.GetInt32(1);

            if (!ClientTypeClassifier.IsKnown(clientType))
            {
                _logger.LogWarning("Unknown client type {ClientType} in Active Session table, counting as client session",
                    clientType);
            }

            switch (ClientTypeClassifier.Classify(clientType))
            {
                case SessionCategory.WebService:
                    webService += count;
                    break;
                case SessionCategory.Background:
                    background += count;
                    break;
                default:
                    webClient += count;
                    break;
            }
        }

        return (webClient, webService, background);
    }

    private async Task<SessionCounts> TryGetFromApiAsync()
    {
        try
        {
            var url = $"{_options.BCInstance.BaseUrl}/api/microsoft/runtime/v1.0/sessions";
            
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient.SendAsync(request);
            
            if (!response.IsSuccessStatusCode)
            {
                return SessionCounts.Empty("api", $"API returned {response.StatusCode}");
            }

            var content = await response.Content.ReadAsStringAsync();
            var json = JsonDocument.Parse(content);
            
            var webClient = 0;
            var webService = 0;
            var background = 0;

            if (json.RootElement.TryGetProperty("value", out var sessions))
            {
                foreach (var session in sessions.EnumerateArray())
                {
                    if (session.TryGetProperty("clientType", out var clientTypeProp))
                    {
                        var clientType = clientTypeProp.GetString();
                        switch (clientType)
                        {
                            case "WebClient":
                                webClient++;
                                break;
                            case "WebService":
                                webService++;
                                break;
                            case "Background":
                                background++;
                                break;
                        }
                    }
                }
            }

            return SessionCounts.FromApi(webClient, webService, background);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get session counts from BC API");
            return SessionCounts.Empty("api", ex.Message);
        }
    }

    /// <summary>
    /// Counter category and instance for this BC instance's "# Active sessions", or null. Tried in order: an
    /// instance-specific "Microsoft Dynamics 365 Business Central: {instance}" category, then the shared
    /// "Microsoft Dynamics 365 Business Central" and "Microsoft Dynamics NAV" categories with the instance as counter
    /// instance (BC 27 on-prem registers only "Microsoft Dynamics NAV", instances in lower case).
    /// </summary>
    public static (string Category, string Instance)? FindPerfCounter(Func<string, bool> categoryExists,
        Func<string, string[]> instanceNames, string instanceName)
    {
        var specific = $"Microsoft Dynamics 365 Business Central: {instanceName}";
        if (categoryExists(specific))
        {
            return (specific, "");
        }

        foreach (var shared in new[] { "Microsoft Dynamics 365 Business Central", "Microsoft Dynamics NAV" })
        {
            if (categoryExists(shared) &&
                instanceNames(shared).FirstOrDefault(i => i.Equals(instanceName, StringComparison.OrdinalIgnoreCase)) is { } instance)
            {
                return (shared, instance);
            }
        }

        return null;
    }

    private Task<SessionCounts> TryGetFromPerfCounterAsync()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Task.FromResult(SessionCounts.Empty("perfcounter", "Performance counters only available on Windows"));
        }

        try
        {
            if (FindPerfCounter(PerformanceCounterCategory.Exists, c => new PerformanceCounterCategory(c).GetInstanceNames(), _instanceName)
                is not (string categoryName, string instance))
            {
                return Task.FromResult(SessionCounts.Empty("perfcounter",
                    $"Performance counter for instance '{_instanceName}' not found (instance not running, or counters not installed)"));
            }
            var instanceParameter = instance.Length > 0 ? instance : null;

            // BC uses "# Active sessions" (not "# Open Sessions"); counter names are case-insensitive
            using var counter = new PerformanceCounter(
                categoryName,
                "# Active Sessions",
                instanceParameter ?? "",
                readOnly: true);

            var total = (int)counter.NextValue();

            _logger.LogDebug(
                "Retrieved {Total} sessions from performance counter category '{Category}'{Instance}",
                total,
                categoryName,
                instanceParameter != null ? $" (instance: {instanceParameter})" : "");

            return Task.FromResult(SessionCounts.FromPerfCounter(total));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get session counts from performance counters");
            return Task.FromResult(SessionCounts.Empty("perfcounter", ex.Message));
        }
    }
}
