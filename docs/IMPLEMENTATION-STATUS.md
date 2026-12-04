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

State: tested. Plan `examples/self-check.json`, code in `src/Fieri.Core/SelfCheck.cs` and `Program.RunTypedAsync`, tests in `SelfCheckPlanTests`, failing fixture project `tests/Fixtures/FailingTests` (not in `Fieri.slnx`).

Usage, from the repository root:

    dotnet run --project src/Fieri.Cli -- run examples/self-check.json

- The plan has three steps, `restore`, `build` and `test`. Each uses the typed capability `Fieri.Process.Run` (version `1.0.0`, effect `process`, input `{command: string, argv: array}`) with `command` `dotnet` and the argv arrays `["restore", "Fieri.slnx"]`, `["build", "Fieri.slnx", "-c", "Release"]` and `["test", "Fieri.slnx", "-c", "Release"]`, the same commands as the required checks.
- `ProcessPolicy` is the allow-list. Only the command `dotnet` (bare name, no path), the verbs `restore`, `build` and `test`, a relative `.slnx`/`.sln`/`.csproj` path that exists inside the working directory, `-c`/`--configuration <plain name>`, `-v`/`--verbosity q|m|n` and the flags `--no-restore`, `--no-build`, `--nologo`, `-nologo`, `--disable-build-servers` are accepted. Every step is checked before the first one starts; a rejected plan runs nothing, exits 1 and writes evidence with status `InvalidInput`. A command-line string in `command`, a string instead of an `argv` array, shell syntax or MSBuild properties inside an item, other commands (`sh`, `bash`, paths) and other verbs (`run`, `exec`) are all rejected. The argv items go one by one into `ProcessStartInfo.ArgumentList` with `UseShellExecute = false`, so there is no shell. For `dotnet test` the host adds `--logger trx --results-directory <temp>` and reads the test counts from the TRX `Counters`. The process runs the repository's own trusted build. It is not an isolation boundary (R-SEC1), and no plan content is compiled or run as C#.
- A step fails when the process exits nonzero. A test step also fails when tests failed, when there are no TRX results, or when no tests ran. The plan stops at the first failure and the CLI exits 1. Stderr names the step, e.g. `fieri: plan StepFailed: Step 'test' (Fieri.Process.Run) failed: 2 of 10 tests failed; 'dotnet test' exited with code 1`.
- Plans that use only `echo` and declare no `evidence` path keep the T-FIE-02 output. Every other plan runs on `PlanExecutor` with only `Fieri.Process.Run` registered. (Superseded by T-FIE-08: every plan, echo included, now runs on `PlanExecutor`; see below.)
- Evidence manifest: printed to stdout and written to the plan's `evidence` path (`docs/self-check-evidence.json`, which must be a relative `.json` path inside the working directory). It is written on failure too. Fields: `schemaVersion` (`"1.0"`, T-FIE-13; it was the number 2 before), `plan`, `commit` (40-hex HEAD read from `.git`, or `null` with a warning if it can't be read; uncommitted changes are not recorded), `planHash` (lowercase SHA-256 plan fingerprint), `status`, `succeeded`, `error`, `capabilities[]` (`name`, `version`, `effect`, `inputSchema`, `outputSchema`), `steps[]` (`name` = step id, `capability`, `command`, `argv`, `result` `passed`/`failed`/`not-run`, `exitCode` (`null` if not run), for test steps `testCount` and `tests` {`total`, `passed`, `failed`, `skipped`}, `error`).
- `SelfCheckPlanTests.FailingTest_NamesStep_AndExitsNonzero` copies the fixture to a temporary directory and runs a real `dotnet test` on it through a plan. It checks that the CLI exits nonzero and that the evidence names the step `fixture-tests` with `result` `failed`, a nonzero `exitCode` and `testCount` 2. The fixture uses the same xunit package versions as `Fieri.Tests`, so it restores from the local package cache when they are already there. No test runs `examples/self-check.json` with the real runner, because the plan would then run the test suite inside itself.
- Run on .NET SDK 10.0.115, Linux (WSL2, arm64): `dotnet build Fieri.slnx -c Release` gave 0 warnings, 0 errors. `dotnet test Fieri.slnx -c Release` gave Passed: 65, Failed: 0, Skipped: 0, Total: 65. `dotnet test Fieri.slnx -c Release --filter "FullyQualifiedName~SelfCheckPlanTests"` gave Passed: 33, Failed: 0, Skipped: 0. The self-check command above exited 0; see `docs/self-check-evidence.json` for the commit it checked and its inner test count.
- After merging main (T-FIE-09, symbolic-link refusals) into task/t-fie-07: `RunTypedAsync` now checks and writes the plan's evidence path through `EvidencePathPolicy` and `ProcessPolicy.CheckProject` returns `ProjectCheckResult`; the self-check plan is unchanged. Run on .NET SDK 10.0.115, Linux (WSL2, arm64): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 96, Failed: 0, Skipped: 0, Total: 96; `dotnet test Fieri.slnx -c Release --filter "FullyQualifiedName~SelfCheckPlanTests"` Passed: 33, Failed: 0, Skipped: 0.
- Limits: the evidence commit is the HEAD at run time, so the committed evidence file always refers to the commit before the one that adds it. On Windows, a rebuild that changes the running CLI's binaries could fail on locked files; the CLI runs as Debug from `dotnet run` while the plan builds Release.
## Self-check symbolic link refusals (T-FIE-09)

