using Xunit;
using Fieri.Core;
using Fieri.Compiler;
using System.Text.Json;
public sealed class ExecutionTests
{
    private static Step S(string id, string capability = "echo") => new(id, capability, JsonSerializer.SerializeToElement(42));
    [Fact] public async Task DeniedLaterStepPreventsEarlierEffects()
    {
        int calls = 0;
        var executor = new Executor([new Capability("echo", (v, _) => { calls++; return ValueTask.FromResult(v); })]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync([S("a"), S("b", "denied")], new HashSet<string> { "echo" }));
        Assert.Equal(0, calls);
    }
    [Fact] public async Task EchoReturnsEvidence()
    {
        var executor = new Executor([new Capability("echo", (v, _) => ValueTask.FromResult(v))]);
        var result = Assert.Single(await executor.ExecuteAsync([S("a")], new HashSet<string> { "echo" }));
        Assert.True(result.Succeeded);
        Assert.Equal(42, result.Result!.Value.GetInt32());
    }
    [Fact] public async Task DuplicateIdsAreRejected()
    {
        var executor = new Executor([new Capability("echo", (v, _) => ValueTask.FromResult(v))]);
        await Assert.ThrowsAsync<ArgumentException>(() => executor.ExecuteAsync([S("a"), S("a")], new HashSet<string> { "echo" }));
    }
    [Fact] public async Task EmptyVerificationCannotPass() => Assert.False((await Verifier.VerifyAsync("test", [])).Passed);
    [Fact] public void InvalidScriptProducesError() => Assert.Contains(ScriptAnalysis.Analyze("int x = ;"), d => d.Severity == "Error");
    [Fact] public void PlanFingerprintIsStableForSamePlan()
    {
        var plan = new Plan([S("a")]);
        Assert.Equal(PlanCodec.Fingerprint(plan), PlanCodec.Fingerprint(plan));
    }
}
