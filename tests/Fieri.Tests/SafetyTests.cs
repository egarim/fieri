using Xunit;
using Fieri.Core;
using Fieri.Core.Safety;
using PlanExecutor = Fieri.Core.Safety.PlanExecutor;
using System.Text.Json;
public sealed class SafetyTests
{
    [Fact] public async Task WorkerFailsClosed() =>
        await Assert.ThrowsAsync<NotSupportedException>(() => new DisabledScriptWorker().ExecuteAsync("1+1", new(true, ".", 1024, TimeSpan.FromSeconds(1)), default));
    [Fact] public async Task CandidateFingerprintMustMatch()
    {
        var store = new InMemorySkillStore();
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveCandidateAsync(new("x", "{\"steps\":[]}", "wrong"), default));
    }
    [Fact] public async Task FailedStepStopsExecution()
    {
        int calls = 0;
        var executor = new Executor([new Capability("fail", (_, _) => throw new InvalidOperationException()), new Capability("echo", (v, _) => { calls++; return ValueTask.FromResult(v); })]);
        var arg = JsonSerializer.SerializeToElement(0);
        var result = await executor.ExecuteAsync([new("a","fail",arg), new("b","echo",arg)], new HashSet<string>{"fail","echo"});
        Assert.False(Assert.Single(result).Succeeded);
        Assert.Equal(0,calls);
    }
}

// T-FIE-04 (REQ-5): PlanExecutor rejects unsafe plans with structured errors before any effect.
public sealed class PlanExecutorSafetyTests
{
    sealed class CountingReader : IPlanInputReader
    {
        public List<string> Reads { get; } = [];
        public ValueTask<string> ReadAsync(string fullPath, CancellationToken cancellationToken)
        {
            Reads.Add(fullPath);
            return ValueTask.FromResult("content");
        }
    }

    sealed class Probe
    {
        public List<string> Calls { get; } = [];
        public Capability Echo => new("echo", (v, _) => { Calls.Add("echo"); return ValueTask.FromResult(v); });
    }

    static string Root => Path.Combine(Path.GetTempPath(), "fieri-safety-root");

