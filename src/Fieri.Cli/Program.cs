using Fieri.Core;
using Fieri.Compiler;
using System.Text.Json;
namespace Fieri.Cli;

public sealed record CliDiagnostic(string Code, string Message, int Line, int Column, string Severity);
public sealed record AnalyzeReport(CliDiagnostic[] Diagnostics);

public static class Program
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly ObjectSchema EchoSchema = new(new SchemaField("message", SchemaType.String));

    // T-FIE-09: the checked-in self-check is the same restore/build/test sequence the acceptance gate
    // runs. It is kept in code so the command works in any checkout without an examples/ file.
    const string SelfCheckPlan = """
        {
          "evidence": "docs/self-check-evidence.json",
          "steps": [
            { "id": "restore", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["restore", "Fieri.slnx"] } },
            { "id": "build", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["build", "Fieri.slnx", "-c", "Release"] } },
            { "id": "test", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["test", "Fieri.slnx", "-c", "Release"] } }
          ]
        }
        """;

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
        if (args.Length == 1 && args[0] == "self-check")
        {
            try
            {
                return await RunTypedAsync("self-check", PlanCodec.Parse(SelfCheckPlan), stdout, stderr, workingDirectory, processes, token);
            }
            catch (OperationCanceledException) { return 130; }
            catch (Exception ex) { await stderr.WriteLineAsync(ex.Message); return 1; }
        }
        if (args.Length != 2 || args[0] is not ("run" or "analyze"))
        {
            await stderr.WriteLineAsync("Usage: fieri run plan.json | fieri analyze script.csx | fieri self-check");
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
            // T-FIE-08: every plan, echo included, runs on the registry-backed PlanExecutor.
            return await RunTypedAsync(args[1], plan, stdout, stderr, workingDirectory, processes, token);
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex) { await stderr.WriteLineAsync(ex.Message); return 1; }
    }

    // T-FIE-07: typed plans run on the PlanExecutor with only the typed Fieri.Process.Run capability, and
    // produce an evidence manifest (stdout, and the plan's "evidence" path when it declares one).
    // T-FIE-09: a declared evidence path that is a symbolic link is refused before anything runs.
    static async Task<int> RunTypedAsync(string planPath, Plan plan, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, CancellationToken token)
    {
        var root = Path.GetFullPath(workingDirectory);
        if (plan.Evidence is not null)
        {
            var check = EvidencePathPolicy.Check(root, plan.Evidence);
            if (!check.Allowed)
            {
                await stderr.WriteLineAsync($"fieri: {check.Error}");
                return 1;
            }
        }
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, processes, root);
        registry.Register("echo", EchoSchema, EchoSchema, CapabilityEffect.None, (value, _) => ValueTask.FromResult(value.Clone()));
        // T-FIE-08: the plan declares its own rights. WriteRoot resolves against the plan's folder; a plan that
        // declares nothing may write only in its own folder and has no network. Effects are enforced in preflight.
        var planFolder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, planPath))) ?? root;
        var rights = new EffectRights(
            plan.Rights?.WriteRoot is { } writeRoot ? Path.GetFullPath(Path.Combine(planFolder, writeRoot)) : planFolder,
            plan.Rights?.Network ?? false);
        // The process allow-list is checked for the whole plan before any step starts.
        var evidence = ProcessCapability.Preflight(plan, root) is { } rejected
            ? new ExecutionEvidence(PlanFingerprint.Compute(plan), [], ExecutionStatus.InvalidInput, rejected)
            : await new PlanExecutor(registry).ExecuteAsync(plan, null, rights, token);
        if (evidence.Status == ExecutionStatus.EffectDenied)
        {
            // Refused before any step ran: a diagnostic and no step evidence.
            await stderr.WriteLineAsync($"fieri: {evidence.Error}");
            return 1;
        }
        var commit = GitCommit.TryRead(root);
        if (commit is null) await stderr.WriteLineAsync("fieri: warning: the current git commit could not be read; evidence commit is null.");
        var manifest = EvidenceManifest.Build(planPath, commit, evidence, registry, plan)
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await stdout.WriteLineAsync(manifest);
        if (plan.Evidence is not null)
        {
            // The path is checked again at write time; a link planted during the run is refused.
            var written = await EvidencePathPolicy.WriteAsync(root, plan.Evidence, manifest + "\n", CancellationToken.None);
            if (!written.Allowed)
            {
                await stderr.WriteLineAsync($"fieri: {written.Error}");
                return 1;
            }
        }
        if (evidence.Succeeded) return 0;
        await stderr.WriteLineAsync($"fieri: plan {evidence.Status}: {evidence.Error}");
        return evidence.Status == ExecutionStatus.Cancelled ? 130 : 1;
    }
}
