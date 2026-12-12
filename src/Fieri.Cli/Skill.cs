using Fieri.Core;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

// T-FIE-18: "fieri skill add|approve|revoke|list" over the append-only skill store (a FileSkillStore,
// or any SkillStore a caller passes in, such as a MemorySkillStore). Every command prints JSON on stdout. Approval needs the run's signed evidence and a fieri review of it signed by a
// different key; the command never signs anything itself, so it cannot approve on its own behalf.
// T-FIE-38: "approve" and "list" take --reviewers <keys.json>, the trust anchor (SkillStore.Reviewers) from the
// command line, and "fieri skill reviewers <keys.json>" checks and prints such a file. A reviewers file that is
// missing, unreadable or malformed refuses the command before the store is touched. Without --reviewers the
// commands behave and print exactly as before.
// T-FIE-51: "fieri skill head [--expect <hash>]" prints the store's hash-chain head; with --expect it exits 1
// unless the head is exactly that hash, so a pinned head catches any removed, edited or reordered record.
// T-FIE-56: "approve", "list" and "reviewers" also take --reviewers-root <dir>, a signed fieri-reviewers/1
// envelope pinned by the root's root.pub (ReviewerRegistry). It is verified before the store is opened: a
// tampered, wrong-root or expired registry refuses the command and nothing is written. --reviewers and
// --reviewers-root are exclusive.
// T-FIE-58: "revoke" takes --key <reviewer key> with --reviewers or --reviewers-root (always together) and writes
// a revocation signed by that key, recorded as revoked by its listed key id. A key that is not a listed reviewer
// refuses the command and nothing is written. "revoke" also accepts the "name" label of one live skill in place
// of its fingerprint.
public static class SkillCommand
{
    internal const string Usage =
        "Usage: fieri skill add <plan.json> [--store store.jsonl] | " +
        "fieri skill approve <fingerprint> --evidence <signed-evidence.json> --review <review.json> [--reviewers keys.json | --reviewers-root dir] [--store store.jsonl] | " +
        "fieri skill revoke <fingerprint|name> [--reason text] [--key reviewer.key (--reviewers keys.json | --reviewers-root dir)] [--store store.jsonl] | " +
        "fieri skill list [--reviewers keys.json | --reviewers-root dir] [--store store.jsonl] | " +
        "fieri skill head [--expect hash] [--store store.jsonl] | " +
        "fieri skill reviewers <keys.json> | fieri skill reviewers --reviewers-root dir";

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
            "approve" => ["--evidence", "--review", "--reviewers", "--reviewers-root", "--store"],
            "revoke" => ["--reason", "--key", "--reviewers", "--reviewers-root", "--store"],
            "list" => ["--reviewers", "--reviewers-root", "--store"],
            "head" => ["--expect", "--store"],
            "reviewers" => ["--reviewers-root"],
            _ => null,
        };
        if (allowed is null || !TryParse(args[2..], allowed, out var positional, out var options)) return await UsageAsync(stderr);
        if (verb == "approve" && (!options.ContainsKey("--evidence") || !options.ContainsKey("--review"))) return await UsageAsync(stderr);
        var hasRoot = options.TryGetValue("--reviewers-root", out var reviewersRoot);
        if (hasRoot && options.ContainsKey("--reviewers")) return await UsageAsync(stderr);
        // T-FIE-58: a signed revocation needs both the key and the reviewers it must be listed in.
        if (verb == "revoke" && options.ContainsKey("--key") != (hasRoot || options.ContainsKey("--reviewers"))) return await UsageAsync(stderr);
        if (positional.Count != (verb is "list" or "head" || (verb == "reviewers" && hasRoot) ? 0 : 1)) return await UsageAsync(stderr);
        if (store is not null && options.ContainsKey("--store")) return await UsageAsync(stderr);

        // T-FIE-56: the signed registry is verified first; FromRoot only reads, so a refusal writes nothing.
        ReviewerRegistry? registry = null;
        if (hasRoot)
        {
            try { registry = ReviewerRegistry.FromRoot(Path.Combine(workingDirectory, reviewersRoot!)); }
            catch (ReviewerRegistryException ex)
            {
                await stderr.WriteLineAsync($"fieri: skill {verb}: reviewers root refused: {ex.Message}");
                return 1;
            }
        }

        if (verb == "reviewers")
            return registry is not null
                ? await PrintReviewersAsync(registry.Reviewers, new JsonObject
                {
                    ["reviewersRoot"] = registry.RootDirectory,
                    ["root"] = registry.Root,
                    ["expires"] = ReviewerRegistry.Timestamp(registry.Expires),
                }, stdout)
                : await ReviewersAsync(Path.Combine(workingDirectory, positional[0]), stdout, stderr);

        // T-FIE-38: the anchor is loaded before the store is opened, so a bad reviewers file writes nothing.
        TrustedKeys? anchor = registry?.Reviewers;
        string? anchorPath = registry?.RootDirectory;
        if (options.TryGetValue("--reviewers", out var reviewersPath))
        {
            anchorPath = Path.GetFullPath(Path.Combine(workingDirectory, reviewersPath));
            try { anchor = TrustedKeys.Load(anchorPath); }
            catch (TrustedKeysException ex)
            {
                await stderr.WriteLineAsync($"fieri: skill {verb}: reviewers refused: {ex.Message}");
                return 1;
            }
        }

        // A store passed in by the caller gets the anchor only for this command.
        var previousAnchor = store?.Reviewers;
        var callerStore = store;
        try
        {
            // T-FIE-51: a store file the CLI opens is hash-chained; a store passed in keeps its own setting.
            store ??= new FileSkillStore(options.TryGetValue("--store", out var storePath)
                ? Path.Combine(workingDirectory, storePath)
                : FileSkillStore.DefaultPath()) { HashChain = true };
            if (anchor is not null) store.Reviewers = anchor;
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
                case "head":
                {
                    var head = store.Head();
                    var json = new JsonObject { ["store"] = store.Location, ["head"] = head };
                    if (!options.TryGetValue("--expect", out var expectedText)) return await WriteAsync(stdout, json, 0);
                    var expected = expectedText.Trim().ToLowerInvariant();
                    var matches = string.Equals(head, expected, StringComparison.Ordinal);
                    json["expected"] = expected;
                    json["matches"] = matches;
                    // True when the pinned head is an earlier record of this chain: the store has only grown since.
                    json["containsExpected"] = store.ContainsHead(expected);
                    if (!matches) await stderr.WriteLineAsync($"fieri: skill head: the store head is {head}, expected {expected}.");
                    return await WriteAsync(stdout, json, matches ? 0 : 1);
                }
                case "revoke":
                    return await RevokeAsync(store, anchor, positional[0], options, workingDirectory, stdout, stderr);
                default:
                {
                    // Revoked skills are not listed (SkillStore.List).
                    var skills = new JsonArray();
                    foreach (var entry in store.List())
                    {
                        var json = EntryJson(entry);
                        if (anchor is not null)
                        {
                            // T-FIE-38: an approval that no longer satisfies the reviewers file does not count.
                            var refusal = store.AnchorRefusal(entry);
                            json["reusable"] = entry.Approved && refusal is null;
                            json["anchorRefusal"] = refusal;
                        }
                        skills.Add(json);
                    }
                    var listing = new JsonObject { ["store"] = store.Location, ["skills"] = skills };
                    if (anchorPath is not null) listing[registry is null ? "reviewers" : "reviewersRoot"] = anchorPath;
                    return await WriteAsync(stdout, listing, 0);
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
        finally
        {
            if (callerStore is not null && anchor is not null) callerStore.Reviewers = previousAnchor;
        }
    }

    // T-FIE-58: revokes by fingerprint or by the name label of exactly one live skill. With --key the revocation is
    // signed and the key must be a listed reviewer; a refusal prints {"fingerprint", "revoked": false, "error"}.
    static async Task<int> RevokeAsync(SkillStore store, TrustedKeys? anchor, string skill, Dictionary<string, string> options,
        string workingDirectory, TextWriter stdout, TextWriter stderr)
    {
        var fingerprint = Resolve(store, skill);
        var reason = options.GetValueOrDefault("--reason");
        SkillEntry entry;
        if (options.TryGetValue("--key", out var keyPath))
        {
            SigningKey key;
            try { key = SigningKey.Load(Path.Combine(workingDirectory, keyPath)); }
            catch (SigningKeyException ex)
            {
                await stderr.WriteLineAsync($"fieri: skill revoke: key refused: {ex.Message}");
                return 1;
            }
            using (key)
            {
                var listed = anchor!.Find(key.PublicKey);
                try
                {
                    if (listed is null) throw new SkillStoreException("revocation refused: the key is not a listed reviewer.");
                    if (!listed.HasRole(TrustedKeyRole.Reviewer)) throw new SkillStoreException($"revocation refused: key '{listed.KeyId}' is not a reviewer.");
                    entry = store.Revoke(fingerprint, reason, key, listed.KeyId);
                }
                catch (SkillStoreException ex)
                {
                    await stderr.WriteLineAsync($"fieri: skill revoke: {ex.Message}");
                    return await WriteAsync(stdout, new JsonObject { ["fingerprint"] = fingerprint, ["revoked"] = false, ["error"] = ex.Message }, 1);
                }
            }
        }
        else entry = store.Revoke(fingerprint, reason);
        var json = EntryJson(entry);
        json["name"] = PlanName(entry);
        json["revokedBy"] = entry.RevokedBy;
        json["revokerKey"] = entry.RevokerKey;
        json["revocationSignature"] = entry.RevocationSignature;
        return await WriteAsync(stdout, json, 0);
    }

    // A fingerprint stays as given (the store checks it); anything else must be the name of exactly one live skill.
    static string Resolve(SkillStore store, string skill)
    {
        var value = skill.Trim();
        if (value.Length == 64 && value.All(Uri.IsHexDigit)) return value;
        var named = store.List().Where(e => string.Equals(PlanName(e), value, StringComparison.Ordinal)).ToArray();
        return named.Length switch
        {
            1 => named[0].Fingerprint,
            0 => throw new SkillStoreException($"no live skill is named '{value}'; give its fingerprint."),
            _ => throw new SkillStoreException($"{named.Length} live skills are named '{value}'; give the fingerprint."),
        };
    }

    // The optional "name" label of the stored plan, or null.
    static string? PlanName(SkillEntry entry)
    {
        try
        {
            return JsonNode.Parse(entry.Plan) is JsonObject plan && plan["name"] is JsonValue name && name.GetValueKind() == JsonValueKind.String
                ? name.GetValue<string>() : null;
        }
        catch (JsonException) { return null; }
    }

    // T-FIE-38: "fieri skill reviewers <keys.json>" loads the file with the same checks approve and list apply
    // and prints every key with its roles; "reviewer" is true for a key that may approve a skill.
    static async Task<int> ReviewersAsync(string path, TextWriter stdout, TextWriter stderr)
    {
        var fullPath = Path.GetFullPath(path);
        TrustedKeys keys;
        try { keys = TrustedKeys.Load(fullPath); }
        catch (TrustedKeysException ex)
        {
            await stderr.WriteLineAsync($"fieri: skill reviewers: reviewers refused: {ex.Message}");
            return 1;
        }
        return await PrintReviewersAsync(keys, new JsonObject { ["reviewers"] = fullPath }, stdout);
    }

    static async Task<int> PrintReviewersAsync(TrustedKeys keys, JsonObject output, TextWriter stdout)
    {
        var listed = new JsonArray();
        foreach (var key in keys.Keys)
        {
            var roles = new JsonArray();
            if (key.HasRole(TrustedKeyRole.Runner)) roles.Add("runner");
            if (key.HasRole(TrustedKeyRole.Reviewer)) roles.Add("reviewer");
            listed.Add(new JsonObject
            {
                ["keyId"] = key.KeyId,
                ["owner"] = key.Owner,
                ["publicKey"] = Convert.ToBase64String(key.PublicKey),
                ["roles"] = roles,
                ["reviewer"] = key.HasRole(TrustedKeyRole.Reviewer),
            });
        }
        output["keys"] = listed;
        return await WriteAsync(stdout, output, 0);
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
