using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
namespace Fieri.Cli;

/// <summary>Timings of one benchmark case, in milliseconds.</summary>
public sealed record BenchCase(string Name, int Steps, int Warmup, int Repeat, double MedianMs, double P95Ms, double[] SamplesMs);

/// <summary>
/// T-FIE-16: <c>fieri bench</c>. Three fixed cases, each run <c>warmup</c> times untimed and then
/// <c>repeat</c> times timed with a <see cref="Stopwatch"/>:
/// <list type="bullet">
/// <item><c>echo-10</c>: a 10-step plan of the in-process <c>echo</c> capability through <see cref="PlanExecutor"/>
/// (registry, preflight, schema checks, evidence).</item>
/// <item><c>self-check</c>: the built-in self-check plan (dotnet restore, build, test) through <see cref="PlanExecutor"/>
/// with the given process runner. No evidence file is written.</item>
/// <item><c>direct-echo-10</c>: the same 10 echo messages as direct OS process invocations of <c>echo</c>, without Fieri.</item>
/// </list>
/// The output is a JSON object with the keys commit, sdk, os, arch, machine and cases. Timings are only what was measured.
/// </summary>
public static class Bench
{
    public const int DefaultWarmup = 1;
    public const int DefaultRepeat = 5;
    public const int EchoSteps = 10;
    public static readonly string[] CaseNames = ["echo-10", "self-check", "direct-echo-10"];

    public static string Usage =>
        $"""
        Usage: fieri bench [--warmup N] [--repeat N]

        Runs three fixed cases and prints JSON (commit, sdk, os, arch, machine, cases) to stdout:
          echo-10         a {EchoSteps}-step echo plan through the PlanExecutor
          self-check      the self-check plan (dotnet restore, build, test) through the PlanExecutor; writes no evidence file
          direct-echo-10  the same {EchoSteps} echo messages as direct process invocations of 'echo'

        Options:
          --warmup N   untimed runs of each case before timing (default: {DefaultWarmup}, minimum 0)
          --repeat N   timed runs of each case; median and p95 are taken over them (default: {DefaultRepeat}, minimum 1)
          --help       show this help
        """;

