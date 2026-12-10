# Handover: T-FIE-46 — `fieri bench --extended` and `--compare`

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `src/Fieri.Cli/Bench.cs`
  - `Bench.ParseOptions` parses `--extended` and `--compare <file>` as well as `--warmup`/`--repeat`. Giving either new flag twice, or `--compare` with no file, exits 2. `Bench.Parse` keeps its old signature.
  - `Bench.RunAsync(warmup, repeat, extended, …)` runs the two extended cases after the three default cases when `extended` is true. The old overload runs exactly the default three.
  - `BenchCompare` loads and checks a baseline, compares a report with it (`comparison` object), and writes the one-line verdict.
  - `Bench.Usage` (`bench --help`) describes both flags, the same-environment rule and exit code 3.
- `src/Fieri.Cli/Program.cs`: only the body of `BenchAsync`. It reads the baseline before running anything, adds `comparison` to the JSON, prints the verdict to stderr, and returns 3 on a regression.
- `tests/Fieri.Tests/BenchCompareTests.cs`: new tests (below).
- `docs/PERFORMANCE.md`: a new section, "Extended cases and baseline comparison (T-FIE-46)", with one real `--extended` run.

Not changed: the default case list and output, `tests/Fieri.Tests/BenchTests.cs`, and Fieri.Core (worker protocol, skill store) and their tests.

## Behaviour

- `--extended` adds two cases. `worker-protocol-echo-10` sends 10 framed echo requests through an in-process `WorkerServer` over memory streams. No process is started, and it is not isolation. `skill-store-lookup-100` does 100 `Find` lookups in a `MemorySkillStore` holding 100 candidates, and filling the store is not timed.
- `--compare baseline.json` takes a saved `fieri bench` JSON. It reads `sdk`, `os`, `arch`, `machine` and `cases[].name`/`cases[].medianMs`.
- Same-environment rule: regressions are judged only when `sdk`, `os`, `arch` and `machine` all match exactly. `commit` is ignored. If any of the four differs, the verdict is `environments-differ` and the exit code is 0.
- Regression: in the same environment, a case regresses when its median is above 1.5 × the baseline median and more than 1 ms above it. The verdict is then `regression` and the exit code is **3**.
- A missing or malformed baseline exits 2 before running.

The full JSON shape and the exit codes are in `docs/PERFORMANCE.md`.

## Tests (`BenchCompareTests`)

| Test | Acceptance criterion |
|---|---|
| `ExtendedAddsWorkerProtocolAndSkillStoreCases` | `bench --extended` exits 0, lists the 3 default cases and the 2 new ones |
| `DefaultBenchCasesUnchanged` | `bench` with no flags exits 0, lists exactly `echo-10`, `self-check`, `direct-echo-10` and neither new case |
| `CompareSameEnvironmentPasses` | baseline with this environment and slower medians: exit 0, `sameEnvironment` true, `no-regression` |
| `CompareRegressionExitsThree` | baseline with `direct-echo-10` at 0.001 ms: exit 3, `regression` naming `direct-echo-10` |
| `CompareDifferentEnvironmentRefusesRegression` | baseline with another `machine` and 0 ms medians: exit 0 (not 3), `environments-differ`, no regressions |

Additional tests cover cases missing on either side, bad baselines (exit 2, nothing runs), bad flags, `--help`, and the ratio/floor rule. As in `BenchTests`, the `self-check` case uses a fake process runner in tests. The others run for real.

## Check command

The spec's check (`--filter FullyQualifiedName~BenchCompareTests`) was left out because `~` is not a plain word. This command runs the same tests by name using only plain words:

```
dotnet test Fieri.slnx -c Release --filter BenchCompareTests
```

A `--filter` value with no operator means `FullyQualifiedName~<value>` to VSTest. It ran 22 tests, all passed, and they include all five acceptance tests above: `ExtendedAddsWorkerProtocolAndSkillStoreCases`, `DefaultBenchCasesUnchanged`, `CompareSameEnvironmentPasses`, `CompareRegressionExitsThree` and `CompareDifferentEnvironmentRefusesRegression`.

## Evidence

- `dotnet build Fieri.slnx -c Release`: 0 errors, 0 warnings.
- `dotnet test Fieri.slnx -c Release --filter BenchCompareTests`: 22 passed, 0 failed.
- `dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~Bench`: 33 passed, 0 failed.
- `dotnet test Fieri.slnx -c Release`: Passed 515, Failed 0, Skipped 8 (existing platform-gated tests), Total 523.
- One real `--extended` run and one `--compare` run are recorded in `docs/PERFORMANCE.md`.

## Left for others

- `README.md` (the `fieri bench` bullet), the top-level usage line in `Program.cs` (outside `BenchAsync`) and `docs/IMPLEMENTATION-STATUS.md` were outside this task's paths. They still describe only `--warmup`/`--repeat` and three cases, and should mention `--extended` and `--compare` (R-DOC1, R-EVID1).
- The 1.5× / 1 ms threshold is fixed and not configurable. With few samples, it catches only large slowdowns.
- `skill-store-lookup-100` shows that `Find` re-parses every record on each call, about 1.2 ms per lookup at 100 entries. That cost is reported here, not changed.
