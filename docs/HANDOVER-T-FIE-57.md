# Handover: T-FIE-57 — `fieri bench --direct`

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `src/Fieri.Cli/Bench.cs`: `--direct` in `Bench.ParseOptions` (`BenchOptions.Direct`, refused when given twice) and in
  `bench --help`. `Bench.DirectCommands(plan)` turns each `Fieri.Process.Run` step into one command line, `command`
  followed by `argv` (or `argv` alone when there is no `command`); any other step is refused. `Bench.RunDirectAsync`
  runs those command lines directly (no shell, no preflight, executor, TRX logger or evidence), timed like every other
  case, and returns the `overhead` object. A nonzero exit stops the bench (`BenchFailedException`, case `self-check-direct`).
  `Bench.SelfCheckPlan()` exposes the built-in self-check plan, parsed.
- `src/Fieri.Cli/Program.cs`: `fieri bench --direct` adds `overhead` to the JSON, with the `self-check` case's median as
  `throughFieriMedianMs`. The CLI only ever passes the built-in self-check plan; no plan is read from a file. No other
  command or option was added, and plan execution and the self-check plan format are unchanged.
- `tests/Fieri.Tests/BenchDirectTests.cs` (new, 7 tests), including
  `BenchDirectRun_BuildsArgvFromSelfCheckPlan_AndRunsSameCommandsDirectly` (a one-step plan with argv
  `["echo","direct-bench"]`: `commandCount` 1, exit code 0) and `CliBenchDirectOption_IsParsed`.
- `tests/Fieri.Tests/ReadmeClaimsTests.cs`: two new tests (no stale key-generation claim; README, AUDIT and ROADMAP state
  the `bench --direct` gap). The class had no namespace, so the required filter `.ReadmeClaimsTests.` matched no test;
  it is now in `Fieri.Tests`. The four existing tests are unchanged.
- `tests/Fieri.Tests/ImplementationStatusTests.cs`: T-FIE-57 added to the listed slices.
- `README.md`: `bench --direct` described; the stale "Key generation and distribution are not provided" is replaced
  (`fieri key new` exists; distribution and deciding whose keys to trust are still not provided); the `bench --direct`
  overhead measurement is listed under "What is still missing". `docs/AUDIT.md` and `docs/ROADMAP.md` state the same gap.
- `docs/PERFORMANCE.md`: one `bench --direct` section with the one real run. `docs/IMPLEMENTATION-STATUS.md`: a T-FIE-57 section.

## Commands run and real results

Host: .NET SDK 10.0.115, Linux x86_64, Ubuntu 24.04.4 LTS (container `f0f1b6296ffa`), from the repository root.

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 615, Failed 0, Skipped 8, Total 623. Skipped: the 3 live bwrap tests in
  `BwrapWorkerIsolationTests` and the 5 live Windows tests in `JobObjectWorkerLimitsTests`, by their own probes.
- `dotnet test Fieri.slnx -c Release --filter .BenchDirectTests.`: Passed 7, Failed 0.
- `dotnet test Fieri.slnx -c Release --filter .ReadmeClaimsTests.`: Passed 6, Failed 0.
- `dotnet test Fieri.slnx -c Release --filter "FullyQualifiedName~ImplementationStatusTests"`: Passed 24, Failed 0.
- `dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --direct --warmup 0 --repeat 1` at commit `a059c16`
  on 11 December 2026: exit 0; self-check through Fieri 38174.055 ms, the same three commands directly 36934.634 ms,
  `overheadMs` 1239.421, `overheadRatio` 1.034 (see `docs/PERFORMANCE.md`).

## Still open

- A trustworthy overhead figure: warm, repeated samples on more than one machine. The recorded run is one cold sample,
  and the Fieri side's test step also writes a TRX file. Until then the number is not a performance claim.
- `BenchDirectTests` start `echo` and `false` as real processes, so they assume a Unix-like host.
