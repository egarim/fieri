using System.Text.Json;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-10: a failed restore or build step carries the first error line of the tool's captured
// output in its structured evidence. Passing steps and other failures keep their previous shape.
// The two real-project tests use a NuGet.config that clears the default sources and points at an
// empty local feed, so they never reach the network.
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
    async Task<int> RunReal(string plan, StringWriter log)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        return await Program.RunAsync(["run", plan], new StringWriter(), log, work.FullName, new ProcessToolRunner(log), timeout.Token);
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

        var log = new StringWriter();
        var exit = await RunReal(plan, log);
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
        Assert.Contains("error CS0029", log.ToString());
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

        var log = new StringWriter();
        var exit = await RunReal(plan, log);
        Assert.NotEqual(0, exit);

        var entry = SingleStep(Manifest());
        Assert.Equal("failed", entry.GetProperty("result").GetString());
        Assert.NotEqual(0, entry.GetProperty("exitCode").GetInt32());

        var errorLine = entry.GetProperty("errorLine").GetString();
        Assert.StartsWith("error NU1101", errorLine);

        var output = entry.GetProperty("output").GetString()!;
        Assert.Contains("Fieri.Missing.Package.DoesNotExist", output);
        Assert.Equal(NormalizedErrorLine(output, "NU1101"), errorLine);
        Assert.Contains("error NU1101", log.ToString());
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
}
