using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-20: a failed Fieri.Process.Run step names the real error. The captured output is planted
// text given to a fake process runner (no nested dotnet test runs here), and the evidence is read
// from the manifest the CLI writes, exactly as a user of `fieri run` would read it.
public sealed class FailureEvidenceTests : IDisposable
{
    const string EvidenceFile = "evidence.json";

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-failure-evidence-test-");

    public FailureEvidenceTests()
    {
        // The allow-list requires the project or solution passed to dotnet to exist.
        File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");
    }

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    sealed class FakeRunner(ProcessRunResult result) : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) => Task.FromResult(result);
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    // Runs a one-step plan `dotnet <verb> Fieri.slnx` whose process returns the planted result, and returns its step evidence.
    async Task<(int Exit, JsonObject Step)> RunStep(string verb, ProcessRunResult planted)
    {
        var plan = new
        {
            evidence = EvidenceFile,
            steps = new[] { new { id = verb, capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv = new[] { verb, "Fieri.slnx", "-c", "Release" } } } },
        };
        File.WriteAllText(Path.Combine(work.FullName, "plan.json"), JsonSerializer.Serialize(plan));
        var exit = await Program.RunAsync(["run", "plan.json"], new StringWriter(), new StringWriter(), work.FullName, new FakeRunner(planted));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(work.FullName, EvidenceFile)))!;
        return (exit, Assert.Single(manifest["steps"]!.AsArray())!.AsObject());
    }

    static string FailedTest(string name, string file, int line) => $"""
          Failed {name} [3 ms]
          Error Message:
           Assert.Equal() Failure: Values differ
        Expected: 1
        Actual:   2
          Stack Trace:
             at {name}() in {file}:line {line}
             at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)
        """;

    static JsonArray FailingTestsOf(JsonObject step) => step["failureDetail"]!["failingTests"]!.AsArray();

    // AC1: one failing test; the evidence names it in full with the file:line of its stack frame.
    [Fact]
    public async Task DotnetTestFailureNamesTheTest()
    {
        var output = string.Join('\n',
            "  Determining projects to restore...",
            "  Fieri.Tests -> /repo/tests/Fieri.Tests/bin/Release/net10.0/Fieri.Tests.dll",
            "[xUnit.net 00:00:00.50]     Fieri.Tests.Sample.Fails [FAIL]",
            FailedTest("Fieri.Tests.Sample.Fails", "tests/Fieri.Tests/Sample.cs", 14),
            "",
            "Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 3 ms - Fieri.Tests.dll (net10.0)");

        var (exit, step) = await RunStep("test", new ProcessRunResult(1, new TestCounts(1, 0, 1, 0), output));

        Assert.NotEqual(0, exit);
        Assert.Equal("failed", step["result"]!.GetValue<string>());
        var test = Assert.Single(FailingTestsOf(step))!.AsObject();
        Assert.Equal("Fieri.Tests.Sample.Fails", test["name"]!.GetValue<string>());
        Assert.Equal("tests/Fieri.Tests/Sample.cs", test["file"]!.GetValue<string>());
        Assert.Equal(14, test["line"]!.GetValue<int>());
        var text = step.ToJsonString();
        Assert.Contains("Fieri.Tests.Sample.Fails", text);
        Assert.Equal("tests/Fieri.Tests/Sample.cs:14", $"{test["file"]}:{test["line"]}");
        // The existing error text is kept as it was.
        Assert.Equal("1 of 1 tests failed; 'dotnet test' exited with code 1", step["error"]!.GetValue<string>());
    }

    // AC2: 3 failing tests among 27; exactly those 3 names with their assertion lines, and no passing test name.
    [Fact]
    public async Task DotnetTestFailureListsEveryFailingTest()
    {
        var root = work.FullName;
        string Abs(string relative) => Path.Combine(root, relative);
        var lines = new List<string> { "Starting test execution, please wait...", "A total of 1 test files matched the specified pattern." };
        var passing = Enumerable.Range(1, 24).Select(i => $"Fieri.Tests.Passing.Case{i:00}").ToArray();
        // Detailed verbosity also prints passing tests; none of them may reach the failure detail.
        foreach (var name in passing.Take(12)) lines.Add($"  Passed {name} [1 ms]");
        lines.Add(FailedTest("Fieri.Tests.Plans.RejectsCycle", Abs("tests/Fieri.Tests/Plans.cs"), 31));
        foreach (var name in passing.Skip(12).Take(6)) lines.Add($"  Passed {name} [1 ms]");
        // A failing test whose assertion is in a helper: the test's own frame is still the one reported.
        lines.Add("""
              Failed Fieri.Tests.Store.SignsReview(kind: "ed25519") [5 ms]
              Error Message:
               Assert.True() Failure
              Stack Trace:
                 at Fieri.Tests.Store.Check(Boolean value) in /elsewhere/Helpers.cs:line 7
            """ + $"\n         at Fieri.Tests.Store.SignsReview(String kind) in {Abs("tests/Fieri.Tests/Store.cs")}:line 88");
        lines.Add(FailedTest("Fieri.Tests.Cli.PrintsUsage", "tests/Fieri.Tests/Cli.cs", 205));
        foreach (var name in passing.Skip(18)) lines.Add($"  Passed {name} [1 ms]");
        lines.Add("");
        lines.Add("Failed!  - Failed:     3, Passed:    24, Skipped:     0, Total:    27, Duration: 1 s - Fieri.Tests.dll (net10.0)");
        var output = string.Join('\n', lines);

        var (exit, step) = await RunStep("test", new ProcessRunResult(1, new TestCounts(27, 24, 3, 0), output));

        Assert.NotEqual(0, exit);
        var failing = FailingTestsOf(step).Select(t => t!.AsObject())
            .Select(t => (t["name"]!.GetValue<string>(), t["file"]!.GetValue<string>(), t["line"]!.GetValue<int>())).ToArray();
        Assert.Equal(new[]
        {
            ("Fieri.Tests.Plans.RejectsCycle", "tests/Fieri.Tests/Plans.cs", 31),
            ("Fieri.Tests.Store.SignsReview(kind: \"ed25519\")", "tests/Fieri.Tests/Store.cs", 88),
            ("Fieri.Tests.Cli.PrintsUsage", "tests/Fieri.Tests/Cli.cs", 205),
        }, failing);
        var detail = step["failureDetail"]!.ToJsonString();
        foreach (var name in passing) Assert.DoesNotContain(name, detail);
        Assert.Equal("3 of 27 tests failed; 'dotnet test' exited with code 1", step["error"]!.GetValue<string>());
    }

    // AC3: the first compiler error only: file, line, code and message.
    [Fact]
    public async Task DotnetBuildFailureReportsFirstError()
    {
        var output = string.Join('\n',
            "  Determining projects to restore...",
            "  All projects are up-to-date for restore.",
            "src/Fieri.Core/Plans.cs(42,9): error CS0103: The name x does not exist [/repo/src/Fieri.Core/Fieri.Core.csproj]",
            "src/Fieri.Core/Plans.cs(57,13): error CS0029: Cannot implicitly convert type 'string' to 'int' [/repo/src/Fieri.Core/Fieri.Core.csproj]",
            "",
            "Build FAILED.",
            "    0 Warning(s)",
            "    2 Error(s)");

        var (exit, step) = await RunStep("build", new ProcessRunResult(1, null, output));

        Assert.NotEqual(0, exit);
        var error = step["failureDetail"]!["compilerError"]!.AsObject();
        Assert.Equal("src/Fieri.Core/Plans.cs", error["file"]!.GetValue<string>());
        Assert.Equal(42, error["line"]!.GetValue<int>());
        Assert.Equal(9, error["column"]!.GetValue<int>());
        Assert.Equal("CS0103", error["code"]!.GetValue<string>());
        Assert.Equal("The name x does not exist", error["message"]!.GetValue<string>());
        Assert.DoesNotContain("CS0029", step["failureDetail"]!.ToJsonString());
        Assert.Null(step["failureDetail"]!["failingTests"]);
        // Existing T-FIE-10 fields keep their meaning.
        Assert.Equal("'dotnet build' exited with code 1", step["error"]!.GetValue<string>());
        Assert.StartsWith("error CS0103", step["errorLine"]!.GetValue<string>());
        Assert.Equal(output, step["output"]!.GetValue<string>());

        // An absolute path inside the working directory is reported relative to it.
        var absolute = $"{Path.Combine(work.FullName, "src", "A.cs")}(3,1): error CS1002: ; expected [{work.FullName}/A.csproj]";
        var parsed = FailureOutput.FirstCompilerError(absolute, work.FullName)!;
        Assert.Equal(("src/A.cs", 3, "CS1002", "; expected"), (parsed.File, parsed.Line, parsed.Code, parsed.Message));
    }

    // AC4: a passing step has no failure detail and keeps its fields; the echo example still matches docs/run-evidence.json.
    [Fact]
    public async Task PassingStepHasNoFailureDetail()
    {
        var output = string.Join('\n',
            "  Passed Fieri.Tests.Sample.Works [1 ms]",
            "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 ms - Fieri.Tests.dll (net10.0)");
        var (exit, step) = await RunStep("test", new ProcessRunResult(0, new TestCounts(1, 1, 0, 0), output));

        Assert.Equal(0, exit);
        Assert.False(step.ContainsKey("failureDetail"));
        Assert.Equal(new[] { "name", "capability", "command", "argv", "result", "exitCode", "testCount", "tests", "error" },
            step.Select(p => p.Key).ToArray());
        Assert.Equal("passed", step["result"]!.GetValue<string>());
        Assert.Equal(0, step["exitCode"]!.GetValue<int>());
        Assert.Equal(1, step["testCount"]!.GetValue<int>());
        Assert.Null(step["error"]);

        var (buildExit, build) = await RunStep("build", new ProcessRunResult(0, null, "Build succeeded.\n    0 Error(s)"));
        Assert.Equal(0, buildExit);
        Assert.Equal(new[] { "name", "capability", "command", "argv", "result", "exitCode", "error" }, build.Select(p => p.Key).ToArray());

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var echoExit = await Program.RunAsync(["run", "examples/echo.json"], stdout, stderr, RepoRoot());
        Assert.True(echoExit == 0, stderr.ToString());
        var actual = JsonNode.Parse(stdout.ToString())!.AsObject();
        var recorded = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "docs", "run-evidence.json")))!.AsObject();
        Assert.Equal(recorded.Select(p => p.Key), actual.Select(p => p.Key));
        // Same fields and values; only the checked-out commit may differ.
        foreach (var (key, value) in recorded)
            if (key != "commit") Assert.True(JsonNode.DeepEquals(value, actual[key]), $"Field '{key}' changed: {actual[key]?.ToJsonString()}");
        Assert.DoesNotContain("failureDetail", stdout.ToString());
    }

    // AC5: output with no recognisable test or compiler line keeps the existing error text and does not throw.
    [Fact]
    public async Task UnrecognisedOutputFallsBackToExistingError()
    {
        const string crash = "Unhandled exception. System.InvalidOperationException: The test host crashed.\n   at Program.Main()\nAborted (core dumped)";

        var (testExit, test) = await RunStep("test", new ProcessRunResult(134, null, crash));
        Assert.NotEqual(0, testExit);
        Assert.Equal("failed", test["result"]!.GetValue<string>());
        Assert.Equal("'dotnet test' exited with code 134", test["error"]!.GetValue<string>());
        Assert.False(test.ContainsKey("failureDetail"));

        var (buildExit, build) = await RunStep("build", new ProcessRunResult(1, null, crash));
        Assert.NotEqual(0, buildExit);
        Assert.Equal("'dotnet build' exited with code 1", build["error"]!.GetValue<string>());
        Assert.False(build.ContainsKey("failureDetail"));

        var (nullExit, noOutput) = await RunStep("build", new ProcessRunResult(1, null, null));
        Assert.NotEqual(0, nullExit);
        Assert.Equal("'dotnet build' exited with code 1", noOutput["error"]!.GetValue<string>());
        Assert.False(noOutput.ContainsKey("failureDetail"));

        foreach (var text in new string?[] { null, "", crash, "Failed", "  Failed  [", "x.cs(: error CS", "a.cs(99999999999,1): error CS0001: overflow", "\r\n\r\n", "   at X() in :line 1" })
            foreach (var verb in new[] { "test", "build", "restore" })
            {
                var thrown = Record.Exception(() => FailureOutput.Parse(verb, text, work.FullName));
                Assert.Null(thrown);
            }
        Assert.Null(FailureOutput.Parse("test", crash));
        Assert.Null(FailureOutput.Parse("build", crash));
    }

    // AC6: the schema documents failureDetail, and the existing EvidenceSchemaTests still pass.
    [Fact]
    public async Task SchemaDocumentsFailureDetail()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "docs", "evidence-schema.json")))!;
        var detail = schema["$defs"]!["failureDetail"]!.AsObject();
        Assert.Contains("failureDetail", detail["description"]!.GetValue<string>());
        Assert.Contains("failureDetail", schema["properties"]!["steps"]!["description"]!.GetValue<string>());
        var tests = detail["properties"]!["failingTests"]!["items"]!;
        Assert.Equal(new[] { "name", "file", "line" }, tests["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        var compiler = detail["properties"]!["compilerError"]!;
        Assert.Equal(new[] { "file", "line", "code", "message" }, compiler["required"]!.AsArray().Select(n => n!.GetValue<string>()));

        // The evidence this change produces carries exactly the documented fields.
        var (_, testStep) = await RunStep("test", new ProcessRunResult(1, new TestCounts(1, 0, 1, 0), FailedTest("A.B.C", "a.cs", 1)));
        Assert.Equal(detail["properties"]!.AsObject().Select(p => p.Key).Where(k => testStep["failureDetail"]!.AsObject().ContainsKey(k)), new[] { "failingTests" });
        Assert.Equal(tests["properties"]!.AsObject().Select(p => p.Key), FailingTestsOf(testStep)[0]!.AsObject().Select(p => p.Key));
        var (_, buildStep) = await RunStep("build", new ProcessRunResult(1, null, "a.cs(1,2): error CS0103: m"));
        Assert.Equal(compiler["properties"]!.AsObject().Select(p => p.Key), buildStep["failureDetail"]!["compilerError"]!.AsObject().Select(p => p.Key));

        // The existing schema tests, including the pinned structural shape of version 1.0, still pass.
        var existing = new EvidenceSchemaTests();
        existing.Schema_RequiresStringSchemaVersionAndArrayOfNamedResultSteps();
        existing.SelfCheckEvidence_HasVersion10_AndValidatesAgainstSchema();
        existing.CheckedInRunEvidence_ValidatesAgainstSchema();
        await existing.EchoRunOutput_HasVersion10_AndValidatesAgainstSchema();
        existing.EvidenceWithoutSchemaVersion_IsRejected();
        existing.StepWithInvalidFields_IsRejected();
        existing.SchemaShape_IsPinnedToItsVersion();
        existing.ChangingStructuralShape_ChangesThePinnedHash();
    }
}