    static void AssertRejected(PlanExecutionResult result, ErrorCode code)
    {
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Equal(code, result.Error!.Code);
        Assert.NotEqual(ErrorCode.None, result.Error.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Code.ToString()));
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Message));
        Assert.Empty(result.Evidence);
    }

    [Theory]
    [InlineData("""{"steps":[{"id":"a","capability":"echo","arguments":1}]}""")]
    [InlineData("""{"id":"","steps":[{"id":"a","capability":"echo","arguments":1}]}""")]
    [InlineData("""{"id":"p"}""")]
    [InlineData("""{"id":"p","steps":{"id":"a"}}""")]
    [InlineData("""{"id":"p","steps":[{"capability":"echo","arguments":1}]}""")]
    [InlineData("""{"id":"p","steps":[{"id":"a","capability":"echo"}],"extra":1}""")]
    [InlineData("""{"id":"p","id":"q","steps":[{"id":"a","capability":"echo"}]}""")]
    [InlineData("""{"id":"p","steps":[{"id":"a","capability":"echo"}""")]
    [InlineData("[]")]
    public async Task MalformedPlan_ReturnsStructuredError(string json)
    {
        var probe = new Probe();
        var result = await new PlanExecutor([probe.Echo]).Execute(json);
        AssertRejected(result, ErrorCode.MalformedPlan);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task OversizedPlan_IsRejected()
    {
        var probe = new Probe();
        var executor = new PlanExecutor([probe.Echo]);
        Assert.Equal(1024 * 1024, PlanExecutorOptions.DefaultMaxPlanBytes);
        var padding = new string('x', PlanExecutorOptions.DefaultMaxPlanBytes);
        var json = $$"""{"id":"p","steps":[{"id":"a","capability":"echo","arguments":"{{padding}}"}]}""";
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) > PlanExecutorOptions.DefaultMaxPlanBytes);
        AssertRejected(await executor.Execute(json), ErrorCode.PlanTooLarge);

        // Multi-byte characters: under the limit in chars, over it in UTF-8 bytes.
        var small = new PlanExecutor([probe.Echo], new() { MaxPlanBytes = 100 });
        var multiByte = $$"""{"id":"p","steps":[{"id":"a","capability":"echo","arguments":"{{new string('é', 30)}}"}]}""";
        Assert.True(multiByte.Length <= 100);
        AssertRejected(await small.Execute(multiByte), ErrorCode.PlanTooLarge);

        // Too many steps is also an oversized plan.
        var many = new PlanExecutor([probe.Echo], new() { MaxSteps = 2 });
        AssertRejected(await many.Execute("""{"id":"p","steps":[{"id":"a","capability":"echo"},{"id":"b","capability":"echo"},{"id":"c","capability":"echo"}]}"""), ErrorCode.PlanTooLarge);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task DuplicatePlanId_IsRejected()
    {
        var calls = new List<string>();
        var echo = new Capability("echo", (v, _) => { calls.Add(v.GetString()!); return ValueTask.FromResult(v); });
        var result = await new PlanExecutor([echo]).Execute(
            """{"id":"p","steps":[{"id":"a","capability":"echo","arguments":"first"},{"id":"b","capability":"echo","arguments":"second"},{"id":"a","capability":"echo","arguments":"duplicate"}]}""");
        AssertRejected(result, ErrorCode.DuplicateId);
        Assert.Equal("a", result.Error!.StepId);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task DeniedCapability_IsRejected()
    {
        var probe = new Probe();
        var result = await new PlanExecutor([probe.Echo]).Execute(
            """{"id":"p","steps":[{"id":"a","capability":"echo","arguments":1},{"id":"b","capability":"shell","arguments":"rm -rf /"}]}""");
        AssertRejected(result, ErrorCode.CapabilityDenied);
        Assert.Equal("b", result.Error!.StepId);
        Assert.Empty(probe.Calls);

        // Capability names are matched exactly: no case folding.
        AssertRejected(await new PlanExecutor([probe.Echo]).Execute("""{"id":"p","steps":[{"id":"a","capability":"ECHO"}]}"""), ErrorCode.CapabilityDenied);
        Assert.Empty(probe.Calls);
    }

    public static TheoryData<string> TraversalPaths()
    {
        var outside = Path.Combine(Path.GetTempPath(), "fieri-safety-outside", "secret.txt");
        return new()
        {
            "../secret.txt",
            "data/../../secret.txt",
            "data/../inside.txt",
            "..\\secret.txt",
            "data\\..\\..\\secret.txt",
            "..",
            outside,
            Root + "-sibling/secret.txt",
            OperatingSystem.IsWindows() ? "C:\\Windows\\win.ini" : "/etc/passwd",
        };
    }

    [Theory]
    [MemberData(nameof(TraversalPaths))]
    public async Task PathTraversalInPlanInput_IsRejected(string path)
    {
        var probe = new Probe();
        var reader = new CountingReader();
        var executor = new PlanExecutor([probe.Echo], new() { AllowedRoot = Root }, reader);
        var json = $$"""{"id":"p","steps":[{"id":"a","capability":"echo","inputs":["ok.txt"]},{"id":"b","capability":"echo","inputs":[{{JsonSerializer.Serialize(path)}}]}]}""";
        var result = await executor.Execute(json);
        AssertRejected(result, ErrorCode.PathTraversal);
        Assert.Equal("b", result.Error!.StepId);
        Assert.Empty(reader.Reads);
        Assert.Empty(probe.Calls);

        // Without an allowed root every input is rejected (fail closed).
        var noRoot = new PlanExecutor([probe.Echo], null, reader);
        AssertRejected(await noRoot.Execute("""{"id":"p","steps":[{"id":"a","capability":"echo","inputs":["ok.txt"]}]}"""), ErrorCode.PathTraversal);
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public async Task PathTraversalInPlanInput_AllowsPathsInsideRoot()
    {
        var root = Directory.CreateTempSubdirectory("fieri-safety-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            await File.WriteAllTextAsync(Path.Combine(root, "data", "in.txt"), "hello");
            JsonElement? seen = null;
            var echo = new Capability("echo", (v, _) => { seen = v.Clone(); return ValueTask.FromResult(v); });
            var absolute = JsonSerializer.Serialize(Path.Combine(root, "data", "in.txt"));
            var result = await new PlanExecutor([echo], new() { AllowedRoot = root }).Execute(
                $$"""{"id":"p","steps":[{"id":"a","capability":"echo","arguments":7,"inputs":["data/in.txt",{{absolute}}]}]}""");
            Assert.True(result.Succeeded);
            Assert.Equal(7, seen!.Value.GetProperty("arguments").GetInt32());
            Assert.Equal("hello", seen.Value.GetProperty("inputs").GetProperty("data/in.txt").GetString());
            Assert.Equal(2, seen.Value.GetProperty("inputs").EnumerateObject().Count());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cancellation_StopsExecution()
    {
        // Already-cancelled token: nothing runs.
        var probe = new Probe();
        var reader = new CountingReader();
        var executor = new PlanExecutor([probe.Echo], new() { AllowedRoot = Root }, reader);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            executor.Execute("""{"id":"p","steps":[{"id":"a","capability":"echo","inputs":["ok.txt"]}]}""", cancelled.Token));
        Assert.Empty(probe.Calls);
        Assert.Empty(reader.Reads);

        // Cancellation while a step is running: that step stops before completing and no later step starts.
        using var cts = new CancellationTokenSource();
        var started = new List<string>();
        var completed = new List<string>();
        var slow = new Capability("slow", async (v, token) =>
        {
            started.Add("slow");
            cts.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            completed.Add("slow");
            return v;
        });
        var running = new PlanExecutor([slow, probe.Echo]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            running.Execute("""{"id":"p","steps":[{"id":"a","capability":"slow"},{"id":"b","capability":"echo"}]}""", cts.Token));
        Assert.Equal(["slow"], started);
        Assert.Empty(completed);
        Assert.Empty(probe.Calls);
    }
}
