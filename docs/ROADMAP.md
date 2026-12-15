# Roadmap

- M0: clean build and independently rerun existing tests; correct any API or dependency errors.
- M1: immutable validated plan snapshots, strict bounded input, capability schemas, structured diagnostics, REPL, effect metadata and trusted capability adapters.
- M2: Roslyn semantic analyzers and code fixes; restrict reference/source resolvers; isolated compilation for hostile input; lower supported C# to IR; reject unsupported constructs.
- M3: effect-aware optimizer, explicit dependencies, cancellation and timeouts, independent verification bound to execution identity and environment.
- M4: OS-isolated JIT worker, authenticated bounded IPC, process-tree cleanup, platform security tests; keep disabled until independently verified.
  - Exists now, opt-in and unreviewed: a Linux bwrap worker sandbox (`WorkerIsolation=bwrap`, T-FIE-32), off by default, with no fallback, running work in it is reachable from code only, with no CLI command or MCP tool that runs a plan, a skill or C# inside it; the one CLI contact is the `fieri worker-call --worker-isolation bwrap` diagnostic, which sends the sandboxed worker a single trusted `echo` request.
  - Exists now, opt-in and unreviewed: a macOS Seatbelt worker mode (`WorkerIsolation=seatbelt`, T-FIE-59, [MACOS-WORKER-SANDBOX.md](MACOS-WORKER-SANDBOX.md)), off by default, trusted workers only, refusing with no fallback off macOS; its only CLI contact is the `fieri worker-call --worker-isolation seatbelt` diagnostic, and no live test has run on macOS (R-SEC1).
  - Exists now, opt-in and unreviewed: a Windows Job Object worker mode (`WorkerIsolation=jobobject`, T-FIE-42, [WINDOWS-WORKER-LIMITS.md](WINDOWS-WORKER-LIMITS.md)) that sets process, memory and kill-on-close limits, not a sandbox, off by default and refusing with no fallback off Windows; its only CLI contact is the `fieri worker-call --worker-isolation jobobject` diagnostic, and its live tests have not run on Windows (R-SEC1).
  - Exists now, opt-in and unreviewed: a C# skill runner (`ScriptSkillRunner`, T-FIE-39, [CSHARP-EXECUTION.md](CSHARP-EXECUTION.md)) that runs only inside bwrap after approval and input checks, disabled by default and reachable from code only, with no CLI command or MCP tool.
  - Still open: an independent review of the bwrap sandbox, the Seatbelt and Job Object modes and the C# skill runner (R-SEC1). Until it passes, all stay off by default and none is described as verified or secure.
- M5: durable candidate memory, approval provenance, revocation, replay validation, MCP adapters and optional ecosystem integrations.
- M6: reproducible comparative benchmarks and independently evaluated analyzer improvement.
  - Exists now: `fieri bench --direct` (T-FIE-57) runs the self-check plan's commands directly and sets their median against the self-check case's median.
  - Exists now: since T-FIE-61 `bench --direct` times alternating Fieri/direct pairs with the TRX logger on both sides and reports `overhead.paired` with `noiseMs` and a verdict (`too-few-samples`, `within-noise`, `overhead`, `faster`). One real paired run (5 pairs, one machine) gave `within-noise`.
  - Exists now: `fieri bench-summary` (T-FIE-62) summarises saved paired runs per `sdk`/`os`/`arch`/`machine` group and overall (`mixed` when groups disagree). It is read-only and runs nothing; summarising more than one real machine waits for those runs.
  - Still open, a known gap: a `bench --direct` overhead measurement on more than one machine, with enough pairs to set an overhead figure smaller than the build-and-test noise. Until then no overhead figure is a performance claim.

No release or production claim until relevant gates pass. No arbitrary script execution in the trusted host.
