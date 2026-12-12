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

The T-FIE-23 per-call timeout and process-tree tests in `WorkerProcessLimitTests` ran natively on Linux (aarch64, .NET SDK 10.0.404) and passed. They start real workers through `/bin/sh` and `setsid` and read `/proc/<pid>/stat`, so only Linux is exercised. Windows and macOS are unverified for this change: there is no Windows or macOS process-tree implementation, and the platform-specific parts of those tests return without asserting there. This paragraph records the T-FIE-23 change only; the full-solution rows above stay Unverified until a complete `scripts/verify.sh` run is recorded for them.

## macOS Seatbelt worker sandbox (T-FIE-59)

`WorkerIsolation=seatbelt` (`docs/MACOS-WORKER-SANDBOX.md`) is unverified. Its tests ran on Linux only, where the live Seatbelt tests in `SeatbeltEscapeTests` return without asserting; no macOS run is recorded, and the mode stays unverified until an independent review. This paragraph changes no row above.

## How to verify a row

From the repository root, with the .NET SDK installed:

- Linux, macOS, or Windows with Git Bash: `bash scripts/verify.sh`
- Any platform with PowerShell Core: `pwsh -File scripts/verify.ps1`

Each script runs, in order and stopping at the first failure:

1. `dotnet restore Fieri.slnx`
2. `dotnet build Fieri.slnx -c Release --no-restore`
3. `dotnet test Fieri.slnx -c Release --no-build`

and then prints `SDK:`, `OS:`, `Architecture:` and `Commit:` lines. Copy those values and the test summary into the row.

