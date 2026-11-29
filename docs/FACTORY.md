# Software factory handover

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
