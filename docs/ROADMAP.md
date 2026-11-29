# Roadmap

- M0: clean build and independently rerun existing tests; correct any API or dependency errors.
- M1: immutable validated plan snapshots, strict bounded input, capability schemas, structured diagnostics, REPL, effect metadata and trusted capability adapters.
- M2: Roslyn semantic analyzers and code fixes; restrict reference/source resolvers; isolated compilation for hostile input; lower supported C# to IR; reject unsupported constructs.
- M3: effect-aware optimizer, explicit dependencies, cancellation and timeouts, independent verification bound to execution identity and environment.
- M4: OS-isolated JIT worker, authenticated bounded IPC, process-tree cleanup, platform security tests; keep disabled until independently verified.
- M5: durable candidate memory, approval provenance, revocation, replay validation, MCP adapters and optional ecosystem integrations.
- M6: reproducible comparative benchmarks and independently evaluated analyzer improvement.

No release or production claim until relevant gates pass. No arbitrary script execution in the trusted host.
