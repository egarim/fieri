# Handover: T-FIE-59 — opt-in, unreviewed macOS Seatbelt worker sandbox

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status

Implemented and tested on Linux only; **unverified**. `dotnet build Fieri.slnx -c Release` (0 warnings, 0
errors) and `dotnet test Fieri.slnx -c Release` (645 passed, 8 skipped, all of them existing tests and
none of them new) are green. The live Seatbelt tests returned without asserting, because the host is not macOS.

## What changed

- `src/Fieri.Core/SeatbeltIsolation.cs` (new): `SeatbeltProfile` renders the SBPL profile and the
  `sandbox-exec` launch arguments (`env -i`, then `/bin/sh -c 'ulimit -f 2097152 && ulimit -u N && exec "$0" "$@"'`);
  `SeatbeltProfileCheck` reads a rendered profile, with the last matching rule winning; `SeatbeltIsolation`
  holds the seams (macOS check, `workerTrusted`, launcher) and `Decide()`.
- `src/Fieri.Core/WorkerIsolation.cs`: `WorkerIsolation.Seatbelt`, parsed from `seatbelt`; `IsolatedWorkerStarter`
  takes an optional `SeatbeltIsolation` and refuses off macOS, then refuses an untrusted worker, with no fallback.
- `src/Fieri.Cli/Program.cs`: `--worker-isolation seatbelt` in the usage line and the starter; the CLI's
  own echo worker is the only worker marked trusted.
- Tests: `SeatbeltWorkerIsolationTests.cs`, `SeatbeltEscapeTests.cs` (new); `CliWorkerCallUsageTests.cs`
  (usage now lists `seatbelt`; `WorkerCall_SeatbeltIsolation_IsRecognised`).
- Docs: `docs/MACOS-WORKER-SANDBOX.md` (new), `docs/SANDBOX-ESCAPE-TESTS.md` (Seatbelt section),
  `docs/VERIFICATION-MATRIX.md` (an unverified note; no row changed).

## Left for a later task

- An independent review of the profile, and a run of the live tests on macOS. Until then the mode stays unverified (R-SEC1).
- `README.md` still shows the old worker-call usage line without `seatbelt`. It is outside this task's paths.
- `docs/IMPLEMENTATION-STATUS.md` is not updated. It is outside this task's paths, and nothing has been verified.
- Whether the .NET worker starts under the profile at all: the list of Mach services is a guess.
