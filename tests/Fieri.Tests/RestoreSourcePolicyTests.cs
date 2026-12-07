using System.Text.Json;
using Fieri.Core;
using Xunit;

// T-FIE-36: Process.Run allows `dotnet restore <target> --source <https url>` for one to eight distinct https sources
// with a host and no user info, query or fragment. Every other source form is refused, and a policy refuses the form
// unless it grants network access. Plan-execution check, not an OS boundary (R-SEC1). No test here starts a process
// or touches the network: the runner is a recording fake.
public sealed class RestoreSourcePolicyTests : IDisposable
{
    const string Feed = "https://feeds.example.com/v3/index.json";
    const string OtherFeed = "https://pkgs.example.org/nuget/v3/index.json";

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-restore-source-");

    public RestoreSourcePolicyTests() =>
        File.WriteAllText(Path.Combine(work.FullName, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    sealed class RecordingRunner : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(new ProcessRunResult(0, null, "ok"));
        }
    }

    static JsonElement Input(params string[] argv) => JsonSerializer.SerializeToElement(new { command = "dotnet", argv });

    static Plan PlanOf(params string[] argv) => new([new Step("restore", ProcessCapability.Name, Input(argv))]);

    RunPolicy Policy(bool network) => new([ProcessCapability.Name], [work.FullName], network);

