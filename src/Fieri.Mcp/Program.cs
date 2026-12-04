using Fieri.Core;

namespace Fieri.Mcp;

/// <summary>
/// T-FIE-15: <c>fieri mcp --policy &lt;file&gt;</c>. An optional stdio MCP adapter (newline-delimited
/// JSON-RPC 2.0) over the existing Fieri.Core execution and evidence APIs. The caller's policy is
/// loaded once at startup and is used for every <c>run_plan</c> call; no tool call can widen it.
/// Nothing is written to stdout except JSON-RPC messages; diagnostics go to stderr.
/// </summary>
public static class Program
{
    const string Usage = "Usage: fieri mcp --policy policy.json";

    public static async Task<int> Main(string[] args)
    {
        string? policyPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--policy" && i + 1 < args.Length && policyPath is null)
            {
                policyPath = args[++i];
                continue;
            }
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }
        if (policyPath is null)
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

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var server = new McpServer(policy, Environment.CurrentDirectory, Console.Error);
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
