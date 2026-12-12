# Performance evidence: `fieri bench` (T-FIE-16)

`fieri bench` measures how long Fieri's plan executor takes for three fixed cases and prints the result as JSON. It shows the executor's overhead **for those cases on the machine where it ran**, and nothing more. It does not show that Fieri is faster or cheaper than anything else, and it makes no general performance claim.

## How to run it

```sh
dotnet run --project src/Fieri.Cli -- bench                         # defaults: --warmup 1 --repeat 5
dotnet run --project src/Fieri.Cli -- bench --warmup 1 --repeat 1   # the gate's quick run
dotnet run --project src/Fieri.Cli -- bench --help
```

Each case runs `--warmup` times untimed, then `--repeat` times timed with a monotonic `Stopwatch`. Run the bench from the repository root or below it; it finds the folder that holds `Fieri.slnx`. Progress lines and the self-check's `dotnet` output go to stderr, and the JSON goes to stdout. A failing run in any case stops the bench with exit code 1 and prints no JSON, because a failed run is not a timing. Bad arguments exit with code 2.

## The three cases

| Case | What one timed run does |
|---|---|
| `echo-10` | One 10-step plan of the in-process `echo` capability (the one `fieri run` registers) through `Fieri.Core.PlanExecutor`, with preflight, schema checks and step evidence. No process is started. |
| `self-check` | The built-in self-check plan (`dotnet restore Fieri.slnx`, `dotnet build Fieri.slnx -c Release`, `dotnet test Fieri.slnx -c Release`) through `PlanExecutor` and the allow-listed `Fieri.Process.Run` capability. Unlike `fieri self-check`, it writes no evidence file. |
| `direct-echo-10` | The same 10 echo messages started as 10 direct OS processes (`echo <message>`, or `cmd /c echo` on Windows), one after the other, without Fieri. |

## The JSON

Top-level keys: `commit` (git HEAD at run time, or null), `sdk` (`dotnet --version` in the repository root, or null), `os`, `arch`, `machine` (`Environment.MachineName`) and `cases`. `cases` holds exactly three objects in the order above. Each has `name`, `steps`, `warmup`, `repeat`, `medianMs`, `p95Ms` and `samplesMs` (every timed sample, in ms, rounded to 3 decimals). The median is the middle sample (or the mean of the two middle samples). The p95 is the nearest-rank 95th percentile, so with fewer than 20 samples it is the slowest sample.

## One real run

`dotnet run --project src/Fieri.Cli -- bench --warmup 1 --repeat 1`, exit 0. Values are copied from the printed JSON:

| Field | Value |
|---|---|
| `commit` | `5535c81d6afc8d46f893920939530826a56cc0f9` |
| `machine` | `6541d914392a` (a container host name) |
| `sdk` | `10.0.404` |
| `os` / `arch` | `Ubuntu 24.04.5 LTS` / `Arm64` |

| Case | Steps | Warm-up | Repeat | `medianMs` | `p95Ms` | `samplesMs` |
|---|---|---|---|---|---|---|
| `echo-10` | 10 | 1 | 1 | 0.144 | 0.144 | 0.144 |
| `self-check` | 3 | 1 | 1 | 7741.195 | 7741.195 | 7741.195 |
| `direct-echo-10` | 10 | 1 | 1 | 8.538 | 8.538 | 8.538 |

## What this shows and what it does not

What it shows, for this run only:

- Running a 10-step in-process plan through `PlanExecutor` took 0.144 ms. That is the executor's own cost (preflight, schema checks, evidence) for trivial steps.
- The self-check plan took about 7.7 s. Almost all of that is `dotnet restore`, `build` and `test` themselves. This bench does not split the executor's share out of that time.
- Starting 10 `echo` processes directly took 8.538 ms.

What it does not show:

- It does not compare like with like between `echo-10` and `direct-echo-10`. The first runs in-process and the second starts OS processes, so the gap between them is process start-up cost, not an advantage of Fieri.
- It makes no claim about other plans, other capabilities, other machines, or Fieri compared with any other tool.
- It does not benchmark isolation, untrusted code or malicious plans. Nothing like that exists to measure (R-SEC1).
- A single sample is a single sample, and the timings come from a shared container. Use `--repeat` above 1 and read the p95 and the raw samples, not only the median.

## Extended cases and baseline comparison (T-FIE-46)

Two flags were added. Without them, `fieri bench` runs the same three cases and prints the same JSON as before.

