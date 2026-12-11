using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-58: "fieri skill revoke <fingerprint|name> --key <reviewer key> --reviewers <keys.json>" writes a revocation
// signed by that key and recorded as revoked by its listed key id. A key that is not a listed reviewer is refused
// and nothing is written. --key and --reviewers (or --reviewers-root) go together.
[Collection(nameof(CliSkillTests))]
public sealed class CliSkillRevokeTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-skill-revoke-cli-");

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

    // Adds the skill "sample" (a plan whose name label is "sample") to skills.jsonl, creates reviewer-a.key and
    // other.key, and writes reviewers.json listing only reviewer-a as a reviewer. Returns the fingerprint.
    async Task<(string Fingerprint, SigningKey ReviewerA, SigningKey Other)> Prepare()
    {
        File.WriteAllText(Path.Combine(dir.FullName, "sample.json"), SkillStoreSignedRevocationTests.SamplePlanJson);
        var add = await Cli("skill", "add", "sample.json", "--store", "skills.jsonl");
        Assert.True(add.Exit == 0, add.Err);
        var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        var other = SkillStoreTests.Key(dir.FullName, "other.key");
        File.WriteAllText(Path.Combine(dir.FullName, "reviewers.json"), new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["keyId"] = "reviewer-a",
                ["publicKey"] = reviewerA.PublicKeyBase64,
                ["owner"] = "Bea",
                ["roles"] = new JsonArray("reviewer"),
            }),
        }.ToJsonString());
        return (Json(add.Out)["fingerprint"]!.GetValue<string>(), reviewerA, other);
    }

    [Fact]
    public async Task RevokeWithKeyAndReviewersSucceeds()
    {
        var (fingerprint, reviewerA, other) = await Prepare();
        using (reviewerA) using (other)
        {
            var revoke = await Cli("skill", "revoke", "sample", "--key", "reviewer-a.key", "--reviewers", "reviewers.json", "--store", "skills.jsonl");

            Assert.True(revoke.Exit == 0, revoke.Err);
            Assert.Contains("sample", revoke.Out);
            Assert.Contains("reviewer-a", revoke.Out);
            var json = Json(revoke.Out);
            Assert.Equal("sample", json["name"]!.GetValue<string>());
            Assert.Equal(fingerprint, json["fingerprint"]!.GetValue<string>());
            Assert.True(json["revoked"]!.GetValue<bool>());
            Assert.Equal("reviewer-a", json["revokedBy"]!.GetValue<string>());
            Assert.Equal(reviewerA.PublicKeyBase64, json["revokerKey"]!.GetValue<string>());

            // A fresh reader that requires signed revocations from these reviewers sees it revoked by reviewer-a.
            var store = new FileSkillStore(StorePath)
            {
                Reviewers = TrustedKeys.Load(Path.Combine(dir.FullName, "reviewers.json")),
                RequireSignedRevocations = true,
            };
            var entry = store.Find(fingerprint)!;
            Assert.True(entry.Revoked);
            Assert.Equal("reviewer-a", entry.RevokedBy);
            Assert.Equal(json["revocationSignature"]!.GetValue<string>(), entry.RevocationSignature);
            Assert.DoesNotContain(fingerprint, (await Cli("skill", "list", "--store", "skills.jsonl")).Out);
        }
    }

    [Fact]
    public async Task RevokeWithUnlistedReviewerFails()
    {
        var (fingerprint, reviewerA, other) = await Prepare();
        using (reviewerA) using (other)
        {
            var before = File.ReadAllBytes(StorePath);

            var revoke = await Cli("skill", "revoke", "sample", "--key", "other.key", "--reviewers", "reviewers.json", "--store", "skills.jsonl");

            Assert.NotEqual(0, revoke.Exit);
            Assert.Contains("not a listed reviewer", revoke.Err);
            Assert.False(Json(revoke.Out)["revoked"]!.GetValue<bool>());
            Assert.Equal(before, File.ReadAllBytes(StorePath));
            Assert.Equal(SkillStatus.Pending, new FileSkillStore(StorePath).Find(fingerprint)!.Status);

            // Control: the same command with the listed key succeeds.
            Assert.Equal(0, (await Cli("skill", "revoke", "sample", "--key", "reviewer-a.key", "--reviewers", "reviewers.json", "--store", "skills.jsonl")).Exit);
        }
    }

    [Theory]
    [InlineData("--key", "reviewer-a.key")]
    [InlineData("--reviewers", "reviewers.json")]
    [InlineData("--reviewers-root", "root")]
    public async Task KeyWithoutReviewersOrReviewersWithoutKeyIsAUsageError(string option, string value)
    {
        var (_, reviewerA, other) = await Prepare();
        using (reviewerA) using (other)
        {
            var before = File.ReadAllBytes(StorePath);
            var revoke = await Cli("skill", "revoke", "sample", option, value, "--store", "skills.jsonl");
            Assert.Equal(2, revoke.Exit);
            Assert.Contains("--key reviewer.key", revoke.Err);
            Assert.Equal(before, File.ReadAllBytes(StorePath));
        }
    }

    [Fact]
    public async Task UnsignedRevokeByFingerprintIsUnchanged()
    {
        var (fingerprint, reviewerA, other) = await Prepare();
        using (reviewerA) using (other)
        {
            Assert.Equal(1, (await Cli("skill", "revoke", "nothing-by-this-name", "--store", "skills.jsonl")).Exit);

            var revoke = await Cli("skill", "revoke", fingerprint, "--reason", "old", "--store", "skills.jsonl");

            Assert.True(revoke.Exit == 0, revoke.Err);
            var json = Json(revoke.Out);
            Assert.True(json["revoked"]!.GetValue<bool>());
            Assert.Null(json["revokedBy"]);
            Assert.Equal("old", json["revokeReason"]!.GetValue<string>());
        }
    }
}
