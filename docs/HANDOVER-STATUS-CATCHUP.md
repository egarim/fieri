# Handover: T-FIE-70 — IMPLEMENTATION-STATUS catch-up for T-FIE-51, 54, 56, 58, 59 and 67

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `docs/IMPLEMENTATION-STATUS.md`: an intro section "Merged slices recorded after the fact, second catch-up
  (T-FIE-70)" and six new sections, `## T-FIE-51`, `## T-FIE-54`, `## T-FIE-56`, `## T-FIE-58`, `## T-FIE-59`
  and `## T-FIE-67`, each with `State:`, `Code:`, `Tests:`, `Run:` and `Not done:` lines. Existing entries are
  not rewritten or renumbered.
- `tests/Fieri.Tests/ImplementationStatusTests.cs`: the expected slice list now includes the six IDs (so the
  existing per-slice section and test-file checks cover them), the unreviewed list includes 59, and new tests
  `Slices`, `Unreviewed`, `CatchupSections`, `CatchupRunLines` (plus `CatchupRunLinePattern`, which pins the
  passed-count pattern on sample lines), `CatchupStatesAreTruthful` and `HandoverCatchupDoc`. The class moved
  into `namespace Fieri.Tests` so the `--filter .ImplementationStatusTests.<Name>` commands match it.
- This document.

Nothing under `src/`, no other test file, README, ARCHITECTURE, build configuration or script changed.

## What was recorded per slice

State words are those the slice's own evidence supports. No slice is promoted to verified or benchmarked.

| Slice | Recorded state | Test classes | Real run (this host) |
|---|---|---|---|
| T-FIE-51 skill store hash chain, `fieri skill head` | implemented and tested | `SkillStoreChainTests` | Passed: 17, Failed: 0, Skipped: 0 |
| T-FIE-54 `worker-call` usage lists every isolation mode | tested | `CliWorkerCallUsageTests` | Passed: 4, Failed: 0, Skipped: 0 |
| T-FIE-56 signed reviewers file, `--reviewers-root` | implemented and tested | `ReviewerRegistryTests`, `CliReviewerRegistryTests` | Passed: 7 (both classes; 4 + 3), Failed: 0 |
| T-FIE-58 signed skill revocations | implemented and tested | `SkillStoreSignedRevocationTests`, `CliSkillRevokeTests` | Passed: 6 and Passed: 6, Failed: 0 |
| T-FIE-59 macOS Seatbelt worker sandbox | implemented and tested on Linux only; **unreviewed under R-SEC1** | `SeatbeltWorkerIsolationTests`, `SeatbeltEscapeTests` | Passed: 6; and Passed: 1, Skipped: 3 (the `[MacFact]` live tests, not run: not macOS) |
| T-FIE-67 verify-script JSON report, `fieri matrix-row` | implemented and tested | `MatrixRowTests` | Passed: 22, Failed: 0, Skipped: 0 |

**T-FIE-59 remains unreviewed under R-SEC1.** Its profile has had no independent review and its live tests have
never run on macOS, so the Seatbelt mode isolates no untrusted code. It is on the unreviewed list in
`ImplementationStatusTests`, and `CatchupStatesAreTruthful` fails if its `State:` line stops saying
`unreviewed` and `R-SEC1`, or if any of the six `State:` lines says `verified`.

## Test runs behind the records

Host: Linux aarch64 under WSL2, .NET SDK 10.0.116, run as root, from the repository root, at commit e43d6dd
(main) before this change; T-FIE-70 touches no code under `src/`.

1. `dotnet build Fieri.slnx -c Release`: 0 errors.
2. For each class above, `dotnet test Fieri.slnx -c Release --no-build --filter "FullyQualifiedName~<ClassName>"`,
   with the counts in the table. The `~ReviewerRegistryTests` filter also matches `CliReviewerRegistryTests`
   (7 = 4 + 3); `~CliReviewerRegistryTests` alone gave Passed: 3.

The full-suite and `ImplementationStatusTests` results with this change are in the commit's evidence below.

## Evidence for this change

Same host and SDK, with this change applied to e43d6dd, from the repository root:

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed: 734, Failed: 0, Skipped: 11, Total: 745. The 11 skipped are the
  existing probe- and OS-based skips (3 `[MacFact]` Seatbelt, 5 `[WindowsFact]` Job Object, 3 bwrap).
- `dotnet test Fieri.slnx -c Release --filter .ImplementationStatusTests.Slices`: Passed: 1, Total: 1.
- `... --filter .ImplementationStatusTests.Unreviewed`: Passed: 4, Total: 4 (`Unreviewed` and the three
  `UnreviewedSlicesSayUnreviewed` cases, 39, 42 and 59, which the filter also matches).
- `... --filter .ImplementationStatusTests.CatchupSections`: Passed: 1, Total: 1.
- `... --filter .ImplementationStatusTests.CatchupRunLines`: Passed: 1, Total: 1.
- `... --filter .ImplementationStatusTests.CatchupStatesAreTruthful`: Passed: 1, Total: 1. Its first run failed
  on the T-FIE-56 `State:` line, which said the envelope "is verified before use"; the line was reworded to
  "is checked against the pinned root before use". The check was not changed.
- `... --filter .ImplementationStatusTests.HandoverCatchupDoc`: Passed: 1, Total: 1.
- `... --filter .ImplementationStatusTests.`: Passed: 47, Failed: 0, Skipped: 0, Total: 47.

## Left for a later task

- T-FIE-61, 62, 64 and 65 have sections in `docs/IMPLEMENTATION-STATUS.md` but are not on the
  `ImplementationStatusTests` slice list; adding them was outside this task.
- An independent review of the Seatbelt profile and a macOS run of its live tests (R-SEC1) before T-FIE-59 can
  move up a state.
