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

## How to verify a row

From the repository root, with the .NET SDK installed:

- Linux, macOS, or Windows with Git Bash: `bash scripts/verify.sh`
- Any platform with PowerShell Core: `pwsh -File scripts/verify.ps1`

Each script runs, in order and stopping at the first failure:

1. `dotnet restore Fieri.slnx`
2. `dotnet build Fieri.slnx -c Release --no-restore`
3. `dotnet test Fieri.slnx -c Release --no-build`

and then prints `SDK:`, `OS:`, `Architecture:` and `Commit:` lines. Copy those values and the test summary into the row.

