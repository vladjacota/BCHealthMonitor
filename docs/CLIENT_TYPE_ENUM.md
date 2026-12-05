# Active Session "Client Type" values

`[dbo].[Active Session].[Client Type]` is an `int` holding `Microsoft.Dynamics.Nav.Types.ClientType`.
Values below were read from `Microsoft.Dynamics.Nav.Types.dll` (BC 28 service tier) on 2026-12-04, and value 2
was confirmed live: an OData call to NMD-DEV-TST created a session with Client Type 2.

| Value | Platform name | Monitor bucket |
|------:|---------------|----------------|
| 0 | Rtc (Windows client) | Client |
| 1 | SharePoint | Client |
| 2 | WebServiceClient (SOAP, OData, API) | Web service |
| 3 | ClientService | Web service |
| 4 | Nas | Background |
| 5 | Background | Background |
| 6 | Management | Background |
| 7 | WebClient | Client |
| 8 | Unknown | Background |
| 9 | Tablet | Client |
| 10 | Phone | Client |
| 11 | Desktop | Client |
| 12 | Teams | Client |
| 13 | ChildSession | Background |
| other | (newer BC version) | Client, with a warning in the log |

The mapping lives in `src/BCHealthMonitor/Services/ClientTypeClassifier.cs` and is covered by
`tests/BCHealthMonitor.Tests/ClientTypeClassifierTests.cs`.

## Pitfall: two different enums

`Microsoft.Dynamics.Nav.Types.NavClientType` (the enum behind AL's `ClientType`) has a **different order**
(0 Current, 1 Default, 2 Windows, 3 Web, 4 SOAP, 5 OData, 6 NAS, 7 Background, ...). Versions up to 1.1.0 of this
monitor used a mix of the two, so OData/API calls (2) were counted as interactive users and web-client
sessions (7) as NAS.

## Multitenant note

In a multitenant deployment `[Active Session]` lives in each **tenant** database, while `[Server Instance]`
lives in the **application** database.

## Reproduce

```powershell
$a = [Reflection.Assembly]::LoadFile("C:\Program Files\Microsoft Dynamics 365 Business Central\280\Service\Microsoft.Dynamics.Nav.Types.dll")
try { $t = $a.GetTypes() } catch { $t = $_.Exception.InnerException.Types }
$e = $t | Where-Object { $_ -and $_.FullName -eq 'Microsoft.Dynamics.Nav.Types.ClientType' }
[Enum]::GetNames($e) | ForEach-Object { "{0,3} {1}" -f [int][Enum]::Parse($e, $_), $_ }
```
