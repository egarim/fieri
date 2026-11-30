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
    public static Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token = default) =>
        RunAsync(args, stdout, stderr, workingDirectory, new ProcessToolRunner(stderr), token);

    // Same as above with an injectable process runner for Fieri.Process.Run (tests may use a fake).
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, CancellationToken token = default)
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
            if (plan.Evidence is not null || plan.Steps.Any(s => s.Capability != "echo"))
                return await RunTypedAsync(args[1], plan, stdout, stderr, workingDirectory, processes, token);
            // Echo-only plans keep the T-FIE-02 output format.
            var executor = new Executor([new Capability("echo", (value, _) => ValueTask.FromResult(value.Clone()))]);
            var results = await executor.ExecuteAsync(plan.Steps, new HashSet<string>(StringComparer.Ordinal) { "echo" }, token);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(results, Json));
            return results.All(r => r.Succeeded) ? 0 : 1;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex) { await stderr.WriteLineAsync(ex.Message); return 1; }
    }

    // T-FIE-07: typed plans run on the PlanExecutor with only the typed Fieri.Process.Run capability, and
    // produce an evidence manifest (stdout, and the plan's "evidence" path when it declares one).
    static async Task<int> RunTypedAsync(string planPath, Plan plan, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, CancellationToken token)
    {
        var root = Path.GetFullPath(workingDirectory);
        string? evidencePath = null;
        if (plan.Evidence is not null)
        {
            evidencePath = Path.GetFullPath(Path.Combine(root, plan.Evidence));
            if (Path.IsPathRooted(plan.Evidence) || !evidencePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                !evidencePath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                await stderr.WriteLineAsync("Plan evidence path must be a relative .json path inside the working directory.");
                return 1;
            }
        }
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, processes, root);
        // The process allow-list is checked for the whole plan before any step starts.
        var evidence = ProcessCapability.Preflight(plan, root) is { } rejected
            ? new ExecutionEvidence(PlanFingerprint.Compute(plan), [], ExecutionStatus.InvalidInput, rejected)
            : await new PlanExecutor(registry).ExecuteAsync(plan, null, token);
        var commit = GitCommit.TryRead(root);
        if (commit is null) await stderr.WriteLineAsync("fieri: warning: the current git commit could not be read; evidence commit is null.");
        var manifest = EvidenceManifest.Build(planPath, commit, evidence, registry, plan)
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (evidencePath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(evidencePath)!);
            await File.WriteAllTextAsync(evidencePath, manifest + "\n", CancellationToken.None);
        }
        await stdout.WriteLineAsync(manifest);
        if (evidence.Succeeded) return 0;
        await stderr.WriteLineAsync($"fieri: plan {evidence.Status}: {evidence.Error}");
        return evidence.Status == ExecutionStatus.Cancelled ? 130 : 1;
    }
}
