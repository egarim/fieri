using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-28: a local list of known Ed25519 public keys. Evidence is accepted only when its signature
// verifies and the signing public key is one of these. The file is supplied by the user; Fieri never
// writes, extends or distributes it, and it holds public keys only (R-NOREG1).

/// <summary>Thrown when a trusted-keys file is missing, unreadable or malformed. The message is the plain reason.</summary>
public sealed class TrustedKeysException(string message) : Exception(message);

/// <summary>
/// T-FIE-37: what a listed key may do. <see cref="Runner"/> signs run evidence; <see cref="Reviewer"/> may
/// approve a skill when a <see cref="SkillStore.Reviewers"/> anchor is set. A key listed without roles is a
/// Runner only.
/// </summary>
[Flags]
public enum TrustedKeyRole
{
    None = 0,
    Runner = 1,
    Reviewer = 2,
}

/// <summary>
/// One registered computer: a key id, its 32-byte Ed25519 public key, the owner's name and its roles
/// (T-FIE-37; <see cref="TrustedKeyRole.Runner"/> when not given).
/// </summary>
public sealed record TrustedKey(string KeyId, byte[] PublicKey, string Owner, TrustedKeyRole Roles = TrustedKeyRole.Runner)
{
    /// <summary>True when this key holds every role in <paramref name="role"/> (None is never held).</summary>
    public bool HasRole(TrustedKeyRole role) => role != TrustedKeyRole.None && (Roles & role) == role;
}

/// <summary>
/// A trusted-keys file, either <c>{"keys":[...]}</c> or a bare array of entries
/// <c>{"keyId":"alpha","publicKey":"&lt;base64 32 bytes&gt;","owner":"Name"}</c>, with an optional
/// <c>"roles":["runner","reviewer"]</c> (T-FIE-37; without it the key is a Runner only).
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

    /// <summary>
    /// T-FIE-37: builds a list from keys given in code, with the same checks as a file (at least one key,
    /// a key id, an owner, a 32-byte public key, no repeated key id or public key, at least one role).
    /// </summary>
    public static TrustedKeys Create(IEnumerable<TrustedKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var list = new List<TrustedKey>();
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            Accept(list, key, "the trusted keys");
        }
        if (list.Count == 0) throw new TrustedKeysException("the trusted keys list no keys.");
        return new TrustedKeys(list);
    }

    /// <summary>T-FIE-37: a copy of this list without the key whose id is <paramref name="keyId"/>.</summary>
    public TrustedKeys Without(string keyId) => Create(Keys.Where(k => k.KeyId != keyId));

    /// <summary>T-FIE-37: a copy of this list with <paramref name="key"/> added.</summary>
    public TrustedKeys With(TrustedKey key) => Create([.. Keys, key]);

    static void Accept(List<TrustedKey> keys, TrustedKey key, string source)
    {
        if (string.IsNullOrWhiteSpace(key.KeyId))
            throw new TrustedKeysException($"{source}: a key has no \"keyId\".");
        if (string.IsNullOrWhiteSpace(key.Owner))
            throw new TrustedKeysException($"{source}: key '{key.KeyId}' has no \"owner\".");
        if (key.PublicKey is null || key.PublicKey.Length != Ed25519.PublicKeySize)
            throw new TrustedKeysException(
                $"{source}: the public key of '{key.KeyId}' is not a base64 {Ed25519.PublicKeySize}-byte Ed25519 key.");
        if ((key.Roles & (TrustedKeyRole.Runner | TrustedKeyRole.Reviewer)) == TrustedKeyRole.None ||
            (key.Roles & ~(TrustedKeyRole.Runner | TrustedKeyRole.Reviewer)) != TrustedKeyRole.None)
            throw new TrustedKeysException($"{source}: key '{key.KeyId}' has no valid role (runner, reviewer).");
        if (keys.Any(k => k.KeyId == key.KeyId))
            throw new TrustedKeysException($"{source}: key id '{key.KeyId}' is listed more than once.");
        if (keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(k.PublicKey, key.PublicKey)) is { } same)
            throw new TrustedKeysException($"{source}: '{key.KeyId}' and '{same.KeyId}' list the same public key.");
        keys.Add(key with { PublicKey = (byte[])key.PublicKey.Clone() });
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
            Accept(keys, new TrustedKey(keyId, publicKey, owner, Roles(entry, keyId, source)), $"the trusted-keys file '{source}'");
        }
        return new TrustedKeys(keys);
    }

    // T-FIE-37: the optional "roles" array; absent means Runner only. An empty or unknown role refuses the file.
    static TrustedKeyRole Roles(JsonObject entry, string keyId, string source)
    {
        if (!entry.ContainsKey("roles")) return TrustedKeyRole.Runner;
        if (entry["roles"] is not JsonArray roles || roles.Count == 0)
            throw new TrustedKeysException($"the trusted-keys file '{source}': the \"roles\" of '{keyId}' must be a non-empty array.");
        var result = TrustedKeyRole.None;
        foreach (var role in roles)
        {
            string? name = null;
            try
            {
                if (role is JsonValue value && value.GetValueKind() == JsonValueKind.String) name = value.GetValue<string>();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
            result |= name?.Trim().ToLowerInvariant() switch
            {
                "runner" => TrustedKeyRole.Runner,
                "reviewer" => TrustedKeyRole.Reviewer,
                _ => throw new TrustedKeysException($"the trusted-keys file '{source}': '{keyId}' has an unknown role (use \"runner\" or \"reviewer\")."),
            };
        }
        return result;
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
