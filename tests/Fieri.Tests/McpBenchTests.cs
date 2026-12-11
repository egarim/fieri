using System.Text.Json;
using Fieri.Mcp;
using Xunit;

// T-FIE-50: `fieri-mcp --bench`. Ten one-step run_plan calls against one ten-step call, in process over pipes.
public sealed class McpBenchTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    // AC1
    [Fact]
    public async Task RunsBothCases_WithTenAndOneRoundTrips()
    {
        var result = await McpBench.RunAsync();

        Assert.Equal(["mcp-calls-10", "mcp-plan-10"], result.Cases.Select(c => c.Name));
        var calls = result.Cases[0];
        Assert.Equal(10, calls.RoundTrips);
        Assert.Equal(1, calls.StepsPerCall);
        Assert.Equal(10, calls.Steps);
        var plan = result.Cases[1];
        Assert.Equal(1, plan.RoundTrips);
        Assert.Equal(10, plan.StepsPerCall);
        Assert.Equal(10, plan.Steps);
        // Defaults: one warm-up, five timed runs.
        Assert.All(result.Cases, c => Assert.Equal((1, 5, 5), (c.Warmup, c.Repeat, c.SamplesMs.Length)));
    }

    // AC2
    [Fact]
    public async Task Json_HasCaseFieldsAndEnv()
    {
        var result = await McpBench.RunAsync(new BenchOptions(Warmup: 0, Repeat: 1));
        using var document = JsonDocument.Parse(result.ToJsonString());
        var root = document.RootElement;

        var cases = root.GetProperty("cases").EnumerateArray().ToArray();
        Assert.Equal(2, cases.Length);
        foreach (var c in cases)
        {
            Assert.Equal(JsonValueKind.String, c.GetProperty("name").ValueKind);
            foreach (var field in new[] { "steps", "roundTrips", "requestBytes", "responseBytes", "medianMs", "p95Ms" })
                Assert.Equal(JsonValueKind.Number, c.GetProperty(field).ValueKind);
        }
        Assert.Equal("mcp-calls-10", cases[0].GetProperty("name").GetString());
        Assert.Equal(10, cases[0].GetProperty("roundTrips").GetInt32());
        Assert.Equal("mcp-plan-10", cases[1].GetProperty("name").GetString());
        Assert.Equal(1, cases[1].GetProperty("roundTrips").GetInt32());

        var env = root.GetProperty("env");
        Assert.False(string.IsNullOrWhiteSpace(env.GetProperty("os").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(env.GetProperty("framework").GetString()));
        Assert.True(env.GetProperty("cpus").GetInt32() >= 1);
    }

    // AC3
    [Fact]
    public void Options_ParseWarmupRepeat()
    {
        var options = BenchOptions.Parse(new[] { "--bench", "--warmup", "2", "--repeat", "3" });
        Assert.NotNull(options);
        Assert.Equal(2, options!.Warmup);
        Assert.Equal(3, options.Repeat);

        Assert.Null(BenchOptions.Parse(new[] { "--warmup", "2" }));
        Assert.Equal(new BenchOptions(1, 5), BenchOptions.Parse(new[] { "--bench" }));
    }

    [Theory]
    [InlineData("--bench", "--repeat", "0")]
    [InlineData("--bench", "--warmup", "-1")]
    [InlineData("--bench", "--warmup")]
    [InlineData("--bench", "--repeat", "x")]
    [InlineData("--bench", "--bench")]
    [InlineData("--bench", "--policy", "p.json")]
    public void Options_RejectBadArguments(params string[] args) =>
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(args));

    // AC4
    [Fact]
    public void Stats_MedianAndP95_NearestRank()
    {
        var twenty = Enumerable.Range(1, 20).Select(i => (double)i).Reverse().ToArray();
        var (median, p95) = Stats.Summarize(twenty);
        Assert.Equal(10.5, median);
        Assert.Equal(19, p95);

        Assert.Equal((7.0, 7.0), Stats.Summarize(new[] { 7.0 }));
    }

    // AC5
    [Fact]
    public async Task WarmupExcluded_SamplesAndBytesNonZero()
    {
        var result = await McpBench.RunAsync(BenchOptions.Parse(new[] { "--bench", "--repeat", "3", "--warmup", "1" }));

        Assert.Equal(2, result.Cases.Count);
        Assert.All(result.Cases, c =>
        {
            Assert.Equal(3, c.SamplesMs.Length);
            Assert.All(c.SamplesMs, s => Assert.True(s > 0));
            Assert.True(c.RequestBytes > 0);
            Assert.True(c.ResponseBytes > 0);
        });
        // Ten calls carry ten JSON-RPC envelopes and ten evidence manifests; one call carries one of each.
        Assert.True(result.Cases[0].ResponseBytes > result.Cases[1].ResponseBytes);
        Assert.True(result.Cases[0].RequestBytes > result.Cases[1].RequestBytes);
    }

    // AC6
    [Fact]
    public void PerformanceDoc_HasBenchSection()
    {
        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "PERFORMANCE.md"));
        var start = doc.IndexOf("## MCP bench (T-FIE-50)", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/PERFORMANCE.md has no '## MCP bench (T-FIE-50)' section.");
        var next = doc.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        var section = next < 0 ? doc[start..] : doc[start..next];

        Assert.Contains("mcp-calls-10", section);
        Assert.Contains("mcp-plan-10", section);
        Assert.Contains("dotnet run --project src/Fieri.Mcp -c Release -- --bench", section);
    }
}
