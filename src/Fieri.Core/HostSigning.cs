using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-31: the host signs evidence that was produced elsewhere after checking it, and runs nothing.
// Three checks back the signature: the evidence validates against docs/evidence-schema.json, its
// planHash matches the plan it names, and every listed output file still hashes to the recorded
// value. Nothing from the plan is executed here; this file contains no process runner and no
// capability invocation, only file reads and hashing.

/// <summary>Thrown when <c>fieri sign</c> refuses the evidence; the message is the plain reason.</summary>
public sealed class HostSigningException(string message) : Exception(message);

/// <summary>Constants for the attestation a signature carries (T-FIE-31).</summary>
public static class Attestation
{
    /// <summary>The host checked evidence made elsewhere; it did not run the plan.</summary>
    public const string HostChecked = "host-checked";

    /// <summary>Evidence produced by a host run of the plan (the legacy <c>run --sign</c> path).</summary>
    public const string HostRun = "host-run";

    /// <summary>The role named in evidence signed by the checker.</summary>
    public const string CheckerRole = "checker";
}

/// <summary>
/// Loads the published evidence schema and validates evidence against it. The validator implements
/// the draft 2020-12 subset that <c>docs/evidence-schema.json</c> uses: type, const, required,
/// properties, items and minItems. It is local so the project keeps no new dependency.
/// It fails closed: a schema that uses any keyword outside that subset is refused rather than
/// silently treated as an unconstrained part of the schema, because the signature would otherwise
/// claim a schema check that was never made.
/// </summary>
public static class EvidenceSchema
{
    public const string RelativePath = "docs/evidence-schema.json";

    /// <summary>Keywords this validator understands: the enforced subset plus annotations and containers.</summary>
    static readonly HashSet<string> SupportedKeywords = new(StringComparer.Ordinal)
    {
        // Annotations: documentation only, they constrain nothing.
        "$schema", "$id", "title", "description",
        // Constraints this validator enforces.
        "type", "const", "required", "properties", "items", "minItems",
        // A container of named sub-schemas. Nothing here references them, but they are schemas too.
        "$defs",
    };

