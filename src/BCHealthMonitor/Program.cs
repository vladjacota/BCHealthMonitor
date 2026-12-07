using System.Net;
using BCHealthMonitor.Configuration;
using BCHealthMonitor.Endpoints;
using BCHealthMonitor.Services;
using BCHealthMonitor.Services.Probing;
using BCHealthMonitor.Services.Scheduler;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;

// Configure Serilog early for startup logging
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
    .MinimumLevel.Override("ModelContextProtocol", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting BC Health Monitor");

    // /metrics: our bc_health meter (1.1.0 names) plus basic process metrics, before anything creates a metric
    MetricsExport.StartPrometheusBridge();

    // appsettings.json next to the exe/DLL, wherever it is started from. The default (current directory) silently
    // ignored the file when the DLL was run from the repo root ("dotnet src\...\BCHealthMonitor.dll"); as a Windows
    // service the content root already is the exe's folder. An explicit --contentRoot (tests) still wins.
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = args.Any(a => a.StartsWith("--contentRoot", StringComparison.OrdinalIgnoreCase)) ? null : AppContext.BaseDirectory
    });

    // Configure as Windows Service
    builder.Host.UseWindowsService(options =>
    {
        options.ServiceName = "BCHealthMonitor";
    });

    // Configure Serilog from appsettings
    builder.Host.UseSerilog((context, services, configuration) =>
    {
        var loggingOptions = context.Configuration
            .GetSection("Logging")
            .Get<LoggingOptions>() ?? new LoggingOptions();

        // Read minimum level from appsettings.json Serilog section, default to Information
        var serilogSection = context.Configuration.GetSection("Serilog:MinimumLevel:Default");
        var minLevel = Enum.TryParse<LogEventLevel>(serilogSection.Value, ignoreCase: true, out var level)
            ? level
            : LogEventLevel.Information;

        configuration
            .MinimumLevel.Is(minLevel)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            // IHttpClientFactory logs every request (and failures with full stack traces) under System.Net.Http.*
            .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
            // The MCP SDK logs three lines per tool call at Information: an agent polling would bury the real log
            .MinimumLevel.Override("ModelContextProtocol", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("MachineName", Environment.MachineName)
            .WriteTo.Console()
            // Last warnings and errors in memory, for the MCP tool get_recent_problems
            .WriteTo.Sink(RecentProblems.Instance, LogEventLevel.Warning);

        if (loggingOptions.EventLog)
        {
            try
            {
                configuration.WriteTo.EventLog(
                    "BCHealthMonitor",
                    manageEventSource: false, // Don't try to create source, must exist
                    restrictedToMinimumLevel: LogEventLevel.Information);
            }
            catch (Exception ex)
            {
                // EventLog requires admin to create source - skip if not available
                Console.WriteLine($"Warning: Could not configure EventLog sink: {ex.Message}");
            }
        }

        if (!string.IsNullOrEmpty(loggingOptions.FilePath))
        {
            var logPath = Path.Combine(loggingOptions.FilePath, "bchealthmonitor-.log");
            configuration.WriteTo.File(
                logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30);
        }

        // Optional OTLP log export (Telemetry:OtlpEndpoint); same content as the log file
        var telemetry = context.Configuration.GetSection("Telemetry").Get<TelemetryOptions>() ?? new TelemetryOptions();
        if (telemetry.OtlpEnabled && telemetry.ExportLogs)
        {
            var instance = context.Configuration["BCInstance:Name"] ?? "";
            configuration.WriteTo.OpenTelemetry(otlp =>
            {
                otlp.Protocol = telemetry.IsHttpProtobuf
                    ? Serilog.Sinks.OpenTelemetry.OtlpProtocol.HttpProtobuf
                    : Serilog.Sinks.OpenTelemetry.OtlpProtocol.Grpc;
                otlp.Endpoint = telemetry.IsHttpProtobuf ? telemetry.OtlpEndpoint.TrimEnd('/') + "/v1/logs" : telemetry.OtlpEndpoint;
                otlp.Headers = telemetry.HeaderDictionary();
                otlp.ResourceAttributes = new Dictionary<string, object>
                {
                    ["service.name"] = "BCHealthMonitor",
                    ["service.instance.id"] = Environment.MachineName,
                    ["host.name"] = Environment.MachineName,
                    ["bc.instance"] = instance
                };
            },
            // Only Telemetry:* counts, as for the metrics: machine-level OTEL_EXPORTER_OTLP_* variables must not send
            // the logs to a different collector than the metrics and the startup message say.
            ignoreEnvironment: true);
        }
    });

    // Bind configuration
    builder.Services.Configure<HealthMonitorOptions>(builder.Configuration);

    // Optional MCP server at /mcp (Mcp:Enabled), behind Server:ApiKey
    var mcpOptions = builder.Configuration.GetSection("Mcp").Get<McpOptions>() ?? new McpOptions();
    BCHealthMonitor.Mcp.McpSetup.AddMcp(builder.Services, mcpOptions);

    // Optional OTLP metric export (Telemetry:OtlpEndpoint)
    MetricsExport.AddOtlp(builder.Services,
        builder.Configuration.GetSection("Telemetry").Get<TelemetryOptions>() ?? new TelemetryOptions(),
        builder.Configuration["BCInstance:Name"] ?? "");

    // Get server port from configuration
    var serverOptions = builder.Configuration.GetSection("Server").Get<ServerOptions>() ?? new ServerOptions();

    // Configure Kestrel
    builder.WebHost.ConfigureKestrel(options =>
    {
        switch (serverOptions.BindAddress.Trim().ToLowerInvariant())
        {
            case "" or "*" or "any":
                options.Listen(IPAddress.Any, serverOptions.Port);
                break;
            case "localhost":
                options.ListenLocalhost(serverOptions.Port);
                break;
            default:
                options.Listen(IPAddress.Parse(serverOptions.BindAddress.Trim()), serverOptions.Port);
                break;
        }
    });

    // Add services
    
    // Probe clients: timeouts come from the probe's own cancellation (fast 1 s, deep 5 s); no redirects.
    static SocketsHttpHandler ProbeHandler(IServiceProvider sp, bool authenticated)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        if (authenticated)
        {
            handler.Credentials = System.Net.CredentialCache.DefaultCredentials; // the monitor's Windows account
        }
        if (sp.GetRequiredService<IOptions<HealthMonitorOptions>>().Value.BCInstance.Probes.AcceptAnyServerCertificate)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }
        return handler;
    }
    builder.Services.AddHttpClient(BcProbe.AnonymousClient, client => client.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(sp => ProbeHandler(sp, authenticated: false));
    builder.Services.AddHttpClient(BcProbe.AuthenticatedClient, client => client.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(sp => ProbeHandler(sp, authenticated: true));

    // Register services
    builder.Services.AddSingleton<IPowerShellRunner, PowerShellRunner>();
    builder.Services.AddSingleton<IHealthSnapshotStore, HealthSnapshotStore>();
    builder.Services.AddSingleton<IBcProbe, BcProbe>();
    builder.Services.AddSingleton<IBcInstanceInfo, BcInstanceInfo>();
    builder.Services.AddSingleton<SystemMetricsService>();
    builder.Services.AddSingleton<ISystemMetricsService>(sp => sp.GetRequiredService<SystemMetricsService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<SystemMetricsService>());
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<IDrainState, DrainState>();
    builder.Services.AddSingleton<RejectedKeyLog>();
    builder.Services.AddSingleton<ISchedulerStateStore, SchedulerStateStore>();
    builder.Services.AddSingleton<IBcServiceControl, BcServiceControl>();
    builder.Services.AddSingleton<RestartExecutor>();
    builder.Services.AddSingleton<SchedulerLoopStatus>();
    builder.Services.AddSingleton<ISchedulerControlService, SchedulerControlService>();
    builder.Services.AddSingleton<IStartupStateService, StartupStateService>();
    builder.Services.AddScoped<ISessionDataService, SessionDataService>();
    builder.Services.AddSingleton<IHealthCheckService, HealthCheckService>();

    // Background probes (health endpoints answer from their results) and automatic scheduler control
    builder.Services.AddHostedService<HealthProbeEngine>();
    builder.Services.AddHostedService<SchedulerBackgroundService>();

    // Build app
    var app = builder.Build();

    // Log startup info
    var options = app.Services.GetRequiredService<IOptions<HealthMonitorOptions>>().Value;
    Log.Information("BC Health Monitor starting on port {Port}", options.Server.Port);
    Log.Information("BC Instance: {Instance}", options.BCInstance.Name);
    _ = app.Services.GetRequiredService<IBcInstanceInfo>().Get(); // logs service, BC version, server exe, admin tool
    if (options.BCInstance.Strategy != HealthCheckStrategy.Auto || options.BCInstance.TcpPort != null)
    {
        Log.Warning("BCInstance:Strategy and BCInstance:TcpPort have no effect since 1.2.0 (fixed probe tiers, see docs/HEALTH_PROBES.md)");
    }
    if (options.Telemetry.OtlpEnabled)
    {
        // Headers may carry credentials: not logged.
        Log.Information("OTLP export to {Endpoint} ({Protocol}): metrics every {Interval}s, logs {Logs}",
            options.Telemetry.OtlpEndpoint, options.Telemetry.IsHttpProtobuf ? "http/protobuf" : "grpc",
            options.Telemetry.ExportIntervalSeconds, options.Telemetry.ExportLogs ? "on" : "off");
    }
    if (string.IsNullOrEmpty(options.Server.ApiKey))
    {
        Log.Warning("Server:ApiKey is not set: scheduler control endpoints (POST/DELETE /scheduler/...) are disabled");
    }
    // Startup completes when the first fast and deep probe results exist (HealthProbeEngine), not after a fixed delay.

    // Map endpoints
    app.MapHealthEndpoints();
    app.MapSchedulerEndpoints();
    app.MapMetricsEndpoints();
    app.MapStatusEndpoints();
    BCHealthMonitor.Mcp.McpSetup.MapMcp(app, mcpOptions);
    if (mcpOptions.Enabled)
    {
        Log.Information("MCP server at {Path} ({Tools}){KeyWarning}", BCHealthMonitor.Mcp.McpSetup.Path,
            mcpOptions.AllowControl ? "read-only and scheduler control tools" : "read-only tools",
            string.IsNullOrEmpty(options.Server.ApiKey) ? ": Server:ApiKey is not set, so every MCP call is refused" : "");
    }

    // Root redirect to status page
    app.MapGet("/", () => Results.Redirect("/status"));

    // First real request must not pay for cold code (status page target, docs/STATUS_PAGE.md)
    WarmUp.Register(app);

    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException) // HostAbortedException: test host / EF tooling stop
{
    Log.Fatal(ex, "Application terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

return 0;
