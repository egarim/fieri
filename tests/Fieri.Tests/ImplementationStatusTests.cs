using System.Text.RegularExpressions;
using Xunit;

// T-FIE-55: docs/IMPLEMENTATION-STATUS.md keeps a section for each merged slice listed here. Each section
// records its state, code, test class and a real filtered run; the test file it names must exist; and the
// two slices that touch isolation (T-FIE-39, T-FIE-42) stay marked unreviewed under R-SEC1 (R-EVID1).
// T-FIE-57 adds its own section to the list.
public sealed class ImplementationStatusTests
{
    static readonly string[] Slices = { "37", "38", "39", "41", "42", "46", "47", "49", "50", "53", "57" };
    static readonly string[] Unreviewed = { "39", "42" };

    public static TheoryData<string> SliceIds()
    {
        var data = new TheoryData<string>();
        foreach (var s in Slices) data.Add(s);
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
    public void UnreviewedSlicesSayUnreviewed(string slice)
    {
        Assert.Contains(slice, Unreviewed);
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
}
