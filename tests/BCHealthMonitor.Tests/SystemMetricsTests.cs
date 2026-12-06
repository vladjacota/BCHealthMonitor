using BCHealthMonitor.Services;

namespace BCHealthMonitor.Tests;

public class SystemMetricsTests
{
    [Fact]
    public void MachineMemory_IsTheMachines_NotTheMonitorsOwnWorkingSet()
    {
        // Step 10: without the "Available MBytes" counter, 1.1.0 estimated available memory as
        // total - this process's working set, i.e. a machine that looked almost empty.
        var memory = SystemMetricsService.ReadMachineMemory();

        Assert.NotNull(memory);
        var (availableMB, totalMB) = memory.Value;
        var gcTotalMB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        Assert.InRange(totalMB, gcTotalMB * 0.95, gcTotalMB * 1.05);       // physical memory of this machine
        Assert.InRange(availableMB, 1, totalMB - 1);
        var ownMB = Environment.WorkingSet / (1024 * 1024);
        Assert.True(totalMB - availableMB >= ownMB, "machine-wide used memory includes at least this process");
    }
}
