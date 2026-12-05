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

## Trust model

The trusted host may execute only registered capabilities that are explicitly allowed for a plan. The executor validates the complete plan before invoking the first capability, so a later denied step cannot follow an earlier side effect. Capability metadata is descriptive and does not grant permission.

The current host must not accept hostile C# or treat compiler diagnostics as containment. General C# execution belongs in a separate OS-enforced worker with bounded IPC, resource limits and process-tree cleanup. That worker is intentionally disabled until independently verified.

## Target flow

```text
proposal -> immutable snapshot -> static analysis -> preflight authorization
         -> effect-aware optimization -> governed execution -> evidence
         -> independent postcondition verification -> candidate review/storage
```

Each arrow is a separate contract. Optimization must preserve observable effects. Verification must bind to the execution identity and environment, and a candidate must never approve itself. Durable memory is an approved, revocable artifact—not proof merely because a fingerprint matches.

## Out of scope for the current release

MCP and named ecosystem adapters, arbitrary C# execution, OS sandboxing, a trust anchor for approved memory (the skill store checks that different keys were used, not whose keys they are), semantic code fixes, production-grade resource governance and comparative performance claims are roadmap items. See [ROADMAP.md](ROADMAP.md).
