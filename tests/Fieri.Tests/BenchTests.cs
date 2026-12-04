using System.Text.Json;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-16: fieri bench times three fixed cases and prints JSON with environment metadata.
// The self-check case uses a fake process runner here: running the real self-check inside
// dotnet test would start the test suite inside itself. echo-10 and direct-echo-10 run for real.
public sealed class BenchTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    sealed class FakeRunner : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(invocation.IsTest ? new ProcessRunResult(0, new TestCounts(1, 1, 0, 0)) : new ProcessRunResult(0));
        }
    }

    static async Task<(int Exit, string Out, string Err, FakeRunner Runner)> Invoke(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new FakeRunner();
        var exit = await Program.RunAsync(args, stdout, stderr, RepoRoot(), runner);
        return (exit, stdout.ToString(), stderr.ToString(), runner);
    }

    // AC1 / AC3: warmup 1, repeat 1 gives the required top-level keys, exactly three named cases
    // and finite, non-negative numeric medianMs and p95Ms.
    [Fact]
    public async Task Bench_Warmup1Repeat1_PrintsRequiredShapeWithThreeCasesAndNonNegativeTimings()
    {
        var (exit, output, error, runner) = await Invoke("bench", "--warmup", "1", "--repeat", "1");
        Assert.True(exit == 0, error);
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(
            new[] { "arch", "cases", "commit", "machine", "os", "sdk" },
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        foreach (var key in new[] { "os", "arch", "machine" })
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty(key).GetString()), key);
        Assert.Matches("^[0-9a-f]{40}$", root.GetProperty("commit").GetString()!);
        Assert.Matches(@"^\d+\.\d+\.\d+", root.GetProperty("sdk").GetString()!);

        var cases = root.GetProperty("cases").EnumerateArray().ToArray();
        Assert.Equal(new[] { "echo-10", "self-check", "direct-echo-10" }, cases.Select(c => c.GetProperty("name").GetString()).ToArray());
        foreach (var c in cases)
        {
            foreach (var key in new[] { "medianMs", "p95Ms" })
            {
                var value = c.GetProperty(key);
                Assert.Equal(JsonValueKind.Number, value.ValueKind);
                var ms = value.GetDouble();
                Assert.True(double.IsFinite(ms) && ms >= 0, $"{c.GetProperty("name")}.{key} = {ms}");
            }
            Assert.Equal(1, c.GetProperty("warmup").GetInt32());
            Assert.Equal(1, c.GetProperty("repeat").GetInt32());
            Assert.Single(c.GetProperty("samplesMs").EnumerateArray());
        }
        // The self-check plan ran through the executor twice (1 warm-up + 1 timed): restore, build, test each time.
        Assert.Equal(
            new[] { "restore", "build", "test", "restore", "build", "test" },
            runner.Calls.Select(c => c.Argv[0]).ToArray());
    }

    // The bench writes no self-check evidence file and no other file in the repository.
    [Fact]
    public async Task Bench_DoesNotWriteSelfCheckEvidence()
    {
        var evidence = Path.Combine(RepoRoot(), "docs", "self-check-evidence.json");
        var before = File.ReadAllText(evidence);
        var stamp = File.GetLastWriteTimeUtc(evidence);
        var (exit, _, error, _) = await Invoke("bench", "--warmup", "0", "--repeat", "1");
        Assert.True(exit == 0, error);
        Assert.Equal(before, File.ReadAllText(evidence));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(evidence));
    }

    // AC2: --help exits 0 and lists --warmup and --repeat with their defaults.
    [Fact]
    public async Task BenchHelp_ListsWarmupAndRepeatWithDefaults()
    {
        var (exit, output, _, runner) = await Invoke("bench", "--help");
        Assert.Equal(0, exit);
        Assert.Contains($"--warmup N   untimed runs of each case before timing (default: {Bench.DefaultWarmup}", output);
        Assert.Contains($"--repeat N   timed runs of each case; median and p95 are taken over them (default: {Bench.DefaultRepeat}", output);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("--repeat", "0")]
    [InlineData("--warmup", "-1")]
    [InlineData("--repeat", "x")]
    [InlineData("--repeat")]
    [InlineData("--other")]
    [InlineData("--repeat", "1", "--repeat", "2")]
    public async Task Bench_BadArguments_ExitTwoAndRunNothing(params string[] args)
    {
        var (exit, output, error, runner) = await Invoke(["bench", .. args]);
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("fieri bench:", error);
        Assert.Empty(runner.Calls);
    }

    // A failing self-check run is reported, not timed: exit 1 and no JSON.
    [Fact]
    public async Task Bench_FailingCase_ExitsOneWithoutJson()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["bench", "--warmup", "0", "--repeat", "1"], stdout, stderr, RepoRoot(), new FailingRunner());
        Assert.Equal(1, exit);
        Assert.Equal("", stdout.ToString());
        Assert.Contains("bench case 'self-check' failed", stderr.ToString());
    }

    sealed class FailingRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessRunResult(1));
    }

    [Fact]
    public void MedianAndP95_UseMiddleAndNearestRank()
    {
        Assert.Equal(2, Bench.Median([3, 1, 2]));
        Assert.Equal(2.5, Bench.Median([4, 1, 3, 2]));
        Assert.Equal(7, Bench.Percentile([7], 95));
        double[] twenty = Enumerable.Range(1, 20).Select(i => (double)i).ToArray();
        Assert.Equal(19, Bench.Percentile(twenty, 95));
        Assert.Equal(20, Bench.Percentile([.. twenty, 21], 95));
    }
}
