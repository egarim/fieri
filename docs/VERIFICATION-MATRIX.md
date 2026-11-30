# Verification matrix

Which platform and architecture combinations have really run restore, build and test of `Fieri.slnx`. A row moves to **Verified natively** only when `scripts/verify.sh` or `scripts/verify.ps1` exited 0 on that platform and architecture, with the SDK, commit and test count it reported. A row that has not been run is **Unverified**; cross-compiling for a target does not verify it.

| Platform | Architecture | Status | SDK | Commit | Tests | Notes |
| --- | --- | --- | --- | --- | --- | --- |
| Windows | x64 | Unverified | | | | Not yet run. |
| Windows | ARM64 | Unverified | | | | Not yet run. |
| Linux | x64 | Verified natively | 10.0.115 | `5c90f0ff19913ea439e68e66b0eb20465e801baa` | 18 passed, 0 failed, 0 skipped | `bash scripts/verify.sh` exited 0; reported `OS: Linux`, `Architecture: x86_64`. T-FIE-05, 2026-11-30. |
| Linux | ARM64 | Unverified | | | | Not yet run with the verify scripts. T-FIE-06 recorded a manual restore/build/test on WSL2 arm64 (see IMPLEMENTATION-STATUS.md). |
| macOS | x64 | Unverified | | | | Not yet run. |
| macOS | ARM64 | Unverified | | | | Not yet run. |

## How to verify a row

From the repository root, with the .NET SDK installed:

- Linux, macOS, or Windows with Git Bash: `bash scripts/verify.sh`
- Any platform with PowerShell Core: `pwsh -File scripts/verify.ps1`

Each script runs, in order and stopping at the first failure:

1. `dotnet restore Fieri.slnx`
2. `dotnet build Fieri.slnx -c Release --no-restore`
3. `dotnet test Fieri.slnx -c Release --no-build`

and then prints `SDK:`, `OS:`, `Architecture:` and `Commit:` lines. Copy those values and the test summary into the row.

`bash scripts/check-verification.sh` checks this table and the README link, exercises both scripts against a stub `dotnet` (order of the three commands, exit 0 on success, nonzero when restore, build or test fails; `verify.ps1` only when `pwsh` is installed), and finally runs `scripts/verify.sh` for real and compares its report with this machine.
