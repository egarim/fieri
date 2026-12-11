using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-49: checks a T-FIE-17 review against the signed evidence it names, with an optional reviewers file
// (T-FIE-37 trusted keys). It reads only the two JSON objects and the key list it is given: there is no skill
// store, nothing is written, and no plan, process or C# runs. Creating or signing a review stays with
// `fieri review`; this type only verifies one.

/// <summary>
/// The outcome of <see cref="ReviewVerification.Verify"/>. <see cref="ExitCode"/> is the CLI exit code: 0 when
/// the review verifies, 1 when it is refused (and <see cref="Error"/> says why).
/// </summary>
public sealed record ReviewVerificationResult(
    bool Succeeded,
    string? Error,
    string? ReviewerPublicKey = null,
    string? EvidenceSignerPublicKey = null,
    TrustedKey? Reviewer = null,
    TrustedKey? EvidenceSigner = null)
{
    public int ExitCode => Succeeded ? 0 : 1;

    internal static ReviewVerificationResult Refused(string error) => new(false, error);
}

/// <summary>
/// Verifies a review: the evidence signature, the review signature, that the review is bound to exactly that
/// evidence (its signature, plan hash and commit), that the reviewer key is not the key that signed the evidence,
/// and, with a reviewers list, that the reviewer is listed with the Reviewer role for an owner other than the
/// owner of the listed evidence key. Every check fails closed.
/// </summary>
public static class ReviewVerification
{
    public static ReviewVerificationResult Verify(JsonObject review, JsonObject evidence, TrustedKeys? reviewers = null)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(evidence);

        if (!EvidenceSigning.TryVerify(evidence, out var signerKey, out var evidenceSignature, out var evidenceError))
            return ReviewVerificationResult.Refused($"evidence signature mismatch: {evidenceError}");
        if (!TryVerifyReviewSignature(review, out var reviewerKey, out var reviewError))
            return ReviewVerificationResult.Refused($"review signature mismatch: {reviewError}");

        // The review signs the evidence identity; each part must match the evidence given here.
        byte[] reviewed;
        try { reviewed = Convert.FromBase64String(StringField(review, "evidenceSignature") ?? ""); }
        catch (FormatException) { reviewed = []; }
        if (reviewed.Length != evidenceSignature.Length || !CryptographicOperations.FixedTimeEquals(reviewed, evidenceSignature))
            return ReviewVerificationResult.Refused("evidence mismatch: the review is not a review of this evidence (its evidenceSignature differs).");
        if (!string.Equals(Normalized(StringField(review, "evidencePlanHash")), Normalized(StringField(evidence, "planHash")), StringComparison.Ordinal))
            return ReviewVerificationResult.Refused("evidence mismatch: the review names a different plan hash than the evidence.");
        if (!string.Equals(Normalized(StringField(review, "evidenceCommit")), Normalized(StringField(evidence, "commit")), StringComparison.Ordinal))
            return ReviewVerificationResult.Refused("evidence mismatch: the review names a different commit than the evidence.");

        if (CryptographicOperations.FixedTimeEquals(signerKey, reviewerKey))
            return ReviewVerificationResult.Refused("self-review refused: the review is signed by the same key that signed the evidence.");

        TrustedKey? reviewer = null, runner = null;
        if (reviewers is not null)
        {
            reviewer = reviewers.Find(reviewerKey);
            if (reviewer is null)
                return ReviewVerificationResult.Refused("unlisted reviewer: the key that signed the review is not in the reviewers file.");
            if (!reviewer.HasRole(TrustedKeyRole.Reviewer))
                return ReviewVerificationResult.Refused($"unlisted reviewer: key '{reviewer.KeyId}' is listed without the reviewer role.");
            runner = reviewers.Find(signerKey);
            if (runner is null)
                return ReviewVerificationResult.Refused("unknown evidence key: the key that signed the evidence is not in the reviewers file, so its owner is unknown.");
            if (string.Equals(runner.Owner.Trim(), reviewer.Owner.Trim(), StringComparison.OrdinalIgnoreCase))
                return ReviewVerificationResult.Refused(
                    $"self-review refused: reviewer '{reviewer.KeyId}' has the same owner ('{reviewer.Owner}') as evidence key '{runner.KeyId}'.");
        }

        return new ReviewVerificationResult(true, null, Convert.ToBase64String(reviewerKey), Convert.ToBase64String(signerKey), reviewer, runner);
    }

    // The shape `fieri review` writes: kind "review", an Ed25519 signature object whose public key equals
    // reviewerPublicKey, over the canonical JSON of every other member.
    static bool TryVerifyReviewSignature(JsonObject review, out byte[] reviewerPublicKey, out string error)
    {
        reviewerPublicKey = [];
        error = "";
        if (StringField(review, "kind") != "review")
        {
            error = "the review is not a fieri review (kind is not 'review').";
            return false;
        }
        if (review["signature"] is not JsonObject signatureObject)
        {
            error = "the review has no 'signature' object.";
            return false;
        }
        if (StringField(signatureObject, "algorithm") != EvidenceSigning.Algorithm)
        {
            error = "the review signature algorithm is not Ed25519.";
            return false;
        }
        byte[] publicKey, signature, named;
        try
        {
            publicKey = Convert.FromBase64String(StringField(signatureObject, "publicKey") ?? "");
            signature = Convert.FromBase64String(StringField(signatureObject, "signature") ?? "");
            named = Convert.FromBase64String(StringField(review, "reviewerPublicKey") ?? "");
        }
        catch (FormatException)
        {
            error = "the review does not contain base64 keys and signature.";
            return false;
        }
        if (publicKey.Length != Ed25519.PublicKeySize || named.Length != Ed25519.PublicKeySize || signature.Length != Ed25519.SignatureSize)
        {
            error = "the review keys or signature have the wrong length.";
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(publicKey, named))
        {
            error = "the review's signing key does not match its reviewerPublicKey.";
            return false;
        }
        var unsigned = review.DeepClone().AsObject();
        unsigned.Remove("signature");
        if (!Ed25519.Verify(CanonicalJson.Utf8(unsigned), signature, publicKey))
        {
            error = "the review's Ed25519 signature does not verify.";
            return false;
        }
        reviewerPublicKey = publicKey;
        return true;
    }

    static string? Normalized(string? value) => value?.Trim().ToLowerInvariant();

    static string? StringField(JsonObject value, string name)
    {
        try
        {
            return value[name] is JsonValue field && field.GetValueKind() == JsonValueKind.String ? field.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
