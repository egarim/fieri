using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-56: --reviewers-root on "fieri skill approve|list|reviewers" and "fieri verify-review". A tampered,
// wrong-root or expired signed reviewers file refuses the command before any file is written.
[Collection(nameof(CliSkillTests))]
public sealed class CliReviewerRegistryTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-reviewer-registry-cli-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    string PathOf(string name) => Path.Combine(dir.FullName, name);
    string StorePath => PathOf("skills.jsonl");

    async Task<(int Exit, string Out, string Err)> Cli(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, dir.FullName);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    // echo.json added to skills.jsonl (when addToStore), evidence.json signed by run.key, review.json by reviewer.key.
    async Task<(string? Fingerprint, SigningKey Run, SigningKey Reviewer)> Prepare(bool addToStore = true)
    {
        var plan = SkillStoreTests.EchoPlanJson;
        File.WriteAllText(PathOf("echo.json"), plan);
        var run = SkillStoreTests.Key(dir.FullName, "run.key");
        var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        var evidence = SkillStoreTests.SignedEvidence(plan, run);
        File.WriteAllText(PathOf("evidence.json"), evidence.ToJsonString());
        File.WriteAllText(PathOf("review.json"), SkillStoreTests.Review(evidence, reviewer).ToJsonString());
        if (!addToStore) return (null, run, reviewer);
        var add = await Cli("skill", "add", "echo.json", "--store", "skills.jsonl");
        Assert.True(add.Exit == 0, add.Err);
        return (Json(add.Out)["fingerprint"]!.GetValue<string>(), run, reviewer);
    }

    void WriteReviewersFile(SigningKey run, SigningKey reviewer) =>
        File.WriteAllText(PathOf("reviewers.json"), new JsonObject
        {
            ["keys"] = new JsonArray(ReviewerRegistryTests.Entry("run", run, "Ana"), ReviewerRegistryTests.Entry("rev", reviewer, "Bea", "reviewer")),
        }.ToJsonString());

    JsonArray ReviewersPayload(SigningKey run, SigningKey reviewer) =>
        new(ReviewerRegistryTests.Entry("run", run, "Ana"), ReviewerRegistryTests.Entry("rev", reviewer, "Bea", "reviewer"));

    [Fact]
    public async Task Approve_WithTamperedRoot_RefusesAndWritesNothing()
    {
        var (fingerprint, run, reviewer) = await Prepare();
        using (run) using (reviewer)
        using (var root = SkillStoreTests.Key(dir.FullName, "root.key"))
        {
            WriteReviewersFile(run, reviewer);
            var signed = await ReviewerRegistryTests.SignReviewers(dir.FullName, "reviewers.json", "--key", "root.key", "--root", "reviewers-root", "--expires", "2999-01-01T00:00:00Z");
            Assert.True(signed.Exit == 0, signed.Err);

            // One byte of the signed payload flipped: the reviewer's owner "Bea" becomes "Cea".
            var envelopePath = PathOf("reviewers-root/reviewers.signed.json");
            var original = File.ReadAllBytes(envelopePath);
            var tampered = (byte[])original.Clone();
            tampered[System.Text.Encoding.UTF8.GetString(original).IndexOf("\"Bea\"", StringComparison.Ordinal) + 1] ^= 0x01;
            File.WriteAllBytes(envelopePath, tampered);
            var storeBefore = File.ReadAllBytes(StorePath);
            var before = ReviewerRegistryTests.Listing(dir.FullName);

            var approve = await Cli("skill", "approve", fingerprint!, "--evidence", "evidence.json", "--review", "review.json",
                "--store", "skills.jsonl", "--reviewers-root", "reviewers-root");

            Assert.NotEqual(0, approve.Exit);
            Assert.Contains("reviewers root refused", approve.Err);
            Assert.Contains("tampered", approve.Err);
            Assert.Equal("", approve.Out);
            Assert.Equal(storeBefore, File.ReadAllBytes(StorePath));
            Assert.Equal(before, ReviewerRegistryTests.Listing(dir.FullName));
            var entry = new FileSkillStore(StorePath).Find(fingerprint!);
            Assert.NotNull(entry);
            Assert.Equal(SkillStatus.Pending, entry.Status);

            // --reviewers and --reviewers-root together are a usage error.
            Assert.Equal(2, (await Cli("skill", "approve", fingerprint!, "--evidence", "evidence.json", "--review", "review.json",
                "--store", "skills.jsonl", "--reviewers-root", "reviewers-root", "--reviewers", "reviewers.json")).Exit);

            // The untampered envelope approves through the same command, so the refusal was the tampering.
            File.WriteAllBytes(envelopePath, original);
            var ok = await Cli("skill", "approve", fingerprint!, "--evidence", "evidence.json", "--review", "review.json",
                "--store", "skills.jsonl", "--reviewers-root", "reviewers-root");
            Assert.True(ok.Exit == 0, ok.Err);
            Assert.True(Json(ok.Out)["approved"]!.GetValue<bool>());
            Assert.Equal(reviewer.PublicKeyBase64, Json(ok.Out)["approvingKey"]!.GetValue<string>());

            var list = await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers-root", "reviewers-root");
            Assert.True(list.Exit == 0, list.Err);
            Assert.Equal(PathOf("reviewers-root"), Json(list.Out)["reviewersRoot"]!.GetValue<string>());
            var listed = Assert.Single(Json(list.Out)["skills"]!.AsArray())!.AsObject();
            Assert.True(listed["reusable"]!.GetValue<bool>());
        }
    }

    [Fact]
    public async Task ListReviewers_WithWrongRoot_Refuses()
    {
        using var run = SkillStoreTests.Key(dir.FullName, "run.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        using var rootA = SkillStoreTests.Key(dir.FullName, "rootA.key");
        using var rootB = SkillStoreTests.Key(dir.FullName, "rootB.key");
        WriteReviewersFile(run, reviewer);
        var signed = await ReviewerRegistryTests.SignReviewers(dir.FullName, "reviewers.json", "--key", "rootA.key", "--root", "A", "--expires", "2999-01-01T00:00:00Z");
        Assert.True(signed.Exit == 0, signed.Err);

        // Root B pins rootB; its envelope is A's, whose root claim names rootA.
        Directory.CreateDirectory(PathOf("B"));
        File.WriteAllText(PathOf("B/root.pub"), rootB.PublicKeyBase64 + "\n");
        File.Copy(PathOf("A/reviewers.signed.json"), PathOf("B/reviewers.signed.json"));
        var before = ReviewerRegistryTests.Listing(dir.FullName);

        var reviewers = await Cli("skill", "reviewers", "--reviewers-root", "B");
        Assert.NotEqual(0, reviewers.Exit);
        Assert.Contains("reviewers root refused", reviewers.Err);
        Assert.Contains("wrong root", reviewers.Err);
        Assert.Equal("", reviewers.Out);
        Assert.Equal(before, ReviewerRegistryTests.Listing(dir.FullName));

        var list = await Cli("skill", "list", "--store", "skills.jsonl", "--reviewers-root", "B");
        Assert.NotEqual(0, list.Exit);
        Assert.Contains("wrong root", list.Err);
        Assert.False(File.Exists(StorePath));
        Assert.Equal(before, ReviewerRegistryTests.Listing(dir.FullName));

        // Root A itself is listed, with the signed reviewers and their roles.
        var ok = await Cli("skill", "reviewers", "--reviewers-root", "A");
        Assert.True(ok.Exit == 0, ok.Err);
        var json = Json(ok.Out);
        Assert.Equal(ReviewerRegistry.RootId(rootA.PublicKey), json["root"]!.GetValue<string>());
        var keys = json["keys"]!.AsArray();
        Assert.Equal(["run", "rev"], keys.Select(k => k!["keyId"]!.GetValue<string>()));
        Assert.Equal([false, true], keys.Select(k => k!["reviewer"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task VerifyReview_WithExpiredRoot_Refuses()
    {
        var (_, run, reviewer) = await Prepare(addToStore: false);
        using (run) using (reviewer)
        using (var root = SkillStoreTests.Key(dir.FullName, "root.key"))
        {
            var now = DateTimeOffset.UtcNow;
            ReviewerRegistryTests.WriteRoot(PathOf("expired-root"), root, ReviewersPayload(run, reviewer), now.AddDays(-30), now.AddDays(-1));
            var before = ReviewerRegistryTests.Listing(dir.FullName);

            var verify = await Cli("verify-review", "review.json", "--evidence", "evidence.json", "--reviewers-root", "expired-root");

            Assert.NotEqual(0, verify.Exit);
            Assert.Contains("reviewers root refused", verify.Err);
            Assert.Contains("expired", verify.Err);
            Assert.DoesNotContain("signature OK", verify.Out);
            Assert.Equal(before, ReviewerRegistryTests.Listing(dir.FullName));

            // The same reviewers under an unexpired root verify, naming the listed reviewer.
            ReviewerRegistryTests.WriteRoot(PathOf("valid-root"), root, ReviewersPayload(run, reviewer), now.AddDays(-1), now.AddDays(30));
            before = ReviewerRegistryTests.Listing(dir.FullName);
            var ok = await Cli("verify-review", "review.json", "--evidence", "evidence.json", "--reviewers-root", "valid-root");
            Assert.True(ok.Exit == 0, ok.Err);
            Assert.Contains("reviewed by listed reviewer 'rev'", ok.Out);
            Assert.Equal(before, ReviewerRegistryTests.Listing(dir.FullName));
        }
    }
}
