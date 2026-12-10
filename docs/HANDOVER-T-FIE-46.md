# Handover: T-FIE-46 — `fieri bench --extended` and `--compare`

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `src/Fieri.Cli/Bench.cs`
  - `Bench.ParseOptions` parses `--extended` and `--compare <file>` as well as `--warmup`/`--repeat`. Giving either new flag twice, or `--compare` with no file, exits 2. `Bench.Parse` keeps its old signature.
  - `Bench.SelectedCaseNames(extended)` returns the case ids a run selects: the default three, plus `worker-protocol-echo-10` and `skill-store-lookup-100` with `--extended`.
  - Every case in the JSON now carries `"result": "Passed"` (a failing case throws and is never reported).
  - `Bench.RunAsync(warmup, repeat, extended, …)` runs the two extended cases after the three default cases when `extended` is true. The old overload runs exactly the default three.
  - `BenchCompare` loads and checks a baseline, compares a report with it (`comparison` object), computes the exit code (`BenchCompare.ExitCode`) and writes the one-line verdict.
  - `Bench.Usage` (`bench --help`) describes both flags, the same-environment rule and exit code 3.
- `src/Fieri.Cli/Program.cs`: only the body of `BenchAsync`. It reads the baseline before running anything, adds `comparison` to the JSON, prints the verdict to stderr, and returns `BenchCompare.ExitCode` (3 on a regression).
- `tests/Fieri.Tests/BenchCompareTests.cs`: new tests (below).
- `docs/PERFORMANCE.md`: a new section, "Extended cases and baseline comparison (T-FIE-46)", with one real `--extended` run.

Not changed: the default case list and output, `tests/Fieri.Tests/BenchTests.cs`, and Fieri.Core (worker protocol, skill store) and their tests.

## Behaviour

- `--extended` adds two cases. `worker-protocol-echo-10` sends 10 framed echo requests through an in-process `WorkerServer` over memory streams. No process is started, and it is not isolation. `skill-store-lookup-100` does 100 `Find` lookups in a `MemorySkillStore` holding 100 candidates, and filling the store is not timed.
- `--compare baseline.json` takes a saved `fieri bench` JSON. It reads `sdk`, `os`, `arch`, `machine` and `cases[].name`/`cases[].medianMs`.
- Same-environment rule: regressions are judged only when `sdk`, `os`, `arch` and `machine` all match exactly. `commit` is ignored. When they match, the comparison `verdict` is `same-environment`. If any of the four differs, the verdict is `different-environment`, the `outcome` is `not-judged` and the exit code is 0. This follows the reviewer's answer in round 4: a cross-environment baseline cannot prove a same-environment regression, so the mismatch is reported without failing the comparison.
- Regression: in the same environment, a case regresses when its median is above 1.5 × the baseline median and more than 1 ms above it. The verdict stays `same-environment`, the `outcome` is `regression`, `regressions` names the case ids, and the exit code is **3**.
- A missing or malformed baseline exits 2 before running.

The full JSON shape and the exit codes are in `docs/PERFORMANCE.md`.

## Tests (`BenchCompareTests`)

| Test | Acceptance criterion |
|---|---|
| `ExtendedCaseIdsAddWorkerProtocolAndSkillStore` | the ids `--extended` selects contain both new ids and are exactly the default ids plus those two; a real `bench --extended` runs those ids in that order |
| `ExtendedRunReportsPassedForNewCases` | a real `bench --extended` run has entries for both new ids with `result` `Passed` and more than zero samples |
| `DefaultRunCaseIdsUnchanged` | with no flags the selected ids, and the ids a real `bench` run reports, equal the hard-coded `echo-10`, `self-check`, `direct-echo-10` and contain neither new id |
| `CompareSameEnvironmentEqualMedianVerdictAndExitZero` | a baseline from this environment with medians equal to the current run: verdict `same-environment`, exit code 0; also end to end through `bench --compare` |
| `CompareRegressionExitsThree` | a same-environment baseline with `direct-echo-10` at 0.001 ms: exit 3, `regressions` and stderr name `direct-echo-10` |
| `CompareDifferentEnvironmentDoesNotRegress` | (theory: a different `os`, a different `sdk`) baseline with 0 ms medians: exit 0, verdict `different-environment` (not `same-environment`), no regressions |

Additional tests cover cases missing on either side, bad baselines (exit 2, nothing runs), bad flags, `--help`, and the ratio/floor rule. As in `BenchTests`, the `self-check` case uses a fake process runner in tests. The others run for real.

## Check commands

```
dotnet test Fieri.slnx -c Release --filter BenchCompareTests
dotnet test Fieri.slnx -c Release --filter .BenchCompareTests.ExtendedCaseIdsAddWorkerProtocolAndSkillStore
dotnet test Fieri.slnx -c Release --filter .BenchCompareTests.ExtendedRunReportsPassedForNewCases
dotnet test Fieri.slnx -c Release --filter .BenchCompareTests.DefaultRunCaseIdsUnchanged
```

A `--filter` value with no operator means `FullyQualifiedName~<value>` to VSTest. The leading-dot filters only match because `BenchCompareTests` is in the namespace `Fieri.Tests` (full name `Fieri.Tests.BenchCompareTests.…`); in the global namespace they matched nothing.

## Evidence

Real results from round 6, on the committed code at `3ef0fd1`. Round 6 changed only these two docs, with no code or test change (sdk `10.0.115`, `Ubuntu 24.04.1 LTS`, `Arm64`). Every item here can be run again from the repository root:

- `dotnet build Fieri.slnx -c Release`: 0 errors, 0 warnings.
- `dotnet test Fieri.slnx -c Release`: Passed 526, Failed 0, Skipped 8 (existing platform-gated bwrap and Job Object tests), Total 534.
- `dotnet test Fieri.slnx -c Release --filter BenchCompareTests`: 25 passed, 0 failed.
- `--filter .BenchCompareTests.ExtendedCaseIdsAddWorkerProtocolAndSkillStore`: 1 passed. `--filter .BenchCompareTests.ExtendedRunReportsPassedForNewCases`: 1 passed. `--filter .BenchCompareTests.DefaultRunCaseIdsUnchanged`: 1 passed.
- The built CLI, using the two commands in `docs/PERFORMANCE.md` ("Real runs with `--extended` and `--compare`"), with the self-check run for real:
  - `--warmup 1 --repeat 3`: the baseline run exited 0 with all five cases `Passed`. The `--compare` run exited 0, with verdict `same-environment` and outcome `no-regression`.
  - `--warmup 0 --repeat 1`: the baseline run exited 0. The `--compare` run exited **3**, with verdict `same-environment`, outcome `regression` and `echo-10` flagged (22.747 → 71.704 ms). The code was the same, so this was a false alarm from one cold sample, and it is recorded as it happened.

The round-5 evidence was dropped. It cited hand-edited baseline files in `/tmp` and a tree with uncommitted changes, so nobody could run it again. The regression and different-environment cases are proven by the `BenchCompareTests` tests above, which write their own baselines.

## Left for others

- `README.md` (the `fieri bench` bullet), the top-level usage line in `Program.cs` (outside `BenchAsync`) and `docs/IMPLEMENTATION-STATUS.md` were outside this task's paths. They still describe only `--warmup`/`--repeat` and three cases, and should mention `--extended` and `--compare` (R-DOC1, R-EVID1).
- The 1.5× / 1 ms threshold is fixed and not configurable. With few samples, it catches only large slowdowns.
- `skill-store-lookup-100` shows that `Find` re-parses every record on each call, about 1.2 ms per lookup at 100 entries. That cost is reported here, not changed.