```sh
dotnet run --project src/Fieri.Cli -- bench --extended                          # 3 default cases + 2 extended cases
dotnet run --project src/Fieri.Cli -- bench --extended > baseline.json          # save a baseline
dotnet run --project src/Fieri.Cli -- bench --extended --compare baseline.json  # compare a later run with it
```

### `--extended`

After the three default cases, in this order:

| Case | Steps | What one timed run does |
|---|---|---|
| `worker-protocol-echo-10` | 10 | 10 length-framed `echo` requests (token, id, capability, arguments) are read by a `Fieri.Core.WorkerServer` session from an in-memory stream. The session checks the token, validates the input and output schemas and writes 10 framed responses, and the bench then checks every response. The session runs **in this process**. No worker process is started, so this measures the protocol's framing and checks, not process start-up or isolation. |
| `skill-store-lookup-100` | 100 | 100 `Find(fingerprint)` lookups in a `MemorySkillStore` that holds 100 pending candidates (one-step echo plans, each with its own fingerprint). Filling the store happens once and is not timed. `Find` re-reads and re-parses every record line on each call, so a lookup costs time proportional to the store's size. |

A failing run in an extended case stops the bench with exit code 1, the same as a default case. Every case in the output, default or extended, carries `"result": "Passed"`: a case that fails is never reported, the bench stops instead.

### `--compare baseline.json`

The baseline is the JSON a previous `fieri bench` run printed. A relative path is resolved from the current directory. Only these fields are read:

```json
{
  "commit": "…",
  "sdk": "10.0.115", "os": "Ubuntu 24.04.1 LTS", "arch": "Arm64", "machine": "e28356a25b01",
  "cases": [ { "name": "echo-10", "medianMs": 0.051 }, … ]
}
```

`sdk`, `os`, `arch` and `machine` must be present, each a string or null. `cases` must be an array where every case has a non-empty, unique `name` and a finite, non-negative `medianMs`. Other fields, such as `p95Ms` and `samplesMs`, are allowed and ignored. A missing, unreadable or malformed baseline exits with code 2 before any case runs.

**The same-environment rule.** The environment fingerprint is the four fields `sdk`, `os`, `arch` and `machine`. `commit` is not part of it, because comparing commits is the point. A regression is judged only when all four match the current run exactly. Then the comparison verdict is `same-environment`. Otherwise the verdict is `different-environment`, the outcome and every case are `not-judged`, no case is called a regression, and the exit code is 0: the mismatch is reported, but it does not fail the comparison. A timing from another machine, OS, architecture or SDK says nothing about this change.

**Regression.** In the same environment, a case regresses when its current `medianMs` is above **1.5 ×** the baseline median **and** more than **1 ms** above it. The floor stops sub-millisecond jitter in cases such as `echo-10` from counting. If any case regresses, the verdict stays `same-environment`, the outcome is `regression`, the regressed case ids are listed in `regressions` and on stderr, and the exit code is **3**.

**Output.** The usual JSON is printed with one extra top-level key, `comparison`:

| Key | Meaning |
|---|---|
| `baseline` | the baseline's full path |
| `baselineCommit` | the baseline's `commit` |
| `sameEnvironment` | true when `sdk`, `os`, `arch` and `machine` all match |
| `environmentDifferences` | `{ field, baseline, current }` for each field that differs |
| `regressionRatio`, `regressionFloorMs` | 1.5 and 1.0 |
| `verdict` | `same-environment` or `different-environment` |
| `outcome` | `no-regression` or `regression` (same environment), `not-judged` (different environment) |
| `regressions` | names of the regressed cases |
| `cases` | `{ name, status, baselineMedianMs, currentMedianMs }` per case. `status` is `ok`, `regression`, `not-judged` (environments differ), `not-in-baseline` (ran now, absent from the baseline) or `not-run` (in the baseline, not run now, for example an extended case without `--extended`) |

stderr ends with a one-line verdict, for example `fieri bench: same environment, regression against /path/baseline.json: direct-echo-10` or `fieri bench: different environment from /path/baseline.json (os); no regression is judged`.

Exit codes: 0 means a run with no regression, or environments that differ. 1 means a case failed. 2 means bad arguments or a bad baseline. 3 means a regression in the same environment.

### Real runs with `--extended` and `--compare`

All four runs used the committed code at `3ef0fd1` with nothing uncommitted. Each one is a run of the Release build, made with `dotnet build Fieri.slnx -c Release`, from the repository root. Environment: `sdk` `10.0.115`, `os` `Ubuntu 24.04.1 LTS`, `arch` `Arm64`, in a container. The self-check ran for real, with other work on the machine. To repeat them:

