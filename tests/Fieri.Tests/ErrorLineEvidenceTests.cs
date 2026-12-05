using System.Text.Json;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-10: a failed restore or build step carries the first error line of the tool's captured
// output in its structured evidence. Passing steps and other failures keep their previous shape.
// The two real-project tests use a NuGet.config that clears the default sources and points at an
// empty local feed, so they never reach the network.
// T-FIE-20: a failed test step names each failing test and its assertion location (failedTests), and a
// failed build names its first C# compiler error (firstCompilerError), from planted fixtures in tests/Fixtures.
public sealed class ErrorLineEvidenceTests : IDisposable
{
    const string EvidenceFile = "evidence.json";

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-error-line-test-");

    public ErrorLineEvidenceTests()
    {
        Directory.CreateDirectory(Path.Combine(work.FullName, "empty-feed"));
        File.WriteAllText(Path.Combine(work.FullName, "NuGet.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="local" value="./empty-feed" />
              </packageSources>
            </configuration>
            """);
        // The allow-list requires the project or solution passed to dotnet to exist.
        File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");
    }

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    sealed class FakeRunner(Func<ProcessInvocation, ProcessRunResult> respond) : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(respond(invocation));
    }

    static object ProcessStep(string id, params string[] argv) =>
        new { id, capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv } };

    string WritePlan(object plan, string name = "plan.json")
    {
        File.WriteAllText(Path.Combine(work.FullName, name), JsonSerializer.Serialize(plan));
        return name;
    }

    JsonElement Manifest() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(work.FullName, EvidenceFile))).RootElement.Clone();

    static JsonElement SingleStep(JsonElement manifest) => Assert.Single(manifest.GetProperty("steps").EnumerateArray());

    // Runs a plan with the real process runner (the trusted dotnet host) in the temporary directory.
    async Task<(int Exit, string Out, string Log)> RunReal(string plan)
    {
        var stdout = new StringWriter();
        var log = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var exit = await Program.RunAsync(["run", plan], stdout, log, work.FullName, new ProcessToolRunner(log), timeout.Token);
        return (exit, stdout.ToString(), log.ToString());
    }

    async Task<(int Exit, string Out, string Err)> RunFake(IProcessRunner runner, string plan)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["run", plan], stdout, stderr, work.FullName, runner);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static string NormalizedErrorLine(string output, string code)
    {
        var line = output.Split('\n').First(l => l.Contains("error " + code, StringComparison.Ordinal));
        return line[line.IndexOf("error " + code, StringComparison.Ordinal)..].Trim();
    }

    // AC1: a build against a project with `int x = "not an int";` fails, and the evidence names
    // the first captured line that begins with `error CS0029`.
    [Fact]
    public async Task FailedBuild_EvidenceNamesFirstCS0029Line()
    {
        var project = Path.Combine(work.FullName, "BadBuild");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "BadBuild.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(project, "Bad.cs"), "class C { static void M() { int x = \"not an int\"; } }");
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("build", "build", "BadBuild/BadBuild.csproj", "-c", "Release") },
        });

        var (exit, _, log) = await RunReal(plan);
        Assert.NotEqual(0, exit);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        Assert.NotEqual(0, entry.GetProperty("exitCode").GetInt32());

        var errorLine = entry.GetProperty("errorLine").GetString();
        Assert.StartsWith("error CS0029", errorLine);

        // The full captured output is kept, and errorLine is exactly its first CS0029 line.
        var output = entry.GetProperty("output").GetString()!;
        Assert.Contains("Build FAILED", output);
        Assert.Equal(NormalizedErrorLine(output, "CS0029"), errorLine);
        Assert.Contains("error CS0029", log);
    }

    // AC2: a restore of a project referencing a package that does not exist fails, and the evidence
    // names the first captured line that begins with `error NU1101`.
    [Fact]
    public async Task FailedRestore_EvidenceNamesFirstNU1101Line()
    {
        var project = Path.Combine(work.FullName, "MissingPackage");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "MissingPackage.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Fieri.Missing.Package.DoesNotExist" Version="99.0.0" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(project, "C.cs"), "class C { }");
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("restore", "restore", "MissingPackage/MissingPackage.csproj") },
        });

        var (exit, _, log) = await RunReal(plan);
        Assert.NotEqual(0, exit);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        Assert.NotEqual(0, entry.GetProperty("exitCode").GetInt32());

        var errorLine = entry.GetProperty("errorLine").GetString();
        Assert.StartsWith("error NU1101", errorLine);

        var output = entry.GetProperty("output").GetString()!;
        Assert.Contains("Fieri.Missing.Package.DoesNotExist", output);
        Assert.Equal(NormalizedErrorLine(output, "NU1101"), errorLine);
        Assert.Contains("error NU1101", log);
    }

    // AC3: passing restore and build steps keep exactly their previous fields and values; in
    // particular they do not gain `errorLine` (or a captured output field) when they pass.
    [Fact]
    public async Task PassingRestoreAndBuild_KeepTheirPreviousEvidenceShape()
    {
        var runner = new FakeRunner(_ => new ProcessRunResult(0, null, "Build succeeded.\n    0 Warning(s)\n"));
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[]
            {
                ProcessStep("restore", "restore", "Fieri.slnx"),
                ProcessStep("build", "build", "Fieri.slnx", "-c", "Release"),
            },
        });

        var (exit, _, error) = await RunFake(runner, plan);
        Assert.True(exit == 0, error);

        var steps = Manifest().GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(["restore", "build"], steps.Select(s => s.GetProperty("name").GetString()!).ToArray());
        Assert.All(steps, step =>
        {
            Assert.False(step.TryGetProperty("errorLine", out _));
            Assert.False(step.TryGetProperty("output", out _));
            Assert.Equal("passed", step.GetProperty("result").GetString());
            Assert.Equal(0, step.GetProperty("exitCode").GetInt32());
            Assert.Equal(JsonValueKind.Null, step.GetProperty("error").ValueKind);
            // The fields and values are the ones T-FIE-07 recorded for a passing step.
            Assert.Equal(
                ["argv", "capability", "command", "error", "exitCode", "name", "result"],
                step.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        });
        Assert.Equal(["restore", "Fieri.slnx"], steps[0].GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToArray());
        Assert.Equal(["build", "Fieri.slnx", "-c", "Release"], steps[1].GetProperty("argv").EnumerateArray().Select(a => a.GetString()!).ToArray());
    }

    // AC4: the failed step keeps the existing exit code and the full captured output. The output is
    // not removed or truncated; errorLine is one line of it, not a replacement.
    [Fact]
    public async Task FailedBuild_KeepsExitCodeAndFullCapturedOutput()
    {
        const string captured =
            "  Determining projects to restore...\n" +
            "  Restored /work/Bad.csproj (in 20 ms).\n" +
            "/work/Bad.cs(1,37): error CS0029: Cannot implicitly convert type 'string' to 'int' [/work/Bad.csproj]\n" +
            "/work/Bad.cs(2,37): error CS0029: a second error that must not win\n" +
            "\nBuild FAILED.\n";
        var runner = new FakeRunner(_ => new ProcessRunResult(7, null, captured));
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("build", "build", "Fieri.slnx", "-c", "Release") },
        });

        var (exit, _, _) = await RunFake(runner, plan);
        Assert.NotEqual(0, exit);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        Assert.Equal(7, entry.GetProperty("exitCode").GetInt32());
        Assert.Equal(captured, entry.GetProperty("output").GetString());
        // The first error line wins, and the value starts at the `error` token as the criteria say.
        Assert.Equal("error CS0029: Cannot implicitly convert type 'string' to 'int' [/work/Bad.csproj]", entry.GetProperty("errorLine").GetString());
    }

    // Out of scope: a failed step that is neither restore nor build keeps its evidence without
    // an errorLine, even when its captured output contains one.
    [Fact]
    public async Task FailedTestStep_DoesNotGainErrorLine()
    {
        var runner = new FakeRunner(_ => new ProcessRunResult(1, new TestCounts(3, 2, 1, 0), "error CS0029: not a build error\n"));
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("test", "test", "Fieri.slnx", "-c", "Release") },
        });

        var (exit, _, _) = await RunFake(runner, plan);
        Assert.NotEqual(0, exit);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        Assert.False(entry.TryGetProperty("errorLine", out _));
        Assert.False(entry.TryGetProperty("output", out _));
        Assert.Equal(3, entry.GetProperty("testCount").GetInt32());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("Build succeeded.\n    0 Warning(s)", null)]
    [InlineData("error CS0029: first\n/x.cs: error CS0029: second", "error CS0029: first")]
    [InlineData("/x.cs(1,2): error CS0029: with a location [p.csproj]\n/x.cs(3,4): error CS1002: ; expected", "error CS0029: with a location [p.csproj]")]
    [InlineData("/p.csproj : error NU1101: Unable to find package X", "error NU1101: Unable to find package X")]
    public void FirstErrorLine_FindsTheFirstErrorCodeInCapturedOutput(string? output, string? expected) =>
        Assert.Equal(expected, ProcessOutput.FirstErrorLine(output));

    // ---- T-FIE-20: the failing test and the first compiler error ----

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx")) && Directory.Exists(Path.Combine(dir.FullName, "tests", "Fixtures")))
                return dir.FullName;
        throw new InvalidOperationException("The repository root was not found above the test output directory.");
    }

    // Copies a planted fixture (tests/Fixtures/<name>, not in Fieri.slnx) to the same relative path in the
    // temporary directory, so the plan uses the exact command the criteria name without building in the repository.
    void CopyFixture(string name)
    {
        var source = Path.Combine(RepoRoot(), "tests", "Fixtures", name);
        var target = Path.Combine(work.FullName, "tests", "Fixtures", name);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source).Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    // A TRX in the exact shape VSTest writes for tests/Fixtures/FailingTests: one passing and one failing
    // test, the latter with xunit's assertion frame and the fixture's own frame (namespace + class + method).
    const string FailingFixtureTrx = """
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="fails" testName="Fails" outcome="Failed">
              <Output><ErrorInfo>
                <Message>This fixture test fails on purpose.</Message>
                <StackTrace>   at Xunit.Assert.Fail(String message) in /_/src/xunit.assert/Asserts/FailAsserts.cs:line 37
           at FailingTests.FailingTest.Fails() in /src/tests/Fixtures/FailingTests/FailingTest.cs:line 16
           at System.RuntimeMethodHandle.InvokeMethod(Object target)</StackTrace>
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

    // The production reader parses that TRX; the fake runner reports what a real `dotnet test` would.
    static FakeRunner FailingFixtureRunner()
    {
        var failures = TrxCounts.ParseFailures(FailingFixtureTrx);
        return new FakeRunner(_ => new ProcessRunResult(1, TrxCounts.Parse(FailingFixtureTrx), failures,
            "Failed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2\n"));
    }

    // AC1/AC3: a plan that runs `dotnet test tests/Fixtures/FailingTests/FailingTests.csproj -c Release` for real
    // through Fieri.Process.Run and the trusted process runner (VSTest writes the TRX that ProcessToolRunner
    // collects) exits nonzero, and both the evidence and the CLI's stdout name the failing test (fully qualified)
    // and the line of its assertion.
    [Fact]
    public Task TestFailure_RecordsFailedTestAndAssertion() => TestFailureNamesTestAndAssertion(real: true);

    // The same check with the VSTest-shaped TRX above replayed by a fake runner through the production reader
    // (an extra, deterministic copy that does not start VSTest).
    [Fact]
    public Task TestFailure_TrxNamesFailedTestAndAssertion() => TestFailureNamesTestAndAssertion(real: false);

    async Task TestFailureNamesTestAndAssertion(bool real)
    {
        CopyFixture("FailingTests");
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("test", "test", "tests/Fixtures/FailingTests/FailingTests.csproj", "-c", "Release") },
        });

        var (exit, stdout, stderr) = real ? await RunReal(plan) : await RunFake(FailingFixtureRunner(), plan);
        Assert.True(exit != 0, stderr);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        Assert.Equal(2, entry.GetProperty("testCount").GetInt32());
        Assert.Equal(1, entry.GetProperty("tests").GetProperty("failed").GetInt32());
        var failed = entry.GetProperty("failedTests").EnumerateArray().ToArray();
        var first = Assert.Single(failed);
        Assert.Equal("FailingTests.FailingTest.Fails", first.GetProperty("fullName").GetString());
        var assertion = first.GetProperty("assertion");
        var file = assertion.GetProperty("file").GetString()!;
        Assert.Equal("FailingTest.cs", Path.GetFileName(file.Replace('\\', '/')));
        var line = assertion.GetProperty("line").GetInt32();
        Assert.True(line > 0, $"line {line}");

        // The line is the source line of the failed assertion in the fixture.
        var source = File.ReadAllLines(Path.Combine(RepoRoot(), "tests", "Fixtures", "FailingTests", "FailingTest.cs"));
        Assert.Contains("Assert.Fail(", source[line - 1]);

        // AC3: the manifest the CLI prints to stdout carries the same name and assertion line.
        using var printed = JsonDocument.Parse(stdout);
        var printedFirst = Assert.Single(SingleStep(printed.RootElement).GetProperty("failedTests").EnumerateArray());
        Assert.Equal("FailingTests.FailingTest.Fails", printedFirst.GetProperty("fullName").GetString());
        Assert.Equal(line, printedFirst.GetProperty("assertion").GetProperty("line").GetInt32());
        Assert.Equal("FailingTest.cs", Path.GetFileName(printedFirst.GetProperty("assertion").GetProperty("file").GetString()!.Replace('\\', '/')));
    }

