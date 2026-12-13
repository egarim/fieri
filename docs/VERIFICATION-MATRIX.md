# Verification matrix

Which platform and architecture combinations have really run restore, build and test of `Fieri.slnx`. A row's status moves to **Native** only when `scripts/verify.sh` or `scripts/verify.ps1` exited 0 on that platform and architecture, with the SDK, commit and test count it reported. A row that has not been run, or whose run has not been confirmed, is **Unverified**; cross-compiling for a target does not verify it.

| Platform | Architecture | Status (`Native` or `Unverified`) | Result | SDK | Commit | Tests | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Windows | x64 | Unverified | Not run | | | | Not yet run. |
| Windows | ARM64 | Unverified | Not run | | | | Not yet run. |
| Linux | x64 | Unverified | Not run | | | | Not yet run. |
| Linux | ARM64 | Unverified | Not confirmed | | | | Not confirmed. A run on this platform was reported during T-FIE-05 but has not been confirmed, so no native result is claimed. |
| macOS | x64 | Unverified | Not run | | | | Not yet run. |
| macOS | ARM64 | Unverified | Not run | | | | Not yet run. |

## Worker process-tree tests (T-FIE-23)

The T-FIE-23 per-call timeout and process-tree tests in `WorkerProcessLimitTests` ran natively on Linux (aarch64, .NET SDK 10.0.404) and passed. They start real workers through `/bin/sh` and `setsid` and read `/proc/<pid>/stat`, so only Linux is exercised. Windows and macOS are unverified for this change: there is no Windows or macOS process-tree implementation. Since T-FIE-64 the platform-specific tests are `[LinuxFact]` and are reported there as skipped-not-applicable, not as passed (see below). This paragraph records the T-FIE-23 change only; the full-solution rows above stay Unverified until a complete `scripts/verify.sh` run is recorded for them.

## macOS Seatbelt worker sandbox (T-FIE-59)

`WorkerIsolation=seatbelt` (`docs/MACOS-WORKER-SANDBOX.md`) is unverified. Its tests ran on Linux only, where the live Seatbelt tests in `SeatbeltEscapeTests` assert nothing (since T-FIE-64 they are `[MacFact]` and reported as skipped-not-applicable there); no macOS run is recorded, and the mode stays unverified until an independent review. This paragraph changes no row above.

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

## How to verify a row

From the repository root, with the .NET SDK installed:

- Linux, macOS, or Windows with Git Bash: `bash scripts/verify.sh`
- Any platform with PowerShell Core: `pwsh -File scripts/verify.ps1`

Each script runs, in order and stopping at the first failure:

1. `dotnet restore Fieri.slnx`
2. `dotnet build Fieri.slnx -c Release --no-restore`
3. `dotnet test Fieri.slnx -c Release --no-build`

and then prints `SDK:`, `OS:`, `Architecture:` and `Commit:` lines. Copy those values and the test summary into the row.