```sh
dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --extended --warmup 1 --repeat 3 > baseline.json
dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --extended --warmup 1 --repeat 3 --compare baseline.json
```

With `--warmup 1 --repeat 3`, the first run exited 0 with every case `Passed`. The second run, against that output, exited 0. Its verdict was `same-environment`, its outcome `no-regression`, and stderr ended with `fieri bench: same environment as <path>/baseline.json, no regression`.

| Case | Steps | baseline `medianMs` | compared run `medianMs` |
|---|---|---|---|
| `echo-10` | 10 | 0.044 | 0.133 |
| `self-check` | 3 | 43497.524 | 48143.648 |
| `direct-echo-10` | 10 | 16.178 | 8.2 |
| `worker-protocol-echo-10` | 10 | 0.154 | 0.066 |
| `skill-store-lookup-100` | 100 | 121.847 | 124.584 |

With `--warmup 0 --repeat 1`, using the same two commands with those flags, the first run exited 0 with every case `Passed`. The second run exited **3**: its verdict was `same-environment`, its outcome `regression`, and stderr ended with `fieri bench: same environment, regression against <path>/baseline.json: echo-10`. `echo-10` went from 22.747 ms to 71.704 ms. The code had not changed, so this regression is a false alarm, and it shows that one cold sample is noise. Use a warm-up and `--repeat` above 1 for both the baseline and the compared run.

What this shows, and what it does not:

- The in-process worker protocol handled 10 echo requests in well under a millisecond once warm. It does not start a process. The worker numbers do not include starting a `fieri worker` process, and they say nothing about isolation (R-SEC1).
- 100 lookups in a 100-entry memory store took about 120 ms, roughly 1.2 ms per lookup, because each `Find` re-parses the whole record list. This measures the current store and is not a target.
- The 1.5× / 1 ms rule catches only large slowdowns, and only when the samples are warm. A `regression` verdict means "look at this", and it is not proof, as the cold run above shows. A `no-regression` verdict does not prove that there is no smaller slowdown.
- Regression, no-regression and different-environment verdicts on prepared baselines are covered by `BenchCompareTests`. These docs do not keep any hand-edited baseline files.

## MCP bench (T-FIE-50)

`fieri-mcp --bench` compares ten separate MCP tool calls with one ten-step `run_plan` call. It drives the real `McpServer` (the same newline-delimited JSON-RPC loop `fieri-mcp` runs on stdio) **in this process**, over in-memory pipes, with an echo-only policy built in memory.

```sh
dotnet run --project src/Fieri.Mcp -c Release -- --bench                          # defaults: --warmup 1 --repeat 5
dotnet run --project src/Fieri.Mcp -c Release -- --bench --warmup 2 --repeat 20
```

| Case | Round trips | What one timed run does |
|---|---|---|
| `mcp-calls-10` | 10 | Ten `tools/call` `run_plan` requests, each a one-step `echo` plan; each response is read and checked before the next request is sent. |
| `mcp-plan-10` | 1 | One `tools/call` `run_plan` request with a ten-step `echo` plan. |

The `initialize` handshake is done once per case and is not timed. Each response must be `Completed`, `succeeded` and carry the expected number of steps, or the bench stops with exit code 1 and prints no JSON. Bad arguments exit 2. Progress goes to stderr, JSON to stdout: a top-level `env` object (`os`, `arch`, `framework`, `cpus`) and a `cases` array with `name`, `steps`, `stepsPerCall`, `roundTrips`, `requestBytes`, `responseBytes` (UTF-8 bytes of the JSON-RPC lines, newline included, of one timed run), `warmup`, `repeat`, `medianMs`, `p95Ms` (nearest rank) and `samplesMs`.

### One real run

`dotnet run --project src/Fieri.Mcp -c Release -- --bench` at commit `d6905846c0d696b2fcd70c02b2ae7d7482fee67e`, exit 0. Environment: `Ubuntu 24.04.1 LTS`, `Arm64`, `.NET 10.0.15`, 2 CPUs, in a shared container.

| Case | Steps | Round trips | `requestBytes` | `responseBytes` | `medianMs` | `p95Ms` | `samplesMs` |
|---|---|---|---|---|---|---|---|
| `mcp-calls-10` | 10 | 10 | 1780 | 9290 | 2.146 | 3.853 | 2.576, 3.853, 1.901, 1.226, 2.146 |
| `mcp-plan-10` | 10 | 1 | 870 | 2800 | 0.386 | 0.463 | 0.326, 0.417, 0.463, 0.386, 0.366 |

