using Xunit;
using Fieri.Core;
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
