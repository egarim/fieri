# Handover: T-FIE-72 — opt-in, owner-approved, unreviewed Windows AppContainer worker mode, part 1

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Owner decision

On 2026-12-15 the owner approved adding an opt-in Windows AppContainer isolation mode for the
**trusted** worker, under R-SEC1, on these terms:

- It is off by default. The default worker isolation and the existing bwrap, Seatbelt, Job Object and
  MXC modes are unchanged.
- It runs only a worker the caller marks trusted (in the CLI, only Fieri's own `echo` worker). No
  arbitrary or untrusted C# runs in it, and no arbitrary-code execution path changes. R-SEC1 still
  forbids that until OS-enforced isolation has been verified independently.
- It is unreviewed. It is not evidence of OS-enforced isolation, and no document may call it reviewed,
  verified or a security boundary until an independent review says so.
- Off Windows, or when any native step fails, it refuses by name, with no fallback to another mode.

This approval does not approve the mode itself as a security boundary (R-NOREG1): it only lets the
code exist, opt-in, while it waits for review.

## Status

Implemented and tested on Linux only, with fakes for the native calls; **unreviewed and not run on
Windows**. `dotnet build Fieri.slnx -c Release` has 0 errors and `dotnet test Fieri.slnx -c Release` is
green on this Linux host (742 passed, 11 skipped, 0 failed; the skips are existing OS-specific tests). `docs/IMPLEMENTATION-STATUS.md` is not updated: it is outside this task's paths.

## What changed

- `src/Fieri.Core/AppContainerIsolation.cs` (new): `AppContainerIsolation` holds the seams (Windows
  check, `workerTrusted`, `IAppContainerNative`), owns the profiles it creates and deletes any still
  present on `Dispose`. `WindowsAppContainerNative` is the real native side, by P/Invoke only:
  `CreateAppContainerProfile` with a fresh `fieri.worker.<guid>` name, a Modify grant on the worker root
  for the container SID, `CreateProcessW` with `PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES` (no
  capabilities, so no network capability) and a handle list limited to the three standard pipes, then
  the worker is assigned to a Job Object with the policy's limits before it is resumed. On dispose it
  closes the job, removes the grant and calls `DeleteAppContainerProfile`.
- `src/Fieri.Core/WorkerIsolation.cs`: `WorkerIsolation.AppContainer`, parsed from `appcontainer`;
  `IsolatedWorkerStarter` takes an optional `AppContainerIsolation`, refuses off Windows, then refuses an
  untrusted worker, then builds the policy and starts. A Win32, COM, I/O or access failure is a
  `WorkerIsolation=appcontainer refused` message; the profile it created is deleted; nothing else is tried.
- `src/Fieri.Core/JobObjectIsolation.cs`: `JobObject.Assign(SafeProcessHandle)`, so a process started
  outside `System.Diagnostics.Process` can join a job. `Assign(Process)` now calls it.
- `src/Fieri.Cli/Program.cs`: `appcontainer` in the worker-call usage line; `--isolation` is accepted as
  another spelling of `--worker-isolation`; the CLI's own echo worker is the one worker marked trusted.
- Tests: `AppContainerWorkerIsolationTests.cs` (new: `ParseAppContainerMode`, `RefusesOffWindowsNamed`,
  `FailureNoFallback`, `DisposeDeletesProfile`, `DefaultNeverUsesAppContainer`, plus the command-line
  quoting and the real native's off-Windows refusal); `CliWorkerCallUsageTests.cs` (usage lists
  `appcontainer`; `AppContainerSwitchIsOptIn`).
- `README.md`: the mode is listed as opt-in and unreviewed, not evidence of isolation; the usage line
  matches the CLI.

## Remaining review limits

- Nothing here has run on Windows. The P/Invoke declarations, the struct layouts and the order of the
  native calls are untested; the tests use fakes and prove only Fieri's own control flow.
- No independent review has looked at the mode. It stays unreviewed and is not evidence of OS-enforced
  isolation (R-SEC1).
- The worker inherits the parent's environment. An AppContainer limits object access, not what the
  environment already carries.
- The worker's files (the .NET host and `Fieri.Cli.dll`) must be readable by `ALL APPLICATION PACKAGES`.
  That is usual under `Program Files` but not in a user profile (for example a .NET global tool); there
  the worker will fail to start, which shows up as a worker-call error, not as a fallback.
- What the container can still read (files readable by `ALL APPLICATION PACKAGES`, registry keys,
  named objects) has not been listed or tested. No escape tests exist for this mode yet.
- If a worker or the host process is killed before dispose, the profile and the root grant are left
  behind; nothing sweeps stale `fieri.worker.*` profiles yet.
- `docs/IMPLEMENTATION-STATUS.md`, `docs/AUDIT.md`, `docs/ROADMAP.md` and `docs/ARCHITECTURE.md` do not
  mention the mode yet; they are outside this task's paths.