State: tested. Code in `src/Fieri.Core/SelfCheck.cs` (`ProcessPolicy.CheckProject`, `ProcessPolicy.ResolveLinks`, `EvidencePathPolicy`) and `src/Fieri.Cli/Program.cs`; tests in `SymlinkRefusalTests` (6 tests).

- `fieri self-check` refuses before any step runs, with exit 1, when `docs/self-check-evidence.json` is a symbolic link, or when its directory (for example `docs` itself) resolves through a link to a place outside the repository. `SelfCheck_Refuses_EvidencePathSymlink` and `SelfCheck_Refuses_EvidenceDirectorySymlink` plant the links.
- At write time the path is checked again. The manifest goes to a new file created exclusively in the resolved directory and is renamed over the target, so a link planted after the first check is refused (`EvidenceWrite_Refuses_LinkPlantedAfterCheck`) and a rename never writes through a link.
- `ProcessPolicy.CheckProject` resolves every link in the project path and returns `Allowed` false with "resolves outside the repository" when the target leaves the repository (`CheckProject_Refuses_ProjectPathLeavingRepository`, file link and directory link).
- `ProcessPolicy.ResolveLinks` resolves a link target component by component (".." applies to the resolved parent, not lexically; `CheckProject_Refuses_LinkTargetEscapingThroughParentOfLink`) and fails closed with `SymbolicLinkLoopException` after `MaxLinkHops` (40) links; `CheckProject` and `EvidencePathPolicy` turn that into a refusal (`ResolveLinks_FailsClosed_WhenLinkChainExceedsHopLimit`, a 45-link chain and a link loop).
- On Windows without Developer Mode or administrator rights the six tests are skipped with an explicit reason; on other platforms they always run.
- Known limitation: the checks still use paths, not handles. A parent directory swapped for a link between the last check and the rename is not detected; only OS-enforced isolation closes that gap.
- Hop-limit fix, run on .NET SDK 10.0.115, Linux (WSL2, arm64), base aff5501: `dotnet build Fieri.slnx -c Release` 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 61, Failed: 0, Skipped: 0, Total: 61; `bash scripts/verify.sh` exit 0; `dotnet run --project src/Fieri.Cli -- self-check` exit 0. `scripts/verify.ps1` was not run: PowerShell is not installed in this environment.
- Earlier run on .NET SDK 10.0.115, Linux (WSL2, arm64), base 671d60f: `dotnet build Fieri.slnx -c Release` 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 59, Failed: 0, Skipped: 0, Total: 59; `bash scripts/verify.sh` exit 0; `dotnet run --project src/Fieri.Cli -- self-check` exit 0. With `docs/self-check-evidence.json` replaced by a link to an empty temporary file, `self-check` exited 1 and the file stayed 0 bytes. `scripts/verify.ps1` was not run: PowerShell is not installed in this environment.

