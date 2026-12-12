using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

/// <summary>
/// T-FIE-62: <c>fieri bench-summary run.json...</c>. Reads saved <c>fieri bench --direct</c> JSON files (each one printed
/// run, with <c>overhead.paired</c>), groups the runs by the environment fingerprint <c>sdk</c>, <c>os</c>, <c>arch</c> and
/// <c>machine</c>, and prints one verdict per group and one overall. It is read-only: it runs no benchmark, starts no
/// process, compiles or runs no C# and uses no network. It only reads the files it is given.
/// </summary>
/// <remarks>
/// Per group, the per-pair differences (<c>overhead.paired.diffSamplesMs</c>, Fieri minus direct) of all its runs are
/// pooled and judged with <see cref="OverheadVerdict.Classify(IReadOnlyList{double})"/>, the same rule <c>bench --direct</c>
/// uses: <c>too-few-samples</c>, <c>within-noise</c>, <c>overhead</c> or <c>faster</c>. Pooling is sound because each
/// difference comes from one pair measured on that machine. Runs from different machines are never pooled.
/// The overall verdict is the groups' verdict when they all agree, and <c>mixed</c> when they do not. A separate
/// <c>scope:</c> line says <c>single-machine</c> when every run came from one machine, because a verdict from one
/// machine says nothing about any other.
/// </remarks>
public static class BenchSummary
{
    public const string Mixed = "mixed";
    public const string SingleMachine = "single-machine";
    public const string MultiMachine = "multi-machine";

    public const string Usage =
        """
        Usage: fieri bench-summary run.json [run.json ...]

        Reads saved `fieri bench --direct` JSON (one run per file, with overhead.paired) and prints, for each
        sdk/os/arch/machine group, one line ending in its verdict (the pooled per-pair differences judged as
        too-few-samples, within-noise, overhead or faster), then 'overall: <verdict>' (the groups' common verdict,
        or mixed when they disagree) and 'scope: single-machine' or 'scope: multi-machine'.
        It runs nothing and uses no network; it only reads the given files.
        Exit codes: 0 summary printed, 2 bad arguments or a file that is missing, not JSON, or not a paired bench run.
        """;

    /// <summary>One saved run: where it came from, its environment and its per-pair differences.</summary>
    public sealed record Run(string Path, string? Sdk, string? Os, string? Arch, string? Machine, double[] DiffsMs);

    /// <summary>One sdk/os/arch/machine group: its runs, pooled differences and verdict.</summary>
    public sealed record Group(string? Sdk, string? Os, string? Arch, string? Machine, int Runs, double[] DiffsMs, double DiffMedianMs, double NoiseMs, string Verdict);

