using Xunit;

// REQ-1 / T-FIE-06: build and test hygiene of the repository itself.
public sealed class RepositoryHygieneTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string[] Lines(string relative) =>
        File.ReadAllLines(Path.Combine(RepoRoot(), relative)).Select(l => l.Trim()).ToArray();

    [Theory]
    [InlineData("bin")]
    [InlineData("obj")]
    public void GitignoreExcludesBuildOutput(string folder)
    {
        var lines = Lines(".gitignore");
        Assert.Contains(lines, l => l == folder + "/" || l == "/" + folder + "/" || l == folder || l == "/" + folder);
    }

    [Theory]
    [InlineData("dotnet restore Fieri.slnx")]
    [InlineData("dotnet build Fieri.slnx -c Release")]
    [InlineData("dotnet test Fieri.slnx -c Release")]
    public void ImplementationStatusRecordsCommand(string command) =>
        Assert.Contains(command, File.ReadAllText(Path.Combine(RepoRoot(), "docs", "IMPLEMENTATION-STATUS.md")));

    [Fact]
    public void ImplementationStatusRecordsSdkCommitAndCounts()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "IMPLEMENTATION-STATUS.md"));
        Assert.Matches(@"SDK[^\n]*\b\d+\.\d+\.\d+", text);
        Assert.Matches(@"[Cc]ommit[^\n]*\b[0-9a-f]{7,40}\b", text);
        Assert.Matches(@"Passed:\s*\d+", text);
        Assert.Matches(@"Failed:\s*0\b", text);
        Assert.Matches(@"Skipped:\s*0\b", text);
    }
}
