using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-17: Ed25519 signatures, canonical JSON and private-key files for signed evidence and
// independent reviews. Everything here uses only .NET built-in cryptography (SHA-512, random
// numbers are not generated here) and managed integer arithmetic; no external package is added.
// Keys are supplied by the caller and are never generated, written to output or printed.

/// <summary>Thrown when a signing key file is missing, has unsafe permissions, or is not an Ed25519 key.</summary>
public sealed class SigningKeyException(string message) : Exception(message);

/// <summary>
/// RFC 8032 Ed25519. The field and group arithmetic is managed (<see cref="BigInteger"/>) and the
/// hash is the .NET SHA-512, so signing and verification need no optional dependency. The public API
/// is deliberately small: derive a public key from a 32-byte seed, sign a message, verify a signature.
/// </summary>
public static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    static readonly BigInteger P = (BigInteger.One << 255) - 19;
    static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
    static readonly BigInteger D = BigInteger.Parse("37095705934669439343138083508754565189542113879843219016388785533085940283555", CultureInfo.InvariantCulture);
    static readonly BigInteger D2 = Mod(2 * D);
    static readonly BigInteger SqrtMinusOne = BigInteger.ModPow(2, (P - 1) / 4, P);
    static readonly Point Base = Point.FromAffine(
        BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202", CultureInfo.InvariantCulture),
        BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960", CultureInfo.InvariantCulture));

    /// <summary>Returns the 32-byte public key of a 32-byte Ed25519 seed.</summary>
    public static byte[] PublicKeyFromSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize) throw new ArgumentException($"An Ed25519 private key seed must be {SeedSize} bytes.", nameof(seed));
        var hash = SHA512.HashData(seed);
        var scalar = ClampScalar(hash.AsSpan(0, SeedSize));
        return Encode(Multiply(Base, scalar));
    }

    /// <summary>Signs <paramref name="message"/> with a 32-byte seed, deriving the public key from it.</summary>
    public static byte[] Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> seed) =>
        Sign(message, seed, PublicKeyFromSeed(seed));

    /// <summary>Signs <paramref name="message"/> with a 32-byte seed and its 32-byte public key.</summary>
    public static byte[] Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> publicKey)
    {
        if (seed.Length != SeedSize) throw new ArgumentException($"An Ed25519 private key seed must be {SeedSize} bytes.", nameof(seed));
        if (publicKey.Length != PublicKeySize) throw new ArgumentException($"An Ed25519 public key must be {PublicKeySize} bytes.", nameof(publicKey));

        var hash = SHA512.HashData(seed);
        var scalar = ClampScalar(hash.AsSpan(0, SeedSize));
        var prefix = hash.AsSpan(SeedSize, SeedSize);

        using var nonceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        nonceHash.AppendData(prefix);
        nonceHash.AppendData(message);
        var r = FromHashToScalar(nonceHash.GetHashAndReset());
        var encodedR = Encode(Multiply(Base, r));

        using var challengeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        challengeHash.AppendData(encodedR);
        challengeHash.AppendData(publicKey);
        challengeHash.AppendData(message);
        var k = FromHashToScalar(challengeHash.GetHashAndReset());

        var s = Mod(r + k * scalar, L);
        var signature = new byte[SignatureSize];
        encodedR.CopyTo(signature, 0);
        ToLittleEndian(s, SeedSize).CopyTo(signature, SeedSize);
        return signature;
    }

    /// <summary>Verifies an Ed25519 signature. Returns false for malformed keys, signatures or values.</summary>
    public static bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> publicKey)
    {
        if (signature.Length != SignatureSize || publicKey.Length != PublicKeySize) return false;
        try
        {
            if (!TryDecode(publicKey, out var point)) return false;
            var s = FromLittleEndian(signature[SeedSize..]);
            if (s >= L) return false;
            var encodedR = signature[..SeedSize].ToArray();

            using var challengeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            challengeHash.AppendData(encodedR);
            challengeHash.AppendData(publicKey);
            challengeHash.AppendData(message);
            var k = FromHashToScalar(challengeHash.GetHashAndReset());

            // [S]B = R + [k]A  <=>  [S]B - [k]A encodes to R.
            var computed = Add(Multiply(Base, s), Negate(Multiply(point, k)));
            return CryptographicOperations.FixedTimeEquals(Encode(computed), encodedR);
        }
        catch (Exception)
        {
            // Anything unexpected is a rejection: verification fails closed.
            return false;
        }
    }

    static BigInteger ClampScalar(ReadOnlySpan<byte> halfHash)
    {
        var scalarBytes = halfHash[..SeedSize].ToArray();
        scalarBytes[0] &= 248;
        scalarBytes[31] &= 127;
        scalarBytes[31] |= 64;
        return FromLittleEndian(scalarBytes);
    }

    static BigInteger FromHashToScalar(ReadOnlySpan<byte> hash) => Mod(FromLittleEndian(hash), L);

    static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: false);

    static byte[] ToLittleEndian(BigInteger value, int size)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        if (raw.Length > size) throw new InvalidOperationException("An Ed25519 value did not fit its encoding.");
        var bytes = new byte[size];
        raw.CopyTo(bytes, 0);
        return bytes;
    }

    static bool TryDecode(ReadOnlySpan<byte> encoded, out Point point)
    {
        point = default;
        if (encoded.Length != PublicKeySize) return false;
        var yBytes = encoded.ToArray();
        var sign = (yBytes[31] >> 7) & 1;
        yBytes[31] &= 0x7f;
        var y = FromLittleEndian(yBytes);
        if (y >= P) return false;
        if (!TryRecoverX(y, sign, out var x)) return false;
        point = Point.FromAffine(x, y);
        return true;
    }

    static bool TryRecoverX(BigInteger y, int sign, out BigInteger x)
    {
        x = BigInteger.Zero;
        var y2 = Mod(y * y);
        var numerator = Mod(y2 - 1);
        var denominator = Mod(D * y2 + 1);
        var x2 = Mod(numerator * BigInteger.ModPow(denominator, P - 2, P));
        var candidate = BigInteger.ModPow(x2, (P + 3) / 8, P);
        if (Mod(candidate * candidate) != x2) candidate = Mod(candidate * SqrtMinusOne);
        if (Mod(candidate * candidate) != x2) return false;
        if (candidate.IsZero && sign == 1) return false;
        if ((int)(candidate & 1) != sign) candidate = P - candidate;
        x = candidate;
        return true;
    }

    static byte[] Encode(Point point)
    {
        var zInverse = BigInteger.ModPow(point.Z, P - 2, P);
        var x = Mod(point.X * zInverse);
        var y = Mod(point.Y * zInverse);
        var encoded = ToLittleEndian(y, PublicKeySize);
        encoded[31] |= (byte)((x.IsEven ? 0 : 1) << 7);
        return encoded;
    }

    static Point Add(Point p, Point q)
    {
        var a = Mod((p.Y - p.X) * (q.Y - q.X));
        var b = Mod((p.Y + p.X) * (q.Y + q.X));
        var c = Mod(p.T * D2 * q.T);
        var d = Mod(p.Z * 2 * q.Z);
        var e = Mod(b - a);
        var f = Mod(d - c);
        var g = Mod(d + c);
        var h = Mod(b + a);
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    static Point Double(Point p)
    {
        var a = Mod(p.X * p.X);
        var b = Mod(p.Y * p.Y);
        var c = Mod(2 * p.Z * p.Z);
        var d = Mod(-a);
        var e = Mod((p.X + p.Y) * (p.X + p.Y) - a - b);
        var g = Mod(d + b);
        var f = Mod(g - c);
        var h = Mod(d - b);
        return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    static Point Multiply(Point point, BigInteger scalar)
    {
        var result = Point.Identity;
        var reduced = Mod(scalar, L);
        for (var i = (int)reduced.GetBitLength() - 1; i >= 0; i--)
        {
            result = Double(result);
            if (!((reduced >> i) & BigInteger.One).IsZero) result = Add(result, point);
        }
        return result;
    }

    static Point Negate(Point p) => new(Mod(-p.X), p.Y, p.Z, Mod(-p.T));

    static BigInteger Mod(BigInteger value) => Mod(value, P);

    static BigInteger Mod(BigInteger value, BigInteger modulus)
    {
        var remainder = value % modulus;
        return remainder.Sign < 0 ? remainder + modulus : remainder;
    }

    readonly struct Point(BigInteger x, BigInteger y, BigInteger z, BigInteger t)
    {
        public readonly BigInteger X = x;
        public readonly BigInteger Y = y;
        public readonly BigInteger Z = z;
        public readonly BigInteger T = t;

        public static Point Identity => new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);

        public static Point FromAffine(BigInteger x, BigInteger y) => new(x, y, BigInteger.One, Mod(x * y));
    }
}

