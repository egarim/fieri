using Fieri.Core;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

// T-FIE-18: "fieri skill add|approve|revoke|list" over the append-only skill store (a FileSkillStore,
// or any SkillStore a caller passes in, such as a MemorySkillStore). Every command prints JSON on stdout. Approval needs the run's signed evidence and a fieri review of it signed by a
// different key; the command never signs anything itself, so it cannot approve on its own behalf.
public static class SkillCommand
{
    internal const string Usage =
        "Usage: fieri skill add <plan.json> [--store store.jsonl] | " +
        "fieri skill approve <fingerprint> --evidence <signed-evidence.json> --review <review.json> [--store store.jsonl] | " +
        "fieri skill revoke <fingerprint> [--reason text] [--store store.jsonl] | " +
        "fieri skill list [--store store.jsonl]";

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Runs a skill command against the store named by <c>--store</c> or the default store file.</summary>
    public static Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token) =>
        RunAsync(args, stdout, stderr, workingDirectory, null, token);

    /// <summary>
    /// Runs a skill command (<paramref name="args"/> starts with "skill"). When <paramref name="store"/> is
    /// given, every verb uses it and <c>--store</c> is refused as a usage error.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, SkillStore? store, CancellationToken token)
    {
        if (args.Length < 2) return await UsageAsync(stderr);
        var verb = args[1];
        string[]? allowed = verb switch
        {
            "add" => ["--store"],
            "approve" => ["--evidence", "--review", "--store"],
            "revoke" => ["--reason", "--store"],
            "list" => ["--store"],
            _ => null,
        };
        if (allowed is null || !TryParse(args[2..], allowed, out var positional, out var options)) return await UsageAsync(stderr);
        if (verb == "approve" && (!options.ContainsKey("--evidence") || !options.ContainsKey("--review"))) return await UsageAsync(stderr);
        if (positional.Count != (verb == "list" ? 0 : 1)) return await UsageAsync(stderr);
        if (store is not null && options.ContainsKey("--store")) return await UsageAsync(stderr);

        try
        {
            store ??= new FileSkillStore(options.TryGetValue("--store", out var storePath)
                ? Path.Combine(workingDirectory, storePath)
                : FileSkillStore.DefaultPath());
            switch (verb)
            {
                case "add":
                {
                    var planJson = await File.ReadAllTextAsync(Path.Combine(workingDirectory, positional[0]), token);
                    var entry = store.Add(planJson, out var added);
                    var json = EntryJson(entry);
                    json["added"] = added;
                    json["store"] = store.Location;
                    return await WriteAsync(stdout, json, 0);
                }
                case "approve":
                {
                    var evidence = await ReadObjectAsync(Path.Combine(workingDirectory, options["--evidence"]), "evidence", token);
                    var review = await ReadObjectAsync(Path.Combine(workingDirectory, options["--review"]), "review", token);
                    var result = store.Approve(positional[0], evidence, review);
                    if (!result.Approved)
                    {
                        await stderr.WriteLineAsync($"fieri: skill approve: {result.Error}");
                        var refused = new JsonObject { ["fingerprint"] = result.Fingerprint, ["approved"] = false, ["error"] = result.Error };
                        return await WriteAsync(stdout, refused, 1);
                    }
                    return await WriteAsync(stdout, EntryJson(result.Entry!), 0);
                }
                case "revoke":
                {
                    var entry = store.Revoke(positional[0], options.GetValueOrDefault("--reason"));
                    return await WriteAsync(stdout, EntryJson(entry), 0);
                }
                default:
                {
                    // Revoked skills are not listed (SkillStore.List).
                    var skills = new JsonArray();
                    foreach (var entry in store.List()) skills.Add(EntryJson(entry));
                    return await WriteAsync(stdout, new JsonObject { ["store"] = store.Location, ["skills"] = skills }, 0);
                }
            }
        }
        catch (SkillStoreException ex)
        {
            await stderr.WriteLineAsync($"fieri: skill {verb}: {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"fieri: skill {verb}: {ex.Message}");
            return 1;
        }
    }

    // "reusable" is true only for an approved, unrevoked entry; reuse still needs the replay check
    // against the current policy (SkillStore.TryReplay).
    static JsonObject EntryJson(SkillEntry entry)
    {
        var capabilities = new JsonArray();
        foreach (var capability in entry.Capabilities) capabilities.Add(capability);
        return new JsonObject
        {
            ["fingerprint"] = entry.Fingerprint,
            ["status"] = entry.Status.ToString().ToLowerInvariant(),
            ["approved"] = entry.Approved,
            ["revoked"] = entry.Revoked,
            ["reusable"] = entry.Approved,
            ["capabilities"] = capabilities,
            ["addedAt"] = entry.AddedAt,
            ["runKey"] = entry.RunKey,
            ["approvingKey"] = entry.ApprovingKey,
            ["approvedAt"] = entry.ApprovedAt,
            ["revokedAt"] = entry.RevokedAt,
            ["revokeReason"] = entry.RevokeReason,
        };
    }

    static async Task<int> WriteAsync(TextWriter stdout, JsonObject json, int exit)
    {
        await stdout.WriteLineAsync(json.ToJsonString(Indented));
        return exit;
    }

    static async Task<int> UsageAsync(TextWriter stderr)
    {
        await stderr.WriteLineAsync(Usage);
        return 2;
    }

    static bool TryParse(string[] args, string[] allowed, out List<string> positional, out Dictionary<string, string> options)
    {
        positional = [];
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (!allowed.Contains(arg, StringComparer.Ordinal) || options.ContainsKey(arg)) return false;
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return false;
                options[arg] = args[i];
                continue;
            }
            positional.Add(arg);
        }
        return true;
    }

    static async Task<JsonObject> ReadObjectAsync(string path, string what, CancellationToken token)
    {
        var text = await File.ReadAllTextAsync(path, token);
        try
        {
            if (JsonNode.Parse(text) is JsonObject value) return value;
        }
        catch (JsonException ex)
        {
            throw new SkillStoreException($"the {what} is not valid JSON: {ex.Message}");
        }
        throw new SkillStoreException($"the {what} is not a JSON object.");
    }
}