## Self-check evidence names the error line (T-FIE-10)

State: tested. Code in `src/Fieri.Core/SelfCheck.cs` (`ProcessOutput.FirstErrorLine`, `ProcessRunResult.Output`, `ProcessCapability`, `EvidenceManifest`) and `src/Fieri.Core/Capabilities.cs` (`CapabilityFailureException`, `StepResult` and the executor); tests in `ErrorLineEvidenceTests` (11 test cases).

- `ProcessToolRunner` captures the child process's stdout and stderr lines in arrival order and returns them as `ProcessRunResult.Output` (joined by `\n`), while still forwarding every line to the log. The captured output is not truncated.
- On a failed `restore` or `build` step, `ProcessOutput.FirstErrorLine` finds the first captured line naming an error code (`error CS0029`, `error NU1101`, ...) and returns it starting at the `error` token, so the evidence value begins with `error <code>` even though dotnet writes a location or project prefix. The capability reports it through `CapabilityFailureException.ErrorLine`/`CapturedOutput`, and `EvidenceManifest` writes `errorLine` and the full captured `output` on that step.
- The failed step keeps its existing `exitCode` (and `testCount`/`tests` for test steps). Successful restore and build steps gain no `errorLine` or `output` field and otherwise keep the T-FIE-07 fields and values. Failed steps that are neither restore nor build (including `test`) keep their previous evidence without `errorLine`.
- The capability input/output schemas and version, passing-run CLI output, exit codes and dependencies are unchanged.
- Verified with a real `dotnet build` of a copied project containing `int x = "not an int";` (evidence `errorLine` begins with `error CS0029`) and a real `dotnet restore` of a project referencing `Fieri.Missing.Package.DoesNotExist` version `99.0.0` against a cleared local empty feed (evidence `errorLine` begins with `error NU1101`). Both tests use a `NuGet.config` with the default sources cleared, so they need no network.
- Run on SDK 10.0.404, Linux, base commit 5e40fc8 (merged with T-FIE-11): `dotnet build Fieri.slnx -c Release` gave 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` gave Passed: 102, Failed: 0, Skipped: 0, Total: 102; `dotnet test Fieri.slnx -c Release --filter "FullyQualifiedName~ErrorLineEvidenceTests"` gave Passed: 11, Failed: 0, Skipped: 0, Total: 11.

## Safety tests (T-FIE-04, REQ-5)

State: implemented and tested (unit tests only; not independently verified, no security claim).

Added `Fieri.Core.Safety.PlanExecutor` (`src/Fieri.Core/PlanExecutor.cs`), a strict plan entry point that validates the whole plan before any capability is invoked or any input file is read, and returns a structured `PlanError` (`Code` of type `ErrorCode`, non-empty `Message`, optional `StepId`) instead of throwing. Plan format: `{"id": string, "steps": [{"id", "capability", "arguments"?, "inputs"?: [path]}]}`. Checks, in order: UTF-8 size against `PlanExecutorOptions.MaxPlanBytes` (default 1 MB, `PlanTooLarge`), JSON validity with max depth 32 and duplicate JSON properties disallowed, unknown properties, missing/empty plan `id` or `steps` (`MalformedPlan`), step count over `MaxSteps` (default 1000, `PlanTooLarge`), duplicate step IDs (`DuplicateId`), capability not in the registry, matched ordinally (`CapabilityDenied`), and input paths (`PathTraversal`: any `..` segment with `/` or `\`, NUL, absolute paths or resolved paths outside `AllowedRoot`; with no `AllowedRoot` every input is rejected). The cancellation token is checked before validation and before each step, is passed to capabilities and input reads, and `OperationCanceledException` is rethrown. The existing `Executor`, `PlanCodec` and CLI are unchanged.

Tests in `tests/Fieri.Tests/SafetyTests.cs` (class `PlanExecutorSafetyTests`; each asserts that no capability is invoked and, where relevant, that the input reader is never called):
`MalformedPlan_ReturnsStructuredError` (9 cases), `OversizedPlan_IsRejected`, `DuplicatePlanId_IsRejected`, `DeniedCapability_IsRejected`, `PathTraversalInPlanInput_IsRejected` (9 cases), `PathTraversalInPlanInput_AllowsPathsInsideRoot`, `Cancellation_StopsExecution` (a pre-cancelled token, and cancellation while a step is running).

Results on Linux (WSL2), .NET SDK 10.0.115, net10.0, commit ebd92dd8f9170eb1b1946cfb9b0968fac94137ba (branch task/t-fie-04, base 509edcb). Each command exited with code 0:
- `dotnet build Fieri.slnx -c Release`: 0 errors, 0 warnings
- `dotnet test Fieri.slnx -c Release`: Passed: 38, Failed: 0, Skipped: 0, Total: 38
- `dotnet test tests/Fieri.Tests/Fieri.Tests.csproj -c Release --filter "FullyQualifiedName~SafetyTests"`: Passed: 26, Failed: 0, Skipped: 0, Total: 26 (3 pre-existing `SafetyTests` plus 23 new `PlanExecutorSafetyTests` cases)

After merging main (T-FIE-02's `CliTests`) into task/t-fie-04, same environment, each command exited with code 0:
- `dotnet build Fieri.slnx -c Release`: 0 errors, 0 warnings
- `dotnet test Fieri.slnx -c Release`: Passed: 41, Failed: 0, Skipped: 0, Total: 41
- `dotnet test tests/Fieri.Tests/Fieri.Tests.csproj -c Release --filter "FullyQualifiedName~SafetyTests"`: Passed: 26, Failed: 0, Skipped: 0, Total: 26

After merging main abba415 (T-FIE-03) into task/t-fie-04 (branch head before the merge 801b988), same environment: T-FIE-03 added its own `Fieri.Core.PlanExecutor` (`ExecuteAsync` over a `CapabilityRegistry`), so this task's types (`PlanExecutor`, `PlanExecutorOptions`, `PlanError`, `PlanExecutionResult`, `ErrorCode`, `IPlanInputReader`, `FilePlanInputReader`) moved to the namespace `Fieri.Core.Safety` to resolve the name clash (CS0101). There were no other code changes. Each command exited with code 0:
- `dotnet build Fieri.slnx -c Release`: 0 errors, 0 warnings
- `dotnet test Fieri.slnx -c Release`: Passed: 55, Failed: 0, Skipped: 0, Total: 55
- `dotnet test tests/Fieri.Tests/Fieri.Tests.csproj -c Release --filter "FullyQualifiedName~SafetyTests"`: Passed: 26, Failed: 0, Skipped: 0, Total: 26

Gaps found and fixed: there was no structured error type, plan `id`, plan size limit, input path validation or `PlanExecutor.Execute` entry point; the old `PlanCodec` threw a generic `ArgumentException` and ignored duplicate JSON properties and unknown fields.

### Known Limitations

- The CLI (`fieri run`) still uses `PlanCodec` and `Executor`, not `PlanExecutor`, so it does not apply the size limit, plan `id`, structured errors or the strict property checks. Moving it over would change the CLI plan format (`examples/echo.json` has no `id`) and is left to a separate task.
- Path checks are lexical. A symbolic link or junction inside `AllowedRoot` that points outside it is not detected, and the time between the check and the read is not protected (TOCTOU). Only OS-enforced isolation can close this gap.
- The size of input files is not limited. `FilePlanInputReader` reads the whole file.
- Cancellation is cooperative. A capability that ignores its `CancellationToken` keeps running until it returns, but no later step starts.
- There are two plan executors: `Fieri.Core.Safety.PlanExecutor` (this task: size limit, structured `ErrorCode`, input path checks) and `Fieri.Core.PlanExecutor` (T-FIE-03: typed schemas, authorization grants, fingerprints). The T-FIE-03 executor does not apply the size limit or path checks. Unifying them is left to a separate task.

## Previous handover notes

(Superseded for build/test state by the baseline above.) Initial solution contains Core, Compiler, CLI and Tests. JSON plans execute trusted echo capability; whole-plan authorization and duplicate IDs checked. Roslyn compilation diagnostics only; no C# execution or custom semantic analyzers. Postcondition interface and report exist but are not bound to CLI execution or authenticated independent reviewers. In-memory candidate storage checks fingerprint but does not approve or persist skills. Optimizer is identity only. Worker deliberately refuses execution. Nine xUnit tests authored originally; see the baseline above for executed results.

Known gaps: strict bounded input and immutable snapshots, resolver restrictions and hostile-input compilation isolation, structured error handling, capability schemas, REPL, code fixes, C# lowering, effect-aware optimization, durable memory, independent verification provenance, MCP, real OS isolation, benchmarks and platform matrix. Review dependency versions and API compatibility. Do not expose CLI to hostile input or claim security. See FACTORY.md, RESEARCH.md and ROADMAP.md.

Factory commands: dotnet restore Fieri.slnx; dotnet build Fieri.slnx -c Release --no-restore; dotnet test Fieri.slnx -c Release --no-build; dotnet run --project src/Fieri.Cli -- run examples/echo.json; dotnet run --project src/Fieri.Cli -- analyze examples/invalid.csx (expected exit 1). Record actual results and commit SHA.

## CLI on the capability registry with declared effects (T-FIE-08)

- `fieri run` runs every plan, `examples/echo.json` included, on the registry-backed `Fieri.Core.PlanExecutor`, with `echo` (effect `none`, schema `{message: string}`) and `Fieri.Process.Run` registered. The echo output is now the evidence manifest, which names the executor in a new `executor` field (`Fieri.Core.PlanExecutor`); the T-FIE-02 echo output format is gone.
- The old `Fieri.Core.Safety.PlanExecutor` (`src/Fieri.Core/PlanExecutor.cs`, T-FIE-04) is removed, with its tests (`PlanExecutorSafetyTests`). Its plan size limit, strict unknown-property checks and input-path checks are not carried over to `fieri run`; that is a known gap.
- A plan declares its rights: `"rights": {"writeRoot": "<folder relative to the plan file>", "network": true|false}`. A plan that declares nothing may write only in its own folder and has no network. A step declares its effects: `"effects": {"writes": ["<path>"], "network": true|false}`. `PlanExecutor.ExecuteAsync(plan, grants, rights, token)` checks, in preflight before any step runs: a step whose capability has the `Network` effect or that declares network use needs the network right; every declared write must resolve strictly inside the write root (any `..` segment, NUL or a resolved path outside is refused); a `Write` capability must declare its writes. A violation returns `EffectDenied` with no step run; the CLI then prints `fieri: Refused: ...` to stderr, prints no manifest and exits 1. `rights` and `effects` are part of the plan fingerprint only when present.
- Limits: the enforcement checks what steps declare. It is not an OS boundary; a capability handler is not prevented from writing elsewhere at run time (R-SEC1 unchanged). `Fieri.Process.Run` (effect `process`) is governed by its own allow-list, not by the write root.
- `examples/deny-effects.json` declares `writeRoot: out` and no network, and has one step writing `../outside.txt` and one requesting the network; it is refused.
- Tests: `tests/Fieri.Tests/EffectEnforcementTests.cs` (deny-effects example, writes outside the root, network without the right, default rights, executor-level Write/Network capabilities, removal of the old executor) and `CliTests.RunEchoExitsZeroWithEvidenceFromRegistryBackedPlanExecutor`.
- Evidence (Linux, .NET 10): `dotnet build Fieri.slnx -c Release` succeeded with 0 warnings; `dotnet test Fieri.slnx -c Release`: Passed: 87, Failed: 0, Skipped: 0, Total: 87.

## Self-check evidence names the failing tests (T-FIE-11)

- The `tests` object of a `Fieri.Process.Run` test step now carries `failingTests`: an array of `{testName, message}`, one entry per failing test (TRX outcomes Failed, Error, Timeout, Aborted), next to the unchanged `total`, `passed`, `failed` and `skipped` counts. A passing test step has `failed: 0` and an empty `failingTests` array.
- `ProcessToolRunner` reads the entries from the TRX files it already collects (`TrxCounts.ParseFailures`): `testName` is the fully qualified method name from the test definition (`TestMethod` `className` + `.` + `name`, assembly suffix dropped, falling back to the result's `testName`); `message` is `ErrorInfo/Message`, trimmed and capped at 200 characters (`TrxCounts.MaxMessageLength`; a cut message ends in `…`). `ProcessRunResult` gains an optional `FailingTests` list; the capability caps messages again before they reach evidence.
- No change to the process allow-list, effects, isolation or the CLI beyond the evidence content. The fake runners used in tests may report counts that do not match the list; with the real runner both come from the same TRX files.
- Tests (`tests/Fieri.Tests/SelfCheckPlanTests.cs`): `FailingFixture_EvidenceNamesFailingTest_WithCappedMessage` runs real `dotnet test` on `tests/Fixtures/FailingTests` through the self-check executor and checks the single entry `FixtureTests.FailsOnPurpose`, a non-empty message of at most 200 characters, `passed + failed = total` and `failed = failingTests.Length`; `PassingTestStep_HasNoFailingTests`, `FailingTestsFromRunner_AreInEvidence_WithCappedMessages`, `TrxFailures_AreParsed`.
- Evidence (.NET SDK 10.0.115, Linux WSL2): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 91, Failed: 0, Skipped: 0, Total: 91. `docs/self-check-evidence.json` was not regenerated in this task.

## Caller limits: fieri run --policy (T-FIE-12)

State: tested. Code in `src/Fieri.Core/Policy.cs` (`RunPolicy`, `RunPolicyException`), `src/Fieri.Core/Capabilities.cs` (`PlanExecutor.ExecuteAsync(plan, grants, rights, policy, token)`, `ExecutionStatus.PolicyDenied`) and `src/Fieri.Cli/Program.cs`; example `examples/echo-policy.json`; tests in `tests/Fieri.Tests/RunPolicyTests.cs` (29 test cases).

- Usage: `fieri run [--policy policy.json] plan.json` (the option may come before or after the plan path). `analyze` and `self-check` do not accept it (usage error, exit 2). The policy comes only from a local file; there is no inline, environment-variable or remote form.
- Policy format: `{"allowedCapabilities": ["<name>", ...], "writeRoots": ["<folder>", ...], "network": true|false}`. All three properties are required; unknown or duplicate properties, wrong types, empty strings, invalid JSON, a file over 64 KB or a missing file are refused before the plan is read: exit 1, stderr `fieri: --policy '<path>': <error>`, nothing runs. Relative write roots resolve against the policy file's folder.
- Enforcement, before any step runs and before the plan's own rights and the process allow-list: every step's capability must be in `allowedCapabilities`; a step whose capability has the `Network` effect or that declares network use is refused when `network` is false ("network is disabled by policy"); every declared write (relative writes resolved against the plan's write root) must be strictly inside one of `writeRoots`; the plan's declared `evidence` path must also be inside a write root. A refusal exits 1 with `fieri: Refused by --policy: ...` naming the step, the capability or path, and the allowed capabilities or write roots; no manifest is printed and no process starts.
- Plans only narrow: the T-FIE-08 rights (`writeRoot`, `network`) are still checked after the policy, so a plan cannot widen what the policy allows and can refuse what it allows. `PlanExecutor` with a policy returns `PolicyDenied` with no step run; library callers get the same check.
- Without `--policy` nothing changes: the `examples/echo.json` manifest was compared byte for byte against a build of origin/main 727e3fd (identical). After merging main with T-FIE-13 (52851f4), `RunPolicyTests.WithoutPolicy_EchoExample_ExitsZeroWithUnchangedEvidence` compares it with main's checked-in capture `docs/run-evidence.json` (`schemaVersion` `"1.0"`; `commit` ignored). The plan schema is unchanged.
- Limits: this is a plan-execution check on what steps declare, not an OS sandbox (R-SEC1 unchanged). Write-root checks are lexical (no link resolution). `Fieri.Process.Run` is governed by `allowedCapabilities` and its own allow-list, not by the write roots. The manifest does not record which policy was used.
- Evidence (.NET SDK 10.0.115, Linux WSL2 arm64, base 727e3fd): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 131, Failed: 0, Skipped: 0, Total: 131.
- Evidence after merging main 52851f4 (T-FIE-13) (.NET SDK 10.0.115, Linux WSL2): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 139, Failed: 0, Skipped: 0, Total: 139.
- Evidence after merging origin/main 5c47d03 (T-FIE-14, README only) (.NET SDK 10.0.404, Linux aarch64): `bash scripts/verify.sh` — restore, `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 139, Failed: 0, Skipped: 0, Total: 139.

