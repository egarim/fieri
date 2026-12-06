using Fieri.Core;
using Xunit;

// T-FIE-29 AC4: TAP output (node --test with the TAP reporter) is read into one entry per test line, with the
// outcome the line states. tests/Fixtures/TestRuns/mixed.tap is real `node --test --test-reporter=tap` output
// (node 22) of two files with a passing, a failing and a skipped test and a describe block.
public sealed class TapResultParserTests
{
    internal static string Fixture(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Fieri.slnx")))
                return File.ReadAllText(Path.Combine(d.FullName, "tests", "Fixtures", "TestRuns", name));
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    [Fact]
    public void MixedTap_YieldsEachTestWithItsOutcome()
    {
        var tests = TapResultParser.Parse(Fixture("mixed.tap"));
        Assert.Equal(
            [
                ("adds numbers", "passed"),
                ("subtracts numbers", "failed"),
                ("skips on windows", "skipped"),
                ("reads a line", "passed"),
                ("rejects junk", "failed"),
            ],
            tests.Select(t => (t.Name, t.Outcome)).ToArray());
        // node reports "# tests 5": the describe block "parser" is a suite, not a test.
        Assert.DoesNotContain(tests, t => t.Name == "parser");
    }

    [Theory]
    [InlineData("")]
    [InlineData("1..0")]
    [InlineData("TAP version 13\n1..0 # no tests\n# tests 0\n# pass 0")]
    [InlineData("# Subtest: nothing\n  ---\n  ok 1 - inside yaml is not a test\n  ...\n1..0")]
    public void PlanWithNoTapLines_YieldsEmptyList(string output) =>
        Assert.Empty(TapResultParser.Parse(output));

    [Fact]
    public void NullOutput_YieldsEmptyList() => Assert.Empty(TapResultParser.Parse(null));

    [Fact]
    public void Directives_AndUnnamedLines_AreRead()
    {
        var tests = TapResultParser.Parse("ok 1 - a\r\nnot ok 2 - b # TODO later\nok 3\nnot ok 4 - c \\# not a directive\nnotok 5 - junk\nokay");
        Assert.Equal(
            [("a", "passed"), ("b", "skipped"), ("test 3", "passed"), ("c # not a directive", "failed")],
            tests.Select(t => (t.Name, t.Outcome)).ToArray());
    }
}
