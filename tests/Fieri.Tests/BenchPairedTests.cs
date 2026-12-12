using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-61: fieri bench --direct times alternating Fieri/direct pairs, puts the same TRX logger on the direct
// side's `dotnet test` as the Fieri process runner does, and judges the per-pair differences against their own
// spread (PairStats, OverheadVerdict). No test here runs the real self-check commands directly, because
// `dotnet test` would then run this suite inside itself; the pair order and JSON are driven by a recording fake.
public sealed class BenchPairedTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("fieri-bench-paired-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    [Fact]
    public async Task AlternatingPairOrderIsCounterbalanced()
    {
        var runner = new RecordingPairRunner(3);

        var run = await Bench.RunPairsAsync(runner, 0, 4, TextWriter.Null, CancellationToken.None);

        BenchSide F = BenchSide.Fieri, D = BenchSide.Direct;
        Assert.Equal([F, D, D, F, F, D, D, F], runner.Calls);
        Assert.Equal(4, run.FieriMs.Length);
        Assert.Equal(4, run.DirectMs.Length);
        // Warm-up pairs follow the same alternation and are not timed.
        var warm = new RecordingPairRunner(3);
        var warmRun = await Bench.RunPairsAsync(warm, 1, 2, TextWriter.Null, CancellationToken.None);
        Assert.Equal([F, D, D, F, F, D], warm.Calls);
        Assert.Equal(2, warmRun.FieriMs.Length);
    }

    // The direct side runs `dotnet test` on the planted failing fixture with the TRX logger the Fieri process runner
    // adds; the Fieri side is that runner (ProcessToolRunner, what Fieri.Process.Run uses) on the same project.
    [Fact]
    public async Task DirectSideWritesTrx()
    {
        var fixture = Path.Combine(RepoRoot(), "tests", "Fixtures", "FailingTests");
        var target = Path.Combine(directory, "fixture");
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(fixture).Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        string[] testArgv = ["test", "fixture/FailingTests.csproj", "-c", "Release"];
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));

        var fieriLog = new StringWriter();
        var fieri = await new ProcessToolRunner(fieriLog).RunAsync(new ProcessInvocation("dotnet", testArgv, directory), timeout.Token);

        var directOutput = Path.Combine(directory, "direct-output");
        Directory.CreateDirectory(directOutput);
        var direct = await Bench.RunDirectSideAsync([new BenchDirectCommand("fixture-tests", ["dotnet", .. testArgv])], directory, directOutput, timeout.Token);

        var resultsDirectory = TestResultsLayout.ResultsDirectory(directOutput);
        Assert.NotEmpty(Directory.GetFiles(resultsDirectory, "*.trx", SearchOption.AllDirectories));
        Assert.NotNull(direct.Trx);
        Assert.Equal(TrxReport.Read, direct.Trx!.Status);
        Assert.NotNull(fieri.Trx);
        Assert.Equal(TrxReport.Read, fieri.Trx!.Status);
        Assert.Equal(fieri.Trx.Summary!.Passed, direct.Trx.Summary!.Passed);
        Assert.Equal(fieri.Trx.Summary.Failed, direct.Trx.Summary.Failed);
        Assert.Equal(1, direct.Trx.Summary.Passed);
        Assert.Equal(1, direct.Trx.Summary.Failed);
        // The fixture fails on purpose: the direct side reports the exit, it does not hide it.
        Assert.NotEqual(0, fieri.ExitCode);
        Assert.NotEqual(0, Assert.Single(direct.ExitCodes));
        Assert.NotNull(direct.Failure);
    }

    // Each pair's difference is Fieri minus direct, so a Fieri side 30 ms faster in every pair gives -30;
    // the magnitude is the 30 the samples differ by.
    [Fact]
    public void PairStatsComputesMediansDiffRangeAndMad()
    {
        var stats = PairStats.Compute([100, 110, 120], [130, 140, 150]);

        Assert.Equal(3, stats.Pairs);
        Assert.Equal(110, stats.FieriMedianMs);
        Assert.Equal(140, stats.DirectMedianMs);
        Assert.Equal(30, Math.Abs(stats.DiffMedianMs));
        Assert.Equal(30, Math.Abs(stats.DiffMinMs));
        Assert.Equal(30, Math.Abs(stats.DiffMaxMs));
        Assert.Equal(-30, stats.DiffMedianMs);
        Assert.Equal(-30, stats.DiffMinMs);
        Assert.Equal(-30, stats.DiffMaxMs);
        Assert.Equal(0, stats.NoiseMs);

        // The same samples the other way round: Fieri 30 ms slower in every pair.
        var slower = PairStats.Compute([130, 140, 150], [100, 110, 120]);
        Assert.Equal(30, slower.DiffMedianMs);
        Assert.Equal(30, slower.DiffMinMs);
        Assert.Equal(30, slower.DiffMaxMs);
        Assert.Equal(0, slower.NoiseMs);

        // MAD: diffs 0, 10, 40 have median 10 and absolute deviations 10, 0, 30, so noiseMs is 10.
        var spread = PairStats.Compute([100, 110, 140], [100, 100, 100]);
        Assert.Equal(10, spread.DiffMedianMs);
        Assert.Equal(0, spread.DiffMinMs);
        Assert.Equal(40, spread.DiffMaxMs);
        Assert.Equal(10, spread.NoiseMs);

        Assert.Throws<ArgumentException>(() => PairStats.Compute([1, 2], [1]));
        Assert.Throws<ArgumentException>(() => PairStats.Compute([], []));
    }

    [Fact]
    public void OverheadVerdictClassifiesNoise()
    {
        Assert.Equal(OverheadVerdict.TooFewSamples, OverheadVerdict.Classify([100, 200]));
        Assert.Equal(OverheadVerdict.WithinNoise, OverheadVerdict.Classify([0, 10, 20]));
        Assert.Equal(OverheadVerdict.Overhead, OverheadVerdict.Classify([15, 25, 35]));
        Assert.Equal(OverheadVerdict.Faster, OverheadVerdict.Classify([-15, -25, -35]));

        Assert.Equal("too-few-samples", OverheadVerdict.TooFewSamples);
        Assert.Equal("within-noise", OverheadVerdict.WithinNoise);
        Assert.Equal("overhead", OverheadVerdict.Overhead);
        Assert.Equal("faster", OverheadVerdict.Faster);
        Assert.Equal(["too-few-samples", "within-noise", "overhead", "faster"], OverheadVerdict.All);

        // The PairStats overload agrees with the diffs overload.
        Assert.Equal(OverheadVerdict.Overhead, OverheadVerdict.Classify(PairStats.Compute([115, 125, 135], [100, 100, 100])));
        Assert.Equal(OverheadVerdict.TooFewSamples, OverheadVerdict.Classify(PairStats.Compute([115, 125], [100, 100])));
    }

    [Fact]
    public async Task BenchJsonEmitsPairedOverhead()
    {
        var runner = new RecordingPairRunner(3, fieriDelayMs: 4, directDelayMs: 2);
        var log = new StringWriter();

        var overhead = await Bench.RunDirectAsync(Bench.SelfCheckPlan(), 1000, 1, 3, RepoRoot(), runner, log, CancellationToken.None);

        // Round-trip through text, as the CLI prints it.
        var json = JsonNode.Parse(overhead.ToJsonString())!.AsObject();
        var paired = Assert.IsType<JsonObject>(json["paired"]);
        Assert.Equal(JsonValueKind.Number, paired["pairs"]!.GetValueKind());
        Assert.Equal(3, paired["pairs"]!.GetValue<int>());
        var medians = Assert.IsType<JsonObject>(paired["medians"]);
        foreach (var key in new[] { "fieriMs", "directMs", "diffMs" })
            Assert.Equal(JsonValueKind.Number, medians[key]!.GetValueKind());
        foreach (var key in new[] { "diffMin", "diffMax", "noiseMs" })
            Assert.Equal(JsonValueKind.Number, paired[key]!.GetValueKind());
        Assert.Contains(paired["verdict"]!.GetValue<string>(), OverheadVerdict.All);
        Assert.Equal(3, paired["fieriSamplesMs"]!.AsArray().Count);
        Assert.Equal(3, paired["diffSamplesMs"]!.AsArray().Count);
        Assert.True(paired["diffMin"]!.GetValue<double>() <= paired["diffMax"]!.GetValue<double>());
        Assert.Equal(1, paired["warmup"]!.GetValue<int>());
        // One warm-up pair and three timed pairs, alternating.
        Assert.Equal(8, runner.Calls.Count);
        Assert.Contains($"fieri bench: {Bench.PairedCase}:", log.ToString());
    }

    // The CLI's pair runner: the Fieri side is the self-check plan through Fieri.Process.Run, on the given process runner.
    [Fact]
    public async Task SelfCheckPairRunner_FieriSideRunsThePlanThroughProcessRun()
    {
        var invocations = new List<string>();
        var processes = new ListingProcessRunner(invocations);
        var runner = new Bench.SelfCheckPairRunner(Bench.SelfCheckPlan(), RepoRoot(), processes);

        await runner.RunFieriAsync(CancellationToken.None);

        Assert.Equal(["dotnet restore Fieri.slnx", "dotnet build Fieri.slnx -c Release", "dotnet test Fieri.slnx -c Release"], invocations);
    }

    sealed class ListingProcessRunner(List<string> invocations) : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            invocations.Add($"{invocation.Command} {string.Join(' ', invocation.Argv)}");
            return Task.FromResult(invocation.IsTest ? new ProcessRunResult(0, new TestCounts(1, 1, 0, 0)) : new ProcessRunResult(0));
        }
    }
}

/// <summary>T-FIE-61: a pair runner that records which side ran, in order; each run succeeds with exit code 0 for every command.</summary>
internal sealed class RecordingPairRunner(int commandCount, int fieriDelayMs = 0, int directDelayMs = 0) : IBenchPairRunner
{
    public List<BenchSide> Calls { get; } = [];

    public async Task RunFieriAsync(CancellationToken token)
    {
        Calls.Add(BenchSide.Fieri);
        if (fieriDelayMs > 0) await Task.Delay(fieriDelayMs, token);
    }

    public async Task<BenchDirectRun> RunDirectAsync(CancellationToken token)
    {
        Calls.Add(BenchSide.Direct);
        if (directDelayMs > 0) await Task.Delay(directDelayMs, token);
        return new BenchDirectRun(new int[commandCount], null, null);
    }
}
