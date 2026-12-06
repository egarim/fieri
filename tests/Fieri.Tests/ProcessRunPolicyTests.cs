using System.Text.Json;
using Fieri.Core;
using Xunit;

// T-FIE-29: Process.Run allows `npm test`, `node --test <files>` and `python3 -m unittest <modules>`, only in a work
// tree the policy lists in "trustedRepositories". Each request becomes an executable plus an argument array (no
// shell), and anything else is refused with a stable code before any process starts. Plan-execution check, not an
// OS boundary (R-SEC1).
public sealed class ProcessRunPolicyTests : IDisposable
{
    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-process-run-policy-");

    public ProcessRunPolicyTests()
    {
        Directory.CreateDirectory(Path.Combine(work.FullName, "tests"));
        File.WriteAllText(Path.Combine(work.FullName, "tests", "a.test.js"), "");
        File.WriteAllText(Path.Combine(work.FullName, "tests", "b.test.js"), "");
        File.WriteAllText(Path.Combine(work.FullName, "package.json"), """{"scripts":{"test":"node --test"}}""");
    }

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    string Root => ProcessPolicy.ResolveLinks(work.FullName);

    sealed class RecordingRunner : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            var output = invocation.Command == TestRunnerPolicy.Python
                ? "test_a (tests.test_sample.Cases.test_a) ... ok\nRan 1 test in 0.001s\n\nOK"
                : "ok 1 - a test\n1..1";
            return Task.FromResult(new ProcessRunResult(0, null, output));
        }
    }

    RunPolicy Policy(params string[] trusted) =>
        new([ProcessCapability.Name], [work.FullName], false) { TrustedRepositories = trusted };

    static JsonElement Input(string command, params string[] argv) => JsonSerializer.SerializeToElement(new { command, argv });

    static Plan PlanOf(string command, params string[] argv) =>
        new([new Step("run", ProcessCapability.Name, Input(command, argv))]);

    async Task<(ExecutionEvidence Evidence, RecordingRunner Dotnet, RecordingRunner Tests)> Execute(Plan plan, RunPolicy? policy)
    {
        var dotnet = new RecordingRunner();
        var tests = new RecordingRunner();
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, dotnet, work.FullName, policy?.TrustedRepositories, tests);
        var evidence = await new PlanExecutor(registry) { WorkTree = work.FullName }.ExecuteAsync(plan, null, null, policy);
        return (evidence, dotnet, tests);
    }

    // AC1: a policy whose trusted list does not contain the work tree refuses `npm test`, naming the repository.
    [Fact]
    public async Task NpmTest_InUntrustedRepository_IsRefused_NamingIt_AndNothingStarts()
    {
        var other = Directory.CreateTempSubdirectory("fieri-other-repo-");
        try
        {
            var policy = Policy(other.FullName);
            var check = TestRunnerPolicy.Evaluate(Input("npm", "test"), work.FullName, policy);
            Assert.False(check.Allowed);
            Assert.Equal(TestRunnerRefusalCode.UntrustedRepository, check.Refusal!.Code);
            Assert.Equal("untrusted-repository", check.Refusal.CodeText);
            Assert.Contains(Root, check.Refusal.Reason);
            Assert.Contains("not trusted", check.Refusal.Reason);
            Assert.Empty(check.Arguments);

            var (evidence, dotnet, tests) = await Execute(PlanOf("npm", "test"), policy);
            Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
            Assert.Contains(Root, evidence.Error);
            Assert.Contains("[untrusted-repository]", evidence.Error);
            Assert.Empty(evidence.Steps);
            Assert.Empty(dotnet.Calls);
            Assert.Empty(tests.Calls);
        }
        finally { other.Delete(recursive: true); }
    }

    // AC1: the trusted list is empty by default; a policy file without it trusts nothing.
    [Fact]
    public async Task PolicyFileWithoutTrustedRepositories_TrustsNothing()
    {
        var policy = RunPolicy.Parse("""{"allowedCapabilities":["Fieri.Process.Run"],"writeRoots":["."],"network":false}""", work.FullName);
        Assert.Empty(policy.TrustedRepositories);
        var (evidence, dotnet, tests) = await Execute(PlanOf("npm", "test"), policy);
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.Contains("[untrusted-repository]", evidence.Error);
        Assert.Empty(dotnet.Calls);
        Assert.Empty(tests.Calls);
    }

    // Without any policy the test runners are refused too: trust only comes from the owner's policy.
    [Fact]
    public async Task WithoutPolicy_TestRunnersAreRefused()
    {
        var (evidence, dotnet, tests) = await Execute(PlanOf("node", "--test", "tests/a.test.js"), null);
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.Contains("[untrusted-repository]", evidence.Error);
        Assert.Empty(dotnet.Calls);
        Assert.Empty(tests.Calls);
    }

    [Fact]
    public void PolicyFile_ReadsTrustedRepositories_RelativeToItsFolder()
    {
        var policy = RunPolicy.Parse("""{"allowedCapabilities":["Fieri.Process.Run"],"writeRoots":["."],"network":false,"trustedRepositories":["."]}""", work.FullName);
        Assert.Equal([Path.TrimEndingDirectorySeparator(Path.GetFullPath(work.FullName))], policy.TrustedRepositories);
        Assert.True(TestRunnerPolicy.Evaluate(Input("npm", "test"), work.FullName, policy).Allowed);
        Assert.Throws<ArgumentException>(() => RunPolicy.Parse("""{"allowedCapabilities":[],"writeRoots":[],"network":false,"trustedRepositories":"."}""", work.FullName));
    }

    // A subdirectory of a trusted root is not itself trusted.
    [Fact]
    public void SubdirectoryOfTrustedRoot_IsNotTrusted()
    {
        var check = TestRunnerPolicy.Evaluate(Input("npm", "test"), Path.Combine(work.FullName, "tests"), Policy(work.FullName));
        Assert.Equal(TestRunnerRefusalCode.UntrustedRepository, check.Refusal?.Code);
    }

    // AC2: with the work tree trusted, each form resolves to an executable plus an argument array, and no shell is named.
    public static TheoryData<string, string[]> AllowedForms => new()
    {
        { "npm", new[] { "test" } },
        { "node", new[] { "--test", "tests/a.test.js", "tests/b.test.js" } },
        { "python3", new[] { "-m", "unittest", "tests.test_sample" } },
    };

    [Theory]
    [MemberData(nameof(AllowedForms))]
    public async Task TrustedForms_ResolveToArgumentArray_WithNoShell(string command, string[] argv)
    {
        var check = TestRunnerPolicy.Evaluate(Input(command, argv), work.FullName, Policy(work.FullName));
        Assert.True(check.Allowed, check.Refusal?.ToString());
        Assert.Null(check.Refusal);
        Assert.Equal(command, check.Executable);
        Assert.Equal(argv, check.Arguments.ToArray());
        Assert.Equal(Root, Path.TrimEndingDirectorySeparator(check.Invocation!.WorkingDirectory));

        var start = TestRunnerProcess.CreateStartInfo(check.Invocation);
        Assert.False(start.UseShellExecute);
        Assert.Equal(command, start.FileName);
        Assert.DoesNotContain(start.FileName, TestRunnerPolicy.Shells);
        Assert.Equal("", start.Arguments);
        foreach (var argument in argv) Assert.Contains(argument, start.ArgumentList);
        Assert.All(start.ArgumentList, a => Assert.DoesNotContain(a, TestRunnerPolicy.Shells));
        Assert.DoesNotContain("-c", start.ArgumentList);
        Assert.DoesNotContain("-e", start.ArgumentList);

        // Through the executor the test runner receives exactly this array; the dotnet runner is not used.
        var (evidence, dotnet, tests) = await Execute(PlanOf(command, argv), Policy(work.FullName));
        Assert.Equal(ExecutionStatus.Completed, evidence.Status);
        Assert.Empty(dotnet.Calls);
        var call = Assert.Single(tests.Calls);
        Assert.Equal(command, call.Command);
        Assert.Equal(argv, call.Argv.ToArray());
    }

    // AC3: everything outside the three forms is refused with a stable code, and no process starts.
    public static TheoryData<string, string[], string> RefusedRequests => new()
    {
        { "sh", new[] { "-c", "npm test" }, "shell-not-allowed" },
        { "bash", new[] { "-c", "node --test tests/a.test.js" }, "shell-not-allowed" },
        { "node", new[] { "-e", "require('child_process').execSync('id')" }, "inline-code" },
        { "node", new[] { "--test", "-e", "1" }, "inline-code" },
        { "node", new[] { "--test", "--eval=1", "tests/a.test.js" }, "inline-code" },
        { "node", new[] { "--test", "--require", "tests/a.test.js" }, "inline-code" },
        { "python3", new[] { "-c", "import os; os.system('id')" }, "inline-code" },
        { "npm", new[] { "run", "build" }, "npm-command-not-allowed" },
        { "npm", new[] { "install" }, "npm-command-not-allowed" },
        { "npm", new[] { "test", "--", "--grep", "x" }, "argument-not-allowed" },
        { "node", new[] { "--test", "../outside.js" }, "path-outside-work-tree" },
        { "node", new[] { "--test", "/etc/x.test.js" }, "absolute-path" },
        { "python3", new[] { "-m", "unittest", "../../x" }, "path-outside-work-tree" },
        { "python3", new[] { "-m", "pip", "install", "x" }, "argument-not-allowed" },
        { "node", new[] { "--test", "tests/a.test.js;rm" }, "shell-metacharacter" },
        { "node", new[] { "--test", "tests/a.test.js&&rm" }, "shell-metacharacter" },
        { "python3", new[] { "-m", "unittest", "tests.test_sample;id" }, "shell-metacharacter" },
        { "python3", new[] { "-m", "unittest", "tests.test_sample&&id" }, "shell-metacharacter" },
        { "node", new[] { "--test", "tests/missing.test.js" }, "test-file-not-found" },
        { "node", new[] { "--test" }, "missing-arguments" },
        { "/usr/bin/node", new[] { "--test", "tests/a.test.js" }, "command-not-allowed" },
        { "python", new[] { "-m", "unittest", "tests.test_sample" }, "command-not-allowed" },
    };

    [Theory]
    [MemberData(nameof(RefusedRequests))]
    public async Task DisallowedRequests_AreRefused_WithStableCode_AndNothingStarts(string command, string[] argv, string code)
    {
        var check = TestRunnerPolicy.Evaluate(Input(command, argv), work.FullName, Policy(work.FullName));
        Assert.False(check.Allowed);
        Assert.Null(check.Invocation);
        Assert.Equal(code, check.Refusal!.CodeText);
        Assert.False(string.IsNullOrWhiteSpace(check.Refusal.Reason));

        var (evidence, dotnet, tests) = await Execute(PlanOf(command, argv), Policy(work.FullName));
        Assert.Equal(ExecutionStatus.PolicyDenied, evidence.Status);
        Assert.Contains($"[{code}]", evidence.Error);
        Assert.Empty(evidence.Steps);
        Assert.Empty(dotnet.Calls);
        Assert.Empty(tests.Calls);

        // The capability handler refuses on its own too, before its runner is called.
        var direct = new RecordingRunner();
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, direct, work.FullName, [work.FullName], direct);
        Assert.True(registry.TryGet(ProcessCapability.Name, out var capability));
        var thrown = await Assert.ThrowsAsync<ArgumentException>(async () => await capability.Handler(Input(command, argv), CancellationToken.None));
        Assert.Contains($"[{code}]", thrown.Message);
        Assert.Empty(direct.Calls);
    }

    // The refusal codes are part of the evidence contract; their text never changes.
    [Fact]
    public void RefusalCodes_AreStable()
    {
        var expected = new Dictionary<TestRunnerRefusalCode, string>
        {
            [TestRunnerRefusalCode.InvalidInput] = "invalid-input",
            [TestRunnerRefusalCode.ShellNotAllowed] = "shell-not-allowed",
            [TestRunnerRefusalCode.CommandNotAllowed] = "command-not-allowed",
            [TestRunnerRefusalCode.UntrustedRepository] = "untrusted-repository",
            [TestRunnerRefusalCode.InlineCode] = "inline-code",
            [TestRunnerRefusalCode.NpmCommandNotAllowed] = "npm-command-not-allowed",
            [TestRunnerRefusalCode.ArgumentNotAllowed] = "argument-not-allowed",
            [TestRunnerRefusalCode.ControlCharacter] = "control-character",
            [TestRunnerRefusalCode.ShellMetacharacter] = "shell-metacharacter",
            [TestRunnerRefusalCode.AbsolutePath] = "absolute-path",
            [TestRunnerRefusalCode.PathOutsideWorkTree] = "path-outside-work-tree",
            [TestRunnerRefusalCode.InvalidTestFile] = "invalid-test-file",
            [TestRunnerRefusalCode.TestFileNotFound] = "test-file-not-found",
            [TestRunnerRefusalCode.InvalidModuleName] = "invalid-module-name",
            [TestRunnerRefusalCode.MissingArguments] = "missing-arguments",
        };
        Assert.Equal(Enum.GetValues<TestRunnerRefusalCode>().Length, expected.Count);
        foreach (var (code, text) in expected) Assert.Equal(text, TestRunnerRefusal.CodeName(code));
    }

    // A symbolic link inside the work tree that points outside it is refused as a test file.
    [Fact]
    public void TestFileLinkOutsideWorkTree_IsRefused()
    {
        var outside = Directory.CreateTempSubdirectory("fieri-outside-");
        try
        {
            File.WriteAllText(Path.Combine(outside.FullName, "x.test.js"), "");
            File.CreateSymbolicLink(Path.Combine(work.FullName, "tests", "link.test.js"), Path.Combine(outside.FullName, "x.test.js"));
            var check = TestRunnerPolicy.Evaluate(Input("node", "--test", "tests/link.test.js"), work.FullName, Policy(work.FullName));
            Assert.Equal(TestRunnerRefusalCode.PathOutsideWorkTree, check.Refusal?.Code);
        }
        finally { outside.Delete(recursive: true); }
    }

    // `npm test` has argv ["test"], but it is not a dotnet test step: the T-FIE-24 filter rules do not apply to it.
    [Fact]
    public async Task NpmTest_IsNotTreatedAsDotnetTestFilterStep()
    {
        var policy = new RunPolicy([ProcessCapability.Name], [work.FullName], false, TrustedRepository: true, AllowTestFilter: true)
        {
            TrustedRepositories = [work.FullName],
        };
        var (evidence, _, tests) = await Execute(PlanOf("npm", "test"), policy);
        Assert.Equal(ExecutionStatus.Completed, evidence.Status);
        Assert.Single(tests.Calls);
    }

    // The CLI-style preflight refuses test runners as before unless a trusted list is passed.
    [Fact]
    public void Preflight_WithoutTrustedList_KeepsOnlyDotnet()
    {
        var plan = PlanOf("npm", "test");
        Assert.NotNull(ProcessCapability.Preflight(plan, work.FullName));
        Assert.Null(ProcessCapability.Preflight(plan, work.FullName, [work.FullName]));
        Assert.Contains("[untrusted-repository]", ProcessCapability.Preflight(plan, work.FullName, []));
    }
}
