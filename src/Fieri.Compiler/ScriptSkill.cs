using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fieri.Compiler;

// T-FIE-39: run an approved C# skill, opt-in. ScriptSkillRunner runs a skill only when every check
// passes, in this order, and refuses at the first one that fails, before anything is compiled or started:
//   1. the runner is enabled (ScriptSkillOptions.Enabled; off by default);
//   2. a trust anchor is configured (ScriptSkillOptions.TrustAnchor);
//   3. the skill's approval record verifies: it is the exact canonical text that was signed, its Ed25519
//      signature verifies, the signing key is listed in the anchor with the Reviewer role and belongs to an
//      owner other than the skill's author, and it names this skill's name, source hash and schema hash;
//   4. the input matches the skill's input schema (a small, fail-closed subset of JSON Schema);
//   5. the host is Linux and bwrap, prlimit and dotnet are found; otherwise refused, never run unsandboxed.
// The skill is then compiled by Roslyn to a DLL on disk (never loaded into this process) and run as
// `dotnet skill.dll` inside bubblewrap, built by Fieri.Core's BwrapPolicy (--unshare-all, --unshare-net,
// a fresh per-run directory as the only writable bind, prlimit limits). The input goes in on stdin as
// canonical JSON. T-FIE-44: when bwrap itself fails because it cannot create its namespaces, the run is
// reported as a refusal (SandboxUnavailable, "isolation could not be established"), not as a skill that ran.
// R-SEC1: bwrap isolation has not been verified independently; keep this off until it is.
// See docs/CSHARP-EXECUTION.md.

/// <summary>
/// A C# skill: a program with top-level statements that reads its JSON input from standard input and writes
/// its result to standard output. <paramref name="InputSchema"/> is the JSON Schema its input must match.
/// </summary>
/// <param name="Name">The skill's name, as the approval record names it.</param>
/// <param name="Author">The owner who wrote the skill. Its reviewer must be a different owner (R-NOREG1).</param>
public sealed record ScriptSkill(string Name, string Author, string Source, JsonObject InputSchema)
{
    /// <summary>Lower-case hex SHA-256 of the UTF-8 source.</summary>
    public string SourceSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Source ?? "")));

    /// <summary>Lower-case hex SHA-256 of the canonical JSON of the input schema.</summary>
    public string InputSchemaSha256 => Convert.ToHexStringLower(SHA256.HashData(CanonicalJson.Utf8(InputSchema)));

    /// <summary>The name of the assembly compiled from this skill; it never appears in the host process.</summary>
    public string AssemblyName => "fieri-skill-" + SourceSha256[..16];
}

/// <summary>Why a run ended. Everything except <see cref="Ran"/> is a refusal; nothing ran.</summary>
public enum ScriptSkillOutcome
{
    /// <summary>The runner is not enabled (the default).</summary>
    Disabled,
    /// <summary>No trust anchor is configured.</summary>
    NoTrustAnchor,
    /// <summary>The approval record does not verify against the trust anchor or does not name this skill.</summary>
    VerificationFailed,
    /// <summary>The input does not match the skill's input schema, or the schema is not supported.</summary>
    InputRejected,
    /// <summary>
    /// The bwrap sandbox is not available (not Linux, or bwrap, prlimit or dotnet not found, or a bad work root),
    /// or bwrap started but could not create its namespaces, so isolation could not be established and the
    /// skill did not run.
    /// </summary>
    SandboxUnavailable,
    /// <summary>The skill source does not compile.</summary>
    CompileFailed,
    /// <summary>The skill ran inside bwrap; see the exit code and output.</summary>
    Ran,
}

/// <summary>The result of <see cref="ScriptSkillRunner.RunAsync"/>.</summary>
public sealed record ScriptSkillResult(
    ScriptSkillOutcome Outcome,
    string? Reason,
    int? ExitCode = null,
    string? Output = null,
    string? Error = null,
    bool TimedOut = false)
{
    /// <summary>True when the skill was not run.</summary>
    public bool Refused => Outcome != ScriptSkillOutcome.Ran;

    /// <summary>True when the skill ran, exited with 0 and did not time out.</summary>
    public bool Succeeded => Outcome == ScriptSkillOutcome.Ran && ExitCode == 0 && !TimedOut;
}

/// <summary>Options of <see cref="ScriptSkillRunner"/>. The defaults run nothing.</summary>
public sealed record ScriptSkillOptions
{
    /// <summary>Opt-in switch. False (the default) refuses every run before any other check.</summary>
    public bool Enabled { get; init; }

