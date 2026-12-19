# Repository audit and evidence record

## Scope

This record follows the technical review of `egarim/fieri` and the source available on the `main` branch at commit `62ca965ba265c4f12e95ab440be7119cabefeed3`, reviewed 1 December 2026. It is a documentation audit, not a security certification or independent validation.

## Findings

### Evidenced in source and tests

- The solution targets .NET 10 and is divided into Core, Compiler, CLI and Tests.
- `Executor` validates all step IDs and allowed capabilities before invoking capabilities, supports cooperative cancellation, and emits success/failure evidence.
- `PlanCodec` bounds JSON depth and plan length and computes a SHA-256 fingerprint.
- Roslyn diagnostics are exposed through the CLI; source is not executed.
- The CLI runs the trusted `echo` example and returns structured JSON.
- Verification, memory and optimization are contracts or preliminary implementations, not complete governance systems.
- `DisabledScriptWorker` fails closed, so arbitrary script execution is not available through the script worker.
- An opt-in, unreviewed Linux bwrap worker sandbox exists in code (`WorkerIsolation=bwrap`, T-FIE-32, `IsolatedWorkerStarter`). It is off by default. Running work in it is reachable from code only: no CLI command or MCP tool runs a plan, a skill or C# inside it. The one CLI contact is the `fieri worker-call --worker-isolation bwrap` diagnostic, which starts the sandboxed worker and sends it a single trusted `echo` request; `fieri run`, `fieri skill` and the MCP server never use the sandbox.
- An opt-in, unreviewed macOS Seatbelt worker mode exists in code (`WorkerIsolation=seatbelt`, T-FIE-59, see [MACOS-WORKER-SANDBOX.md](MACOS-WORKER-SANDBOX.md)). It is off by default, runs only a trusted worker under `sandbox-exec`, refuses with no fallback off macOS, and its only CLI contact is the `fieri worker-call --worker-isolation seatbelt` diagnostic. No live Seatbelt test has run on macOS; it is not evidence of isolation (R-SEC1).
- An opt-in, unreviewed Windows Job Object worker mode exists in code (`WorkerIsolation=jobobject`, T-FIE-42, see [WINDOWS-WORKER-LIMITS.md](WINDOWS-WORKER-LIMITS.md)). It is off by default, sets process-count, memory and kill-on-close limits, refuses with no fallback off Windows, and its only CLI contact is the `fieri worker-call --worker-isolation jobobject` diagnostic. It is limits, not a sandbox, and its live tests have not run on Windows; it is not evidence of isolation (R-SEC1).
- An opt-in, unreviewed Windows AppContainer worker mode exists in code (`WorkerIsolation=appcontainer`, T-FIE-72, owner-approved 2026-12-15, see [WINDOWS-WORKER-SANDBOX.md](WINDOWS-WORKER-SANDBOX.md)). It is off by default, runs only a trusted worker in a fresh, capability-free AppContainer profile, refuses with no fallback off Windows or on any native failure, and is bound by R-SEC1. Its escape tests (T-FIE-73: `WriteOutsideRootIsDenied`, `UserProfileReadIsDenied`, `LoopbackTcpIsDenied`, `CleanupRemovesResourcesWithControls`) are `[WindowsFact]` and have not run on Windows, so they are unverified; only the cross-OS control `FakeIsolationIgnoringEscapeIsCaught` has run (on Linux). It is not evidence of isolation (R-SEC1).
- An opt-in, unreviewed C# skill runner exists in code (`ScriptSkillRunner`, T-FIE-39, see [CSHARP-EXECUTION.md](CSHARP-EXECUTION.md)). It is disabled by default (`ScriptSkillOptions.Enabled = false`), runs only inside bwrap on Linux after a trust anchor, a reviewer-signed approval and an input-schema check pass, and is reachable from code only: no CLI command, plan, capability or MCP tool uses it.
- `fieri bench --direct` (T-FIE-57) runs the self-check plan's commands directly, without Fieri, and reports their timings and exit codes next to the self-check case's median as an `overhead` object.
- Since T-FIE-61 those direct runs are timed as alternating pairs with the self-check plan through Fieri (Fieri first in one pair, direct first in the next), the direct `dotnet test` gets the same TRX logger as the Fieri side, and `overhead.paired` reports the medians, `diffMin`, `diffMax`, `noiseMs` (the MAD of the per-pair differences) and a verdict (`too-few-samples`, `within-noise`, `overhead` or `faster`). The one real paired run ([PERFORMANCE.md](PERFORMANCE.md), 5 pairs, one machine) gave `within-noise`.
- `fieri bench-summary` (T-FIE-62) reads saved paired `bench --direct` JSON files, groups them by `sdk`/`os`/`arch`/`machine` and prints a verdict per group and overall (the common verdict, or `mixed`), with `scope: single-machine` or `multi-machine`. It is read-only: it runs nothing, starts no process and uses no network. Its only real input so far is the one T-FIE-61 run (`overall: within-noise`, `scope: single-machine`); the other fixtures are synthetic.

### Not evidenced and must not be claimed

- Escape resistance. The bwrap sandbox, the Seatbelt mode (`seatbelt`, T-FIE-59), the Job Object mode (`jobobject`, T-FIE-42), the AppContainer mode (`appcontainer`, T-FIE-72, opt-in, escape tests not run on Windows) and the C# skill runner exist but are unreviewed; no independent review has verified any of them, so none is evidence of OS-enforced isolation (R-SEC1).
- `WorkerIsolation=bwrap` (T-FIE-32) is an opt-in bubblewrap sandbox for the worker on Linux. It is off by default, has no fallback (a missing bwrap or prlimit, or a non-Linux host, refuses the run), and stays off until an independent review. Its argv and refusals are tested with fakes; the sandbox tests against real bubblewrap (network, write outside the root, fork bomb) were not run where it was built, so it is not evidence of isolation. The writable worker root must be a dedicated directory, not a home directory: a root that is or contains `/home`, `/root`, `$HOME`, the user profile or any `/home/<user>` is refused (a subdirectory such as `~/work` is accepted), and extra read-only binds that are or contain a home directory are refused too, so the worker cannot read or change a user's secrets.
- No independent verifier identity. Reviews are signed, and with `--reviewers` only a listed reviewer of a different owner approves (T-FIE-37/38), but Fieri does not establish whose keys those are.
- No durable, approved and revocable skill store.
- No effect-aware optimizer beyond identity behavior.
- No MCP integration or production capability catalog.
- No comparative benchmark results, platform matrix or performance advantage.
- A `bench --direct` overhead measurement beyond one machine is a current known gap. The T-FIE-57 run ([PERFORMANCE.md](PERFORMANCE.md)) was a single cold, unpaired sample, and its `overheadMs` is not evidence of the executor's cost. The T-FIE-61 paired run, with the TRX logger on both sides, found the difference `within-noise` (median -0.65 s, `noiseMs` 1.87 s, 5 pairs) on one machine only. It sets no overhead figure and is not a performance advantage.

## Reproduction

Run the commands in [IMPLEMENTATION-STATUS.md](IMPLEMENTATION-STATUS.md) from a clean clone. Record the exact commit, SDK, platform, command, exit code, warnings, test counts and any missing runner. A passing local test run is evidence of those tests only; it is not evidence of isolation or production readiness.

## Attribution and provenance

The project is conceived and led by Jose Manuel Ojeda (Joche Ojeda), `egarim`. This documentation preserves that attribution and distinguishes repository implementation from future design. AI-assisted work must be identified accurately; no contribution or adoption metric is inferred from the review.
