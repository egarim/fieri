using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-56: a signed reviewers file (fieri-reviewers/1 envelope) under a reviewers root pinned by its root.pub.
// ReviewerRegistry.FromRoot returns the signed reviewers, and refuses a tampered, wrong-root or expired
// envelope while writing nothing. Every key and root lives in a temporary folder this class deletes.
public sealed class ReviewerRegistryTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-reviewer-registry-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    string PathOf(string name) => Path.Combine(dir.FullName, name);

    internal static JsonObject Entry(string id, SigningKey key, string owner, params string[] roles)
    {
        var entry = new JsonObject { ["keyId"] = id, ["publicKey"] = key.PublicKeyBase64, ["owner"] = owner };
        if (roles.Length > 0) entry["roles"] = new JsonArray([.. roles.Select(r => (JsonNode)JsonValue.Create(r)!)]);
        return entry;
    }

    // Runs "fieri key sign-reviewers" in workingDirectory, as a user would.
    internal static async Task<(int Exit, string Out, string Err)> SignReviewers(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["key", "sign-reviewers", .. args], stdout, stderr, workingDirectory);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    // Writes a root (root.pub pinning rootKey, and an envelope) directly through the library, so the
    // envelope can carry times the command refuses to sign, such as an expiry in the past.
    internal static void WriteRoot(string rootDirectory, SigningKey rootKey, JsonArray reviewers, DateTimeOffset issuedAt, DateTimeOffset expires)
    {
        Directory.CreateDirectory(rootDirectory);
        File.WriteAllText(Path.Combine(rootDirectory, ReviewerRegistry.RootKeyFileName), rootKey.PublicKeyBase64 + "\n");
        File.WriteAllText(Path.Combine(rootDirectory, ReviewerRegistry.EnvelopeFileName),
            ReviewerRegistry.Sign(reviewers, rootKey, issuedAt, expires).ToJsonString());
    }

    internal static string[] Listing(string directory) =>
        Directory.Exists(directory)
            ? [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                .Select(f => $"{f.FullName}:{(f is FileInfo file ? Convert.ToHexString(File.ReadAllBytes(file.FullName)) : "dir")}:{f.LastWriteTimeUtc.Ticks}")
                .Order(StringComparer.Ordinal)]
            : [];

    [Fact]
    public async Task Load_ValidSignedEnvelope_ReturnsReviewers()
    {
        using var root = SkillStoreTests.Key(dir.FullName, "root.key");
        using var run = SkillStoreTests.Key(dir.FullName, "run.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        var payload = new JsonArray(Entry("run", run, "Ana"), Entry("rev", reviewer, "Bea", "reviewer"), Entry("both", root, "Cy", "runner", "reviewer"));
        File.WriteAllText(PathOf("reviewers.json"), new JsonObject { ["keys"] = payload.DeepClone() }.ToJsonString());

        var signed = await SignReviewers(dir.FullName, "reviewers.json", "--key", "root.key", "--root", "rootA", "--expires", "2999-01-01T00:00:00Z");

        Assert.True(signed.Exit == 0, signed.Err);
        Assert.Equal(root.PublicKeyBase64, File.ReadAllText(PathOf("rootA/root.pub")).Trim());
        var envelope = JsonNode.Parse(File.ReadAllText(PathOf("rootA/reviewers.signed.json")))!.AsObject();
        Assert.Equal("fieri-reviewers/1", envelope["format"]!.GetValue<string>());
        Assert.Equal(ReviewerRegistry.RootId(root.PublicKey), envelope["root"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(payload, envelope["reviewers"]));

        var registry = ReviewerRegistry.FromRoot(PathOf("rootA"));

        var expected = TrustedKeys.Parse(payload.ToJsonString(), "payload").Keys;
        Assert.Equal(expected.Count, registry.Reviewers.Keys.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].KeyId, registry.Reviewers.Keys[i].KeyId);
            Assert.Equal(expected[i].Owner, registry.Reviewers.Keys[i].Owner);
            Assert.Equal(expected[i].PublicKey, registry.Reviewers.Keys[i].PublicKey);
            Assert.Equal(expected[i].Roles, registry.Reviewers.Keys[i].Roles);
        }
        Assert.Equal(DateTimeOffset.Parse("2999-01-01T00:00:00Z"), registry.Expires);
        Assert.Equal(ReviewerRegistry.RootId(root.PublicKey), registry.Root);

        // The same root key may re-sign the root; another key may not re-pin it.
        using var other = SkillStoreTests.Key(dir.FullName, "other.key");
        var pinBefore = File.ReadAllBytes(PathOf("rootA/root.pub"));
        var envelopeBefore = File.ReadAllBytes(PathOf("rootA/reviewers.signed.json"));
        var repin = await SignReviewers(dir.FullName, "reviewers.json", "--key", "other.key", "--root", "rootA", "--expires", "2999-01-01T00:00:00Z");
        Assert.Equal(1, repin.Exit);
        Assert.Contains("pins a different root key", repin.Err);
        Assert.Equal(pinBefore, File.ReadAllBytes(PathOf("rootA/root.pub")));
        Assert.Equal(envelopeBefore, File.ReadAllBytes(PathOf("rootA/reviewers.signed.json")));

        // The command refuses an expiry that is not in the future.
        var past = await SignReviewers(dir.FullName, "reviewers.json", "--key", "root.key", "--root", "rootP", "--expires", "2000-01-01T00:00:00Z");
        Assert.Equal(2, past.Exit);
        Assert.False(Directory.Exists(PathOf("rootP")));
    }

    [Fact]
    public async Task Load_TamperedEnvelope_Throws()
    {
        using var root = SkillStoreTests.Key(dir.FullName, "root.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        File.WriteAllText(PathOf("reviewers.json"), new JsonArray(Entry("rev", reviewer, "Bea", "reviewer")).ToJsonString());
        var signed = await SignReviewers(dir.FullName, "reviewers.json", "--key", "root.key", "--root", "root", "--expires", "2999-01-01T00:00:00Z");
        Assert.True(signed.Exit == 0, signed.Err);
        var envelopePath = PathOf("root/reviewers.signed.json");
        var original = File.ReadAllBytes(envelopePath);
        Assert.NotNull(ReviewerRegistry.FromRoot(PathOf("root")));

        // One byte flipped: inside the owner's name (still valid JSON), in the expiry, in the signature, in a member name.
        var text = System.Text.Encoding.UTF8.GetString(original);
        var positions = new[]
        {
            text.IndexOf("\"Bea\"", StringComparison.Ordinal) + 1,
            text.IndexOf("2999", StringComparison.Ordinal) + 3,
            text.IndexOf("\"signature\": \"", StringComparison.Ordinal) + 16,
            text.IndexOf("\"owner\"", StringComparison.Ordinal) + 1,
            original.Length / 2,
        };
        foreach (var position in positions)
        {
            Assert.InRange(position, 1, original.Length - 1);
            var tampered = (byte[])original.Clone();
            tampered[position] ^= 0x01;
            File.WriteAllBytes(envelopePath, tampered);

            var ex = Assert.Throws<ReviewerRegistryException>(() => ReviewerRegistry.FromRoot(PathOf("root")));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            // FromRoot never rewrites or repairs the file it was given.
            Assert.Equal(tampered, File.ReadAllBytes(envelopePath));
        }

        // Restored, the original bytes are unchanged and load again.
        File.WriteAllBytes(envelopePath, original);
        Assert.NotNull(ReviewerRegistry.FromRoot(PathOf("root")));
        Assert.Equal(original, File.ReadAllBytes(envelopePath));
    }

    [Fact]
    public async Task Load_WrongRoot_Throws()
    {
        using var rootA = SkillStoreTests.Key(dir.FullName, "rootA.key");
        using var rootB = SkillStoreTests.Key(dir.FullName, "rootB.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        File.WriteAllText(PathOf("reviewers.json"), new JsonArray(Entry("rev", reviewer, "Bea", "reviewer")).ToJsonString());
        Assert.Equal(0, (await SignReviewers(dir.FullName, "reviewers.json", "--key", "rootA.key", "--root", "A", "--expires", "2999-01-01T00:00:00Z")).Exit);

        // Root B pins its own key and is handed A's envelope.
        Directory.CreateDirectory(PathOf("B"));
        File.WriteAllText(PathOf("B/root.pub"), rootB.PublicKeyBase64 + "\n");
        File.Copy(PathOf("A/reviewers.signed.json"), PathOf("B/reviewers.signed.json"));
        var before = Listing(PathOf("B"));

        var ex = Assert.Throws<ReviewerRegistryException>(() => ReviewerRegistry.FromRoot(PathOf("B")));
        Assert.Contains("wrong root", ex.Message);
        Assert.Equal(before, Listing(PathOf("B")));

        // A's envelope with only its root claim rewritten to B is refused too: the signature no longer covers it.
        var forged = JsonNode.Parse(File.ReadAllText(PathOf("A/reviewers.signed.json")))!.AsObject();
        forged["root"] = ReviewerRegistry.RootId(rootB.PublicKey);
        File.WriteAllText(PathOf("B/reviewers.signed.json"), forged.ToJsonString());
        before = Listing(PathOf("B"));
        Assert.Contains("wrong root", Assert.Throws<ReviewerRegistryException>(() => ReviewerRegistry.FromRoot(PathOf("B"))).Message);
        Assert.Equal(before, Listing(PathOf("B")));

        // An empty root B (no pin) is refused and gets no file.
        Directory.CreateDirectory(PathOf("C"));
        Assert.Throws<ReviewerRegistryException>(() => ReviewerRegistry.FromRoot(PathOf("C")));
        Assert.Empty(Directory.GetFileSystemEntries(PathOf("C")));
    }

    [Fact]
    public void Load_ExpiredEnvelope_Throws()
    {
        using var root = SkillStoreTests.Key(dir.FullName, "root.key");
        using var reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        var reviewers = new JsonArray(Entry("rev", reviewer, "Bea", "reviewer"));
        var now = DateTimeOffset.UtcNow;
        WriteRoot(PathOf("root"), root, reviewers, now.AddDays(-10), now.AddDays(-1));
        var before = Listing(PathOf("root"));

        var ex = Assert.Throws<ReviewerRegistryException>(() => ReviewerRegistry.FromRoot(PathOf("root")));
        Assert.Contains("expired", ex.Message);
        Assert.Equal(before, Listing(PathOf("root")));

        // The same signed envelope loads at a time before its expiry, so the refusal is the expiry alone.
        Assert.Single(ReviewerRegistry.FromRoot(PathOf("root"), now.AddDays(-2)).Reviewers.Keys);
        // And an envelope not yet valid is refused.
        Assert.Throws<ReviewerRegistryException>(() => ReviewerRegistry.FromRoot(PathOf("root"), now.AddDays(-11)));
    }
}
