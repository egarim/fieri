# Spike: Fieri's worker inside Microsoft Execution Containers (MXC) (T-FIE-30)

Status: spike. **No OS-enforced isolation is verified.** No finding in this document came from a
real MXC run: no MXC launcher, SDK or package was installed or executed while writing it. The run
environment had no network access, so no MXC documentation or release could be downloaded. Every
statement about MXC itself is therefore marked **unverified**. Statements about Fieri's own code
are **verified** by the tests named next to them. Fieri still runs no untrusted or model-generated
C# by any path, including this one (R-SEC1).

## Questions and findings

| # | Question | Finding | State | Source |
|---|----------|---------|-------|--------|
| 1 | Does MXC have a .NET-callable SDK? | Not established. No MXC NuGet package or managed API was found or used; Fieri takes no package reference to MXC. | unverified | No MXC source available in this run; Fieri.Core.csproj has no MXC reference |
| 2 | Does MXC have a CLI Fieri can call? | Assumed, not shown. Fieri calls an external executable as `<launcher> run --policy <file> -- <worker command> --token <token>`. The executable name `mxc` and this command line are Fieri's guesses. | unverified | `ExternalMxcLauncher` in `src/Fieri.Core/WorkerIsolation.cs`; no real MXC CLI was run |
| 3 | Which MXC backends run on Linux? | Not established. No backend list could be read or tested. A Linux backend would need namespaces, cgroups v2 and seccomp/Landlock (or equivalent) to enforce the policy below; whether MXC ships one is unknown. | unverified | No MXC source available in this run |
| 4 | What JSON policy would Fieri emit? | The document under "Policy Fieri emits", built only from Fieri's `WorkerPolicy` object. | verified (Fieri side only) | `MxcWorkerIsolationTests.Mxc_mode_passes_policy_built_from_worker_policy` |
| 5 | Does MXC accept that policy schema? | Unknown. The schema is Fieri's proposal, not MXC's documented format. | unverified | No real MXC run |
| 6 | Does Fieri refuse when MXC is absent, with no fallback? | Yes: `WorkerIsolation=mxc` without a launcher returns a refusal naming MXC as absent, starts no process and does not fall back to the plain launcher. The CLI exits 3 with the refusal on stderr. | verified | `Mxc_mode_refuses_when_launcher_absent`, `Cli_mxc_without_launcher_exits_nonzero` |
| 7 | Is the default mode unchanged? | Yes: with `WorkerIsolation` unset the plain launcher is used and the MXC locator and launcher are never touched. `WorkerProcessLimitTests` and `WorkerProcessTimeoutTests` pass unmodified. | verified | `Default_mode_never_calls_launcher` and the full test run |
| 8 | Is a traversing or linked worker root refused before any launcher? | Yes: a root with a `..` segment, or one that resolves through a symbolic link, is refused before the locator and launcher run, and the refusal names the path. | verified | `Mxc_policy_refuses_traversal` |
| 9 | Does a worker under MXC get OS-enforced isolation? | **Not verified.** Nothing in Fieri checks that a launcher enforces the policy; a launcher that ignored it would still be called. | unverified | No real MXC run |

## How the mode is selected

- `FIERI_WORKER_ISOLATION=mxc` in the environment, or `--worker-isolation mxc` on
  `fieri worker-call`, selects the mode. Unset, empty or `default` keeps the unchanged default.
  Any other value is refused (exit code 2).
- The launcher is found at runtime: the path in `FIERI_MXC_LAUNCHER`, else an executable named
  `mxc` on a fully qualified `PATH` entry. Relative `PATH` entries are ignored, so a planted `mxc`
  in the working directory is never selected, and on Unix the chosen file must have an execute bit.
  There is no NuGet dependency, no network install and no bundled binary.
- `IsolatedWorkerStarter` (in `src/Fieri.Core/WorkerIsolation.cs`) builds the `WorkerPolicy` first,
  then looks for a launcher, then passes `MxcPolicy.ToJson(policy)` to it. A refusal at any step
  starts no process.
- `ExternalMxcLauncher` writes that JSON to `policy.json` inside a fresh `fieri-mxc-<guid>`
  directory under the temp path. On Unix the directory is created with mode 0700 and the file with
  mode 0600, so other local users cannot read the worker's allowed root. The directory is deleted
  when the worker is disposed, and also when the launcher fails to start. Proven by
  `External_launcher_writes_policy_owner_only_and_removes_it` and
  `External_launcher_removes_policy_when_start_fails` (with a fake shell-script launcher, not MXC).

## Policy Fieri emits

`WorkerPolicy.Build` takes the worker root, the worker's `WorkerExecutionOptions` (for the timeout)
and `WorkerProcessLimits` (default 64 processes, 512 MiB). `MxcPolicy.ToJson` turns it into this
shape, here for root `/srv/fieri-work` with the default limits and the default 30 second timeout:

```json
{
  "version": 1,
  "filesystem": {
    "allowedRoots": [
      { "path": "/srv/fieri-work", "access": "readwrite" }
    ],
    "denyOther": true
  },
  "network": { "allow": false },
  "process": {
    "maxProcesses": 64,
    "maxMemoryBytes": 536870912
  },
  "timeoutMs": 30000
}
```

`allowedRoots[0].path`, `process.maxProcesses`, `process.maxMemoryBytes` and `timeoutMs` are
compared field by field with the `WorkerPolicy` object in the tests. `denyOther` and `network.allow`
are fixed values that state Fieri's intent; whether MXC understands any of these keys is unverified.

## What would verify isolation

Only a real run on a host with MXC installed could move any row above from unverified: run
`fieri worker-call` under `FIERI_WORKER_ISOLATION=mxc` with the real launcher, then show from inside
the worker that a path outside `allowedRoots`, a network connection, more than `maxProcesses`
processes and more than `maxMemoryBytes` of memory are each denied by the OS. Until that evidence
exists and is reviewed independently, the worker process is not a sandbox and untrusted code must
run only under OS-enforced isolation, which Fieri does not yet have.
