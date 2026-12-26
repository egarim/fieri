# Verification matrix

Which platform and architecture combinations have really run restore, build and test of `Fieri.slnx`. A row's status moves to **Native** only when `scripts/verify.sh` or `scripts/verify.ps1` exited 0 on that platform and architecture, with the SDK, commit and test count it reported. A row that has not been run, or whose run has not been confirmed, is **Unverified**; cross-compiling for a target does not verify it.

| Platform | Architecture | Status (`Native` or `Unverified`) | Result | SDK | Commit | Tests | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Windows | x64 | Unverified | Not run | | | | Not yet run. |
| Windows | ARM64 | Unverified | Not run | | | | Not yet run. |
| Linux | x64 | Unverified | Not run | | | | Not yet run. |
| Linux | ARM64 | Unverified | Not confirmed | | | | Not confirmed. A run on this platform was reported during T-FIE-05 but has not been confirmed, so no native result is claimed. T-FIE-67 recorded a passing `scripts/verify.sh` run on Linux aarch64 (see "Rows generated from verify reports" below); this row stays Unverified until that run is independently confirmed. |
| macOS | x64 | Unverified | Not run | | | | Not yet run. |
| macOS | ARM64 | Unverified | Not run | | | | Not yet run. |

## Worker process-tree tests (T-FIE-23)

The T-FIE-23 per-call timeout and process-tree tests in `WorkerProcessLimitTests` ran natively on Linux (aarch64, .NET SDK 10.0.404) and passed. They start real workers through `/bin/sh` and `setsid` and read `/proc/<pid>/stat`, so only Linux is exercised. Windows and macOS are unverified for this change: there is no Windows or macOS process-tree implementation. Since T-FIE-64 the platform-specific tests are `[LinuxFact]` and are reported there as skipped-not-applicable, not as passed (see below). This paragraph records the T-FIE-23 change only; the full-solution rows above stay Unverified until a complete `scripts/verify.sh` run is recorded for them.

## macOS Seatbelt worker sandbox (T-FIE-59)

`WorkerIsolation=seatbelt` (`docs/MACOS-WORKER-SANDBOX.md`) is unverified. Its tests ran on Linux only, where the live Seatbelt tests in `SeatbeltEscapeTests` assert nothing (since T-FIE-64 they are `[MacFact]` and reported as skipped-not-applicable there); no macOS run is recorded, and the mode stays unverified until an independent review. This paragraph changes no row above.

## Windows AppContainer worker mode (T-FIE-72, T-FIE-73, T-FIE-74)

`WorkerIsolation=appcontainer` (`docs/WINDOWS-WORKER-SANDBOX.md`) is opt-in, unreviewed and bound by R-SEC1. Its escape tests in `AppContainerEscapeTests` (`WriteOutsideRootIsDenied`, `UserProfileReadIsDenied`, `LoopbackTcpIsDenied`, `CleanupRemovesResourcesWithControls`) are `[WindowsFact]` and **have not run on Windows**: they ran on Linux only, where they are reported as skipped-not-applicable, so their Windows result is unverified. The cross-OS control `FakeIsolationIgnoringEscapeIsCaught` ran and passed on Linux. Recorded run (T-FIE-73, Linux aarch64, .NET SDK 10.0.116; not a full `scripts/verify.sh` run, so no row above changes): `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~AppContainerEscape` Passed 1, Failed 0, Skipped 4, Total 5; `dotnet test Fieri.slnx -c Release` Passed 744, Failed 0, Skipped 15, Total 759.

| Test class | Attribute | Linux | macOS | Windows |
| --- | --- | --- | --- | --- |
| `AppContainerEscapeTests` | `[WindowsFact]`, 6 | skipped-not-applicable | skipped-not-applicable | run (no recorded run) |
| `AppContainerEscapeTests` | `[Fact]`, 1 | run | run | run |

Windows runs of this mode (they change no row above, and none is evidence of isolation; the mode stays unreviewed):

- A Windows run on 2026-12-15 passed 12 of 16. That run is reported in the T-FIE-74 task. It was not made by T-FIE-74 and is not recorded in this repository, so its host, SDK, commit and the names of the four tests that did not pass are not known here. The task gives as its cause escape-test controls that failed without saying why, because the worker's stderr was discarded. The run is not evidence of isolation: the mode stays unreviewed.
- T-FIE-74 status: not run on Windows yet. The stderr capture and the probe changes ran on a Linux host only, where the Windows-only tests are skipped, not applicable. T-FIE-74 keeps the worker's last 8 KiB of stderr and its exit code, and adds
  `Failed_Control_Reports_ExitCode_And_Stderr` and `Probe_Needs_Only_Granted_Root` (`[WindowsFact]`) to
  `AppContainerEscapeTests` and `Keeps_Last_8KiB_Of_Stderr` and `Windows_Run_And_Fix_Status_Recorded` (`[Fact]`)
  to `AppContainerWorkerIsolationTests`.