    // AC3/AC4/AC6: `dotnet build` of the planted BrokenBuild fixture (a semicolon omitted in Broken.cs) through
    // Fieri.Process.Run; the evidence names the first compiler error as CS1002 in Broken.cs with its compiler text.
    [Fact]
    public async Task BuildFailure_RecordsFirstCompilerError()
    {
        CopyFixture("BrokenBuild");
        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("build", "build", "tests/Fixtures/BrokenBuild/BrokenBuild.csproj") },
        });

        var (exit, stdout, log) = await RunReal(plan);
        Assert.True(exit != 0, log);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        var firstCompilerError = entry.GetProperty("firstCompilerError");
        Assert.Equal("CS1002", firstCompilerError.GetProperty("code").GetString());
        Assert.EndsWith("Broken.cs", firstCompilerError.GetProperty("file").GetString());
        Assert.Contains("; expected", firstCompilerError.GetProperty("message").GetString());
        var line = firstCompilerError.GetProperty("line").GetInt32();
        var source = File.ReadAllLines(Path.Combine(RepoRoot(), "tests", "Fixtures", "BrokenBuild", "Broken.cs"));
        Assert.Contains("var value = 42", source[line - 1]);
        // T-FIE-10's error line is still recorded alongside.
        Assert.StartsWith("error CS1002", entry.GetProperty("errorLine").GetString());

        // The manifest the CLI prints to stdout carries the same first compiler error.
        using var printed = JsonDocument.Parse(stdout);
        var printedError = SingleStep(printed.RootElement).GetProperty("firstCompilerError");
        Assert.Equal("CS1002", printedError.GetProperty("code").GetString());
        Assert.Equal(line, printedError.GetProperty("line").GetInt32());
        Assert.Equal(firstCompilerError.GetProperty("message").GetString(), printedError.GetProperty("message").GetString());
    }

    // AC5: examples/echo.json is unchanged: the command exits 0, the echo step has result "passed", and
    // neither failure-detail field appears for it.
    [Fact]
    public async Task EchoExample_StaysPassedWithoutFailureDetails()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["run", "examples/echo.json"], stdout, stderr, RepoRoot());
        Assert.True(exit == 0, stderr.ToString());
        using var manifest = JsonDocument.Parse(stdout.ToString());
        var step = Assert.Single(manifest.RootElement.GetProperty("steps").EnumerateArray());
        Assert.Equal("one", step.GetProperty("name").GetString());
        Assert.Equal("passed", step.GetProperty("result").GetString());
        Assert.False(step.TryGetProperty("failedTests", out _));
        Assert.False(step.TryGetProperty("firstCompilerError", out _));
    }

    sealed class CapturingRegistry
    {
        public static async Task<(ExecutionEvidence Evidence, JsonElement? Output)> Run(IProcessRunner runner, string root, params string[] argv)
        {
            var registry = new CapabilityRegistry();
            ProcessCapability.Register(registry, runner, root);
            var plan = PlanCodec.Parse(JsonSerializer.Serialize(new { steps = new[] { ProcessStep("step", argv) } }));
            var evidence = await new PlanExecutor(registry).ExecuteAsync(plan);
            return (evidence, evidence.Steps.Single().Output);
        }
    }

    // AC1/AC3: the Process.Run output itself carries failedTests and firstCompilerError with the published property names.
    [Fact]
    public async Task ProcessRunOutput_CarriesFailedTestsAndFirstError()
    {
        var failing = new FakeRunner(_ => new ProcessRunResult(1, new TestCounts(2, 1, 1, 0),
            [new FailingTest("Ns.C.M", "boom", new AssertionLocation("/src/C.cs", 12))], null));
        var (testRun, testOutput) = await CapturingRegistry.Run(failing, work.FullName, "test", "Fieri.slnx");
        Assert.False(testRun.Succeeded);
        var failed = Assert.Single(testOutput!.Value.GetProperty("failedTests").EnumerateArray());
        Assert.Equal("Ns.C.M", failed.GetProperty("fullName").GetString());
        Assert.Equal("/src/C.cs", failed.GetProperty("assertion").GetProperty("file").GetString());
        Assert.Equal(12, failed.GetProperty("assertion").GetProperty("line").GetInt32());
        Assert.Equal(JsonValueKind.Null, testOutput.Value.GetProperty("firstCompilerError").ValueKind);

        var broken = new FakeRunner(_ => new ProcessRunResult(1, null,
            "/w/A.cs(3,9): warning CS0168: unused [/w/A.csproj]\n/w/Broken.cs(8,24): error CS1002: ; expected [/w/B.csproj]\n/w/C.cs(1,1): error CS0103: second [/w/B.csproj]\n"));
        var (buildRun, buildOutput) = await CapturingRegistry.Run(broken, work.FullName, "build", "Fieri.slnx");
        Assert.False(buildRun.Succeeded);
        var error = buildOutput!.Value.GetProperty("firstCompilerError");
        Assert.Equal("/w/Broken.cs", error.GetProperty("file").GetString());
        Assert.Equal(8, error.GetProperty("line").GetInt32());
        Assert.Equal("CS1002", error.GetProperty("code").GetString());
        Assert.Equal("; expected", error.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, buildOutput.Value.GetProperty("failedTests").ValueKind);
    }

    // AC5: successful test and build runs carry no failure details: failedTests is empty (or absent from the
    // manifest) and firstCompilerError is null (or absent from the manifest), and nothing fails to parse.
    [Fact]
    public async Task SuccessfulTestAndBuild_HaveNoFailureDetails()
    {
        var passing = new FakeRunner(i => i.IsTest
            ? new ProcessRunResult(0, new TestCounts(3, 3, 0, 0), [], "Passed!  - Failed: 0, Passed: 3")
            : new ProcessRunResult(0, null, "Build succeeded.\n    0 Warning(s)\n    0 Error(s)\n"));

        var (testRun, testOutput) = await CapturingRegistry.Run(passing, work.FullName, "test", "Fieri.slnx");
        Assert.True(testRun.Succeeded, testRun.Error);
        Assert.Empty(testOutput!.Value.GetProperty("failedTests").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, testOutput.Value.GetProperty("firstCompilerError").ValueKind);

        var (buildRun, buildOutput) = await CapturingRegistry.Run(passing, work.FullName, "build", "Fieri.slnx");
        Assert.True(buildRun.Succeeded, buildRun.Error);
        Assert.Equal(JsonValueKind.Null, buildOutput!.Value.GetProperty("firstCompilerError").ValueKind);
        Assert.Equal(JsonValueKind.Null, buildOutput.Value.GetProperty("failedTests").ValueKind);

        var plan = WritePlan(new
        {
            evidence = EvidenceFile,
            steps = new[] { ProcessStep("build", "build", "Fieri.slnx"), ProcessStep("test", "test", "Fieri.slnx") },
        });
        var (exit, _, stderr) = await RunFake(passing, plan);
        Assert.True(exit == 0, stderr);
        foreach (var step in Manifest().GetProperty("steps").EnumerateArray())
        {
            Assert.Equal("passed", step.GetProperty("result").GetString());
            Assert.True(!step.TryGetProperty("firstCompilerError", out var e) || e.ValueKind == JsonValueKind.Null);
            Assert.True(!step.TryGetProperty("failedTests", out var f) || f.GetArrayLength() == 0);
        }
    }

    // A failed build whose output has no C# compiler error (for example an MSBuild error) records firstCompilerError as null.
    [Fact]
    public async Task FailedBuildWithoutCompilerError_HasNullFirstError()
    {
        var runner = new FakeRunner(_ => new ProcessRunResult(1, null, "/w/B.csproj : error MSB4025: The project file could not be loaded.\n"));
        var (run, output) = await CapturingRegistry.Run(runner, work.FullName, "build", "Fieri.slnx");
        Assert.False(run.Succeeded);
        Assert.Equal(JsonValueKind.Null, output!.Value.GetProperty("firstCompilerError").ValueKind);
    }

    [Theory]
    [InlineData(null, null, 0, null, null)]
    [InlineData("Build succeeded.", null, 0, null, null)]
    [InlineData("/w/Broken.cs(8,24): error CS1002: ; expected [/w/B.csproj]", "/w/Broken.cs", 8, "CS1002", "; expected")]
    [InlineData("  C:\\w\\Broken.cs(8,24): error CS1002: ; expected [C:\\w\\B.csproj]\r", "C:\\w\\Broken.cs", 8, "CS1002", "; expected")]
    [InlineData("/w/A.cs(1,1): warning CS0168: x\nerror NU1101: y\n/w/B.cs(4,2): error CS0029: Cannot implicitly convert type 'string' to 'int'", "/w/B.cs", 4, "CS0029", "Cannot implicitly convert type 'string' to 'int'")]
    public void FirstCompilerError_ParsesFileLineCodeAndMessage(string? output, string? file, int line, string? code, string? message)
    {
        var error = ProcessOutput.FirstCompilerError(output);
        if (file is null) { Assert.Null(error); return; }
        Assert.Equal(new CompilerError(file, line, code!, message!), error);
    }

    [Fact]
    public void AssertionFrom_PrefersTheTestMethodFrame()
    {
        const string trace =
            "   at Xunit.Assert.Fail(String message) in /_/src/xunit.assert/Asserts/FailAsserts.cs:line 37\n" +
            "   at FailingTests.FailingTest.Fails() in /w/FailingTest.cs:line 16\n" +
            "   at System.RuntimeMethodHandle.InvokeMethod(Object target)";
        Assert.Equal(new AssertionLocation("/w/FailingTest.cs", 16), TrxCounts.AssertionFrom(trace, "FailingTests.FailingTest.Fails"));
        // An async test's frame is a state machine of the test class.
        Assert.Equal(new AssertionLocation("/w/T.cs", 9), TrxCounts.AssertionFrom("   at Ns.T.<Run>d__0.MoveNext() in /w/T.cs:line 9", "Ns.T.Run"));
        // No frame of the test class: the first located frame; no located frame at all: null.
        Assert.Equal(new AssertionLocation("/w/H.cs", 3), TrxCounts.AssertionFrom("   at Ns.Helper.Check() in /w/H.cs:line 3", "Ns.T.Run"));
        Assert.Null(TrxCounts.AssertionFrom("   at Ns.T.Run()", "Ns.T.Run"));
        Assert.Null(TrxCounts.AssertionFrom(null, "Ns.T.Run"));
    }

    // AC7: docs/evidence-schema.json describes failedTests and firstCompilerError with the exact property names
    // Process.Run emits (and the capability's output schema declares).
    [Fact]
    public void EvidenceSchema_DescribesFailedTestsAndFirstError()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "docs", "evidence-schema.json")));
        var defs = document.RootElement.GetProperty("$defs");
        static string[] Names(JsonElement e) => e.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

        var failedTests = defs.GetProperty("failedTests");
        Assert.Equal("array", failedTests.GetProperty("type").GetString());
        var item = failedTests.GetProperty("items");
        Assert.Equal(["assertion", "fullName"], Names(item));
        Assert.Equal(["file", "line"], Names(item.GetProperty("properties").GetProperty("assertion")));

        Assert.Equal(["code", "file", "line", "message"], Names(defs.GetProperty("firstCompilerError")));

        var declared = ProcessCapability.OutputSchema.Fields.Select(f => f.Name).ToArray();
        Assert.Contains("failedTests", declared);
        Assert.Contains("firstCompilerError", declared);
    }
}