    /// <summary>The keys allowed to approve a skill: only a key listed with the Reviewer role. Null refuses every run.</summary>
    public TrustedKeys? TrustAnchor { get; init; }

    /// <summary>
    /// A dedicated directory (not a home, not a system path) in which each run gets a fresh subdirectory, the
    /// only writable bind inside the sandbox. Null refuses every run.
    /// </summary>
    public string? WorkRoot { get; init; }

    /// <summary>prlimit to use inside the sandbox; null looks it up on PATH. It must lie under a read-only system path.</summary>
    public string? PrlimitPath { get; init; }

    /// <summary>The dotnet host to run the skill with; null looks it up on PATH.</summary>
    public string? DotnetPath { get; init; }

    /// <summary>Process and memory limits applied by prlimit inside the sandbox.</summary>
    public WorkerProcessLimits Limits { get; init; } = WorkerProcessLimits.Default;

    /// <summary>Wall-clock limit of one run; the process tree is killed when it passes.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>The outcome of one sandboxed process.</summary>
public sealed record ScriptSkillProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

/// <summary>Starts the bwrap process. A seam so tests can count starts and see the argument list.</summary>
public interface IScriptSkillProcessStarter
{
    Task<ScriptSkillProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Starts a real process with an argument list (no shell) and kills its tree on timeout.</summary>
public sealed class ProcessScriptSkillStarter : IScriptSkillProcessStarter
{
    public async Task<ScriptSkillProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"'{fileName}' did not start.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException) { } // the process exited before reading its input
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            if (!timedOut) throw;
        }
        return new ScriptSkillProcessResult(process.ExitCode, await output, await error, timedOut);
    }
}

/// <summary>
/// T-FIE-39: the signed approval record of a C# skill. The record is canonical JSON (members sorted, no
/// whitespace) of <c>kind</c>, <c>version</c>, <c>skill</c>, <c>author</c>, <c>sourceSha256</c>,
/// <c>inputSchemaSha256</c>, <c>reviewerPublicKey</c> and a <c>signature</c> object; the Ed25519 signature
/// covers the canonical form of every other member. Only that exact text verifies: any other byte refuses.
/// </summary>
public static class ScriptSkillApproval
{
    public const string Kind = "script-skill-approval";
    public const int Version = 1;

