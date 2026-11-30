using Xunit;
using System.Text.Json;
using Fieri.Cli;

// REQ-2 / T-FIE-02: the CLI entry point runs examples/echo.json and analyzes examples/invalid.csx.
public sealed class CliTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static async Task<(int Exit, string Out, string Err)> Invoke(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, RepoRoot());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact] public async Task RunEchoExitsZeroAndWritesEchoedResult()
    {
        var (exit, output, error) = await Invoke("run", "examples/echo.json");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        using var expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "examples", "echo.json")));
        var expectedSteps = expected.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        using var actual = JsonDocument.Parse(output);
        var evidence = actual.RootElement.EnumerateArray().ToArray();
        Assert.Equal(expectedSteps.Length, evidence.Length);
        for (var i = 0; i < evidence.Length; i++)
        {
            Assert.Equal(expectedSteps[i].GetProperty("id").GetString(), evidence[i].GetProperty("stepId").GetString());
            Assert.True(evidence[i].GetProperty("succeeded").GetBoolean());
            Assert.True(JsonElement.DeepEquals(expectedSteps[i].GetProperty("arguments"), evidence[i].GetProperty("result")));
        }
        Assert.Contains("From intention to actuality", output);
    }

    [Fact] public async Task AnalyzeInvalidExitsOneWithStructuredDiagnostics()
    {
        var (exit, output, _) = await Invoke("analyze", "examples/invalid.csx");
        Assert.Equal(1, exit);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.Equal(JsonValueKind.Array, diagnostics.ValueKind);
        Assert.NotEqual(0, diagnostics.GetArrayLength());
        foreach (var d in diagnostics.EnumerateArray())
        {
            Assert.False(string.IsNullOrEmpty(d.GetProperty("code").GetString()));
            Assert.False(string.IsNullOrEmpty(d.GetProperty("message").GetString()));
            Assert.True(d.GetProperty("line").GetInt32() >= 1);
            Assert.True(d.GetProperty("column").GetInt32() >= 1);
            Assert.False(string.IsNullOrEmpty(d.GetProperty("severity").GetString()));
        }
        Assert.Contains(diagnostics.EnumerateArray(), d => d.GetProperty("severity").GetString() == "Error");
    }

    [Fact] public async Task UnknownCommandExitsWithUsage()
    {
        var (exit, output, error) = await Invoke("bogus", "examples/echo.json");
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("Usage", error);
    }
}
