using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
namespace Fieri.Core;

// T-FIE-26: a `dotnet test` step lists every test by name with its outcome. The host gives the step
// command a TRX logger and a results directory inside the step's own output folder, then reads the
// TRX file(s) into per-test evidence: full name, outcome, first failure message and file:line from
// the stack trace. The per-test entries are counted again and checked against the TRX ResultSummary
// counters; a difference is recorded as a totals mismatch. A missing or unreadable TRX is stated in
// the evidence; parsing never throws and never changes the step's result, exit code or error.

/// <summary>One test of a TRX file. Message, File and Line are null unless the test failed and the TRX names them.</summary>
public sealed record TestResultEntry(string Name, string Outcome, string? Message, string? File, int? Line);

/// <summary>Test totals: from the TRX ResultSummary counters, or counted from the per-test entries.</summary>
public sealed record TestTotals(int Total, int Passed, int Failed, int Skipped)
{
    public JsonObject ToJson() => new() { ["total"] = Total, ["passed"] = Passed, ["failed"] = Failed, ["skipped"] = Skipped };
}

/// <summary>What the host read from a step's TRX output.</summary>
/// <param name="Status"><see cref="TrxReport.Read"/>, <see cref="TrxReport.Missing"/> or <see cref="TrxReport.Unreadable"/>.</param>
/// <param name="Reason">A sentence stating why no results were read; null when <paramref name="Status"/> is read.</param>
/// <param name="Tests">Every test, one entry per test result (one per theory case).</param>
/// <param name="Summary">The summed ResultSummary counters; null when no TRX was read.</param>
/// <param name="Counted">Totals counted from <paramref name="Tests"/>.</param>
public sealed record TrxReport(string Status, string? Reason, IReadOnlyList<TestResultEntry> Tests, TestTotals? Summary, TestTotals Counted)
{
    public const string Read = "read";
    public const string Missing = "missing";
    public const string Unreadable = "unreadable";
    public const string NoTrxProduced = "no TRX results were produced";

    public bool TotalsMismatch => Summary is not null && Summary != Counted;

    /// <summary>The counts the step reports; null unless every TRX file was read.</summary>
    public TestCounts? Counts => Status == Read && Summary is { } s ? new TestCounts(s.Total, s.Passed, s.Failed, s.Skipped) : null;

    public static TrxReport NotProduced() => new(Missing, NoTrxProduced, [], null, new TestTotals(0, 0, 0, 0));

    /// <summary>The <c>trx</c> object added to a test step's <c>tests</c> evidence.</summary>
    public JsonObject StatusJson() => new()
    {
        ["status"] = Status,
        ["reason"] = Reason,
        ["summary"] = Summary?.ToJson(),
        ["counted"] = Counted.ToJson(),
        ["totalsMismatch"] = TotalsMismatch,
    };

    /// <summary>The <c>results</c> array added to a test step's <c>tests</c> evidence.</summary>
    public JsonArray ResultsJson()
    {
        var array = new JsonArray();
        foreach (var test in Tests)
            array.Add(new JsonObject
            {
                ["name"] = test.Name, ["outcome"] = test.Outcome, ["message"] = test.Message, ["file"] = test.File, ["line"] = test.Line,
            });
        return array;
    }
}