    /// <summary>
    /// Finds the schema to check against: first under the working directory, then by walking up from
    /// the running assembly so a checkout or installed tool finds its own copy. Fails closed when the
    /// schema cannot be found, because signing without the published shape check would assert more
    /// than was checked.
    /// </summary>
    public static string Locate(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        var candidates = new List<string> { Path.Combine(Path.GetFullPath(workingDirectory), RelativePath) };
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(typeof(EvidenceSchema).Assembly.Location) })
        {
            if (string.IsNullOrEmpty(start)) continue;
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                candidates.Add(Path.Combine(dir.FullName, RelativePath));
        }
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        throw new HostSigningException(
            $"the evidence schema '{RelativePath}' was not found under the working directory or the Fieri installation.");
    }

    /// <summary>Loads the schema at <paramref name="schemaPath"/> and validates <paramref name="evidence"/>.</summary>
    public static IReadOnlyList<string> Validate(JsonObject evidence, string schemaPath)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        string text;
        try { text = File.ReadAllText(schemaPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HostSigningException($"the evidence schema '{schemaPath}' could not be read: {ex.Message}");
        }
        JsonNode? schema;
        try { schema = JsonNode.Parse(text); }
        catch (JsonException ex)
        {
            throw new HostSigningException($"the evidence schema '{schemaPath}' is not valid JSON: {ex.Message}");
        }
        ThrowIfUnsupported(schema, $"the evidence schema '{schemaPath}'");
        var errors = new List<string>();
        Walk(schema, evidence, "$", errors);
        return errors;
    }

    /// <summary>Validates <paramref name="value"/> against an already parsed schema; returns every error.</summary>
    public static IReadOnlyList<string> Validate(JsonNode? schema, JsonNode? value)
    {
        ThrowIfUnsupported(schema, "the evidence schema");
        var errors = new List<string>();
        Walk(schema, value, "$", errors);
        return errors;
    }

    /// <summary>
    /// Refuses a schema whose shape this validator cannot enforce. The alternative -- ignoring the
    /// unknown keyword -- would let signing write a signature over a schema check that was never
    /// made, so an unknown keyword is a hard failure naming the keyword and where it appears.
    /// </summary>
    static void ThrowIfUnsupported(JsonNode? schema, string description)
    {
        var problems = new List<string>();
        ScanSchema(schema, "$", problems);
        if (problems.Count > 0)
            throw new HostSigningException(
                $"{description} uses an unsupported keyword: {problems[0]}; refusing to sign because the schema check would not cover it.");
    }

    static void ScanSchema(JsonNode? schema, string path, List<string> problems)
    {
        if (schema is not JsonObject rule)
        {
            problems.Add($"{path} is a {Kind(schema)}, not a JSON object");
            return;
        }
        foreach (var (keyword, value) in rule)
        {
            if (!SupportedKeywords.Contains(keyword))
            {
                problems.Add($"'{keyword}' at {path}");
                continue;
            }
            if (keyword is "properties" or "$defs")
            {
                if (value is not JsonObject subschemas)
                {
                    problems.Add($"{path}.{keyword} is not a JSON object of sub-schemas");
                    continue;
                }
                foreach (var (name, subschema) in subschemas)
                    ScanSchema(subschema, $"{path}.{keyword}.{name}", problems);
            }
            else if (keyword == "items")
            {
                ScanSchema(value, $"{path}.items", problems);
            }
        }
    }

    static void Walk(JsonNode? schema, JsonNode? value, string path, List<string> errors)
    {
        if (schema is not JsonObject rule) return;

        if (rule["type"] is { } typeNode && !MatchesType(typeNode, value))
        {
            errors.Add($"{path}: expected {DescribeTypes(typeNode)}, found {Kind(value)}.");
            return;
        }

        if (rule["const"] is { } expected && !JsonNode.DeepEquals(expected, value))
            errors.Add($"{path}: expected {expected.ToJsonString()}, found {value?.ToJsonString() ?? "null"}.");

        if (rule["required"] is JsonArray required && value is JsonObject requiredObject)
        {
            foreach (var item in required)
            {
                var name = item?.GetValue<string>();
                if (name is not null && !requiredObject.ContainsKey(name))
                    errors.Add($"{path}: missing required property '{name}'.");
            }
        }

        if (rule["properties"] is JsonObject properties && value is JsonObject objectValue)
        {
            foreach (var property in properties)
                if (objectValue.TryGetPropertyValue(property.Key, out var propertyValue))
                    Walk(property.Value, propertyValue, $"{path}.{property.Key}", errors);
        }

        if (rule["items"] is { } items && value is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
                Walk(items, array[i], $"{path}[{i}]", errors);
        }

        if (rule["minItems"] is { } minItems && value is JsonArray counted && counted.Count < minItems.GetValue<int>())
            errors.Add($"{path}: expected at least {minItems.GetValue<int>()} items, found {counted.Count}.");
    }

    static bool MatchesType(JsonNode typeNode, JsonNode? value)
    {
        var names = typeNode is JsonArray types
            ? types.Select(t => t?.GetValue<string>()).ToArray()
            : [typeNode.GetValue<string>()];
        return names.Any(name => MatchesType(name, value));
    }

    static bool MatchesType(string? name, JsonNode? value) => name switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue s && s.GetValueKind() == JsonValueKind.String,
        "number" => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue i && i.GetValueKind() == JsonValueKind.Number && i.TryGetValue<long>(out _),
        "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "null" => value is null,
        _ => false,
    };

    static string DescribeTypes(JsonNode typeNode) =>
        typeNode is JsonArray types
            ? string.Join(" or ", types.Select(t => t?.GetValue<string>()))
            : typeNode.GetValue<string>();

    static string Kind(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => v.GetValueKind().ToString(),
        },
        _ => "unknown",
    };
}

/// <summary>
/// One output file the evidence lists, with the SHA-256 it recorded for it (T-FIE-31). The evidence
/// carries an optional top-level <c>outputs</c> array of <c>{"path": "...", "sha256": "..."}</c>.
/// Paths are relative to the working directory, the same root the plan hash is checked against.
/// </summary>
public sealed record EvidenceOutputFile(string Path, string Sha256);

