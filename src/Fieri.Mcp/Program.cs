using Fieri.Core;

namespace Fieri.Mcp;

/// <summary>
/// T-FIE-15: <c>fieri mcp --policy &lt;file&gt;</c>. An optional stdio MCP adapter (newline-delimited
/// JSON-RPC 2.0) over the existing Fieri.Core execution and evidence APIs. The caller's policy is
/// loaded once at startup and is used for every <c>run_plan</c> call; no tool call can widen it.
/// Nothing is written to stdout except JSON-RPC messages; diagnostics go to stderr.
/// T-FIE-47: <c>--skill-store &lt;file&gt;</c> adds the read-only tools list_skills and check_skill over that
/// store; <c>--reviewers &lt;keys.json&gt;</c> (only with --skill-store) is its trust anchor (SkillStore.Reviewers).
/// </summary>
public static class Program
{
    const string Usage = "Usage: fieri mcp --policy policy.json [--skill-store skills.jsonl [--reviewers keys.json]]";

    public static async Task<int> Main(string[] args)
    {
        string? policyPath = null, storePath = null, reviewersPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--policy" && i + 1 < args.Length && policyPath is null)
            {
                policyPath = args[++i];
                continue;
            }
            if (args[i] == "--skill-store" && i + 1 < args.Length && storePath is null)
            {
                storePath = args[++i];
                continue;
            }
            if (args[i] == "--reviewers" && i + 1 < args.Length && reviewersPath is null)
            {
                reviewersPath = args[++i];
                continue;
            }
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }
        if (policyPath is null || reviewersPath is not null && storePath is null)
        {
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }

        RunPolicy policy;
        try
        {
            policy = await RunPolicy.LoadAsync(Path.GetFullPath(policyPath));
        }
        catch (RunPolicyException ex)
        {
            await Console.Error.WriteLineAsync($"fieri: --policy '{policyPath}': {ex.Error}");
            return 1;
        }

        // T-FIE-47: the reviewers file and the store are checked once at startup; the tools read the store on each call.
        SkillStore? store = null;
        if (storePath is not null)
        {
            try
            {
                store = new FileSkillStore(storePath);
                if (reviewersPath is not null) store.Reviewers = TrustedKeys.Load(Path.GetFullPath(reviewersPath));
                _ = store.List();
            }
            catch (TrustedKeysException ex)
            {
                await Console.Error.WriteLineAsync($"fieri: --reviewers '{reviewersPath}': {ex.Message}");
                return 1;
            }
            catch (Exception ex) when (ex is SkillStoreException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                await Console.Error.WriteLineAsync($"fieri: --skill-store '{storePath}': {ex.Message}");
                return 1;
            }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var server = new McpServer(policy, Environment.CurrentDirectory, Console.Error, skillStore: store);
        try
        {
            await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
    }
}
