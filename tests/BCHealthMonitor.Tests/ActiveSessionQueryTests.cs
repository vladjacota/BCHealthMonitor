using BCHealthMonitor.Services;

namespace BCHealthMonitor.Tests;

public class ActiveSessionQueryTests
{
    [Fact]
    public void CountSql_FiltersByInstanceNameAndComputer()
    {
        // Regression: the old query counted every row in [Active Session], i.e. all service tiers sharing the
        // database plus orphaned rows from deleted instances.
        var sql = ActiveSessionQuery.BuildCountSql(runningInstanceIdCount: null)!;

        Assert.Contains("WHERE [Server Instance Name] = @instance", sql);
        Assert.Contains("AND [Server Computer Name] = @computer", sql);
        Assert.Contains("GROUP BY [Client Type]", sql);
        Assert.DoesNotContain("[Server Instance ID] IN", sql);
    }

    [Fact]
    public void CountSql_WithRunningInstances_RestrictsToThoseIds()
    {
        var sql = ActiveSessionQuery.BuildCountSql(runningInstanceIdCount: 2)!;

        Assert.Contains("AND [Server Instance ID] IN (@id0, @id1)", sql);
    }

    [Fact]
    public void CountSql_InstanceListKnownButEmpty_ReturnsNull()
    {
        // The instance is not registered as running: no session can belong to it, skip the query.
        Assert.Null(ActiveSessionQuery.BuildCountSql(runningInstanceIdCount: 0));
    }

    [Fact]
    public void RunningInstancesSql_OnlyStartedInstancesOfThisNode()
    {
        var sql = ActiveSessionQuery.RunningInstanceIdsSql;

        Assert.Contains("FROM [dbo].[Server Instance]", sql);
        Assert.Contains("[Server Instance Name] = @instance", sql);
        Assert.Contains("[Server Computer Name] = @computer", sql);
        Assert.Contains("[Status] = 0", sql);
    }

    [Fact]
    public void InstanceListDatabase_SingleTenant_UsesConnectionStringAsIs()
    {
        var target = ActiveSessionQuery.ResolveInstanceListDatabase(tenantDatabases: [], applicationDatabase: "");

        Assert.Equal(InstanceListSource.SameDatabase, target.Source);
    }

    [Fact]
    public void InstanceListDatabase_MultitenantWithAppDb_UsesAppDb()
    {
        var target = ActiveSessionQuery.ResolveInstanceListDatabase(["NMD_T_MASTER"], "NMD_APP_DEV");

        Assert.Equal(InstanceListSource.ApplicationDatabase, target.Source);
        Assert.Equal("NMD_APP_DEV", target.Database);
    }

    [Fact]
    public void InstanceListDatabase_MultitenantWithoutAppDb_IsUnavailable()
    {
        // Tenant databases can hold a stale copy of [Server Instance]; never read the list from them.
        var target = ActiveSessionQuery.ResolveInstanceListDatabase(["NMD_T_MASTER"], "");

        Assert.Equal(InstanceListSource.Unavailable, target.Source);
    }

    [Theory]
    [InlineData("", "VLAD-LAPTOP", "VLAD-LAPTOP")]
    [InlineData("  ", "VLAD-LAPTOP", "VLAD-LAPTOP")]
    [InlineData("BCNODE01", "VLAD-LAPTOP", "BCNODE01")]
    public void ComputerName_DefaultsToMachineName(string configured, string machine, string expected)
    {
        Assert.Equal(expected, ActiveSessionQuery.ResolveComputerName(configured, machine));
    }

    [Fact]
    public void OtherRunningNodesSql_ExcludesThisComputer()
    {
        var sql = ActiveSessionQuery.OtherRunningNodesSql;

        Assert.Contains("[Server Computer Name] <> @computer", sql);
        Assert.Contains("[Status] = 0", sql);
    }
}
