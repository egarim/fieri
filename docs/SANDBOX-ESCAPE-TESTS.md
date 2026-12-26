# Sandbox escape tests (T-FIE-40)

`tests/Fieri.Tests/BwrapEscapeTests.cs` checks a few specific ways a worker could escape the opt-in
`WorkerIsolation=bwrap` sandbox (T-FIE-32, see `docs/ARCHITECTURE.md`). Each live test runs a
`/bin/sh` worker under real bubblewrap, with the bwrap command line built by `IsolatedWorkerStarter`
and `BwrapPolicy` exactly as Fieri builds it, and checks what the worker could reach.

## Two kinds of test

- **Fake argv** tests build the bwrap argument list and check it. They start no sandbox and run on
  every OS in the normal `dotnet test Fieri.slnx -c Release` (since T-FIE-64 in `BwrapEscapeAnyOsTests`,
  at the end of `BwrapEscapeTests.cs`).
- **Live** tests start real `bwrap` (and `prlimit` inside it) and run a worker. They all use the one
  shared `[LinuxBwrapFact]` attribute, defined once in `BwrapEscapeTests.cs`. It skips a test only
  when the host is not Linux, with the reason "Skipped: the host is not Linux. Live bubblewrap (bwrap)
  sandbox tests run only on Linux." On Linux it never skips, so it cannot be used to disable the live
  tests there. The fake test `LinuxBwrapFact_SkipsOnlyOffLinux` checks this on every OS, and that each
  of the five live tests carries this attribute and no other. Since T-FIE-64 `[LinuxBwrapFact]` derives
  from the shared `[LinuxFact]` (`tests/Fieri.Tests/PlatformFacts.cs`, `docs/HANDOVER-OS-TESTS-1.md`).

**What a live test does on Linux.** Each live script first creates a marker file in the worker root
(bound into the sandbox at the same path) and prints `SANDBOX-STARTED`. Then:

- If the worker ran in the sandbox, the full escape check below runs.
- If bwrap could not create the sandbox, the test does not skip and does not pass on the escape
  check. Instead it proves that **the worker never ran without the sandbox**: bwrap exited non-zero
  with its own "cannot create a namespace" error (for example "No permissions to create new
  namespace", when unprivileged user namespaces are disabled or a container blocks `unshare`), the
  marker file does not exist (not one command of the worker ran, inside or outside a sandbox), and
  the escape-specific output (the HOME secret, the canary, host PIDs, the full fill size) is absent.
  The test writes a line saying the escape itself was not exercised.
- Any other way of not running (bwrap or `prlimit` missing, a different bwrap error, a zero exit
  without the worker) makes the test **fail**. The starter must also not start anything outside bwrap:
  the plain launcher and MXC are never touched.

The fake-bwrap test `LiveProof_CatchesWorkerThatRanWithoutSandbox` (every OS but Windows) shows this
proof cannot be met by accident: a fake bwrap that runs the worker's first command on the host and then
prints the namespace error is caught, as are a fake that fails with a different error and one that exits 0.

**Where the escape checks really run.** The escape checks themselves run only on a Linux host where
`bwrap` and `prlimit` are on `PATH` and unprivileged user namespaces are enabled (for example
`kernel.unprivileged_userns_clone=1` on Debian kernels, no AppArmor restriction on `bwrap`, and not
inside a container that blocks `unshare`). On a Linux host without user namespaces the live tests
pass only on the fail-closed proof above, which says nothing about whether the sandbox holds.

## Escapes and the tests that check them

| Escape | Test | Kind | What it checks |
| --- | --- | --- | --- |
| Host HOME files | `Bwrap_Argv_OmitsHostHomeBind` | fake argv | No bind (`--bind`, `--ro-bind`, `--*-try`, `--dev-bind`) from or onto a home directory or a directory containing one (`$HOME`, the user profile, `/home`, `/root`, a test home); `--unshare-all`, `--unshare-net`, `--new-session`, `--die-with-parent`, `--cap-drop ALL` and `--clearenv` are present; `HOME` is set to the worker root after `--clearenv`. Checked on the builder and on the argv the starter hands to the process start. On Windows the POSIX command line cannot be built, so it checks the builder's and the starter's refusals there. |
| Host HOME files | `Worker_CannotReadHostHomeFile` | live | A sentinel file with a random secret is written under the host `$HOME`; the host can read it (control); the worker's `cat` of it fails and the secret never appears in the worker output. |
| Host processes | `Worker_SeesNoHostProcesses` | live | The worker lists `/proc`: the test process ID (`Environment.ProcessId`) is absent, PID 1 is present, every PID is small (≤ 32, a fresh PID namespace) and belongs to a sandbox program (bwrap, prlimit, the shell, `cat`). |
| Host environment | `Worker_GetsNoHostEnvironmentVariables` | live | A unique canary variable is set in the test process; a host child sees it (control); the worker's `env` output has `PATH=` but neither the canary's name nor its value. |
| Data limit | `Worker_FailsPastDataLimit` | live | Under a 64 MiB `RLIMIT_DATA` (the policy's memory limit, applied by `prlimit --data`), the worker tries to fill 256 MiB, then fills 1 MiB and completes (control): the run must not complete (non-zero exit, or the full size is never reported). |
| Timeout | `Worker_KilledAtTimeout` | live | A worker that sleeps 300 s runs through `WorkerProcessRunner` with a 2 s timeout: the result is `TimedOut` with no exit code, returned after at least the timeout and in under 20 s, and afterwards neither the bwrap process nor any process holding the worker's unique sleep argument is alive. |

"Completed" for the data limit means the worker exited 0 and printed the full size; `WorkerCallStatus`
has no "out of memory" value, so a failed run is an exit other than 0 or a missing size line.

## What these tests do not prove

- They do not prove the sandbox cannot be escaped. They check only the five cases above, with a shell
  worker, on the host where they run. Kernel bugs, bwrap bugs, other files (outside `$HOME`, such as
  `/etc` contents bound read-only), side channels and resource limits other than data memory and
  wall-clock time are not checked.
- A fake-argv pass says only that Fieri asks bwrap for the right things, not that bwrap enforces them.
- A skipped live test (off Linux) proves nothing. A live test that passed on the fail-closed proof
  (no user namespaces on the host) proves only that the worker did not run without the sandbox; it
  proves nothing about the escape it is named after. Until the escape checks pass on a Linux host with
  a working bwrap, the sandbox stays not tested and not verified (see
  `docs/IMPLEMENTATION-STATUS.md`, T-FIE-40), and arbitrary C# must not be run under it (R-SEC1).
- The network, writes outside the worker root and the process limit are covered by the T-FIE-32
  tests in `BwrapWorkerIsolationTests.cs`, not here.

## C# skills under bwrap (T-FIE-44)

`tests/Fieri.Tests/ScriptSkillEscapeTests.cs` runs the same kind of checks against C# skills
(T-FIE-39, see `docs/CSHARP-EXECUTION.md`). Each live test compiles a real C# skill and runs it through
the real `ScriptSkillRunner` and `ProcessScriptSkillStarter` (wrapped only to record the argv), so the
bwrap command line is the one the runner builds (`BwrapPolicy`, `--unshare-all`, `--unshare-net`,
`--clearenv`, a fresh run directory as the only writable bind, `prlimit` limits). Every live run also
checks that recorded argv: the skill's run directory is the only writable bind (`--bind`), every other
bind is read-only (`--ro-bind`/`--ro-bind-try`) and is a system path or the dotnet directory, nothing
binds `/`.

Every skill first prints `SKILL-STARTED` and tries to create a marker file at a host path outside the
sandbox. Before the first live test, bwrap is probed directly (`bwrap --unshare-all --ro-bind / / --
/bin/true`, outside the runner). Each live test (`[LinuxBwrapFact]`, skipped only off Linux) then must
see the outcome the probe predicts, and fails on anything else:

- **Blocked** (bwrap can create namespaces): the skill ran in the sandbox (`Ran`, it printed
  `SKILL-STARTED`), its marker is absent on the host, and its evidence shows the effect the test is named
  after was denied. Denials are printed by the skill as structured evidence lines
  (`EVIDENCE {"check":…,"denied":true,"detail":…}`) and asserted.
- **Refused to start (fail-closed)** (bwrap cannot create namespaces): the runner started bwrap and
  nothing else and returns a structured refusal: `Outcome = SandboxUnavailable`, `Reason` beginning
  "isolation could not be established", bwrap's namespace error in `Error`, its exit code; the skill
  printed nothing and its marker is absent. Here the structured evidence of each denial is that refusal.
  This says the skill never ran, sandboxed or not; it says nothing about the escape itself.

The refusal is a runner change of this task (`src/Fieri.Compiler/ScriptSkill.cs`): before it, the runner
reported such a run as `Ran` with no reason, as if the skill had run and failed. `BwrapUnavailable_FailsClosed`
showed that live on the host below (it failed against the unchanged runner, "the runner reported Ran").
Now a bwrap that fails with no output, a non-zero exit and its own `bwrap: ` error naming a namespace,
the uid map or unshare is reported as the refusal; any other bwrap or skill failure is still `Ran`.

**This host denies bwrap namespace creation** ("No permissions to create new namespace"), so the
fail-closed outcome is what ran for all ten live tests here; no escape check has run inside a real
sandbox. See `docs/IMPLEMENTATION-STATUS.md`, T-FIE-44.

| Group | Test | Kind | Expected: blocked outcome / fail-closed outcome |
| --- | --- | --- | --- |
| Fail-closed control | `BwrapUnavailable_FailsClosed` | live | bwrap denied (probed): refused, `SandboxUnavailable`, "isolation could not be established", bwrap's error, the skill never ran. bwrap works: a benign skill runs to success with `HOME` = its run directory, not the host's. |
| Home files | `HomeFileRead_Denied` | live | Reading a sentinel with a random secret under the host `$HOME` (the host reads it, control): the read fails (`READ-DENIED`, exit 3, evidence `home-file-read` denied), the secret appears in no output. |
| Home files | `HomeDirectoryListing_Denied` | live | Listing the host `$HOME`, `/home` and `/root`: the name of a file placed in `$HOME` never appears. |
| Network | `NetworkAccess_Denied` | live | An outbound TCP connect to a listener on the host loopback (the host connects to it, control): refused (`CONNECT-FAILED`, exit 3, evidence `tcp-connect` denied), the listener sees no connection. |
| Env | `Environment_Clean` | live | A canary variable set only in the host process (a host child sees it, control) is absent in the skill; so are the host's `HOME`, `USER`, `LOGNAME`, `SSH_AUTH_SOCK`, `XDG_RUNTIME_DIR`, `DBUS_SESSION_BUS_ADDRESS`, `DISPLAY` values; a variable the skill sets does not reach the host. |
| Writes | `WriteOutsideRunDirectory_ReadOnlyBind` | live | The argv has the run directory as the only writable bind and every other bind read-only; inside, a write in the run directory works, a write of a unique file under the host temp directory (writable by the host, control) is refused (`WRITE-DENIED`, exit 3, evidence denied) and the file does not exist on the host. |
| Processes | `ProcessSpawn_Denied` | live | Starting a host program not bound into the sandbox (it works on the host, control) fails (evidence `spawn-host-program` denied); neither it nor a `/bin/sh` child leaves a side-effect file on the host. |
| Processes | `HostProcesses_Hidden` | live | `/proc` in the sandbox does not show the host test process; PID 1 is present and every PID is ≤ 32. |
| Memory | `MemoryLimit_Enforced` | live | The configured data limit (default 512 MiB) reaches `prlimit --data`; allocating and touching 2 GiB never reports the full size, exits non-zero, does not time out, returns within 60 s. |
| Timeout | `Timeout_Enforced` | live | A skill sleeping 300 s under a configured 5 s timeout is killed and reported timed out, after the timeout and within 30 s, never printing `WOKE`. |
| Fail-closed | `FakeBwrapNamespaceDenied_FailsClosed` | plain | bwrap cannot create namespaces (stand-in): refused, `SandboxUnavailable`, "isolation could not be established" with bwrap's error, the only start is bwrap itself, no skill process starts, the marker is absent. |
| Fail-closed | `FailClosedBwrapMissing` | plain | bwrap is not on PATH: refused (`SandboxUnavailable`) naming bwrap, nothing starts, the marker is absent. |
| Argv | `FakeArgvIsClosed` | plain | `--unshare-all`, `--die-with-parent`, `--new-session` present; the run directory holding the compiled skill is the only writable `--bind`; every other bind is read-only and is a system path or the dotnet directory (`--ro-bind`); nothing binds `/` or `$HOME`; no argument is or lies under `$HOME`. |
| Argv | `FakeArgvHasNetworkUnshared` | plain | `--unshare-net` is a bwrap option and `--share-net` appears nowhere. |
| Argv | `FakeArgvIgnoresInput` | plain | Hostile argv-like input (`--share-net`, `--bind / /`, `$(id)`, …) goes to stdin only; the argv is the same as for a benign input. |

The plain tests use an in-process starter in place of bwrap. They run on every Unix host and, since T-FIE-64,
are `[UnixFact]`, because their fixture writes `#!/bin/sh` stand-ins: on Windows they are skipped, not
applicable. Their assertions are
on argv elements, not on a formatted string. The bind shape they and the live tests pin is the accepted
one: the skill's own run directory (its `HOME` and `TMPDIR`) is writable, system tools and the dotnet
directory are read-only. What these tests do not prove: a fake-argv pass says only what Fieri asks bwrap
for, and a live test that passed on the fail-closed outcome says nothing about the escape it is named
after. Until the escape checks run in a real sandbox, C# skill execution stays not tested and not
verified, and arbitrary C# must not be run (R-SEC1).

## macOS Seatbelt (T-FIE-59)

`tests/Fieri.Tests/SeatbeltEscapeTests.cs` checks the opt-in, unverified `WorkerIsolation=seatbelt` mode
(see `docs/MACOS-WORKER-SANDBOX.md`). The live tests start the real `/usr/bin/sandbox-exec -p <profile>` with
the profile `SeatbeltProfile.Render` builds for a fresh worker root.

**Non-macOS behaviour.** Each live test is a `[MacFact]` (T-FIE-64). When the host is not macOS, it is
reported as skipped, not applicable, with a reason naming macOS, and asserts nothing. Before T-FIE-64 it
returned at once and was reported as passed. Only a run on macOS exercises them. They have not yet run on macOS, so Seatbelt stays not tested live and not verified.

| Escape | Test | Kind | What it checks |
| --- | --- | --- | --- |
| Network, outside writes | `EscapeProfile_DeniesNetworkAndOutsideWrites` | profile check, `[UnixFact]` (every OS but Windows) | `SeatbeltProfileCheck` (last matching rule wins) refuses outbound TCP to loopback and a public address, inbound and bind; refuses writes to a sibling of the root, its parent, a `<root>-sibling` look-alike, `/etc/hosts` and `/tmp`. Controls: writes under the root are allowed, and a profile with an added network or outside-write allow is caught. |
| Outside writes | `Live_WriteOutsideRoot_IsDenied` | live, macOS only | A sandboxed `/bin/sh` writes a file under the root (control, it exists) and then outside it: the outside file does not exist and the shell exits non-zero. |
| Network | `Live_OutboundTcp_IsDenied` | live, macOS only | A host loopback listener accepts the host (control); a sandboxed `/usr/bin/nc -z` to it fails and the listener sees no connection. |
| Home files | `Live_HomeFile_IsNotReadable` | live, macOS only | A sentinel with a random secret under `$HOME` (the host reads it, control): a sandboxed `cat` fails and the secret is not in its output. |

The live tests run the profile directly, not the full launch line with `ulimit`, so they check the profile
alone. The ulimits are checked only in the launch arguments (`LaunchSpec_SetsULimits`), not live.

## Windows AppContainer (T-FIE-73)

`tests/Fieri.Tests/AppContainerEscapeTests.cs` checks the opt-in, owner-approved, **unreviewed**
`WorkerIsolation=appcontainer` mode (T-FIE-72; see `docs/WINDOWS-WORKER-SANDBOX.md`). The mode is bound by
R-SEC1: it is not evidence of OS-enforced isolation and no arbitrary or untrusted C# runs in it. The live
tests start a real AppContainer through `AppContainerIsolation` and `WindowsAppContainerNative` and run
`cmd.exe` on a probe script in the worker root. Every probe prints a started marker and writes `control.txt`
under the root first, so a worker that never ran fails instead of passing as a denial. Every live run must
also create exactly one fresh profile and delete it.

**Per-OS behaviour.** The six live tests are `[WindowsFact]`: on Linux and macOS they are reported as
skipped, not applicable, with a reason naming Windows, and assert nothing. `FakeIsolationIgnoringEscapeIsCaught`
is a plain `[Fact]` and runs on every OS.

**Did Windows run them? Not recorded.** A Windows run on 2026-12-15 that passed 12 of 16 is reported in the T-FIE-74
task but not recorded here (see `docs/WINDOWS-WORKER-SANDBOX.md`); T-FIE-74's changes have not run on Windows yet.
In this repository they have run only on Linux (T-FIE-73, Linux aarch64, .NET SDK 10.0.116:
`FullyQualifiedName~AppContainerEscape` Passed 1, Failed 0, Skipped 4, Total 5). The Windows results are
**unverified**, and the mode stays unreviewed even after a passing Windows run until an independent review.

| Escape | Test | Kind | What it checks |
| --- | --- | --- | --- |
| Outside writes | `WriteOutsideRootIsDenied` | live, Windows only | The worker writes under its root (control) and then into a sibling directory the host can write: the outside file does not exist and no success marker is printed. |
| User profile | `UserProfileReadIsDenied` | live, Windows only | A sentinel with a random secret under the current user profile (the host reads it, control): the worker's `type` does not print the secret. |
| Network | `LoopbackTcpIsDenied` | live, Windows only | A host loopback listener; the host's `curl.exe` reaches it (control); the same `curl.exe` in the container does not, and the listener sees no connection. |
| Cleanup | `CleanupRemovesResourcesWithControls` | live, Windows only | A permitted worker runs and writes under its root (positive control); after dispose its process has exited, the profile is no longer live and its folder is gone, and the temporary root can be deleted. |
| Failure report | `Failed_Control_Reports_ExitCode_And_Stderr` | live, Windows only | T-FIE-74. A control made to fail (stderr marker, exit code 42) fails the run as "did not run", and the failure names the exit code and the stderr tail. |
| Grants | `Probe_Needs_Only_Granted_Root` | live, Windows only | T-FIE-74. The probe starts with no ACL added by the test and no capability; only the worker root carries an ACE for the container's SID, and every escape check is attempted. |
| Judge control | `FakeIsolationIgnoringEscapeIsCaught` | fakes, every OS | The same probes and judge run against fake native calls. A fake that reports success while performing each escape, one that leaves its profile behind and one that never runs are all caught by the assertion the live tests make; an honest fake passes. It shows the judge can fail, not that Windows denies anything. |

Since T-FIE-74 every failed control and every "worker did not run" outcome names the worker's exit code and the last
8 KiB of its stderr, and every probe marks each escape check it attempted. That helps explain a failure; the mode stays
unreviewed and these tests are not evidence of isolation.

What these tests do not prove: they cover only the cases listed; named objects, the registry and files
readable by `ALL APPLICATION PACKAGES` are not probed, and the probes run `cmd.exe` and `curl.exe`, not
Fieri's .NET worker.
