using System.Text;
using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-58: signed skill revocations. A "revoked" record may carry revokedBy, revokerKey and an Ed25519 signature
// over its canonical JSON. A signed revocation counts only when its signature verifies and, with
// SkillStore.Reviewers set, its key is a listed reviewer under that key id. RequireSignedRevocations makes an
// unsigned revocation revoke nothing; without it legacy unsigned revocations load as before.
public sealed class SkillStoreSignedRevocationTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-skill-revocation-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal const string SamplePlanJson = """{"name":"sample","steps":[{"id":"one","capability":"echo","arguments":{"message":"sample skill"}}]}""";

    string StorePath => Path.Combine(dir.FullName, "skills.jsonl");

    FileSkillStore Store(TrustedKeys? reviewers = null, bool requireSigned = false) =>
        new(StorePath) { Reviewers = reviewers, RequireSignedRevocations = requireSigned };

    // The skill "sample", added and approved with run key "run" and review key "approver" (no anchor involved).
    string ApprovedSample()
    {
        using var run = SkillStoreTests.Key(dir.FullName, "run.key");
        using var approver = SkillStoreTests.Key(dir.FullName, "approver.key");
        var store = Store();
        var fingerprint = store.Add(SamplePlanJson).Fingerprint;
        var evidence = SkillStoreTests.SignedEvidence(SamplePlanJson, run);
        var approval = store.Approve(fingerprint, evidence, SkillStoreTests.Review(evidence, approver));
        Assert.True(approval.Approved, approval.Error);
        return fingerprint;
    }

    static TrustedKeys ReviewersWith(SigningKey reviewerA) =>
        TrustedKeys.Create([new TrustedKey("reviewer-a", reviewerA.PublicKey, "Bea", TrustedKeyRole.Reviewer)]);

    // A revocation record for fingerprint, signed by key and naming revokedBy; returns the record and its signature.
    static (JsonObject Record, byte[] Signature) Signed(string fingerprint, SigningKey key, string revokedBy)
    {
        var record = new JsonObject
        {
            ["kind"] = "revoked",
            ["fingerprint"] = fingerprint,
            ["at"] = "2026-12-11T10:00:00.000Z",
            ["reason"] = "retired",
            ["revokedBy"] = revokedBy,
            ["revokerKey"] = key.PublicKeyBase64,
        };
        var signature = key.Sign(SkillStore.RevocationPayload(record));
        record["signature"] = Convert.ToBase64String(signature);
        return (record, signature);
    }

    static JsonObject Unsigned(string fingerprint) => new()
    {
        ["kind"] = "revoked",
        ["fingerprint"] = fingerprint,
        ["at"] = "2026-12-11T10:00:00.000Z",
        ["reason"] = "legacy",
    };

    void AppendLine(string line) => File.AppendAllText(StorePath, line + "\n");

    [Fact]
    public void SignedRevocationFromListedReviewerIsAccepted()
    {
        var sample = ApprovedSample();
        using var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        var (record, signature) = Signed(sample, reviewerA, "reviewer-a");
        AppendLine(record.ToJsonString());

        foreach (var requireSigned in new[] { true, false })
        {
            var entry = Store(ReviewersWith(reviewerA), requireSigned).Find(sample);

            Assert.NotNull(entry);
            Assert.True(entry.Revoked);
            Assert.Equal(SkillStatus.Revoked, entry.Status);
            Assert.Equal("reviewer-a", entry.RevokedBy);
            Assert.Equal(reviewerA.PublicKeyBase64, entry.RevokerKey);
            Assert.Equal(signature, entry.RevocationSignatureBytes);
            Assert.Equal("retired", entry.RevokeReason);
            Assert.Empty(Store(ReviewersWith(reviewerA), requireSigned).List());
        }
    }

    [Fact]
    public void SignedRevocationFromUnlistedReviewerIsRejected()
    {
        var sample = ApprovedSample();
        using var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        using var other = SkillStoreTests.Key(dir.FullName, "other.key");
        // Signed by a key that is not in the set, even though it claims to be reviewer-a.
        AppendLine(Signed(sample, other, "reviewer-a").Record.ToJsonString());

        foreach (var requireSigned in new[] { true, false })
        {
            var entry = Store(ReviewersWith(reviewerA), requireSigned).Find(sample);
            Assert.NotNull(entry);
            Assert.False(entry.Revoked);
            Assert.Equal(SkillStatus.Approved, entry.Status);
            Assert.Null(entry.RevokedBy);
            Assert.Single(Store(ReviewersWith(reviewerA), requireSigned).List());
        }

        // A key listed only as a runner, or listed under another key id than the record names, is refused too.
        var runnerOnly = TrustedKeys.Create([new TrustedKey("reviewer-a", reviewerA.PublicKey, "Bea", TrustedKeyRole.Runner)]);
        var renamed = TrustedKeys.Create([new TrustedKey("reviewer-b", reviewerA.PublicKey, "Bea", TrustedKeyRole.Reviewer)]);
        AppendLine(Signed(sample, reviewerA, "reviewer-a").Record.ToJsonString());
        Assert.False(Store(runnerOnly, requireSigned: true).Find(sample)!.Revoked);
        Assert.False(Store(renamed, requireSigned: true).Find(sample)!.Revoked);

        // Control: the same store, with reviewer-a listed, counts the record that reviewer-a signed.
        Assert.Equal("reviewer-a", Store(ReviewersWith(reviewerA), requireSigned: true).Find(sample)!.RevokedBy);
    }

    [Fact]
    public void TamperedSignedRevocationIsRejected()
    {
        var sample = ApprovedSample();
        using var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        var line = Signed(sample, reviewerA, "reviewer-a").Record.ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(line);
        var at = line.IndexOf("retired", StringComparison.Ordinal);
        Assert.True(at > 0);
        bytes[at] ^= 0x01; // "retired" becomes "setired": the signed payload changed after signing.
        var tampered = Encoding.UTF8.GetString(bytes);
        Assert.NotEqual(line, tampered);
        var before = File.ReadAllBytes(StorePath);
        AppendLine(tampered);

        foreach (var requireSigned in new[] { true, false })
        {
            Assert.False(Store(ReviewersWith(reviewerA), requireSigned).Find(sample)!.Revoked);
            // Without any reviewers set the signature is still checked.
            Assert.False(Store(null, requireSigned).Find(sample)!.Revoked);
        }

        // Control: the untampered line revokes.
        File.WriteAllBytes(StorePath, before);
        AppendLine(line);
        Assert.True(Store(ReviewersWith(reviewerA), requireSigned: true).Find(sample)!.Revoked);
    }

    [Fact]
    public void UnsignedRevocationStillLoadsWhenRequireSignedRevocationsFalse()
    {
        var sample = ApprovedSample();
        using var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        AppendLine(Unsigned(sample).ToJsonString());

        foreach (var reviewers in new[] { null, ReviewersWith(reviewerA) })
        {
            var entry = Store(reviewers, requireSigned: false).Find(sample);
            Assert.NotNull(entry);
            Assert.True(entry.Revoked);
            Assert.True(string.IsNullOrEmpty(entry.RevokedBy));
            Assert.Null(entry.RevocationSignatureBytes);
            Assert.Equal("legacy", entry.RevokeReason);
        }

        // The library still writes an unsigned revocation when signatures are not required.
        var second = Store().Add(SkillStoreTests.EchoPlanJson).Fingerprint;
        var revoked = Store().Revoke(second, "plain");
        Assert.True(revoked.Revoked);
        Assert.Null(revoked.RevokedBy);
    }

    [Fact]
    public void UnsignedRevocationRejectedWhenRequireSignedRevocationsTrue()
    {
        var sample = ApprovedSample();
        using var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        AppendLine(Unsigned(sample).ToJsonString());

        foreach (var reviewers in new[] { null, ReviewersWith(reviewerA) })
        {
            var entry = Store(reviewers, requireSigned: true).Find(sample);
            Assert.NotNull(entry);
            Assert.False(entry.Revoked);
            Assert.Equal(SkillStatus.Approved, entry.Status);
        }

        // An unsigned Revoke is refused and writes nothing; a signed one by reviewer-a then counts.
        var store = Store(ReviewersWith(reviewerA), requireSigned: true);
        var before = File.ReadAllBytes(StorePath);
        Assert.Throws<SkillStoreException>(() => store.Revoke(sample, "plain"));
        Assert.Equal(before, File.ReadAllBytes(StorePath));
        var revoked = store.Revoke(sample, "signed", reviewerA, "reviewer-a");
        Assert.True(revoked.Revoked);
        Assert.Equal("reviewer-a", revoked.RevokedBy);
    }

    [Fact]
    public void SignedRevokeThroughTheLibraryRecordsTheReviewerAndRefusesAnUnlistedKey()
    {
        var sample = ApprovedSample();
        using var reviewerA = SkillStoreTests.Key(dir.FullName, "reviewer-a.key");
        using var other = SkillStoreTests.Key(dir.FullName, "other.key");
        var store = Store(ReviewersWith(reviewerA), requireSigned: true);
        store.HashChain = true;

        var before = File.ReadAllBytes(StorePath);
        var refused = Assert.Throws<SkillStoreException>(() => store.Revoke(sample, "nope", other, "reviewer-a"));
        Assert.Contains("not a listed reviewer", refused.Message);
        Assert.Equal(before, File.ReadAllBytes(StorePath));

        var revoked = store.Revoke(sample, "retired", reviewerA, "reviewer-a");

        Assert.True(revoked.Revoked);
        Assert.Equal("reviewer-a", revoked.RevokedBy);
        var line = JsonNode.Parse(File.ReadAllLines(StorePath)[^1])!.AsObject();
        Assert.Equal("reviewer-a", line["revokedBy"]!.GetValue<string>());
        // The signature covers the record without "prev", so the chain link does not break it.
        Assert.True(line.ContainsKey("prev"));
        Assert.True(Ed25519.Verify(SkillStore.RevocationPayload(line), revoked.RevocationSignatureBytes!, reviewerA.PublicKey));
        Assert.Throws<SkillStoreException>(() => store.Revoke(sample, "again", reviewerA, "reviewer-a"));
    }
}
