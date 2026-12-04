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

`dotnet run --project src/Fieri.Cli -- bench` (defaults: warmup 1, repeat 5), exit 0. Values are copied from the printed JSON:

| Field | Value |
|---|---|
| `commit` | `28f49aacab98ff9136c8e29e49ec1905b8a4b8c0` |
| `machine` | `098e2efb9a62` (a container host name) |
| `sdk` | `10.0.115` |
| `os` / `arch` | `Ubuntu 24.04.1 LTS` / `Arm64` (Linux 6.18 WSL2 kernel) |

| Case | Steps | Warm-up | Repeat | `medianMs` | `p95Ms` | `samplesMs` |
|---|---|---|---|---|---|---|
| `echo-10` | 10 | 1 | 5 | 0.052 | 0.174 | 0.174, 0.09, 0.036, 0.04, 0.052 |
| `self-check` | 3 | 1 | 5 | 14777.665 | 15851.631 | 13675.333, 13296.162, 14983.226, 15851.631, 14777.665 |
| `direct-echo-10` | 10 | 1 | 5 | 6.788 | 7.448 | 7.448, 6.571, 6.986, 6.788, 6.774 |

## What this shows and what it does not

What it shows, for this run only:

- Running a 10-step in-process plan through `PlanExecutor` took a median of about 0.05 ms. That is the executor's own cost (preflight, schema checks, evidence) for trivial steps.
- The self-check plan took a median of about 14.8 s. Almost all of that is `dotnet restore`, `build` and `test` themselves. This bench does not split the executor's share out of that time.
- Starting 10 `echo` processes directly took a median of about 6.8 ms.

What it does not show:

- It does not compare like with like between `echo-10` and `direct-echo-10`. The first runs in-process and the second starts OS processes, so the gap between them is process start-up cost, not an advantage of Fieri.
- It makes no claim about other plans, other capabilities, other machines, or Fieri compared with any other tool.
- It does not benchmark isolation, untrusted code or malicious plans. Nothing like that exists to measure (R-SEC1).
- Five samples on a shared container are noisy. Read the p95 and the raw samples, not only the median.