## Platform-specific tests: skipped-not-applicable off their OS (T-FIE-64)

From T-FIE-64 on, a test that only means something on one OS carries `[LinuxFact]`, `[UnixFact]` (Linux, macOS, FreeBSD), `[WindowsFact]` or `[MacFact]` (`tests/Fieri.Tests/PlatformFacts.cs`). On any other OS it is **skipped-not-applicable**. It is reported as skipped with a reason that names the OS it needs. That is neither a pass nor a fail, and it says nothing about that OS. When a row above is filled in, the skipped count in its test summary includes these tests. A skipped-not-applicable test is not a gap in that row's result. A test that **fails** on its own OS is a failure. Tests in these files that assert on every OS are in the `*AnyOsTests` sibling classes and must pass on every row.

The eight files covered so far (step 1; details and skip reasons in `docs/HANDOVER-OS-TESTS-1.md`). "run" means the test runs and must pass. "skipped-not-applicable" means it is reported as skipped, not as pass or fail:

| Test class | Attribute | Linux | macOS | Windows |
| --- | --- | --- | --- | --- |
| `BwrapEscapeTests` | `[LinuxFact]` (`[LinuxBwrapFact]`), 5 | run | skipped-not-applicable | skipped-not-applicable |
| `BwrapEscapeTests` | `[UnixFact]`, 1 | run | run | skipped-not-applicable |
| `BwrapWorkerIsolationTests` | `[UnixFact]`, 5 | run | run | skipped-not-applicable |
| `BwrapWorkerIsolationTests` | `[LinuxFact]` (`[BwrapSandboxFact]`), 3 | run where bwrap can create a sandbox, otherwise skipped with the probe's reason | skipped-not-applicable | skipped-not-applicable |
| `JobObjectWorkerLimitsTests` | `[WindowsFact]`, 5 | skipped-not-applicable | skipped-not-applicable | run |
| `JobObjectWorkerLimitsTests` | `[UnixFact]`, 1 | run | run | skipped-not-applicable |
| `SeatbeltEscapeTests` | `[MacFact]`, 3 | skipped-not-applicable | run | skipped-not-applicable |
| `SeatbeltEscapeTests` | `[UnixFact]`, 1 | run | run | skipped-not-applicable |
| `ScriptSkillEscapeTests` | `[LinuxFact]` (`[LinuxBwrapFact]`), 10 | run | skipped-not-applicable | skipped-not-applicable |
| `ScriptSkillEscapeTests` | `[UnixFact]`, 5 | run | run | skipped-not-applicable |
| `ScriptSkillExecutionTests` | `[UnixFact]`, 9 | run | run | skipped-not-applicable |
| `WorkerProcessLimitTests` | `[LinuxFact]`, 4 | run | skipped-not-applicable | skipped-not-applicable |
| `WorkerProcessTimeoutTests` | `[LinuxFact]`, 9 | run | skipped-not-applicable | skipped-not-applicable |

Recorded run (T-FIE-64, Linux aarch64, .NET SDK 10.0.116; not a full `scripts/verify.sh` run, so no row above changes): `dotnet test Fieri.slnx -c Release` Passed 675, Failed 0, Skipped 11, Total 686. Of the skips, 3 `[MacFact]` and 5 `[WindowsFact]` are skipped-not-applicable. The other 3 are `[BwrapSandboxFact]`: this host cannot create a bwrap sandbox. macOS and Windows have still not been run.

## Realpath temp roots, step 2 (T-FIE-65)

The seven files below create their fixtures under `PlatformFacts.ResolvedTempRoot`, the realpath-resolved temp directory, instead of the raw `Path.GetTempPath()` (on macOS `/var/folders/...`, where `/var` links to `/private/var`). Each has `Fixture_is_under_resolved_temp_root`, which branches on `OperatingSystem.IsMacOS()`. Details: `docs/TESTING-ON-MACOS.md`, `docs/HANDOVER-OS-TESTS-2.md`. "verified" means the file's tests ran and passed on that platform in the run recorded below. "covered by the updated tests" means the tests carry the macOS temp-root handling and are expected to pass there, but no macOS run is recorded yet; it is not a verified result.

| Test file | Linux | macOS | Windows |
| --- | --- | --- | --- |
| `CodeApplyTests.cs` | verified | covered by the updated tests | not run |
| `KeyCommandTests.cs` | verified | covered by the updated tests | not run |
| `SignCommandTests.cs` | verified | covered by the updated tests | not run |
| `SignedEvidenceTests.cs` | verified | covered by the updated tests | not run |
| `SkillStoreTests.cs` | verified | covered by the updated tests | not run |
| `SymlinkRefusalTests.cs` | verified | covered by the updated tests | not run |
| `VerifyKnownKeysTests.cs` | verified | covered by the updated tests | not run |

