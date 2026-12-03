using Xunit;
using System.Text.Json;
using Fieri.Cli;
using Fieri.Core;

// T-FIE-08: fieri run enforces the effects a plan's steps declare against the rights the plan declares,
// before any step runs. Refusals exit nonzero with a diagnostic and produce no step evidence.
public sealed class EffectEnforcementTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    // A process runner that records calls; no refused plan may reach it.
    sealed class RecordingRunner : IProcessRunner
    {
        public int Calls;
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("No process may run for a refused plan.");
        }
    }

    static async Task<(int Exit, string Out, string Err, int ProcessCalls)> Run(string workingDirectory, string planPath)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new RecordingRunner();
        var exit = await Program.RunAsync(["run", planPath], stdout, stderr, workingDirectory, runner);
        return (exit, stdout.ToString(), stderr.ToString(), runner.Calls);
    }

    static (int Exit, string Out, string Err, int ProcessCalls) RunPlan(string planJson)
    {
        var dir = Directory.CreateTempSubdirectory("fieri-effects-");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "plans"));
            File.WriteAllText(Path.Combine(dir.FullName, "plans", "plan.json"), planJson);
            return Run(dir.FullName, "plans/plan.json").GetAwaiter().GetResult();
        }
        finally { dir.Delete(recursive: true); }
    }

    static void AssertRefusedWithoutStepEvidence((int Exit, string Out, string Err, int ProcessCalls) result, string expected)
    {
        Assert.NotEqual(0, result.Exit);
        Assert.Contains("Refused", result.Err);
        Assert.Contains(expected, result.Err);
        // No step evidence at all: nothing on stdout, no manifest, no process started.
        Assert.Equal("", result.Out.Trim());
        Assert.DoesNotContain("\"steps\"", result.Out);
        Assert.Equal(0, result.ProcessCalls);
    }

    [Fact] public async Task DenyEffectsExampleIsRefusedBeforeAnyStepEvidence()
    {
        Assert.True(File.Exists(Path.Combine(RepoRoot(), "examples", "deny-effects.json")));
        var result = await Run(RepoRoot(), "examples/deny-effects.json");
        AssertRefusedWithoutStepEvidence(result, "outside its allowed root");
        // The refusal names the offending step and comes before (instead of) any step evidence.
        Assert.Contains("'escape'", result.Err);
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "examples", "outside.txt")));
        Assert.False(Directory.Exists(Path.Combine(RepoRoot(), "examples", "out")));
    }

    [Fact] public async Task DenyEffectsExampleDeclaresTheViolationsTheTestsRelyOn()
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "examples", "deny-effects.json")));
        var plan = PlanCodec.Parse(doc.RootElement.GetRawText());
        Assert.False(plan.Rights!.Network);
        Assert.Contains(plan.Steps, s => s.Effects?.Writes?.Any(w => w.Contains("..")) == true);
        Assert.Contains(plan.Steps, s => s.Effects?.Network == true);
    }

    [Theory]
    [InlineData("""{"rights":{"writeRoot":"out"},"steps":[{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["../escape.txt"]}}]}""")]
    [InlineData("""{"rights":{"writeRoot":"out"},"steps":[{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["/etc/passwd"]}}]}""")]
    [InlineData("""{"rights":{"writeRoot":"out"},"steps":[{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["inside/../../escape.txt"]}}]}""")]
    // Declaring nothing gives only the plan's own folder.
    [InlineData("""{"steps":[{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["../sibling/file.txt"]}}]}""")]
    // A refused step later in the plan stops the earlier ones from running too.
    [InlineData("""{"steps":[{"id":"ok","capability":"echo","arguments":{"message":"first"}},{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["../x"]}}]}""")]
    public void WriteOutsideAllowedRootIsRefused(string plan) =>
        AssertRefusedWithoutStepEvidence(RunPlan(plan), "outside its allowed root");

    [Theory]
    [InlineData("""{"steps":[{"id":"n","capability":"echo","arguments":{"message":"x"},"effects":{"network":true}}]}""")]
    [InlineData("""{"rights":{"network":false},"steps":[{"id":"n","capability":"echo","arguments":{"message":"x"},"effects":{"network":true}}]}""")]
    [InlineData("""{"rights":{"writeRoot":"."},"steps":[{"id":"ok","capability":"echo","arguments":{"message":"x"}},{"id":"n","capability":"echo","arguments":{"message":"x"},"effects":{"network":true}}]}""")]
    public void NetworkWithoutRightIsRefused(string plan) =>
        AssertRefusedWithoutStepEvidence(RunPlan(plan), "requests network access");

    [Fact] public void DeclaredEffectsWithinRightsRun()
    {
        var result = RunPlan("""{"rights":{"writeRoot":"out","network":true},"steps":[{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["report.txt","sub/a.txt"],"network":true}}]}""");
        Assert.Equal(0, result.Exit);
        using var doc = JsonDocument.Parse(result.Out);
        Assert.Equal("Completed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("passed", doc.RootElement.GetProperty("steps")[0].GetProperty("result").GetString());
    }

    [Fact] public void DefaultRightsAllowWritesInThePlansOwnFolder()
    {
        var result = RunPlan("""{"steps":[{"id":"w","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["result.txt"]}}]}""");
        Assert.Equal(0, result.Exit);
    }

    [Fact] public async Task ExecutorRefusesWriteCapabilityWithoutDeclaredWritesAndNetworkCapabilityWithoutRight()
    {
        var registry = new CapabilityRegistry();
        var ran = 0;
        CapabilityHandler handler = (input, _) => { ran++; return ValueTask.FromResult(input.Clone()); };
        registry.Register("file.write", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.Write, handler);
        registry.Register("net.get", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.Network, handler);
        var empty = JsonSerializer.SerializeToElement(new { });
        var rights = new EffectRights(Path.GetTempPath(), Network: false);
        var executor = new PlanExecutor(registry);

        var write = await executor.ExecuteAsync(new Plan([new Step("w", "file.write", empty)]), null, rights);
        Assert.Equal(ExecutionStatus.EffectDenied, write.Status);
        var net = await executor.ExecuteAsync(new Plan([new Step("n", "net.get", empty)]), null, rights);
        Assert.Equal(ExecutionStatus.EffectDenied, net.Status);
        Assert.Empty(write.Steps);
        Assert.Empty(net.Steps);
        Assert.Equal(0, ran);

        var allowed = await executor.ExecuteAsync(new Plan([new Step("n", "net.get", empty)]), null, rights with { Network = true });
        Assert.Equal(ExecutionStatus.Completed, allowed.Status);
    }

    [Fact] public void OldSafetyPlanExecutorIsRemoved() =>
        Assert.Null(typeof(PlanExecutor).Assembly.GetType("Fieri.Core.Safety.PlanExecutor"));
}
