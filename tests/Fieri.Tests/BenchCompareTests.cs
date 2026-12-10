using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-46: fieri bench --extended adds worker-protocol-echo-10 and skill-store-lookup-100 after the default
// cases, and --compare baseline.json judges regressions only against a baseline from the same environment.
// As in BenchTests, the self-check case uses a fake process runner; every other case runs for real.
public sealed class BenchCompareTests : IDisposable
{
    static readonly string[] DefaultCases = ["echo-10", "self-check", "direct-echo-10"];
    static readonly string[] ExtendedCases = ["worker-protocol-echo-10", "skill-store-lookup-100"];

    readonly string directory = Directory.CreateTempSubdirectory("fieri-bench-compare-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch (IOException) { }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    sealed class FakeRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(invocation.IsTest ? new ProcessRunResult(0, new TestCounts(1, 1, 0, 0)) : new ProcessRunResult(0));
    }

    static async Task<(int Exit, string Out, string Err)> Invoke(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, RepoRoot(), new FakeRunner());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static string[] CaseNames(JsonElement root) =>
        root.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray();

    // A baseline in the documented shape: the environment fingerprint (sdk, os, arch, machine) and per-case medians.
    string WriteBaseline(JsonObject environment, IEnumerable<(string Name, double MedianMs)> cases)
    {
        var baseline = new JsonObject { ["commit"] = new string('0', 40) };
        foreach (var key in Bench.EnvironmentKeys) baseline[key] = environment[key]?.DeepClone();
        baseline["cases"] = new JsonArray(cases.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["medianMs"] = c.MedianMs }).ToArray());
        var path = Path.Combine(directory, "baseline.json");
        File.WriteAllText(path, baseline.ToJsonString());
        return path;
    }

    // The current environment, read from a real bench run's output.
    static async Task<JsonObject> CurrentRun()
    {
        var (exit, output, error) = await Invoke("bench", "--warmup", "0", "--repeat", "1");
        Assert.True(exit == 0, error);
        return JsonNode.Parse(output)!.AsObject();
    }

    [Fact]
    public async Task ExtendedCaseIdsAddWorkerProtocolAndSkillStore()
    {
        var selected = Bench.SelectedCaseNames(extended: true);
        Assert.Contains("worker-protocol-echo-10", selected);
        Assert.Contains("skill-store-lookup-100", selected);
        Assert.Equal([.. DefaultCases, "worker-protocol-echo-10", "skill-store-lookup-100"], selected);
        Assert.Equal([.. Bench.SelectedCaseNames(extended: false), .. ExtendedCases], selected);

        // The same ids, in the same order, are what `fieri bench --extended` actually runs.
        var (exit, output, error) = await Invoke("bench", "--extended", "--warmup", "0", "--repeat", "1");
        Assert.True(exit == 0, error);
        using var document = JsonDocument.Parse(output);
        Assert.Equal(selected, CaseNames(document.RootElement));
    }

    [Fact]
    public async Task ExtendedRunReportsPassedForNewCases()
    {
        var (exit, output, error) = await Invoke("bench", "--extended");
        Assert.True(exit == 0, error);
        using var document = JsonDocument.Parse(output);
        var cases = document.RootElement.GetProperty("cases").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!);
        foreach (var name in ExtendedCases)
        {
            Assert.True(cases.TryGetValue(name, out var entry), $"no evidence entry for {name}");
            Assert.Equal("Passed", entry.GetProperty("result").GetString());
            Assert.True(entry.GetProperty("samplesMs").GetArrayLength() > 0, $"{name} has no samples");
        }
    }

    [Fact]
    public async Task ExtendedOutputShape()
    {
        var (exit, output, error) = await Invoke("bench", "--extended");
        Assert.True(exit == 0, error);
        using var document = JsonDocument.Parse(output);
        var names = CaseNames(document.RootElement);
        foreach (var name in DefaultCases.Concat(ExtendedCases)) Assert.Contains(name, names);
        Assert.Equal([.. DefaultCases, .. ExtendedCases], names);
        foreach (var c in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var median = c.GetProperty("medianMs").GetDouble();
            Assert.True(double.IsFinite(median) && median >= 0, $"{c.GetProperty("name")}.medianMs = {median}");
            Assert.Equal(Bench.DefaultRepeat, c.GetProperty("samplesMs").GetArrayLength());
        }
        var steps = document.RootElement.GetProperty("cases").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("steps").GetInt32());
        Assert.Equal(10, steps["worker-protocol-echo-10"]);
        Assert.Equal(100, steps["skill-store-lookup-100"]);
        Assert.False(document.RootElement.TryGetProperty("comparison", out _));
    }

    [Fact]
    public async Task DefaultRunCaseIdsUnchanged()
    {
        // The fixed default list, hard-coded here on purpose rather than read from Bench.
        string[] expected = ["echo-10", "self-check", "direct-echo-10"];
        Assert.Equal(expected, Bench.SelectedCaseNames(extended: false));
        Assert.False(Bench.ParseOptions([]).Extended);

        var (exit, output, error) = await Invoke("bench");
        Assert.True(exit == 0, error);
        using var document = JsonDocument.Parse(output);
        var names = CaseNames(document.RootElement);
        Assert.Equal(expected, names);
        Assert.DoesNotContain("worker-protocol-echo-10", names);
        Assert.DoesNotContain("skill-store-lookup-100", names);
        Assert.Equal(
            new[] { "arch", "cases", "commit", "machine", "os", "sdk" },
            document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task CompareSameEnvironmentEqualMedianVerdictAndExitZero()
    {
        var current = await CurrentRun();

        // A baseline recorded in this environment whose medians equal the current run's: same-environment, exit 0.
        var equal = WriteBaseline(current, current["cases"]!.AsArray().Select(c => (c!["name"]!.GetValue<string>(), c["medianMs"]!.GetValue<double>())));
        var equalComparison = BenchCompare.Compare(current, BenchCompare.Load(equal), equal);
        Assert.Equal("same-environment", equalComparison["verdict"]!.GetValue<string>());
        Assert.Equal("no-regression", equalComparison["outcome"]!.GetValue<string>());
        Assert.Equal(0, BenchCompare.ExitCode(equalComparison));
        // End to end through `fieri bench --compare`: a fresh run is timed again, so the baseline gets headroom
        // (x4 + 1 s) to keep tests running in parallel from making this run look slower than its own baseline.
        var cases = current["cases"]!.AsArray().Select(c => (c!["name"]!.GetValue<string>(), c["medianMs"]!.GetValue<double>() * 4 + 1000));
        var path = WriteBaseline(current, cases);

        var (exit, output, error) = await Invoke("bench", "--compare", path);
        Assert.True(exit == 0, error);
        var comparison = JsonNode.Parse(output)!["comparison"]!;
        Assert.True(comparison["sameEnvironment"]!.GetValue<bool>());
        Assert.Empty(comparison["environmentDifferences"]!.AsArray());
        Assert.Equal("same-environment", comparison["verdict"]!.GetValue<string>());
        Assert.Equal("no-regression", comparison["outcome"]!.GetValue<string>());
        Assert.Empty(comparison["regressions"]!.AsArray());
        Assert.All(comparison["cases"]!.AsArray(), c => Assert.Equal("ok", c!["status"]!.GetValue<string>()));
        Assert.Contains("same environment", error);
        Assert.Contains("no regression", error);
    }

    [Fact]
    public async Task CompareRegressionExitsThree()
    {
        var current = await CurrentRun();
        // direct-echo-10 starts 10 OS processes, so it takes well over the 1 ms floor; a 0.001 ms baseline is faster
        // than any real run. The other cases get generous baselines so only direct-echo-10 regresses.
        var cases = current["cases"]!.AsArray().Select(c =>
        {
            var name = c!["name"]!.GetValue<string>();
            return (name, name == "direct-echo-10" ? 0.001 : c["medianMs"]!.GetValue<double>() * 4 + 1000);
        });
        var path = WriteBaseline(current, cases);

        var (exit, output, error) = await Invoke("bench", "--compare", path);
        Assert.Equal(3, exit);
        var comparison = JsonNode.Parse(output)!["comparison"]!;
        Assert.True(comparison["sameEnvironment"]!.GetValue<bool>());
        Assert.Equal("same-environment", comparison["verdict"]!.GetValue<string>());
        Assert.Equal("regression", comparison["outcome"]!.GetValue<string>());
        Assert.Equal(["direct-echo-10"], comparison["regressions"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        var row = comparison["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "direct-echo-10")!;
        Assert.Equal("regression", row["status"]!.GetValue<string>());
        Assert.Contains("regression", error);
        Assert.Contains("direct-echo-10", error);
    }

    [Theory]
    [InlineData("os")]
    [InlineData("sdk")]
    public async Task CompareDifferentEnvironmentDoesNotRegress(string field)
    {
        var current = await CurrentRun();
        var other = current.DeepClone().AsObject();
        other[field] = "some-other-" + field + "-" + Guid.NewGuid().ToString("N");
        // Every baseline case is far faster than any real run: in the same environment all of them would regress.
        var path = WriteBaseline(other, DefaultCases.Select(n => (n, 0.0)));

        var (exit, output, error) = await Invoke("bench", "--compare", path);
        Assert.NotEqual(3, exit);
        Assert.True(exit == 0, error);
        var comparison = JsonNode.Parse(output)!["comparison"]!;
        Assert.False(comparison["sameEnvironment"]!.GetValue<bool>());
        Assert.Equal("different-environment", comparison["verdict"]!.GetValue<string>());
        Assert.NotEqual("same-environment", comparison["verdict"]!.GetValue<string>());
        Assert.Equal("not-judged", comparison["outcome"]!.GetValue<string>());
        Assert.Equal([field], comparison["environmentDifferences"]!.AsArray().Select(d => d!["field"]!.GetValue<string>()).ToArray());
        Assert.Empty(comparison["regressions"]!.AsArray());
        Assert.All(comparison["cases"]!.AsArray(), c => Assert.Equal("not-judged", c!["status"]!.GetValue<string>()));
        Assert.Contains("different environment", error);
    }

    [Fact]
    public async Task CompareReportsCasesMissingFromEitherSide()
    {
        var current = await CurrentRun();
        var path = WriteBaseline(current, [("echo-10", 1e6), ("retired-case", 5)]);
        var (exit, output, error) = await Invoke("bench", "--extended", "--warmup", "0", "--repeat", "1", "--compare", path);
        Assert.True(exit == 0, error);
        var rows = JsonNode.Parse(output)!["comparison"]!["cases"]!.AsArray()
            .ToDictionary(c => c!["name"]!.GetValue<string>(), c => c!["status"]!.GetValue<string>());
        Assert.Equal("ok", rows["echo-10"]);
        Assert.Equal("not-in-baseline", rows["self-check"]);
        Assert.Equal("not-in-baseline", rows["worker-protocol-echo-10"]);
        Assert.Equal("not-run", rows["retired-case"]);
    }

    [Theory]
    [InlineData("missing.json", null)]
    [InlineData("baseline.json", "not json")]
    [InlineData("baseline.json", "[]")]
    [InlineData("baseline.json", "{\"sdk\":null,\"os\":\"x\",\"arch\":\"y\",\"cases\":[]}")]
    [InlineData("baseline.json", "{\"sdk\":null,\"os\":\"x\",\"arch\":\"y\",\"machine\":\"z\"}")]
    [InlineData("baseline.json", "{\"sdk\":null,\"os\":\"x\",\"arch\":\"y\",\"machine\":\"z\",\"cases\":[{\"name\":\"echo-10\"}]}")]
    [InlineData("baseline.json", "{\"sdk\":null,\"os\":\"x\",\"arch\":\"y\",\"machine\":\"z\",\"cases\":[{\"name\":\"a\",\"medianMs\":1},{\"name\":\"a\",\"medianMs\":2}]}")]
    public async Task CompareBadBaseline_ExitsTwoAndRunsNothing(string file, string? content)
    {
        if (content is not null) File.WriteAllText(Path.Combine(directory, file), content);
        var (exit, output, error) = await Invoke("bench", "--compare", Path.Combine(directory, file));
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("fieri bench: ", error);
        Assert.DoesNotContain("warm-up", error);
    }

    [Theory]
    [InlineData("--compare")]
    [InlineData("--extended", "--extended")]
    [InlineData("--compare", "a.json", "--compare", "b.json")]
    public async Task BadCompareOrExtendedArguments_ExitTwo(params string[] args)
    {
        var (exit, output, error) = await Invoke(["bench", .. args]);
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("fieri bench:", error);
    }

    [Fact]
    public async Task Help_DescribesExtendedAndCompare()
    {
        var (exit, output, _) = await Invoke("bench", "--help");
        Assert.Equal(0, exit);
        Assert.Contains("--extended", output);
        Assert.Contains("--compare", output);
        Assert.Contains("worker-protocol-echo-10", output);
        Assert.Contains("skill-store-lookup-100", output);
        Assert.Contains("exit code is 3", output);
    }

    [Theory]
    [InlineData(10, 15, false)]   // exactly 1.5x is not above it
    [InlineData(10, 15.5, true)]
    [InlineData(0.1, 1.0, false)] // 10x, but under the 1 ms floor
    [InlineData(0.1, 1.2, true)]
    [InlineData(100, 90, false)]
    public void IsRegression_NeedsBothRatioAndFloor(double baseline, double current, bool expected) =>
        Assert.Equal(expected, BenchCompare.IsRegression(baseline, current));
}