## Evidence schema (T-FIE-13)

State: implemented and tested. Code in `src/Fieri.Core/SelfCheck.cs` (`EvidenceManifest.SchemaVersion`), schema `docs/evidence-schema.json`, examples `docs/self-check-evidence.json` and `docs/run-evidence.json`, tests in `EvidenceSchemaTests` (8 test cases).

- `docs/evidence-schema.json` is a JSON Schema (draft 2020-12) for execution evidence. An evidence object must have a string `schemaVersion` (const `"1.0"`) and a `steps` array. Every step must have `name` and `result` and may carry `error`, `tests` and `seconds`, alongside the fields the manifest already writes (`capability`, `command`, `argv`, `exitCode`, `testCount`, `errorLine`, `output`).
- `EvidenceManifest.Build` writes `"schemaVersion": "1.0"` for both `fieri run` manifests and the self-check evidence. `docs/self-check-evidence.json` was updated from the number 2 to `"1.0"`; its recorded steps are unchanged. `docs/run-evidence.json` is a checked-in capture of `dotnet run --project src/Fieri.Cli -- run examples/echo.json`.
- `EvidenceSchemaTests` validates `docs/self-check-evidence.json` and `docs/run-evidence.json` against the schema with a small local validator (type, const, required, properties, items, minItems; no new dependency). It also runs the echo plan through `Program.RunAsync` and validates the printed manifest. Negative cases show that a missing `schemaVersion`, a step with a non-string `result` and a step without `result` are rejected.
- The same tests pin the schema's structural shape (structural keywords only, object keys sorted ordinally) with SHA-256 for version `1.0`. Changing the shape while leaving the version and the pinned hash unchanged makes `SchemaShape_IsPinnedToItsVersion` fail; `ChangingStructuralShape_ChangesThePinnedHash` demonstrates the same mechanism on a mutated copy.
- Out of scope and unchanged: runtime execution, capability checks, Roslyn diagnostics and security boundaries.
- Evidence (.NET SDK 10.0.404, Linux, base commit 727e3fd): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 110, Failed: 0, Skipped: 0, Total: 110; `dotnet run --project src/Fieri.Cli -- run examples/echo.json` exited 0 and printed `"schemaVersion": "1.0"` with one step.

