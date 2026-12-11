using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;

namespace Fieri.Mcp;

/// <summary>T-FIE-50: the options of <c>fieri-mcp --bench [--warmup N] [--repeat N]</c>.</summary>
public sealed record BenchOptions(int Warmup = 1, int Repeat = 5)
{
    public const string Usage = "Usage: fieri-mcp --bench [--warmup N] [--repeat N]   (defaults: --warmup 1 --repeat 5)";

    /// <summary>
    /// Parses the bench arguments. Returns null when <c>--bench</c> is absent (the normal server mode).
    /// Throws <see cref="ArgumentException"/> for an unknown or repeated flag, a missing value,
    /// a negative <c>--warmup</c> or a <c>--repeat</c> below 1.
    /// </summary>
    public static BenchOptions? Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!args.Contains("--bench")) return null;
        int? warmup = null, repeat = null;
        var bench = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--bench" when !bench:
                    bench = true;
                    break;
                case "--warmup" when warmup is null:
                    warmup = Number(args, ++i, "--warmup", 0);
                    break;
                case "--repeat" when repeat is null:
                    repeat = Number(args, ++i, "--repeat", 1);
                    break;
                default:
                    throw new ArgumentException($"unexpected argument '{args[i]}'.");
            }
        }
        return new BenchOptions(warmup ?? 1, repeat ?? 5);
    }

    static int Number(IReadOnlyList<string> args, int index, string flag, int minimum)
    {
        if (index >= args.Count) throw new ArgumentException($"{flag} needs a value.");
        if (!int.TryParse(args[index], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < minimum)
            throw new ArgumentException($"{flag} must be an integer >= {minimum}, not '{args[index]}'.");
        return value;
    }
}

/// <summary>T-FIE-50: median and nearest-rank p95 of timing samples.</summary>
public static class Stats
{
    /// <summary>Median (middle sample, or mean of the two middle samples) and nearest-rank p95 (the ceil(0.95·n)-th smallest sample).</summary>
    public static (double Median, double P95) Summarize(IReadOnlyList<double> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0) throw new ArgumentException("at least one sample is needed.", nameof(samples));
        var sorted = samples.OrderBy(s => s).ToArray();
        var n = sorted.Length;
        var median = n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
        var rank = (int)Math.Ceiling(0.95 * n);
        return (median, sorted[Math.Clamp(rank, 1, n) - 1]);
    }
}

/// <summary>One bench case. Bytes and round trips are those of one timed run (every timed run sends the same traffic shape).</summary>
public sealed record McpBenchCase(
    string Name, int Steps, int StepsPerCall, int RoundTrips, long RequestBytes, long ResponseBytes,
    int Warmup, int Repeat, double MedianMs, double P95Ms, double[] SamplesMs);

/// <summary>The bench result: the cases and the environment they ran in.</summary>
public sealed record McpBenchResult(IReadOnlyList<McpBenchCase> Cases, string Os, string Arch, string Framework, int Cpus)
{
    public JsonObject ToJson()
    {
        var cases = new JsonArray();
        foreach (var c in Cases)
            cases.Add(new JsonObject
            {
                ["name"] = c.Name,
                ["steps"] = c.Steps,
                ["stepsPerCall"] = c.StepsPerCall,
                ["roundTrips"] = c.RoundTrips,
                ["requestBytes"] = c.RequestBytes,
                ["responseBytes"] = c.ResponseBytes,
                ["warmup"] = c.Warmup,
                ["repeat"] = c.Repeat,
                ["medianMs"] = Math.Round(c.MedianMs, 3),
                ["p95Ms"] = Math.Round(c.P95Ms, 3),
                ["samplesMs"] = new JsonArray([.. c.SamplesMs.Select(s => (JsonNode?)Math.Round(s, 3))]),
            });
        return new JsonObject
        {
            ["env"] = new JsonObject { ["os"] = Os, ["arch"] = Arch, ["framework"] = Framework, ["cpus"] = Cpus },
            ["cases"] = cases,
        };
    }

    public string ToJsonString() => ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}

