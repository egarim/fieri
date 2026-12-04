using Fieri.Core;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

// T-FIE-18: "fieri skill add|approve|revoke|list" over the append-only FileSkillStore. Approval needs
// the run's signed evidence and a fieri review of it signed by a different key; the command never
// signs anything itself, so it cannot approve on its own behalf.
static class SkillCommand
{
    internal const string Usage =
        "Usage: fieri skill add <plan.json> --fingerprint <fp> --store <store.jsonl> | " +
        "fieri skill approve <fp> --evidence <signed-evidence.json> --review <review.json> --store <store.jsonl> | " +
        "fieri skill revoke <fp> [--reason <text>] --store <store.jsonl> | " +
        "fieri skill list --store <store.jsonl>";

    static readonly string[] AddOptions = ["--fingerprint", "--store"];
    static readonly string[] ApproveOptions = ["--evidence", "--review", "--store"];
    static readonly string[] RevokeOptions = ["--reason", "--store"];
    static readonly string[] ListOptions = ["--store"];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token)
    {
        if (args.Length < 2) return await UsageAsync(stderr);
        var verb = args[1];
        var allowed = verb switch
        {
            "add" => AddOptions,
            "approve" => ApproveOptions,
            "revoke" => RevokeOptions,
            "list" => ListOptions,
            _ => null,
        };
        if (allowed is null || !TryParse(args[2..], allowed, out var positional, out var options)) return await UsageAsync(stderr);
        string[] required = verb == "revoke" ? ListOptions : allowed;
        if (required.Any(o => !options.ContainsKey(o))) return await UsageAsync(stderr);
        var expectedPositional = verb == "list" ? 0 : 1;
        if (positional.Count != expectedPositional) return await UsageAsync(stderr);

        var store = new FileSkillStore(Path.Combine(workingDirectory, options["--store"]));
        try
        {
            switch (verb)
            {
                case "add":
                {
                    var planJson = await File.ReadAllTextAsync(Path.Combine(workingDirectory, positional[0]), token);
                    var entry = store.Add(options["--fingerprint"], planJson);
                    await stdout.WriteLineAsync($"fieri: skill {entry.Fingerprint} added: {entry.Status} (planHash {entry.PlanHash})");
                    return 0;
                }
                case "approve":
                {
                    var evidence = await ReadObjectAsync(Path.Combine(workingDirectory, options["--evidence"]), "evidence", token);
                    var review = await ReadObjectAsync(Path.Combine(workingDirectory, options["--review"]), "review", token);
                    var entry = store.Approve(positional[0], evidence, review);
                    await stdout.WriteLineAsync($"fieri: skill {entry.Fingerprint} {entry.Status} by {entry.ApprovingKey} (run key {entry.RunKey})");
                    return 0;
                }
                case "revoke":
                {
                    var entry = store.Revoke(positional[0], options.GetValueOrDefault("--reason"));
                    await stdout.WriteLineAsync($"fieri: skill {entry.Fingerprint} {entry.Status}");
                    return 0;
                }
                default:
                {
                    var entries = store.List();
                    await stdout.WriteLineAsync("fingerprint\tstatus\tplanHash\tcapabilities\tapprovingKey");
                    foreach (var entry in entries)
                        await stdout.WriteLineAsync(
                            $"{entry.Fingerprint}\t{entry.Status}\t{entry.PlanHash}\t{string.Join(",", entry.Capabilities)}\t{entry.ApprovingKey ?? "-"}");
                    return 0;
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
