# Handover: T-FIE-74 — AppContainer worker keeps its stderr, and the Windows escape probe can start (#64)

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status

The AppContainer mode stays **opt-in, unreviewed and bound by R-SEC1**. Nothing in this change is evidence of
isolation. **T-FIE-74 status: not run on Windows yet.** It was built and tested on a Linux x86_64 host
(.NET SDK 10.0.116), where every `[WindowsFact]` test is reported as skipped, not applicable.

- `dotnet build Fieri.slnx -c Release`: 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 746, Failed 0, Skipped 17, Total 763 (T-FIE-73 left 744 passed and
  15 skipped; the 2 new passes are `Keeps_Last_8KiB_Of_Stderr` and `Windows_Run_And_Fix_Status_Recorded`, the
  2 new skips are `Failed_Control_Reports_ExitCode_And_Stderr` and `Probe_Needs_Only_Granted_Root`).
- `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~AppContainer`: Passed 12, Failed 0, Skipped 6, Total 18.

A Windows run on 2026-12-15 passed 12 of 16. That run is reported in the T-FIE-74 task. It was not made by
this change and is not recorded in this repository, so its host, SDK, commit and the four tests that did not
pass are not known here. The task gives as its cause escape-test controls that failed without saying why,
because the worker's stderr was discarded.

## What changed

- `src/Fieri.Core/AppContainerIsolation.cs`: `WindowsAppContainerNative.Start` no longer copies the worker's
  stderr to `Stream.Null`. It drains the pipe continuously into a `BoundedStderrCapture` that keeps only the
  last 8 KiB. The started worker (and the profile-owning wrapper around it) exposes that tail and its exit
  code through the new `IWorkerExitReport` interface, and both remain readable after dispose. The exit code
  is taken only from a worker that ended by itself before the job was closed. No other worker-isolation
  mode, the default mode, and `WorkerIsolation.cs` are unchanged. No capability or ACL was added.
- `tests/Fieri.Tests/AppContainerEscapeTests.cs`: every failed control, "worker did not run", timeout and
  escape message names the exit code and stderr tail. The fake worker supplies the same two fields. Every
  probe prints `CHECKED-<name>` after each escape attempt, and a run that skipped one fails. The probe setup
  touches only the worker root: the script, `control.txt` and the working directory are all under it. New
  tests: `Failed_Control_Reports_ExitCode_And_Stderr` and `Probe_Needs_Only_Granted_Root`
  (`[WindowsFact]`). `FakeIsolationIgnoringEscapeIsCaught` now also checks that a failing fake and a run that
  skipped its checks are reported with exit code and stderr.
- `tests/Fieri.Tests/AppContainerWorkerIsolationTests.cs`: `Keeps_Last_8KiB_Of_Stderr` (1 MiB plus a marker
  through a real anonymous pipe: the writer finishes and the tail is exactly 8192 bytes ending with the
  marker) and `Windows_Run_And_Fix_Status_Recorded` (the two docs below record 2026-12-15, 12 of 16 and the
  T-FIE-74 Windows status).
- `docs/WINDOWS-WORKER-SANDBOX.md`, `docs/VERIFICATION-MATRIX.md`, `docs/SANDBOX-ESCAPE-TESTS.md`: the stderr
  capture, the two new Windows tests, the reported 2026-12-15 run and the T-FIE-74 status.

## For whoever runs it on Windows

Run `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~AppContainer` on Windows. If a control
fails, its message now gives the exit code and the stderr tail. Record the host, Windows version,
architecture, SDK, commit and the results in `docs/WINDOWS-WORKER-SANDBOX.md` and
`docs/VERIFICATION-MATRIX.md`. Replace the line "T-FIE-74 status: not run on Windows yet" with
"T-FIE-74 status: ran on Windows on host `<host>`" and the results. `Probe_Needs_Only_Granted_Root` reads the
DACLs while the worker runs. If it fails because a directory other than the root carries an ACE for the
container's SID, the grant has gone beyond the root and must not be widened to make the probe start.

## Remaining limits

- No independent review of the mode (R-SEC1). A passing Windows run would not change that.
- Nothing here has run on Windows. Whether the probe now starts there is unknown until someone runs it.
- The stderr tail is whatever the worker wrote. It explains a failure and proves nothing about containment.
