# Handover: T-FIE-50 — `fieri-mcp --bench`

Written with AI assistance (Claude) for the Fieri project. Jose Manuel Ojeda is its creator and principal architect.

## What changed

- `src/Fieri.Mcp/McpBench.cs` (new)
  - `BenchOptions.Parse(args)`: returns null when `--bench` is absent; otherwise `--warmup N` (≥ 0, default 1) and `--repeat N` (≥ 1, default 5). An unknown or repeated flag, or a bad value, throws `ArgumentException`.
  - `Stats.Summarize(samples)`: median (mean of the two middle samples for an even count) and nearest-rank p95 (the ceil(0.95·n)-th smallest sample).
  - `McpBench.RunAsync(options)`: runs the two cases and returns `McpBenchResult` (`ToJson` / `ToJsonString`).
- `src/Fieri.Mcp/Program.cs`: `--bench` anywhere in the arguments runs the bench instead of the server (exit 0; 1 if a run fails; 2 for bad arguments). The usage text mentions it. The server path is unchanged.
- `tests/Fieri.Tests/McpBenchTests.cs` (new), `docs/PERFORMANCE.md` (new section "MCP bench (T-FIE-50)"), this handover.

Not changed: `McpServer.cs` (protocol, tool names, payloads), Fieri.Core, build properties, project references, packages, the existing tests.

## Design

- The bench creates a real `McpServer` with an echo-only `RunPolicy` (`allowedCapabilities: ["echo"]`, no network) parsed in memory, and an empty temporary folder as its start folder (deleted afterwards). It calls the public `McpServer.RunAsync(input, output)` over two `System.IO.Pipelines.Pipe`s (part of the shared framework, no new package). The client writes one JSON-RPC line and awaits the response line before sending the next, as a stdio MCP client does.
- Per case: one untimed `initialize` + `notifications/initialized`, then `--warmup` untimed runs and `--repeat` timed runs (`Stopwatch`). Only timed runs are samples.
- `mcp-calls-10`: ten `tools/call run_plan` requests with a one-step echo plan each (10 round trips). `mcp-plan-10`: one request with a ten-step echo plan (1 round trip).
- Every response is checked (`isError` false, evidence `status` `Completed`, `succeeded` true, step count). A failed run stops the bench; it is never reported as a timing.
- `requestBytes` / `responseBytes` are the UTF-8 bytes, newline included, of the `tools/call` lines of one timed run (the last one; every run has the same shape).

## The command and the real numbers

```
dotnet run --project src/Fieri.Mcp -c Release -- --bench
```

Run at commit `d6905846c0d696b2fcd70c02b2ae7d7482fee67e` (the code of this task, nothing uncommitted), exit 0. Environment: `Ubuntu 24.04.1 LTS`, `Arm64`, `.NET 10.0.15`, 2 CPUs, shared container. Defaults `--warmup 1 --repeat 5`.

| Case | Steps | Round trips | `requestBytes` | `responseBytes` | `medianMs` | `p95Ms` | `samplesMs` |
|---|---|---|---|---|---|---|---|
| `mcp-calls-10` | 10 | 10 | 1780 | 9290 | 2.146 | 3.853 | 2.576, 3.853, 1.901, 1.226, 2.146 |
| `mcp-plan-10` | 10 | 1 | 870 | 2800 | 0.386 | 0.463 | 0.326, 0.417, 0.463, 0.386, 0.366 |

The same figures are in `docs/PERFORMANCE.md`.

## What is not measured

- Cross-process cost: no `fieri-mcp` process is started; process start-up, stdio and OS pipe buffers are not included.
- Network: there is no transport beyond in-memory pipes.
- Model latency: in a real agent each round trip is also a model turn; that is not included and is likely far larger than these numbers.
- Other capabilities than `echo`, other machines, isolation (R-SEC1). Five samples from a shared container are noisy.

## Tests (`McpBenchTests`)

| Test | Acceptance criterion |
|---|---|
| `RunsBothCases_WithTenAndOneRoundTrips` | default options: `mcp-calls-10` with 10 round trips of one step, `mcp-plan-10` with 1 round trip of ten steps |
| `Json_HasCaseFieldsAndEnv` | JSON `cases` of exactly two with all fields, `env` with `os`, `framework`, `cpus` |
| `Options_ParseWarmupRepeat` | `--bench --warmup 2 --repeat 3` → 2/3; `--warmup 2` alone → null |
| `Options_RejectBadArguments` | (extra) bad flags and values throw |
| `Stats_MedianAndP95_NearestRank` | 1..20 → 10.5 / 19; single 7 → 7 / 7 |
| `WarmupExcluded_SamplesAndBytesNonZero` | `--repeat 3 --warmup 1`: 3 samples per case, bytes > 0 |
| `PerformanceDoc_HasBenchSection` | the PERFORMANCE.md section names both cases and the command |

## Check command

```
dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~McpBenchTests
```