/// <summary>
/// Canonical JSON for signing: object members sorted by name with the ordinal comparer, no
/// insignificant whitespace, and arrays in order. Signing and verification both run this same
/// function, so the signed bytes do not depend on how the file was pretty-printed.
/// </summary>
public static class CanonicalJson
{
    // Minimal escaping, like canonical JSON (JCS): only what JSON requires is escaped, so "+"
    // and "/" in base64 values and printable non-ASCII text keep their literal form.
    static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] Utf8(JsonNode? node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            Write(writer, node);
        return stream.ToArray();
    }

    public static string Text(JsonNode? node) => Encoding.UTF8.GetString(Utf8(node));

    static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var property in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Key);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array) Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        writer.WriteStringValue(value.GetValue<string>());
                        break;
                    case JsonValueKind.Number:
                        writer.WriteRawValue(value.ToJsonString());
                        break;
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        writer.WriteBooleanValue(value.GetValue<bool>());
                        break;
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                        writer.WriteNullValue();
                        break;
                    default:
                        value.WriteTo(writer);
                        break;
                }
                break;
        }
    }
}

/// <summary>
/// An Ed25519 private key loaded from a mode-600 file. The seed is held only in memory and cleared
/// on dispose; nothing in this class writes it to a string, stream, log or exception message.
/// </summary>
public sealed class SigningKey : IDisposable
{
    readonly byte[] seed;
    readonly byte[] publicKey;

