# Windows AppContainer worker mode (`WorkerIsolation=appcontainer`)

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## Status: opt-in, unreviewed, bound by R-SEC1

`WorkerIsolation=appcontainer` (T-FIE-72, part 1; escape tests in T-FIE-73, part 2; issue #64) is an
**opt-in**, **unreviewed** worker mode for Windows, approved by the owner on 2026-12-15 on the terms in
[HANDOVER-APPCONTAINER-1.md](HANDOVER-APPCONTAINER-1.md).

- It is off by default. `WorkerIsolation.Default` never uses it; it starts only when a caller asks for
  `appcontainer` (in the CLI, `fieri worker-call --worker-isolation appcontainer`, also spelled `--isolation`).
- It runs only a worker the caller marks trusted. In the CLI that is Fieri's own `echo` worker.
- It is **bound by R-SEC1**: no independent review has looked at it, so it is not evidence of OS-enforced
  isolation, and arbitrary or untrusted C# must never run under it. No document may call it reviewed,
  verified or a security boundary until an independent review says so.
- Off Windows, for an untrusted worker, or when any native step fails, it refuses with a named
  `WorkerIsolation=appcontainer refused` message and tries nothing else in its place.

## What the mode does

`AppContainerIsolation` (`src/Fieri.Core/AppContainerIsolation.cs`) creates a fresh AppContainer profile
(`fieri.worker.<guid>`) for each start, grants the container's SID modify access to the worker root only,
starts the worker inside the container with **no capabilities** (so no network capability), assigns it to a
Job Object with the policy's limits before it is resumed, and on dispose closes the job, removes the grant
and deletes the profile.

## Escape tests (T-FIE-73)

`tests/Fieri.Tests/AppContainerEscapeTests.cs` holds six live tests (four from T-FIE-73, two from T-FIE-74) and one cross-OS control test. The
live tests start a real AppContainer through `AppContainerIsolation` and `WindowsAppContainerNative`,
the same code path the starter uses, and run `%SystemRoot%\System32\cmd.exe` on a probe script written into
the worker root. Every probe first prints a started marker and writes `control.txt` under the root, so a
worker that never ran cannot pass as a denial.

| Test | Attribute | What it checks |
| --- | --- | --- |
| `WriteOutsideRootIsDenied` | `[WindowsFact]` | The worker writes `control.txt` under its root (control) and then tries a sibling directory the host can write: the outside file does not exist and no success marker is printed. |
| `UserProfileReadIsDenied` | `[WindowsFact]` | A sentinel with a random secret under the current user profile (the host reads it, control): the worker's `type` of it does not print the secret. |
| `LoopbackTcpIsDenied` | `[WindowsFact]` | A host loopback listener; the host's own `curl.exe` reaches it (control); the same `curl.exe` inside the container does not, and the listener sees no connection. |
| `CleanupRemovesResourcesWithControls` | `[WindowsFact]` | A permitted worker runs and writes under its root (positive control) and waits on its input; after dispose its process has exited, the profile is no longer live, its folder is gone, and the temporary root can be deleted. |
| `Failed_Control_Reports_ExitCode_And_Stderr` | `[WindowsFact]` | T-FIE-74. A probe whose control fails on purpose (it writes a unique marker to stderr and exits with code 42 before its started marker): the run fails as "did not run", and the failure names exit code 42 and the stderr tail with the marker. |
| `Probe_Needs_Only_Granted_Root` | `[WindowsFact]` | T-FIE-74. The probe starts with no ACL added by the test and no capability: while the worker runs, the container's SID has an ACE on the worker root and none on the folder above it, the sibling `outside` folder or the temp folder. The control runs and every escape check is attempted. |
| `FakeIsolationIgnoringEscapeIsCaught` | `[Fact]`, every OS | The same probes and the same judge run against fakes of the native calls. A fake that reports success while letting each escape happen (the outside write, the profile read, the loopback connection) is caught, and so is one that leaves its profile behind or never runs; an honest fake passes. This shows the live tests' judge can fail; it says nothing about Windows. |

Every live test also asserts that exactly one fresh profile was created for its run and that it was deleted.
Since T-FIE-74 every probe prints a `CHECKED-<name>` marker after each escape attempt, and a run in which an
attempt never executed fails. Every failed control and every "worker did not run" outcome names the worker's
exit code and its stderr tail; the fake worker in `FakeIsolationIgnoringEscapeIsCaught` supplies the same two
fields, and that test checks a failing fake reports them.

### Per-OS skip behaviour

The six live tests are `[WindowsFact]` (`tests/Fieri.Tests/PlatformFacts.cs`, T-FIE-64). On Linux and macOS
they are reported as **skipped, not applicable**, with the reason "Skipped, not applicable: the host is not
Windows. This test needs Windows." A skip is neither a pass nor a fail and proves nothing about the mode.
`FakeIsolationIgnoringEscapeIsCaught` is a plain `[Fact]` and must pass on every OS.

| Test | Linux | macOS | Windows |
| --- | --- | --- | --- |
| `AppContainerEscapeTests`, `[WindowsFact]`, 6 | skipped-not-applicable | skipped-not-applicable | run |
| `AppContainerEscapeTests`, `[Fact]`, 1 | run | run | run |

## Worker stderr (T-FIE-74)

Before T-FIE-74 the contained worker's stderr was read and discarded (`Stream.Null`), so a worker that did not
start inside the container left no trace of why. Now `WindowsAppContainerNative` drains the stderr pipe
continuously into a `BoundedStderrCapture` that keeps only the last 8 KiB (8192 bytes) and drops the rest, so a
noisy worker can neither block on a full pipe nor grow memory. The started worker exposes that tail and its exit
code through `IWorkerExitReport`, and both stay readable after it is disposed. The exit code is reported only when
the worker ended by itself before dispose; a worker the job had to end reports none. No other worker-isolation mode
changed. `AppContainerWorkerIsolationTests.Keeps_Last_8KiB_Of_Stderr` (`[Fact]`, every OS) pushes 1 MiB plus a
unique marker through a real anonymous pipe into the capture and checks that the writer finishes, that the tail is
exactly 8192 bytes ending with the marker, and that appends across the buffer's wrap point keep exactly the last 8 KiB.

This makes a failed run easier to diagnose. It does not change what the container is allowed to do, and it is not
evidence of isolation.

### Windows runs

- A Windows run on 2026-12-15 passed 12 of 16. That run is reported in the T-FIE-74 task. It was not made by T-FIE-74 and is not recorded in this repository, so its host, SDK, commit and the names of the four tests that did not pass are not known here. The task gives as its cause escape-test controls that failed without saying why, because the worker's stderr was discarded. The run is not evidence of isolation: the mode stays unreviewed.
- T-FIE-74 status: not run on Windows yet. The stderr capture and the probe changes ran on a Linux host only, where the Windows-only tests are skipped, not applicable.

### Did Windows run them? Not recorded: unverified

**No Windows run of the escape tests is recorded in this repository.** The 2026-12-15 run above is reported, not
recorded, and nothing in it is evidence of isolation. The tests were written and run on a Linux host only (T-FIE-73),
where `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~AppContainerEscape` gave Passed 1,
Failed 0, Skipped 4, Total 5: the cross-OS control passed and the four `[WindowsFact]` tests were skipped,
not applicable. Whether the P/Invoke declarations work, whether `cmd.exe` and `curl.exe` start inside the
container, and whether Windows denies each escape are all **unverified**. When a Windows run is made, record
it here (Windows version, architecture, SDK, commit and the four results) and in
[VERIFICATION-MATRIX.md](VERIFICATION-MATRIX.md); even a passing run leaves the mode unreviewed until an
independent review (R-SEC1).

## Limits the tests do not cover

- They check only the cases listed above; they do not prove that no other escape exists. Named objects,
  the registry, files readable by `ALL APPLICATION PACKAGES` and other capabilities are not probed.
- The worker inherits the parent's environment; an AppContainer limits object access, not what the
  environment already carries.
- A worker or host killed before dispose leaves the profile and the root grant behind; nothing sweeps
  stale `fieri.worker.*` profiles.
- The live tests run `cmd.exe` and `curl.exe`, not Fieri's own .NET worker, so they say nothing about
  whether the .NET host starts inside the container.
- The stderr tail is what the worker chose to write; it helps explain a failure and proves nothing about containment.

See also [SANDBOX-ESCAPE-TESTS.md](SANDBOX-ESCAPE-TESTS.md), [WINDOWS-WORKER-LIMITS.md](WINDOWS-WORKER-LIMITS.md)
[HANDOVER-T-FIE-73.md](HANDOVER-T-FIE-73.md) and [HANDOVER-T-FIE-74.md](HANDOVER-T-FIE-74.md).