/// <summary>
/// T-FIE-50: <c>fieri-mcp --bench</c>. Drives an in-process <see cref="McpServer"/> over in-memory pipes with
/// newline-delimited JSON-RPC, exactly as a stdio client would, and compares two ways of running ten echo steps:
/// <list type="bullet">
/// <item><description><c>mcp-calls-10</c>: ten <c>tools/call run_plan</c> requests of one step each, each awaited before the next (10 round trips).</description></item>
/// <item><description><c>mcp-plan-10</c>: one <c>tools/call run_plan</c> request with a ten-step plan (1 round trip).</description></item>
/// </list>
/// The server gets an echo-only policy built in memory. The <c>initialize</c> handshake is done once per case and is not
/// timed. No process is started and nothing crosses a network: this measures protocol framing, JSON and executor/evidence
/// cost per call, not process start-up, transport or model latency.
/// </summary>
public static class McpBench
{
    public const string CallsCase = "mcp-calls-10";
    public const string PlanCase = "mcp-plan-10";
    const int StepCount = 10;
    const string EchoPolicy = """{"allowedCapabilities":["echo"],"writeRoots":["."],"network":false}""";

    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<McpBenchResult> RunAsync(BenchOptions? options = null, TextWriter? log = null, CancellationToken token = default)
    {
        options ??= new BenchOptions();
        if (options.Warmup < 0) throw new ArgumentOutOfRangeException(nameof(options), "Warmup must be >= 0.");
        if (options.Repeat < 1) throw new ArgumentOutOfRangeException(nameof(options), "Repeat must be >= 1.");
        log ??= TextWriter.Null;

        // A fresh empty folder: no git commit, no files; the echo policy grants no write and no network.
        var folder = Directory.CreateTempSubdirectory("fieri-mcp-bench-").FullName;
        try
        {
            var policy = RunPolicy.Parse(EchoPolicy, folder);
            var cases = new List<McpBenchCase>
            {
                await RunCaseAsync(CallsCase, calls: StepCount, stepsPerCall: 1, policy, folder, options, log, token),
                await RunCaseAsync(PlanCase, calls: 1, stepsPerCall: StepCount, policy, folder, options, log, token),
            };
            return new McpBenchResult(cases, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture.ToString(),
                RuntimeInformation.FrameworkDescription, Environment.ProcessorCount);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static async Task<McpBenchCase> RunCaseAsync(
        string name, int calls, int stepsPerCall, RunPolicy policy, string folder, BenchOptions options, TextWriter log, CancellationToken token)
    {
        await using var client = new Client(new McpServer(policy, folder, log), token);
        await client.InitializeAsync();

        var samples = new double[options.Repeat];
        long requestBytes = 0, responseBytes = 0;
        var roundTrips = 0;
        for (var run = 0; run < options.Warmup + options.Repeat; run++)
        {
            client.ResetCounters();
            var watch = Stopwatch.StartNew();
            for (var call = 0; call < calls; call++)
            {
                var response = await client.CallRunPlanAsync(Plan(run, call, stepsPerCall));
                Check(name, response, stepsPerCall);
            }
            watch.Stop();
            if (run < options.Warmup) continue;
            samples[run - options.Warmup] = watch.Elapsed.TotalMilliseconds;
            (requestBytes, responseBytes, roundTrips) = (client.RequestBytes, client.ResponseBytes, client.RoundTrips);
        }
        var (median, p95) = Stats.Summarize(samples);
        await log.WriteLineAsync($"fieri-mcp bench: {name}: {roundTrips} round trips, median {median:0.###} ms");
        return new McpBenchCase(name, calls * stepsPerCall, stepsPerCall, roundTrips, requestBytes, responseBytes,
            options.Warmup, options.Repeat, median, p95, samples);
    }

    static JsonObject Plan(int run, int call, int steps)
    {
        var array = new JsonArray();
        for (var s = 0; s < steps; s++)
        {
            var index = call * steps + s;
            array.Add(new JsonObject
            {
                ["id"] = $"s{index}",
                ["capability"] = "echo",
                ["arguments"] = new JsonObject { ["message"] = $"message {index} of run {run}" },
            });
        }
        return new JsonObject { ["steps"] = array };
    }

    // A run that does not complete is not a timing: the bench stops instead of reporting it.
    static void Check(string name, JsonElement response, int steps)
    {
        if (!response.TryGetProperty("result", out var result) || result.GetProperty("isError").GetBoolean())
            throw new InvalidOperationException($"{name}: run_plan failed: {response.GetRawText()}");
        using var evidence = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        var root = evidence.RootElement;
        if (root.GetProperty("status").GetString() != "Completed" || !root.GetProperty("succeeded").GetBoolean() ||
            root.GetProperty("steps").GetArrayLength() != steps)
            throw new InvalidOperationException($"{name}: run_plan did not complete {steps} step(s): {root.GetRawText()}");
    }

    /// <summary>An in-process MCP client: the server reads one pipe and writes the other; every request awaits its response line.</summary>
    sealed class Client : IAsyncDisposable
    {
        readonly Pipe toServer = new();
        readonly Pipe fromServer = new();
        readonly Stream input;
        readonly StreamReader output;
        readonly Task server;
        readonly CancellationToken token;
        int nextId = 1;

        public long RequestBytes { get; private set; }
        public long ResponseBytes { get; private set; }
        public int RoundTrips { get; private set; }

        public Client(McpServer mcp, CancellationToken token)
        {
            this.token = token;
            input = toServer.Writer.AsStream();
            output = new StreamReader(fromServer.Reader.AsStream(), Utf8, detectEncodingFromByteOrderMarks: false);
            var serverIn = toServer.Reader.AsStream();
            var serverOut = fromServer.Writer.AsStream();
            server = Task.Run(async () =>
            {
                try { await mcp.RunAsync(serverIn, serverOut, token); }
                finally { await fromServer.Writer.CompleteAsync(); }
            }, token);
        }

        public void ResetCounters() => (RequestBytes, ResponseBytes, RoundTrips) = (0, 0, 0);

        public async Task InitializeAsync()
        {
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = nextId++, ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "fieri-mcp-bench", ["version"] = "1.0.0" },
                },
            });
            await ReceiveAsync();
            var initialized = Utf8.GetBytes("""{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n");
            await input.WriteAsync(initialized, token);
            await input.FlushAsync(token);
            ResetCounters();
        }

        public async Task<JsonElement> CallRunPlanAsync(JsonObject plan)
        {
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = nextId++, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "run_plan", ["arguments"] = plan },
            });
            var response = await ReceiveAsync();
            RoundTrips++;
            return response;
        }

        async Task SendAsync(JsonObject message)
        {
            var bytes = Utf8.GetBytes(message.ToJsonString() + "\n");
            RequestBytes += bytes.Length;
            await input.WriteAsync(bytes, token);
            await input.FlushAsync(token);
        }

        async Task<JsonElement> ReceiveAsync()
        {
            var line = await output.ReadLineAsync(token)
                ?? throw new InvalidOperationException("The MCP server closed its output before answering.");
            ResponseBytes += Utf8.GetByteCount(line) + 1;
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            await toServer.Writer.CompleteAsync();
            await server;
            output.Dispose();
        }
    }
}
