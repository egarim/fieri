using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Fieri.Core;

// T-FIE-20: a failed Fieri.Process.Run step names the real error. From the tool's captured output,
// a failed `dotnet test` lists every failing test's full name with the file and line of its
// assertion frame, and a failed `dotnet build` reports the first compiler error's file, line, code
// and message. The detail is additive: the step's existing error text is unchanged and stays the
// fallback when nothing in the output is recognised. Parsing never throws.

/// <summary>One failing test named in captured <c>dotnet test</c> output; File and Line are null when no stack frame names a source line.</summary>
public sealed record FailingTestLocation(string Name, string? File, int? Line);

/// <summary>The first compiler error in captured <c>dotnet build</c> output.</summary>
public sealed record CompilerError(string File, int Line, int? Column, string Code, string Message);

/// <summary>Structured failure detail of a failed step: failing tests, or the first compiler error.</summary>
public sealed record FailureDetail(IReadOnlyList<FailingTestLocation>? FailingTests, CompilerError? CompilerError)
{
    public JsonObject ToJson()
    {
        var node = new JsonObject();
        if (FailingTests is not null)
        {
            var tests = new JsonArray();
            foreach (var test in FailingTests)
                tests.Add(new JsonObject { ["name"] = test.Name, ["file"] = test.File, ["line"] = test.Line });
            node["failingTests"] = tests;
        }
        if (CompilerError is { } error)
            node["compilerError"] = new JsonObject
            {
                ["file"] = error.File, ["line"] = error.Line, ["column"] = error.Column, ["code"] = error.Code, ["message"] = error.Message,
            };
        return node;
    }
}

public static class FailureOutput
{
    // VSTest console: "  Failed Namespace.Class.Method [12 ms]"; Microsoft.Testing.Platform: "failed Namespace.Class.Method (12ms)".
    static readonly Regex VsTestFailed = new(@"^\s*Failed\s+(?<name>\S.*?)\s+\[[^\]]*\]\s*$", RegexOptions.CultureInvariant);
    static readonly Regex PlatformFailed = new(@"^\s*failed\s+(?<name>\S.*?)\s+\(\d[^)]*\)\s*$", RegexOptions.CultureInvariant);
    static readonly Regex TestHeader = new(@"^\s*(Passed|Failed|Skipped|passed|failed|skipped)\s+\S", RegexOptions.CultureInvariant);
    // "   at Namespace.Class.Method() in /path/File.cs:line 14"
    static readonly Regex StackFrame = new(@"^\s*at\s+(?<method>.+?)\s+in\s+(?<file>.+?):line\s+(?<line>\d+)\s*$", RegexOptions.CultureInvariant);
    // "path/File.cs(42,9): error CS0103: message [project.csproj]"
    static readonly Regex CompilerLine = new(
        @"^\s*(?:\d+>)?(?<file>[^\s(].*?)\((?<line>\d+)(?:,(?<column>\d+))?(?:,\d+,\d+)?\)\s*:\s*error\s+(?<code>[A-Za-z]{2,6}\d{2,6})\s*:\s*(?<message>.*?)\s*$",
        RegexOptions.CultureInvariant);
    static readonly Regex ProjectSuffix = new(@"\s+\[[^\]]+\]$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The failure detail for a failed step with verb <paramref name="verb"/>, or null when the verb
    /// has none or the output holds no recognisable test or compiler line. Never throws.
    /// </summary>
    public static FailureDetail? Parse(string verb, string? output, string? workingDirectory = null)
    {
        try
        {
            return verb switch
            {
                "test" => FailingTests(output, workingDirectory) is { Count: > 0 } tests ? new FailureDetail(tests, null) : null,
                "build" => FirstCompilerError(output, workingDirectory) is { } error ? new FailureDetail(null, error) : null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or RegexMatchTimeoutException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Every failing test named in captured <c>dotnet test</c> output, in output order, without duplicates.</summary>
    public static IReadOnlyList<FailingTestLocation> FailingTests(string? output, string? workingDirectory = null)
    {
        var found = new List<FailingTestLocation>();
        if (string.IsNullOrEmpty(output)) return found;
        var lines = Lines(output);
        for (var i = 0; i < lines.Length; i++)
        {
            var header = VsTestFailed.Match(lines[i]);
            if (!header.Success) header = PlatformFailed.Match(lines[i]);
            if (!header.Success) continue;
            var name = header.Groups["name"].Value.Trim();
            var method = BaseName(name);
            (string File, int Line)? first = null, own = null;
            for (var j = i + 1; j < lines.Length && !TestHeader.IsMatch(lines[j]); j++)
            {
                var frame = StackFrame.Match(lines[j]);
                if (!frame.Success || !int.TryParse(frame.Groups["line"].Value, out var line)) continue;
                var location = (Relative(frame.Groups["file"].Value.Trim(), workingDirectory), line);
                first ??= location;
                if (own is null && BaseName(frame.Groups["method"].Value).Equals(method, StringComparison.Ordinal)) own = location;
            }
            // The assertion line is the test method's own frame; a helper's frame is used when the test's is missing.
            var chosen = own ?? first;
            var entry = new FailingTestLocation(name, chosen?.File, chosen?.Line);
            if (!found.Contains(entry)) found.Add(entry);
        }
        return found;
    }

    /// <summary>The first compiler error line of captured <c>dotnet build</c> output, or null.</summary>
    public static CompilerError? FirstCompilerError(string? output, string? workingDirectory = null)
    {
        if (string.IsNullOrEmpty(output)) return null;
        foreach (var line in Lines(output))
        {
            var match = CompilerLine.Match(line);
            if (!match.Success || !int.TryParse(match.Groups["line"].Value, out var number)) continue;
            int? column = int.TryParse(match.Groups["column"].Value, out var c) ? c : null;
            var message = ProjectSuffix.Replace(match.Groups["message"].Value, "").Trim();
            return new CompilerError(Relative(match.Groups["file"].Value.Trim(), workingDirectory), number, column, match.Groups["code"].Value, message);
        }
        return null;
    }

    static string[] Lines(string output) => output.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    // "Ns.Class.Method(x: 1)" and "Ns.Class.Method()" both name "Ns.Class.Method".
    static string BaseName(string name)
    {
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        return (paren >= 0 ? name[..paren] : name).Trim();
    }

    // A path inside the working directory is reported relative to it, with '/' separators.
    static string Relative(string path, string? workingDirectory)
    {
        var result = path;
        if (workingDirectory is not null && Path.IsPathRooted(path))
        {
            var root = Path.GetFullPath(workingDirectory);
            var full = Path.GetFullPath(path);
            if (ProcessPolicy.IsInside(root, full)) result = Path.GetRelativePath(root, full);
        }
        return result.Replace('\\', '/');
    }
}
