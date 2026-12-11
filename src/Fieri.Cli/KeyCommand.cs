using Fieri.Core;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

// T-FIE-48: "fieri key new <file>" creates a mode-600 Ed25519 key file and prints only its public key;
// "fieri key entry <file> --key-id <id> --owner <name> [--role <role>]" prints the trusted-keys entry for
// an existing key file and writes nothing. Neither command prints, copies or logs the private seed, and
// neither adds a key to any trusted-keys file: listing a key stays the user's decision (R-NOREG1).
// T-FIE-56: "fieri key sign-reviewers <keys.json> --key <root.key> --root <dir> --expires <time>" signs a
// reviewers file into a fieri-reviewers/1 envelope (<dir>/reviewers.signed.json) with the root key, and pins
// that key as <dir>/root.pub when the root has none. A root that already pins another key is refused, so a
// root is never silently re-pinned. It signs only when the user runs it with their own key.
public static class KeyCommand
{
    internal const string Usage =
        "Usage: fieri key new <file> | fieri key entry <file> --key-id <id> --owner <name> [--role runner|reviewer] | " +
        "fieri key sign-reviewers <keys.json> --key <root.key> --root <dir> --expires <time>";

    static readonly JsonSerializerOptions OneLine = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Runs a key command; <paramref name="args"/> starts with "key". Relative paths resolve against <paramref name="workingDirectory"/>.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (args.Length >= 3 && args[1] == "new") return await NewAsync(args, stdout, stderr, workingDirectory);
        if (args.Length >= 3 && args[1] == "entry") return await EntryAsync(args, stdout, stderr, workingDirectory);
        if (args.Length >= 3 && args[1] == "sign-reviewers") return await SignReviewersAsync(args, stdout, stderr, workingDirectory);
        await stderr.WriteLineAsync(Usage);
        return 2;
    }

    static async Task<int> NewAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory)
    {
        if (args.Length != 3 || args[2].StartsWith("--", StringComparison.Ordinal))
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        SigningKey key;
        try { key = KeyGeneration.CreateNew(Path.Combine(workingDirectory, args[2])); }
        catch (Exception ex) when (ex is KeyGenerationException or SigningKeyException)
        {
            await stderr.WriteLineAsync($"fieri: {ex.Message}");
            return 1;
        }
        using (key)
            await stdout.WriteLineAsync(key.PublicKeyBase64);
        return 0;
    }

    static async Task<int> EntryAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory)
    {
        string? file = null, keyId = null, owner = null;
        var roles = new List<string>();
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--key-id" when i + 1 < args.Length && keyId is null: keyId = args[++i]; break;
                case "--owner" when i + 1 < args.Length && owner is null: owner = args[++i]; break;
                case "--role" when i + 1 < args.Length: roles.Add(args[++i]); break;
                default:
                    if (file is null && !args[i].StartsWith("--", StringComparison.Ordinal)) { file = args[i]; break; }
                    await stderr.WriteLineAsync(Usage);
                    return 2;
            }
        }
        if (file is null || string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(owner))
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }

        var parsedRoles = TrustedKeyRole.None;
        var roleNames = new List<string>();
        foreach (var role in roles)
        {
            var name = role.Trim().ToLowerInvariant();
            var flag = name switch
            {
                "runner" => TrustedKeyRole.Runner,
                "reviewer" => TrustedKeyRole.Reviewer,
                _ => TrustedKeyRole.None,
            };
            if (flag == TrustedKeyRole.None)
            {
                await stderr.WriteLineAsync($"fieri: unknown role '{role}' (use runner or reviewer).");
                return 2;
            }
            if ((parsedRoles & flag) == TrustedKeyRole.None) roleNames.Add(name);
            parsedRoles |= flag;
        }

        var path = Path.Combine(workingDirectory, file);
        if (!File.Exists(path))
        {
            await stderr.WriteLineAsync($"fieri: the key file '{file}' was not found.");
            return 1;
        }
        string publicKey;
        try
        {
            using var key = SigningKey.Load(path);
            publicKey = key.PublicKeyBase64;
        }
        catch (SigningKeyException ex)
        {
            await stderr.WriteLineAsync($"fieri: {ex.Message}");
            return 1;
        }

        var entry = new JsonObject
        {
            ["keyId"] = keyId,
            ["publicKey"] = publicKey,
            ["owner"] = owner,
        };
        // Without --role the entry has no "roles" member, which TrustedKeys reads as runner only.
        if (roleNames.Count > 0) entry["roles"] = new JsonArray([.. roleNames.Select(r => (JsonNode)r)]);
        // A one-element array: the line is itself a valid trusted-keys file, and its element is the entry
        // to add to an existing "keys" list. It is checked with the same parser that will read it.
        var line = new JsonArray(entry).ToJsonString(OneLine);
        try { TrustedKeys.Parse(line, "the printed entry"); }
        catch (TrustedKeysException ex)
        {
            await stderr.WriteLineAsync($"fieri: {ex.Message}");
            return 1;
        }
        await stdout.WriteLineAsync(line);
        return 0;
    }

    static async Task<int> SignReviewersAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory)
    {
        string? file = null, keyArg = null, rootArg = null, expiresArg = null;
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--key" when i + 1 < args.Length && keyArg is null: keyArg = args[++i]; break;
                case "--root" when i + 1 < args.Length && rootArg is null: rootArg = args[++i]; break;
                case "--expires" when i + 1 < args.Length && expiresArg is null: expiresArg = args[++i]; break;
                default:
                    if (file is null && !args[i].StartsWith("--", StringComparison.Ordinal)) { file = args[i]; break; }
                    await stderr.WriteLineAsync(Usage);
                    return 2;
            }
        }
        if (file is null || keyArg is null || rootArg is null || expiresArg is null)
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        var now = DateTimeOffset.UtcNow;
        if (!DateTimeOffset.TryParse(expiresArg, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var expires) || expires <= now)
        {
            await stderr.WriteLineAsync($"fieri: sign-reviewers refused: --expires '{expiresArg}' is not a time in the future.");
            return 2;
        }

        // The reviewers file is checked with the same parser that reads trusted keys, before any key is loaded.
        var reviewersPath = Path.Combine(workingDirectory, file);
        JsonArray reviewers;
        try
        {
            TrustedKeys.Load(reviewersPath);
            var root = JsonNode.Parse(File.ReadAllText(reviewersPath));
            reviewers = (root is JsonObject obj ? obj["keys"] : root)!.AsArray();
        }
        catch (TrustedKeysException ex)
        {
            await stderr.WriteLineAsync($"fieri: sign-reviewers refused: {ex.Message}");
            return 1;
        }

        var rootDirectory = Path.GetFullPath(Path.Combine(workingDirectory, rootArg));
        var pinPath = Path.Combine(rootDirectory, ReviewerRegistry.RootKeyFileName);
        var envelopePath = Path.Combine(rootDirectory, ReviewerRegistry.EnvelopeFileName);
        try
        {
            using var key = SigningKey.Load(Path.Combine(workingDirectory, keyArg));
            var envelope = ReviewerRegistry.Sign(reviewers, key, now, expires);
            if (File.Exists(pinPath))
            {
                if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(ReviewerRegistry.ReadRootKey(pinPath), key.PublicKey))
                {
                    await stderr.WriteLineAsync($"fieri: sign-reviewers refused: the reviewers root '{rootDirectory}' pins a different root key; it is never re-pinned.");
                    return 1;
                }
            }
            Directory.CreateDirectory(rootDirectory);
            if (!File.Exists(pinPath)) File.WriteAllText(pinPath, key.PublicKeyBase64 + "\n");
            var temp = envelopePath + ".tmp";
            File.WriteAllText(temp, envelope.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            File.Move(temp, envelopePath, overwrite: true);
            await stdout.WriteLineAsync(new JsonObject
            {
                ["format"] = ReviewerRegistry.Format,
                ["root"] = envelope["root"]!.GetValue<string>(),
                ["reviewersRoot"] = rootDirectory,
                ["envelope"] = envelopePath,
                ["issuedAt"] = envelope["issuedAt"]!.GetValue<string>(),
                ["expires"] = envelope["expires"]!.GetValue<string>(),
                ["reviewers"] = reviewers.Count,
            }.ToJsonString(OneLine));
            return 0;
        }
        catch (Exception ex) when (ex is SigningKeyException or ReviewerRegistryException or IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"fieri: sign-reviewers refused: {ex.Message}");
            return 1;
        }
    }
}
