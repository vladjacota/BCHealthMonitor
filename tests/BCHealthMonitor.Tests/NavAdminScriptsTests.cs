using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services;

namespace BCHealthMonitor.Tests;

public class NavAdminScriptsTests
{
    private const string Instance = "NMD-DEV-TST";

    public static TheoryData<string> InstallationTypes => new() { "Standard", "LSUpdateService" };

    private static BCInstallationOptions Install(string type) => new()
    {
        Type = type,
        AdminToolPath = @"C:\BC\Service\NavAdminTool.ps1",
        GocModulePath = @"C:\Goc\GoCurrentServer.psd1"
    };

    [Theory]
    [MemberData(nameof(InstallationTypes))]
    public void Scripts_NeverContainConfigValues(string type)
    {
        var install = Install(type);
        var scripts = new[]
        {
            NavAdminScripts.GetSchedulerState(install),
            NavAdminScripts.SetSchedulerState(install),
            NavAdminScripts.DiscoverServiceName(install),
        };

        foreach (var script in scripts)
        {
            Assert.DoesNotContain(Instance, script.Text);
            Assert.DoesNotContain(@"C:\BC\Service", script.Text);
            Assert.DoesNotContain(@"C:\Goc", script.Text);
            Assert.Contains("$env:BCHM_Instance", script.Text);
        }
    }

    [Theory]
    [MemberData(nameof(InstallationTypes))]
    public void SetSchedulerState_PassesValueAsParameter(string type)
    {
        var script = NavAdminScripts.SetSchedulerState(Install(type));

        Assert.Contains("Set-NAVServerConfiguration", script.Text);
        Assert.Contains("$env:BCHM_Value", script.Text);
        // Regression: -ApplyTo All failed every time ("Setting EnableTaskScheduler does not support dynamic updating").
        Assert.Contains("-ApplyTo ConfigFile", script.Text);
        Assert.DoesNotContain("-ApplyTo All", script.Text);
    }

    [Fact]
    public void Parameters_CarryInstanceValueAndPaths()
    {
        var install = Install("Standard");

        var parameters = NavAdminScripts.Parameters(install, Instance, install.AdminToolPath, value: "false");

        Assert.Equal(Instance, parameters["Instance"]);
        Assert.Equal("false", parameters["Value"]);
        Assert.Equal(@"C:\BC\Service\NavAdminTool.ps1", parameters["AdminToolPath"]);
        Assert.Equal(@"C:\Goc\GoCurrentServer.psd1", parameters["GocModulePath"]);
    }

    [Fact]
    public void LSUpdateService_ImportsGocModuleOnlyWhenConfigured()
    {
        var script = NavAdminScripts.GetSchedulerState(Install("LSUpdateService"));

        Assert.Contains("if ($env:BCHM_GocModulePath)", script.Text);
        Assert.Contains("Get-GocInstalledPackage", script.Text);
    }

    [Fact]
    public void ResolveAdminToolPath_ExplicitPathWins()
    {
        var install = new BCInstallationOptions { AdminToolPath = @"D:\x\NavAdminTool.ps1", Version = "250" };

        var path = NavAdminScripts.ResolveAdminToolPath(install, out var detected);

        Assert.Equal(@"D:\x\NavAdminTool.ps1", path);
        Assert.Null(detected);
    }

    [Fact]
    public void ResolveAdminToolPath_UsesConfiguredVersion()
    {
        var path = NavAdminScripts.ResolveAdminToolPath(new BCInstallationOptions { Version = "250" }, out var detected);

        Assert.Equal(@"C:\Program Files\Microsoft Dynamics 365 Business Central\250\Service\NavAdminTool.ps1", path);
        Assert.Null(detected);
    }
}
