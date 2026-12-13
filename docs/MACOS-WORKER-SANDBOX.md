# macOS worker sandbox: WorkerIsolation=seatbelt (T-FIE-59)

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

**Status: implemented, unverified.** This mode has not been reviewed by anyone independent of the code,
and no live Seatbelt test has been seen to pass on macOS. It stays **unverified until an independent
review** has checked the profile and run the live escape tests on macOS. Until then it is not a security
boundary for untrusted code, and arbitrary or untrusted C# must not run under it (R-SEC1).

## What it is

`WorkerIsolation=seatbelt` starts the worker under the macOS Seatbelt sandbox, through
`/usr/bin/sandbox-exec -p <profile>`, with an SBPL profile Fieri renders itself from the worker policy
(`SeatbeltProfile.Render` in `src/Fieri.Core/SeatbeltIsolation.cs`):

- `(deny default)`: everything is denied unless a later rule allows it.
- Process start, signals and process information within the sandbox, `sysctl` reads, POSIX shared memory
  and a short list of Mach services (`SeatbeltProfile.MachServices`) are allowed, as a .NET worker needs.
- Reading files is allowed except under `/Users` and `$HOME`; the worker root and the worker's own install
  directories are readable again.
- Writing is allowed **only beneath the worker root** (`(allow file-write* (subpath "<root>"))`) and to
  `/dev/null`. No other path has a write allow rule.
- `(deny network*)` is the last rule, so no earlier rule can let the network back in.

The worker root must be a dedicated directory: a root that is or contains `/`, `/Users`, `/System`,
`/Library`, `/Applications`, `/usr`, `/bin`, `/sbin`, `/etc`, `/private`, `/var`, `$HOME`, or that holds a
quote, backslash or control character, is refused.

The launch line (`SeatbeltProfile.ToArguments`) clears the host environment with `/usr/bin/env -i`, sets
`HOME` and `TMPDIR` to the worker root, then runs
`/bin/sh -c 'ulimit -f 2097152 && ulimit -u <N> && exec "$0" "$@"'` before the worker:

- `ulimit -f 2097152`: the maximum file size, 1 GiB in 512-byte blocks (`SeatbeltProfile.MaxFileSizeBlocks`).
- `ulimit -u <N>`: the process count, the policy's `MaxProcesses` (64 by default). On macOS this limit
  counts every process of the user, not only the worker's, so a worker that forks may fail where the user
  already runs more than N processes. The .NET worker uses threads and does not fork.

Memory is not limited: macOS does not enforce `RLIMIT_DATA` or `RLIMIT_AS` in a way the worker can rely on.

## Off by default

The default isolation mode is unchanged. Seatbelt runs only when asked for, with
`fieri worker-call --worker-isolation seatbelt ...` or `FIERI_WORKER_ISOLATION=seatbelt`.

## Only trusted workers

Seatbelt mode refuses a worker the policy does not mark trusted: `SeatbeltIsolation` takes
`workerTrusted`, which is false unless the caller says otherwise, and the refusal says "the worker must be
trusted". `fieri worker-call` marks only its own echo worker trusted. Running untrusted programs under this
mode is not allowed (R-SEC1).

## Refuses off macOS, with no fallback

On any host that is not macOS, seatbelt mode refuses (`worker-call` exits 3 with
`SeatbeltIsolation.NotMacOSRefusal`, which names seatbelt and macOS). It does not fall back to bwrap, MXC, a
Job Object or a plain process: nothing else is tried, and the worker is not started. The refusal on a
non-macOS host comes before the trust check and before the worker root is looked at.

## Tests

- `tests/Fieri.Tests/SeatbeltWorkerIsolationTests.cs`: the profile (`(deny default)`, `(deny network*)`, no
  write allow outside the root), the non-macOS refusal without fallback, the untrusted refusal with macOS
  simulated, and the ulimits in the launch arguments. Fakes only; no process starts.
- `tests/Fieri.Tests/SeatbeltEscapeTests.cs`: the profile check against outbound TCP and outside writes on
  every Unix host (`[UnixFact]`), and live `sandbox-exec` tests on macOS only. See `docs/SANDBOX-ESCAPE-TESTS.md`.
- `tests/Fieri.Tests/CliWorkerCallUsageTests.cs`: `--worker-isolation seatbelt` is a known mode and, off
  macOS, exits 3 naming seatbelt and macOS rather than printing the unknown-mode usage error.

## What is not known

- Whether `sandbox-exec` (deprecated by Apple, still shipped) enforces the profile as written on current
  macOS releases, and whether the .NET worker starts under it at all: the Mach service list is a guess.
- No live test has run: the tests were run on Linux only, where the live tests (`[MacFact]` since T-FIE-64) are
  skipped, not applicable.
- `SeatbeltProfileCheck` reads Fieri's own profile text with a last-match-wins rule; it is not Seatbelt and
  says nothing about what macOS enforces.