    SigningKey(byte[] seed, byte[] publicKey)
    {
        this.seed = seed;
        this.publicKey = publicKey;
    }

    public byte[] PublicKey => (byte[])publicKey.Clone();

    public string PublicKeyBase64 => Convert.ToBase64String(publicKey);

    public byte[] Sign(ReadOnlySpan<byte> message) => Ed25519.Sign(message, seed, publicKey);

    public void Dispose() => CryptographicOperations.ZeroMemory(seed);

    /// <summary>Loads a private key after requiring that the file has mode 600 on Unix.</summary>
    public static SigningKey Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        RequireMode600(path);
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SigningKeyException($"signing key '{path}' could not be read: {ex.Message}");
        }
        var seed = ParseSeed(text);
        if (seed is null)
            throw new SigningKeyException(
                $"signing key '{path}' is not a supported Ed25519 private key; expected a base64 32-byte seed, 64 hex characters, or a PKCS#8 PEM/DER Ed25519 key.");
        return new SigningKey(seed, Ed25519.PublicKeyFromSeed(seed));
    }

    /// <summary>
    /// Refuses a key file whose Unix permission bits are not exactly 600 (owner read and write).
    /// Windows has no equivalent bits, so the check is skipped there; the requirement is documented.
    /// </summary>
    public static void RequireMode600(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        UnixFileMode mode;
        try { mode = File.GetUnixFileMode(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SigningKeyException($"signing key '{path}' could not be read: {ex.Message}");
        }
        const UnixFileMode required = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (mode != required)
            throw new SigningKeyException(
                $"signing key '{path}' must have mode 600 (owner read and write only); found {Convert.ToString((int)mode, 8)}.");
    }

    static readonly byte[] Pkcs8Prefix =
    [
        0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20,
    ];

    static byte[]? ParseSeed(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.StartsWith("-----BEGIN", StringComparison.Ordinal))
        {
            var body = string.Concat(trimmed.Replace("\r", "").Split('\n')
                .Select(line => line.Trim())
                .Where(line => !line.StartsWith("-----", StringComparison.Ordinal)));
            try { return SeedFromBytes(Convert.FromBase64String(body)); }
            catch (FormatException) { return null; }
        }
        var compact = new string(trimmed.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (compact.Length == 64 && compact.All(Uri.IsHexDigit))
        {
            try { return SeedFromBytes(Convert.FromHexString(compact)); }
            catch (FormatException) { return null; }
        }
        try { return SeedFromBytes(Convert.FromBase64String(compact)); }
        catch (FormatException) { return null; }
    }

    static byte[]? SeedFromBytes(byte[] bytes) =>
        bytes.Length == Ed25519.SeedSize ? bytes :
        bytes.Length == 48 && bytes.AsSpan().StartsWith(Pkcs8Prefix) ? bytes[^Ed25519.SeedSize..] :
        null;
}

