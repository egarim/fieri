using Fieri.Core;
using Xunit;

// T-FIE-29 AC5: `python3 -m unittest -v` output is read into one entry per test, named by its dotted name, with
// the outcome unittest printed. tests/Fixtures/TestRuns/unittest-mixed.txt is real Python 3.12 output with a
// passing, failing, erroring, skipped and docstring test.
public sealed class UnittestResultParserTests
{
    [Fact]
    public void MixedOutput_YieldsDottedNamesAndOutcomes_AndRanCountMatches()
    {
        var report = UnittestResultParser.Parse(TapResultParserTests.Fixture("unittest-mixed.txt"));
        Assert.Equal(
            [
                ("tests.test_sample.OtherTests.test_ok", "passed"),
                ("tests.test_sample.SampleTests.test_add", "passed"),
                ("tests.test_sample.SampleTests.test_doc", "passed"),
                ("tests.test_sample.SampleTests.test_error", "errored"),
                ("tests.test_sample.SampleTests.test_fail", "failed"),
                ("tests.test_sample.SampleTests.test_skip", "skipped"),
            ],
            report.Tests.Select(t => (t.Name, t.Outcome)).ToArray());
        Assert.Equal(6, report.RanCount);
        Assert.Equal(report.Tests.Count, report.RanCount);
        // "FAILED (failures=1, errors=1, skipped=1)": errored counts as failed in the totals.
        Assert.Equal(new TestCounts(6, 3, 2, 1), report.Counts);
    }

    [Fact]
    public void OlderPythonFormat_AppendsTheMethodName()
    {
        var report = UnittestResultParser.Parse(
            "test_a (pkg.test_mod.Cases) ... ok\ntest_b (pkg.test_mod.Cases) ... expected failure\ntest_c (pkg.test_mod.Cases) ... unexpected success\n" +
            "----------------------------------------------------------------------\nRan 3 tests in 0.001s\n\nFAILED (unexpected successes=1)");
        Assert.Equal(
            [("pkg.test_mod.Cases.test_a", "passed"), ("pkg.test_mod.Cases.test_b", "passed"), ("pkg.test_mod.Cases.test_c", "failed")],
            report.Tests.Select(t => (t.Name, t.Outcome)).ToArray());
        Assert.Equal(3, report.RanCount);
    }

    [Fact]
    public void DetailSection_IsNotCountedTwice()
    {
        var report = UnittestResultParser.Parse(TapResultParserTests.Fixture("unittest-mixed.txt"));
        Assert.Single(report.Tests, t => t.Name.EndsWith(".test_fail", StringComparison.Ordinal));
        Assert.Single(report.Tests, t => t.Name.EndsWith(".test_error", StringComparison.Ordinal));
    }

    [Fact]
    public void NoTests_YieldsEmptyReport()
    {
        var report = UnittestResultParser.Parse("\n----------------------------------------------------------------------\nRan 0 tests in 0.000s\n\nNO TESTS RAN");
        Assert.Empty(report.Tests);
        Assert.Equal(0, report.RanCount);
        Assert.Empty(UnittestResultParser.Parse(null).Tests);
    }
}
