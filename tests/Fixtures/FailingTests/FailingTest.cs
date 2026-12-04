using Xunit;

namespace FailingTests;

// T-FIE-07 fixture: one passing and one deliberately failing test.
// T-FIE-20: the failing test's fully qualified name is FailingTests.FailingTest.AlwaysFails, and its
// assertion is on a known line of this file, so evidence can name the test and the assertion location.
public sealed class FailingTest
{
    [Fact]
    public void Passes() => Assert.True(true);

    [Fact]
    public void AlwaysFails()
    {
        Assert.Fail("This fixture test fails on purpose.");
    }
}
