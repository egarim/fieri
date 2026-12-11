using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;
namespace Fieri.Tests;

// T-FIE-49: "fieri verify-review <review.json> --evidence <e.json> [--reviewers keys.json]" and ReviewVerification.
// AC1  a signed review of matching evidence verifies (ReviewVerification and exit 0).
// AC2  a review whose signature is broken, or whose evidence is not the evidence it signed, fails (exit 1, stderr).
// AC3  a self-review (the review key is the evidence key, or the same owner in the reviewers file) fails (exit 1).
// AC4  with --reviewers, a reviewer listed for an owner other than the evidence key's owner passes (exit 0).
// AC5  with --reviewers, a reviewer that is not listed (or not listed as a reviewer) fails (exit 1).
// AC6  missing arguments or malformed JSON exit 2 with usage or error text on stderr.
// Reviews are made by the real "fieri review" command; keys live in a temporary folder this class deletes.
// No test uses a skill store, and every test checks that verification writes no file.
public sealed class VerifyReviewTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-verify-review-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    sealed record CliResult(int Exit, string Out, string Err);

    async Task<CliResult> Cli(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, dir.FullName);
        return new(exit, stdout.ToString(), stderr.ToString());
    }

    // verify-review, also checking that it leaves the folder exactly as it was (nothing stored).
    async Task<CliResult> VerifyReview(params string[] args)
    {
        var before = Listing();
        var result = await Cli(["verify-review", .. args]);
        Assert.Equal(before, Listing());
        return result;
    }

    string[] Listing() =>
        [.. dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .Select(f => $"{f.FullName}:{(f is FileInfo file ? file.Length : 0)}:{f.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.Ordinal)];

    string Path(string name) => System.IO.Path.Combine(dir.FullName, name);

    string NewKey(string name)
    {
        using var key = KeyGeneration.CreateNew(Path(name));
        return key.PublicKeyBase64;
    }

    // Writes evidence signed by keyFile and returns its file name.
    string SignedEvidence(string name, string keyFile, string planHash = "abc123", string commit = "0123456789abcdef")
    {
        var evidence = new JsonObject
        {
            ["schemaVersion"] = "1.0",
            ["plan"] = "plan.json",
            ["planHash"] = planHash,
            ["commit"] = commit,
            ["succeeded"] = true,
            ["steps"] = new JsonArray(),
        };
        using (var key = SigningKey.Load(Path(keyFile)))
            EvidenceSigning.Sign(evidence, key);
        File.WriteAllText(Path(name), evidence.ToJsonString());
        return name;
    }

    // Signs a review of evidenceFile with keyFile through "fieri review"; returns the review file name.
    async Task<string> Review(string evidenceFile, string keyFile)
    {
        var result = await Cli("review", evidenceFile, "--key", keyFile);
        Assert.True(result.Exit == 0, result.Err);
        return evidenceFile[..^".json".Length] + ".review.json";
    }

    void ReviewersFile(string name, params (string KeyId, string PublicKey, string Owner, string[] Roles)[] keys)
    {
        var array = new JsonArray();
        foreach (var k in keys)
            array.Add(new JsonObject
            {
                ["keyId"] = k.KeyId,
                ["publicKey"] = k.PublicKey,
                ["owner"] = k.Owner,
                ["roles"] = new JsonArray([.. k.Roles.Select(r => (JsonNode)r)]),
            });
        File.WriteAllText(Path(name), new JsonObject { ["keys"] = array }.ToJsonString());
    }

    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    [Fact]
    public async Task Signature_WithMatchingEvidence_Passes()
    {
        NewKey("runner.key");
        var reviewerKey = NewKey("reviewer.key");
        var evidence = SignedEvidence("evidence.json", "runner.key");
        var review = await Review(evidence, "reviewer.key");

        var verified = ReviewVerification.Verify(Read(Path(review)), Read(Path(evidence)));
        Assert.True(verified.Succeeded, verified.Error);
        Assert.Null(verified.Error);
        Assert.Equal(0, verified.ExitCode);
        Assert.Equal(reviewerKey, verified.ReviewerPublicKey);

        var result = await VerifyReview(review, "--evidence", evidence);
        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
        Assert.Contains("review signature OK", result.Out, StringComparison.Ordinal);
        Assert.Contains("review matches the evidence", result.Out, StringComparison.Ordinal);

        // The options may come first.
        Assert.Equal(0, (await VerifyReview("--evidence", evidence, review)).Exit);
    }

    [Fact]
    public async Task SignatureOrEvidenceMismatch_Fails()
    {
        NewKey("runner.key");
        NewKey("reviewer.key");
        var evidence = SignedEvidence("evidence.json", "runner.key");
        var review = await Review(evidence, "reviewer.key");

        // A review altered after signing: its signature no longer verifies.
        var tampered = Read(Path(review));
        tampered["evidenceCommit"] = "ffffffffffffffff";
        File.WriteAllText(Path("tampered.review.json"), tampered.ToJsonString());
        var core = ReviewVerification.Verify(tampered, Read(Path(evidence)));
        Assert.False(core.Succeeded);
        Assert.Equal(1, core.ExitCode);
        Assert.Contains("review signature mismatch", core.Error, StringComparison.Ordinal);
        var result = await VerifyReview("tampered.review.json", "--evidence", evidence);
        Assert.Equal(1, result.Exit);
        Assert.Contains("review signature mismatch", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("OK", result.Out, StringComparison.Ordinal);

        // A broken signature value.
        var broken = Read(Path(review));
        var signature = Convert.FromBase64String(broken["signature"]!["signature"]!.GetValue<string>());
        signature[0] ^= 1;
        broken["signature"]!["signature"] = Convert.ToBase64String(signature);
        File.WriteAllText(Path("broken.review.json"), broken.ToJsonString());
        result = await VerifyReview("broken.review.json", "--evidence", evidence);
        Assert.Equal(1, result.Exit);
        Assert.False(string.IsNullOrWhiteSpace(result.Err));

        // A valid review checked against other evidence (same plan, same signer): not the evidence it signed.
        var other = SignedEvidence("other.json", "runner.key", commit: "fedcba9876543210");
        result = await VerifyReview(review, "--evidence", other);
        Assert.Equal(1, result.Exit);
        Assert.Contains("evidence mismatch", result.Err, StringComparison.Ordinal);
        Assert.Equal("", result.Out);

        // Evidence altered after it was signed.
        var alteredEvidence = Read(Path(evidence));
        alteredEvidence["planHash"] = "def456";
        File.WriteAllText(Path("altered.json"), alteredEvidence.ToJsonString());
        result = await VerifyReview(review, "--evidence", "altered.json");
        Assert.Equal(1, result.Exit);
        Assert.Contains("evidence signature mismatch", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SelfReview_IsRejected()
    {
        NewKey("runner.key");
        var evidence = SignedEvidence("evidence.json", "runner.key");

        // "fieri review" refuses a self-review, so one is built by hand with the run key: exactly the shape it writes.
        var signed = Read(Path(evidence));
        var review = new JsonObject
        {
            ["schemaVersion"] = "1.0",
            ["kind"] = "review",
            ["evidence"] = evidence,
            ["evidencePlanHash"] = signed["planHash"]!.GetValue<string>(),
            ["evidenceCommit"] = signed["commit"]!.GetValue<string>(),
            ["evidenceSignature"] = signed["signature"]!["signature"]!.GetValue<string>(),
        };
        using (var key = SigningKey.Load(Path("runner.key")))
        {
            review["reviewerPublicKey"] = key.PublicKeyBase64;
            review["signature"] = new JsonObject
            {
                ["algorithm"] = "Ed25519",
                ["publicKey"] = key.PublicKeyBase64,
                ["signature"] = Convert.ToBase64String(key.Sign(CanonicalJson.Utf8(review))),
            };
        }
        File.WriteAllText(Path("self.review.json"), review.ToJsonString());

        var core = ReviewVerification.Verify(review, signed);
        Assert.False(core.Succeeded);
        Assert.Contains("self-review refused", core.Error, StringComparison.Ordinal);
        var result = await VerifyReview("self.review.json", "--evidence", evidence);
        Assert.Equal(1, result.Exit);
        Assert.Contains("self-review refused", result.Err, StringComparison.Ordinal);
        Assert.Equal("", result.Out);

        // A second key of the same owner is a self-review too when the reviewers file says so.
        string runnerKey;
        using (var key = SigningKey.Load(Path("runner.key"))) runnerKey = key.PublicKeyBase64;
        var secondKey = NewKey("second.key");
        var byOwner = await Review(evidence, "second.key");
        ReviewersFile("keys.json",
            ("ana-run", runnerKey, "Ana", ["runner"]),
            ("ana-review", secondKey, "ana", ["reviewer"]));
        result = await VerifyReview(byOwner, "--evidence", evidence, "--reviewers", "keys.json");
        Assert.Equal(1, result.Exit);
        Assert.Contains("self-review refused", result.Err, StringComparison.Ordinal);
        Assert.Contains("same owner", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListedReviewer_ForAnotherOwner_Passes()
    {
        var runnerKey = NewKey("runner.key");
        var reviewerKey = NewKey("reviewer.key");
        var evidence = SignedEvidence("evidence.json", "runner.key");
        var review = await Review(evidence, "reviewer.key");
        ReviewersFile("keys.json",
            ("ana-run", runnerKey, "Ana", ["runner"]),
            ("bo-review", reviewerKey, "Bo", ["reviewer"]));

        var core = ReviewVerification.Verify(Read(Path(review)), Read(Path(evidence)), TrustedKeys.Load(Path("keys.json")));
        Assert.True(core.Succeeded, core.Error);
        Assert.Equal("bo-review", core.Reviewer?.KeyId);
        Assert.Equal("ana-run", core.EvidenceSigner?.KeyId);

        var result = await VerifyReview(review, "--evidence", evidence, "--reviewers", "keys.json");
        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
        Assert.Contains("reviewed by listed reviewer 'bo-review' (owner: Bo) for evidence key 'ana-run' (owner: Ana)", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnlistedReviewer_Fails()
    {
        var runnerKey = NewKey("runner.key");
        var reviewerKey = NewKey("reviewer.key");
        var otherKey = NewKey("other.key");
        var evidence = SignedEvidence("evidence.json", "runner.key");
        var review = await Review(evidence, "reviewer.key");

        // The reviewer's key is not in the file at all.
        ReviewersFile("keys.json",
            ("ana-run", runnerKey, "Ana", ["runner"]),
            ("cy-review", otherKey, "Cy", ["reviewer"]));
        var core = ReviewVerification.Verify(Read(Path(review)), Read(Path(evidence)), TrustedKeys.Load(Path("keys.json")));
        Assert.False(core.Succeeded);
        Assert.Contains("unlisted reviewer", core.Error, StringComparison.Ordinal);
        var result = await VerifyReview(review, "--evidence", evidence, "--reviewers", "keys.json");
        Assert.Equal(1, result.Exit);
        Assert.Contains("unlisted reviewer", result.Err, StringComparison.Ordinal);
        Assert.Equal("", result.Out);

        // Listed, but only as a runner.
        ReviewersFile("runner-only.json",
            ("ana-run", runnerKey, "Ana", ["runner"]),
            ("bo", reviewerKey, "Bo", ["runner"]));
        result = await VerifyReview(review, "--evidence", evidence, "--reviewers", "runner-only.json");
        Assert.Equal(1, result.Exit);
        Assert.Contains("without the reviewer role", result.Err, StringComparison.Ordinal);

        // The same review passes without --reviewers: the failure comes from the list.
        Assert.Equal(0, (await VerifyReview(review, "--evidence", evidence)).Exit);
    }

    [Fact]
    public async Task MissingArguments_ExitCode2()
    {
        NewKey("runner.key");
        NewKey("reviewer.key");
        var evidence = SignedEvidence("evidence.json", "runner.key");
        var review = await Review(evidence, "reviewer.key");
        File.WriteAllText(Path("bad.json"), "{ not json");

        string[][] cases =
        [
            [],                                              // no review file, no --evidence
            ["--evidence", evidence],                        // no review file
            [review],                                        // no --evidence
            [review, "--evidence"],                          // --evidence without a value
            [review, "--evidence", evidence, "extra.json"],  // two review files
            [review, "--evidence", evidence, "--unknown"],   // unknown option
            [review, "--evidence", evidence, "--reviewers"], // --reviewers without a value
        ];
        foreach (var args in cases)
        {
            var result = await VerifyReview(args);
            Assert.True(result.Exit == 2, $"[{string.Join(' ', args)}] exited {result.Exit}");
            Assert.Contains("Usage: fieri verify-review", result.Err, StringComparison.Ordinal);
            Assert.Equal("", result.Out);
        }

        // Malformed JSON in the review, the evidence or the reviewers file.
        foreach (var args in new[]
        {
            new[] { "bad.json", "--evidence", evidence },
            new[] { review, "--evidence", "bad.json" },
            new[] { review, "--evidence", evidence, "--reviewers", "bad.json" },
        })
        {
            var result = await VerifyReview(args);
            Assert.True(result.Exit == 2, $"[{string.Join(' ', args)}] exited {result.Exit}");
            Assert.Contains("not valid JSON", result.Err, StringComparison.Ordinal);
            Assert.Equal("", result.Out);
        }

        // A review file that does not exist.
        var missing = await VerifyReview("missing.review.json", "--evidence", evidence);
        Assert.Equal(2, missing.Exit);
        Assert.False(string.IsNullOrWhiteSpace(missing.Err));
    }
}
