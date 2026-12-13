using Fieri.Cli;
using Xunit;

namespace Fieri.Tests;

// T-FIE-67: `fieri matrix-row` turns the JSON report written by scripts/verify.sh and scripts/verify.ps1 into one
// docs/VERIFICATION-MATRIX.md row. It only reads the report; the counts are copied, never computed or filled in.
public sealed class MatrixRowTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("fieri-matrix-row-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch (IOException) { }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    const string ValidReport = """
        {
          "schemaVersion": 1,
          "platform": "linux-x64",
          "os": "Linux",
          "arch": "x86_64",
          "status": "passed",
          "sdk": "8.0.100",
          "commit": "abc1234",
          "commands": [
            { "command": "dotnet restore Fieri.slnx", "exitCode": 0 },
            { "command": "dotnet build Fieri.slnx -c Release --no-restore", "exitCode": 0 },
            { "command": "dotnet test Fieri.slnx -c Release --no-build", "exitCode": 0 }
          ],
          "tests": { "passed": 12, "failed": 0, "skipped": 1, "total": 13 }
        }
        """;

    // AC1
    [Fact]
    public void Parse_ValidVerifyReport_PopulatesAllFields()
    {
        var row = MatrixRow.Parse(ValidReport, "report.json");
        Assert.Equal(1, row.SchemaVersion);
        Assert.Equal("linux-x64", row.Platform);
        Assert.Equal("passed", row.Status);
        Assert.Equal("8.0.100", row.Sdk);
        Assert.Equal("abc1234", row.Commit);
        Assert.Equal(12, row.Passed);
        Assert.Equal(0, row.Failed);
        Assert.Equal(1, row.Skipped);
        Assert.Equal(13, row.Total);
    }

    // AC2
    [Fact]
    public void Render_CompletedLinuxX64Row_ReturnsExpectedMarkdown()
    {
        var row = new MatrixRow(1, "linux-x64", "passed", "8.0.100", "abc1234", 12, 0, 1, 13);
        Assert.Equal("| linux-x64 | passed | 8.0.100 | abc1234 | 12 passed, 1 skipped, 0 failed |", row.Render());
    }

    // AC3
    [Fact]
    public void Render_EscapesPipesInPlatformAndStatus()
    {
        var line = new MatrixRow(1, "linux|arm64", "pass|fail", "8.0.100", "abc1234", 12, 0, 1, 13).Render();
        Assert.Equal(@"| linux\|arm64 | pass\|fail | 8.0.100 | abc1234 | 12 passed, 1 skipped, 0 failed |", line);
        // Every unescaped pipe is a cell border: 5 cells means 6 borders.
        var borders = 0;
        for (var i = 0; i < line.Length; i++)
            if (line[i] == '|' && (i == 0 || line[i - 1] != '\\')) borders++;
        Assert.Equal(6, borders);
    }

    // AC4
    [Fact]
    public void Parse_InvalidJson_ThrowsMatrixRowParseException()
    {
        var path = Path.Combine(directory, "verify-report.json");
        File.WriteAllText(path, "{ \"schemaVersion\": 1, \"platform\": ");
        var fromFile = Assert.Throws<MatrixRowParseException>(() => MatrixRow.Load(path));
        Assert.Contains(path, fromFile.Message, StringComparison.Ordinal);
        Assert.Contains("invalid JSON", fromFile.Message, StringComparison.Ordinal);

        var fromText = Assert.Throws<MatrixRowParseException>(() => MatrixRow.Parse("not json", "artifacts/verify-report.json"));
        Assert.Contains("artifacts/verify-report.json", fromText.Message, StringComparison.Ordinal);
        Assert.Contains("invalid JSON", fromText.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{ "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": 1, "failed": 0, "skipped": 0, "total": 1 } }""")]
    [InlineData("""{ "schemaVersion": 2, "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": 1, "failed": 0, "skipped": 0, "total": 1 } }""")]
    [InlineData("""{ "schemaVersion": 1, "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": 1, "failed": 0, "skipped": 0, "total": 1 } }""")]
    [InlineData("""{ "schemaVersion": 1, "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234" }""")]
    [InlineData("""{ "schemaVersion": 1, "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": 1, "failed": 0, "skipped": 0 } }""")]
    [InlineData("""{ "schemaVersion": 1, "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": -1, "failed": 0, "skipped": 0, "total": -1 } }""")]
    [InlineData("""{ "schemaVersion": 1, "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": 12, "failed": 0, "skipped": 1, "total": 99 } }""")]
    [InlineData("""{ "schemaVersion": 1, "platform": "linux-x64", "status": "passed", "sdk": "8.0.100", "commit": "abc1234", "tests": { "passed": 12, "failed": null, "skipped": 1, "total": 13 } }""")]
    public void Parse_NotAVerifyReport_ThrowsMatrixRowParseExceptionNamingTheReport(string json)
    {
        var ex = Assert.Throws<MatrixRowParseException>(() => MatrixRow.Parse(json, "some/report.json"));
        Assert.StartsWith("some/report.json: ", ex.Message, StringComparison.Ordinal);
    }

    // A report written after restore or build failed carries null counts; the row says so instead of inventing numbers.
    [Fact]
    public void Render_ReportWithoutTestCounts_SaysNoTestResults()
    {
        var row = MatrixRow.Parse("""
            { "schemaVersion": 1, "platform": "macos-arm64", "status": "failed", "sdk": "10.0.100", "commit": "def5678",
              "commands": [ { "command": "dotnet restore Fieri.slnx", "exitCode": 1 } ],
              "tests": { "passed": null, "failed": null, "skipped": null, "total": null } }
            """);
        Assert.Null(row.Total);
        Assert.Equal("| macos-arm64 | failed | 10.0.100 | def5678 | no test results |", row.Render());
    }

    [Fact]
    public async Task Cli_PrintsTheRowForAReport()
    {
        File.WriteAllText(Path.Combine(directory, "r.json"), ValidReport);
        var (code, stdout, stderr) = await Run(["matrix-row", "r.json"]);
        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        Assert.Equal("| linux-x64 | passed | 8.0.100 | abc1234 | 12 passed, 1 skipped, 0 failed |", stdout.TrimEnd());
    }

    [Fact]
    public async Task Cli_DefaultsToArtifactsVerifyReportAndCanPrintTheHeader()
    {
        Directory.CreateDirectory(Path.Combine(directory, "artifacts"));
        File.WriteAllText(Path.Combine(directory, "artifacts", "verify-report.json"), ValidReport);
        var (code, stdout, _) = await Run(["matrix-row", "--header"]);
        Assert.Equal(0, code);
        var lines = stdout.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(["| Platform | Status | SDK | Commit | Tests |", "| --- | --- | --- | --- | --- |",
            "| linux-x64 | passed | 8.0.100 | abc1234 | 12 passed, 1 skipped, 0 failed |"], lines);
    }

    [Fact]
    public async Task Cli_InvalidReportExitsTwoNamingThePath()
    {
        File.WriteAllText(Path.Combine(directory, "bad.json"), "{");
        var (code, stdout, stderr) = await Run(["matrix-row", "bad.json"]);
        Assert.Equal(2, code);
        Assert.Equal("", stdout);
        Assert.Contains(Path.Combine(directory, "bad.json"), stderr, StringComparison.Ordinal);
        Assert.Contains("invalid JSON", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("matrix-row", "--bogus")]
    [InlineData("matrix-row", "a.json", "b.json")]
    public async Task Cli_BadArgumentsExitTwoWithUsage(params string[] args)
    {
        var (code, _, stderr) = await Run(args);
        Assert.Equal(2, code);
        Assert.Contains("Usage: fieri matrix-row", stderr, StringComparison.Ordinal);
    }

    // AC5 (reviewer reads the scripts; this keeps the field names and output path from drifting).
    [Theory]
    [InlineData("verify.sh")]
    [InlineData("verify.ps1")]
    public void VerifyScripts_WriteTheReportWithEveryField(string script)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", script));
        Assert.Contains("verify-report.json", text, StringComparison.Ordinal);
        Assert.Contains("artifacts", text, StringComparison.Ordinal);
        foreach (var field in new[] { "schemaVersion", "platform", "status", "sdk", "commit", "commands", "tests", "passed", "failed", "skipped", "total" })
            Assert.Contains(field, text, StringComparison.Ordinal);
    }

    // AC6: the matrix holds the real report (as a JSON block, since scripts/pack.sh deletes artifacts/ in every test run)
    // and the row generated from it, and every other platform is unverified, not passed.
    [Fact]
    public void VerificationMatrix_HoldsTheGeneratedRowAndMarksOtherPlatformsUnverified()
    {
        var path = Path.Combine(RepoRoot(), "docs", "VERIFICATION-MATRIX.md");
        var text = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        var section = text.IndexOf("## Rows generated from verify reports (T-FIE-67)", StringComparison.Ordinal);
        Assert.True(section >= 0, "VERIFICATION-MATRIX.md has no T-FIE-67 section.");
        var start = text.IndexOf("```json\n", section, StringComparison.Ordinal);
        Assert.True(start >= 0, "The T-FIE-67 section embeds no report.");
        start += "```json\n".Length;
        var end = text.IndexOf("\n```", start, StringComparison.Ordinal);
        var row = MatrixRow.Parse(text[start..end], path);
        Assert.Equal("passed", row.Status);
        var lines = text.Split('\n');
        Assert.Contains(row.Render(), lines);
        foreach (var platform in new[] { "linux-x64", "linux-arm64", "macos-x64", "macos-arm64", "windows-x64", "windows-arm64" })
        {
            var line = Assert.Single(lines, l => l.StartsWith($"| {platform} |", StringComparison.Ordinal));
            if (platform != row.Platform)
                Assert.StartsWith($"| {platform} | unverified |", line, StringComparison.Ordinal);
        }
    }

    async Task<(int Code, string Stdout, string Stderr)> Run(string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await Program.RunAsync(args, stdout, stderr, directory);
        return (code, stdout.ToString(), stderr.ToString());
    }
}