Recorded run (T-FIE-65, Linux aarch64, .NET SDK 10.0.116, where the project's checks run; not a full `scripts/verify.sh` run, so no row in the first table changes): `dotnet test Fieri.slnx -c Release` Passed 687, Failed 0, Skipped 11, Total 698. Per file: `CodeApplyTests` 29, `KeyCommandTests` 5, `SignCommandTests` 16, `SignedEvidenceTests` 10, `SkillStoreTests` 16, `SymlinkRefusalTests` 10, `VerifyKnownKeysTests` 7 passed, 0 failed, 0 skipped. `dotnet test Fieri.slnx -c Release --filter .OsAwareTestsTests.` Passed 12, Failed 0, Total 12. macOS and Windows have still not been run.

## Rows generated from verify reports (T-FIE-67)

Since T-FIE-67, `scripts/verify.sh` and `scripts/verify.ps1` write `artifacts/verify-report.json` whether they pass or fail: `schemaVersion` (1), `platform` (`linux-x64`, `linux-arm64`, `macos-x64`, `macos-arm64`, `windows-x64`, `windows-arm64`), `os`, `arch`, `status` (`passed` or `failed`), `sdk`, `commit`, `commands` (each command that ran, with its exit code) and `tests` (`passed`, `failed`, `skipped`, `total`, summed from the summary lines `dotnet test` printed; all null when no summary was printed, for example after a failed restore or build). A run is `passed` only when all three commands exited 0 and the summary was read and shows 0 failed tests. `fieri matrix-row [--header] [report.json]` (default `artifacts/verify-report.json`) reads the report and prints one row of the table below; it runs nothing and only reads the file. Pipes in any field are escaped as `\|` so each stays one cell.

The `linux-arm64` row is the output of `fieri matrix-row artifacts/verify-report.json` for the report below. It came from one `bash scripts/verify.sh` run that exited 0 on Linux aarch64 (Ubuntu 24.04 container, .NET SDK 10.0.116) at commit `df85cb4`, the T-FIE-67 code commit. The 11 skipped tests are the 3 `[MacFact]`, 5 `[WindowsFact]` and 3 `[BwrapSandboxFact]` skips described above (this host cannot create a bwrap sandbox). The other rows were not generated: those platforms were not run in this change, so they are written by hand as `unverified` with no SDK, commit or test counts. They are not passes.

The report that run wrote, copied unchanged. It is kept here rather than in `artifacts/`, because `scripts/pack.sh` (run by `DotnetToolPackagingTests` in every `dotnet test`) deletes `artifacts/`; `verify.sh` writes the report after `dotnet test` has finished, so a fresh run still leaves it in place:

```json
{
  "schemaVersion": 1,
  "platform": "linux-arm64",
  "os": "Linux",
  "arch": "aarch64",
  "status": "passed",
  "sdk": "10.0.116",
  "commit": "df85cb4",
  "commands": [
    { "command": "dotnet restore Fieri.slnx", "exitCode": 0 },
    { "command": "dotnet build Fieri.slnx -c Release --no-restore", "exitCode": 0 },
    { "command": "dotnet test Fieri.slnx -c Release --no-build", "exitCode": 0 }
  ],
  "tests": { "passed": 708, "failed": 0, "skipped": 11, "total": 719 }
}
```

| Platform | Status | SDK | Commit | Tests |
| --- | --- | --- | --- | --- |
| linux-arm64 | passed | 10.0.116 | df85cb4 | 708 passed, 11 skipped, 0 failed |
| linux-x64 | unverified | | | not run |
| macos-arm64 | unverified | | | not run |
| macos-x64 | unverified | | | not run |
| windows-x64 | unverified | | | not run |
| windows-arm64 | unverified | | | not run |

A generated `passed` row records what one run on one machine reported; it does not by itself move a row of the first table to **Native**. `scripts/verify.ps1` was not run in this change (no PowerShell on this host), so its report writer is unverified.

## How to verify a row

From the repository root, with the .NET SDK installed:

- Linux, macOS, or Windows with Git Bash: `bash scripts/verify.sh`
- Any platform with PowerShell Core: `pwsh -File scripts/verify.ps1`

Each script runs, in order and stopping at the first failure:

1. `dotnet restore Fieri.slnx`
2. `dotnet build Fieri.slnx -c Release --no-restore`
3. `dotnet test Fieri.slnx -c Release --no-build`

and then prints `SDK:`, `OS:`, `Architecture:`, `Commit:` and `Tests:` lines and writes `artifacts/verify-report.json`. Copy those values and the test summary into the row, or run `fieri matrix-row artifacts/verify-report.json` (from a checkout: `dotnet run --project src/Fieri.Cli -c Release -- matrix-row artifacts/verify-report.json`) and paste the printed row into the table above.

