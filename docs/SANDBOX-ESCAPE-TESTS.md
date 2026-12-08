# Sandbox escape tests (T-FIE-40)

`tests/Fieri.Tests/BwrapEscapeTests.cs` checks a few specific ways a worker could escape the opt-in
`WorkerIsolation=bwrap` sandbox (T-FIE-32, see `docs/ARCHITECTURE.md`). Each live test runs a
`/bin/sh` worker under real bubblewrap, with the bwrap command line built by `IsolatedWorkerStarter`
and `BwrapPolicy` exactly as Fieri builds it, and checks what the worker could reach.

## Two kinds of test

- **Fake argv** tests build the bwrap argument list and check it. They start no sandbox and run on
  every OS in the normal `dotnet test Fieri.slnx -c Release`.
- **Live** tests start real `bwrap` (and `prlimit` inside it) and run a worker. They all use the one
  shared `[LinuxBwrapFact]` attribute, defined once in `BwrapEscapeTests.cs`. It skips a test in two
  cases only, each with a stated reason:
  - the host is not Linux: "Skipped: the host is not Linux. Live bubblewrap (bwrap) sandbox tests run
    only on Linux.";
  - the host is Linux, but bwrap reports that it cannot create a user namespace (for example
    "No permissions to create new namespace", when unprivileged user namespaces are disabled or a
    container blocks them): "Skipped: bwrap cannot create a user namespace on this host, so no sandbox
    can start here. Run the live bubblewrap tests on a Linux host with unprivileged user namespaces
    enabled. bwrap said: …" followed by bwrap's own message.

  The attribute finds this out by running a probe: it starts `/bin/sh -c "exit 0"` through bwrap,
  using the argv the real starter builds. It does not skip for any other reason. If `bwrap` or
  `prlimit` is missing, or bwrap fails for any other reason, the live tests **fail** with that
  reason. A missing sandbox is never reported as a pass.
  The fake test `LinuxBwrapFact_SkipsOnlyOffLinuxOrWithoutUserNamespaces` checks this on every OS.

**Where the live tests really run.** They run, and can pass, only on a Linux host where `bwrap` and
`prlimit` are on `PATH` and unprivileged user namespaces are enabled (for example
`kernel.unprivileged_userns_clone=1` on Debian kernels, no AppArmor restriction on `bwrap`, and not
inside a container that blocks `unshare`). On any other host they are skipped and prove nothing.

## Escapes and the tests that check them

| Escape | Test | Kind | What it checks |
| --- | --- | --- | --- |
| Host HOME files | `Bwrap_Argv_OmitsHostHomeBind` | fake argv | No bind (`--bind`, `--ro-bind`, `--*-try`, `--dev-bind`) from or onto a home directory or a directory containing one (`$HOME`, the user profile, `/home`, `/root`, a test home); `--unshare-all`, `--unshare-net`, `--new-session`, `--die-with-parent`, `--cap-drop ALL` and `--clearenv` are present; `HOME` is set to the worker root after `--clearenv`. Checked on the builder and on the argv the starter hands to the process start. On Windows the POSIX command line cannot be built, so it checks the builder's and the starter's refusals there. |
| Host HOME files | `Worker_CannotReadHostHomeFile` | live | A sentinel file with a random secret is written under the host `$HOME`; the host can read it (control); the worker's `cat` of it fails and the secret never appears in the worker output. |
| Host processes | `Worker_SeesNoHostProcesses` | live | The worker lists `/proc`: the test process ID (`Environment.ProcessId`) is absent, PID 1 is present, every PID is small (≤ 32, a fresh PID namespace) and belongs to a sandbox program (bwrap, prlimit, the shell, `cat`). |
| Host environment | `Worker_GetsNoHostEnvironmentVariables` | live | A unique canary variable is set in the test process; a host child sees it (control); the worker's `env` output has `PATH=` but neither the canary's name nor its value. |
| Data limit | `Worker_FailsPastDataLimit` | live | Under a 64 MiB `RLIMIT_DATA` (the policy's memory limit, applied by `prlimit --data`), the worker fills 1 MiB and completes (control), then tries to fill 256 MiB: the run must not complete (non-zero exit, or the full size is never reported). |
| Timeout | `Worker_KilledAtTimeout` | live | A worker that sleeps 300 s runs through `WorkerProcessRunner` with a 2 s timeout: the result is `TimedOut` with no exit code, returned after at least the timeout and in under 20 s, and afterwards neither the bwrap process nor any process holding the worker's unique sleep argument is alive. |

"Completed" for the data limit means the worker exited 0 and printed the full size; `WorkerCallStatus`
has no "out of memory" value, so a failed run is an exit other than 0 or a missing size line.

## What these tests do not prove

- They do not prove the sandbox cannot be escaped. They check only the five cases above, with a shell
  worker, on the host where they run. Kernel bugs, bwrap bugs, other files (outside `$HOME`, such as
  `/etc` contents bound read-only), side channels and resource limits other than data memory and
  wall-clock time are not checked.
- A fake-argv pass says only that Fieri asks bwrap for the right things, not that bwrap enforces them.
- A skipped live test proves nothing. The live tests prove nothing on a host where they did not run and pass. Until they pass on a Linux
  host with a working bwrap, the sandbox stays not tested and not verified (see
  `docs/IMPLEMENTATION-STATUS.md`, T-FIE-40), and arbitrary C# must not be run under it (R-SEC1).
- The network, writes outside the worker root and the process limit are covered by the T-FIE-32
  tests in `BwrapWorkerIsolationTests.cs`, not here.
