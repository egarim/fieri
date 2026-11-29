using Fieri.Core;
using Fieri.Compiler;
using System.Text.Json;
if (args.Length != 2 || args[0] is not ("run" or "analyze"))
{
    Console.Error.WriteLine("Usage: fieri run plan.json | fieri analyze script.csx");
    return 2;
}
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try
{
    var source = await File.ReadAllTextAsync(args[1], cts.Token);
    if (args[0] == "analyze")
    {
        var diagnostics = ScriptAnalysis.Analyze(source, cts.Token);
        Console.WriteLine(JsonSerializer.Serialize(diagnostics));
        return diagnostics.Any(d => d.Severity == "Error") ? 1 : 0;
    }
    var plan = PlanCodec.Parse(source);
    var findings = new AnalysisPipeline([new DuplicateIdAnalyzer()]).Analyze(plan);
    if (findings.Any(f => f.Blocking)) { Console.WriteLine(JsonSerializer.Serialize(findings)); return 1; }
    var executor = new Executor([new Capability("echo", (value, _) => ValueTask.FromResult(value.Clone()))]);
    var results = await executor.ExecuteAsync(plan.Steps, new HashSet<string>(StringComparer.Ordinal) { "echo" }, cts.Token);
    Console.WriteLine(JsonSerializer.Serialize(results));
    return results.All(r => r.Succeeded) ? 0 : 1;
}
catch (OperationCanceledException) { return 130; }
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