What this shows, for this run only: ten one-step calls sent about 2× the request bytes and 3.3× the response bytes of one ten-step call (each call carries its own JSON-RPC envelope and its own evidence manifest), and took about 5.6× the median time in process.

What it does not show: cross-process cost (no `fieri-mcp` process is started; stdio and pipe buffers of a real client are not measured), any network transport, and model latency (in a real agent each round trip is also one model turn, which this bench does not include). Five samples are few; use a larger `--repeat` and read p95 and the raw samples.

## Self-check through Fieri vs the same commands run directly: `bench --direct` (T-FIE-57)

```sh
dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --direct --warmup 0 --repeat 1
```

`--direct` runs the usual three cases (and the extended ones with `--extended`), then takes the command lines from the built-in self-check plan, each step's `command` followed by its `argv` (`dotnet restore Fieri.slnx`, `dotnet build Fieri.slnx -c Release`, `dotnet test Fieri.slnx -c Release`), and runs them directly as OS processes in the repository root, one after the other, with the same `--warmup` and `--repeat`. There is no preflight, executor, TRX logger or evidence, and no shell (since T-FIE-61 the direct `dotnet test` does get the TRX logger; see the next section). Their output is read and dropped, and they get the same `MSBUILDDISABLENODEREUSE`, `DOTNET_CLI_TELEMETRY_OPTOUT` and `DOTNET_NOLOGO` settings the Fieri process runner sets. A command that exits nonzero stops the bench with exit code 1, as a failing case does. Progress for this part is the stderr line `fieri bench: self-check-direct: …`.

