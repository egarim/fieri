using System.Text.RegularExpressions;
using Xunit;

namespace Fieri.Tests;

// T-FIE-55: docs/IMPLEMENTATION-STATUS.md keeps a section for each merged slice listed here. Each section
// records its state, code, test class and a real filtered run; the test file it names must exist; and the
// two slices that touch isolation (T-FIE-39, T-FIE-42) stay marked unreviewed under R-SEC1 (R-EVID1).
// T-FIE-57 adds its own section to the list. T-FIE-70 adds the second catch-up (51, 54, 56, 58, 59, 67),
// keeps T-FIE-59 unreviewed under R-SEC1, and checks docs/HANDOVER-STATUS-CATCHUP.md.
public sealed class ImplementationStatusTests
{
    static readonly string[] ExpectedSlices =
        { "37", "38", "39", "41", "42", "46", "47", "49", "50", "53", "57", "51", "54", "56", "58", "59", "67" };
    static readonly string[] UnreviewedSlices = { "39", "42", "59" };
    static readonly string[] CatchupSlices = { "51", "54", "56", "58", "59", "67" };

    public static TheoryData<string> SliceIds()
    {
        var data = new TheoryData<string>();
        foreach (var s in ExpectedSlices) data.Add(s);
        return data;
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string[] StatusLines() =>
        File.ReadAllLines(Path.Combine(RepoRoot(), "docs", "IMPLEMENTATION-STATUS.md"));

    static Regex Heading(string slice) => new(@"^## T-FIE-" + slice + @"(?!\d)", RegexOptions.CultureInvariant);

    // The body of the '## T-FIE-nn' section: every line after the heading up to the next '## ' heading.
    // Fails with the slice id when the heading is missing.
    static string[] Section(string slice)
    {
        var lines = StatusLines();
        var heading = Heading(slice);
        var start = Array.FindIndex(lines, l => heading.IsMatch(l));
        Assert.True(start >= 0, $"T-FIE-{slice}: no '## T-FIE-{slice}' heading in docs/IMPLEMENTATION-STATUS.md");
        var end = Array.FindIndex(lines, start + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
        if (end < 0) end = lines.Length;
        return lines[(start + 1)..end];
    }

    static string? Line(string[] section, string label) =>
        section.FirstOrDefault(l => l.TrimStart('-', ' ').StartsWith(label, StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(SliceIds))]
    public void EveryListedSliceHasASection(string slice)
    {
        var lines = StatusLines();
        var heading = Heading(slice);
        var count = lines.Count(l => heading.IsMatch(l));
        Assert.True(count == 1,
            $"T-FIE-{slice}: expected exactly one '## T-FIE-{slice}' heading in docs/IMPLEMENTATION-STATUS.md, found {count}");

        var section = Section(slice);
        Assert.True(Line(section, "State:") is not null, $"T-FIE-{slice}: section has no 'State:' line");
        Assert.True(Line(section, "Code:") is not null, $"T-FIE-{slice}: section has no 'Code:' line");
        var run = section.Where(l => l.TrimStart('-', ' ').StartsWith("Run:", StringComparison.Ordinal)).ToArray();
        Assert.True(run.Length > 0, $"T-FIE-{slice}: section has no 'Run:' line");
        Assert.True(run.Any(l => Regex.IsMatch(l, @"\b[Pp]assed:?\s*\d+")),
            $"T-FIE-{slice}: no 'Run:' line records a passed count");
    }

    [Theory]
    [MemberData(nameof(SliceIds))]
    public void EachSectionNamesAnExistingTestFile(string slice)
    {
        var section = Section(slice);
        var tests = Line(section, "Tests:");
        Assert.True(tests is not null, $"T-FIE-{slice}: section has no 'Tests:' line");
        var match = Regex.Match(tests!, @"\b[A-Z][A-Za-z0-9_]*Tests\b");
        Assert.True(match.Success, $"T-FIE-{slice}: the 'Tests:' line names no test class: {tests}");

        var relative = Path.Combine("tests", "Fieri.Tests", match.Value + ".cs");
        Assert.True(File.Exists(Path.Combine(RepoRoot(), relative)),
            $"T-FIE-{slice}: the 'Tests:' line names {match.Value}, but {relative.Replace('\\', '/')} does not exist");
    }

    [Theory]
    [InlineData("39")]
    [InlineData("42")]
    [InlineData("59")]
    public void UnreviewedSlicesSayUnreviewed(string slice)
    {
        Assert.Contains(slice, UnreviewedSlices);
        var section = Section(slice);
        var body = string.Join("\n", section);
        Assert.True(Regex.IsMatch(body, @"\bunreviewed\b", RegexOptions.IgnoreCase),
            $"T-FIE-{slice}: section no longer says 'unreviewed'");
        Assert.True(body.Contains("R-SEC1", StringComparison.Ordinal),
            $"T-FIE-{slice}: section no longer cites R-SEC1");

        var state = Line(section, "State:");
        Assert.True(state is not null, $"T-FIE-{slice}: section has no 'State:' line");
        // 'unverified' is allowed; the words 'verified' and 'benchmarked' are not, in any phrasing.
        Assert.False(Regex.IsMatch(state!, @"\b(verified|benchmarked)\b", RegexOptions.IgnoreCase),
            $"T-FIE-{slice}: the state line names verified or benchmarked: {state}");
    }

    // T-FIE-70: the expected slice list holds each catch-up slice exactly once.
    [Fact]
    public void Slices()
    {
        foreach (var slice in CatchupSlices)
        {
            var count = ExpectedSlices.Count(s => s == slice);
            Assert.True(count == 1, $"T-FIE-{slice}: expected exactly once in the slice list, found {count}");
        }
        Assert.Equal(ExpectedSlices.Length, ExpectedSlices.Distinct().Count());
    }

    // T-FIE-70: T-FIE-59 (the Seatbelt sandbox) is on the unreviewed list.
    [Fact]
    public void Unreviewed()
    {
        Assert.Contains("59", UnreviewedSlices);
        Assert.Contains("59", ExpectedSlices);
    }

    static readonly string[] CatchupLabels = { "State:", "Code:", "Tests:", "Run:" };

    // The text after the label on the first line of the section that starts with it, or null.
    static string? Value(string[] section, string label)
    {
        var line = Line(section, label);
        return line?.TrimStart('-', ' ')[label.Length..].Trim();
    }

    // T-FIE-70: each catch-up slice has one heading, and under it non-empty State, Code, Tests and Run lines.
    [Fact]
    public void CatchupSections()
    {
        var lines = StatusLines();
        foreach (var slice in CatchupSlices)
        {
            Assert.True(lines.Count(l => Heading(slice).IsMatch(l)) == 1,
                $"T-FIE-{slice}: expected exactly one '## T-FIE-{slice}' heading");
            var section = Section(slice);
            foreach (var label in CatchupLabels)
            {
                var value = Value(section, label);
                Assert.True(!string.IsNullOrWhiteSpace(value),
                    $"T-FIE-{slice}: no non-empty '{label}' line under '## T-FIE-{slice}'");
            }
        }
    }

    static readonly Regex PassedCount =
        new(@"\bpassed\b:?\s*\d+|\d+\s+passed\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // T-FIE-70: each catch-up Run: line records a passed count ("Passed: 12" or "12 passed").
    [Fact]
    public void CatchupRunLines()
    {
        foreach (var slice in CatchupSlices)
        {
            var run = Line(Section(slice), "Run:");
            Assert.True(run is not null, $"T-FIE-{slice}: section has no 'Run:' line");
            Assert.True(PassedCount.IsMatch(run!), $"T-FIE-{slice}: the 'Run:' line has no passed count: {run}");
        }
    }

    [Theory]
    [InlineData("Run: Passed: 12, Failed: 0", true)]
    [InlineData("Run: 12 passed, 0 failed", true)]
    [InlineData("Run: passed", false)]
    [InlineData("Run: not run", false)]
    public void CatchupRunLinePattern(string line, bool expected) => Assert.Equal(expected, PassedCount.IsMatch(line));

    // T-FIE-70: T-FIE-59 says unreviewed under R-SEC1 on its State: line, and no catch-up State: line says verified.
    [Fact]
    public void CatchupStatesAreTruthful()
    {
        var state59 = Line(Section("59"), "State:");
        Assert.True(state59 is not null, "T-FIE-59: section has no 'State:' line");
        Assert.True(Regex.IsMatch(state59!, @"\bunreviewed\b", RegexOptions.IgnoreCase),
            $"T-FIE-59: the state line does not say unreviewed: {state59}");
        Assert.True(state59!.Contains("R-SEC1", StringComparison.Ordinal),
            $"T-FIE-59: the state line does not cite R-SEC1: {state59}");

        foreach (var slice in CatchupSlices)
        {
            var states = Section(slice).Where(l => l.TrimStart('-', ' ').StartsWith("State:", StringComparison.Ordinal));
            foreach (var state in states)
                Assert.False(Regex.IsMatch(state, @"\bverified\b", RegexOptions.IgnoreCase),
                    $"T-FIE-{slice}: a state line says verified: {state}");
        }
    }

    // T-FIE-70: the handover for the catch-up exists and names all six slices.
    [Fact]
    public void HandoverCatchupDoc()
    {
        var path = Path.Combine(RepoRoot(), "docs", "HANDOVER-STATUS-CATCHUP.md");
        Assert.True(File.Exists(path), "docs/HANDOVER-STATUS-CATCHUP.md does not exist");
        var text = File.ReadAllText(path);
        foreach (var slice in CatchupSlices)
            Assert.True(text.Contains("T-FIE-" + slice, StringComparison.Ordinal),
                $"docs/HANDOVER-STATUS-CATCHUP.md does not mention T-FIE-{slice}");
    }
}
