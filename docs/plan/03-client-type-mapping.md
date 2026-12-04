# 03 - Fix Active Session "Client Type" mapping

**Status:** In progress - blocked on live check (branch `feature/client-type-mapping`)

> 2026-12-04: DEV-VLD and LSCentral28-2 both reject sessions with "Your program license has expired",
> so the live confirmation needs an instance with a valid license first.

## Problem
`SessionDataService.QueryTenantDatabaseAsync` maps `[Client Type]` ordinals with a made-up enum
(0=Windows, 2=Web, 3=SOAP, 4=OData, ...), also documented in `docs/CLIENT_TYPE_ENUM.md`. The real BC option
order (table "Active Session", field "Client Type") is:

| Ordinal | Value | Bucket |
|--|--|--|
| 0 | Windows Client | client |
| 1 | SharePoint Client | client |
| 2 | Web Service | web service |
| 3 | Client Service | web service |
| 4 | NAS | background |
| 5 | Background | background |
| 6 | Management Client | background |
| 7 | Web Client | client |
| 8 | Unknown | background (log) |
| 9 | Tablet | client |
| 10 | Phone | client |
| 11 | Desktop | client |
| 12 | Teams | client |
| 13 | Child Session | background |

So today web-client sessions (7) are counted as background/NAS and web-service sessions (2) as client sessions.
Client-session protection and the web-service threshold therefore react to the wrong numbers.

## Scope
1. **Confirm on a live instance first** (DEV-VLD): open a web client and call an OData endpoint, then
   `SELECT [Client Type], COUNT(*) FROM [dbo].[Active Session] GROUP BY [Client Type]`. Record the result in the PR.
2. Move the mapping into a pure, testable function (e.g. `ClientTypeClassifier.Classify(int)`), table-driven tests
   for every ordinal.
3. Replace `docs/CLIENT_TYPE_ENUM.md` with the verified table.

## Acceptance criteria
- Tests cover all 14 ordinals plus an unknown value.
- With one web client open on DEV-VLD, `/status` shows 1 client session (not background).
