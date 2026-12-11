# Roadmap

- M0: clean build and independently rerun existing tests; correct any API or dependency errors.
- M1: immutable validated plan snapshots, strict bounded input, capability schemas, structured diagnostics, REPL, effect metadata and trusted capability adapters.
- M2: Roslyn semantic analyzers and code fixes; restrict reference/source resolvers; isolated compilation for hostile input; lower supported C# to IR; reject unsupported constructs.
- M3: effect-aware optimizer, explicit dependencies, cancellation and timeouts, independent verification bound to execution identity and environment.
- M4: OS-isolated JIT worker, authenticated bounded IPC, process-tree cleanup, platform security tests; keep disabled until independently verified.
  - Exists now, opt-in and unreviewed: a Linux bwrap worker sandbox (`WorkerIsolation=bwrap`, T-FIE-32), off by default, with no fallback, running work in it is reachable from code only, with no CLI command or MCP tool that runs a plan, a skill or C# inside it; the one CLI contact is the `fieri worker-call --worker-isolation bwrap` diagnostic, which sends the sandboxed worker a single trusted `echo` request.
  - Exists now, opt-in and unreviewed: a C# skill runner (`ScriptSkillRunner`, T-FIE-39, [CSHARP-EXECUTION.md](CSHARP-EXECUTION.md)) that runs only inside bwrap after approval and input checks, disabled by default and reachable from code only, with no CLI command or MCP tool.
  - Still open: an independent review of the bwrap sandbox and the C# skill runner. Until it passes, both stay off by default and neither is described as verified or secure.
- M5: durable candidate memory, approval provenance, revocation, replay validation, MCP adapters and optional ecosystem integrations.
- M6: reproducible comparative benchmarks and independently evaluated analyzer improvement.
  - Exists now: `fieri bench --direct` (T-FIE-57) runs the self-check plan's commands directly and sets their median against the self-check case's median.
  - Still open, a known gap: a trustworthy `bench --direct` overhead measurement, with warm, repeated samples on more than one machine and the TRX logger the Fieri side adds to the test step accounted for. Until then the overhead figure is one cold sample and is not a performance claim.

No release or production claim until relevant gates pass. No arbitrary script execution in the trusted host.