## Performance evidence: fieri bench (T-FIE-16)

State: tested and benchmarked (one recorded run). Code in `src/Fieri.Cli/Bench.cs` and `src/Fieri.Cli/Program.cs`; tests in `tests/Fieri.Tests/BenchTests.cs` (11 test cases); details and the recorded run in `docs/PERFORMANCE.md`.

- Usage: `fieri bench [--warmup N] [--repeat N]` (defaults 1 and 5; `--repeat` at least 1, `--warmup` at least 0). `--help` prints both options with their defaults and exits 0. Bad arguments exit 2 and run nothing.
- Three fixed cases, in this order: `echo-10` (10-step `echo` plan through `PlanExecutor`), `self-check` (the built-in self-check plan through `PlanExecutor` and `Fieri.Process.Run`, with no evidence file written) and `direct-echo-10` (10 direct `echo` processes, not through Fieri). Output on stdout: JSON with `commit`, `sdk`, `os`, `arch`, `machine` and `cases`; each case has `name`, `steps`, `warmup`, `repeat`, `medianMs`, `p95Ms` (nearest rank) and `samplesMs`. A failing run exits 1 without JSON.
- Unchanged: executor semantics, the capability registry, the process allow-list (the direct echo processes are spawned by the bench itself, not through `Fieri.Process.Run`), and `fieri run` output and its evidence schema. No new dependency.
- In tests the self-check case uses a fake process runner, so `dotnet test` never starts itself. `echo-10` and `direct-echo-10` run for real.
- Evidence after merging origin/main with T-FIE-15 (MCP) (.NET SDK 10.0.404, Linux Ubuntu 24.04.5 LTS, Arm64): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 157, Failed: 0, Skipped: 0, Total: 157; `dotnet run --project src/Fieri.Cli -- bench --warmup 1 --repeat 1` exited 0 with the three cases; `bench --help` exited 0. The recorded run (commit 5535c81, `--warmup 1 --repeat 1`) is in `docs/PERFORMANCE.md`.
## MCP server (T-FIE-15)

