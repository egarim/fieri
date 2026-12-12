# Handover: T-FIE-62 — `fieri bench-summary`: paired `--direct` runs of many machines, one verdict each and overall

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `src/Fieri.Cli/BenchSummary.cs` (new): `fieri bench-summary run.json...`. It reads each file (one saved
  `bench --direct` run), requires `sdk`, `os`, `arch`, `machine` (string or null) and a non-empty
  `overhead.paired.diffSamplesMs` of finite numbers, and ignores everything else. Runs are grouped by those four fields
  (first-seen order). Each group's differences are pooled and judged with the existing `OverheadVerdict.Classify`, so
  the rule is the one `bench --direct` uses. Output: a header, one `machine <m> (sdk …, os …, arch …): runs N, pairs N,
  diff median X ms, noise Y ms: <verdict>` line per group, `overall: <verdict>` and `scope: single-machine|multi-machine`.
  Bad input exits 2 with `fieri bench-summary: <path>: …` on stderr; a summary exits 0 whatever the verdicts.
- `src/Fieri.Cli/Program.cs`: the `bench-summary` case and a usage entry. `Bench.cs`, `Fieri.Core` and the bench JSON
  schema are unchanged. The command runs no benchmark, starts no process, runs no C# and uses no network.
- Fixtures `tests/Fixtures/BenchRuns/`: `docs-paired-run.json` (the JSON block now embedded in `docs/PERFORMANCE.md`),
  `single-within-noise.json` (a copy of it), `mixed-a.json` / `mixed-b.json` (synthetic, marked with a `note`).
- Tests: `tests/Fieri.Tests/BenchSummaryTests.cs` (9 methods, 15 cases, covering the five acceptance criteria plus grouping,
  the overall rule, non-paired inputs, bad arguments, and a source check that the command names no process/network/compiler API);
  `ReadmeClaimsTests.ReadmeDescribesBenchSummary`. No existing assertion was changed.
- Docs: README, `docs/AUDIT.md`, `docs/ROADMAP.md`, `docs/PERFORMANCE.md` (a new section), `docs/IMPLEMENTATION-STATUS.md`.

## Two spec points, and how they were resolved

1. **The documented JSON did not exist.** The spec says the fixture must equal "the real paired `bench --direct` run
   embedded in `docs/PERFORMANCE.md`", but the page held only tables, and the full printed JSON of the T-FIE-61 run
   was not kept anywhere in the repository. Rather than invent values, the new PERFORMANCE.md section embeds a JSON
   block holding exactly the fields the page already recorded from that run, in the shape `bench --direct` prints,
   and says plainly that `cases` and the TRX `reason` were not kept. `directMedianMs` is the documented
   `medians.directMs`; `order`, `minPairs` and `noiseFactor` are the T-FIE-61 code constants. No new benchmark was run.
2. **`single-machine` vs. "`overall: within-noise`" for one file.** The spec lists the overall verdicts as
   single-machine, within-noise, overhead, faster, mixed, but AC1 requires one machine to print `overall: within-noise`.
   Both hold by printing the agreed verdict on the `overall:` line and `single-machine` (or `multi-machine`) on a
   separate `scope:` line. If every group is `too-few-samples`, the overall is `too-few-samples` (the per-group rule
   carried through); any disagreement, including with a `too-few-samples` group, is `mixed`.

## Commands run and real results

Host: .NET SDK 10.0.116, Linux aarch64, Ubuntu 24.04.1 LTS (container `9e63e5cd43a8`), from the repository root.

- `dotnet build Fieri.slnx -c Release`: 0 warnings, 0 errors.
- `dotnet test Fieri.slnx -c Release`: Passed 669, Failed 0, Skipped 8, Total 677.
- `dotnet test Fieri.slnx -c Release --filter .ReadmeClaimsTests.`: 8/8. `BenchSummaryTests` 15/15. `ImplementationStatusTests` 24/24.
- `fieri bench-summary tests/Fixtures/BenchRuns/docs-paired-run.json`: exit 0, the four lines shown in PERFORMANCE.md.

## Still open

- A real paired `bench --direct` run from a second machine, so a summary is `multi-machine` on real data. The
  `bench --direct` overhead measurement across machines stays a known gap.
- `ImplementationStatusTests` (outside this task's paths) does not list T-FIE-62.
