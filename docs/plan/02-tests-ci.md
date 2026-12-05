# 02 - Tests, CI, CLAUDE.md

**Status:** In review (branch `feature/tests-ci`)

## Goal
A safety net before touching behaviour: every later step is checked by tests on every push.

## Evidence
- The repo has no tests. An older copy in `C:\Users\Vlad\Downloads\BCHealthMonitor\tests\BCHealthMonitor.Tests`
  has 3 files (BusinessHours, HealthResult, SessionCounts) targeting net8.0 / xUnit 2.

## Scope
- Restore those tests into `tests/BCHealthMonitor.Tests`, retarget to `net10.0-windows`, xUnit v3, add to the sln.
- GitHub Actions workflow on `windows-latest`: restore, build `-warnaserror`, test, upload test results.
- `CLAUDE.md` and this `docs/plan/` folder.

## Acceptance criteria
- `dotnet test -c Release` passes locally from the repo root.
- The workflow runs green on the PR.

## Not in scope
- New tests for known bugs - those come with their fix steps.
- Code signing (would remove the Defender ASR friction; revisit when there is a certificate).

## Notes from doing it
- .NET 10 SDK needs the Microsoft Testing Platform runner for xUnit v3 (`"test": {"runner": ...}` in
  `global.json`); VSTest packages (Test.Sdk, runner.visualstudio, coverlet.collector) were dropped.
- The test project sets `ValidateExecutableReferencesMatchSelfContained=false` because the app is self-contained.
- Two assertions referenced removed/obsolete `CheckResult` members (`ProtectAt`, `Threshold`); updated to `Warning`.
- Result: 20 tests pass; solution builds with `-warnaserror`.
