# Handover: T-FIE-69 — README, AUDIT and ROADMAP name the Seatbelt and Job Object worker modes; drop a stale gap (#13)

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

Documentation catch-up and one test file. Nothing under `src/` changed: no runtime, isolation, worker
protocol, CLI, capability, policy, execution or evidence behaviour, and `Program.WorkerCallUsage` is as it was.
No security state moved up (R-EVID1): both modes stay opt-in, unreviewed and not evidence of isolation (R-SEC1).

The docs had fallen behind two worker modes that already exist in code:

- `WorkerIsolation=seatbelt` (T-FIE-59), the macOS Seatbelt sandbox, see [MACOS-WORKER-SANDBOX.md](MACOS-WORKER-SANDBOX.md).
- `WorkerIsolation=jobobject` (T-FIE-42), the Windows Job Object limits (limits, not a sandbox), see
  [WINDOWS-WORKER-LIMITS.md](WINDOWS-WORKER-LIMITS.md).

Changes:

- `README.md`
  - Two new bullets next to the bwrap bullet name the seatbelt and jobobject modes as opt-in, **unreviewed**,
    off by default, refusing with no fallback off their platform, reachable from the CLI only through the
    `fieri worker-call` diagnostic, and not evidence of isolation (R-SEC1).
  - The "Neither ... has been independently reviewed" paragraph now covers all four: bwrap, Seatbelt, Job
    Object and the C# skill runner.
  - The worker-call usage line now reads `fieri worker-call [--worker-isolation default|mxc|bwrap|jobobject|seatbelt] [--root dir] message`,
    the same text as `Program.WorkerCallUsage`, and a sentence says seatbelt and jobobject refuse (exit 3) off
    their platform.
  - The stale "Independent reviewer authentication" gap is removed from "What is still missing". Signed reviews
    and the `--reviewers` registry (T-FIE-37/38) exist; the remaining true gaps (no trust anchor by default, no
    key distribution) are still listed. The bullet's other half stays as "Performance evidence beyond the
    executor-overhead bench below."
- `docs/AUDIT.md`: two "Evidenced in source and tests" bullets for the two modes, the "Escape resistance" bullet
  names them as unreviewed, and the review-provenance bullet now says what exists (signed reviews, the
  `--reviewers` check) and what does not (Fieri does not establish whose keys those are).
- `docs/ROADMAP.md` M4: two "Exists now, opt-in and unreviewed" entries for the modes, and the "Still open"
  independent review now covers them too.

## Tests

`tests/Fieri.Tests/ReadmeClaimsTests.cs` gains two tests:

- `ReadmeWorkerCallUsageMatchesCli`: every README code span starting `fieri worker-call [` equals
  `Program.WorkerCallUsage` (read by reflection, since the const is internal to `Fieri.Cli` and `src/` is out of
  scope for this task), at least one exists, and it includes `seatbelt`.
- `EveryIsolationModeSaysUnreviewed`: README.md, docs/AUDIT.md and the M4 entry of docs/ROADMAP.md each have a
  line naming `WorkerIsolation=seatbelt` with T-FIE-59, and one naming `WorkerIsolation=jobobject` with
  T-FIE-42, each saying `opt-in`, `unreviewed` and `R-SEC1`; and "Independent reviewer authentication" is absent
  from README.md and docs/AUDIT.md.

Both were checked to fail against the README of the previous commit (2 failed, 8 passed in
`ReadmeClaimsTests`) and to pass with the new docs.

## Result (Linux, WSL2, .NET 10, Release)

- `dotnet build Fieri.slnx -c Release`: exit 0, 0 errors.
- `dotnet test Fieri.slnx -c Release`: exit 0. Passed 711, failed 0, skipped 11, total 722. The skips are the
  platform-only live tests (macOS Seatbelt, Windows Job Object), skipped as not applicable on Linux.

## What is left

- An independent review of the bwrap, Seatbelt and Job Object modes and the C# skill runner (R-SEC1).
- The live Seatbelt tests on macOS and the live Job Object tests on Windows have still not been run.