    async Task<(ExecutionEvidence Evidence, RecordingRunner Runner)> Execute(Plan plan, RunPolicy? policy)
    {
        var runner = new RecordingRunner();
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, runner, work.FullName);
        var evidence = await new PlanExecutor(registry) { WorkTree = work.FullName }.ExecuteAsync(plan, null, null, policy);
        return (evidence, runner);
    }

    // Accepted by ProcessPolicy, by the preflight and by a network-granting policy.
    void AssertAccepted(params string[] argv)
    {
        var invocation = ProcessPolicy.Check(Input(argv), work.FullName);
        Assert.Equal(argv, invocation.Argv);
        Assert.Null(ProcessCapability.Preflight(PlanOf(argv), work.FullName));
    }

    // Refused by ProcessPolicy, by the preflight, and denied by a policy even when it grants network access.
    async Task AssertDenied(params string[] argv)
    {
        Assert.Throws<ArgumentException>(() => ProcessPolicy.Check(Input(argv), work.FullName));
        Assert.NotNull(ProcessCapability.Preflight(PlanOf(argv), work.FullName));
        var (evidence, runner) = await Execute(PlanOf(argv), Policy(network: true));
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.Empty(evidence.Steps);
        Assert.Empty(runner.Calls);
    }

    // AC1: one https source, and two distinct https sources as two --source pairs.
    [Fact]
    public void Restore_WithOneHttpsSource_IsAccepted() =>
        AssertAccepted("restore", "App.csproj", "--source", Feed);

    [Fact]
    public void Restore_WithTwoDistinctHttpsSources_IsAccepted() =>
        AssertAccepted("restore", "App.csproj", "--source", Feed, "--source", OtherFeed);

    [Fact]
    public void Restore_WithEightDistinctSources_IsAccepted() =>
        AssertAccepted(["restore", "App.csproj", .. Enumerable.Range(1, 8).SelectMany(n => new[] { "--source", $"https://feed{n}.example.com/v3/index.json" })]);

    // AC2: every other source form is refused, and the refusal is a denial.
    [Fact]
    public Task HttpSource_IsDenied() => AssertDenied("restore", "App.csproj", "--source", "http://feeds.example.com/v3/index.json");

    [Fact]
    public Task SourceWithUserInfo_IsDenied() => AssertDenied("restore", "App.csproj", "--source", "https://user:pass@host/v3/index.json");

    [Fact]
    public Task SourceWithQuery_IsDenied() => AssertDenied("restore", "App.csproj", "--source", "https://feeds.example.com/v3/index.json?token=x");

    [Fact]
    public Task SourceWithFragment_IsDenied() => AssertDenied("restore", "App.csproj", "--source", "https://feeds.example.com/v3/index.json#x");

    [Fact]
    public Task SourceWithNoHost_IsDenied() => AssertDenied("restore", "App.csproj", "--source", "https:///x");

    [Fact]
    public Task RepeatedIdenticalSource_IsDenied() => AssertDenied("restore", "App.csproj", "--source", Feed, "--source", Feed);

    [Fact]
    public Task NineSources_AreDenied() =>
        AssertDenied(["restore", "App.csproj", .. Enumerable.Range(1, 9).SelectMany(n => new[] { "--source", $"https://feed{n}.example.com/v3/index.json" })]);

    [Fact]
    public Task JoinedSourceForm_IsDenied() => AssertDenied("restore", "App.csproj", $"--source={Feed}");

    [Fact]
    public Task ShortSourceOption_IsDenied() => AssertDenied("restore", "App.csproj", "-s", Feed);

    [Fact]
    public Task SourceOnBuild_IsDenied() => AssertDenied("build", "App.csproj", "--source", Feed);

    [Fact]
    public Task SourceOnTest_IsDenied() => AssertDenied("test", "App.csproj", "--source", Feed);

    [Fact]
    public Task SourceWithoutUrl_IsDenied() => AssertDenied("restore", "App.csproj", "--source");

    [Fact]
    public void RestoreSourceViolation_NamesTheReason()
    {
        Assert.Contains("https", ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", "--source", "http://h/x"]));
        Assert.Contains("user info", ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", "--source", "https://user:pass@host/v3/index.json"]));
        Assert.Contains("query", ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", "--source", Feed + "?token=x"]));
        Assert.Contains("fragment", ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", "--source", Feed + "#x"]));
        Assert.Contains("more than once", ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", "--source", Feed, "--source", Feed]));
        Assert.Contains("joined form", ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", $"--source={Feed}"]));
        Assert.Contains("only on 'dotnet restore'", ProcessPolicy.RestoreSourceViolation(["build", "App.csproj", "--source", Feed]));
        Assert.Null(ProcessPolicy.RestoreSourceViolation(["restore", "App.csproj", "--source", Feed]));
    }

    // A refusal never echoes the source URL or argument: a credential or token it carried must not reach evidence.
    [Theory]
    [InlineData("s3cr3tPass", "restore", "App.csproj", "--source", "https://user:s3cr3tPass@feeds.example.com/v3/index.json")]
    [InlineData("tok3nValue", "restore", "App.csproj", "--source", "https://feeds.example.com/v3/index.json?token=tok3nValue")]
    [InlineData("fr4gValue", "restore", "App.csproj", "--source", "https://feeds.example.com/v3/index.json#fr4gValue")]
    [InlineData("tok3nValue", "restore", "App.csproj", "--source=https://user:tok3nValue@feeds.example.com/v3/index.json")]
    [InlineData("tok3nValue", "restore", "App.csproj", "-shttps://feeds.example.com/v3/index.json?token=tok3nValue")]
    [InlineData("tok3nValue", "restore", "App.csproj", "--sourcehttps://feeds.example.com/v3/index.json?token=tok3nValue")]
    [InlineData("s3cr3tPass", "restore", "App.csproj", "--source", "http://user:s3cr3tPass@feeds.example.com/v3/index.json")]
    [InlineData("s3cr3tPass", "restore", "App.csproj", "--source", "https://feeds.example.com/s3cr3tPass", "--source", "https://feeds.example.com/s3cr3tPass")]
    [InlineData("s3cr3tPass", "build", "App.csproj", "--source", "https://feeds.example.com/s3cr3tPass")]
    public async Task Refusal_DoesNotEchoTheSourceOrItsSecret(string secret, params string[] argv)
    {
        var direct = ProcessPolicy.RestoreSourceViolation(argv);
        Assert.NotNull(direct);
        Assert.DoesNotContain(secret, direct);

        var thrown = Assert.Throws<ArgumentException>(() => ProcessPolicy.Check(Input(argv), work.FullName));
        Assert.DoesNotContain(secret, thrown.Message);
        Assert.DoesNotContain(secret, ProcessCapability.Preflight(PlanOf(argv), work.FullName));

        var (evidence, runner) = await Execute(PlanOf(argv), Policy(network: true));
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.DoesNotContain(secret, evidence.Error);
        Assert.Empty(runner.Calls);
    }

    // AC3: the policy refuses a source unless it grants network access, and allows it when it does.
    [Fact]
    public async Task RestoreWithSource_WithoutNetwork_IsDenied_NamingNetworkAccess()
    {
        var plan = PlanOf("restore", "App.csproj", "--source", Feed);
        var refusal = Policy(network: false).Violation(plan.Steps[0], null, work.FullName);
        Assert.NotNull(refusal);
        Assert.Contains("network access", refusal);

        var (evidence, runner) = await Execute(plan, Policy(network: false));
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.Contains("network access", evidence.Error);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task RestoreWithSource_WithoutAnyPolicy_IsDenied_NamingNetworkAccess()
    {
        var (evidence, runner) = await Execute(PlanOf("restore", "App.csproj", "--source", Feed), null);
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.Contains("network access", evidence.Error);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task RestoreWithSource_WithNetwork_IsAllowed()
    {
        var plan = PlanOf("restore", "App.csproj", "--source", Feed);
        Assert.Null(Policy(network: true).Violation(plan.Steps[0], null, work.FullName));

        var (evidence, runner) = await Execute(plan, Policy(network: true));
        Assert.Equal(ExecutionStatus.Completed, evidence.Status);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(new[] { "restore", "App.csproj", "--source", Feed }, call.Argv);
    }

    // AC4: the existing forms keep working.
    [Fact]
    public async Task BuildAndTestWithNoRestore_AreStillAccepted()
    {
        AssertAccepted("build", "App.csproj", "--no-restore");
        AssertAccepted("test", "App.csproj", "--no-restore");
        foreach (var verb in new[] { "build", "test" })
        {
            var plan = PlanOf(verb, "App.csproj", "--no-restore");
            Assert.Null(Policy(network: false).Violation(plan.Steps[0], null, work.FullName));
            var (evidence, runner) = await Execute(plan, Policy(network: false));
            // Accepted means the step reached the runner; the fake returns no test counts, so a test step's result is not judged here.
            Assert.NotEqual(ExecutionStatus.PolicyDenied, evidence.Status);
            var call = Assert.Single(runner.Calls);
            Assert.Equal(new[] { verb, "App.csproj", "--no-restore" }, call.Argv);
        }
    }

    [Fact]
    public async Task RestoreWithoutSource_IsAcceptedAsBefore()
    {
        AssertAccepted("restore", "App.csproj");
        var plan = PlanOf("restore", "App.csproj");
        Assert.Null(Policy(network: false).Violation(plan.Steps[0], null, work.FullName));
        var (withPolicy, _) = await Execute(plan, Policy(network: false));
        Assert.Equal(ExecutionStatus.Completed, withPolicy.Status);
        var (withoutPolicy, runner) = await Execute(plan, null);
        Assert.Equal(ExecutionStatus.Completed, withoutPolicy.Status);
        Assert.Single(runner.Calls);
    }
}
