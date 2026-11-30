# Verification matrix

Which platform and architecture combinations have really run restore, build and test of `Fieri.slnx`. A row moves to **Verified natively** only when `scripts/verify.sh` or `scripts/verify.ps1` exited 0 on that platform and architecture, with the SDK, commit and test count it reported. A row that has not been run is **Unverified**; cross-compiling for a target does not verify it.

| Platform | Architecture | Status | SDK | Commit | Tests | Notes |
| --- | --- | --- | --- | --- | --- | --- |
| Windows | x64 | Unverified | | | | Not yet run. |
| Windows | ARM64 | Unverified | | | | Not yet run. |
| Linux | x64 | Unverified | | | | Not yet run. |
| Linux | ARM64 | Verified natively | 10.0.115 | `3c509ecfd8aa66407eb706e0ce9deb5d9f4e1da0` | 18 passed, 0 failed, 0 skipped | `bash scripts/verify.sh` exited 0 on WSL2; reported `OS: Linux`, `Architecture: aarch64`. T-FIE-05, 2026-11-30. `scripts/verify.ps1` not run here (no `pwsh`). |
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

