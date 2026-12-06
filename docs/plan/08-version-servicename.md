# 08 - Version detection + ServiceName normalization

**Status:** In review (branch `feature/version-servicename`)

## Problem
- `GetStandardAdminToolPath` (duplicated in two services) picks the **newest** version folder under
  `Program Files\Microsoft Dynamics 365 Business Central`, not the monitored instance's version. Seen live:
  "Auto-detected BC version: 280" for an unrelated instance; production log has a 27.0 admin tool vs 28.0
  instance mismatch error.
- `ServiceName` must currently include `MicrosoftDynamicsNavServer$`; the deployed config used just
  `NMD-AL-DEV` and could not find the service.

## Scope
- Read the instance's service `ImagePath` (registry or `Win32_Service.PathName`) and derive the Service folder,
  `NavAdminTool.ps1` location and version from it. Works for Standard and LS Update Service installs.
- Accept `ServiceName` with or without the prefix; default it from `Name`.

## Acceptance criteria
- Tests on parsed `PathName` samples (Standard x86/x64, LS Update Service, Docker/BcContainerHelper style).

## Result (2026-12-06)
- `BcInstanceInfo` (singleton, cached 5 min): service ImagePath from the registry (no admin, no PowerShell) ->
  service name, server exe, config file, BC version (exe file version), admin tool. Logged at startup and when it
  changes (e.g. after a BC upgrade). Used by availability checks, scheduler control and `/health/details`.
- Admin tool: `Installation:AdminToolPath`, else `NavAdminTool.ps1` next to the instance's own exe, else the
  `Installation:Version` folder; **never** the newest installed version. Missing -> the write fails with a clear
  message instead of guessing.
- `ServiceName` accepted with or without `MicrosoftDynamicsNavServer$`; empty -> derived from `Name`. The
  PowerShell discovery (admin-only, slow, and it read a property that does not exist) is removed, as are the unused
  `GetSchedulerState` / `DiscoverServiceName` scripts.
- `bc_version` on `/health/details` and the status page header.
- Tests: ImagePath shapes (Standard x64/x86, BcContainerHelper container, LS Update Service, unquoted), admin tool
  resolution, version parsing.
- Live: NMD-DEV-TST -> 27.0.44301.0; BC170 (Standard x86, 280 also installed) -> 17.0.16974.0 with its **own** 170
  admin tool; DEV-VLD with `ServiceName=DEV-VLD` (no prefix) -> service found, Healthy.
