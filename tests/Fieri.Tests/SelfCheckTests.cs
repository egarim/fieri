using System.Text.Json;
using System.Text.RegularExpressions;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// REQ-3 / REQ-6 / T-FIE-07: Fieri runs its own restore, build and test as a Fieri plan.
// No test here starts a real dotnet process: the dotnet.* capabilities run against a fake runner,
// in a temporary working directory, so the repository's docs/self-check.evidence.json is never touched.
public sealed class SelfCheckTests : IDisposable
{
    const string FakeCommit = "0123456789abcdef0123456789abcdef01234567";

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string PlanText() => File.ReadAllText(Path.Combine(RepoRoot(), "examples", "self-check.json"));

    sealed class FakeRunner(Func<DotnetInvocation, DotnetToolResult> respond) : IDotnetToolRunner
    {
        public List<DotnetInvocation> Calls { get; } = [];
        public Task<DotnetToolResult> RunAsync(DotnetInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(respond(invocation));
        }
    }

    static FakeRunner Passing() => new(i => i.Verb == "test" ? new(0, new TestCounts(40, 40, 0, 0)) : new(0));

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-self-check-test-");

    public SelfCheckTests()
    {
        // A minimal stand-in for the repository: solution file, the plan, and a git HEAD.
        File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");
        Directory.CreateDirectory(Path.Combine(work.FullName, "examples"));
        File.WriteAllText(Path.Combine(work.FullName, "examples", "self-check.json"), PlanText());
        Directory.CreateDirectory(Path.Combine(work.FullName, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(work.FullName, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(work.FullName, ".git", "refs", "heads", "main"), FakeCommit + "\n");
    }

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } }

