using BCHealthMonitor.Services;

namespace BCHealthMonitor.Tests;

public class ClientTypeClassifierTests
{
    // Ordinals of Microsoft.Dynamics.Nav.Types.ClientType (read from the BC 28 platform DLL),
    // which is what [Active Session].[Client Type] stores.
    [Theory]
    [InlineData(0, SessionCategory.Client)]      // Rtc (Windows client)
    [InlineData(1, SessionCategory.Client)]      // SharePoint
    [InlineData(2, SessionCategory.WebService)]  // WebServiceClient (SOAP/OData/API) - verified live on NMD-DEV-TST
    [InlineData(3, SessionCategory.WebService)]  // ClientService
    [InlineData(4, SessionCategory.Background)]  // Nas
    [InlineData(5, SessionCategory.Background)]  // Background
    [InlineData(6, SessionCategory.Background)]  // Management
    [InlineData(7, SessionCategory.Client)]      // WebClient
    [InlineData(8, SessionCategory.Background)]  // Unknown
    [InlineData(9, SessionCategory.Client)]      // Tablet
    [InlineData(10, SessionCategory.Client)]     // Phone
    [InlineData(11, SessionCategory.Client)]     // Desktop
    [InlineData(12, SessionCategory.Client)]     // Teams
    [InlineData(13, SessionCategory.Background)] // ChildSession
    public void Classify_KnownOrdinal_ReturnsCategory(int clientType, SessionCategory expected)
    {
        Assert.Equal(expected, ClientTypeClassifier.Classify(clientType));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(14)]
    [InlineData(99)]
    public void Classify_UnrecognisedOrdinal_CountsAsClientForSafety(int clientType)
    {
        Assert.Equal(SessionCategory.Client, ClientTypeClassifier.Classify(clientType));
        Assert.False(ClientTypeClassifier.IsKnown(clientType));
    }

    [Fact]
    public void Classify_WebServiceIsNotClient_RegressionForOldMapping()
    {
        // The old mapping treated 2 as "Web client" and 7 as "NAS".
        Assert.Equal(SessionCategory.WebService, ClientTypeClassifier.Classify(2));
        Assert.Equal(SessionCategory.Client, ClientTypeClassifier.Classify(7));
    }
}