    /// <summary>Parses bench arguments (without the leading "bench"). Error is non-null on bad input.</summary>
    public static (int Warmup, int Repeat, bool Help, string? Error) Parse(IReadOnlyList<string> args)
    {
        int warmup = DefaultWarmup, repeat = DefaultRepeat;
        bool seenWarmup = false, seenRepeat = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    return (warmup, repeat, true, null);
                case "--warmup" or "--repeat":
                    var name = args[i];
                    if ((name == "--warmup" && seenWarmup) || (name == "--repeat" && seenRepeat)) return (0, 0, false, $"{name} is given twice.");
                    if (i + 1 >= args.Count) return (0, 0, false, $"{name} needs a value.");
                    if (!int.TryParse(args[++i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value))
                        return (0, 0, false, $"{name} must be a whole number, not '{args[i]}'.");
                    if (name == "--warmup") { warmup = value; seenWarmup = true; }
                    else
                    {
                        if (value < 1) return (0, 0, false, "--repeat must be at least 1.");
                        repeat = value; seenRepeat = true;
                    }
                    break;
                default:
                    return (0, 0, false, $"unknown argument '{args[i]}'.");
            }
        }
        return (warmup, repeat, false, null);
    }

    /// <summary>Runs the three cases and returns the JSON document. Throws <see cref="BenchFailedException"/> when a run fails.</summary>
    public static async Task<JsonObject> RunAsync(int warmup, int repeat, string root, IProcessRunner processes, TextWriter log, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warmup);
        ArgumentOutOfRangeException.ThrowIfLessThan(repeat, 1);
        root = Path.GetFullPath(root);

        var echoPlan = EchoPlan();
        var echoExecutor = new PlanExecutor(EchoRegistry());
        var selfCheckPlan = PlanCodec.Parse(Program.SelfCheckPlan);
        if (ProcessCapability.Preflight(selfCheckPlan, root) is { } rejected) throw new BenchFailedException("self-check", rejected);
        var selfCheckRegistry = new CapabilityRegistry();
        ProcessCapability.Register(selfCheckRegistry, processes, root);
        var selfCheckExecutor = new PlanExecutor(selfCheckRegistry);
        var rights = new EffectRights(root, false);

        var cases = new List<BenchCase>
        {
            await MeasureAsync("echo-10", EchoSteps, warmup, repeat, log, async () =>
            {
                var evidence = await echoExecutor.ExecuteAsync(echoPlan, null, rights, token);
                if (!evidence.Succeeded) throw new BenchFailedException("echo-10", $"{evidence.Status}: {evidence.Error}");
            }, token),
            await MeasureAsync("self-check", selfCheckPlan.Steps.Count(), warmup, repeat, log, async () =>
            {
                var evidence = await selfCheckExecutor.ExecuteAsync(selfCheckPlan, null, rights, token);
                if (!evidence.Succeeded) throw new BenchFailedException("self-check", $"{evidence.Status}: {evidence.Error}");
            }, token),
            await MeasureAsync("direct-echo-10", EchoSteps, warmup, repeat, log, async () =>
            {
                for (var i = 0; i < EchoSteps; i++) await DirectEchoAsync(Message(i), token);
            }, token),
        };

        return new JsonObject
        {
            ["commit"] = GitCommit.TryRead(root),
            ["sdk"] = await SdkVersionAsync(root, token),
            ["os"] = RuntimeInformation.OSDescription,
            ["arch"] = RuntimeInformation.OSArchitecture.ToString(),
            ["machine"] = Environment.MachineName,
            ["cases"] = new JsonArray(cases.Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name,
                ["steps"] = c.Steps,
                ["warmup"] = c.Warmup,
                ["repeat"] = c.Repeat,
                ["medianMs"] = c.MedianMs,
                ["p95Ms"] = c.P95Ms,
                ["samplesMs"] = new JsonArray(c.SamplesMs.Select(s => (JsonNode)s).ToArray()),
            }).ToArray()),
        };
    }

    static async Task<BenchCase> MeasureAsync(string name, int steps, int warmup, int repeat, TextWriter log, Func<Task> body, CancellationToken token)
    {
        await log.WriteLineAsync($"fieri bench: {name}: {warmup} warm-up, {repeat} timed");
        for (var i = 0; i < warmup; i++) { token.ThrowIfCancellationRequested(); await body(); }
        var samples = new double[repeat];
        for (var i = 0; i < repeat; i++)
        {
            token.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            await body();
            samples[i] = Math.Round(watch.Elapsed.TotalMilliseconds, 3);
        }
        return new BenchCase(name, steps, warmup, repeat, Median(samples), Percentile(samples, 95), samples);
    }

    /// <summary>Median: the middle sample, or the mean of the two middle samples.</summary>
    public static double Median(IReadOnlyList<double> samples)
    {
        if (samples.Count == 0) throw new ArgumentException("No samples.", nameof(samples));
        var sorted = samples.Order().ToArray();
        var mid = sorted.Length / 2;
        return Math.Round(sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2, 3);
    }

    /// <summary>Nearest-rank percentile: the smallest sample with at least p% of samples at or below it.</summary>
    public static double Percentile(IReadOnlyList<double> samples, int p)
    {
        if (samples.Count == 0) throw new ArgumentException("No samples.", nameof(samples));
        var sorted = samples.Order().ToArray();
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }

    static string Message(int i) => $"bench message {i + 1}";

    static Plan EchoPlan()
    {
        var steps = new JsonArray();
        for (var i = 0; i < EchoSteps; i++)
            steps.Add(new JsonObject { ["id"] = $"echo-{i + 1}", ["capability"] = "echo", ["arguments"] = new JsonObject { ["message"] = Message(i) } });
        return PlanCodec.Parse(new JsonObject { ["steps"] = steps }.ToJsonString());
    }

    // The same echo capability `fieri run` registers.
    static CapabilityRegistry EchoRegistry()
    {
        var registry = new CapabilityRegistry();
        registry.Register("echo", Program.EchoSchema, Program.EchoSchema, CapabilityEffect.None, (value, _) => ValueTask.FromResult(value.Clone()));
        return registry;
    }

    // A fixed command with a fixed argument; not routed through Fieri.Process.Run (whose allow-list is dotnet only).
    static async Task DirectEchoAsync(string message, CancellationToken token)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "echo", message } }
            : new ProcessStartInfo("echo") { ArgumentList = { message } };
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        using var process = Process.Start(start) ?? throw new BenchFailedException("direct-echo-10", "echo did not start.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        if ((await output).Trim() != message || process.ExitCode != 0)
            throw new BenchFailedException("direct-echo-10", $"echo exited {process.ExitCode}: {(await error).Trim()}");
    }

    // `dotnet --version` in the repository root (honours global.json); null when it cannot be read.
    static async Task<string?> SdkVersionAsync(string root, CancellationToken token)
    {
        try
        {
            var start = new ProcessStartInfo("dotnet") { ArgumentList = { "--version" }, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync(token);
            _ = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            var version = (await output).Trim();
            return process.ExitCode == 0 && version.Length > 0 ? version : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }

    /// <summary>Walks up from <paramref name="start"/> to the folder holding Fieri.slnx; falls back to <paramref name="start"/>.</summary>
    public static string FindRoot(string start)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        return Path.GetFullPath(start);
    }
}

public sealed class BenchFailedException(string benchCase, string error) : Exception($"bench case '{benchCase}' failed: {error}")
{
    public string Case { get; } = benchCase;
}