State: implemented, compiled and tested. Code in `src/Fieri.Mcp` (`Program.cs`, `McpServer.cs`); integration tests in `tests/Fieri.Tests/McpServerTests.cs` (7 test cases). The project is an optional adapter: the CLI and core do not reference it, and it adds no dependency.

- `dotnet run --project src/Fieri.Mcp -- --policy examples/echo-policy.json` starts a newline-delimited JSON-RPC 2.0 server over stdin/stdout. The policy is loaded with `RunPolicy.LoadAsync` before the first message; a missing or malformed file exits nonzero with the same `fieri: --policy '<path>': <error>` diagnostic as the CLI. Nothing is written to stdout except JSON-RPC messages; process output and diagnostics go to stderr.
- After `initialize`, `tools/list` returns exactly `analyze`, `validate_plan` and `run_plan`, each with an `inputSchema`.
- `run_plan` parses the plan, registers only the trusted `echo` and `Fieri.Process.Run` capabilities, and runs it on `Fieri.Core.PlanExecutor` with the startup `RunPolicy`. The evidence is built with `EvidenceManifest.Build`, so it has the published shape (`schemaVersion` `"1.0"`, `status`, `succeeded`, `steps[]` with `name` and `result`). A policy violation returns evidence with `succeeded: false`, `status: "Refused"` and no passed step; no step runs. The policy is fixed at startup: a `policy` object in the call arguments is ignored and cannot widen it. The plan's own rights are still checked after the policy, so a plan can only narrow it.
- `analyze` calls `Fieri.Compiler.ScriptAnalysis.Analyze` and returns structured diagnostics (`severity`, `code`, `message`, `line`, `column`); the script is never executed.
- `validate_plan` checks the plan structure without running it. A missing or non-array `steps` returns `{"valid": false, "message": "... 'steps' ..."}`; a structurally valid plan with no blocking findings returns `valid: true`.
- Invalid JSON bytes on a line return a JSON-RPC parse error (`-32700`) with `id: null`; the server then continues reading and answers the next valid request on the same connection.
- Limits: this is a protocol adapter, not an isolation boundary (R-SEC1). `Fieri.Process.Run` keeps its own allow-list. There is no transport other than stdio and no network/HTTP MCP.
- Evidence (.NET SDK 10.0.404, Linux aarch64, base commit b050173): `dotnet build Fieri.slnx -c Release` 0 warnings, 0 errors; `dotnet test Fieri.slnx -c Release` Passed: 146, Failed: 0, Skipped: 0, Total: 146; `dotnet test Fieri.slnx -c Release --filter "FullyQualifiedName~McpServerTests"` Passed: 7, Failed: 0, Skipped: 0, Total: 7. The smoke command above was also run by hand and answered `initialize`, `tools/list`, `run_plan`, `analyze`, `validate_plan` and the parse error.
