using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-38: "fieri skill approve|list --reviewers <keys.json>" and "fieri skill reviewers <keys.json>": the
// T-FIE-37 trust anchor from the command line. Without --reviewers the commands are unchanged.
[Collection(nameof(CliSkillTests))]
public sealed class CliSkillAnchorTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-skill-anchor-cli-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    string StorePath => Path.Combine(dir.FullName, "skills.jsonl");

    async Task<(int Exit, string Out, string Err)> Cli(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, dir.FullName);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    static JsonObject Listed(string listOutput, string fingerprint) =>
        Assert.Single(Json(listOutput)["skills"]!.AsArray(), s => s!["fingerprint"]!.GetValue<string>() == fingerprint)!.AsObject();

    // Adds echo.json to skills.jsonl, writes evidence.json signed by run.key and review.json signed by
    // reviewer.key (and other.key for a third party); returns the fingerprint.
    async Task<(string Fingerprint, SigningKey Run, SigningKey Reviewer, SigningKey Other)> Prepare()
    {
        var plan = SkillStoreTests.EchoPlanJson;
        File.WriteAllText(Path.Combine(dir.FullName, "echo.json"), plan);
        var run = SkillStoreTests.Key(dir.FullName, "run.key");
        var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        var other = SkillStoreTests.Key(dir.FullName, "other.key");
        var evidence = SkillStoreTests.SignedEvidence(plan, run);
        File.WriteAllText(Path.Combine(dir.FullName, "evidence.json"), evidence.ToJsonString());
        File.WriteAllText(Path.Combine(dir.FullName, "review.json"), SkillStoreTests.Review(evidence, reviewer).ToJsonString());
        var add = await Cli("skill", "add", "echo.json", "--store", "skills.jsonl");
        Assert.True(add.Exit == 0, add.Err);
        return (Json(add.Out)["fingerprint"]!.GetValue<string>(), run, reviewer, other);
    }

    static JsonObject KeyEntry(string id, SigningKey key, string owner, params string[] roles)
    {
        var entry = new JsonObject { ["keyId"] = id, ["publicKey"] = key.PublicKeyBase64, ["owner"] = owner };
        if (roles.Length > 0) entry["roles"] = new JsonArray([.. roles.Select(r => (JsonNode)JsonValue.Create(r)!)]);
        return entry;
    }

    void WriteReviewers(string name, params JsonObject[] keys) =>
        File.WriteAllText(Path.Combine(dir.FullName, name), new JsonObject { ["keys"] = new JsonArray([.. keys]) }.ToJsonString());

    Task<(int Exit, string Out, string Err)> Approve(string fingerprint, params string[] extra) =>
        Cli([.. new[] { "skill", "approve", fingerprint, "--evidence", "evidence.json", "--review", "review.json", "--store", "skills.jsonl" }, .. extra]);

    [Fact]
    public async Task ApproveWithListedReviewerSucceeds()
    {
        var (fingerprint, run, reviewer, other) = await Prepare();
        using (run) using (reviewer) using (other)
        {
            WriteReviewers("reviewers.json", KeyEntry("run", run, "Ana"), KeyEntry("rev", reviewer, "Bea", "reviewer"));

            var approve = await Approve(fingerprint, "--reviewers", "reviewers.json");

            Assert.True(approve.Exit == 0, approve.Err);
            var approved = Json(approve.Out);
            Assert.True(approved["approved"]!.GetValue<bool>());
            Assert.Equal(reviewer.PublicKeyBase64, approved["approvingKey"]!.GetValue<string>());
            var entry = new FileSkillStore(StorePath).Find(fingerprint);
            Assert.NotNull(entry);
            Assert.True(entry.Approved);
            Assert.Equal(2, File.ReadAllLines(StorePath).Length);

            var list = await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers", "reviewers.json");
            Assert.True(list.Exit == 0, list.Err);
            var listed = Listed(list.Out, fingerprint);
            Assert.True(listed["reusable"]!.GetValue<bool>());
            Assert.Null(listed["anchorRefusal"]);
            Assert.Equal(Path.Combine(dir.FullName, "reviewers.json"), Json(list.Out)["reviewers"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ApproveUnlistedReviewerRefusedNothingWritten()
    {
        var (fingerprint, run, reviewer, other) = await Prepare();
        using (run) using (reviewer) using (other)
        {
            // The approving key is absent; and, separately, listed only as a runner.
            WriteReviewers("absent.json", KeyEntry("run", run, "Ana"), KeyEntry("other", other, "Cy", "reviewer"));
            WriteReviewers("runner.json", KeyEntry("run", run, "Ana"), KeyEntry("rev", reviewer, "Bea"));
            var filesBefore = Directory.GetFiles(dir.FullName).Order().ToArray();
            var storeBefore = File.ReadAllBytes(StorePath);

            foreach (var file in new[] { "absent.json", "runner.json" })
            {
                var approve = await Approve(fingerprint, "--reviewers", file);

                Assert.NotEqual(0, approve.Exit);
                Assert.Contains("approval refused", approve.Err);
                Assert.False(Json(approve.Out)["approved"]!.GetValue<bool>());
                Assert.Equal(storeBefore, File.ReadAllBytes(StorePath));
                Assert.Equal(filesBefore, Directory.GetFiles(dir.FullName).Order().ToArray());
                var entry = new FileSkillStore(StorePath).Find(fingerprint);
                Assert.NotNull(entry);
                Assert.Equal(SkillStatus.Pending, entry.Status);
            }
        }
    }

    [Theory]
    [InlineData("missing.json", null)]
    [InlineData("notjson.json", "{ not json")]
    [InlineData("empty.json", "[]")]
    [InlineData("wrongshape.json", "{\"reviewers\":1}")]
    [InlineData("badkey.json", "[{\"keyId\":\"k\",\"publicKey\":\"AAAA\",\"owner\":\"Ana\",\"roles\":[\"reviewer\"]}]")]
    [InlineData("badrole.json", "[{\"keyId\":\"k\",\"publicKey\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\",\"owner\":\"Ana\",\"roles\":[\"admin\"]}]")]
    [InlineData("dir.json", "DIRECTORY")]
    public async Task BadReviewersFileRefused(string name, string? content)
    {
        var (fingerprint, run, reviewer, other) = await Prepare();
        using (run) using (reviewer) using (other)
        {
            var path = Path.Combine(dir.FullName, name);
            if (content == "DIRECTORY") Directory.CreateDirectory(path);
            else if (content is not null) File.WriteAllText(path, content);
            var storeBefore = File.ReadAllBytes(StorePath);
            var filesBefore = Directory.GetFiles(dir.FullName).Order().ToArray();

            var approve = await Approve(fingerprint, "--reviewers", name);

            Assert.Equal(1, approve.Exit);
            Assert.Contains("reviewers refused", approve.Err);
            Assert.Equal("", approve.Out);
            Assert.Equal(storeBefore, File.ReadAllBytes(StorePath));
            Assert.Equal(filesBefore, Directory.GetFiles(dir.FullName).Order().ToArray());
            Assert.Equal(SkillStatus.Pending, new FileSkillStore(StorePath).Find(fingerprint)!.Status);

            // list and the reviewers verb refuse the same file.
            Assert.Equal(1, (await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers", name)).Exit);
            Assert.Equal(1, (await Cli("skill", "reviewers", name)).Exit);

            // A bad file also refuses an approval into a store that does not exist yet: no store is created.
            var fresh = await Cli("skill", "approve", fingerprint, "--evidence", "evidence.json", "--review", "review.json", "--store", "fresh.jsonl", "--reviewers", name);
            Assert.Equal(1, fresh.Exit);
            Assert.False(File.Exists(Path.Combine(dir.FullName, "fresh.jsonl")));
        }
    }

    // The exact output shape of "skill list" before T-FIE-38, rebuilt from the store's entries.
    static JsonObject ExpectedList(SkillStore store) => new()
    {
        ["store"] = store.Location,
        ["skills"] = new JsonArray([.. store.List().Select(e => (JsonNode)new JsonObject
        {
            ["fingerprint"] = e.Fingerprint,
            ["status"] = e.Status.ToString().ToLowerInvariant(),
            ["approved"] = e.Approved,
            ["revoked"] = e.Revoked,
            ["reusable"] = e.Approved,
            ["capabilities"] = new JsonArray([.. e.Capabilities.Select(c => (JsonNode)JsonValue.Create(c)!)]),
            ["addedAt"] = e.AddedAt,
            ["runKey"] = e.RunKey,
            ["approvingKey"] = e.ApprovingKey,
            ["approvedAt"] = e.ApprovedAt,
            ["revokedAt"] = e.RevokedAt,
            ["revokeReason"] = e.RevokeReason,
        })]),
    };

    [Fact]
    public async Task ListWithoutReviewersUnchanged()
    {
        var (fingerprint, run, reviewer, other) = await Prepare();
        using (run) using (reviewer) using (other)
        {
            var store = new FileSkillStore(StorePath);
            var pending = await Cli("skill", "list", "--store", "skills.jsonl");
            Assert.True(pending.Exit == 0, pending.Err);
            Assert.True(JsonNode.DeepEquals(ExpectedList(store), JsonNode.Parse(pending.Out)), pending.Out);

            // Approved without any anchor: listed as reusable, no anchor fields.
            var approve = await Approve(fingerprint);
            Assert.True(approve.Exit == 0, approve.Err);
            var listed = await Cli("skill", "list", "--store", "skills.jsonl");
            Assert.True(listed.Exit == 0, listed.Err);
            Assert.True(JsonNode.DeepEquals(ExpectedList(store), JsonNode.Parse(listed.Out)), listed.Out);
            var entry = Listed(listed.Out, fingerprint);
            Assert.True(entry["reusable"]!.GetValue<bool>());
            Assert.False(entry.ContainsKey("anchorRefusal"));
            Assert.False(Json(listed.Out).ContainsKey("reviewers"));

            // A reviewers file elsewhere in the folder does not change a list that does not name it.
            WriteReviewers("reviewers.json", KeyEntry("run", run, "Ana"));
            Assert.Equal(listed.Out, (await Cli("skill", "list", "--store", "skills.jsonl")).Out);

            // A store passed in by the caller keeps its own anchor after a --reviewers command.
            var memory = new MemorySkillStore();
            var stdout = new StringWriter();
            Assert.Equal(0, await SkillCommand.RunAsync(["skill", "list", "--reviewers", "reviewers.json"], stdout, new StringWriter(), dir.FullName, memory, CancellationToken.None));
            Assert.Null(memory.Reviewers);
        }
    }

    [Fact]
    public async Task ListAfterReviewerDelistedNotReusable()
    {
        var (fingerprint, run, reviewer, other) = await Prepare();
        using (run) using (reviewer) using (other)
        {
            WriteReviewers("reviewers.json", KeyEntry("run", run, "Ana"), KeyEntry("rev", reviewer, "Bea", "reviewer"));
            var approve = await Approve(fingerprint, "--reviewers", "reviewers.json");
            Assert.True(approve.Exit == 0, approve.Err);
            Assert.True(Listed((await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers", "reviewers.json")).Out, fingerprint)["reusable"]!.GetValue<bool>());

            // The reviewer is delisted.
            WriteReviewers("reviewers.json", KeyEntry("run", run, "Ana"), KeyEntry("other", other, "Cy", "reviewer"));
            var list = await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers", "reviewers.json");

            Assert.True(list.Exit == 0, list.Err);
            var entry = Listed(list.Out, fingerprint);
            Assert.True(entry["approved"]!.GetValue<bool>());
            Assert.False(entry["reusable"]!.GetValue<bool>());
            Assert.Contains("not a listed reviewer", entry["anchorRefusal"]!.GetValue<string>());

            // The store agrees: with that anchor the approval is not matched or replayed.
            var store = new FileSkillStore(StorePath) { Reviewers = TrustedKeys.Load(Path.Combine(dir.FullName, "reviewers.json")) };
            Assert.NotNull(store.AnchorRefusal(store.Find(fingerprint)!));
            Assert.False(store.Matches(fingerprint, PlanCodec.Parse(SkillStoreTests.EchoPlanJson)));

            // A reviewer kept but demoted to runner no longer counts either.
            WriteReviewers("demoted.json", KeyEntry("run", run, "Ana"), KeyEntry("rev", reviewer, "Bea"));
            var demoted = Listed((await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers", "demoted.json")).Out, fingerprint);
            Assert.False(demoted["reusable"]!.GetValue<bool>());
            Assert.Contains("is not a reviewer", demoted["anchorRefusal"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ReviewersVerbPrintsKeysAndRoles()
    {
        using var run = SkillStoreTests.Key(dir.FullName, "run.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        WriteReviewers("reviewers.json", KeyEntry("run", run, "Ana"), KeyEntry("rev", reviewer, "Bea", "runner", "reviewer"));

        var result = await Cli("skill", "reviewers", "reviewers.json");

        Assert.True(result.Exit == 0, result.Err);
        var json = Json(result.Out);
        Assert.Equal(Path.Combine(dir.FullName, "reviewers.json"), json["reviewers"]!.GetValue<string>());
        var keys = json["keys"]!.AsArray();
        Assert.Equal(2, keys.Count);
        Assert.False(keys[0]!["reviewer"]!.GetValue<bool>());
        Assert.Equal(run.PublicKeyBase64, keys[0]!["publicKey"]!.GetValue<string>());
        Assert.True(keys[1]!["reviewer"]!.GetValue<bool>());
        Assert.Equal(["runner", "reviewer"], keys[1]!["roles"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.False(File.Exists(StorePath));

        Assert.Equal(2, (await Cli("skill", "reviewers")).Exit);
        Assert.Equal(2, (await Cli("skill", "reviewers", "reviewers.json", "--store", "skills.jsonl")).Exit);
        Assert.Equal(2, (await Cli("skill", "revoke", new string('a', 64), "--reviewers", "reviewers.json")).Exit);
    }
}
