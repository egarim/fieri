# Architecture and trust boundaries

## Purpose

Fieri separates cognitive generation from deterministic execution. An upstream agent may propose a plan; Fieri is responsible for parsing, analyzing, authorizing, executing and recording the result. The design goal is to make behavior inspectable and reusable without making unsupported security claims.

## Current implementation

```text
JSON plan -> PlanCodec -> analyzers -> Executor -> evidence
C# source -> Roslyn diagnostics --------------------^ (analysis only)
```

- `Fieri.Core` contains plans, fingerprints, capability execution, evidence, verification contracts, optimization contracts, memory contracts (the in-memory candidate store and, since T-FIE-18, the append-only `SkillStore` with its file (`FileSkillStore`) and in-memory (`MemorySkillStore`) forms, whose approvals require a review signed by a key other than the run's; see [SKILL-STORE.md](SKILL-STORE.md)) and the fail-closed script-worker placeholder.
- `Fieri.Compiler` currently performs Roslyn compilation diagnostics only.
- `Fieri.Cli` exposes `run` and `analyze`. Its built-in runtime capability is the trusted `echo` capability.
- `Fieri.Tests` covers the clean baseline, CLI behavior, authorization ordering, cancellation-related boundaries, failure stopping, fingerprint checks and the disabled worker.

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
