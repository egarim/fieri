using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-56: a signed reviewers registry. A reviewers root is a directory holding two files:
//   root.pub                the pinned root public key (base64 Ed25519, one line), placed once;
//   reviewers.signed.json   a fieri-reviewers/1 envelope signed by that root key.
// ReviewerRegistry.FromRoot only reads: it never writes, repairs or re-pins anything, so a tampered,
// wrong-root or expired registry is refused before any caller writes a file. Signing an envelope is the
// user's act ("fieri key sign-reviewers"); Fieri never signs one on its own behalf (R-NOREG1).

/// <summary>Thrown when a reviewers root is missing, malformed, tampered, for another root or expired. The message is the plain reason.</summary>
public sealed class ReviewerRegistryException(string message) : Exception(message);

/// <summary>A verified fieri-reviewers/1 envelope: the reviewers it lists and the claims they were signed with.</summary>
public sealed class ReviewerRegistry
{
    public const string Format = "fieri-reviewers/1";
    public const string EnvelopeFileName = "reviewers.signed.json";
    public const string RootKeyFileName = "root.pub";
    public const string Algorithm = "Ed25519";

    /// <summary>The reviewers file the envelope carries, with the same checks as any trusted-keys file.</summary>
    public TrustedKeys Reviewers { get; }

    /// <summary>The root claim: <c>sha256:</c> and the lowercase hex SHA-256 of the root public key.</summary>
    public string Root { get; }

    public DateTimeOffset IssuedAt { get; }
    public DateTimeOffset Expires { get; }

    /// <summary>The full path of the reviewers root directory the registry was loaded from.</summary>
    public string RootDirectory { get; }

    ReviewerRegistry(TrustedKeys reviewers, string root, DateTimeOffset issuedAt, DateTimeOffset expires, string rootDirectory)
    {
        Reviewers = reviewers;
        Root = root;
        IssuedAt = issuedAt;
        Expires = expires;
        RootDirectory = rootDirectory;
    }

