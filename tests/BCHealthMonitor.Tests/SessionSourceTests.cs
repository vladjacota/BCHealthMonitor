using BCHealthMonitor.Models;
using BCHealthMonitor.Services;

namespace BCHealthMonitor.Tests;

public class SessionSourceTests
{
    // Real counter sets on the dev laptop (BC 27, 2026-12-07): only "Microsoft Dynamics NAV", instances in lower case.
    private static readonly Dictionary<string, string[]> Bc27 = new()
    {
        ["Microsoft Dynamics NAV"] = ["nmd-dev-tst", "dev-vld", "lscentral28-2", "nmd-cal"]
    };

    private static (string Category, string Instance)? Find(Dictionary<string, string[]> sets, string instance) =>
        SessionDataService.FindPerfCounter(sets.ContainsKey, c => sets[c], instance);

    [Fact]
    public void PerfCounter_Bc27_UsesTheNavCategory_InstanceMatchedIgnoringCase()
    {
        Assert.Equal(("Microsoft Dynamics NAV", "nmd-dev-tst"), Find(Bc27, "NMD-DEV-TST"));
    }

    [Fact]
    public void PerfCounter_InstanceNotRunning_NotFound()
    {
        Assert.Null(Find(Bc27, "BC170"));
    }

    [Fact]
    public void PerfCounter_InstanceSpecificCategory_StillPreferred()
    {
        var sets = new Dictionary<string, string[]>
        {
            ["Microsoft Dynamics 365 Business Central: BC"] = [""],
            ["Microsoft Dynamics NAV"] = ["bc"]
        };
        Assert.Equal(("Microsoft Dynamics 365 Business Central: BC", ""), Find(sets, "BC"));
    }

    [Fact]
    public void AllSourcesFailed_SaysWhyForEachSource()
    {
        var counts = SessionDataService.AllFailed(
            SessionCounts.Empty("sql", "No SQL connection string configured"),
            SessionCounts.Empty("api", "API returned NotFound"),
            SessionCounts.Empty("perfcounter", "Performance counter for instance 'X' not found"));

        Assert.False(counts.IsValid);
        Assert.Equal("No session source: SQL: No SQL connection string configured; BC API: API returned NotFound; " +
                     "performance counter: Performance counter for instance 'X' not found", counts.ErrorMessage);
    }
}
