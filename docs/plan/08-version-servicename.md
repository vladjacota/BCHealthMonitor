# 08 - Version detection + ServiceName normalization

**Status:** Todo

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
