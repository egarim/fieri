using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
namespace Fieri.Core;

// REQ-3 / REQ-6 / T-FIE-07: Fieri runs its own restore, build and test as a Fieri plan.
// The dotnet.* capabilities are trusted host capabilities with fixed verbs and fixed argument lists.
// A plan supplies only a solution path inside the working directory and a configuration name; it can
// never choose the executable, the verb or extra arguments. There is no general shell/process capability.

public sealed record TestCounts(int Total, int Passed, int Failed, int Skipped);

/// <summary>One fixed dotnet invocation. Verb is "restore", "build" or "test".</summary>
public sealed record DotnetInvocation(string Verb, string Solution, string? Configuration, string WorkingDirectory);

public sealed record DotnetToolResult(int ExitCode, TestCounts? TestCounts = null);

/// <summary>Runs one fixed dotnet invocation. Tests substitute a fake; the CLI uses <see cref="ProcessDotnetToolRunner"/>.</summary>
public interface IDotnetToolRunner
{
    Task<DotnetToolResult> RunAsync(DotnetInvocation invocation, CancellationToken cancellationToken);
}

public static class DotnetCapabilities
{
    public const string Restore = "dotnet.restore";
    public const string Build = "dotnet.build";
    public const string Test = "dotnet.test";
    /// <summary>Version of the dotnet.* capability contract (schemas and argument lists).</summary>
    public const string Version = "1.0.0";

    public static readonly ObjectSchema RestoreInput = new(new SchemaField("solution", SchemaType.String));
    public static readonly ObjectSchema BuildInput = new(new SchemaField("solution", SchemaType.String), new SchemaField("configuration", SchemaType.String));
    public static readonly ObjectSchema TestInput = BuildInput;
    public static readonly ObjectSchema StepOutput = new(new SchemaField("result", SchemaType.String), new SchemaField("exitCode", SchemaType.Number));
    public static readonly ObjectSchema TestOutput = new(
        new SchemaField("result", SchemaType.String), new SchemaField("exitCode", SchemaType.Number), new SchemaField("testCounts", SchemaType.Object));

    static readonly Regex ConfigurationName = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
    static readonly Regex SolutionPath = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}\.slnx?$", RegexOptions.CultureInvariant);

    public static void Register(CapabilityRegistry registry, IDotnetToolRunner runner, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(runner);
        var root = Path.GetFullPath(workingDirectory);

        registry.Register(Restore, RestoreInput, StepOutput, CapabilityEffect.Process, async (input, token) =>
        {
            var result = await runner.RunAsync(new DotnetInvocation("restore", CheckSolution(root, input), null, root), token);
            return Finish(Restore, result.ExitCode, null, null);
        }, version: Version);

        registry.Register(Build, BuildInput, StepOutput, CapabilityEffect.Process, async (input, token) =>
        {
            var result = await runner.RunAsync(new DotnetInvocation("build", CheckSolution(root, input), CheckConfiguration(input), root), token);
            return Finish(Build, result.ExitCode, null, null);
        }, version: Version);

        registry.Register(Test, TestInput, TestOutput, CapabilityEffect.Process, async (input, token) =>
        {
            var result = await runner.RunAsync(new DotnetInvocation("test", CheckSolution(root, input), CheckConfiguration(input), root), token);
            var counts = result.TestCounts;
            string? failure =
                counts is null ? "no test results were reported" :
                counts.Failed > 0 ? $"{counts.Failed} of {counts.Total} tests failed" :
                counts.Total == 0 ? "no tests ran" :
                null;
            return Finish(Test, result.ExitCode, counts ?? new TestCounts(0, 0, 0, 0), failure);
        }, version: Version);
    }

    static JsonElement Finish(string capability, int exitCode, TestCounts? counts, string? failure)
    {
        if (failure is null && exitCode != 0) failure = $"{capability} exited with code {exitCode}";
        var output = new JsonObject { ["result"] = failure is null ? "success" : "failure", ["exitCode"] = exitCode };
        if (counts is not null)
            output["testCounts"] = new JsonObject { ["total"] = counts.Total, ["passed"] = counts.Passed, ["failed"] = counts.Failed, ["skipped"] = counts.Skipped };
        var element = JsonSerializer.SerializeToElement(output);
        if (failure is not null) throw new CapabilityFailureException(element, failure);
        return element;
    }

    static string CheckSolution(string root, JsonElement input)
    {
        var solution = input.GetProperty("solution").GetString() ?? "";
        if (!SolutionPath.IsMatch(solution) || solution.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Solution must be a relative .sln or .slnx path inside the working directory.");
        var full = Path.GetFullPath(Path.Combine(root, solution));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(full))
            throw new ArgumentException("Solution file not found inside the working directory.");
        return solution;
    }

    static string CheckConfiguration(JsonElement input)
    {
        var configuration = input.GetProperty("configuration").GetString() ?? "";
        if (!ConfigurationName.IsMatch(configuration)) throw new ArgumentException("Configuration must be a plain name such as Release.");
        return configuration;
    }

    /// <summary>The fixed argument list for an invocation. Only the solution path and configuration vary.</summary>
    public static IReadOnlyList<string> Arguments(DotnetInvocation invocation, string? resultsDirectory = null) => invocation.Verb switch
    {
        "restore" => ["restore", invocation.Solution, "--disable-build-servers"],
        "build" => ["build", invocation.Solution, "-c", invocation.Configuration!, "--no-restore", "--disable-build-servers", "-nologo"],
        "test" => ["test", invocation.Solution, "-c", invocation.Configuration!, "--no-build", "--logger", "trx",
            "--results-directory", resultsDirectory ?? throw new ArgumentNullException(nameof(resultsDirectory))],
        _ => throw new ArgumentException($"Unsupported dotnet verb '{invocation.Verb}'."),
    };
}