/// <summary>
/// T-FIE-17: adds and checks the <c>signature</c> member of an evidence manifest. The signature covers
/// the canonical JSON of every other member, so any change to the evidence invalidates it.
/// </summary>
public static class EvidenceSigning
{
    public const string Algorithm = "Ed25519";

    /// <summary>
    /// Signs <paramref name="evidence"/> in place. The signer's public key is written as a signed
    /// <c>signer</c> field and repeated in the top-level <c>signature</c> object, so replacing the
    /// whole signature object with another key's self-consistent signature is still detected.
    /// </summary>
    public static void Sign(JsonObject evidence, SigningKey key)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(key);
        evidence.Remove("signature");
        evidence["signer"] = key.PublicKeyBase64;
        var signature = key.Sign(CanonicalJson.Utf8(evidence));
        evidence["signature"] = new JsonObject
        {
            ["algorithm"] = Algorithm,
            ["publicKey"] = key.PublicKeyBase64,
            ["signature"] = Convert.ToBase64String(signature),
        };
    }

    /// <summary>
    /// Verifies the evidence signature against the embedded public key. On success the decoded public
    /// key and signature are returned; on failure <paramref name="error"/> says why. The private key is
    /// never involved: verification needs only the public key the evidence carries.
    /// </summary>
    public static bool TryVerify(JsonObject evidence, out byte[] publicKey, out byte[] signature, out string error)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        publicKey = [];
        signature = [];
        error = "";
        if (evidence["signature"] is not JsonObject signatureObject)
        {
            error = "the evidence has no 'signature' object.";
            return false;
        }
        try
        {
            if (signatureObject["algorithm"]?.GetValue<string>() != Algorithm)
            {
                error = "the signature algorithm is not Ed25519.";
                return false;
            }
            publicKey = Convert.FromBase64String(signatureObject["publicKey"]?.GetValue<string>() ?? "");
            signature = Convert.FromBase64String(signatureObject["signature"]?.GetValue<string>() ?? "");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
        {
            error = "the signature object does not contain a base64 public key and signature.";
            return false;
        }
        if (publicKey.Length != Ed25519.PublicKeySize)
        {
            error = "the embedded public key is not 32 bytes.";
            return false;
        }
        if (signature.Length != Ed25519.SignatureSize)
        {
            error = "the embedded signature is not 64 bytes.";
            return false;
        }
        byte[]? signer = null;
        try
        {
            if (evidence["signer"] is JsonValue signerValue && signerValue.GetValueKind() == JsonValueKind.String)
                signer = Convert.FromBase64String(signerValue.GetValue<string>());
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            signer = null;
        }
        if (signer is null || signer.Length != Ed25519.PublicKeySize)
        {
            error = "the evidence does not name a valid signer public key.";
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(signer, publicKey))
        {
            error = "the public key in the signature does not match the signer named in the evidence.";
            return false;
        }
        var unsigned = evidence.DeepClone().AsObject();
        unsigned.Remove("signature");
        if (!Ed25519.Verify(CanonicalJson.Utf8(unsigned), signature, publicKey))
        {
            error = "the Ed25519 signature does not verify against the embedded public key.";
            return false;
        }
        return true;
    }

    /// <summary>A string member of a JSON object, or null when it is missing or not a string.</summary>
    public static string? StringField(JsonObject value, string name)
    {
        ArgumentNullException.ThrowIfNull(value);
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

/// <summary>
/// T-FIE-17 review files, shared by <c>fieri review</c> (which writes them) and the T-FIE-18 skill
/// store (which accepts them as approvals). A review names the evidence it covers by the evidence's
/// signature and plan hash and is signed by the reviewer over its canonical content. Creating a review
/// does not decide whether the reviewer is independent; callers refuse the run's own key.
/// </summary>
public static class EvidenceReview
{
    /// <summary>Builds and signs a review of <paramref name="evidence"/>, whose signature must already verify.</summary>
    public static JsonObject Create(JsonObject evidence, string evidenceName, SigningKey reviewer)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidenceName);
        ArgumentNullException.ThrowIfNull(reviewer);
        if (!EvidenceSigning.TryVerify(evidence, out _, out var evidenceSignature, out var error))
            throw new ArgumentException($"the evidence signature does not verify: {error}", nameof(evidence));
        var review = new JsonObject
        {
            ["schemaVersion"] = EvidenceManifest.SchemaVersion,
            ["kind"] = "review",
            ["evidence"] = evidenceName.Replace('\\', '/'),
            ["evidencePlanHash"] = EvidenceSigning.StringField(evidence, "planHash"),
            ["evidenceCommit"] = EvidenceSigning.StringField(evidence, "commit"),
            ["evidenceSignature"] = Convert.ToBase64String(evidenceSignature),
            ["reviewerPublicKey"] = reviewer.PublicKeyBase64,
        };
        var reviewSignature = reviewer.Sign(CanonicalJson.Utf8(review));
        review["signature"] = new JsonObject
        {
            ["algorithm"] = EvidenceSigning.Algorithm,
            ["publicKey"] = reviewer.PublicKeyBase64,
            ["signature"] = Convert.ToBase64String(reviewSignature),
        };
        return review;
    }

    /// <summary>
    /// Verifies a review's own signature: it must be a <c>review</c>, its <c>reviewerPublicKey</c> must
    /// equal the signing public key, and the Ed25519 signature must cover every other member.
    /// </summary>
    public static bool TryVerify(JsonObject review, out byte[] reviewerPublicKey, out string error)
    {
        ArgumentNullException.ThrowIfNull(review);
        reviewerPublicKey = [];
        error = "";
        if (EvidenceSigning.StringField(review, "kind") != "review")
        {
            error = "the review is not a fieri review (kind is not 'review').";
            return false;
        }
        if (review["signature"] is not JsonObject signatureObject)
        {
            error = "the review has no 'signature' object.";
            return false;
        }
        byte[] publicKey, signature, named;
        try
        {
            if (EvidenceSigning.StringField(signatureObject, "algorithm") != EvidenceSigning.Algorithm)
            {
                error = "the review signature algorithm is not Ed25519.";
                return false;
            }
            publicKey = Convert.FromBase64String(EvidenceSigning.StringField(signatureObject, "publicKey") ?? "");
            signature = Convert.FromBase64String(EvidenceSigning.StringField(signatureObject, "signature") ?? "");
            named = Convert.FromBase64String(EvidenceSigning.StringField(review, "reviewerPublicKey") ?? "");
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
}
