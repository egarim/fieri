# Windows worker limits (WorkerIsolation=jobobject)

T-FIE-42. An opt-in mode that runs the Fieri worker in a Windows Job Object. It sets resource
limits on the worker. **These are limits, not a sandbox.** A Job Object does not restrict the file
system, the network, the registry or the rights of the user running Fieri. No untrusted code is
isolated by this mode, and none may run under it outside the existing gates (R-SEC1).

## Turning it on

```
FIERI_WORKER_ISOLATION=jobobject
fieri worker-call --worker-isolation jobobject <message>
```

When `FIERI_WORKER_ISOLATION` is unset or empty, the mode is `default`, as before, and no Job Object
is created. The accepted values are `default`, `mxc`, `bwrap` and `jobobject`. Any other value is
rejected.

## The limits

The job takes its values from `WorkerProcessLimits` (default: 64 processes, 512 MiB). With a memory
limit of M bytes and an active-process limit of P, the job's `JOBOBJECT_EXTENDED_LIMIT_INFORMATION`
sets:

| Limit | Flag | Value | Effect |
|---|---|---|---|
| Memory | `JOB_OBJECT_LIMIT_PROCESS_MEMORY` | `ProcessMemoryLimit = M` | Each process in the job can commit at most M bytes. A commit past M fails. The job reports the failure and Fieri then terminates every process in the job with exit code `0xF1E20042` (`JobObject.MemoryLimitExitCode`). |
| Active processes | `JOB_OBJECT_LIMIT_ACTIVE_PROCESS` | `ActiveProcessLimit = P` | At most P processes are in the job at once, the worker included. Starting a (P+1)th process fails. |
| Kill on close | `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` | n/a | When the job's last handle is closed (the worker is disposed, or Fieri exits), Windows terminates the worker and all its children. |

No other limit is set. There is no CPU-time, working-set, job-wide memory or I/O limit.

## How it works

- `src/Fieri.Core/JobObjectIsolation.cs` declares its kernel32 calls by P/Invoke:
  `CreateJobObjectW`, `SetInformationJobObject`, `AssignProcessToJobObject`,
  `QueryInformationJobObject`, `TerminateJobObject`, `CreateIoCompletionPort`,
  `GetQueuedCompletionStatus` and `PostQueuedCompletionStatus`. No package is referenced.
- `JobObject.ToLimitInformation` maps `WorkerProcessLimits` to the limit structure. It is pure data
  and is tested on every platform.
- `IsolatedWorkerStarter` checks the platform, builds the worker policy for its limits and timeout,
  creates the job, starts the worker and assigns it to the job. If the assignment fails, the worker
  is killed and the start throws. The worker root is validated but **not** enforced: the worker can
  still read and write anything its user can.

## Refusal and no fallback

On any host that is not Windows, `WorkerIsolation=jobobject` is refused before any worker process
starts. The refusal names jobobject and Windows. Fieri does not fall back to the default launcher,
bwrap or MXC on any platform.

## Known limits of the limits

- The worker is started and then assigned to the job. The process runs for a short time before it is
  in the job. Fieri's own worker starts no child processes at startup, but a process started in that
  window would be outside the job.
- A process that is already in another job that forbids nesting cannot be assigned. The start then
  fails, and the worker is not left running.
- The memory limit counts committed memory per process, not the whole job's total.

## Verification state

The parse, refusal, default-path and mapping tests run on every platform in
`tests/Fieri.Tests/JobObjectWorkerLimitsTests.cs`; `Refuses_JobObject_OnNonWindows` checks that
no plain, bwrap or MXC launch is attempted and returns without asserting on Windows. The five live
tests (process cap, memory termination, kill on close, `JobObject_HasKillOnCloseAndLimits` reading
the limits back from the OS, and `LiveCaps_KillWorker_WhenLimitsExceeded` ending a worker and its
child under both caps) run only on Windows and are skipped elsewhere with the reason. They have
not been run on Windows yet. A person has to run them on a Windows machine before Windows is recorded
as verified in docs/IMPLEMENTATION-STATUS.md or docs/VERIFICATION-MATRIX.md (R-EVID1).
