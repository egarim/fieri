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
- `DisabledScriptWorker` fails closed, so arbitrary script execution is not available.

### Not evidenced and must not be claimed

- No OS-enforced sandbox or escape resistance.
- `WorkerIsolation=bwrap` (T-FIE-32) is an opt-in bubblewrap sandbox for the worker on Linux. It is off by default, has no fallback (a missing bwrap or prlimit, or a non-Linux host, refuses the run), and stays off until an independent review. Its argv and refusals are tested with fakes; the sandbox tests against real bubblewrap (network, write outside the root, fork bomb) were not run where it was built, so it is not evidence of isolation. The writable worker root must be a dedicated directory, not a home directory: a root that is or contains `/home`, `/root`, `$HOME`, the user profile or any `/home/<user>` is refused (a subdirectory such as `~/work` is accepted), and extra read-only binds that are or contain a home directory are refused too, so the worker cannot read or change a user's secrets.
- No independent verifier identity or authenticated review provenance.
- No durable, approved and revocable skill store.
- No effect-aware optimizer beyond identity behavior.
- No MCP integration or production capability catalog.
- No comparative benchmark results, platform matrix or performance advantage.

## Reproduction

Run the commands in [IMPLEMENTATION-STATUS.md](IMPLEMENTATION-STATUS.md) from a clean clone. Record the exact commit, SDK, platform, command, exit code, warnings, test counts and any missing runner. A passing local test run is evidence of those tests only; it is not evidence of isolation or production readiness.

## Attribution and provenance

The project is conceived and led by Jose Manuel Ojeda (Joche Ojeda), `egarim`. This documentation preserves that attribution and distinguishes repository implementation from future design. AI-assisted work must be identified accurately; no contribution or adoption metric is inferred from the review.