    async Task<(int Exit, string Out, string Err)> Run(IDotnetToolRunner runner, string plan = "examples/self-check.json")
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["run", plan], stdout, stderr, work.FullName, runner);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    JsonElement Manifest() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(work.FullName, "docs", "self-check.evidence.json"))).RootElement.Clone();

    static JsonElement StepOf(JsonElement manifest, string capability) =>
        Assert.Single(manifest.GetProperty("steps").EnumerateArray(), s => s.GetProperty("capability").GetString() == capability);

    // AC1: the plan deserializes with exactly three typed dotnet.* steps.
    [Fact]
    public void SelfCheckPlanHasThreeTypedDotnetSteps()
    {
        var plan = PlanCodec.Parse(PlanText());
        Assert.Equal(["dotnet.restore", "dotnet.build", "dotnet.test"], plan.Steps.Select(s => s.Capability).ToArray());
        var registry = new CapabilityRegistry();
        DotnetCapabilities.Register(registry, Passing(), RepoRoot());
        foreach (var step in plan.Steps)
        {
            Assert.DoesNotContain(step.Capability, new[] { "shell", "process", "command" });
            Assert.Matches(new Regex("^dotnet\\.[a-z]+$"), step.Capability);
            Assert.Equal(JsonValueKind.Object, step.Arguments.ValueKind);
            Assert.NotNull(step.Inputs);
            Assert.NotNull(step.Outputs);
            var descriptor = registry.Describe(step.Capability)!;
            Assert.Equal(descriptor.InputSchema, ObjectSchema.Parse(step.Inputs!.Value));
            Assert.Equal(descriptor.OutputSchema, ObjectSchema.Parse(step.Outputs!.Value));
            Assert.NotEmpty(descriptor.InputSchema.Fields);
            Assert.NotEmpty(descriptor.OutputSchema.Fields);
            Assert.Equal(CapabilityEffect.Process, descriptor.Effect);
        }
        Assert.Contains(new SchemaField("testCounts", SchemaType.Object), registry.Describe("dotnet.test")!.OutputSchema.Fields);
    }

    // AC2 + AC3: a successful run exits 0 and writes the structured evidence manifest.
    [Fact]
    public async Task SuccessfulRunExitsZeroAndWritesEvidenceManifest()
    {
        var runner = Passing();
        var (exit, output, error) = await Run(runner);
        Assert.True(exit == 0, error);
        Assert.Equal(["restore", "build", "test"], runner.Calls.Select(c => c.Verb).ToArray());
        Assert.All(runner.Calls, c => Assert.Equal("Fieri.slnx", c.Solution));
        Assert.Equal(new[] { "", "Release", "Release" }, runner.Calls.Select(c => c.Configuration ?? "").ToArray());

        var manifest = Manifest();
        Assert.True(JsonElement.DeepEquals(manifest, JsonDocument.Parse(output).RootElement));
        Assert.Equal(FakeCommit, manifest.GetProperty("commit").GetString());
        var plan = PlanCodec.Parse(PlanText());
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), manifest.GetProperty("planHash").GetString());
        Assert.Equal(PlanFingerprint.Compute(plan).ToLowerInvariant(), manifest.GetProperty("planHash").GetString());
        Assert.True(manifest.GetProperty("succeeded").GetBoolean());
        foreach (var name in new[] { "dotnet.restore", "dotnet.build", "dotnet.test" })
        {
            var capability = Assert.Single(manifest.GetProperty("capabilities").EnumerateArray(), c => c.GetProperty("name").GetString() == name);
            Assert.False(string.IsNullOrEmpty(capability.GetProperty("version").GetString()));
        }
        var steps = manifest.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(3, steps.Length);
        Assert.All(steps, s =>
        {
            Assert.Equal("success", s.GetProperty("result").GetString());
            Assert.Equal(0, s.GetProperty("exitCode").GetInt32());
        });
        var counts = StepOf(manifest, "dotnet.test").GetProperty("testCounts");
        Assert.Equal(40, counts.GetProperty("total").GetInt32());
        Assert.Equal(40, counts.GetProperty("passed").GetInt32());
        Assert.Equal(0, counts.GetProperty("failed").GetInt32());
    }

    // AC4: a reported test failure makes the self-check exit nonzero and the diagnostic names dotnet.test.
    [Theory]
    [InlineData(1)] // dotnet test exits 1 when tests fail
    [InlineData(0)] // even if the exit code says 0, failed > 0 is a failure
    public async Task FailingTestsExitNonzeroAndNameDotnetTest(int testExitCode)
    {
        var runner = new FakeRunner(i => i.Verb == "test" ? new(testExitCode, new TestCounts(40, 38, 2, 0)) : new(0));
        var (exit, _, error) = await Run(runner);
        Assert.NotEqual(0, exit);
        Assert.Contains("dotnet.test", error);
        Assert.Contains("2 of 40 tests failed", error);

        var manifest = Manifest();
        Assert.False(manifest.GetProperty("succeeded").GetBoolean());
        Assert.Contains("dotnet.test", manifest.GetProperty("error").GetString());
        var test = StepOf(manifest, "dotnet.test");
        Assert.Equal("failure", test.GetProperty("result").GetString());
        Assert.Equal(testExitCode, test.GetProperty("exitCode").GetInt32());
        Assert.Equal(2, test.GetProperty("testCounts").GetProperty("failed").GetInt32());
        Assert.Equal("success", StepOf(manifest, "dotnet.build").GetProperty("result").GetString());
    }

    [Fact]
    public async Task MissingTestResultsAreAFailure()
    {
        var (exit, _, error) = await Run(new FakeRunner(_ => new(0)));
        Assert.NotEqual(0, exit);
        Assert.Contains("dotnet.test", error);
    }

    [Fact]
    public async Task BuildFailureStopsBeforeTestsAndNamesDotnetBuild()
    {
        var runner = new FakeRunner(i => i.Verb == "build" ? new(1) : new(0, new TestCounts(1, 1, 0, 0)));
        var (exit, _, error) = await Run(runner);
        Assert.NotEqual(0, exit);
        Assert.Contains("dotnet.build", error);
        Assert.DoesNotContain(runner.Calls, c => c.Verb == "test");
        Assert.Equal(2, Manifest().GetProperty("steps").GetArrayLength());
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("process")]
    [InlineData("command")]
    [InlineData("dotnet test Fieri.slnx")]
    public async Task OpaqueOrShellCapabilitiesAreDeniedBeforeAnythingRuns(string capability)
    {
        var plan = PlanText().Replace("\"dotnet.restore\"", JsonSerializer.Serialize(capability));
        File.WriteAllText(Path.Combine(work.FullName, "examples", "bad.json"), plan);
        var runner = Passing();
        var (exit, _, error) = await Run(runner, "examples/bad.json");
        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
        Assert.Contains("UnknownCapability", error);
    }

    [Theory]
    [InlineData("../Fieri.slnx")]
    [InlineData("/etc/Fieri.slnx")]
    [InlineData("Fieri.slnx -p:Foo=bar")]
    [InlineData("missing.slnx")]
    public async Task SolutionMustBeAnExistingRelativePath(string solution)
    {
        var plan = PlanText().Replace("{ \"solution\": \"Fieri.slnx\" }", "{ \"solution\": " + JsonSerializer.Serialize(solution) + " }");
        Assert.NotEqual(PlanText(), plan);
        File.WriteAllText(Path.Combine(work.FullName, "examples", "bad.json"), plan);
        var runner = Passing();
        var (exit, _, _) = await Run(runner, "examples/bad.json");
        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task DeclaredSchemaThatDoesNotMatchTheCapabilityIsRejected()
    {
        var plan = PlanText().Replace("\"outputs\": { \"result\": \"string\", \"exitCode\": \"number\", \"testCounts\": \"object\" }",
            "\"outputs\": { \"result\": \"string\", \"exitCode\": \"number\" }");
        Assert.NotEqual(PlanText(), plan);
        File.WriteAllText(Path.Combine(work.FullName, "examples", "bad.json"), plan);
        var runner = Passing();
        var (exit, _, error) = await Run(runner, "examples/bad.json");
        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
        Assert.Contains("InvalidPlan", error);
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("/tmp/outside.json")]
    [InlineData("docs/evidence.txt")]
    public async Task EvidencePathMustStayInsideTheWorkingDirectory(string evidence)
    {
        var plan = PlanText().Replace("\"docs/self-check.evidence.json\"", JsonSerializer.Serialize(evidence));
        File.WriteAllText(Path.Combine(work.FullName, "examples", "bad.json"), plan);
        var runner = Passing();
        var (exit, _, _) = await Run(runner, "examples/bad.json");
        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void DotnetArgumentListsAreFixed()
    {
        var root = work.FullName;
        Assert.Equal(["restore", "Fieri.slnx", "--disable-build-servers"],
            DotnetCapabilities.Arguments(new("restore", "Fieri.slnx", null, root)));
        Assert.Equal(["build", "Fieri.slnx", "-c", "Release", "--no-restore", "--disable-build-servers", "-nologo"],
            DotnetCapabilities.Arguments(new("build", "Fieri.slnx", "Release", root)));
        Assert.Equal(["test", "Fieri.slnx", "-c", "Release", "--no-build", "--logger", "trx", "--results-directory", "r"],
            DotnetCapabilities.Arguments(new("test", "Fieri.slnx", "Release", root), "r"));
        Assert.Throws<ArgumentException>(() => DotnetCapabilities.Arguments(new("exec", "Fieri.slnx", null, root)));
    }

    [Fact]
    public void TrxCountersAreParsed()
    {
        const string trx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Failed">
                <Counters total="10" executed="9" passed="6" failed="2" error="1" timeout="0" aborted="0" notExecuted="1" />
              </ResultSummary>
            </TestRun>
            """;
        Assert.Equal(new TestCounts(10, 6, 3, 1), TrxCounts.Parse(trx));
        Assert.Throws<FormatException>(() => TrxCounts.Parse("<TestRun />"));
    }

    [Fact]
    public void GitCommitReadsDetachedHeadAndPackedRefs()
    {
        var git = Path.Combine(work.FullName, ".git");
        Assert.Equal(FakeCommit, GitCommit.TryRead(Path.Combine(work.FullName, "examples")));

        const string packed = "fedcba9876543210fedcba9876543210fedcba98";
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/feature/x\n");
        File.WriteAllText(Path.Combine(git, "packed-refs"), $"# pack-refs with: peeled\n{packed} refs/heads/feature/x\n");
        Assert.Equal(packed, GitCommit.TryRead(work.FullName));

        File.WriteAllText(Path.Combine(git, "HEAD"), packed + "\n");
        Assert.Equal(packed, GitCommit.TryRead(work.FullName));

        File.WriteAllText(Path.Combine(git, "HEAD"), "not a sha\n");
        Assert.Null(GitCommit.TryRead(work.FullName));
    }

    [Fact]
    public void FingerprintCoversDeclaredSchemasButNotOlderPlans()
    {
        var args = JsonDocument.Parse("{}").RootElement;
        var plain = new Plan([new Step("a", "x", args)]);
        var typed = new Plan([new Step("a", "x", args, JsonDocument.Parse("{\"s\":\"string\"}").RootElement)]);
        Assert.Equal(PlanFingerprint.Compute(plain), PlanFingerprint.Compute(new Plan([new Step("a", "x", args)])));
        Assert.NotEqual(PlanFingerprint.Compute(plain), PlanFingerprint.Compute(typed));
    }
}
