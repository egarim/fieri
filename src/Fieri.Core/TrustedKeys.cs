using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-28: a local list of known Ed25519 public keys. Evidence is accepted only when its signature
// verifies and the signing public key is one of these. The file is supplied by the user; Fieri never
// writes, extends or distributes it, and it holds public keys only (R-NOREG1).

/// <summary>Thrown when a trusted-keys file is missing, unreadable or malformed. The message is the plain reason.</summary>
public sealed class TrustedKeysException(string message) : Exception(message);

/// <summary>One registered computer: a key id, its 32-byte Ed25519 public key and the owner's name.</summary>
public sealed record TrustedKey(string KeyId, byte[] PublicKey, string Owner);

/// <summary>
/// A trusted-keys file, either <c>{"keys":[...]}</c> or a bare array of entries
/// <c>{"keyId":"alpha","publicKey":"&lt;base64 32 bytes&gt;","owner":"Name"}</c>.
/// Any problem refuses the whole file, so a partly valid list never accepts evidence.
/// </summary>
public sealed class TrustedKeys
{
    public IReadOnlyList<TrustedKey> Keys { get; }

    TrustedKeys(IReadOnlyList<TrustedKey> keys) => Keys = keys;

    /// <summary>Returns the listed key whose public key equals <paramref name="publicKey"/>, or null.</summary>
    public TrustedKey? Find(ReadOnlySpan<byte> publicKey)
    {
        foreach (var key in Keys)
            if (CryptographicOperations.FixedTimeEquals(key.PublicKey, publicKey)) return key;
        return null;
    }

    public static TrustedKeys Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new TrustedKeysException($"the trusted-keys file '{path}' was not found.");
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TrustedKeysException($"the trusted-keys file '{path}' could not be read: {ex.Message}");
        }
        return Parse(text, path);
    }

    public static TrustedKeys Parse(string text, string source)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException ex)
        {
            throw new TrustedKeysException($"the trusted-keys file '{source}' is not valid JSON: {ex.Message}");
        }
        var entries = root switch
        {
            JsonArray array => array,
            JsonObject obj when obj["keys"] is JsonArray array => array,
            _ => throw new TrustedKeysException($"the trusted-keys file '{source}' must be a JSON array of keys or an object with a \"keys\" array."),
        };
        if (entries.Count == 0)
            throw new TrustedKeysException($"the trusted-keys file '{source}' lists no keys.");

        var keys = new List<TrustedKey>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not JsonObject entry)
                throw new TrustedKeysException($"the trusted-keys file '{source}': entry {i + 1} is not a JSON object.");
            var keyId = Text(entry, "keyId");
            if (string.IsNullOrWhiteSpace(keyId))
                throw new TrustedKeysException($"the trusted-keys file '{source}': entry {i + 1} has no \"keyId\".");
            var owner = Text(entry, "owner");
            if (string.IsNullOrWhiteSpace(owner))
                throw new TrustedKeysException($"the trusted-keys file '{source}': key '{keyId}' has no \"owner\".");
            byte[] publicKey;
            try { publicKey = Convert.FromBase64String(Text(entry, "publicKey") ?? ""); }
            catch (FormatException) { publicKey = []; }
            if (publicKey.Length != Ed25519.PublicKeySize)
                throw new TrustedKeysException(
                    $"the trusted-keys file '{source}': the public key of '{keyId}' is not a base64 {Ed25519.PublicKeySize}-byte Ed25519 key.");
            if (keys.Any(k => k.KeyId == keyId))
                throw new TrustedKeysException($"the trusted-keys file '{source}': key id '{keyId}' is listed more than once.");
            if (keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(k.PublicKey, publicKey)) is { } same)
                throw new TrustedKeysException($"the trusted-keys file '{source}': '{keyId}' and '{same.KeyId}' list the same public key.");
            keys.Add(new TrustedKey(keyId, publicKey, owner));
        }
        return new TrustedKeys(keys);
    }

    static string? Text(JsonObject entry, string name)
    {
        try
        {
            return entry[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