/// <summary>Reads the Counters of a VSTest TRX file.</summary>
public static class TrxCounts
{
    public static TestCounts Parse(string trxXml)
    {
        using var reader = XmlReader.Create(new StringReader(trxXml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var counters = XDocument.Load(reader).Descendants().FirstOrDefault(e => e.Name.LocalName == "Counters")
            ?? throw new FormatException("TRX file has no Counters element.");
        int Read(string name) => int.TryParse((string?)counters.Attribute(name), out var v) ? v : 0;
        var total = Read("total");
        var executed = Read("executed");
        var failed = Read("failed") + Read("error") + Read("timeout") + Read("aborted");
        return new TestCounts(total, Read("passed"), failed, Math.Max(0, total - executed));
    }

    public static TestCounts Sum(IEnumerable<TestCounts> counts) =>
        counts.Aggregate(new TestCounts(0, 0, 0, 0), (a, b) => new(a.Total + b.Total, a.Passed + b.Passed, a.Failed + b.Failed, a.Skipped + b.Skipped));
}

/// <summary>Runs the real dotnet host with a fixed argument list. Child output is forwarded to <c>log</c>.</summary>
public sealed class ProcessDotnetToolRunner(TextWriter log) : IDotnetToolRunner
{
    public async Task<DotnetToolResult> RunAsync(DotnetInvocation invocation, CancellationToken cancellationToken)
    {
        string? results = invocation.Verb == "test" ? Directory.CreateTempSubdirectory("fieri-self-check-").FullName : null;
        try
        {
            var start = new ProcessStartInfo(DotnetHost())
            {
                WorkingDirectory = invocation.WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in DotnetCapabilities.Arguments(invocation, results)) start.ArgumentList.Add(argument);
            // No lingering MSBuild nodes or compiler servers that would hold the output pipes open.
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            await log.WriteLineAsync($"fieri: dotnet {string.Join(' ', start.ArgumentList)}");
            using var process = new Process { StartInfo = start };
            var gate = new object();
            void Forward(object _, DataReceivedEventArgs e) { if (e.Data is not null) lock (gate) log.WriteLine(e.Data); }
            process.OutputDataReceived += Forward;
            process.ErrorDataReceived += Forward;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try { await process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            TestCounts? counts = null;
            if (results is not null)
            {
                var files = Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories);
                if (files.Length > 0) counts = TrxCounts.Sum(files.Select(f => TrxCounts.Parse(File.ReadAllText(f))));
            }
            return new DotnetToolResult(process.ExitCode, counts);
        }
        finally
        {
            if (results is not null) try { Directory.Delete(results, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static string DotnetHost()
    {
        var current = Environment.ProcessPath;
        if (current is not null && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return current;
        var hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        return !string.IsNullOrEmpty(hostPath) && File.Exists(hostPath) ? hostPath : "dotnet";
    }
}

/// <summary>Reads the checked-out commit from the .git directory without starting a process.</summary>
public static class GitCommit
{
    static readonly Regex Sha = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);

    public static string? TryRead(string startDirectory)
    {
        try
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(startDirectory)); dir is not null; dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(dotGit)) return FromGitDir(dotGit);
                if (File.Exists(dotGit))
                {
                    var line = File.ReadAllText(dotGit).Trim();
                    if (!line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
                    return FromGitDir(Path.GetFullPath(Path.Combine(dir.FullName, line["gitdir:".Length..].Trim())));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    static string? FromGitDir(string gitDir)
    {
        var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
        if (!head.StartsWith("ref:", StringComparison.Ordinal)) return Sha.IsMatch(head) ? head : null;
        var reference = head["ref:".Length..].Trim();
        // Linked worktrees keep branch refs in the common directory.
        var commonFile = Path.Combine(gitDir, "commondir");
        var common = File.Exists(commonFile) ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonFile).Trim())) : gitDir;
        foreach (var dir in new[] { gitDir, common })
        {
            var loose = Path.Combine(dir, reference.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(loose)) { var sha = File.ReadAllText(loose).Trim(); return Sha.IsMatch(sha) ? sha : null; }
        }
        var packed = Path.Combine(common, "packed-refs");
        if (!File.Exists(packed)) return null;
        foreach (var line in File.ReadLines(packed))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length == 2 && parts[1].Trim() == reference && Sha.IsMatch(parts[0])) return parts[0];
        }
        return null;
    }
}

/// <summary>Builds the structured evidence manifest of a typed plan run.</summary>
public static class EvidenceManifest
{
    public static JsonObject Build(string planPath, string? commit, ExecutionEvidence evidence, CapabilityRegistry registry, Plan plan)
    {
        var used = plan.Steps.Select(s => s.Capability).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal);
        var capabilities = new JsonArray();
        foreach (var name in used)
            if (registry.Describe(name) is { } d)
                capabilities.Add(new JsonObject
                {
                    ["name"] = d.Name,
                    ["version"] = d.Version,
                    ["effect"] = d.Effect.ToString().ToLowerInvariant(),
                    ["inputSchema"] = Schema(d.InputSchema),
                    ["outputSchema"] = Schema(d.OutputSchema),
                });
        var steps = new JsonArray();
        foreach (var step in evidence.Steps)
        {
            var entry = new JsonObject
            {
                ["id"] = step.StepId,
                ["capability"] = step.Capability,
                ["inputs"] = JsonNode.Parse(step.Input.GetRawText()),
                ["result"] = step.Output is { } o && o.TryGetProperty("result", out var r) ? r.GetString() : "failure",
                ["exitCode"] = step.Output is { } o2 && o2.TryGetProperty("exitCode", out var e) ? e.GetInt32() : null,
            };
            if (step.Output is { } o3 && o3.TryGetProperty("testCounts", out var counts)) entry["testCounts"] = JsonNode.Parse(counts.GetRawText());
            entry["error"] = step.Error;
            steps.Add(entry);
        }
        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["plan"] = planPath.Replace('\\', '/'),
            ["commit"] = commit,
            ["planHash"] = evidence.PlanFingerprint.ToLowerInvariant(),
            ["status"] = evidence.Status.ToString(),
            ["succeeded"] = evidence.Succeeded,
            ["error"] = evidence.Error,
            ["capabilities"] = capabilities,
            ["steps"] = steps,
        };
    }

    static JsonObject Schema(ObjectSchema schema)
    {
        var node = new JsonObject();
        foreach (var f in schema.Fields) node[f.Name] = f.Type.ToString().ToLowerInvariant();
        return node;
    }
}
