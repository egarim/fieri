# Sandbox escape tests (T-FIE-40)

`tests/Fieri.Tests/BwrapEscapeTests.cs` checks a few specific ways a worker could escape the opt-in
`WorkerIsolation=bwrap` sandbox (T-FIE-32, see `docs/ARCHITECTURE.md`). Each live test runs a
`/bin/sh` worker under real bubblewrap, with the bwrap command line built by `IsolatedWorkerStarter`
and `BwrapPolicy` exactly as Fieri builds it, and checks what the worker could reach.

## Two kinds of test

- **Fake argv** tests build the bwrap argument list and check it. They start no sandbox and run on
  every OS in the normal `dotnet test Fieri.slnx -c Release`.
- **Live** tests start real `bwrap` (and `prlimit` inside it) and run a worker. They all use the one
  shared `[LinuxBwrapFact]` attribute, defined once in `BwrapEscapeTests.cs`. It skips a test only
  when the host is not Linux, with the reason "Skipped: the host is not Linux. Live bubblewrap (bwrap)
  sandbox tests run only on Linux." On Linux it never skips, so it cannot be used to disable the live
  tests there. The fake test `LinuxBwrapFact_SkipsOnlyOffLinux` checks this on every OS, and that each
  of the five live tests carries this attribute and no other.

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
