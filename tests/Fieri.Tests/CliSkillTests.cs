using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// Program.Main uses the process-wide console and current directory, so these tests do not run in
// parallel with others.
[CollectionDefinition(nameof(CliSkillTests), DisableParallelization = true)]
public sealed class CliSkillCollection;

// T-FIE-18: "fieri skill add|approve|revoke|list".
[Collection(nameof(CliSkillTests))]
public sealed class CliSkillTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-skill-cli-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static async Task<(int Exit, string Out, string Err)> InvokeMain(string workingDirectory, params string[] args)
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalDirectory = Environment.CurrentDirectory;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Environment.CurrentDirectory = workingDirectory;
            var exit = await Program.Main(args);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    static async Task<(int Exit, string Out, string Err)> Cli(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, workingDirectory);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    // AC1: skill add appends a Pending candidate and skill list shows it.
    [Fact]
    public async Task SkillAdd_AppendsAndListShowsPending()
    {
        var store = Path.Combine(dir.FullName, "skills.jsonl");
        var root = SkillStoreTests.RepoRoot();

        var add = await InvokeMain(root, "skill", "add", "examples/echo.json", "--fingerprint", "fp-1", "--store", store);
        Assert.True(add.Exit == 0, add.Err);
        Assert.Single(File.ReadAllLines(store));

        var list = await InvokeMain(root, "skill", "list", "--store", store);
        Assert.Equal(0, list.Exit);
        Assert.Contains("fp-1", list.Out);
        Assert.Contains("Pending", list.Out);
    }

    // End to end with the real commands: run --sign, review with another key, approve, revoke.
    [Fact]
    public async Task SkillApprove_WithIndependentReview_ThenRevoke_ListShowsEachStatus()
    {
        File.Copy(Path.Combine(SkillStoreTests.RepoRoot(), "examples", "echo.json"), Path.Combine(dir.FullName, "echo.json"));
        using var run = SkillStoreTests.Key(dir.FullName, "run.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");

        var signed = await Cli(dir.FullName, "run", "--sign", "run.key", "echo.json");
        Assert.True(signed.Exit == 0, signed.Err);
        File.WriteAllText(Path.Combine(dir.FullName, "evidence.json"), signed.Out);
        var reviewed = await Cli(dir.FullName, "review", "evidence.json", "--key", "reviewer.key");
        Assert.True(reviewed.Exit == 0, reviewed.Err);

        Assert.Equal(0, (await Cli(dir.FullName, "skill", "add", "echo.json", "--fingerprint", "fp-1", "--store", "skills.jsonl")).Exit);
        var approve = await Cli(dir.FullName, "skill", "approve", "fp-1", "--evidence", "evidence.json", "--review", "evidence.review.json", "--store", "skills.jsonl");
        Assert.True(approve.Exit == 0, approve.Err);

        var listed = await Cli(dir.FullName, "skill", "list", "--store", "skills.jsonl");
        Assert.Contains("fp-1\tApproved", listed.Out);
        Assert.Contains(reviewer.PublicKeyBase64, listed.Out);

        var revoke = await Cli(dir.FullName, "skill", "revoke", "fp-1", "--store", "skills.jsonl");
        Assert.Equal(0, revoke.Exit);
        listed = await Cli(dir.FullName, "skill", "list", "--store", "skills.jsonl");
        Assert.Contains("fp-1\tRevoked", listed.Out);
    }

    [Fact]
    public async Task SkillApprove_ReviewSignedByRunKey_RefusedAndStoreUnchanged()
    {
        File.Copy(Path.Combine(SkillStoreTests.RepoRoot(), "examples", "echo.json"), Path.Combine(dir.FullName, "echo.json"));
        using var run = SkillStoreTests.Key(dir.FullName, "run.key");
        var signed = await Cli(dir.FullName, "run", "--sign", "run.key", "echo.json");
        Assert.Equal(0, signed.Exit);
        var evidence = JsonNode.Parse(signed.Out)!.AsObject();
        File.WriteAllText(Path.Combine(dir.FullName, "evidence.json"), signed.Out);
        // fieri review refuses to write this; it is built directly to prove the store refuses it too.
        File.WriteAllText(Path.Combine(dir.FullName, "self.review.json"), EvidenceReview.Create(evidence, "evidence.json", run).ToJsonString());

        Assert.Equal(0, (await Cli(dir.FullName, "skill", "add", "echo.json", "--fingerprint", "fp-1", "--store", "skills.jsonl")).Exit);
        var store = Path.Combine(dir.FullName, "skills.jsonl");
        var before = File.ReadAllBytes(store);

        var approve = await Cli(dir.FullName, "skill", "approve", "fp-1", "--evidence", "evidence.json", "--review", "self.review.json", "--store", "skills.jsonl");

        Assert.Equal(1, approve.Exit);
        Assert.Contains("self-approval refused", approve.Err);
        Assert.Equal(before, File.ReadAllBytes(store));
        Assert.Contains("fp-1\tPending", (await Cli(dir.FullName, "skill", "list", "--store", "skills.jsonl")).Out);
    }

    [Theory]
    [InlineData("skill")]
    [InlineData("skill", "list")]
    [InlineData("skill", "add", "echo.json", "--store", "s.jsonl")]
    [InlineData("skill", "approve", "fp-1", "--store", "s.jsonl")]
    [InlineData("skill", "delete", "fp-1", "--store", "s.jsonl")]
    public async Task SkillBadArguments_ExitTwoWithUsage(params string[] args)
    {
        var result = await Cli(dir.FullName, args);
        Assert.Equal(2, result.Exit);
        Assert.Contains("Usage: fieri skill", result.Err);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "s.jsonl")));
    }
}
