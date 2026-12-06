using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

// T-FIE-29 AC6: a test-runner step's evidence lists each test by name and outcome, read from the runner's output.
// A refused step has status Refused, its refusal code and an empty tests array; nothing was started. The runner
// here is a fake that replays fixture output, so no Node or Python is needed.
public sealed class ProcessRunEvidenceTests : IDisposable
{
    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-process-run-evidence-");

    public ProcessRunEvidenceTests()
    {
        Directory.CreateDirectory(Path.Combine(work.FullName, "tests"));
        foreach (var file in new[] { "a.test.js", "b.test.js", "c.test.js" })
            File.WriteAllText(Path.Combine(work.FullName, "tests", file), "");
    }

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    sealed class ReplayRunner(int exitCode, string output) : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(new ProcessRunResult(exitCode, null, output));
        }
    }

    static JsonElement Input(string command, params string[] argv) => JsonSerializer.SerializeToElement(new { command, argv });

    [Fact]
    public async Task CompletedTrustedNodeTestStep_ListsEachTestWithItsOutcome()
    {
        var runner = new ReplayRunner(0, TapResultParserTests.Fixture("node-pass.tap"));
        var evidence = await TestRunnerStep.RunAsync("node-tests", Input("node", "--test", "tests/c.test.js"), work.FullName, [work.FullName], runner);

        Assert.Equal(ProcessRunStepStatus.Completed, evidence.Status);
        Assert.Equal(0, evidence.ExitCode);
        Assert.Null(evidence.RefusalCode);
        Assert.Single(runner.Calls);
        var expected = new[] { ("formats a date", "passed"), ("parses a number", "passed"), ("reads config later", "skipped") };
        Assert.Equal(expected, evidence.Tests.Select(t => (t.Name, t.Outcome)).ToArray());

        var json = evidence.ToJson();
        Assert.Equal("Completed", (string?)json["status"]);
        Assert.Equal("node", (string?)json["command"]);
        Assert.Equal(expected, json["tests"]!.AsArray().Select(t => ((string)t!["name"]!, (string)t["outcome"]!)).ToArray());
    }

    [Fact]
    public async Task TrustedNodeTestStepWithFailures_IsFailed_AndListsEveryTest()
    {
        var runner = new ReplayRunner(1, TapResultParserTests.Fixture("mixed.tap"));
        var evidence = await TestRunnerStep.RunAsync("node-tests", Input("node", "--test", "tests/a.test.js", "tests/b.test.js"), work.FullName, [work.FullName], runner);
        Assert.Equal(ProcessRunStepStatus.Failed, evidence.Status);
        Assert.Equal(5, evidence.Tests.Count);
        Assert.Equal(2, evidence.Tests.Count(t => t.Outcome == "failed"));
        Assert.Contains("2 of 5 tests failed", evidence.Reason);
    }

    [Fact]
    public async Task UntrustedRefusal_HasStatusRefused_AndEmptyTests()
    {
        var runner = new ReplayRunner(0, TapResultParserTests.Fixture("node-pass.tap"));
        var evidence = await TestRunnerStep.RunAsync("node-tests", Input("node", "--test", "tests/c.test.js"), work.FullName, [], runner);

        Assert.Equal(ProcessRunStepStatus.Refused, evidence.Status);
        Assert.Empty(evidence.Tests);
        Assert.Null(evidence.ExitCode);
        Assert.Equal("untrusted-repository", evidence.RefusalCode);
        Assert.Empty(runner.Calls);

        var json = evidence.ToJson();
        Assert.Equal("Refused", (string?)json["status"]);
        Assert.Empty(json["tests"]!.AsArray());
        Assert.Equal(["--test", "tests/c.test.js"], json["argv"]!.AsArray().Select(a => (string)a!).ToArray());
    }

    // Through the plan executor and the evidence manifest, the step's tests.results carry the same names and outcomes.
    [Fact]
    public async Task PlanRun_UnittestStep_RecordsResultsInManifest()
    {
        var runner = new ReplayRunner(1, TapResultParserTests.Fixture("unittest-mixed.txt"));
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, new ReplayRunner(0, ""), work.FullName, [work.FullName], runner);
        var plan = new Plan([new Step("py", ProcessCapability.Name, Input("python3", "-m", "unittest", "tests.test_sample"))]);
        var policy = new RunPolicy([ProcessCapability.Name], [work.FullName], false) { TrustedRepositories = [work.FullName] };

        var evidence = await new PlanExecutor(registry) { WorkTree = work.FullName }.ExecuteAsync(plan, null, null, policy);
        Assert.Equal(ExecutionStatus.StepFailed, evidence.Status);

        var manifest = EvidenceManifest.Build("plan.json", null, evidence, registry, plan);
        var step = manifest["steps"]![0]!;
        Assert.Equal("failed", (string?)step["result"]);
        Assert.Equal(6, (int?)step["testCount"]);
        var results = step["tests"]!["results"]!.AsArray().Select(t => ((string)t!["name"]!, (string)t["outcome"]!)).ToArray();
        Assert.Contains(("tests.test_sample.SampleTests.test_error", "errored"), results);
        Assert.Contains(("tests.test_sample.SampleTests.test_skip", "skipped"), results);
        Assert.Equal(6, results.Length);
    }
}