    /// <summary>Signs an approval of <paramref name="skill"/> with a reviewer key; returns the record text.</summary>
    public static string Sign(ScriptSkill skill, SigningKey reviewer)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(reviewer);
        var record = Unsigned(skill, reviewer.PublicKeyBase64);
        var signature = reviewer.Sign(CanonicalJson.Utf8(record));
        record["signature"] = new JsonObject
        {
            ["algorithm"] = EvidenceSigning.Algorithm,
            ["publicKey"] = reviewer.PublicKeyBase64,
            ["signature"] = Convert.ToBase64String(signature),
        };
        return CanonicalJson.Text(record);
    }

    static JsonObject Unsigned(ScriptSkill skill, string reviewerPublicKey) => new()
    {
        ["kind"] = Kind,
        ["version"] = Version,
        ["skill"] = skill.Name,
        ["author"] = skill.Author,
        ["sourceSha256"] = skill.SourceSha256,
        ["inputSchemaSha256"] = skill.InputSchemaSha256,
        ["reviewerPublicKey"] = reviewerPublicKey,
    };

    /// <summary>
    /// Null when <paramref name="recordText"/> is a valid approval of <paramref name="skill"/> by a Reviewer
    /// listed in <paramref name="anchor"/> whose owner is not the skill's author; otherwise the reason.
    /// </summary>
    public static string? Verify(string? recordText, ScriptSkill skill, TrustedKeys anchor)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(anchor);
        if (string.IsNullOrEmpty(recordText)) return "there is no approval record.";
        JsonObject record;
        try
        {
            if (JsonNode.Parse(recordText) is not JsonObject parsed) return "the approval record is not a JSON object.";
            record = parsed;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return "the approval record is not valid JSON.";
        }
        // Only the exact signed text is accepted: no re-formatting, re-escaping or re-encoding of any byte.
        if (!string.Equals(CanonicalJson.Text(record), recordText, StringComparison.Ordinal))
            return "the approval record is not the exact canonical text that was signed.";
        if (Text(record, "kind") != Kind) return $"the approval record is not a '{Kind}'.";
        if (record["version"] is not JsonValue version || version.GetValueKind() != JsonValueKind.Number || version.ToJsonString() != Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
            return $"the approval record is not version {Version}.";
        if (record["signature"] is not JsonObject signatureObject) return "the approval record has no 'signature' object.";
        if (Text(signatureObject, "algorithm") != EvidenceSigning.Algorithm) return "the approval signature algorithm is not Ed25519.";
        if (!TryBase64(Text(signatureObject, "publicKey"), out var publicKey) ||
            !TryBase64(Text(signatureObject, "signature"), out var signature) ||
            !TryBase64(Text(record, "reviewerPublicKey"), out var named))
            return "the approval record does not hold canonical base64 keys and signature.";
        if (publicKey.Length != Ed25519.PublicKeySize || named.Length != Ed25519.PublicKeySize || signature.Length != Ed25519.SignatureSize)
            return "the approval keys or signature have the wrong length.";
        if (!CryptographicOperations.FixedTimeEquals(publicKey, named)) return "the approval's signing key does not match its reviewerPublicKey.";
        var unsigned = record.DeepClone().AsObject();
        unsigned.Remove("signature");
        if (!Ed25519.Verify(CanonicalJson.Utf8(unsigned), signature, publicKey))
            return "the approval's Ed25519 signature does not verify.";
        var reviewer = anchor.Find(publicKey);
        if (reviewer is null) return "the approving key is not in the trust anchor.";
        if (!reviewer.HasRole(TrustedKeyRole.Reviewer)) return $"key '{reviewer.KeyId}' in the trust anchor is not a reviewer.";
        if (string.Equals(reviewer.Owner.Trim(), (skill.Author ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return $"self-approval refused: reviewer '{reviewer.KeyId}' has the same owner as the skill's author.";
        if (Text(record, "skill") != skill.Name) return "the approval record names a different skill.";
        if (Text(record, "author") != skill.Author) return "the approval record names a different author.";
        if (Text(record, "sourceSha256") != skill.SourceSha256) return "the approval record is for a different skill source.";
        if (Text(record, "inputSchemaSha256") != skill.InputSchemaSha256) return "the approval record is for a different input schema.";
        return null;
    }

    static bool TryBase64(string? text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(text)) return false;
        try { bytes = Convert.FromBase64String(text); }
        catch (FormatException) { return false; }
        return Convert.ToBase64String(bytes) == text;
    }

    internal static string? Text(JsonObject value, string name)
    {
        try { return value[name] is JsonValue field && field.GetValueKind() == JsonValueKind.String ? field.GetValue<string>() : null; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return null; }
    }
}

/// <summary>
/// T-FIE-39: checks a skill input against its JSON Schema. Supported keywords: <c>type</c> (string or array
/// of "object", "array", "string", "number", "integer", "boolean", "null"), <c>properties</c>,
/// <c>required</c>, <c>additionalProperties</c> (boolean), <c>items</c>, <c>enum</c>, <c>title</c> and
/// <c>description</c>. Any other keyword refuses the schema, so nothing is accepted by a check that was skipped.
/// </summary>
public static class ScriptSkillInputSchema
{
    static readonly HashSet<string> Keywords = ["type", "properties", "required", "additionalProperties", "items", "enum", "title", "description"];
    static readonly HashSet<string> Types = ["object", "array", "string", "number", "integer", "boolean", "null"];

    /// <summary>Null when <paramref name="input"/> matches <paramref name="schema"/>; otherwise the first mismatch.</summary>
    public static string? Check(JsonNode? input, JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (ScriptSkillApproval.Text(schema, "type") != "object") return "the input schema must have \"type\": \"object\".";
        return Check(input, schema, "$");
    }

    static string? Check(JsonNode? value, JsonObject schema, string path)
    {
        foreach (var keyword in schema.Select(p => p.Key))
            if (!Keywords.Contains(keyword)) return $"the input schema uses the unsupported keyword '{keyword}' at {path}.";

        if (schema["type"] is { } typeNode)
        {
            var types = new List<string>();
            if (typeNode is JsonValue && ScriptSkillApproval.Text(schema, "type") is { } name) types.Add(name);
            else if (typeNode is JsonArray array)
                foreach (var item in array)
                    if (item is JsonValue v && v.GetValueKind() == JsonValueKind.String) types.Add(v.GetValue<string>());
                    else return $"the input schema has a non-string type at {path}.";
            if (types.Count == 0 || types.Any(t => !Types.Contains(t))) return $"the input schema has an unknown type at {path}.";
            if (!types.Any(t => IsType(value, t)))
                return $"{path} must be of type {string.Join(" or ", types)}, but it is {KindName(value)}.";
        }

        if (schema["enum"] is { } enumNode)
        {
            if (enumNode is not JsonArray options) return $"the input schema has a non-array enum at {path}.";
            var text = CanonicalJson.Text(value);
            if (!options.Any(o => CanonicalJson.Text(o) == text)) return $"{path} is not one of the allowed values.";
        }

        if (value is JsonObject obj)
        {
            JsonObject? properties = null;
            if (schema["properties"] is { } propertiesNode)
            {
                if (propertiesNode is not JsonObject p) return $"the input schema has non-object properties at {path}.";
                properties = p;
            }
            if (schema["required"] is { } requiredNode)
            {
                if (requiredNode is not JsonArray required) return $"the input schema has a non-array required at {path}.";
                foreach (var item in required)
                {
                    if (item is not JsonValue r || r.GetValueKind() != JsonValueKind.String) return $"the input schema has a non-string required name at {path}.";
                    var field = r.GetValue<string>();
                    if (!obj.ContainsKey(field)) return $"{path} is missing the required field '{field}'.";
                }
            }
            var additional = true;
            if (schema["additionalProperties"] is { } additionalNode)
            {
                if (additionalNode is not JsonValue a || a.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    return $"the input schema's additionalProperties at {path} must be true or false.";
                additional = a.GetValueKind() == JsonValueKind.True;
            }
            foreach (var (key, child) in obj)
            {
                var childPath = $"{path}.{key}";
                if (properties is not null && properties.TryGetPropertyValue(key, out var childSchema))
                {
                    if (childSchema is not JsonObject childObject) return $"the input schema for {childPath} is not an object.";
                    if (Check(child, childObject, childPath) is { } error) return error;
                }
                else if (!additional) return $"{childPath} is not allowed by the input schema.";
            }
        }

        if (value is JsonArray list && schema["items"] is { } itemsNode)
        {
            if (itemsNode is not JsonObject items) return $"the input schema has non-object items at {path}.";
            for (var i = 0; i < list.Count; i++)
                if (Check(list[i], items, $"{path}[{i}]") is { } error) return error;
        }
        return null;
    }

    static bool IsType(JsonNode? value, string type) => type switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "null" => value is null || value is JsonValue n && n.GetValueKind() == JsonValueKind.Null,
        "string" => value is JsonValue s && s.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue d && d.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue i && i.GetValueKind() == JsonValueKind.Number && decimal.TryParse(i.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && number == decimal.Truncate(number),
        _ => false,
    };

    static string KindName(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "an object",
        JsonArray => "an array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            _ => "null",
        },
        _ => "unknown",
    };
}

/// <summary>
/// T-FIE-39: runs an approved C# skill inside bubblewrap, opt-in. See the file comment and
/// docs/CSHARP-EXECUTION.md. There is no unsandboxed path: every refusal returns before any process starts,
/// and the skill's compiled assembly is written to disk and never loaded into this process.
/// </summary>
public sealed class ScriptSkillRunner(ScriptSkillOptions? options = null, BwrapSandbox? sandbox = null, IScriptSkillProcessStarter? starter = null)
{
    readonly ScriptSkillOptions options = options ?? new ScriptSkillOptions();
    readonly BwrapSandbox sandbox = sandbox ?? new BwrapSandbox();
    readonly IScriptSkillProcessStarter starter = starter ?? new ProcessScriptSkillStarter();
    int processStarts;

    public ScriptSkillOptions Options => options;

    /// <summary>
    /// How many processes this runner has started. Every refusal leaves it unchanged, except a bwrap that
    /// started and could not create its namespaces (counted: bwrap was started, the skill was not).
    /// </summary>
    public int ProcessStarts => Volatile.Read(ref processStarts);

    /// <summary>
    /// The bwrap arguments for a skill: Fieri.Core's <see cref="BwrapPolicy.ToArguments"/> with the dotnet host
    /// running <paramref name="skillDll"/>. Throws when the list would not deny the network.
    /// </summary>
    public static IReadOnlyList<string> SandboxArguments(WorkerPolicy policy, string prlimitPath, string dotnetPath, string skillDll, IEnumerable<string>? readOnlyPaths = null, IEnumerable<string>? homeDirectories = null)
    {
        var arguments = BwrapPolicy.ToArguments(policy, prlimitPath, dotnetPath, [skillDll], readOnlyPaths, homeDirectories);
        var options = arguments.Take(IndexOf(arguments, "--")).ToList();
        if (!options.Contains("--unshare-net") || options.Any(a => a.Equals("--share-net", StringComparison.Ordinal)))
            throw new InvalidOperationException("the bwrap arguments do not deny the network; refused.");
        return arguments;
    }

    static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return list.Count;
    }

    /// <summary>
    /// Runs <paramref name="skill"/> with <paramref name="input"/> when it is enabled, approved by
    /// <paramref name="approvalRecord"/> against the trust anchor, given matching input, and bwrap is available.
    /// Otherwise returns a refusal and starts nothing.
    /// </summary>
    public async Task<ScriptSkillResult> RunAsync(ScriptSkill skill, string? approvalRecord, JsonNode? input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (!options.Enabled)
            return Refuse(ScriptSkillOutcome.Disabled, "C# skill execution is off (opt-in: set ScriptSkillOptions.Enabled).");
        if (options.TrustAnchor is not { } anchor)
            return Refuse(ScriptSkillOutcome.NoTrustAnchor, "no trust anchor is configured (ScriptSkillOptions.TrustAnchor); no approval can be verified.");
        if (ScriptSkillApproval.Verify(approvalRecord, skill, anchor) is { } untrusted)
            return Refuse(ScriptSkillOutcome.VerificationFailed, $"approval verification failed: {untrusted}");
        if (skill.InputSchema is null)
            return Refuse(ScriptSkillOutcome.InputRejected, "input refused: the skill has no input schema.");
        if (ScriptSkillInputSchema.Check(input, skill.InputSchema) is { } mismatch)
            return Refuse(ScriptSkillOutcome.InputRejected, $"input refused: {mismatch}");

        if (!sandbox.IsLinuxHost)
            return Refuse(ScriptSkillOutcome.SandboxUnavailable, "the host is not Linux; C# skills run only under bwrap and there is no unsandboxed fallback.");
        if (sandbox.FindOnPath(BwrapSandbox.BwrapName) is not { } bwrap)
            return Refuse(ScriptSkillOutcome.SandboxUnavailable, "bwrap was not found on PATH; C# skills run only under bwrap and there is no unsandboxed fallback.");
        if ((options.PrlimitPath ?? sandbox.FindOnPath(BwrapSandbox.PrlimitName)) is not { } prlimit)
            return Refuse(ScriptSkillOutcome.SandboxUnavailable, "prlimit was not found on PATH; the sandbox limits cannot be applied.");
        if ((options.DotnetPath ?? sandbox.FindOnPath("dotnet")) is not { } dotnetFound)
            return Refuse(ScriptSkillOutcome.SandboxUnavailable, "dotnet was not found on PATH; the skill cannot be run inside the sandbox.");
        if (string.IsNullOrWhiteSpace(options.WorkRoot) || !Directory.Exists(options.WorkRoot))
            return Refuse(ScriptSkillOutcome.SandboxUnavailable, "no existing work root is configured (ScriptSkillOptions.WorkRoot).");

        string runDirectory;
        try
        {
            BwrapPolicy.CheckWritableRoot(Path.GetFullPath(options.WorkRoot), sandbox.HomeDirectories);
            runDirectory = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(options.WorkRoot), "run-" + Guid.NewGuid().ToString("N"))).FullName;
        }
        catch (Exception ex) when (ex is WorkerPolicyException or IOException or UnauthorizedAccessException)
        {
            return Refuse(ScriptSkillOutcome.SandboxUnavailable, $"the work root cannot be used: {ex.Message}");
        }

        try
        {
            IReadOnlyList<string> arguments;
            try
            {
                var policy = WorkerPolicy.Build(runDirectory, limits: options.Limits) with { Timeout = options.Timeout };
                var dotnet = ProcessPolicy.ResolveLinks(dotnetFound);
                var dotnetRoot = Path.GetDirectoryName(dotnet)!;
                IEnumerable<string> readOnly = BwrapPolicy.SystemPaths.Any(s => dotnetRoot == s || dotnetRoot.StartsWith(s + "/", StringComparison.Ordinal))
                    ? sandbox.ReadOnlyPaths
                    : [.. sandbox.ReadOnlyPaths, dotnetRoot];
                var dll = Path.Combine(runDirectory, skill.AssemblyName + ".dll");
                arguments = SandboxArguments(policy, prlimit, dotnet, dll, readOnly, sandbox.HomeDirectories);
                if (Compile(skill, runDirectory) is { } compileError)
                    return Refuse(ScriptSkillOutcome.CompileFailed, compileError);
            }
            catch (Exception ex) when (ex is WorkerPolicyException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                return Refuse(ScriptSkillOutcome.SandboxUnavailable, $"the bwrap sandbox cannot be set up: {ex.Message}");
            }

            Interlocked.Increment(ref processStarts);
            var result = await starter.RunAsync(bwrap, arguments, CanonicalJson.Text(input), options.Timeout, cancellationToken);
            if (IsIsolationFailure(result))
                return new ScriptSkillResult(ScriptSkillOutcome.SandboxUnavailable,
                    $"isolation could not be established: bwrap could not create its namespaces, so the skill did not run (there is no unsandboxed fallback). bwrap said: {result.StandardError.Trim()}",
                    result.ExitCode, result.StandardOutput, result.StandardError);
            return new ScriptSkillResult(ScriptSkillOutcome.Ran, result.TimedOut ? "the skill timed out and was killed." : null,
                result.ExitCode, result.StandardOutput, result.StandardError, result.TimedOut);
        }
        finally
        {
            try { Directory.Delete(runDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static ScriptSkillResult Refuse(ScriptSkillOutcome outcome, string reason) => new(outcome, reason);

    /// <summary>
    /// True when bwrap failed before running anything because it could not create its namespaces: a non-zero
    /// exit, no output, and bwrap's own "bwrap: " error naming a namespace, the uid map or unshare. A skill
    /// that printed such a line itself would be reported as refused rather than failed; neither succeeds.
    /// </summary>
    static bool IsIsolationFailure(ScriptSkillProcessResult result)
    {
        if (result.TimedOut || result.ExitCode == 0 || result.StandardOutput.Length != 0) return false;
        var error = result.StandardError.TrimStart();
        return error.StartsWith("bwrap: ", StringComparison.Ordinal) &&
            (error.Contains("namespace", StringComparison.OrdinalIgnoreCase) ||
             error.Contains("uid map", StringComparison.OrdinalIgnoreCase) ||
             error.Contains("unshare", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The namespaces every skill can use without a using directive.</summary>
    public const string GlobalUsings =
        "global using System; global using System.IO; global using System.Linq; global using System.Collections.Generic; " +
        "global using System.Text.Json; global using System.Text.Json.Nodes;";

    // Compiles the skill to <AssemblyName>.dll and its runtimeconfig.json in the run directory. Emitting
    // writes bytes to a file; the assembly is never loaded here. Null on success; otherwise the diagnostics.
    static string? Compile(ScriptSkill skill, string directory)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var tree = CSharpSyntaxTree.ParseText(skill.Source ?? "", parse, path: "skill.cs");
        var usings = CSharpSyntaxTree.ParseText(GlobalUsings, parse, path: "usings.cs");
        var compilation = CSharpCompilation.Create(
            skill.AssemblyName,
            [usings, tree],
            FrameworkReferences(),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release, nullableContextOptions: NullableContextOptions.Enable));
        var dll = Path.Combine(directory, skill.AssemblyName + ".dll");
        Microsoft.CodeAnalysis.Emit.EmitResult emitted;
        using (var stream = new FileStream(dll, FileMode.CreateNew, FileAccess.Write))
            emitted = compilation.Emit(stream, cancellationToken: CancellationToken.None);
        if (!emitted.Success)
        {
            var errors = emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => $"{d.Location.GetLineSpan().StartLinePosition.Line + 1}:{d.Id} {d.GetMessage()}");
            return "the skill does not compile: " + string.Join("; ", errors);
        }
        var runtime = new JsonObject
        {
            ["runtimeOptions"] = new JsonObject
            {
                ["tfm"] = $"net{Environment.Version.Major}.{Environment.Version.Minor}",
                ["framework"] = new JsonObject { ["name"] = "Microsoft.NETCore.App", ["version"] = $"{Environment.Version.Major}.{Environment.Version.Minor}.0" },
            },
        };
        File.WriteAllText(Path.Combine(directory, skill.AssemblyName + ".runtimeconfig.json"), runtime.ToJsonString());
        return null;
    }

    // The shared framework's assemblies as metadata references (read as files, not loaded).
    static IEnumerable<MetadataReference> FrameworkReferences()
    {
        var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var trusted = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return trusted
            .Where(p => string.Equals(Path.GetDirectoryName(p), runtimeDirectory, StringComparison.Ordinal))
            .Select(p => MetadataReference.CreateFromFile(p));
    }
}
