using BCHealthMonitor.Services.Scheduler;

namespace BCHealthMonitor.Tests.Scheduler;

public class NstConfigLocatorTests
{
    [Fact]
    public void ParseImagePath_LSUpdateService_ConfigArgument()
    {
        // Real value from NMD-DEV-TST (LS Update Service install)
        const string imagePath = "\"C:\\Program Files\\LS Retail\\Update Service\\Instances\\NMD-DEV-TST\\Service\\Microsoft.Dynamics.Nav.Server.exe\" $NMD-DEV-TST config \"C:\\Program Files\\LS Retail\\Update Service\\Instances\\NMD-DEV-TST\\Instances\\NMD-DEV-TST\\NMD-DEV-TST.config\"";

        var parsed = NstConfigLocator.ParseImagePath(imagePath);

        Assert.Equal(@"C:\Program Files\LS Retail\Update Service\Instances\NMD-DEV-TST\Service\Microsoft.Dynamics.Nav.Server.exe", parsed.ExePath);
        Assert.Equal(@"C:\Program Files\LS Retail\Update Service\Instances\NMD-DEV-TST\Instances\NMD-DEV-TST\NMD-DEV-TST.config", parsed.ConfigPath);
    }

    [Fact]
    public void ParseImagePath_Standard_SlashConfigArgument()
    {
        // Real value from BC280 (Standard install)
        const string imagePath = "\"C:\\Program Files\\Microsoft Dynamics 365 Business Central\\280\\Service\\Microsoft.Dynamics.Nav.Server.exe\" $BC280 /config \"C:\\Program Files\\Microsoft Dynamics 365 Business Central\\280\\Service\\Microsoft.Dynamics.Nav.Server.dll.config\"";

        var parsed = NstConfigLocator.ParseImagePath(imagePath);

        Assert.Equal(@"C:\Program Files\Microsoft Dynamics 365 Business Central\280\Service\Microsoft.Dynamics.Nav.Server.dll.config", parsed.ConfigPath);
    }

    [Fact]
    public void ParseImagePath_NoConfigArgument_ConfigPathIsNull()
    {
        var parsed = NstConfigLocator.ParseImagePath("\"C:\\BC\\Service\\Microsoft.Dynamics.Nav.Server.exe\" $BC");

        Assert.Equal(@"C:\BC\Service\Microsoft.Dynamics.Nav.Server.exe", parsed.ExePath);
        Assert.Null(parsed.ConfigPath);
    }

    [Theory]
    [InlineData("<configuration><appSettings file=\"CustomSettings.config\" /></configuration>", @"C:\Svc\CustomSettings.config")]
    [InlineData("<configuration><appSettings file=\"D:\\Cfg\\X.config\" /></configuration>", @"D:\Cfg\X.config")]
    [InlineData("<configuration><appSettings><add key=\"A\" value=\"1\" /></appSettings></configuration>", @"C:\Svc\Main.config")]
    public void ResolveSettingsFile_FollowsAppSettingsFileAttribute(string mainXml, string expected)
    {
        Assert.Equal(expected, NstConfigLocator.ResolveSettingsFile(@"C:\Svc\Main.config", mainXml));
    }

    [Theory]
    [InlineData("<appSettings><add key=\"EnableTaskScheduler\" value=\"true\" /></appSettings>", true)]
    [InlineData("<appSettings><add key=\"EnableTaskScheduler\" value=\"False\"/></appSettings>", false)]
    [InlineData("<appSettings><add key=\"Other\" value=\"true\" /></appSettings>", null)]
    [InlineData("<appSettings><add key=\"EnableTaskScheduler\" value=\"maybe\" /></appSettings>", null)]
    public void ReadEnableTaskScheduler(string settingsXml, bool? expected)
    {
        Assert.Equal(expected, NstConfigLocator.ReadEnableTaskScheduler(settingsXml));
    }

    [Theory]
    [InlineData("NMD-DEV-TST", "", "MicrosoftDynamicsNavServer$NMD-DEV-TST")]
    [InlineData("BC", "MicrosoftDynamicsNavServer$BC", "MicrosoftDynamicsNavServer$BC")]
    [InlineData("BC", "BC", "MicrosoftDynamicsNavServer$BC")]
    public void ServiceName_AddsPrefixWhenMissing(string instance, string configured, string expected)
    {
        Assert.Equal(expected, NstConfigLocator.ServiceName(instance, configured));
    }
}
