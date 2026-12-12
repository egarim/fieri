# Handover: T-FIE-61 — paired `bench --direct`: alternating pairs, TRX logger on both sides, a noise verdict

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `src/Fieri.Cli/Bench.cs` (the only code file changed; `Program.cs` and `Fieri.Core` are untouched):
  - `Bench.RunDirectAsync` keeps the signature the CLI calls. When the plan passes the `Fieri.Process.Run` preflight
    (the built-in self-check plan does), it builds a `Bench.SelfCheckPairRunner` with a `ProcessToolRunner` and times
    pairs. A plan the preflight refuses cannot run through Fieri, so it is timed directly alone as in T-FIE-57, and
    `paired` is null. This is the path the existing `echo`/`false` tests use. A new overload takes an `IBenchPairRunner`.
  - `Bench.RunPairsAsync` / `Bench.PairOrder`: `--warmup` untimed pairs, then `--repeat` timed pairs, Fieri-direct in
    even pairs and direct-Fieri in odd ones (F, D, D, F, F, D, D, F for four pairs).
  - `Bench.RunDirectSideAsync`: the direct commands, with `TestResultsLayout.BuildArguments` adding the same
    `--logger trx;LogFilePrefix=fieri --results-directory …` to `dotnet test` that the Fieri process runner adds; the TRX
    is read with `TrxParser.ParseDirectory`. A nonzero exit is returned (`Failure`); the bench wrapper still throws
    `BenchFailedException` with the T-FIE-57 message.
  - `PairStats` (pure): per-pair difference = Fieri minus direct, the medians, min, max, and `NoiseMs` = MAD of the differences.
  - `OverheadVerdict` (pure): `too-few-samples` (< 3 pairs), `within-noise` (|median diff| ≤ 2 × noiseMs), `overhead`, `faster`.
  - `overhead.paired` (`Bench.PairedJson`) is the only key added; the T-FIE-57 keys keep their names and meaning. With
    pairs, the direct timings are the direct side of the pairs; `overheadMs`/`overheadRatio` still use the separate
    `self-check` case median and are not paired. `bench --help` describes the pairs and verdicts.
- Tests: `tests/Fieri.Tests/BenchPairedTests.cs` (new, 6 tests: `AlternatingPairOrderIsCounterbalanced`,
  `DirectSideWritesTrx`, `PairStatsComputesMediansDiffRangeAndMad`, `OverheadVerdictClassifiesNoise`,
  `BenchJsonEmitsPairedOverhead`, `SelfCheckPairRunner_FieriSideRunsThePlanThroughProcessRun`);
  `BenchDirectTests.LegacyOverheadKeysRemainAlongsidePaired`; `ReadmeClaimsTests.ReadmeDescribesPairedDirectBench`.
  No existing assertion was changed.
- Docs: README (what `--direct` does now; the gap line), `docs/AUDIT.md`, `docs/ROADMAP.md`, `docs/PERFORMANCE.md`
  (a new section with the real paired run), `docs/IMPLEMENTATION-STATUS.md` (a T-FIE-61 section).

## A spec inconsistency, and how it was resolved

The acceptance criterion for `PairStatsComputesMediansDiffRangeAndMad` feeds Fieri 100, 110, 120 and direct 130, 140,
150 and expects "diff median 30, min 30, max 30". `OverheadVerdictClassifiesNoise` expects positive differences to
mean `overhead` and negative ones `faster`. For both to hold, the difference must be Fieri minus direct. With these
samples that is **-30** in every pair. The test asserts the magnitude 30 (`Math.Abs`), the sign -30, and the reverse
case (Fieri 130… vs direct 100… gives +30). Making the difference direct minus Fieri would have called a faster Fieri
`overhead`, so that option was rejected.

## Commands run and real results

Host: .NET SDK 10.0.116, Linux x86_64, Ubuntu 24.04.4 LTS (container `00db33fec74e`), from the repository root.

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 653, Failed 0, Skipped 8, Total 661 (the same 8 probe-based skips).
- Filtered: `BenchPairedTests` 6/6, `BenchDirectTests` 8/8, `ReadmeClaimsTests` 7/7, `ImplementationStatusTests` 24/24.
- `dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --direct` at commit `8ff3118` on 12 December 2026:
  exit 0 after 11 min 12 s. 5 pairs after 1 warm-up pair. Medians: Fieri 37811.952 ms, direct 38852.221 ms, diff
  -649.659 ms. `diffMin` -2518.107, `diffMax` 2477.349, `noiseMs` 1868.448, verdict `within-noise`. The unpaired
  T-FIE-57 `overheadMs` of the same run was -2515.208.

## Still open

- Paired runs on more than one machine, and with more pairs; on this machine 5 pairs cannot resolve an overhead below
  about 3.7 s (2 × `noiseMs`).
- `ImplementationStatusTests` (outside this task's paths) does not list T-FIE-61 yet.
- The direct side starts `dotnet` from `PATH`; the Fieri process runner prefers the running `dotnet` host. On a
  machine where they differ, the two sides would run different hosts.
