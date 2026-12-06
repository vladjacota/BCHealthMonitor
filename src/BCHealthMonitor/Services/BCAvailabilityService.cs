using System.Diagnostics;
using System.Net.Sockets;
using System.ServiceProcess;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Models;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services;

public interface IBCAvailabilityService
{
    /// <summary>
    /// Check BC availability using the configured strategy
    /// </summary>
    Task<CheckResult> CheckAvailabilityAsync();
    
    /// <summary>
    /// Discover the Windows Service name for the BC instance
    /// </summary>
    Task<string> GetServiceNameAsync();
}

public class BCAvailabilityService : IBCAvailabilityService
{
    private readonly ILogger<BCAvailabilityService> _logger;
    private readonly HealthMonitorOptions _options;
    private readonly HttpClient _httpClient;
    private readonly string _instanceName;
    private readonly string _installationType;
    private readonly IBcInstanceInfo _instance;

    // BC Performance Counter category name
    private const string BCPerfCounterCategory = "Microsoft Dynamics 365 Business Central";

    public BCAvailabilityService(
        ILogger<BCAvailabilityService> logger,
        IOptions<HealthMonitorOptions> options,
        IHttpClientFactory httpClientFactory,
        IBcInstanceInfo instance)
    {
        _logger = logger;
        _instance = instance;
        _options = options.Value;
        _httpClient = httpClientFactory.CreateClient("BCApi");
        _instanceName = _options.BCInstance.Name;
        _installationType = _options.BCInstance.Installation.Type;
        
        _logger.LogInformation(
            "BC Availability Service initialized. Strategy: {Strategy}, Instance: {Instance}, InstallationType: {InstallationType}",
            _options.BCInstance.Strategy, _instanceName, _installationType);
    }

    public async Task<CheckResult> CheckAvailabilityAsync()
    {
        var strategy = _options.BCInstance.Strategy;
        
        return strategy switch
        {
            HealthCheckStrategy.Http => await CheckHttpAsync(),
            HealthCheckStrategy.Tcp => await CheckTcpAsync(),
            HealthCheckStrategy.Service => await CheckServiceAsync(),
            HealthCheckStrategy.PerfCounter => await CheckPerfCounterAsync(),
            HealthCheckStrategy.Combined => await CheckCombinedAsync(),
            HealthCheckStrategy.Auto => await CheckAutoAsync(),
            _ => await CheckAutoAsync()
        };
    }

    /// <summary>
    /// Auto strategy: fallback chain HTTP → TCP → Service → PerfCounter
    /// </summary>
    private async Task<CheckResult> CheckAutoAsync()
    {
        // Try HTTP first (most comprehensive - tests full web stack)
        var result = await CheckHttpAsync();
        if (result.Status == HealthStatus.Healthy)
        {
            result.Source = "http";
            return result;
        }
        _logger.LogDebug("HTTP check failed: {Message}, trying next strategy", result.Message);

        // Try TCP if configured
        if (_options.BCInstance.TcpPort.HasValue)
        {
            result = await CheckTcpAsync();
            if (result.Status == HealthStatus.Healthy)
            {
                result.Source = "tcp";
                return result;
            }
            _logger.LogDebug("TCP check failed: {Message}, trying next strategy", result.Message);
        }

        // Try Windows Service check
        result = await CheckServiceAsync();
        if (result.Status == HealthStatus.Healthy)
        {
            result.Source = "service";
            return result;
        }
        _logger.LogDebug("Service check failed: {Message}, trying next strategy", result.Message);

        // Last resort: Performance Counter
        result = await CheckPerfCounterAsync();
        if (result.Status == HealthStatus.Healthy)
        {
            result.Source = "perfcounter";
            return result;
        }

        // All strategies failed
        _logger.LogWarning("All availability check strategies failed for instance {Instance}", _instanceName);
        result.Source = "auto-failed";
        return result;
    }

    /// <summary>
    /// Combined strategy: HTTP + Service + PerfCounter must ALL pass
    /// </summary>
    private async Task<CheckResult> CheckCombinedAsync()
    {
        var sw = Stopwatch.StartNew();
        var failures = new List<string>();

        // Run all checks in parallel
        var httpTask = CheckHttpAsync();
        var serviceTask = CheckServiceAsync();
        var perfTask = CheckPerfCounterAsync();

        await Task.WhenAll(httpTask, serviceTask, perfTask);

        var httpResult = await httpTask;
        var serviceResult = await serviceTask;
        var perfResult = await perfTask;

        if (httpResult.Status != HealthStatus.Healthy)
            failures.Add($"HTTP: {httpResult.Message}");

        if (serviceResult.Status != HealthStatus.Healthy)
            failures.Add($"Service: {serviceResult.Message}");

        if (perfResult.Status != HealthStatus.Healthy)
            failures.Add($"PerfCounter: {perfResult.Message}");

        sw.Stop();

        if (failures.Count == 0)
        {
            return new CheckResult
            {
                Status = HealthStatus.Healthy,
                LatencyMs = sw.ElapsedMilliseconds,
                Source = "combined"
            };
        }

        return new CheckResult
        {
            Status = failures.Count == 3 ? HealthStatus.Unreachable : HealthStatus.Unhealthy,
            LatencyMs = sw.ElapsedMilliseconds,
            Message = string.Join("; ", failures),
            Source = "combined"
        };
    }

