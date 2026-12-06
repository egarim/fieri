# Architecture and trust boundaries

## Purpose

Fieri separates cognitive generation from deterministic execution. An upstream agent may propose a plan; Fieri is responsible for parsing, analyzing, authorizing, executing and recording the result. The design goal is to make behavior inspectable and reusable without making unsupported security claims.

## Current implementation

```text
JSON plan -> PlanCodec -> analyzers -> Executor -> evidence
C# source -> Roslyn diagnostics --------------------^ (analysis only)
```

- `Fieri.Core` contains plans, fingerprints, capability execution, evidence, verification contracts, optimization contracts, memory contracts (the in-memory candidate store and, since T-FIE-18, the append-only `SkillStore` with its file (`FileSkillStore`) and in-memory (`MemorySkillStore`) forms, whose approvals require a review signed by a key other than the run's; see [SKILL-STORE.md](SKILL-STORE.md)), the optional length-framed worker protocol (since T-FIE-21) and the fail-closed script-worker placeholder.
- `Fieri.Compiler` currently performs Roslyn compilation diagnostics only.
- `Fieri.Cli` exposes `run`, `analyze` and the opt-in `worker` command. Its built-in runtime capability is the trusted `echo` capability.
- `Fieri.Tests` covers the clean baseline, CLI behavior, authorization ordering, cancellation-related boundaries, failure stopping, fingerprint checks, the worker protocol and the disabled script worker.

### Optional worker process (T-FIE-21)

`fieri worker --token <token>` hosts a length-framed JSON protocol over stdin/stdout: a 4-byte little-endian unsigned length prefix followed by that many UTF-8 bytes of JSON. Each request carries a per-session token, an id and a capability call. The token is checked before the capability is resolved or executed; a declared length above the configured 1 MiB limit is refused from the prefix alone, before any payload is read or parsed. `WorkerConfiguration.Default` is disabled, and `PlanExecutor` starts a worker only through an explicitly enabled `WorkerProcessManager`, so ordinary runs start no worker process. `ProcessWorkerLauncher` is the launcher that starts `fieri worker --token <token>` as a separate process when a caller does enable it.

The worker process is not a sandbox. Untrusted code must run only under OS-enforced isolation. The worker handles only host-registered trusted capabilities such as `echo`; it does not compile or run C#, and its token is a per-session protocol check, not authentication of a person.

### Worker call timeout and process-tree cleanup (T-FIE-23)

`WorkerProcessRunner` (in `src/Fieri.Core/WorkerExecution.cs`) runs one worker process per call: it optionally writes one framed request, reads at most one framed response and waits for the worker to exit, all under a per-call timeout. The timeout is resolved by `WorkerExecutionOptions.ResolveTimeout`: the call's timeout, else `WorkerExecutionOptions.CallTimeout`, else the 30 second `DefaultCallTimeout`. A timeout returns `WorkerCallStatus.TimedOut`; caller cancellation is rethrown, not reported as a timeout.

Processes are started through the internal `WorkerProcessTree`, which `ProcessWorkerLauncher` uses too. On Linux it launches the worker through `setsid`, so the worker's PID is also its session and process-group id. On every way out of a call (timeout, exit, cancellation, failure) and on disposal of a launched worker, it kills the live tree with `Process.Kill(entireProcessTree: true)` and then kills every non-zombie process whose `/proc/<pid>/stat` session is the worker's PID, re-checking the session just before each kill and never touching the host's own session. That reaches children orphaned after a clean exit, which a parent-child tree walk can no longer find. A descendant that calls `setsid` itself leaves the session and is not tracked; without `setsid` (non-Linux) only the live tree is killed. This is cleanup, not an isolation boundary (R-SEC1), and time is the only resource limit.

### Failure detail in Process.Run evidence (T-FIE-20)

When a `Fieri.Process.Run` step fails, `FailureOutput.Parse` (in `src/Fieri.Core/FailureEvidence.cs`) reads the tool's captured output. For `dotnet test` it lists every failing test's full name with the file and line of its assertion frame; for `dotnet build` it takes the first compiler error's file, line, column, code and message. The result is written as the step's `failureDetail` (documented in `docs/evidence-schema.json` under `$defs/failureDetail`). It is additive: the step's `error` text and other fields are unchanged, and when the output names no test or compiler error the field is absent and `error` remains the explanation. The parser only reads text; it runs nothing.

### Process test filter (T-FIE-24)

A `fieri run --policy` file may opt in to one filtered `dotnet test` step. Two optional booleans, both false by default, control it:

```json
{
  "allowedCapabilities": ["Fieri.Process.Run"],
  "writeRoots": ["."],
  "network": false,
  "trustedRepository": true,
  "allowTestFilter": true
}
```

The policy must set `allowTestFilter` to true **and** declare `trustedRepository` true. A policy that allows the filter but does not declare the repository trusted refuses the step with a reason saying the repository must be declared trusted. A policy without `allowTestFilter` refuses any test filter, and a run without any `--policy` refuses one too: the allowance is opt-in. With the allowance, a `dotnet test` step must be exactly `dotnet test <project> --filter <value>`: exactly one `--filter`, no other arguments (`--logger`, `--configuration`, `--settings`, `--no-build`, `--blame`, a bare `--` or a second positional argument are all refused), and the value must be one of four forms:

- `Category!=Name`
- `Category=Name`
- `FullyQualifiedName~Name`
- `FullyQualifiedName=Ns.Class.Method`

`Name` matches `[A-Za-z0-9_.]+`. Values outside those forms — for example `Category!=Live&Category=Unit`, `Name~Foo`, `Category=Live|Category=Unit`, an empty `Category=`, `FullyQualifiedName~Fieri Tests` or `FullyQualifiedName~A;B` — are refused before the process runner is invoked, and the reason names the step, the offending value and the four forms. The joined `--filter=value` form, a filter value starting with `-`, no filter, and more than one filter are refused too. `examples/test-filter.json` and `examples/test-filter-policy.json` show an authorized plan.

This is an allow-list check in the trusted host, not an OS boundary. It does not relax R-SEC1: the step still runs only the repository's own reviewed tests, in a project that must resolve inside the working directory. It does not make untrusted or external code safe to run, and it adds no sandbox, no resource limit and no new isolation. Arbitrary code still runs only under independently verified OS-enforced isolation, which does not exist here.

## Trust model

The trusted host may execute only registered capabilities that are explicitly allowed for a plan. The executor validates the complete plan before invoking the first capability, so a later denied step cannot follow an earlier side effect. Capability metadata is descriptive and does not grant permission.

The current host must not accept hostile C# or treat compiler diagnostics as containment. General C# execution belongs in a separate OS-enforced worker with bounded IPC, resource limits and process-tree cleanup. That worker is intentionally disabled until independently verified. The per-call timeout and process-tree cleanup of T-FIE-23 are pieces of that, not the OS-enforced isolation itself.

## Target flow

```text
proposal -> immutable snapshot -> static analysis -> preflight authorization
         -> effect-aware optimization -> governed execution -> evidence
         -> independent postcondition verification -> candidate review/storage
```

Each arrow is a separate contract. Optimization must preserve observable effects. Verification must bind to the execution identity and environment, and a candidate must never approve itself. Durable memory is an approved, revocable artifact—not proof merely because a fingerprint matches.

## Out of scope for the current release

MCP and named ecosystem adapters, arbitrary C# execution, OS sandboxing, a trust anchor for approved memory (the skill store checks that different keys were used, not whose keys they are), semantic code fixes, production-grade resource governance and comparative performance claims are roadmap items. See [ROADMAP.md](ROADMAP.md).
