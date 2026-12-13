using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

/// <summary>
/// T-FIE-67: one VERIFICATION-MATRIX row, read from the JSON report <c>scripts/verify.sh</c> and <c>scripts/verify.ps1</c>
/// write to <c>artifacts/verify-report.json</c>. <c>fieri matrix-row [report.json]</c> prints it as one markdown table line:
/// <c>| platform | status | sdk | commit | N passed, N skipped, N failed |</c>. It is read-only: it runs nothing, starts no
/// process and uses no network; it only reads the given file. The counts are copied from the report, never computed or
/// filled in, so a report without test counts renders as <c>no test results</c>.
/// </summary>
public sealed record MatrixRow(int SchemaVersion, string Platform, string Status, string Sdk, string Commit, int? Passed, int? Failed, int? Skipped, int? Total)
{
    /// <summary>The report schema version this reader understands.</summary>
    public const int SupportedSchemaVersion = 1;

    public const string DefaultReportPath = "artifacts/verify-report.json";

    /// <summary>The header and separator lines of the table that <see cref="Render"/> rows belong to.</summary>
    public const string Header = "| Platform | Status | SDK | Commit | Tests |\n| --- | --- | --- | --- | --- |";

    public const string Usage =
        """
        Usage: fieri matrix-row [--header] [report.json]

        Reads the JSON report written by scripts/verify.sh or scripts/verify.ps1 (default: artifacts/verify-report.json)
        and prints one docs/VERIFICATION-MATRIX.md row: | platform | status | sdk | commit | N passed, N skipped, N failed |.
        --header also prints the table header first. It runs nothing and uses no network; it only reads the given file.
        Exit codes: 0 row printed, 2 bad arguments or a report that is missing, not JSON, or not a verify report.
        """;

    /// <summary>The markdown line for this row. Pipes and line breaks in any field are escaped so each stays one cell.</summary>
    public string Render()
    {
        var tests = Passed is int p && Failed is int f && Skipped is int s
            ? $"{p} passed, {s} skipped, {f} failed"
            : "no test results";
        return $"| {Cell(Platform)} | {Cell(Status)} | {Cell(Sdk)} | {Cell(Commit)} | {Cell(tests)} |";
    }

    static string Cell(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("|", "\\|", StringComparison.Ordinal)
             .Replace("\r\n", " ", StringComparison.Ordinal)
             .Replace('\r', ' ')
             .Replace('\n', ' ')
             .Trim();

    /// <summary>Reads and parses a report file. Throws <see cref="MatrixRowParseException"/> naming the path on any problem.</summary>
    public static MatrixRow Load(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new MatrixRowParseException($"{path}: cannot be read: {ex.Message}"); }
        return Parse(text, path);
    }

    /// <summary>Parses report JSON. <paramref name="source"/> names the report in error messages.</summary>
    public static MatrixRow Parse(string json, string source = "report")
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException ex) { throw new MatrixRowParseException($"{source}: invalid JSON: {ex.Message}"); }
        if (node is not JsonObject report) throw new MatrixRowParseException($"{source}: not a verify report: the top level is not a JSON object.");

        var version = Integer(report, "schemaVersion", source, required: true)!.Value;
        if (version != SupportedSchemaVersion)
            throw new MatrixRowParseException($"{source}: unsupported schemaVersion {version}; this fieri reads schemaVersion {SupportedSchemaVersion}.");
        var platform = Text(report, "platform", source);
        var status = Text(report, "status", source);
        var sdk = Text(report, "sdk", source);
        var commit = Text(report, "commit", source);

        if (report["tests"] is not JsonObject tests)
            throw new MatrixRowParseException($"{source}: not a verify report: 'tests' must be an object.");
        var passed = Integer(tests, "passed", source, required: false, prefix: "tests.");
        var failed = Integer(tests, "failed", source, required: false, prefix: "tests.");
        var skipped = Integer(tests, "skipped", source, required: false, prefix: "tests.");
        var total = Integer(tests, "total", source, required: false, prefix: "tests.");
        int?[] counts = [passed, failed, skipped, total];
        if (counts.Any(c => c is null) && counts.Any(c => c is not null))
            throw new MatrixRowParseException($"{source}: 'tests' must give passed, failed, skipped and total together, or all null when no tests ran.");
        if (total is int t && passed + failed + skipped != t)
            throw new MatrixRowParseException($"{source}: tests.passed + tests.failed + tests.skipped ({passed + failed + skipped}) is not tests.total ({t}).");

        return new MatrixRow(version, platform, status, sdk, commit, passed, failed, skipped, total);
    }

    static string Text(JsonObject obj, string name, string source)
    {
        if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) return text;
        throw new MatrixRowParseException($"{source}: not a verify report: '{name}' must be a non-empty string.");
    }

    static int? Integer(JsonObject obj, string name, string source, bool required, string prefix = "")
    {
        var node = obj[name];
        if (node is null)
        {
            if (required || !obj.ContainsKey(name)) throw new MatrixRowParseException($"{source}: not a verify report: '{prefix}{name}' is missing.");
            return null;
        }
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number) && number >= 0) return number;
        throw new MatrixRowParseException($"{source}: not a verify report: '{prefix}{name}' must be a non-negative integer.");
    }

    /// <summary><c>fieri matrix-row [--header] [report.json]</c>.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory)
    {
        var rest = args.Skip(1).ToList();
        if (rest is ["--help"] or ["-h"]) { await stdout.WriteLineAsync(Usage); return 0; }
        var header = rest.Remove("--header");
        var unknown = rest.FirstOrDefault(a => a.StartsWith('-'));
        if (unknown is not null || rest.Count > 1)
        {
            await stderr.WriteLineAsync(unknown is not null ? $"fieri matrix-row: unknown option '{unknown}'." : "fieri matrix-row: give at most one report file.");
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        var path = Path.GetFullPath(rest.Count == 1 ? rest[0] : DefaultReportPath, workingDirectory);
        MatrixRow row;
        try { row = Load(path); }
        catch (MatrixRowParseException ex) { await stderr.WriteLineAsync($"fieri matrix-row: {ex.Message}"); return 2; }
        if (header) await stdout.WriteLineAsync(Header);
        await stdout.WriteLineAsync(row.Render());
        return 0;
    }
}

/// <summary>A verify report that cannot be read or is not a valid report. The message names the report.</summary>
public sealed class MatrixRowParseException(string message) : Exception(message);
