using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-26: TRX files are read into per-test evidence. The samples in tests/Fieri.Tests/TrxSamples are real TRX
// files written by `dotnet test --logger trx` (xunit 2.9.3, xunit.runner.visualstudio 3.1.1, SDK 10.0.115) for
// four small sample projects: all passing, one failure, two skipped, and a three-case theory with one failing case.
// Expected names, messages and counters are read from the sample XML itself.
public sealed class TrxParserTests : IDisposable
{
    const string EvidenceFile = "evidence.json";
    static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-trx-parser-test-");

    public TrxParserTests() => File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string SamplePath(string name) => Path.Combine(RepoRoot(), "tests", "Fieri.Tests", "TrxSamples", name);

    static XDocument Sample(string name) => XDocument.Load(SamplePath(name));

    static int Counter(XDocument trx, string name) =>
        int.Parse((string)trx.Root!.Element(Ns + "ResultSummary")!.Element(Ns + "Counters")!.Attribute(name)!);

    static IEnumerable<XElement> Results(XDocument trx) => trx.Descendants(Ns + "UnitTestResult");

    sealed class FakeRunner(ProcessRunResult result) : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) => Task.FromResult(result);
    }

    // Runs a one-step `dotnet test Fieri.slnx` plan whose process returns the planted result; returns the step evidence.
    async Task<JsonObject> RunTestStep(ProcessRunResult planted)
    {
        var plan = new
        {
            evidence = EvidenceFile,
            steps = new[] { new { id = "test", capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv = new[] { "test", "Fieri.slnx", "-c", "Release" } } } },
        };
        File.WriteAllText(Path.Combine(work.FullName, "plan.json"), JsonSerializer.Serialize(plan));
        await Program.RunAsync(["run", "plan.json"], new StringWriter(), new StringWriter(), work.FullName, new FakeRunner(planted));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(work.FullName, EvidenceFile)))!;
        return Assert.Single(manifest["steps"]!.AsArray())!.AsObject();
    }

    static void AssertExistingFieldsEqual(JsonObject expected, JsonObject actual)
    {
        foreach (var field in new[] { "command", "argv", "result", "exitCode", "error" })
            Assert.True(JsonNode.DeepEquals(expected[field], actual[field]), $"'{field}' changed: {expected[field]?.ToJsonString()} -> {actual[field]?.ToJsonString()}");
    }

    [Fact(DisplayName = "all-pass sample lists every test and matches totals")]
    public void AllPassSampleListsEveryTestAndMatchesTotals()
    {
        var trx = Sample("all-pass.trx");
        var report = TrxParser.ParseFile(SamplePath("all-pass.trx"));

        Assert.Equal(TrxReport.Read, report.Status);
        Assert.Null(report.Reason);
        var expectedNames = Results(trx).Select(r => (string)r.Attribute("testName")!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, expectedNames.Length);
        Assert.Equal(expectedNames, report.Tests.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(report.Tests, t =>
        {
            Assert.StartsWith("Sample.AllPass.MathTests.", t.Name, StringComparison.Ordinal);
            Assert.Equal("passed", t.Outcome);
            Assert.Null(t.Message);
        });
        var expected = new TestTotals(Counter(trx, "total"), Counter(trx, "passed"), Counter(trx, "failed"), Counter(trx, "total") - Counter(trx, "executed"));
        Assert.Equal(expected, report.Summary);
        Assert.Equal(expected, report.Counted);
        Assert.False(report.TotalsMismatch);
        Assert.Equal(new TestCounts(3, 3, 0, 0), report.Counts);
    }

    [Fact(DisplayName = "one failure reports message and file line")]
    public void OneFailureReportsMessageAndFileLine()
    {
        var trx = Sample("one-failure.trx");
        var failedXml = Assert.Single(Results(trx), r => (string)r.Attribute("outcome")! == "Failed");
        var expectedMessage = failedXml.Descendants(Ns + "ErrorInfo").First().Element(Ns + "Message")!.Value;

        var report = TrxParser.ParseFile(SamplePath("one-failure.trx"));

        var failed = Assert.Single(report.Tests, t => t.Outcome == "failed");
        Assert.Equal("Sample.OneFailure.OrderTests.DiscountIsApplied", failed.Name);
        Assert.Equal(expectedMessage, failed.Message);
        Assert.StartsWith("Assert.Equal() Failure: Values differ", failed.Message, StringComparison.Ordinal);
        // The stack trace frame: "at Sample.OneFailure.OrderTests.DiscountIsApplied() in /tmp/trxgen-KLGd/OneFailure/Tests.cs:line 9".
        Assert.Equal("/tmp/trxgen-KLGd/OneFailure/Tests.cs", failed.File);
        Assert.Equal(9, failed.Line);
        var passing = report.Tests.Where(t => t != failed).ToArray();
        Assert.Equal(2, passing.Length);
        Assert.All(passing, t => { Assert.Equal("passed", t.Outcome); Assert.Null(t.Message); Assert.Null(t.File); Assert.Null(t.Line); });
        Assert.Equal(Counter(trx, "failed"), report.Counted.Failed);
        Assert.False(report.TotalsMismatch);

        // A stack trace path inside the working directory is reported relative to it.
        var relative = TrxParser.ParseFile(SamplePath("one-failure.trx"), "/tmp/trxgen-KLGd");
        Assert.Equal("OneFailure/Tests.cs", Assert.Single(relative.Tests, t => t.Outcome == "failed").File);
    }

    [Fact(DisplayName = "skipped tests are listed as skipped")]
    public void SkippedTestsAreListedAsSkipped()
    {
        var trx = Sample("skipped.trx");
        var expectedSkipped = Results(trx).Where(r => (string)r.Attribute("outcome")! == "NotExecuted")
            .Select(r => (string)r.Attribute("testName")!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, expectedSkipped.Length);

        var report = TrxParser.ParseFile(SamplePath("skipped.trx"));

        Assert.Equal(expectedSkipped, report.Tests.Where(t => t.Outcome == "skipped").Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal("passed", Assert.Single(report.Tests, t => t.Name == "Sample.Skipped.FeatureTests.Works").Outcome);
        // The TRX counts a skipped test as not executed: Skipped = total - executed.
        var skippedCounter = Counter(trx, "total") - Counter(trx, "executed");
        Assert.Equal(skippedCounter, report.Summary!.Skipped);
        Assert.Equal(skippedCounter, report.Counted.Skipped);
        Assert.False(report.TotalsMismatch);
    }

    [Fact(DisplayName = "theory cases are listed individually")]
    public void TheoryCasesAreListedIndividually()
    {
        var report = TrxParser.ParseFile(SamplePath("theory.trx"));

        Assert.Equal(3, report.Tests.Count);
        Assert.Equal(3, report.Tests.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(report.Tests, t => Assert.StartsWith("Sample.Theory.ParserTests.ParsesNumber(text: ", t.Name, StringComparison.Ordinal));
        Assert.Equal("passed", Assert.Single(report.Tests, t => t.Name == "Sample.Theory.ParserTests.ParsesNumber(text: \"1\", expected: 1)").Outcome);
        Assert.Equal("passed", Assert.Single(report.Tests, t => t.Name == "Sample.Theory.ParserTests.ParsesNumber(text: \"42\", expected: 42)").Outcome);
        var failed = Assert.Single(report.Tests, t => t.Name == "Sample.Theory.ParserTests.ParsesNumber(text: \"x\", expected: 0)");
        Assert.Equal("failed", failed.Outcome);
        Assert.NotNull(failed.Message);
        Assert.Equal(new TestTotals(3, 2, 1, 0), report.Summary);
        Assert.False(report.TotalsMismatch);
    }

    [Fact(DisplayName = "missing trx is stated and existing fields kept")]
    public async Task MissingTrxIsStatedAndExistingFieldsKept()
    {
        Assert.Equal(TrxReport.Missing, TrxParser.ParseFile(Path.Combine(work.FullName, "absent.trx")).Status);
        Assert.Equal(TrxReport.Missing, TrxParser.ParseDirectory(Path.Combine(work.FullName, "no-results")).Status);
        Directory.CreateDirectory(Path.Combine(work.FullName, "empty-results"));
        var report = TrxParser.ParseDirectory(Path.Combine(work.FullName, "empty-results"));
        Assert.Equal(TrxReport.Missing, report.Status);
        Assert.Equal("no TRX results were produced", report.Reason);
        Assert.Null(report.Counts);

        foreach (var (exit, counts) in new[] { (0, (TestCounts?)new TestCounts(2, 2, 0, 0)), (1, null) })
        {
            var baseline = await RunTestStep(new ProcessRunResult(exit, counts, "output"));
            var stated = await RunTestStep(new ProcessRunResult(exit, counts, "output") { Trx = report });

            AssertExistingFieldsEqual(baseline, stated);
            var trx = stated["tests"]!["trx"]!;
            Assert.Equal("missing", trx["status"]!.GetValue<string>());
            Assert.Equal("no TRX results were produced", trx["reason"]!.GetValue<string>());
            Assert.Empty(stated["tests"]!["results"]!.AsArray());
            // Without a TRX report the evidence keeps its previous shape.
            Assert.Null(baseline["tests"]!["trx"]);
            Assert.Null(baseline["tests"]!["results"]);
        }
    }

    [Fact(DisplayName = "broken trx is stated without throwing")]
    public async Task BrokenTrxIsStatedWithoutThrowing()
    {
        var broken = File.ReadAllText(SamplePath("all-pass.trx"));
        broken = broken[..(broken.Length / 2)];
        var path = Path.Combine(work.FullName, "broken.trx");
        File.WriteAllText(path, broken);

        var fromText = TrxParser.Parse(broken);
        var fromFile = TrxParser.ParseFile(path);
        var resultsDirectory = Path.Combine(work.FullName, "results");
        Directory.CreateDirectory(resultsDirectory);
        File.WriteAllText(Path.Combine(resultsDirectory, "a.trx"), File.ReadAllText(SamplePath("all-pass.trx")));
        File.WriteAllText(Path.Combine(resultsDirectory, "b.trx"), "<TestRun><Results>");
        var fromDirectory = TrxParser.ParseDirectory(resultsDirectory);

        foreach (var report in new[] { fromText, fromFile, fromDirectory, TrxParser.Parse("<NotATrx />"), TrxParser.Parse("") })
        {
            Assert.Equal(TrxReport.Unreadable, report.Status);
            Assert.StartsWith("the TRX could not be read: ", report.Reason, StringComparison.Ordinal);
            Assert.True(report.Reason!.Length > "the TRX could not be read: ".Length);
            Assert.Null(report.Counts);
        }
        // The tests of the TRX that could be read are kept.
        Assert.Equal(3, fromDirectory.Tests.Count);

        var baseline = await RunTestStep(new ProcessRunResult(0, new TestCounts(3, 3, 0, 0), "output"));
        var stated = await RunTestStep(new ProcessRunResult(0, new TestCounts(3, 3, 0, 0), "output") { Trx = fromFile });
        AssertExistingFieldsEqual(baseline, stated);
        Assert.Equal("passed", stated["result"]!.GetValue<string>());
        Assert.Equal("unreadable", stated["tests"]!["trx"]!["status"]!.GetValue<string>());
        Assert.Equal(fromFile.Reason, stated["tests"]!["trx"]!["reason"]!.GetValue<string>());
    }

    [Fact(DisplayName = "count mismatch is recorded")]
    public async Task CountMismatchIsRecorded()
    {
        var trx = Sample("all-pass.trx");
        Results(trx).First().Remove();

        var report = TrxParser.Parse(trx.ToString());

        Assert.Equal(TrxReport.Read, report.Status);
        Assert.Equal(new TestTotals(3, 3, 0, 0), report.Summary);
        Assert.Equal(new TestTotals(2, 2, 0, 0), report.Counted);
        Assert.True(report.TotalsMismatch);

        var step = await RunTestStep(new ProcessRunResult(0, report.Counts, "output") { Trx = report });
        var status = step["tests"]!["trx"]!;
        Assert.True(status["totalsMismatch"]!.GetValue<bool>());
        Assert.Equal(3, status["summary"]!["total"]!.GetValue<int>());
        Assert.Equal(2, status["counted"]!["total"]!.GetValue<int>());
        Assert.Equal(2, step["tests"]!["results"]!.AsArray().Count);

        // The committed samples have no mismatch.
        foreach (var name in new[] { "all-pass.trx", "one-failure.trx", "skipped.trx", "theory.trx" })
            Assert.False(TrxParser.ParseFile(SamplePath(name)).TotalsMismatch, name);
    }

    // The step evidence with per-test results still validates against docs/evidence-schema.json's step shape.
    [Fact]
    public async Task PerTestEvidenceKeepsTheStepShape()
    {
        var report = TrxParser.ParseFile(SamplePath("one-failure.trx"));
        var step = await RunTestStep(new ProcessRunResult(1, report.Counts, "output") { Trx = report });
        Assert.Equal("failed", step["result"]!.GetValue<string>());
        Assert.Equal(JsonValueKind.Object, step["tests"]!.GetValueKind());
        var results = step["tests"]!["results"]!.AsArray();
        Assert.Equal(3, results.Count);
        var failed = Assert.Single(results, r => r!["outcome"]!.GetValue<string>() == "failed")!;
        Assert.Equal("Sample.OneFailure.OrderTests.DiscountIsApplied", failed["name"]!.GetValue<string>());
        Assert.Equal(9, failed["line"]!.GetValue<int>());
    }
}