/// <summary>Reads and checks the optional <c>outputs</c> list of an evidence manifest.</summary>
public static class EvidenceOutputHashes
{
    public static IReadOnlyList<EvidenceOutputFile> Listed(JsonObject evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (!evidence.TryGetPropertyValue("outputs", out var node) || node is null) return [];
        if (node is not JsonArray array)
            throw new HostSigningException("the evidence field 'outputs' must be an array of {path, sha256} objects.");
        var listed = new List<EvidenceOutputFile>();
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject entry)
                throw new HostSigningException($"the evidence field 'outputs' entry {i + 1} is not a JSON object.");
            var path = String(entry, "path");
            var hash = String(entry, "sha256");
            if (string.IsNullOrWhiteSpace(path))
                throw new HostSigningException($"the evidence field 'outputs' entry {i + 1} has no 'path'.");
            if (string.IsNullOrWhiteSpace(hash) || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                throw new HostSigningException(
                    $"the evidence field 'outputs' entry {i + 1} ('{path}') does not record a 64-character hex SHA-256.");
            listed.Add(new(path, hash.ToLowerInvariant()));
        }
        return listed;
    }

    /// <summary>
    /// Checks every listed output file against its recorded SHA-256. Throws
    /// <see cref="HostSigningException"/> naming the failed output hash check; returns normally when
    /// there is nothing listed or every file matches.
    /// </summary>
    public static async Task VerifyAsync(JsonObject evidence, string workingDirectory, CancellationToken token = default)
    {
        var listed = Listed(evidence);
        if (listed.Count == 0) return;
        string root;
        try { root = ProcessPolicy.ResolveLinks(Path.GetFullPath(workingDirectory)); }
        catch (SymbolicLinkLoopException ex)
        {
            throw new HostSigningException($"output hash mismatch: the working directory cannot be resolved: {ex.Message}");
        }
        foreach (var output in listed)
        {
            if (Path.IsPathRooted(output.Path))
                throw new HostSigningException($"output hash mismatch: the output file '{output.Path}' must be a relative path.");
            string full, resolved;
            try
            {
                full = Path.GetFullPath(Path.Combine(root, output.Path));
                if (!ProcessPolicy.IsInside(root, full))
                    throw new HostSigningException(
                        $"output hash mismatch: the output file '{output.Path}' resolves outside the working directory.");
                resolved = ProcessPolicy.ResolveLinks(full);
            }
            catch (SymbolicLinkLoopException ex)
            {
                throw new HostSigningException($"output hash mismatch: the output file '{output.Path}' cannot be resolved: {ex.Message}");
            }
            if (!ProcessPolicy.IsInside(root, resolved))
                throw new HostSigningException(
                    $"output hash mismatch: the output file '{output.Path}' resolves outside the working directory.");
            if (!File.Exists(resolved))
                throw new HostSigningException($"output hash mismatch: the listed output file '{output.Path}' was not found.");
            byte[] bytes;
            try { bytes = await File.ReadAllBytesAsync(resolved, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new HostSigningException($"output hash mismatch: the output file '{output.Path}' could not be read: {ex.Message}");
            }
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, output.Sha256, StringComparison.Ordinal))
                throw new HostSigningException(
                    $"output hash mismatch: the output file '{output.Path}' has SHA-256 {actual}, but the evidence records {output.Sha256}.");
        }
    }

    static string? String(JsonObject value, string name)
    {
        try
        {
            return value[name] is JsonValue field && field.GetValueKind() == JsonValueKind.String ? field.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// Writes signed evidence without following a symbolic link at the target, reusing the same safe
/// sequence as run evidence: a new temporary file in the resolved directory is renamed over the
/// target. The write never opens an existing file or link.
/// </summary>
public static class SignedEvidenceFile
{
    public static async Task WriteAsync(string targetPath, string content, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var full = Path.GetFullPath(targetPath);
        if (!full.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new HostSigningException("the signed evidence output path must end with '.json'.");
        if (ProcessPolicy.IsSymbolicLink(full))
            throw new HostSigningException($"the signed evidence output '{targetPath}' is a symbolic link; refusing to write through it.");
        var directory = Path.GetDirectoryName(full)!;
        string resolvedDirectory;
        try { resolvedDirectory = ProcessPolicy.ResolveLinks(directory); }
        catch (SymbolicLinkLoopException ex)
        {
            throw new HostSigningException($"the signed evidence output '{targetPath}' cannot be resolved: {ex.Message}");
        }
        Directory.CreateDirectory(resolvedDirectory);
        if (ProcessPolicy.IsSymbolicLink(full))
            throw new HostSigningException($"the signed evidence output '{targetPath}' is a symbolic link; refusing to write through it.");
        var target = Path.Combine(resolvedDirectory, Path.GetFileName(full));
        var temporary = Path.Combine(resolvedDirectory, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteAsync(content.AsMemory(), token);
            File.Move(temporary, target, overwrite: true);
            temporary = null;
        }
        finally
        {
            if (temporary is not null) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
