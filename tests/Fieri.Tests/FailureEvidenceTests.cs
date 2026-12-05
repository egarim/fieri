using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-20: a failed Fieri.Process.Run step names the real error. The planted fixtures
// tests/Fixtures/FailingTests and tests/Fixtures/CompileErrors (neither is in Fieri.slnx) are copied to a
// temporary directory and run for real with `dotnet test` / `dotnet build`; the expected names, files and
// lines are read from the fixture source. Further parser cases use planted output text through a fake
// process runner. The evidence is read from the manifest the CLI writes, as a user of `fieri run` would.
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

    static object ProcessStep(string id, params string[] argv) =>
        new { id, capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv } };

    // Copies a planted fixture (not in Fieri.slnx) into the temporary working directory and runs one real
    // `dotnet <verb> fixture/<project>` step on it through a Fieri plan and Fieri.Process.Run.
    async Task<(int Exit, JsonObject Step, string Log, string FixtureSource)> RunFixture(string fixtureName, string project, string verb)
    {
        var fixture = Path.Combine(RepoRoot(), "tests", "Fixtures", fixtureName);
        var target = Path.Combine(work.FullName, "fixture");
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(fixture).Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        var plan = new { evidence = EvidenceFile, steps = new[] { ProcessStep(verb, verb, $"fixture/{project}", "-c", "Release") } };
        File.WriteAllText(Path.Combine(work.FullName, "plan.json"), JsonSerializer.Serialize(plan));
        var log = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var exit = await Program.RunAsync(["run", "plan.json"], new StringWriter(), log, work.FullName, new ProcessToolRunner(log), timeout.Token);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(work.FullName, EvidenceFile)))!;
        return (exit, Assert.Single(manifest["steps"]!.AsArray())!.AsObject(), log.ToString(), fixture);
    }

    // Spec AC1: a real `dotnet test` of tests/Fixtures/FailingTests. Every planted failure (a test method whose
    // body calls Assert.Fail) is listed with its fully qualified name and the source line of that assertion,
    // both read from the fixture source; nothing else is listed.
    [Fact]
    public async Task FixtureTestFailureNamesEveryFailingTestAndAssertionLine()
    {
        var (exit, step, log, fixture) = await RunFixture("FailingTests", "FailingTests.csproj", "test");
        Assert.True(exit != 0, log);
        Assert.Equal("failed", step["result"]!.GetValue<string>());

        var expected = new List<(string Name, string File, int Line)>();
        foreach (var path in Directory.GetFiles(fixture, "*.cs").Order(StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(path);
            string? ns = null, type = null, method = null;
            for (var i = 0; i < lines.Length; i++)
            {
                if (Regex.Match(lines[i], @"^\s*namespace\s+([\w.]+)") is { Success: true } n) ns = n.Groups[1].Value;
                if (Regex.Match(lines[i], @"\bclass\s+(\w+)") is { Success: true } c) type = c.Groups[1].Value;
                if (Regex.Match(lines[i], @"\bvoid\s+(\w+)\s*\(") is { Success: true } m) method = m.Groups[1].Value;
                if (lines[i].Contains("Assert.Fail(", StringComparison.Ordinal))
                    expected.Add(((ns is null ? "" : ns + ".") + type + "." + method, "fixture/" + Path.GetFileName(path), i + 1));
            }
        }
        Assert.NotEmpty(expected);

        var failing = FailingTestsOf(step).Select(t => t!.AsObject())
            .Select(t => (t["name"]!.GetValue<string>(), t["file"]!.GetValue<string>(), t["line"]!.GetValue<int>())).ToArray();
        Assert.Equal(expected.OrderBy(e => e.Name, StringComparer.Ordinal), failing.OrderBy(e => e.Item1, StringComparer.Ordinal));
        Assert.Equal(step["tests"]!["failed"]!.GetValue<int>(), failing.Length);
        // The passing fixture test is not listed, and the existing summary wording is kept.
        Assert.DoesNotContain("FixtureTests.Passes", step["failureDetail"]!.ToJsonString());
        Assert.Matches(@"^\d+ of \d+ tests failed; 'dotnet test' exited with code \d+$", step["error"]!.GetValue<string>());
    }

    // Spec AC2: a real `dotnet build` of tests/Fixtures/CompileErrors, which has two compile errors. The evidence
    // names the first one's file, line, CS code and message (the line is read from the fixture source), and the
    // second error is absent from the failure detail.
    [Fact]
    public async Task BuildFailureNamesFirstCompilerError()
    {
        var (exit, step, log, fixture) = await RunFixture("CompileErrors", "CompileErrors.csproj", "build");
        Assert.True(exit != 0, log);
        Assert.Equal("failed", step["result"]!.GetValue<string>());

        var source = File.ReadAllLines(Path.Combine(fixture, "PlantedErrors.cs"));
        var firstLine = Array.FindIndex(source, l => l.Contains("=> undefinedName;", StringComparison.Ordinal)) + 1;
        var secondLine = Array.FindIndex(source, l => l.Contains("=> \"not a number\";", StringComparison.Ordinal)) + 1;
        Assert.True(firstLine > 0 && secondLine > firstLine);
        // Both planted errors really occur in the tool's output.
        Assert.Contains("error CS0103", step["output"]!.GetValue<string>());
        Assert.Contains("error CS0029", step["output"]!.GetValue<string>());

        var error = step["failureDetail"]!["compilerError"]!.AsObject();
        Assert.Equal("fixture/PlantedErrors.cs", error["file"]!.GetValue<string>());
        Assert.Equal(firstLine, error["line"]!.GetValue<int>());
        Assert.Equal("CS0103", error["code"]!.GetValue<string>());
        Assert.StartsWith("CS", error["code"]!.GetValue<string>());
        Assert.Equal("The name 'undefinedName' does not exist in the current context", error["message"]!.GetValue<string>());
        var detail = step["failureDetail"]!.ToJsonString();
        Assert.DoesNotContain("CS0029", detail);
        Assert.NotEqual(secondLine, error["line"]!.GetValue<int>());
        Assert.Null(step["failureDetail"]!["failingTests"]);
        Assert.Equal("'dotnet build' exited with code 1", step["error"]!.GetValue<string>());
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

    // Supplementary parser case for spec AC1: one failing test; the evidence names it in full with the file:line of its stack frame.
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

    // Supplementary parser case for spec AC1/AC5: 3 failing tests among 27; exactly those 3 names with their assertion lines, and no passing test name.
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

    // Supplementary parser case for spec AC2: planted build output with two errors; the first only.
    [Fact]
    public async Task PlantedBuildOutputReportsFirstErrorOnly()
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

    // Spec AC3: a passing step has no failure detail and keeps its fields; the echo example still matches docs/run-evidence.json.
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

    // Spec AC3/AC4: output with no recognisable test or compiler line keeps the existing error text and does not throw.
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

    // Spec AC4: the parser is a pure function of the captured text. Empty, truncated and non-diagnostic text
    // gives no detail for both verbs, and the same text always gives the same detail.
    [Fact]
    public async Task ParserIsPureAndEmptyForNonDiagnosticText()
    {
        var inputs = new string?[]
        {
            null, "", "   ", "\r\n\r\n",                                       // empty
            "  Failed Fieri.Tests.Sample.Fa", "  Failed  [", "src/A.cs(42,", "src/A.cs(42,9): err", "x.cs(: error CS", // truncated
            "Build succeeded.\n    0 Warning(s)\n    0 Error(s)",            // non-diagnostic
            "src/A.cs(1,1): warning CS0168: The variable 'x' is declared but never used",
            "Passed!  - Failed:     0, Passed:     3, Skipped:     0, Total:     3",
            "Unhandled exception. System.InvalidOperationException: crash\n   at Program.Main() in /p/Program.cs:line 3",
        };
        foreach (var text in inputs)
            foreach (var verb in new[] { "test", "build" })
            {
                FailureDetail? detail = null;
                Assert.Null(Record.Exception(() => detail = FailureOutput.Parse(verb, text, work.FullName)));
                Assert.True(detail is null, $"'{verb}' detail for {text}: {detail?.ToJson().ToJsonString()}");
            }

        // Same text, same evidence: parsed twice directly, and through two whole runs.
        var testOutput = FailedTest("A.B.Fails", "a.cs", 7) + "\n" + FailedTest("A.B.AlsoFails", "b.cs", 9);
        const string buildOutput = "a.cs(1,2): error CS0103: m [p.csproj]\nb.cs(3,4): error CS0029: n [p.csproj]";
        foreach (var (verb, text) in new[] { ("test", testOutput), ("build", buildOutput) })
        {
            var first = FailureOutput.Parse(verb, text, work.FullName)!.ToJson().ToJsonString();
            Assert.Equal(first, FailureOutput.Parse(verb, text, work.FullName)!.ToJson().ToJsonString());
            var counts = verb == "test" ? new TestCounts(2, 0, 2, 0) : null;
            var (_, run1) = await RunStep(verb, new ProcessRunResult(1, counts, text));
            var (_, run2) = await RunStep(verb, new ProcessRunResult(1, counts, text));
            Assert.Equal(first, run1["failureDetail"]!.ToJsonString());
            Assert.Equal(first, run2["failureDetail"]!.ToJsonString());
        }
    }

    // Spec AC5/AC6: the schema documents failureDetail, and the existing EvidenceSchemaTests still pass.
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
