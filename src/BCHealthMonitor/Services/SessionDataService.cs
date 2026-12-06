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
        var result = await TryGetFromSqlAsync();
        if (result.IsValid)
        {
            _logger.LogDebug("Session counts from SQL: {Total} total ({WebClient} web client, {WebService} web service, {Background} background)",
                result.Total, result.WebClient, result.WebService, result.Background);
            return result;
        }

        // Fallback to BC API
        result = await TryGetFromApiAsync();
        if (result.IsValid)
        {
            _logger.LogDebug("Session counts from API: {Total} total ({WebClient} web client, {WebService} web service, {Background} background)",
                result.Total, result.WebClient, result.WebService, result.Background);
            return result;
        }

        // Last resort: Performance counters (total only)
        result = await TryGetFromPerfCounterAsync();
        if (result.IsValid)
        {
            _logger.LogDebug("Session counts from PerfCounter: {Total} total (type breakdown unavailable)", result.Total);
            return result;
        }

        _logger.LogDebug("All session data sources failed"); // the probe engine logs changes, not every round
        return SessionCounts.Empty("none", "All session data sources failed");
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

    private Task<SessionCounts> TryGetFromPerfCounterAsync()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Task.FromResult(SessionCounts.Empty("perfcounter", "Performance counters only available on Windows"));
        }

        try
        {
            // Try instance-specific category first (most common pattern)
            var categoryName = $"Microsoft Dynamics 365 Business Central: {_instanceName}";
            string? instanceParameter = null;

            if (!PerformanceCounterCategory.Exists(categoryName))
            {
                // Fallback to generic category (older BC versions or different installation)
                categoryName = "Microsoft Dynamics 365 Business Central";

                if (!PerformanceCounterCategory.Exists(categoryName))
                {
                    _logger.LogDebug(
                        "BC performance counter category not found. Tried: " +
                        "'Microsoft Dynamics 365 Business Central: {InstanceName}' and " +
                        "'Microsoft Dynamics 365 Business Central'",
                        _instanceName);
                    return Task.FromResult(SessionCounts.Empty("perfcounter",
                        "Performance counter category not found"));
                }

                // For generic category, need to specify instance name as parameter
                instanceParameter = _instanceName;
            }

            // BC uses "# Active Sessions" counter (not "# Open Sessions")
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