public static class TrxParser
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Skipped = "skipped";

    static readonly HashSet<string> FailedOutcomes = new(StringComparer.OrdinalIgnoreCase) { "Failed", "Error", "Timeout", "Aborted" };
    static readonly HashSet<string> SkippedOutcomes = new(StringComparer.OrdinalIgnoreCase) { "NotExecuted", "Inconclusive", "NotRunnable", "Pending", "Disconnected" };
    // "   at Namespace.Class.Method() in /path/File.cs:line 14"
    static readonly Regex StackFrame = new(@"^\s*at\s+(?<method>.+?)\s+in\s+(?<file>.+?):line\s+(?<line>\d+)\s*$", RegexOptions.CultureInvariant);

    /// <summary>Maps a TRX outcome to passed, failed or skipped; any other outcome is kept in lower case.</summary>
    public static string Outcome(string? trxOutcome) =>
        string.Equals(trxOutcome, "Passed", StringComparison.OrdinalIgnoreCase) ? Passed
        : FailedOutcomes.Contains(trxOutcome ?? "") ? Failed
        : SkippedOutcomes.Contains(trxOutcome ?? "") ? Skipped
        : (trxOutcome ?? "").ToLowerInvariant();

    /// <summary>Parses one TRX document. Never throws: malformed XML gives an unreadable report with a reason.</summary>
    public static TrxReport Parse(string trxXml, string? workingDirectory = null)
    {
        try { return ParseCore(trxXml, workingDirectory); }
        catch (XmlException ex) { return Unreadable($"the TRX could not be read: {ex.Message}"); }
        catch (FormatException ex) { return Unreadable($"the TRX could not be read: {ex.Message}"); }
    }

    /// <summary>Reads one TRX file; a missing file is stated, an unreadable one is stated with a reason.</summary>
    public static TrxReport ParseFile(string? path, string? workingDirectory = null)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return TrxReport.NotProduced();
        try { return Parse(File.ReadAllText(path), workingDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unreadable($"the TRX could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads every TRX file under <paramref name="resultsDirectory"/> (one per test project) into one report.
    /// No file gives a missing report; any unreadable file makes the whole report unreadable, keeping the
    /// tests of the files that were read.
    /// </summary>
    public static TrxReport ParseDirectory(string? resultsDirectory, string? workingDirectory = null)
    {
        string[] files;
        try
        {
            files = resultsDirectory is not null && Directory.Exists(resultsDirectory)
                ? Directory.GetFiles(resultsDirectory, "*.trx", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unreadable($"the TRX could not be read: {ex.Message}");
        }
        if (files.Length == 0) return TrxReport.NotProduced();
        return Merge(files.Select(f => ParseFile(f, workingDirectory)).ToList());
    }

    /// <summary>Combines the reports of several TRX files.</summary>
    public static TrxReport Merge(IReadOnlyList<TrxReport> reports)
    {
        if (reports.Count == 0) return TrxReport.NotProduced();
        if (reports.Count == 1) return reports[0];
        var tests = reports.SelectMany(r => r.Tests).ToList();
        var failed = reports.FirstOrDefault(r => r.Status != TrxReport.Read);
        var summaries = reports.Where(r => r.Summary is not null).Select(r => r.Summary!).ToList();
        TestTotals? summary = summaries.Count == 0 ? null : summaries.Aggregate((a, b) => new(a.Total + b.Total, a.Passed + b.Passed, a.Failed + b.Failed, a.Skipped + b.Skipped));
        return new TrxReport(failed?.Status ?? TrxReport.Read, failed?.Reason, tests, summary, Count(tests));
    }

    static TrxReport Unreadable(string reason) => new(TrxReport.Unreadable, reason, [], null, new TestTotals(0, 0, 0, 0));

    static TrxReport ParseCore(string trxXml, string? workingDirectory)
    {
        using var reader = XmlReader.Create(new StringReader(trxXml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = XDocument.Load(reader);
        if (document.Root?.Name.LocalName != "TestRun") throw new FormatException("the root element is not TestRun.");
        var counters = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "Counters" && e.Parent?.Name.LocalName == "ResultSummary")
            ?? throw new FormatException("it has no ResultSummary Counters element.");

        var classes = new Dictionary<string, (string ClassName, string Method)>(StringComparer.OrdinalIgnoreCase);
        foreach (var unitTest in document.Descendants().Where(e => e.Name.LocalName == "UnitTest"))
        {
            var id = (string?)unitTest.Attribute("id");
            var method = unitTest.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod");
            var className = (string?)method?.Attribute("className");
            var name = (string?)method?.Attribute("name");
            if (id is null || string.IsNullOrEmpty(className) || string.IsNullOrEmpty(name)) continue;
            var comma = className.IndexOf(',', StringComparison.Ordinal);
            if (comma >= 0) className = className[..comma].Trim();
            classes[id] = (className, name);
        }

        var tests = new List<TestResultEntry>();
        var results = document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"
            && !e.Ancestors().Any(a => a.Name.LocalName == "InnerResults"));
        foreach (var result in results)
        {
            var testId = (string?)result.Attribute("testId");
            var definition = testId is not null && classes.TryGetValue(testId, out var d) ? d : ((string ClassName, string Method)?)null;
            var name = FullName((string?)result.Attribute("testName"), definition);
            var outcome = Outcome((string?)result.Attribute("outcome"));
            string? message = null, file = null;
            int? line = null;
            if (outcome == Failed)
            {
                var error = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "ErrorInfo");
                message = error?.Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value;
                var stack = error?.Elements().FirstOrDefault(e => e.Name.LocalName == "StackTrace")?.Value;
                (file, line) = Location(stack, definition?.Method, workingDirectory);
            }
            tests.Add(new TestResultEntry(name, outcome, message, file, line));
        }

        int Read(string attribute) => int.TryParse((string?)counters.Attribute(attribute), out var v) ? v : 0;
        var total = Read("total");
        var summary = new TestTotals(total, Read("passed"), Read("failed") + Read("error") + Read("timeout") + Read("aborted"),
            Math.Max(0, total - Read("executed")));
        return new TrxReport(TrxReport.Read, null, tests, summary, Count(tests));
    }

    static TestTotals Count(IReadOnlyCollection<TestResultEntry> tests) => new(
        tests.Count, tests.Count(t => t.Outcome == Passed), tests.Count(t => t.Outcome == Failed), tests.Count(t => t.Outcome == Skipped));

    // The result's testName carries theory parameters ("Ns.Class.Method(x: 1)"); it is prefixed with the
    // class name when the runner reports the method name alone.
    static string FullName(string? testName, (string ClassName, string Method)? definition)
    {
        if (string.IsNullOrEmpty(testName))
            return definition is { } d ? d.ClassName + "." + d.Method : "";
        if (definition is { } def && !testName.StartsWith(def.ClassName + ".", StringComparison.Ordinal) && testName.StartsWith(def.Method, StringComparison.Ordinal))
            return def.ClassName + "." + testName;
        return testName;
    }

    // The test method's own frame names the assertion line; the first frame with a source line is the fallback.
    static (string? File, int? Line) Location(string? stackTrace, string? method, string? workingDirectory)
    {
        if (string.IsNullOrEmpty(stackTrace)) return (null, null);
        (string File, int Line)? first = null;
        foreach (var raw in stackTrace.Split('\n'))
        {
            var frame = StackFrame.Match(raw.TrimEnd('\r'));
            if (!frame.Success || !int.TryParse(frame.Groups["line"].Value, out var number)) continue;
            var location = (Relative(frame.Groups["file"].Value.Trim(), workingDirectory), number);
            if (method is not null && MethodName(frame.Groups["method"].Value) == method) return location;
            first ??= location;
        }
        return first is { } f ? (f.File, f.Line) : (null, null);
    }

    static string MethodName(string frameMethod)
    {
        var paren = frameMethod.IndexOf('(', StringComparison.Ordinal);
        var qualified = (paren >= 0 ? frameMethod[..paren] : frameMethod).Trim();
        var dot = qualified.LastIndexOf('.');
        return dot >= 0 ? qualified[(dot + 1)..] : qualified;
    }

    static string Relative(string path, string? workingDirectory)
    {
        var result = path;
        if (workingDirectory is not null && Path.IsPathRooted(path))
        {
            var root = Path.GetFullPath(workingDirectory);
            var full = Path.GetFullPath(path);
            if (ProcessPolicy.IsInside(root, full)) result = Path.GetRelativePath(root, full);
        }
        return result.Replace('\\', '/');
    }
}

/// <summary>Where a <c>dotnet test</c> step's TRX goes: a results directory inside the step's own output folder.</summary>
public static class TestResultsLayout
{
    public const string ResultsFolderName = "TestResults";
    public const string TrxLogFilePrefix = "fieri";

    /// <summary>The results directory of a step: <c>&lt;step output folder&gt;/TestResults</c>.</summary>
    public static string ResultsDirectory(string stepOutputFolder) =>
        Path.Combine(Path.GetFullPath(stepOutputFolder), ResultsFolderName);

    /// <summary>
    /// The full argv of the step command. A test step gets <c>--logger trx;LogFilePrefix=fieri</c> and
    /// <c>--results-directory</c> under <paramref name="stepOutputFolder"/>: the TRX logger writes its file
    /// (one per test project, named by the prefix, framework and time) into that directory. Every other
    /// step's argv is returned unchanged.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(ProcessInvocation invocation, string? stepOutputFolder)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!invocation.IsTest || stepOutputFolder is null) return invocation.Argv.ToArray();
        return [.. invocation.Argv, "--logger", "trx;LogFilePrefix=" + TrxLogFilePrefix, "--results-directory", ResultsDirectory(stepOutputFolder)];
    }
}