    public sealed record Summary(IReadOnlyList<Group> Groups, string Overall, string Scope);

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory)
    {
        var files = args.Skip(1).ToArray();
        if (files is ["--help"] or ["-h"]) { await stdout.WriteLineAsync(Usage); return 0; }
        if (files.Length == 0 || files.Any(f => f.StartsWith('-')))
        {
            await stderr.WriteLineAsync(files.Length == 0 ? "fieri bench-summary: no run files given." : $"fieri bench-summary: unknown option '{files.First(f => f.StartsWith('-'))}'.");
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        var runs = new List<Run>();
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file, workingDirectory);
            try { runs.Add(Load(path)); }
            catch (BenchSummaryException ex) { await stderr.WriteLineAsync($"fieri bench-summary: {ex.Message}"); return 2; }
        }
        var summary = Summarize(runs);
        foreach (var line in Lines(summary, runs.Count)) await stdout.WriteLineAsync(line);
        return 0;
    }

    /// <summary>Reads one saved run. Throws <see cref="BenchSummaryException"/> for anything that is not a paired bench run.</summary>
    public static Run Load(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new BenchSummaryException($"{path}: cannot be read: {ex.Message}"); }
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException ex) { throw new BenchSummaryException($"{path}: not valid JSON: {ex.Message}"); }
        return Parse(node, path);
    }

    /// <summary>Checks and reads the fields bench-summary uses from one run's JSON.</summary>
    public static Run Parse(JsonNode? node, string path)
    {
        if (node is not JsonObject run) throw new BenchSummaryException($"{path}: not a bench JSON object.");
        var env = new string?[Bench.EnvironmentKeys.Length];
        for (var i = 0; i < env.Length; i++)
        {
            var key = Bench.EnvironmentKeys[i];
            if (!run.TryGetPropertyValue(key, out var value)) throw new BenchSummaryException($"{path}: missing '{key}'.");
            if (value is null) continue;
            if (value is not JsonValue v || !v.TryGetValue<string>(out var s)) throw new BenchSummaryException($"{path}: '{key}' must be a string or null.");
            env[i] = s;
        }
        if (run["overhead"] is not JsonObject overhead) throw new BenchSummaryException($"{path}: no 'overhead' object; save the output of `fieri bench --direct`.");
        if (overhead["paired"] is not JsonObject paired) throw new BenchSummaryException($"{path}: no 'overhead.paired' object; it is not a paired `bench --direct` run (T-FIE-61 or later).");
        if (paired["diffSamplesMs"] is not JsonArray diffs || diffs.Count == 0) throw new BenchSummaryException($"{path}: 'overhead.paired.diffSamplesMs' must be a non-empty array.");
        var values = new double[diffs.Count];
        for (var i = 0; i < diffs.Count; i++)
        {
            if (diffs[i] is not JsonValue d || !d.TryGetValue<double>(out var ms) || !double.IsFinite(ms))
                throw new BenchSummaryException($"{path}: 'overhead.paired.diffSamplesMs[{i}]' must be a finite number.");
            values[i] = ms;
        }
        return new Run(path, env[0], env[1], env[2], env[3], values);
    }

    /// <summary>Groups runs by sdk/os/arch/machine (in first-seen order) and judges each group and the whole.</summary>
    public static Summary Summarize(IReadOnlyList<Run> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0) throw new ArgumentException("at least one run is needed.", nameof(runs));
        var groups = runs
            .GroupBy(r => (r.Sdk, r.Os, r.Arch, r.Machine))
            .Select(g =>
            {
                var diffs = g.SelectMany(r => r.DiffsMs).ToArray();
                return new Group(g.Key.Sdk, g.Key.Os, g.Key.Arch, g.Key.Machine, g.Count(), diffs,
                    Math.Round(Bench.Median(diffs), 3), Math.Round(PairStats.Mad(diffs), 3), OverheadVerdict.Classify(diffs));
            })
            .ToList();
        var overall = groups.Select(g => g.Verdict).Distinct().Count() == 1 ? groups[0].Verdict : Mixed;
        return new Summary(groups, overall, groups.Count == 1 ? SingleMachine : MultiMachine);
    }

    /// <summary>The printed lines: a header, one <c>machine …: verdict</c> line per group, <c>overall:</c> and <c>scope:</c>.</summary>
    public static IEnumerable<string> Lines(Summary summary, int runCount)
    {
        yield return $"fieri bench-summary: {runCount} run{(runCount == 1 ? "" : "s")}, {summary.Groups.Count} machine group{(summary.Groups.Count == 1 ? "" : "s")}";
        foreach (var g in summary.Groups)
            yield return $"machine {Show(g.Machine)} (sdk {Show(g.Sdk)}, os {Show(g.Os)}, arch {Show(g.Arch)}): " +
                         $"runs {g.Runs}, pairs {g.DiffsMs.Length}, diff median {Ms(g.DiffMedianMs)} ms, noise {Ms(g.NoiseMs)} ms: {g.Verdict}";
        yield return $"overall: {summary.Overall}";
        yield return $"scope: {summary.Scope}";
    }

    static string Show(string? value) => value ?? "null";
    static string Ms(double ms) => ms.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>T-FIE-62: a run file that bench-summary cannot use (missing, unreadable, not JSON, or not a paired bench run).</summary>
public sealed class BenchSummaryException(string message) : Exception(message);
