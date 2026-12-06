namespace BCHealthMonitor.Tests;

/// <summary>
/// Tests that start the app in-process (WebApplicationFactory) must not run in parallel: Program.cs sets Serilog's
/// global bootstrap logger, which can be frozen only once at a time ("The logger is already frozen").
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WebHostCollection
{
    public const string Name = "WebHost";
}
