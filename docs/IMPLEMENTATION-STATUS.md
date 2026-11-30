# Implementation status

## Build and test baseline (T-FIE-06, REQ-1)

Verified from a clean clone (`git clone` of the commit below into an empty directory, no `bin/` or `obj/` present) on Linux (WSL2, arm64).

- SDK: .NET SDK 10.0.115 (`dotnet --version`), target framework net10.0
- Commit: b574f7496e04ca9650d9d7e66146b17b534925d6 (branch task/t-fie-06; base 639c8a4)
- Commands, run in this order from the repository root, each exited with code 0:
  1. `dotnet restore Fieri.slnx`
  2. `dotnet build Fieri.slnx -c Release` (0 errors, 0 warnings)
  3. `dotnet test Fieri.slnx -c Release`
- Release test result (Fieri.Tests.dll, net10.0): Passed: 15, Failed: 0, Skipped: 0, Total: 15
- After the build, `git status` in the clone listed `bin/` and `obj/` as ignored, not as untracked. No test is disabled, skipped or ignored. No compile fixes were needed: the existing source already compiled. This task added a root `.gitignore` (excludes `bin/` and `obj/`; `git ls-files` lists no tracked files under them) and `RepositoryHygieneTests` (6 test cases) checking the `.gitignore` and this record. A clean clone of base 639c8a4 (before those tests) gave Passed: 9, Failed: 0, Skipped: 0, Total: 9 with the same three commands.

## CLI run and analyze (T-FIE-02, REQ-2)

State: tested. `Program.Main` delegates to `Program.RunAsync(args, stdout, stderr, workingDirectory)`, which `CliTests` (3 tests) call directly.

- `fieri run examples/echo.json`: exit 0, empty stderr, stdout is the evidence array, e.g. `[{"stepId":"one","succeeded":true,"result":{"message":"From intention to actuality"},"error":null}]`.
- `fieri analyze examples/invalid.csx`: exit 1, stdout is `{"diagnostics":[{"code":"CS1525","message":"Invalid expression term ';'","line":1,"column":13,"severity":"Error"}]}` (message JSON-escaped in actual output). Exit 1 when any diagnostic has severity `Error`, else 0. Roslyn compilation only; the script is never executed.
- Usage errors exit 2. JSON output uses camelCase property names.
- Run on .NET SDK 10.0.115, Linux: `dotnet build Fieri.slnx -c Release` (0 warnings, 0 errors) and `dotnet test Fieri.slnx -c Release` gave Passed: 18, Failed: 0, Skipped: 0, Total: 18. Both `dotnet run --project src/Fieri.Cli` commands above were also run by hand with the exit codes shown.

## Typed capability registry and plan executor (T-FIE-03, REQ-3)

State: tested. Code in `src/Fieri.Core/Capabilities.cs`, tests in `CapabilityRegistryTests` (14 tests).

- `CapabilityRegistry` stores per capability a closed `ObjectSchema` for input and output (fields typed string, number, boolean, object, array or any; missing or extra properties are violations), a `CapabilityEffect` (none, read, write, network, process) and a `RequiresAuthorization` flag. Duplicate names are rejected.
- `PlanExecutor.ExecuteAsync(plan, grants, token)` returns `ExecutionEvidence(PlanFingerprint, Steps, Status, Error)`. Preflight over the whole plan (valid unique IDs, known capability, authorization grant, input schema) runs before any step; a rejection yields `InvalidPlan`, `UnknownCapability`, `UnauthorizedCapability` or `InvalidInput` with an empty step list. A token already cancelled yields `Cancelled` with no steps; cancellation between steps stops the rest. Steps run sequentially in plan order; a thrown handler or schema-violating output yields `StepFailed` (generic error text, exception detail not leaked) and stops the plan. Otherwise `Completed`, with each step's input and output.
- `PlanFingerprint.Compute` hashes (SHA-256) a canonical JSON form with ordinally sorted object keys, so plans differing only in property order or whitespace share a fingerprint. `PlanCodec.Fingerprint` (used by memory candidates) is unchanged.
- Capabilities are trusted host delegates; no plan content is compiled or executed as C#. The CLI still uses the older `Executor`; switching it over is not part of this task.
- Run on .NET SDK 10.0.115, Linux: `dotnet build Fieri.slnx -c Release` (0 warnings, 0 errors) and `dotnet test Fieri.slnx -c Release` gave Passed: 32, Failed: 0, Skipped: 0, Total: 32 (base commit 885ef82). Re-run after merging main (62ca965) into the branch: build 0 warnings, 0 errors; tests Passed: 32, Failed: 0, Skipped: 0, Total: 32.

## Self-check plan (T-FIE-07, REQ-3, REQ-6)

