using Fieri.Core;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

// T-FIE-48: "fieri key new <file>" creates a mode-600 Ed25519 key file and prints only its public key;
// "fieri key entry <file> --key-id <id> --owner <name> [--role <role>]" prints the trusted-keys entry for
// an existing key file and writes nothing. Neither command prints, copies or logs the private seed, and
// neither adds a key to any trusted-keys file: listing a key stays the user's decision (R-NOREG1).
public static class KeyCommand
{
    internal const string Usage =
        "Usage: fieri key new <file> | fieri key entry <file> --key-id <id> --owner <name> [--role runner|reviewer]";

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
}