    /// <summary>
    /// HTTP endpoint check (OData/API metadata)
    /// </summary>
    private async Task<CheckResult> CheckHttpAsync()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var url = $"{_options.BCInstance.BaseUrl}{_options.BCInstance.HealthEndpoint}";
            var timeout = TimeSpan.FromSeconds(_options.BCInstance.HealthCheckTimeoutSeconds);
            
            using var cts = new CancellationTokenSource(timeout);
            using var response = await _httpClient.GetAsync(url, cts.Token);
            
            sw.Stop();

            if (response.IsSuccessStatusCode)
            {
                return new CheckResult
                {
                    Status = HealthStatus.Healthy,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Source = "http"
                };
            }

            return new CheckResult
            {
                Status = HealthStatus.Unhealthy,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"BC returned {response.StatusCode}",
                Source = "http"
            };
        }
        catch (TaskCanceledException)
        {
            return new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = "HTTP health check timed out",
                Source = "http"
            };
        }
        catch (HttpRequestException ex)
        {
            return new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"HTTP unreachable: {ex.Message}",
                Source = "http"
            };
        }
    }

    /// <summary>
    /// TCP port connectivity check
    /// </summary>
    private async Task<CheckResult> CheckTcpAsync()
    {
        var port = _options.BCInstance.TcpPort;
        if (!port.HasValue)
        {
            return new CheckResult
            {
                Status = HealthStatus.Unhealthy,
                Message = "TCP port not configured",
                Source = "tcp"
            };
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            var timeout = TimeSpan.FromSeconds(_options.BCInstance.HealthCheckTimeoutSeconds);
            
            using var cts = new CancellationTokenSource(timeout);
            await client.ConnectAsync("localhost", port.Value, cts.Token);
            
            sw.Stop();

            return new CheckResult
            {
                Status = HealthStatus.Healthy,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"Port {port.Value} is open",
                Source = "tcp"
            };
        }
        catch (OperationCanceledException)
        {
            return new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"TCP connection to port {port.Value} timed out",
                Source = "tcp"
            };
        }
        catch (SocketException ex)
        {
            return new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"TCP port {port.Value} unreachable: {ex.Message}",
                Source = "tcp"
            };
        }
    }

    /// <summary>
    /// Windows Service status check
    /// </summary>
    private async Task<CheckResult> CheckServiceAsync()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var serviceName = await GetServiceNameAsync();
            
            using var sc = new ServiceController(serviceName);
            var status = sc.Status;
            
            sw.Stop();

            if (status == ServiceControllerStatus.Running)
            {
                return new CheckResult
                {
                    Status = HealthStatus.Healthy,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Message = $"Service '{serviceName}' is running",
                    Source = "service"
                };
            }

            return new CheckResult
            {
                Status = HealthStatus.Unhealthy,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"Service '{serviceName}' status: {status}",
                Source = "service"
            };
        }
        catch (InvalidOperationException ex)
        {
            // Service not found (or not accessible)
            return new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"Service not found: {ex.Message}",
                Source = "service"
            };
        }
        catch (Exception ex)
        {
            return new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"Service check failed: {ex.Message}",
                Source = "service"
            };
        }
    }

    /// <summary>
    /// BC Performance Counter check - proves BC is actually processing
    /// </summary>
    private Task<CheckResult> CheckPerfCounterAsync()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Try instance-specific category first (most common pattern)
            var categoryName = $"{BCPerfCounterCategory}: {_instanceName}";
            string? instanceParameter = null;

            if (!PerformanceCounterCategory.Exists(categoryName))
            {
                // Fallback to generic category (older BC versions or different installation)
                categoryName = BCPerfCounterCategory;

                if (!PerformanceCounterCategory.Exists(categoryName))
                {
                    return Task.FromResult(new CheckResult
                    {
                        Status = HealthStatus.Unreachable,
                        LatencyMs = sw.ElapsedMilliseconds,
                        Message = $"Performance counter category not found. Tried: " +
                                  $"'{BCPerfCounterCategory}: {_instanceName}' and '{BCPerfCounterCategory}'",
                        Source = "perfcounter"
                    });
                }

                // For generic category, need to specify instance name as parameter
                instanceParameter = _instanceName;
            }

            // "# Active Sessions" counter proves BC service is functioning
            using var counter = new PerformanceCounter(
                categoryName,
                "# Active Sessions",
                instanceParameter ?? "",
                readOnly: true);

            var value = counter.NextValue();
            sw.Stop();

            // If we can read the counter, BC is running
            return Task.FromResult(new CheckResult
            {
                Status = HealthStatus.Healthy,
                LatencyMs = sw.ElapsedMilliseconds,
                Value = value,
                Message = $"Active sessions: {value}",
                Source = "perfcounter"
            });
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult(new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"Performance counter not available: {ex.Message}",
                Source = "perfcounter"
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new CheckResult
            {
                Status = HealthStatus.Unreachable,
                LatencyMs = sw.ElapsedMilliseconds,
                Message = $"Performance counter check failed: {ex.Message}",
                Source = "perfcounter"
            });
        }
    }

    /// <summary>
    /// The BC Windows service name: always MicrosoftDynamicsNavServer$&lt;instance&gt; (ServiceName is accepted with or
    /// without the prefix). No PowerShell discovery: it needed admin rights and was slow.
    /// </summary>
    public Task<string> GetServiceNameAsync() => Task.FromResult(_instance.Get().ServiceName);
}
