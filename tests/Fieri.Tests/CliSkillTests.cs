using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// Program.Main uses the process-wide console, current directory and environment, so these tests do
// not run in parallel with others.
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

    static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    static JsonObject Listed(string listOutput, string fingerprint) =>
        Assert.Single(Json(listOutput)["skills"]!.AsArray(), s => s!["fingerprint"]!.GetValue<string>() == fingerprint)!.AsObject();

    // Signs a run of echo.json with run.key and writes evidence.json; returns the fingerprint printed by skill add.
    async Task<string> AddAndSignRun()
    {
        File.Copy(Path.Combine(SkillStoreTests.RepoRoot(), "examples", "echo.json"), Path.Combine(dir.FullName, "echo.json"));
        SkillStoreTests.Key(dir.FullName, "run.key").Dispose();
        var signed = await Cli(dir.FullName, "run", "--sign", "run.key", "echo.json");
        Assert.True(signed.Exit == 0, signed.Err);
        File.WriteAllText(Path.Combine(dir.FullName, "evidence.json"), signed.Out);
        var add = await Cli(dir.FullName, "skill", "add", "echo.json", "--store", "skills.jsonl");
        Assert.True(add.Exit == 0, add.Err);
        return Json(add.Out)["fingerprint"]!.GetValue<string>();
    }

    // From the repository root, "skill add examples/echo.json" prints a fingerprint with approved false,
    // and "skill list" then includes that fingerprint with approved false. The default store is used
    // (FIERI_SKILL_STORE points it at a temporary file so the test does not touch the user's store).
    [Fact]
    public async Task SkillAdd_ThenList_FromRepoRoot_ShowsPendingFingerprint()
    {
        var previous = Environment.GetEnvironmentVariable(FileSkillStore.StoreVariable);
        var store = Path.Combine(dir.FullName, "default.jsonl");
        try
        {
            Environment.SetEnvironmentVariable(FileSkillStore.StoreVariable, store);
            var root = SkillStoreTests.RepoRoot();

            var add = await InvokeMain(root, "skill", "add", "examples/echo.json");
            Assert.True(add.Exit == 0, add.Err);
            var added = Json(add.Out);
            var fingerprint = added["fingerprint"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(fingerprint));
            Assert.False(added["approved"]!.GetValue<bool>());
            Assert.Single(File.ReadAllLines(store));

            var list = await InvokeMain(root, "skill", "list");
            Assert.True(list.Exit == 0, list.Err);
            var entry = Listed(list.Out, fingerprint);
            Assert.False(entry["approved"]!.GetValue<bool>());
            Assert.Equal("pending", entry["status"]!.GetValue<string>());

            // Adding the same plan again succeeds without appending a second candidate.
            var again = await InvokeMain(root, "skill", "add", "examples/echo.json");
            Assert.Equal(0, again.Exit);
            Assert.Equal(fingerprint, Json(again.Out)["fingerprint"]!.GetValue<string>());
            Assert.False(Json(again.Out)["added"]!.GetValue<bool>());
            Assert.Single(File.ReadAllLines(store));
        }
        finally
        {
            Environment.SetEnvironmentVariable(FileSkillStore.StoreVariable, previous);
        }
    }

    [Fact]
    public void DefaultPath_UsesTheEnvironmentVariable()
    {
        var previous = Environment.GetEnvironmentVariable(FileSkillStore.StoreVariable);
        try
        {
            var path = Path.Combine(dir.FullName, "env.jsonl");
            Environment.SetEnvironmentVariable(FileSkillStore.StoreVariable, path);
            Assert.Equal(path, FileSkillStore.DefaultPath());
            Environment.SetEnvironmentVariable(FileSkillStore.StoreVariable, null);
            Assert.EndsWith(Path.Combine("fieri", "skills.jsonl"), FileSkillStore.DefaultPath());
        }
        finally
        {
            Environment.SetEnvironmentVariable(FileSkillStore.StoreVariable, previous);
        }
    }

    // A review signed by the run key is refused as self-approval (nonzero exit); a review signed by a
    // different key approves (exit 0, approved true).
    [Fact]
    public async Task SkillApprove_SelfReviewRefused_IndependentReviewApproves()
    {
        var fingerprint = await AddAndSignRun();
        using var run = SigningKey.Load(Path.Combine(dir.FullName, "run.key"));
        // fieri review refuses to write a self-review; it is built directly to prove the store refuses it too.
        var evidence = Json(File.ReadAllText(Path.Combine(dir.FullName, "evidence.json")));
        File.WriteAllText(Path.Combine(dir.FullName, "self.review.json"), SkillStoreTests.Review(evidence, run).ToJsonString());
        var store = Path.Combine(dir.FullName, "skills.jsonl");
        var before = File.ReadAllBytes(store);

        var self = await Cli(dir.FullName, "skill", "approve", fingerprint, "--evidence", "evidence.json", "--review", "self.review.json", "--store", "skills.jsonl");

        Assert.NotEqual(0, self.Exit);
        Assert.Contains("self-approval", self.Err);
        Assert.False(Json(self.Out)["approved"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllBytes(store));
        Assert.False(Listed((await Cli(dir.FullName, "skill", "list", "--store", "skills.jsonl")).Out, fingerprint)["approved"]!.GetValue<bool>());

        SkillStoreTests.Key(dir.FullName, "reviewer.key").Dispose();
        var reviewed = await Cli(dir.FullName, "review", "evidence.json", "--key", "reviewer.key");
        Assert.True(reviewed.Exit == 0, reviewed.Err);

        var approve = await Cli(dir.FullName, "skill", "approve", fingerprint, "--evidence", "evidence.json", "--review", "evidence.review.json", "--store", "skills.jsonl");

        Assert.True(approve.Exit == 0, approve.Err);
        var approved = Json(approve.Out);
        Assert.True(approved["approved"]!.GetValue<bool>());
        Assert.Equal(run.PublicKeyBase64, approved["runKey"]!.GetValue<string>());
        Assert.NotEqual(approved["runKey"]!.GetValue<string>(), approved["approvingKey"]!.GetValue<string>());
    }

    static async Task<(int Exit, string Out, string Err)> Skill(string workingDirectory, SkillStore store, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await SkillCommand.RunAsync(args, stdout, stderr, workingDirectory, store, CancellationToken.None);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static bool ListsFingerprint(string listOutput, string fingerprint) =>
        Json(listOutput)["skills"]!.AsArray().Any(s => s!["fingerprint"]!.GetValue<string>() == fingerprint);

    // AC6: the command handlers for "fieri skill approve", "fieri skill list" and "fieri skill revoke" run
    // against a store held only in memory. After approve the list JSON contains the fingerprint; after
    // revoke the same fingerprint is absent from the list JSON.
    [Fact]
    public async Task SkillHandlers_InMemoryStore_ApproveListsFingerprint_RevokeRemovesIt()
    {
        File.Copy(Path.Combine(SkillStoreTests.RepoRoot(), "examples", "echo.json"), Path.Combine(dir.FullName, "echo.json"));
        using var runKey = SkillStoreTests.Key(dir.FullName, "run.key");
        using var reviewerKey = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        var signed = await Cli(dir.FullName, "run", "--sign", "run.key", "echo.json");
        Assert.True(signed.Exit == 0, signed.Err);
        File.WriteAllText(Path.Combine(dir.FullName, "evidence.json"), signed.Out);
        var reviewed = await Cli(dir.FullName, "review", "evidence.json", "--key", "reviewer.key");
        Assert.True(reviewed.Exit == 0, reviewed.Err);
        var store = new MemorySkillStore();
        var filesBefore = Directory.GetFiles(dir.FullName).Order().ToArray();

        var add = await Skill(dir.FullName, store, "skill", "add", "echo.json");
        Assert.True(add.Exit == 0, add.Err);
        var fingerprint = Json(add.Out)["fingerprint"]!.GetValue<string>();
        Assert.Equal("memory", Json(add.Out)["store"]!.GetValue<string>());

        var approve = await Skill(dir.FullName, store, "skill", "approve", fingerprint, "--evidence", "evidence.json", "--review", "evidence.review.json");

        Assert.True(approve.Exit == 0, approve.Err);
        Assert.True(Json(approve.Out)["approved"]!.GetValue<bool>());
        Assert.Equal(runKey.PublicKeyBase64, Json(approve.Out)["runKey"]!.GetValue<string>());
        Assert.Equal(reviewerKey.PublicKeyBase64, Json(approve.Out)["approvingKey"]!.GetValue<string>());
        var listed = await Skill(dir.FullName, store, "skill", "list");
        Assert.True(listed.Exit == 0, listed.Err);
        Assert.True(ListsFingerprint(listed.Out, fingerprint));
        Assert.True(Listed(listed.Out, fingerprint)["approved"]!.GetValue<bool>());

        var revoke = await Skill(dir.FullName, store, "skill", "revoke", fingerprint);

        Assert.True(revoke.Exit == 0, revoke.Err);
        Assert.True(Json(revoke.Out)["revoked"]!.GetValue<bool>());
        var afterRevoke = await Skill(dir.FullName, store, "skill", "list");
        Assert.True(afterRevoke.Exit == 0, afterRevoke.Err);
        Assert.False(ListsFingerprint(afterRevoke.Out, fingerprint));
        Assert.DoesNotContain(fingerprint, afterRevoke.Out);
        Assert.Empty(Json(afterRevoke.Out)["skills"]!.AsArray());

        // The store lived only in memory: the handlers wrote no store file.
        Assert.Equal(filesBefore, Directory.GetFiles(dir.FullName).Order().ToArray());
        Assert.Equal(3, store.Records.Count);
        // With a store passed in, --store is a usage error.
        Assert.Equal(2, (await Skill(dir.FullName, store, "skill", "list", "--store", "s.jsonl")).Exit);
    }

    // With the file store: after approval with run key A and review key B, "skill revoke <fingerprint>"
    // prints revoked true, and "skill list" no longer shows the fingerprint.
    [Fact]
    public async Task SkillRevoke_AfterApproval_FileStore_ListNoLongerShowsFingerprint()
    {
        var fingerprint = await AddAndSignRun();
        SkillStoreTests.Key(dir.FullName, "reviewer.key").Dispose();
        Assert.Equal(0, (await Cli(dir.FullName, "review", "evidence.json", "--key", "reviewer.key")).Exit);
        var approve = await Cli(dir.FullName, "skill", "approve", fingerprint, "--evidence", "evidence.json", "--review", "evidence.review.json", "--store", "skills.jsonl");
        Assert.True(approve.Exit == 0, approve.Err);
        var approvedEntry = Listed((await Cli(dir.FullName, "skill", "list", "--store", "skills.jsonl")).Out, fingerprint);
        Assert.True(approvedEntry["reusable"]!.GetValue<bool>());

        var revoke = await Cli(dir.FullName, "skill", "revoke", fingerprint, "--store", "skills.jsonl");

        Assert.True(revoke.Exit == 0, revoke.Err);
        var revoked = Json(revoke.Out);
        Assert.True(revoked["revoked"]!.GetValue<bool>());
        Assert.False(revoked["reusable"]!.GetValue<bool>());
        var list = await Cli(dir.FullName, "skill", "list", "--store", "skills.jsonl");
        Assert.Equal(0, list.Exit);
        Assert.False(ListsFingerprint(list.Out, fingerprint));
        Assert.DoesNotContain(fingerprint, list.Out);

        // Revoking again, or an unknown fingerprint, is refused.
        Assert.Equal(1, (await Cli(dir.FullName, "skill", "revoke", fingerprint, "--store", "skills.jsonl")).Exit);
        Assert.Equal(1, (await Cli(dir.FullName, "skill", "revoke", new string('a', 64), "--store", "skills.jsonl")).Exit);
    }

    [Theory]
    [InlineData("skill")]
    [InlineData("skill", "list", "extra", "--store", "s.jsonl")]
    [InlineData("skill", "add", "--store", "s.jsonl")]
    [InlineData("skill", "approve", "fp", "--store", "s.jsonl")]
    [InlineData("skill", "delete", "fp", "--store", "s.jsonl")]
    public async Task SkillBadArguments_ExitTwoWithUsage(params string[] args)
    {
        var result = await Cli(dir.FullName, args);
        Assert.Equal(2, result.Exit);
        Assert.Contains("Usage: fieri skill", result.Err);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "s.jsonl")));
    }
}
