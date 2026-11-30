using Fieri.Core;
using Fieri.Compiler;
using System.Text.Json;
namespace Fieri.Cli;

public sealed record CliDiagnostic(string Code, string Message, int Line, int Column, string Severity);
public sealed record AnalyzeReport(CliDiagnostic[] Diagnostics);

public static class Program
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        return await RunAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory, cts.Token);
    }

    // Entry point used by Main and by tests. Relative paths resolve against workingDirectory.
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token = default)
    {
        if (args.Length != 2 || args[0] is not ("run" or "analyze"))
        {
            await stderr.WriteLineAsync("Usage: fieri run plan.json | fieri analyze script.csx");
            return 2;
        }
        try
        {
            var source = await File.ReadAllTextAsync(Path.Combine(workingDirectory, args[1]), token);
            if (args[0] == "analyze")
            {
                // Compilation diagnostics only; the script is never executed.
                var findings = ScriptAnalysis.Analyze(source, token);
                var report = new AnalyzeReport(findings.Select(f => new CliDiagnostic(f.Id, f.Message, f.Line, f.Column, f.Severity)).ToArray());
                await stdout.WriteLineAsync(JsonSerializer.Serialize(report, Json));
                return findings.Any(d => d.Severity == "Error") ? 1 : 0;
            }
            var plan = PlanCodec.Parse(source);
            var blocking = new AnalysisPipeline([new DuplicateIdAnalyzer()]).Analyze(plan);
            if (blocking.Any(f => f.Blocking)) { await stdout.WriteLineAsync(JsonSerializer.Serialize(blocking, Json)); return 1; }
            var executor = new Executor([new Capability("echo", (value, _) => ValueTask.FromResult(value.Clone()))]);
            var results = await executor.ExecuteAsync(plan.Steps, new HashSet<string>(StringComparer.Ordinal) { "echo" }, token);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(results, Json));
            return results.All(r => r.Succeeded) ? 0 : 1;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex) { await stderr.WriteLineAsync(ex.Message); return 1; }
    }
}
