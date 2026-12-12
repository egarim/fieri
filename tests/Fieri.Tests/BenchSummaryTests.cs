using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-62: `fieri bench-summary run.json...` reads saved paired `bench --direct` JSON, groups runs by
// sdk/os/arch/machine and prints one verdict per group and one overall. It is read-only: every CLI call here
// goes through Program.RunAsync with process runners that fail the test if anything is started.
public sealed class BenchSummaryTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("fieri-bench-summary-").FullName;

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

    static string Fixture(string name) => Path.Combine(RepoRoot(), "tests", "Fixtures", "BenchRuns", name);

    sealed class NoProcesses : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("bench-summary must not start a process: " + invocation);
    }

    async Task<(int Exit, string Out, string Err)> Cli(params string[] files)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["bench-summary", .. files], stdout, stderr, directory, new NoProcesses(), new NoProcesses());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
    static string[] MachineLines(string text) => Lines(text).Where(l => l.StartsWith("machine ", StringComparison.Ordinal)).ToArray();

    // AC1: one saved run, one machine, within noise.
    [Fact]
    public async Task SingleFileWithinNoise_PrintsWithinNoiseVerdict()
    {
        var (exit, stdout, stderr) = await Cli(Fixture("single-within-noise.json"));

        Assert.True(exit == 0, stderr);
        var machine = Assert.Single(MachineLines(stdout));
        Assert.EndsWith(": within-noise", machine, StringComparison.Ordinal);
        Assert.Contains("machine 00db33fec74e (sdk 10.0.116, os Ubuntu 24.04.4 LTS, arch X64)", machine, StringComparison.Ordinal);
        Assert.Contains("pairs 5", machine, StringComparison.Ordinal);
        Assert.Single(Lines(stdout), l => l.EndsWith(": within-noise", StringComparison.Ordinal) && !l.StartsWith("overall:", StringComparison.Ordinal));
        Assert.Contains("overall: within-noise", Lines(stdout));
        Assert.Contains("scope: single-machine", Lines(stdout));
        Assert.Equal("", stderr);
    }

    // AC2: two saved runs from different machines whose verdicts disagree.
    [Fact]
    public async Task MultipleMachinesMixed_PrintsPerMachineAndMixedOverall()
    {
        var (exit, stdout, stderr) = await Cli(Fixture("mixed-a.json"), Fixture("mixed-b.json"));

        Assert.True(exit == 0, stderr);
        var machines = MachineLines(stdout);
        Assert.Equal(2, machines.Length);
        Assert.Contains("machine fixture-machine-a (sdk 10.0.116, os Fixture OS 1, arch X64): runs 1, pairs 5, diff median 0 ms, noise 5 ms: within-noise", machines);
        Assert.Contains("machine fixture-machine-b (sdk 10.0.115, os Fixture OS 2, arch Arm64): runs 1, pairs 4, diff median 1035 ms, noise 25 ms: overhead", machines);
        Assert.Contains("overall: mixed", Lines(stdout));
        Assert.Contains("scope: multi-machine", Lines(stdout));
    }

    // AC1 (grouping): runs that share sdk/os/arch/machine are one group with pooled pairs; a change in any of the
    // four fields makes another group.
    [Fact]
    public async Task RunsAreGroupedBySdkOsArchMachine()
    {
        var a = JsonNode.Parse(File.ReadAllText(Fixture("mixed-a.json")))!.AsObject();
        var sameMachine = Path.Combine(directory, "same.json");
        File.WriteAllText(sameMachine, a.ToJsonString());
        var otherSdk = a.DeepClone().AsObject();
        otherSdk["sdk"] = "9.0.100";
        var otherSdkPath = Path.Combine(directory, "other-sdk.json");
        File.WriteAllText(otherSdkPath, otherSdk.ToJsonString());

        var (exit, stdout, stderr) = await Cli(Fixture("mixed-a.json"), sameMachine, otherSdkPath);

        Assert.True(exit == 0, stderr);
        var machines = MachineLines(stdout);
        Assert.Equal(2, machines.Length);
        Assert.Contains(machines, l => l.Contains("sdk 10.0.116", StringComparison.Ordinal) && l.Contains("runs 2, pairs 10", StringComparison.Ordinal));
        Assert.Contains(machines, l => l.Contains("sdk 9.0.100", StringComparison.Ordinal) && l.Contains("runs 1, pairs 5", StringComparison.Ordinal));
        Assert.Contains("overall: within-noise", Lines(stdout));
        Assert.Contains("scope: multi-machine", Lines(stdout));
        Assert.StartsWith("fieri bench-summary: 3 runs, 2 machine groups", stdout, StringComparison.Ordinal);
    }

    // The overall verdict set: agreement keeps the verdict (overhead, faster), disagreement is mixed.
    [Fact]
    public void OverallVerdictIsCommonVerdictOrMixed()
    {
        static BenchSummary.Run Run(string machine, params double[] diffs) => new("x", "sdk", "os", "arch", machine, diffs);

        Assert.Equal(OverheadVerdict.Overhead, BenchSummary.Summarize([Run("a", 100, 110, 105), Run("b", 200, 210, 205)]).Overall);
        Assert.Equal(OverheadVerdict.Faster, BenchSummary.Summarize([Run("a", -100, -110, -105), Run("b", -200, -210, -205)]).Overall);
        Assert.Equal(BenchSummary.Mixed, BenchSummary.Summarize([Run("a", -100, -110, -105), Run("b", 200, 210, 205)]).Overall);
        Assert.Equal(BenchSummary.Mixed, BenchSummary.Summarize([Run("a", 1, 2), Run("b", 200, 210, 205)]).Overall);
        var single = BenchSummary.Summarize([Run("a", 100, 110, 105)]);
        Assert.Equal(OverheadVerdict.Overhead, single.Overall);
        Assert.Equal(BenchSummary.SingleMachine, single.Scope);
    }

    // AC3: the fixture is the JSON block embedded in docs/PERFORMANCE.md, and the command's overall verdict on it
    // is the one documented there.
    [Fact]
    public async Task DocsFixtureMatchesPerformanceDoc()
    {
        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "PERFORMANCE.md"));
        var block = Regex.Match(doc, @"<!-- bench-summary-docs-run -->\s*```json\r?\n(.*?)\r?\n```", RegexOptions.Singleline);
        Assert.True(block.Success, "docs/PERFORMANCE.md has no JSON block after <!-- bench-summary-docs-run -->");
        var documented = JsonNode.Parse(block.Groups[1].Value);
        var fixture = JsonNode.Parse(File.ReadAllText(Fixture("docs-paired-run.json")));
        Assert.True(JsonNode.DeepEquals(documented, fixture), "tests/Fixtures/BenchRuns/docs-paired-run.json differs from the JSON in docs/PERFORMANCE.md");

        // It is the real T-FIE-61 run the page's table records.
        Assert.Equal("00db33fec74e", fixture!["machine"]!.GetValue<string>());
        Assert.Equal(-649.659, fixture["overhead"]!["paired"]!["medians"]!["diffMs"]!.GetValue<double>());
        Assert.Contains("| `noiseMs` | 1868.448 |", doc, StringComparison.Ordinal);

        var documentedOverall = Regex.Match(doc, @"The documented overall verdict for this run is `overall: ([a-z-]+)`");
        Assert.True(documentedOverall.Success, "docs/PERFORMANCE.md does not state the documented overall verdict");
        var (exit, stdout, stderr) = await Cli(Fixture("docs-paired-run.json"));
        Assert.True(exit == 0, stderr);
        Assert.Contains($"overall: {documentedOverall.Groups[1].Value}", Lines(stdout));
        Assert.Equal(fixture["overhead"]!["paired"]!["verdict"]!.GetValue<string>(), documentedOverall.Groups[1].Value);
    }

    // AC4: malformed JSON is a diagnostic and a nonzero exit, not an unhandled exception.
    [Fact]
    public async Task InvalidJson_ReturnsNonzeroExitCode()
    {
        var bad = Path.Combine(directory, "bad.json");
        File.WriteAllText(bad, "{ \"sdk\": \"10.0.116\", \"overhead\": ");

        var (exit, stdout, stderr) = await Cli(bad);

        Assert.NotEqual(0, exit);
        Assert.Equal(2, exit);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
        Assert.Contains("not valid JSON", stderr, StringComparison.Ordinal);
        Assert.Contains(bad, stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("overall:", stdout, StringComparison.Ordinal);
    }

    // Other inputs that are not a paired run, and bad arguments, are diagnostics too.
    [Theory]
    [InlineData("[1, 2]", "not a bench JSON object")]
    [InlineData("{\"os\":\"x\",\"arch\":\"x\",\"machine\":\"x\",\"overhead\":{\"paired\":{\"diffSamplesMs\":[1]}}}", "missing 'sdk'")]
    [InlineData("{\"sdk\":1,\"os\":\"x\",\"arch\":\"x\",\"machine\":\"x\"}", "'sdk' must be a string or null")]
    [InlineData("{\"sdk\":\"x\",\"os\":\"x\",\"arch\":\"x\",\"machine\":\"x\",\"cases\":[]}", "no 'overhead' object")]
    [InlineData("{\"sdk\":\"x\",\"os\":\"x\",\"arch\":\"x\",\"machine\":\"x\",\"overhead\":{\"directMedianMs\":1}}", "no 'overhead.paired' object")]
    [InlineData("{\"sdk\":\"x\",\"os\":\"x\",\"arch\":\"x\",\"machine\":\"x\",\"overhead\":{\"paired\":{\"diffSamplesMs\":[]}}}", "must be a non-empty array")]
    [InlineData("{\"sdk\":\"x\",\"os\":\"x\",\"arch\":\"x\",\"machine\":\"x\",\"overhead\":{\"paired\":{\"diffSamplesMs\":[1,\"a\"]}}}", "diffSamplesMs[1]' must be a finite number")]
    public async Task NotAPairedRun_ReturnsDiagnostic(string json, string message)
    {
        var file = Path.Combine(directory, "run.json");
        File.WriteAllText(file, json);

        var (exit, _, stderr) = await Cli(file);

        Assert.Equal(2, exit);
        Assert.Contains(message, stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingFileOrNoArguments_ReturnsUsageError()
    {
        var (exit, _, stderr) = await Cli(Path.Combine(directory, "absent.json"));
        Assert.Equal(2, exit);
        Assert.Contains("cannot be read", stderr, StringComparison.Ordinal);

        (exit, _, stderr) = await Cli();
        Assert.Equal(2, exit);
        Assert.Contains("Usage: fieri bench-summary", stderr, StringComparison.Ordinal);

        (exit, var stdout, _) = await Cli("--help");
        Assert.Equal(0, exit);
        Assert.Contains("Usage: fieri bench-summary", stdout, StringComparison.Ordinal);
    }

    // Out of scope guard: the command is read-only. Its source names no process, network, compiler or bench runner.
    [Fact]
    public void BenchSummarySourceRunsNothing()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Fieri.Cli", "BenchSummary.cs"));
        foreach (var forbidden in new[] { "System.Diagnostics.Process", "Process.Start", "HttpClient", "System.Net", "Fieri.Compiler", "Bench.RunAsync", "RunDirectAsync", "IProcessRunner" })
            Assert.DoesNotContain(forbidden, source, StringComparison.Ordinal);
    }
}
