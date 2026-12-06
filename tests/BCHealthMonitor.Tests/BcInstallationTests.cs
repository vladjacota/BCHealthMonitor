using BCHealthMonitor.Configuration;
using BCHealthMonitor.Services.Scheduler;

namespace BCHealthMonitor.Tests;

public class BcInstallationTests
{
    [Theory]
    // Standard x86 (BC 17-26 on this laptop)
    [InlineData(@"""C:\Program Files (x86)\Microsoft Dynamics 365 Business Central\170\Service\Microsoft.Dynamics.Nav.Server.exe"" $BC170 /config ""C:\Program Files (x86)\Microsoft Dynamics 365 Business Central\170\Service\Microsoft.Dynamics.Nav.Server.exe.config""",
        @"C:\Program Files (x86)\Microsoft Dynamics 365 Business Central\170\Service")]
    // BcContainerHelper / Docker image
    [InlineData(@"""C:\Program Files\Microsoft Dynamics NAV\260\Service\Microsoft.Dynamics.Nav.Server.exe"" $BC /config ""C:\Program Files\Microsoft Dynamics NAV\260\Service\Microsoft.Dynamics.Nav.Server.dll.config""",
        @"C:\Program Files\Microsoft Dynamics NAV\260\Service")]
    // LS Update Service
    [InlineData(@"""C:\Program Files\LS Retail\Update Service\Instances\DEV-VLD\Service\Microsoft.Dynamics.Nav.Server.exe"" $DEV-VLD config ""C:\Program Files\LS Retail\Update Service\Instances\DEV-VLD\Instances\DEV-VLD\DEV-VLD.config""",
        @"C:\Program Files\LS Retail\Update Service\Instances\DEV-VLD\Service")]
    // Unquoted exe path without spaces
    [InlineData(@"C:\BC\Service\Microsoft.Dynamics.Nav.Server.exe $BC",
        @"C:\BC\Service")]
    public void ServiceFolder_FromImagePath(string imagePath, string expectedFolder)
    {
        var parsed = NstConfigLocator.ParseImagePath(imagePath);

        Assert.Equal(expectedFolder, Path.GetDirectoryName(parsed.ExePath));
    }

    private const string OwnFolder = @"C:\Program Files\Microsoft Dynamics 365 Business Central\270\Service";
    private static readonly string OwnExe = Path.Combine(OwnFolder, "Microsoft.Dynamics.Nav.Server.exe");

    [Fact]
    public void AdminTool_ExplicitPathWins()
    {
        var install = new BCInstallationOptions { AdminToolPath = @"D:\x\NavAdminTool.ps1" };

        var result = NstConfigLocator.ResolveAdminToolPath(install, OwnExe, _ => true);

        Assert.Equal(@"D:\x\NavAdminTool.ps1", result.Path);
    }

    [Fact]
    public void AdminTool_DefaultsToTheInstancesOwnFolder_NotTheNewestInstalled()
    {
        // Regression: 1.1.0 took the newest version folder (280) for a 270 instance -> version mismatch errors.
        var result = NstConfigLocator.ResolveAdminToolPath(new BCInstallationOptions(), OwnExe, _ => true);

        Assert.Equal(Path.Combine(OwnFolder, "NavAdminTool.ps1"), result.Path);
        Assert.Contains("instance", result.Source);
    }

    [Fact]
    public void AdminTool_ConfiguredVersionUsedWhenNotNextToExe()
    {
        var install = new BCInstallationOptions { Version = "250" };
        var expected = @"C:\Program Files\Microsoft Dynamics 365 Business Central\250\Service\NavAdminTool.ps1";

        var result = NstConfigLocator.ResolveAdminToolPath(install, OwnExe, p => p == expected);

        Assert.Equal(expected, result.Path);
    }

    [Fact]
    public void AdminTool_NotFound_IsNullWithReason_NeverGuessed()
    {
        var result = NstConfigLocator.ResolveAdminToolPath(new BCInstallationOptions(), OwnExe, _ => false);

        Assert.Null(result.Path);
        Assert.Contains("AdminToolPath", result.Source);
    }

    [Theory]
    [InlineData("28.0.46665.0", "28.0.46665.0", 28)]
    [InlineData("14.0.29530.0", "14.0.29530.0", 14)]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    [InlineData("garbage", null, null)]
    public void Version_ParsedFromFileVersion(string? fileVersion, string? expected, int? major)
    {
        var version = NstConfigLocator.ParseVersion(fileVersion);

        Assert.Equal(expected, version?.ToString());
        Assert.Equal(major, version?.Major);
    }
}
