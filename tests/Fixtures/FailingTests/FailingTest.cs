using Xunit;

// T-FIE-07 fixture: one passing and one deliberately failing test.
public sealed class FixtureTests
{
    [Fact]
    public void Passes() => Assert.True(true);

    [Fact]
    public void FailsOnPurpose() => Assert.Fail("This fixture test fails on purpose.");
}
