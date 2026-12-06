using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-26 AC1: a dotnet test step's command gets a TRX logger and a results directory inside the step's own
// output folder, and a real run reads every test from that TRX into the step evidence.
public sealed class TrxResultsTests : IDisposable
{
    const string EvidenceFile = "evidence.json";

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-trx-results-test-");

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string ValueAfter(IReadOnlyList<string> argv, string option)
    {
        var index = argv.ToList().IndexOf(option);
        Assert.True(index >= 0 && index + 1 < argv.Count, $"'{option}' with a value is missing from: {string.Join(' ', argv)}");
        Assert.Equal(index, argv.ToList().LastIndexOf(option));
        return argv[index + 1];
    }

    [Fact(DisplayName = "dotnet test step gets trx logger under step output folder")]
    public void DotnetTestStepGetsTrxLoggerUnderStepOutputFolder()
    {
        var stepOutput = Path.Combine(work.FullName, "steps", "test");
        var invocation = new ProcessInvocation("dotnet", ["test", "Fieri.slnx", "-c", "Release"], work.FullName);

        var argv = TestResultsLayout.BuildArguments(invocation, stepOutput);

        // The step's own argv comes first and is unchanged.
        Assert.Equal(invocation.Argv, argv.Take(invocation.Argv.Count));
        // The TRX logger names only a file prefix, so its file lands in the results directory.
        var logger = ValueAfter(argv, "--logger");
        Assert.StartsWith("trx", logger, StringComparison.Ordinal);
        Assert.DoesNotContain("LogFileName", logger, StringComparison.Ordinal);
        var results = ValueAfter(argv, "--results-directory");
        Assert.True(Path.IsPathRooted(results));
        Assert.True(ProcessPolicy.IsInside(stepOutput, results), $"'{results}' is not under '{stepOutput}'.");
        Assert.NotEqual(Path.GetFullPath(work.FullName), Path.GetFullPath(results));
        Assert.Equal(TestResultsLayout.ResultsDirectory(stepOutput), results);
    }

    [Fact]
    public void NonTestStepCommandsAreUnchanged()
    {
        foreach (var verb in new[] { "restore", "build" })
        {
            var invocation = new ProcessInvocation("dotnet", [verb, "Fieri.slnx", "-c", "Release"], work.FullName);
            Assert.Equal(invocation.Argv, TestResultsLayout.BuildArguments(invocation, Path.Combine(work.FullName, "out")));
        }
    }

    // A real `dotnet test` of the planted tests/Fixtures/FailingTests project through ProcessToolRunner: the TRX
    // written into the step's results directory is read, every test is listed with its outcome, and the totals
    // match the TRX counters. The temporary step output folder is removed afterwards.
    [Fact]
    public async Task RealDotnetTestStepListsEveryTestFromItsTrx()
    {
        File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");
        var fixture = Path.Combine(RepoRoot(), "tests", "Fixtures", "FailingTests");
        var target = Path.Combine(work.FullName, "fixture");
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(fixture).Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        var project = Path.GetFileName(Assert.Single(Directory.GetFiles(target, "*.csproj")));
        var plan = new
        {
            evidence = EvidenceFile,
            steps = new[] { new { id = "test", capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv = new[] { "test", $"fixture/{project}", "-c", "Release" } } } },
        };
        File.WriteAllText(Path.Combine(work.FullName, "plan.json"), JsonSerializer.Serialize(plan));
        var log = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));

        await Program.RunAsync(["run", "plan.json"], new StringWriter(), log, work.FullName, new ProcessToolRunner(log), timeout.Token);

        var step = Assert.Single(JsonNode.Parse(File.ReadAllText(Path.Combine(work.FullName, EvidenceFile)))!["steps"]!.AsArray())!.AsObject();
        var tests = step["tests"]!.AsObject();
        Assert.True(tests["trx"]!["status"]!.GetValue<string>() == TrxReport.Read, log.ToString());
        Assert.False(tests["trx"]!["totalsMismatch"]!.GetValue<bool>());
        var results = tests["results"]!.AsArray();
        Assert.Equal(tests["total"]!.GetValue<int>(), results.Count);
        Assert.True(results.Count > 0);
        Assert.Equal(tests["failed"]!.GetValue<int>(), results.Count(r => r!["outcome"]!.GetValue<string>() == TrxParser.Failed));
        Assert.Equal(tests["passed"]!.GetValue<int>(), results.Count(r => r!["outcome"]!.GetValue<string>() == TrxParser.Passed));
        Assert.All(results.Where(r => r!["outcome"]!.GetValue<string>() == TrxParser.Failed),
            r => Assert.StartsWith("fixture/", r!["file"]!.GetValue<string>(), StringComparison.Ordinal));
        // The command logged by the runner carries the logger and a results directory in a fieri-step- folder.
        Assert.Matches(@"--logger trx;LogFilePrefix=fieri --results-directory \S*fieri-step-\S*TestResults", log.ToString());
        // Nothing is left in the working directory's own TestResults folder.
        Assert.False(Directory.Exists(Path.Combine(target, "TestResults")));
    }
}
