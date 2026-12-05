using System.Text.Json;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// REQ-3 / REQ-6 / T-FIE-07: Fieri runs its own restore, build and test as a Fieri plan through the typed
// Fieri.Process.Run capability. Every run here uses a temporary working directory, so the repository's
// docs/self-check-evidence.json is never touched, and no test runs examples/self-check.json for real
// (that would start the test suite inside itself).
public sealed class SelfCheckPlanTests : IDisposable
{
    const string FakeCommit = "0123456789abcdef0123456789abcdef01234567";
    const string EvidenceFile = "docs/self-check-evidence.json";

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string PlanText() => File.ReadAllText(Path.Combine(RepoRoot(), "examples", "self-check.json"));

    sealed class FakeRunner(Func<ProcessInvocation, ProcessRunResult> respond) : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(respond(invocation));
        }
    }

    static FakeRunner Passing() => new(i => i.IsTest ? new(0, new TestCounts(40, 40, 0, 0)) : new(0));

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-self-check-test-");

    public SelfCheckPlanTests()
    {
        // A minimal stand-in for the repository: solution file, the plan, and a git HEAD.
        File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");
        Directory.CreateDirectory(Path.Combine(work.FullName, "examples"));
        File.WriteAllText(Path.Combine(work.FullName, "examples", "self-check.json"), PlanText());
        Directory.CreateDirectory(Path.Combine(work.FullName, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(work.FullName, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(work.FullName, ".git", "refs", "heads", "main"), FakeCommit + "\n");
    }

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    async Task<(int Exit, string Out, string Err)> Run(IProcessRunner runner, string plan = "examples/self-check.json")
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["run", plan], stdout, stderr, work.FullName, runner);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    string WritePlan(object plan, string name = "plan.json")
    {
        File.WriteAllText(Path.Combine(work.FullName, name), JsonSerializer.Serialize(plan));
        return name;
    }

    static object ProcessStep(string id, params string[] argv) =>
        new { id, capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv } };

    JsonElement Manifest() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(work.FullName, EvidenceFile))).RootElement.Clone();

    static JsonElement StepNamed(JsonElement manifest, string name) =>
        Assert.Single(manifest.GetProperty("steps").EnumerateArray(), s => s.GetProperty("name").GetString() == name);

    // AC3: every step of examples/self-check.json is a typed Fieri.Process.Run step with an allowed dotnet
    // command and an argv array. Fails if any step carries a free-form shell/command-line string.
    [Fact]
    public void SelfCheckPlan_UsesOnlyTypedProcessStepsWithArgvArrays()
    {
        using var document = JsonDocument.Parse(PlanText());
        Assert.Equal(EvidenceFile, document.RootElement.GetProperty("evidence").GetString());
        var steps = document.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(["restore", "build", "test"], steps.Select(s => s.GetProperty("id").GetString()!).ToArray());
        foreach (var step in steps)
        {
            Assert.Equal(ProcessCapability.Name, step.GetProperty("capability").GetString());
            var arguments = step.GetProperty("arguments");
            Assert.Equal(JsonValueKind.Object, arguments.ValueKind);
            Assert.Equal(["argv", "command"], arguments.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
            var command = arguments.GetProperty("command").GetString()!;
            Assert.Contains(command, ProcessPolicy.Commands);
            var argv = arguments.GetProperty("argv");
            Assert.Equal(JsonValueKind.Array, argv.ValueKind);
            var items = argv.EnumerateArray().ToArray();
            Assert.All(items, item => Assert.Equal(JsonValueKind.String, item.ValueKind));
            // A free-form shell string shows up as whitespace or shell syntax inside one item.
            Assert.All(items, item => Assert.DoesNotMatch(@"[\s;&|<>`$()*?""'\\]", item.GetString()!));
            Assert.Contains(items[0].GetString()!, ProcessPolicy.Verbs);
            Assert.Equal("Fieri.slnx", items[1].GetString());
        }
        // The typed policy accepts the plan as it is in the repository.
        Assert.Null(ProcessCapability.Preflight(PlanCodec.Parse(PlanText()), RepoRoot()));
        // The plan runs the same commands as the required checks: dotnet build/test Fieri.slnx -c Release.
        Assert.Equal(["build", "Fieri.slnx", "-c", "Release"], steps[1].GetProperty("arguments").GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToArray());
        Assert.Equal(["test", "Fieri.slnx", "-c", "Release"], steps[2].GetProperty("arguments").GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToArray());
    }

    // AC3 (negative): free-form shell strings, other commands and non-array argv are denied before anything runs.
    public static TheoryData<string> ShellLikeArguments => new()
    {
        """{ "command": "dotnet build Fieri.slnx", "argv": ["build", "Fieri.slnx"] }""",
        """{ "command": "sh", "argv": ["-c", "dotnet build Fieri.slnx"] }""",
        """{ "command": "bash", "argv": ["build", "Fieri.slnx"] }""",
        """{ "command": "/usr/bin/dotnet", "argv": ["build", "Fieri.slnx"] }""",
        """{ "command": "dotnet", "argv": "build Fieri.slnx -c Release" }""",
        """{ "command": "dotnet", "argv": ["build Fieri.slnx -c Release"] }""",
        """{ "command": "dotnet", "argv": ["build", "Fieri.slnx; rm -rf /"] }""",
        """{ "command": "dotnet", "argv": ["build", "Fieri.slnx", "-p:Foo=bar"] }""",
        """{ "command": "dotnet", "argv": ["build", "Fieri.slnx", "--", "x"] }""",
        """{ "command": "dotnet", "argv": ["run", "Fieri.slnx"] }""",
        """{ "command": "dotnet", "argv": ["exec", "Fieri.slnx"] }""",
        """{ "command": "dotnet", "argv": ["build", "../Fieri.slnx"] }""",
        """{ "command": "dotnet", "argv": ["build", "/etc/Fieri.slnx"] }""",
        """{ "command": "dotnet", "argv": ["build", "missing.slnx"] }""",
        """{ "command": "dotnet", "argv": ["build", "Fieri.slnx", "-c", "Release;x"] }""",
        """{ "command": "dotnet", "argv": ["build", "Fieri.slnx", 1] }""",
        """{ "command": "dotnet", "argv": ["build", "Fieri.slnx"], "shell": "dotnet build" }""",
        """{ "commandLine": "dotnet build Fieri.slnx" }""",
    };

    [Theory]
    [MemberData(nameof(ShellLikeArguments))]
    public async Task ShellStringsAndDisallowedCommands_AreDeniedBeforeAnythingRuns(string arguments)
    {
        var plan = """{ "evidence": "docs/self-check-evidence.json", "steps": [ { "id": "first", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["restore", "Fieri.slnx"] } }, { "id": "bad", "capability": "Fieri.Process.Run", "arguments": """
            + arguments + " } ] }";
        File.WriteAllText(Path.Combine(work.FullName, "bad.json"), plan);
        var runner = Passing();
        var (exit, _, _) = await Run(runner, "bad.json");
        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
        var manifest = Manifest();
        Assert.False(manifest.GetProperty("succeeded").GetBoolean());
        Assert.Contains("bad", manifest.GetProperty("error").GetString());
        Assert.All(manifest.GetProperty("steps").EnumerateArray(), s => Assert.Equal(EvidenceManifest.NotRun, s.GetProperty("result").GetString()));
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("process")]
    [InlineData("dotnet test Fieri.slnx")]
    public async Task UnknownCapabilities_AreDenied(string capability)
    {
        var runner = Passing();
        var (exit, _, _) = await Run(runner, WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new object[] { new { id = "x", capability, arguments = new { command = "dotnet", argv = new[] { "build", "Fieri.slnx" } } } },
        }));
        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
        Assert.Equal(nameof(ExecutionStatus.UnknownCapability), Manifest().GetProperty("status").GetString());
    }

    // AC1/AC2 and success-path naming: exit 0, manifest with commit, planHash, capabilities[name, version], steps[name, result, exitCode, testCount].
    [Fact]
    public async Task SuccessfulRun_ExitsZero_AndNamesEveryStepInEvidence()
    {
        var runner = Passing();
        var (exit, stdout, stderr) = await Run(runner);
        Assert.True(exit == 0, stderr);

        Assert.Equal(
            [["restore", "Fieri.slnx"], ["build", "Fieri.slnx", "-c", "Release"], ["test", "Fieri.slnx", "-c", "Release"]],
            runner.Calls.Select(c => c.Argv.ToArray()).ToArray());
        Assert.All(runner.Calls, c => Assert.Equal("dotnet", c.Command));

        var manifest = Manifest();
        Assert.Equal(JsonDocument.Parse(stdout).RootElement.GetRawText(), manifest.GetRawText());
        Assert.Equal(FakeCommit, manifest.GetProperty("commit").GetString());
        Assert.Equal(PlanFingerprint.Compute(PlanCodec.Parse(PlanText())).ToLowerInvariant(), manifest.GetProperty("planHash").GetString());
        Assert.Matches("^[0-9a-f]{64}$", manifest.GetProperty("planHash").GetString());
        Assert.True(manifest.GetProperty("succeeded").GetBoolean());

        var capability = Assert.Single(manifest.GetProperty("capabilities").EnumerateArray());
        Assert.Equal(ProcessCapability.Name, capability.GetProperty("name").GetString());
        Assert.Equal(ProcessCapability.Version, capability.GetProperty("version").GetString());

        var steps = manifest.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(["restore", "build", "test"], steps.Select(s => s.GetProperty("name").GetString()!).ToArray());
        Assert.All(steps, s =>
        {
            Assert.Equal("passed", s.GetProperty("result").GetString());
            Assert.Equal(0, s.GetProperty("exitCode").GetInt32());
        });
        Assert.False(steps[0].TryGetProperty("testCount", out _));
        Assert.False(steps[1].TryGetProperty("testCount", out _));
        Assert.Equal(40, steps[2].GetProperty("testCount").GetInt32());
    }

    // Failure-path naming with a fake runner: build fails, the step is named, later steps are not run.
    [Fact]
    public async Task BuildFailure_NamesBuildStep_AndDoesNotRunTests()
    {
        var runner = new FakeRunner(i => new(i.Argv[0] == "build" ? 1 : 0));
        var (exit, _, stderr) = await Run(runner);
        Assert.Equal(1, exit);
        Assert.Contains("'build'", stderr);
        Assert.Equal(["restore", "build"], runner.Calls.Select(c => c.Argv[0]).ToArray());
        var manifest = Manifest();
        var build = StepNamed(manifest, "build");
        Assert.Equal("failed", build.GetProperty("result").GetString());
        Assert.Equal(1, build.GetProperty("exitCode").GetInt32());
        var test = StepNamed(manifest, "test");
        Assert.Equal(EvidenceManifest.NotRun, test.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, test.GetProperty("exitCode").ValueKind);
        Assert.True(test.TryGetProperty("testCount", out _));
    }

    [Theory]
    [InlineData(0)] // a zero exit code with failed tests is still a failure
    [InlineData(1)]
    public async Task FailedTestCounts_FailTheTestStep(int exitCode)
    {
        var runner = new FakeRunner(i => i.IsTest ? new(exitCode, new TestCounts(10, 8, 2, 0)) : new(0));
        var (exit, _, stderr) = await Run(runner);
        Assert.Equal(1, exit);
        Assert.Contains("2 of 10 tests failed", stderr);
        var test = StepNamed(Manifest(), "test");
        Assert.Equal("failed", test.GetProperty("result").GetString());
        Assert.Equal(exitCode, test.GetProperty("exitCode").GetInt32());
        Assert.Equal(10, test.GetProperty("testCount").GetInt32());
    }

    [Fact]
    public async Task MissingTestResults_AreAFailure()
    {
        var (exit, _, _) = await Run(new FakeRunner(_ => new(0)));
        Assert.Equal(1, exit);
        Assert.Equal("failed", StepNamed(Manifest(), "test").GetProperty("result").GetString());
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("/tmp/outside.json")]
    [InlineData("docs/evidence.txt")]
    public async Task EvidencePath_MustStayInsideTheWorkingDirectory(string evidence)
    {
        var runner = Passing();
        var (exit, _, _) = await Run(runner, WritePlan(new { evidence, steps = new[] { ProcessStep("restore", "restore", "Fieri.slnx") } }));
        Assert.Equal(1, exit);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void TrxCounters_AreParsed()
    {
        const string trx = """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary outcome="Failed"><Counters total="5" executed="4" passed="3" failed="1" error="0" timeout="0" aborted="0" /></ResultSummary>
            </TestRun>
            """;
        Assert.Equal(new TestCounts(5, 3, 1, 1), TrxCounts.Parse(trx));
        Assert.Equal(new TestCounts(10, 6, 2, 2), TrxCounts.Sum([TrxCounts.Parse(trx), TrxCounts.Parse(trx)]));
    }

    [Fact]
    public void GitCommit_ReadsDetachedHeadAndPackedRefs()
    {
        Assert.Equal(FakeCommit, GitCommit.TryRead(work.FullName));
        var git = Path.Combine(work.FullName, ".git");
        File.Delete(Path.Combine(git, "refs", "heads", "main"));
        File.WriteAllText(Path.Combine(git, "packed-refs"), "# pack-refs\n" + FakeCommit + " refs/heads/main\n");
        Assert.Equal(FakeCommit, GitCommit.TryRead(work.FullName));
        var detached = new string('a', 40);
        File.WriteAllText(Path.Combine(git, "HEAD"), detached + "\n");
        Assert.Equal(detached, GitCommit.TryRead(work.FullName));
    }

    // A TRX in the exact shape VSTest writes for tests/Fixtures/FailingTests (one passing, one failing test).
    // The production reader (TrxCounts) parses it. The *_Replayed tests use it as an extra, deterministic
    // check of the name and message path; the tests without the suffix run the fixture for real.
    const string FailingFixtureTrx = """
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="fails" testName="Fails" outcome="Failed">
              <Output><ErrorInfo>
                <Message>This fixture test fails on purpose.</Message>
                <StackTrace>   at Xunit.Assert.Fail(String message) in /_/src/xunit.assert/Asserts/FailAsserts.cs:line 37
           at FailingTests.FailingTest.Fails() in /src/tests/Fixtures/FailingTests/FailingTest.cs:line 16</StackTrace>
              </ErrorInfo></Output>
            </UnitTestResult>
            <UnitTestResult testId="passes" testName="Passes" outcome="Passed" />
          </Results>
          <TestDefinitions>
            <UnitTest id="fails" name="Fails"><TestMethod className="FailingTests.FailingTest, FailingTests" name="Fails" /></UnitTest>
            <UnitTest id="passes" name="Passes"><TestMethod className="FailingTests.FailingTest, FailingTests" name="Passes" /></UnitTest>
          </TestDefinitions>
          <ResultSummary outcome="Failed"><Counters total="2" executed="2" passed="1" failed="1" error="0" timeout="0" aborted="0" /></ResultSummary>
        </TestRun>
        """;

    static FakeRunner FailingFixtureRunner()
    {
        var failures = TrxCounts.ParseFailures(FailingFixtureTrx);
        return new FakeRunner(i => i.IsTest
            ? new ProcessRunResult(1, TrxCounts.Parse(FailingFixtureTrx), failures, "Failed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2\n")
            : new ProcessRunResult(0));
    }

    // Copies the planted failing fixture (tests/Fixtures/FailingTests, not in Fieri.slnx) to the temporary
    // directory and runs `dotnet test` on it through a Fieri plan and Fieri.Process.Run: for real with the
    // trusted process runner, or (replayed) with a fake runner that reports the VSTest-shaped TRX above.
    async Task<(int Exit, string Out, string Err)> RunFailingFixture(string stepId, bool real)
    {
        var fixture = Path.Combine(RepoRoot(), "tests", "Fixtures", "FailingTests");
        var target = Path.Combine(work.FullName, "fixture");
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(fixture).Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep(stepId, "test", "fixture/FailingTests.csproj", "-c", "Release") },
        });
        if (!real)
            return await Run(FailingFixtureRunner(), plan);
        var stdout = new StringWriter();
        var log = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var exit = await Program.RunAsync(["run", plan], stdout, log, work.FullName, new ProcessToolRunner(log), timeout.Token);
        return (exit, stdout.ToString(), log.ToString());
    }

    // AC4: a real `dotnet test` through Fieri.Process.Run on a fixture project whose tests fail names the
    // step and exits nonzero.
    [Fact]
    public Task FailingTest_NamesStep_AndExitsNonzero() => FailingTestNamesStep(real: true);

    // The same check with the VSTest-shaped TRX replayed by a fake runner (an extra, deterministic copy).
    [Fact]
    public Task FailingTest_NamesStep_AndExitsNonzero_Replayed() => FailingTestNamesStep(real: false);

    async Task FailingTestNamesStep(bool real)
    {
        const string failingStep = "fixture-tests";
        var (exit, _, log) = await RunFailingFixture(failingStep, real);

        Assert.True(exit != 0, log);
        Assert.NotEqual(130, exit);
        var manifest = Manifest();
        var step = StepNamed(manifest, failingStep);
        Assert.Equal("failed", step.GetProperty("result").GetString());
        Assert.NotEqual(0, step.GetProperty("exitCode").GetInt32());
        Assert.Equal(2, step.GetProperty("testCount").GetInt32());
        Assert.Equal(1, step.GetProperty("tests").GetProperty("failed").GetInt32());
        Assert.Contains("fieri: plan StepFailed: Step 'fixture-tests'", log);
    }

    // T-FIE-11 AC1/AC2/AC3/AC5: the self-check executor runs the planted failing fixture for real; the failed
    // test step's evidence names the failing test by its fully qualified name with a non-empty assertion message
    // capped at 200 characters, and the counts stay consistent with the list.
    [Fact]
    public Task FailingFixture_EvidenceNamesFailingTest_WithCappedMessage() => FailingFixtureNamesTest(real: true);

    // The same check with the VSTest-shaped TRX replayed by a fake runner (an extra, deterministic copy).
    [Fact]
    public Task FailingFixture_EvidenceNamesFailingTest_WithCappedMessage_Replayed() => FailingFixtureNamesTest(real: false);

    async Task FailingFixtureNamesTest(bool real)
    {
        const string failingStep = "fixture-tests";
        var (exit, _, log) = await RunFailingFixture(failingStep, real);
        Assert.True(exit != 0, log);
        Assert.NotEqual(130, exit);

        var step = StepNamed(Manifest(), failingStep);
        Assert.Equal("failed", step.GetProperty("result").GetString());
        var tests = step.GetProperty("tests");
        var failing = tests.GetProperty("failingTests").EnumerateArray().ToArray();
        var entry = Assert.Single(failing);
        Assert.Equal("FailingTests.FailingTest.Fails", entry.GetProperty("testName").GetString());
        var message = entry.GetProperty("message").GetString();
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Contains("This fixture test fails on purpose.", message);
        Assert.True(message!.Length <= 200, message);

        var (total, passed, failed) = (tests.GetProperty("total").GetInt32(), tests.GetProperty("passed").GetInt32(), tests.GetProperty("failed").GetInt32());
        Assert.Equal(2, total);
        Assert.Equal(1, passed);
        Assert.Equal(total, passed + failed);
        Assert.Equal(failed, failing.Length);
    }

    // T-FIE-11 AC4: a passing test step reports failed = 0 and an empty failingTests array.
    [Fact]
    public async Task PassingTestStep_HasNoFailingTests()
    {
        var (exit, _, stderr) = await Run(Passing());
        Assert.True(exit == 0, stderr);
        var tests = StepNamed(Manifest(), "test").GetProperty("tests");
        Assert.Equal(0, tests.GetProperty("failed").GetInt32());
        Assert.Equal(40, tests.GetProperty("total").GetInt32());
        Assert.Equal(40, tests.GetProperty("passed").GetInt32());
        Assert.Empty(tests.GetProperty("failingTests").EnumerateArray());
    }

    // T-FIE-11: failing tests reported by the runner reach the evidence; long messages are capped at 200 characters.
    [Fact]
    public async Task FailingTestsFromRunner_AreInEvidence_WithCappedMessages()
    {
        var longMessage = new string('x', 500);
        var runner = new FakeRunner(i => i.IsTest
            ? new(1, new TestCounts(3, 1, 2, 0), [new FailingTest("Ns.C.A", "short"), new FailingTest("Ns.C.B", longMessage)])
            : new(0));
        var (exit, _, _) = await Run(runner);
        Assert.Equal(1, exit);
        var tests = StepNamed(Manifest(), "test").GetProperty("tests");
        var failing = tests.GetProperty("failingTests").EnumerateArray().ToArray();
        Assert.Equal(["Ns.C.A", "Ns.C.B"], failing.Select(f => f.GetProperty("testName").GetString()!).ToArray());
        Assert.Equal("short", failing[0].GetProperty("message").GetString());
        Assert.Equal(200, failing[1].GetProperty("message").GetString()!.Length);
        Assert.Equal(tests.GetProperty("failed").GetInt32(), failing.Length);
    }

    // T-FIE-11: TRX parsing reads the fully qualified name from the test definition and caps the message.
    [Fact]
    public void TrxFailures_AreParsed()
    {
        var longMessage = new string('m', 300);
        var trx = $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="1" testName="Fails" outcome="Failed"><Output><ErrorInfo><Message>  Boom.  </Message><StackTrace>at X</StackTrace></ErrorInfo></Output></UnitTestResult>
                <UnitTestResult testId="2" testName="Passes" outcome="Passed" />
                <UnitTestResult testId="3" testName="Long" outcome="Error"><Output><ErrorInfo><Message>{longMessage}</Message></ErrorInfo></Output></UnitTestResult>
                <UnitTestResult testId="9" testName="Orphan.Name" outcome="Failed" />
              </Results>
              <TestDefinitions>
                <UnitTest id="1" name="Fails"><TestMethod className="My.Ns.Tests" name="Fails" /></UnitTest>
                <UnitTest id="2" name="Passes"><TestMethod className="My.Ns.Tests" name="Passes" /></UnitTest>
                <UnitTest id="3" name="Long"><TestMethod className="My.Ns.Other, My.Assembly" name="Long" /></UnitTest>
              </TestDefinitions>
              <ResultSummary outcome="Failed"><Counters total="4" executed="4" passed="1" failed="2" error="1" /></ResultSummary>
            </TestRun>
            """;
        var failures = TrxCounts.ParseFailures(trx);
        Assert.Equal(["My.Ns.Tests.Fails", "My.Ns.Other.Long", "Orphan.Name"], failures.Select(f => f.TestName).ToArray());
        Assert.Equal("Boom.", failures[0].Message);
        Assert.Equal(TrxCounts.MaxMessageLength, failures[1].Message.Length);
        Assert.Equal("", failures[2].Message);
        Assert.Equal(TrxCounts.Parse(trx).Failed, failures.Count);
    }
}
