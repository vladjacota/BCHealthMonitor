using BCHealthMonitor.Configuration;
using BCHealthMonitor.Endpoints;

namespace BCHealthMonitor.Mcp;

/// <summary>MCP server on the existing Kestrel host at /mcp (Streamable HTTP, stateless), behind the API key.</summary>
public static class McpSetup
{
    public const string Path = "/mcp";

    public static void AddMcp(IServiceCollection services, McpOptions mcp)
    {
        if (!mcp.Enabled)
        {
            return;
        }

        var server = services.AddMcpServer(o => o.ServerInfo = new() { Name = "BCHealthMonitor", Version = typeof(McpSetup).Assembly.GetName().Version?.ToString() ?? "" })
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<NodeTools>();
        if (mcp.AllowControl)
        {
            server.WithTools<SchedulerControlTools>();
        }
    }

    public static void MapMcp(WebApplication app, McpOptions mcp)
    {
        if (!mcp.Enabled)
        {
            return;
        }

        // Every MCP call needs the API key (owner decision): log lines and configuration stay off the open network.
        app.MapMcp(Path).Add(endpoint =>
        {
            var next = endpoint.RequestDelegate!;
            endpoint.RequestDelegate = async http =>
            {
                if (ApiKeyFilter.Reject(http, "MCP tools") is { } rejected)
                {
                    await rejected.ExecuteAsync(http);
                    return;
                }
                await next(http);
            };
        });
    }
}