    /// <summary>The root claim for <paramref name="rootPublicKey"/>: <c>sha256:&lt;hex&gt;</c>.</summary>
    public static string RootId(ReadOnlySpan<byte> rootPublicKey) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(rootPublicKey)).ToLowerInvariant();

    /// <summary>
    /// Builds and signs a fieri-reviewers/1 envelope for <paramref name="reviewers"/> with the root key.
    /// The signature covers the canonical JSON of every member except <c>signature</c>. Nothing is written.
    /// </summary>
    public static JsonObject Sign(JsonArray reviewers, SigningKey rootKey, DateTimeOffset issuedAt, DateTimeOffset expires)
    {
        ArgumentNullException.ThrowIfNull(reviewers);
        ArgumentNullException.ThrowIfNull(rootKey);
        // The payload is checked with the same parser that will read it.
        try { TrustedKeys.Parse(reviewers.ToJsonString(), "the reviewers to sign"); }
        catch (TrustedKeysException ex) { throw new ReviewerRegistryException(ex.Message); }
        if (expires <= issuedAt) throw new ReviewerRegistryException("\"expires\" must be later than \"issuedAt\".");
        var envelope = new JsonObject
        {
            ["format"] = Format,
            ["root"] = RootId(rootKey.PublicKey),
            ["issuedAt"] = Timestamp(issuedAt),
            ["expires"] = Timestamp(expires),
            ["reviewers"] = reviewers.DeepClone(),
        };
        var signature = rootKey.Sign(CanonicalJson.Utf8(envelope));
        envelope["signature"] = new JsonObject
        {
            ["algorithm"] = Algorithm,
            ["publicKey"] = rootKey.PublicKeyBase64,
            ["signature"] = Convert.ToBase64String(signature),
        };
        return envelope;
    }

    /// <summary>
    /// Loads and verifies the envelope under <paramref name="rootDirectory"/> against its pinned root.pub.
    /// Throws <see cref="ReviewerRegistryException"/> when either file is missing or malformed, the root claim
    /// is not the pinned key's, the signature does not verify with the pinned key, or the envelope is not yet
    /// valid or has expired at <paramref name="now"/> (the current UTC time when null). Reads only.
    /// </summary>
    public static ReviewerRegistry FromRoot(string rootDirectory, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        var root = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(root)) throw new ReviewerRegistryException($"the reviewers root '{root}' was not found.");

        var pinned = ReadRootKey(Path.Combine(root, RootKeyFileName));
        var envelopePath = Path.Combine(root, EnvelopeFileName);
        var text = ReadText(envelopePath, "reviewers envelope");
        JsonObject envelope;
        try
        {
            envelope = JsonNode.Parse(text) as JsonObject
                ?? throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' is not a JSON object.");
            // Materializes every member now, so a repeated member name is refused here.
            _ = envelope.Count;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' is not valid JSON (tampered?): {ex.Message}");
        }

        if (Text(envelope, "format") != Format)
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' is not {Format}.");
        var expectedRoot = RootId(pinned);
        var claimed = Text(envelope, "root");
        if (!string.Equals(claimed, expectedRoot, StringComparison.Ordinal))
            throw new ReviewerRegistryException(
                $"wrong root: the reviewers envelope claims root '{claimed}', but the reviewers root '{root}' pins '{expectedRoot}'.");

        if (envelope["signature"] is not JsonObject signatureObject)
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' has no \"signature\" object.");
        if (Text(signatureObject, "algorithm") != Algorithm)
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' is not signed with {Algorithm}.");
        byte[] embedded, signature;
        try
        {
            embedded = Convert.FromBase64String(Text(signatureObject, "publicKey") ?? "");
            signature = Convert.FromBase64String(Text(signatureObject, "signature") ?? "");
        }
        catch (FormatException)
        {
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' has no base64 public key and signature (tampered?).");
        }
        if (!CryptographicOperations.FixedTimeEquals(embedded, pinned))
            throw new ReviewerRegistryException($"wrong root: the reviewers envelope '{envelopePath}' is not signed by the pinned root key.");
        bool verified;
        try
        {
            var signed = envelope.DeepClone().AsObject();
            signed.Remove("signature");
            verified = signature.Length == Ed25519.SignatureSize && Ed25519.Verify(CanonicalJson.Utf8(signed), signature, pinned);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            verified = false;
        }
        if (!verified)
            throw new ReviewerRegistryException($"tampered: the signature of the reviewers envelope '{envelopePath}' does not verify with the pinned root key.");

        // Only signed claims are read from here on.
        var issuedAt = Time(envelope, "issuedAt", envelopePath);
        var expires = Time(envelope, "expires", envelopePath);
        var at = now ?? DateTimeOffset.UtcNow;
        if (expires <= issuedAt)
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' expires before it is issued.");
        if (at < issuedAt)
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' is not valid until {Timestamp(issuedAt)}.");
        if (at >= expires)
            throw new ReviewerRegistryException($"expired: the reviewers envelope '{envelopePath}' expired at {Timestamp(expires)}.");
        if (envelope["reviewers"] is not JsonArray reviewers)
            throw new ReviewerRegistryException($"the reviewers envelope '{envelopePath}' has no \"reviewers\" array.");
        TrustedKeys keys;
        try { keys = TrustedKeys.Parse(reviewers.ToJsonString(), envelopePath); }
        catch (TrustedKeysException ex) { throw new ReviewerRegistryException(ex.Message); }
        return new ReviewerRegistry(keys, expectedRoot, issuedAt, expires, root);
    }

    /// <summary>Reads and decodes a root.pub file: one base64 32-byte Ed25519 public key.</summary>
    public static byte[] ReadRootKey(string path)
    {
        var text = ReadText(path, "pinned root key");
        byte[] key;
        try { key = Convert.FromBase64String(text.Trim()); }
        catch (FormatException) { key = []; }
        if (key.Length != Ed25519.PublicKeySize)
            throw new ReviewerRegistryException($"the pinned root key '{path}' is not a base64 {Ed25519.PublicKeySize}-byte Ed25519 public key.");
        return key;
    }

    public static string Timestamp(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    static string ReadText(string path, string what)
    {
        if (!File.Exists(path)) throw new ReviewerRegistryException($"the {what} '{path}' was not found.");
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReviewerRegistryException($"the {what} '{path}' could not be read: {ex.Message}");
        }
    }

    static DateTimeOffset Time(JsonObject envelope, string name, string source)
    {
        var text = Text(envelope, name);
        if (text is null || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            throw new ReviewerRegistryException($"the reviewers envelope '{source}' has no valid \"{name}\" time.");
        return time;
    }

    static string? Text(JsonObject obj, string name)
    {
        try
        {
            return obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
