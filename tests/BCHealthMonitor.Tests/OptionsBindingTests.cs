using BCHealthMonitor.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Tests;

public class OptionsBindingTests
{
    private static HealthMonitorOptions Bind(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var provider = new ServiceCollection().AddHealthMonitorOptions(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthMonitorOptions>>().Value;
    }

    [Fact]
    public void ConfiguredBusinessDays_ReplaceTheDefault_NotAppendedToIt()
    {
        // The binder appends to a list that already has values: Mon-Fri in appsettings came out as
        // Mon..Sat,Mon..Fri, so Saturday counted as a business day.
        var options = Bind(new()
        {
            ["BCInstance:SchedulerControl:BusinessHours:Days:0"] = "Mon",
            ["BCInstance:SchedulerControl:BusinessHours:Days:1"] = "Tue",
            ["BCInstance:SchedulerControl:BusinessHours:Days:2"] = "Wed",
            ["BCInstance:SchedulerControl:BusinessHours:Days:3"] = "Thu",
            ["BCInstance:SchedulerControl:BusinessHours:Days:4"] = "Fri",
        });

        Assert.Equal(["Mon", "Tue", "Wed", "Thu", "Fri"], options.BCInstance.SchedulerControl.BusinessHours.Days);
    }

    [Fact]
    public void NoBusinessDaysConfigured_KeepsTheDefault()
    {
        var options = Bind(new() { ["BCInstance:Name"] = "BC" });

        Assert.Equal(["Mon", "Tue", "Wed", "Thu", "Fri", "Sat"], options.BCInstance.SchedulerControl.BusinessHours.Days);
    }

    [Fact]
    public void ExplicitEmptyBusinessDays_MeanNoBusinessDays()
    {
        // "Days": [] is a configured list too: no business day, so scheduler control never turns the scheduler off.
        var json = """{ "BCInstance": { "SchedulerControl": { "BusinessHours": { "Days": [] } } } }""";
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
        using var provider = new ServiceCollection().AddHealthMonitorOptions(configuration).BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<HealthMonitorOptions>>().Value;

        Assert.Empty(options.BCInstance.SchedulerControl.BusinessHours.Days);
    }
}