The JSON gets one more top-level key, `overhead`: `commandCount`, `commands` (`step`, `argv`, `exitCode` of the last timed run), `warmup`, `repeat`, `directMedianMs`, `directP95Ms`, `directSamplesMs`, `throughFieriMedianMs` (the `self-check` case's median), `overheadMs` (that median minus `directMedianMs`) and `overheadRatio` (that median divided by `directMedianMs`).

### One real run

The command above, run on 11 December 2026 at commit `a059c16494d7cb3da70f767a9187bdb1eb80fa2a` (the T-FIE-57 code, nothing uncommitted), Release build, from the repository root, exit 0. Environment: `sdk` `10.0.115`, `os` `Ubuntu 24.04.4 LTS`, `arch` `X64`, `machine` `f0f1b6296ffa` (a container). Values are copied from the printed JSON:

| Field | Value |
|---|---|
| `commandCount` | 3 |
| `commands` | `dotnet restore Fieri.slnx` exit 0, `dotnet build Fieri.slnx -c Release` exit 0, `dotnet test Fieri.slnx -c Release` exit 0 |
| `throughFieriMedianMs` (`self-check` case) | 38174.055 |
| `directMedianMs` | 36934.634 |
| `overheadMs` | 1239.421 |
| `overheadRatio` | 1.034 |

The default cases in the same run: `echo-10` 35.47 ms, `self-check` 38174.055 ms, `direct-echo-10` 10.187 ms (one cold sample each).

What this shows, for this run only: the self-check plan through Fieri took about 1.2 s (3.4 %) longer than the same three commands started directly. What it does not show: the executor's own cost. This is one cold sample of each side. The through-Fieri side ran first, so it met any cold caches. Its `dotnet test` also writes a TRX file (`--logger trx`), which the direct side does not. The run-to-run spread of `dotnet restore`, `build` and `test` (see the 43.5 s and 48.1 s self-check medians of the same code above) is larger than this difference. A trustworthy overhead figure is still a known gap: it needs warm, repeated samples, `--repeat` above 1, on more than one machine.

## Paired `bench --direct`: alternating pairs, TRX on both sides, a noise verdict (T-FIE-61)

The T-FIE-57 run above compared one cold through-Fieri sample with one direct sample taken after it, and only the Fieri side wrote a TRX file. Since T-FIE-61 `--direct` measures the two sides as pairs:

- After the usual cases, `--warmup` untimed pairs and then `--repeat` timed pairs run. In each pair one side runs the self-check plan through the `PlanExecutor` with `Fieri.Process.Run` (no evidence file), and the other runs the same three commands directly. Pair 1 runs Fieri then direct, pair 2 direct then Fieri, and so on (`Bench.PairOrder`), so each side goes first equally often and drift or warm caches do not favour one side. The stderr progress line is `fieri bench: self-check-paired: …`.
- The direct `dotnet test` gets the TRX logger and results directory the Fieri process runner adds (`TestResultsLayout.BuildArguments`), under a temporary folder that is removed after each run, and its TRX is read with `TrxParser`. Both sides now do the same work.
- `overhead.paired` holds `pairs`, `warmup`, `order`, `fieriSamplesMs`, `directSamplesMs`, `diffSamplesMs` (Fieri minus direct, per pair), `medians` (`fieriMs`, `directMs`, `diffMs`), `diffMin`, `diffMax`, `noiseMs` (the median absolute deviation of the differences), `minPairs`, `noiseFactor`, `verdict` and `directTrx` (the TRX status and totals of the last direct run).
- `verdict` (`OverheadVerdict`): `too-few-samples` below 3 pairs; `within-noise` when |median difference| ≤ 2 × `noiseMs`; otherwise `overhead` (Fieri slower) or `faster` (Fieri faster).
- The T-FIE-57 keys stay. With pairs, `directMedianMs`, `directP95Ms` and `directSamplesMs` are the direct side of the pairs, and `overheadMs` and `overheadRatio` still use the separate `self-check` case's median, so they are not paired. Read `overhead.paired`.

### One real paired run

```sh
dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --direct
```

Run on 12 December 2026 at commit `8ff3118ccc8c72c7f3cc5d556a28cb34260c4dba` (the T-FIE-61 code, nothing uncommitted), Release build, from the repository root, with the defaults `--warmup 1 --repeat 5`. It exited 0 after 11 min 12 s. Environment: `sdk` `10.0.116`, `os` `Ubuntu 24.04.4 LTS`, `arch` `X64`, `machine` `00db33fec74e` (a container). Values are copied from the printed JSON:

| Field | Value |
|---|---|
| `pairs` | 5 (after 1 warm-up pair) |
| `fieriSamplesMs` | 38354.454, 37811.952, 36334.114, 37523.448, 39120.979 |
| `directSamplesMs` | 37003.711, 35334.603, 38852.221, 39666.12, 39770.638 |
| `diffSamplesMs` | 1350.743, 2477.349, -2518.107, -2142.672, -649.659 |
| `medians` | `fieriMs` 37811.952, `directMs` 38852.221, `diffMs` -649.659 |
| `diffMin` / `diffMax` | -2518.107 / 2477.349 |
| `noiseMs` | 1868.448 |
| `verdict` | `within-noise` |
| `directTrx` | `read`: 661 total, 653 passed, 0 failed, 8 skipped, no totals mismatch |

The commands all exited 0. The same run's `self-check` case had a median of 36337.013 ms over 5 samples. The unpaired T-FIE-57 keys gave `overheadMs` -2515.208 and `overheadRatio` 0.935. That figure says Fieri was 2.5 s faster, which only shows how far an unpaired comparison can move: the self-check case ran minutes before the direct runs.

What this shows, for this run only: on this machine, with the TRX logger on both sides, the difference between running the self-check plan through Fieri and running its commands directly was within the pair-to-pair noise. The median difference was -0.65 s against a noise of 1.87 s, and the differences ranged from -2.5 s to +2.5 s, with Fieri slower in 2 of the 5 pairs. What it does not show: an overhead figure below about 3.7 s (2 × `noiseMs`) on this machine, any other machine, or the executor's cost on plans other than the self-check. Five pairs are few; a larger `--repeat` narrows `noiseMs` only if the build and test times themselves are steady.

## Summarising saved paired runs: `fieri bench-summary` (T-FIE-62)

```sh
dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench --direct > run-$(hostname).json   # on each machine
dotnet src/Fieri.Cli/bin/Release/net10.0/Fieri.Cli.dll bench-summary run-*.json                # anywhere
```

`fieri bench-summary run.json...` reads saved `bench --direct` JSON files, one printed run per file, and prints a verdict per machine and one overall. It is read-only: it runs no benchmark, starts no process, runs no C# and uses no network. It reads only the files it is given, and it uses the same rule as `bench --direct`.

- Each file must be a JSON object with `sdk`, `os`, `arch` and `machine` (each a string or null) and a non-empty `overhead.paired.diffSamplesMs` of finite numbers. Other fields are ignored. A file that is missing, unreadable, not JSON, or not a paired run (T-FIE-61 or later) stops the command with exit code 2 and a `fieri bench-summary: <path>: …` line on stderr. No arguments, or an unknown option, also exit 2. A printed summary exits 0, whatever the verdicts are.
- Runs are grouped by the environment fingerprint `sdk`, `os`, `arch` and `machine`, the same four fields `--compare` uses. Within a group, the per-pair differences (Fieri minus direct) of all its runs are pooled and judged with `OverheadVerdict`: `too-few-samples` under 3 pairs, `within-noise` when |median difference| ≤ 2 × the MAD of the differences, otherwise `overhead` or `faster`. Runs from different groups are never pooled.
- Output: a header line, then one line per group, `machine <machine> (sdk …, os …, arch …): runs N, pairs N, diff median X ms, noise Y ms: <verdict>`, then `overall: <verdict>` and `scope: single-machine` or `scope: multi-machine`.
- The overall verdict is the groups' common verdict when they all agree, and `mixed` when they do not. With one group it is that group's verdict, and the `scope: single-machine` line says that the verdict comes from one machine and says nothing about any other.

### The T-FIE-61 paired run as JSON

The full JSON the T-FIE-61 run printed was not kept. The block below holds every field of that run that this page records above (its `cases` array and the TRX `reason` were not kept), in the shape `bench --direct` prints. `directMedianMs` is the documented `medians.directMs`. `order`, `minPairs` and `noiseFactor` are the T-FIE-61 constants. The fixture `tests/Fixtures/BenchRuns/docs-paired-run.json` is this JSON, and `BenchSummaryTests.DocsFixtureMatchesPerformanceDoc` checks that the two stay equal.

<!-- bench-summary-docs-run -->
```json
{
  "commit": "8ff3118ccc8c72c7f3cc5d556a28cb34260c4dba",
  "sdk": "10.0.116",
  "os": "Ubuntu 24.04.4 LTS",
  "arch": "X64",
  "machine": "00db33fec74e",
  "overhead": {
    "commandCount": 3,
    "commands": [
      { "step": "restore", "argv": ["dotnet", "restore", "Fieri.slnx"], "exitCode": 0 },
      { "step": "build", "argv": ["dotnet", "build", "Fieri.slnx", "-c", "Release"], "exitCode": 0 },
      { "step": "test", "argv": ["dotnet", "test", "Fieri.slnx", "-c", "Release"], "exitCode": 0 }
    ],
    "warmup": 1,
    "repeat": 5,
    "directMedianMs": 38852.221,
    "directSamplesMs": [37003.711, 35334.603, 38852.221, 39666.12, 39770.638],
    "throughFieriMedianMs": 36337.013,
    "overheadMs": -2515.208,
    "overheadRatio": 0.935,
    "paired": {
      "pairs": 5,
      "warmup": 1,
      "order": "fieri-direct on even pairs, direct-fieri on odd pairs",
      "fieriSamplesMs": [38354.454, 37811.952, 36334.114, 37523.448, 39120.979],
      "directSamplesMs": [37003.711, 35334.603, 38852.221, 39666.12, 39770.638],
      "diffSamplesMs": [1350.743, 2477.349, -2518.107, -2142.672, -649.659],
      "medians": { "fieriMs": 37811.952, "directMs": 38852.221, "diffMs": -649.659 },
      "diffMin": -2518.107,
      "diffMax": 2477.349,
      "noiseMs": 1868.448,
      "minPairs": 3,
      "noiseFactor": 2,
      "verdict": "within-noise",
      "directTrx": {
        "status": "read",
        "summary": { "total": 661, "passed": 653, "failed": 0, "skipped": 8 },
        "counted": { "total": 661, "passed": 653, "failed": 0, "skipped": 8 },
        "totalsMismatch": false
      }
    }
  }
}
```

`fieri bench-summary tests/Fixtures/BenchRuns/docs-paired-run.json` prints:

```text
fieri bench-summary: 1 run, 1 machine group
machine 00db33fec74e (sdk 10.0.116, os Ubuntu 24.04.4 LTS, arch X64): runs 1, pairs 5, diff median -649.659 ms, noise 1868.448 ms: within-noise
overall: within-noise
scope: single-machine
```

The documented overall verdict for this run is `overall: within-noise`, the same verdict the run itself printed. It is one run on one machine, so it is still not an overhead figure: a `bench --direct` overhead measurement across machines remains a known gap until paired runs from more than one machine are summarised. The other fixtures in `tests/Fixtures/BenchRuns` (`mixed-a.json`, `mixed-b.json`) are synthetic test inputs, marked with a `note`, and are not measurements.
