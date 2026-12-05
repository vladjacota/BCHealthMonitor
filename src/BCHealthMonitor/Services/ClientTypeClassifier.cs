namespace BCHealthMonitor.Services;

public enum SessionCategory
{
    Client,
    WebService,
    Background
}

/// <summary>
/// Maps [Active Session].[Client Type] ordinals to the three buckets the monitor reports.
/// The column stores Microsoft.Dynamics.Nav.Types.ClientType (verified against the BC 28 platform DLL).
/// Do not confuse it with NavClientType (the AL-facing enum), which has a different order.
/// </summary>
public static class ClientTypeClassifier
{
    private static readonly SessionCategory[] ByOrdinal =
    [
        SessionCategory.Client,     // 0  Rtc (Windows client)
        SessionCategory.Client,     // 1  SharePoint
        SessionCategory.WebService, // 2  WebServiceClient (SOAP, OData, API)
        SessionCategory.WebService, // 3  ClientService
        SessionCategory.Background, // 4  Nas
        SessionCategory.Background, // 5  Background
        SessionCategory.Background, // 6  Management
        SessionCategory.Client,     // 7  WebClient
        SessionCategory.Background, // 8  Unknown
        SessionCategory.Client,     // 9  Tablet
        SessionCategory.Client,     // 10 Phone
        SessionCategory.Client,     // 11 Desktop
        SessionCategory.Client,     // 12 Teams
        SessionCategory.Background, // 13 ChildSession
    ];

    public static bool IsKnown(int clientType) => clientType >= 0 && clientType < ByOrdinal.Length;

    /// <summary>
    /// Unrecognised values (a newer BC version) count as Client so client-session protection errs on the safe side.
    /// </summary>
    public static SessionCategory Classify(int clientType) =>
        IsKnown(clientType) ? ByOrdinal[clientType] : SessionCategory.Client;
}