State: tested. Plan `examples/self-check.json`, code in `src/Fieri.Core/SelfCheck.cs` and `Program.RunTypedAsync`, tests in `SelfCheckTests` (22 test cases, fake dotnet runner, no real dotnet process).

Usage, from the repository root after `dotnet build Fieri.slnx -c Release`:

    dotnet run --project src/Fieri.Cli -c Release --no-build -- run examples/self-check.json

- The plan has three steps, `dotnet.restore`, `dotnet.build`, `dotnet.test`, each with `arguments` and declared `inputs`/`outputs` schemas (`{"field": "string" | "number" | "boolean" | "object" | "array" | "any"}`). The executor rejects a plan (`InvalidPlan`) whose declared schemas differ from the registered ones. Declared schemas are part of the plan fingerprint; plans without them keep their old fingerprint.
- The `dotnet.*` capabilities (version `1.0.0`, effect `process`) run fixed argument lists: `dotnet restore <sln> --disable-build-servers`, `dotnet build <sln> -c <cfg> --no-restore --disable-build-servers -nologo`, `dotnet test <sln> -c <cfg> --no-build --logger trx --results-directory <temp>`. A plan can choose only a relative `.sln`/`.slnx` path that exists inside the working directory and a plain configuration name. There is no shell, process or command capability, and no plan content is compiled or run as C#. Test counts come from the TRX `Counters`.
- A step fails when dotnet exits nonzero; `dotnet.test` also fails when `failed` > 0, when there are no results, or when no tests ran. The plan stops at the first failure, the CLI exits 1, and stderr names the step and capability, e.g. `fieri: plan StepFailed: Step 'test' (dotnet.test) failed: 2 of 40 tests failed`.
- Plans that use only `echo` and declare no `evidence` path keep the T-FIE-02 output. Every other plan runs on `PlanExecutor` with only the `dotnet.*` capabilities registered.
- Evidence manifest: printed to stdout and written to the plan's `evidence` path (`docs/self-check.evidence.json`, which must be a relative `.json` path inside the working directory). It is written on failure too. Fields: `schemaVersion` (1), `plan`, `commit` (40-hex HEAD read from `.git`, `null` with a warning if it can't be read; it does not record uncommitted changes), `planHash` (lowercase SHA-256 plan fingerprint), `status`, `succeeded`, `error`, `capabilities[]` (`name`, `version`, `effect`, `inputSchema`, `outputSchema`), `steps[]` (`id`, `capability`, `inputs`, `result` `success`/`failure`, `exitCode`, `testCounts` {`total`, `passed`, `failed`, `skipped`} for `dotnet.test`, `error`).
- Run on .NET SDK 10.0.115, Linux (WSL2, arm64): `dotnet build Fieri.slnx -c Release` (0 warnings, 0 errors) and `dotnet test Fieri.slnx -c Release` gave Passed: 54, Failed: 0, Skipped: 0, Total: 54. The self-check command above was run by hand and exited 0. Its inner `dotnet test` reported 54 passed, 0 failed; see `docs/self-check.evidence.json` for the commit it checked.
- Limits: building Release while the Release CLI runs works because the build is up to date. On Windows a rebuild that changes the running CLI's binaries could fail on locked files. The self-check runs the repository's own trusted build, as the required commands do; it is not an isolation boundary (R-SEC1).

## Previous handover notes

(Superseded for build/test state by the baseline above.) Initial solution contains Core, Compiler, CLI and Tests. JSON plans execute trusted echo capability; whole-plan authorization and duplicate IDs checked. Roslyn compilation diagnostics only; no C# execution or custom semantic analyzers. Postcondition interface and report exist but are not bound to CLI execution or authenticated independent reviewers. In-memory candidate storage checks fingerprint but does not approve or persist skills. Optimizer is identity only. Worker deliberately refuses execution. Nine xUnit tests authored originally; see the baseline above for executed results.

Known gaps: strict bounded input and immutable snapshots, resolver restrictions and hostile-input compilation isolation, structured error handling, capability schemas, REPL, code fixes, C# lowering, effect-aware optimization, durable memory, independent verification provenance, MCP, real OS isolation, benchmarks and platform matrix. Review dependency versions and API compatibility. Do not expose CLI to hostile input or claim security. See FACTORY.md, RESEARCH.md and ROADMAP.md.

Factory commands: dotnet restore Fieri.slnx; dotnet build Fieri.slnx -c Release --no-restore; dotnet test Fieri.slnx -c Release --no-build; dotnet run --project src/Fieri.Cli -- run examples/echo.json; dotnet run --project src/Fieri.Cli -- analyze examples/invalid.csx (expected exit 1). Record actual results and commit SHA.
