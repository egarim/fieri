# Software factory handover

## Priority order

1. Consolidate the executor and its contracts into the single authoritative execution path. Keep whole-plan validation, explicit capability authorization, cancellation, failure semantics and structured evidence consistent across CLI and library callers.
2. Integrate the CLI with that same path, including stable structured errors, bounded inputs, immutable plan snapshots and a capability registration boundary. Add negative-path tests before adding new capabilities.
3. Bind verification to an execution fingerprint, environment and reviewer provenance. Keep verification independent; a plan, executor or candidate must not certify itself.
4. Add reproducible benchmarks before making efficiency claims. Compare conventional tool calls with typed capabilities and compiled plans on identical models and held-out tasks; report correctness, tokens, latency, retries, cost and side effects.
5. Only then pursue semantic lowering, effect-aware optimization, durable memory, MCP adapters and an OS-isolated script worker.

## Research principles
Intelligence generates behavior; deterministic mechanisms analyze, optimize and execute it; independent mechanisms verify consequences. Do not repeatedly spend cognitive resources on problems that can become validated reusable mechanisms.

## Milestones
1. Typed capability registry and deterministic plan executor; deny unknown capabilities; cancellation and structured evidence.
2. Roslyn syntax/semantic diagnostics and code fixes; separate static analysis from environmental preflight.
3. Restricted C# frontend and declarative JSON plan; general C# only in an isolated worker. Never treat AssemblyLoadContext or analyzers as security boundaries.
4. Effect-aware optimization; no reordering or caching of unproven effects.
5. Independent postcondition verification and content-addressed procedural memory; no self-approval.
6. MCP discovery and typed bindings; optional Creatura, Sentiora, Telekinesis, Unisono and Cielo adapters.

## Acceptance gates
Clean restore/build/test on Windows, Linux, macOS x64/ARM64 where runners exist. Record commit SHA, SDK, commands, logs and actual test counts. Test denied capabilities, malformed plans, cancellation, failures, resource limits, path traversal and isolation escapes. Do not execute untrusted C# until isolation is independently verified. Benchmark same models/tasks against conventional tool calls, recording correctness, tokens, latency, retries and side effects. Hold out evaluation tasks. Report missing platforms and failed tests explicitly.

## Attribution and licensing
Preserve actual author and AI-assistance provenance. Record public tutorials, experiments and community impact for MVP evidence; never manufacture contribution metrics. Confirm LLC legal identity, IP assignments and lawyer-reviewed CLA before accepting external code.

## Factory prompt

> Continue Fieri from the current repository state. Treat the existing source and tests as the authority for what is implemented, and preserve attribution to Jose Manuel Ojeda (Joche Ojeda), `egarim`, plus accurate AI-assistance provenance. Work documentation-first when describing scope, and label every item as implemented, partial, planned or blocked.
>
> First consolidate the executor as the one authoritative path for plan validation, capability authorization, cancellation, failure handling and structured evidence. Integrate the CLI with that path and add tests for malformed plans, denied capabilities, duplicate IDs, cancellation, capability failure, bounded inputs and stable error output. Do not introduce arbitrary C# execution or claim that Roslyn, analyzers or `AssemblyLoadContext` provide isolation.
>
> Next define execution identity and independent verification boundaries, then build a reproducible benchmark harness. Benchmark identical tasks and models across conventional tool calls, typed capabilities and compiled plans, including correctness, tokens, inference calls, retries, latency, cost and side effects, with held-out evaluation tasks. Report raw results, environment, commit SHA and limitations; do not claim improvement without measurements.
>
> Keep optimization identity-only until effect and dependency proofs exist. Keep durable memory candidate-only until approval, provenance, revocation and replay validation exist. Keep the script worker disabled until OS-enforced isolation and escape tests pass independently. Run restore, build and test on every available platform, record exact counts and failures, and commit only work that passes the relevant acceptance gates.
