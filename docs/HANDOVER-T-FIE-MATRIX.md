# Handover: T-FIE-67 — verify scripts write a JSON report; `fieri matrix-row` turns it into a VERIFICATION-MATRIX row

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `scripts/verify.sh` and `scripts/verify.ps1`: the same three commands as before (`dotnet restore Fieri.slnx`,
  `dotnet build Fieri.slnx -c Release --no-restore`, `dotnet test Fieri.slnx -c Release --no-build`), stopping at the
  first failure. They now also write `artifacts/verify-report.json` on success and on failure, with `schemaVersion` (1),
  `platform` (`<linux|macos|windows>-<x64|arm64>`), `os`, `arch`, `status` (`passed`/`failed`), `sdk`, `commit`,
  `commands` (each command that ran and its exit code) and `tests` (`passed`, `failed`, `skipped`, `total`).
  The counts are summed from the `dotnet test` summary lines (`Failed: N, Passed: N, Skipped: N, Total: N` per test
  assembly; the terminal logger's `Test summary: total: …` is read as a fallback). If no summary was printed they are
  `null`; nothing is estimated. `status` is `passed` only when every command exited 0 and the summary shows 0 failed.
  Both scripts also print a `Tests:` line.
- `src/Fieri.Cli/MatrixRow.cs` (new): `MatrixRow` (record), `MatrixRow.Parse`/`Load`, `Render()` and
  `MatrixRowParseException`. `Render()` gives `| platform | status | sdk | commit | N passed, N skipped, N failed |`
  (or `no test results` when the counts are null) and escapes `|` as `\|` (and `\` as `\\`, line breaks as spaces) in
  every cell. Parsing rejects invalid JSON (message `<path>: invalid JSON: …`), a missing or unsupported
  `schemaVersion`, missing string fields, a missing `tests` object, negative or partial counts, and counts whose sum is
  not `total`. Every message starts with the report path.
- `src/Fieri.Cli/Program.cs`: the `matrix-row` case and its usage entry. `fieri matrix-row [--header] [report.json]`
  defaults to `artifacts/verify-report.json`, exits 0 with the row, 2 on bad arguments or a bad report. It runs nothing,
  starts no process and uses no network.
- `artifacts/verify-report.json` is not committed: `scripts/pack.sh` (run by `DotnetToolPackagingTests` in every
  `dotnet test`) does `rm -rf artifacts`, so a committed report would be deleted by every test run. The report of the
  real run below is copied unchanged into a JSON block in `docs/VERIFICATION-MATRIX.md` instead. `verify.sh` writes the
  report after `dotnet test` exits, so a fresh run still leaves it in `artifacts/`.
- `docs/VERIFICATION-MATRIX.md`: a new section "Rows generated from verify reports (T-FIE-67)" with the generated
  `linux-arm64` row and hand-written `unverified` rows for the five platforms not run; the "How to verify a row" steps
  mention the report and the command. The first table's rows keep their status; the Linux ARM64 note points at the run.
- `tests/Fieri.Tests/MatrixRowTests.cs` (new): the four named acceptance tests, plus malformed reports, null counts,
  the CLI (default path, `--header`, bad report, bad arguments), the scripts naming every report field, and the matrix
  holding the row rendered from the report embedded in it, with every other platform `unverified`.

Sandboxing, isolation, capability enforcement and plan execution are unchanged. No existing test was changed.

## Commands run and real results

Host: Linux aarch64, Ubuntu 24.04.1 LTS container, .NET SDK 10.0.116, from the repository root.

1. Committed the code as `df85cb4`, then `bash scripts/verify.sh`: exit 0. `dotnet test` printed
   `Passed!  - Failed: 0, Passed: 708, Skipped: 11, Total: 719`; the report says the same
   (`"tests": { "passed": 708, "failed": 0, "skipped": 11, "total": 719 }`, `"commit": "df85cb4"`, `"status": "passed"`).
   The 11 skips: `SeatbeltEscapeTests` 3 (`[MacFact]`), `JobObjectWorkerLimitsTests` 5 (`[WindowsFact]`),
   `BwrapWorkerIsolationTests` 3 (`[BwrapSandboxFact]`, no bwrap sandbox on this host).
2. `dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll matrix-row --header artifacts/verify-report.json`: exit 0,
   printed the header and `| linux-arm64 | passed | 10.0.116 | df85cb4 | 708 passed, 11 skipped, 0 failed |`,
   which is the row pasted into the matrix.
3. The failure paths of `verify.sh` were checked with a fake `dotnet` on `PATH` in a scratch copy of the script:
   a failing restore wrote `status: failed`, one command with exit code 3 and null counts, and exited 3; a failing test
   run with two summary lines wrote `status: failed` with the summed counts (8 passed, 2 failed, 1 skipped, 11 total)
   and exited 1.
4. With the docs and the AC6 test added: `dotnet build Fieri.slnx -c Release` 0 errors (1 warning, the existing CA1416
   in `BwrapEscapeTests.cs`); `dotnet test Fieri.slnx -c Release` Passed 709, Failed 0, Skipped 11, Total 720 (the same
   11 skips). This last run is not a `verify.sh` run, so it does not change the generated row.

## Not verified

- `scripts/verify.ps1` was not run: there is no PowerShell on this host. Its report writer follows the same rules as
  `verify.sh` but is unverified until it is run on a machine with `pwsh`.
- Windows, macOS and Linux x64 were not run. They are `unverified` in the generated table and keep their first-table
  status. The `linux-arm64` row is one run on one machine by the same agent that wrote the change; it does not move
  the first table's Linux ARM64 row to Native until it is independently confirmed.
