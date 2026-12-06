using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Fieri.Core;

// T-FIE-29 (replaces T-FIE-27): Fieri.Process.Run may also run `npm test`, `node --test <files>` and
// `python3 -m unittest <modules>`, and nothing else besides the dotnet allow-list of ProcessPolicy. These three
// forms run only in a work tree whose root the owner listed in the policy's "trustedRepositories"; trust is never
// inferred from package.json, pyproject or any other file, and the list is empty by default. Each request is
// validated into an executable plus an argument array: no shell is named, no inline code (-e, -c, ...) is accepted,
// and every refusal carries a stable code and a plain reason. Validation happens before any process starts.
// This is a plan-execution check, not an OS boundary (R-SEC1): the repository's own test code runs with the rights
// of the host process, which is why the owner must list the repository as trusted.

/// <summary>T-FIE-29: why a test-runner request was refused. Each value has a stable text code, see <see cref="TestRunnerRefusal.CodeName"/>.</summary>
public enum TestRunnerRefusalCode
{
    InvalidInput,
    ShellNotAllowed,
    CommandNotAllowed,
    UntrustedRepository,
    InlineCode,
    NpmCommandNotAllowed,
    ArgumentNotAllowed,
    ControlCharacter,
    ShellMetacharacter,
    AbsolutePath,
    PathOutsideWorkTree,
    InvalidTestFile,
    TestFileNotFound,
    InvalidModuleName,
    MissingArguments,
}

/// <summary>A refused test-runner request: a stable code and a plain reason.</summary>
public sealed record TestRunnerRefusal(TestRunnerRefusalCode Code, string Reason)
{
    /// <summary>The stable text code; these strings never change once published.</summary>
    public static string CodeName(TestRunnerRefusalCode code) => code switch
    {
        TestRunnerRefusalCode.InvalidInput => "invalid-input",
        TestRunnerRefusalCode.ShellNotAllowed => "shell-not-allowed",
        TestRunnerRefusalCode.CommandNotAllowed => "command-not-allowed",
        TestRunnerRefusalCode.UntrustedRepository => "untrusted-repository",
        TestRunnerRefusalCode.InlineCode => "inline-code",
        TestRunnerRefusalCode.NpmCommandNotAllowed => "npm-command-not-allowed",
        TestRunnerRefusalCode.ArgumentNotAllowed => "argument-not-allowed",
        TestRunnerRefusalCode.ControlCharacter => "control-character",
        TestRunnerRefusalCode.ShellMetacharacter => "shell-metacharacter",
        TestRunnerRefusalCode.AbsolutePath => "absolute-path",
        TestRunnerRefusalCode.PathOutsideWorkTree => "path-outside-work-tree",
        TestRunnerRefusalCode.InvalidTestFile => "invalid-test-file",
        TestRunnerRefusalCode.TestFileNotFound => "test-file-not-found",
        TestRunnerRefusalCode.InvalidModuleName => "invalid-module-name",
        TestRunnerRefusalCode.MissingArguments => "missing-arguments",
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    public string CodeText => CodeName(Code);

    /// <summary>The code in brackets followed by the reason, as written in plan errors.</summary>
    public override string ToString() => $"[{CodeText}] {Reason}";
}

/// <summary>Result of <see cref="TestRunnerPolicy.Evaluate(string?, IReadOnlyList{string}?, string?, IReadOnlyList{string}?)"/>.</summary>
public sealed record TestRunnerCheck(ProcessInvocation? Invocation, TestRunnerRefusal? Refusal)
{
    public bool Allowed => Invocation is not null;

    /// <summary>The executable started directly (npm, node or python3); null when refused. Never a shell.</summary>
    public string? Executable => Invocation?.Command;

    /// <summary>The arguments, one item each, passed as an array; empty when refused.</summary>
    public IReadOnlyList<string> Arguments => Invocation?.Argv ?? [];
}

/// <summary>T-FIE-29: the fixed allow-list for the test runners of <c>Fieri.Process.Run</c>.</summary>
public static class TestRunnerPolicy
{
    public const string Npm = "npm";
    public const string Node = "node";
    public const string Python = "python3";

    /// <summary>The only test-runner executables. They are started by name, never through a shell.</summary>
    public static readonly IReadOnlySet<string> Runners = new HashSet<string>(StringComparer.Ordinal) { Npm, Node, Python };

    /// <summary>Shells and command launchers. Named as a command, they are refused with <see cref="TestRunnerRefusalCode.ShellNotAllowed"/>.</summary>
    public static readonly IReadOnlySet<string> Shells = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "dash", "zsh", "ksh", "csh", "tcsh", "fish", "busybox", "env", "xargs",
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
    };

    /// <summary>Options <c>node --test</c> accepts besides the test files.</summary>
    public static readonly IReadOnlySet<string> NodeOptions = new HashSet<string>(StringComparer.Ordinal) { "--test-reporter=tap" };

    /// <summary>Options <c>python3 -m unittest</c> accepts besides the module names.</summary>
    public static readonly IReadOnlySet<string> UnittestOptions = new HashSet<string>(StringComparer.Ordinal) { "-v", "--verbose" };

    /// <summary>Node options that run code given on the command line or load extra code first.</summary>
    static readonly string[] NodeInlineOptions =
        ["-e", "--eval", "-p", "--print", "-pe", "-r", "--require", "--import", "--loader", "--experimental-loader", "-i", "--interactive", "-"];

    /// <summary>Characters that only mean something to a shell; no argument may contain one.</summary>
    public static readonly IReadOnlyList<char> ShellMetacharacters = [';', '&', '|', '`', '$', '<', '>', '*', '?', '(', ')', '{', '}', '\'', '"', '\\', '!', '~'];

    static readonly Regex NodeTestFile = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}\.(js|mjs|cjs)\z", RegexOptions.CultureInvariant);
    static readonly Regex ModuleName = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}(\.[A-Za-z_][A-Za-z0-9_]{0,127}){0,31}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// True when a <c>Fieri.Process.Run</c> input names any command other than <c>dotnet</c> (a test runner, a shell or
    /// anything else). Such a step is decided by this policy and refused unless it is one of the three allowed forms in a
    /// trusted repository.
    /// </summary>
    public static bool IsRunnerStep(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty("command", out var c) &&
        c.ValueKind == JsonValueKind.String && IsRunnerCommand(c.GetString()!);

    // Every command other than the dotnet allow-list of ProcessPolicy is decided here, so it gets a stable refusal code.
    static bool IsRunnerCommand(string command) => !ProcessPolicy.Commands.Contains(command);

    static string BaseName(string command) => command.Split('/', '\\').Last();

    /// <summary>True when <paramref name="step"/> is a <c>Fieri.Process.Run</c> step decided by this policy.</summary>
    public static bool IsRunnerStep(Step? step) =>
        step is not null && step.Capability == ProcessCapability.Name && IsRunnerStep(step.Arguments);

    /// <summary>Checks a <c>{"command", "argv"}</c> input. Never throws for a refused input.</summary>
    public static TestRunnerCheck Evaluate(JsonElement input, string? workTree, IReadOnlyList<string>? trustedRepositories)
    {
        if (input.ValueKind != JsonValueKind.Object) return Refuse(TestRunnerRefusalCode.InvalidInput, "process input must be an object.");
        if (!input.TryGetProperty("command", out var commandElement) || commandElement.ValueKind != JsonValueKind.String)
            return Refuse(TestRunnerRefusalCode.InvalidInput, "'command' must be a string.");
        if (!input.TryGetProperty("argv", out var argvElement) || argvElement.ValueKind != JsonValueKind.Array)
            return Refuse(TestRunnerRefusalCode.InvalidInput, "'argv' must be an array of strings.");
        foreach (var property in input.EnumerateObject())
            if (property.Name is not ("command" or "argv"))
                return Refuse(TestRunnerRefusalCode.InvalidInput, $"unexpected property '{property.Name}'; a process input has only 'command' and 'argv'.");
        var argv = new List<string>();
        foreach (var item in argvElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return Refuse(TestRunnerRefusalCode.InvalidInput, "'argv' must contain only strings.");
            argv.Add(item.GetString()!);
        }
        return Evaluate(commandElement.GetString(), argv, workTree, trustedRepositories);
    }

    /// <summary>
    /// Checks one request: <paramref name="command"/> is the executable name and <paramref name="argv"/> its arguments.
    /// <paramref name="workTree"/> is the directory the process would run in; it must be one of
    /// <paramref name="trustedRepositories"/> (absolute paths from the owner's policy). Never throws for a refused request.
    /// </summary>
    public static TestRunnerCheck Evaluate(string? command, IReadOnlyList<string>? argv, string? workTree, IReadOnlyList<string>? trustedRepositories)
    {
        if (string.IsNullOrEmpty(command)) return Refuse(TestRunnerRefusalCode.InvalidInput, "'command' must be a non-empty executable name.");
        argv ??= [];
        if (Shells.Contains(command) || Shells.Contains(BaseName(command)))
            return Refuse(TestRunnerRefusalCode.ShellNotAllowed, $"command '{command}' is a shell; Process.Run never runs a shell. Allowed: npm test, node --test <files>, python3 -m unittest <modules>.");
        if (!Runners.Contains(command))
            return Refuse(TestRunnerRefusalCode.CommandNotAllowed, $"command '{command}' is not allowed; give the bare name npm, node or python3.");

        if (string.IsNullOrWhiteSpace(workTree))
            return Refuse(TestRunnerRefusalCode.UntrustedRepository, $"'{command}' runs only in a trusted repository, and no work tree was given.");
        string root;
        try { root = Path.TrimEndingDirectorySeparator(ProcessPolicy.ResolveLinks(Path.GetFullPath(workTree))); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { return Refuse(TestRunnerRefusalCode.UntrustedRepository, $"the work tree '{workTree}' cannot be resolved: {ex.Message}"); }
        if (!IsTrusted(root, trustedRepositories))
            return Refuse(TestRunnerRefusalCode.UntrustedRepository, $"the repository '{root}' is not trusted; '{command}' runs only in a work tree the owner listed in the policy's \"trustedRepositories\".");

        // Inline code is named before any other argument problem, so its code is stable whatever the code text holds.
        if (InlineCodeArgument(command, argv) is { } inline)
            return Refuse(TestRunnerRefusalCode.InlineCode, $"argument '{inline}' runs inline code; '{command}' may only run test files or modules from the work tree.");
        foreach (var arg in argv)
        {
            if (arg.Length == 0) return Refuse(TestRunnerRefusalCode.ArgumentNotAllowed, "an empty argument is not allowed.");
            if (arg.Any(char.IsControl))
                return Refuse(TestRunnerRefusalCode.ControlCharacter, $"argument '{Escape(arg)}' contains a control character.");
            if (arg.Any(char.IsWhiteSpace))
                return Refuse(TestRunnerRefusalCode.ShellMetacharacter, $"argument '{arg}' contains whitespace; give each argument as its own array item.");
            if (ShellMetacharacters.FirstOrDefault(arg.Contains) is var meta and not '\0')
                return Refuse(TestRunnerRefusalCode.ShellMetacharacter, $"argument '{arg}' contains the shell metacharacter '{meta}'.");
        }

        var refusal = command switch
        {
            Npm => CheckNpm(argv),
            Node => CheckNode(argv, root),
            _ => CheckPython(argv),
        };
        return refusal is null ? new(new ProcessInvocation(command, argv.ToArray(), root), null) : new(null, refusal);
    }

    /// <summary>Checks a request against a policy's <see cref="RunPolicy.TrustedRepositories"/>.</summary>
    public static TestRunnerCheck Evaluate(JsonElement input, string? workTree, RunPolicy? policy) =>
        Evaluate(input, workTree, policy?.TrustedRepositories);

    /// <summary>True when <paramref name="resolvedRoot"/> is exactly one of the listed roots (not merely below one).</summary>
    public static bool IsTrusted(string resolvedRoot, IReadOnlyList<string>? trustedRepositories)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(resolvedRoot);
        foreach (var listed in trustedRepositories ?? [])
        {
            if (string.IsNullOrWhiteSpace(listed) || !Path.IsPathRooted(listed)) continue;
            string full;
            try { full = Path.TrimEndingDirectorySeparator(ProcessPolicy.ResolveLinks(Path.GetFullPath(listed))); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { continue; }
            if (full.Equals(root, comparison)) return true;
        }
        return false;
    }

    static string? InlineCodeArgument(string command, IReadOnlyList<string> argv)
    {
        if (command == Npm && argv.Count > 0 && argv[0] is "exec" or "x" or "explore") return argv[0];
        foreach (var arg in argv)
        {
            if (command == Node && NodeInlineOptions.Any(o => arg == o || (o.StartsWith("--", StringComparison.Ordinal) && arg.StartsWith(o + "=", StringComparison.Ordinal))))
                return arg;
            // python3 -c CODE, and -c joined with other single-letter flags (-Ic, -cprint(1)).
            if (command == Python && arg.Length > 1 && arg[0] == '-' && arg[1] != '-' && arg[1..].TakeWhile(char.IsLetter).Contains('c'))
                return arg;
            if (command == Python && arg == "-") return arg;
        }
        return null;
    }

    static TestRunnerRefusal? CheckNpm(IReadOnlyList<string> argv)
    {
        if (argv is ["test"]) return null;
        if (argv.Count == 0) return new(TestRunnerRefusalCode.MissingArguments, "'npm' runs only as 'npm test'.");
        if (argv[0] == "test")
            return new(TestRunnerRefusalCode.ArgumentNotAllowed, $"argument '{argv[1]}' is not allowed; 'npm' runs only as exactly 'npm test'.");
        return new(TestRunnerRefusalCode.NpmCommandNotAllowed, $"'npm {argv[0]}' is not allowed; 'npm' runs only as exactly 'npm test' (no npm run, exec or install).");
    }

    static TestRunnerRefusal? CheckNode(IReadOnlyList<string> argv, string root)
    {
        if (argv.Count == 0 || argv[0] != "--test")
            return argv.Count == 0
                ? new(TestRunnerRefusalCode.MissingArguments, "'node' runs only as 'node --test <files>'.")
                : new(TestRunnerRefusalCode.ArgumentNotAllowed, $"argument '{argv[0]}' is not allowed; 'node' runs only as 'node --test <files>'.");
        var files = 0;
        foreach (var arg in argv.Skip(1))
        {
            if (arg.StartsWith('-'))
            {
                if (NodeOptions.Contains(arg)) continue;
                return new(TestRunnerRefusalCode.ArgumentNotAllowed, $"argument '{arg}' is not allowed for 'node --test'; allowed options: {string.Join(", ", NodeOptions)}.");
            }
            if (CheckNodeFile(root, arg) is { } refused) return refused;
            files++;
        }
        return files == 0 ? new(TestRunnerRefusalCode.MissingArguments, "'node --test' needs at least one test file.") : null;
    }

    static TestRunnerRefusal? CheckNodeFile(string root, string file)
    {
        if (Path.IsPathRooted(file) || file.StartsWith('/'))
            return new(TestRunnerRefusalCode.AbsolutePath, $"test file '{file}' is absolute; it must be a relative path inside the work tree.");
        if (file.Split('/').Contains(".."))
            return new(TestRunnerRefusalCode.PathOutsideWorkTree, $"test file '{file}' contains '..'; it must stay inside the work tree.");
        if (!NodeTestFile.IsMatch(file) || file.Split('/').Any(part => part is "" or "."))
            return new(TestRunnerRefusalCode.InvalidTestFile, $"test file '{file}' must be a relative .js, .mjs or .cjs path inside the work tree.");
        try
        {
            var full = Path.GetFullPath(Path.Combine(root, file));
            if (!ProcessPolicy.IsInside(root, full) || !ProcessPolicy.IsInside(root, ProcessPolicy.ResolveLinks(full)))
                return new(TestRunnerRefusalCode.PathOutsideWorkTree, $"test file '{file}' resolves outside the work tree.");
            if (!File.Exists(full))
                return new(TestRunnerRefusalCode.TestFileNotFound, $"test file '{file}' was not found in the work tree.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { return new(TestRunnerRefusalCode.PathOutsideWorkTree, $"test file '{file}' cannot be resolved: {ex.Message}"); }
        return null;
    }

    static TestRunnerRefusal? CheckPython(IReadOnlyList<string> argv)
    {
        if (argv.Count < 2 || argv[0] != "-m" || argv[1] != "unittest")
            return argv.Count == 0
                ? new(TestRunnerRefusalCode.MissingArguments, "'python3' runs only as 'python3 -m unittest <modules>'.")
                : new(TestRunnerRefusalCode.ArgumentNotAllowed, $"'python3 {string.Join(' ', argv.Take(2))}' is not allowed; 'python3' runs only as 'python3 -m unittest <modules>'.");
        var modules = 0;
        foreach (var arg in argv.Skip(2))
        {
            if (UnittestOptions.Contains(arg)) continue;
            if (arg.StartsWith('-'))
                return new(TestRunnerRefusalCode.ArgumentNotAllowed, $"argument '{arg}' is not allowed for 'python3 -m unittest'; allowed options: {string.Join(", ", UnittestOptions)}.");
            if (Path.IsPathRooted(arg) || arg.StartsWith('/'))
                return new(TestRunnerRefusalCode.AbsolutePath, $"module '{arg}' is an absolute path; give a dotted module name inside the work tree.");
            if (arg.Contains("..") || arg.Split('/').Contains(".."))
                return new(TestRunnerRefusalCode.PathOutsideWorkTree, $"module '{arg}' points outside the work tree; give a dotted module name such as tests.test_sample.");
            if (!ModuleName.IsMatch(arg))
                return new(TestRunnerRefusalCode.InvalidModuleName, $"module '{arg}' is not a dotted Python module name such as tests.test_sample.");
            modules++;
        }
        return modules == 0 ? new(TestRunnerRefusalCode.MissingArguments, "'python3 -m unittest' needs at least one module name.") : null;
    }

    static string Escape(string value) => string.Concat(value.Select(c => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString()));

    static TestRunnerCheck Refuse(TestRunnerRefusalCode code, string reason) => new(null, new TestRunnerRefusal(code, reason));
}

/// <summary>T-FIE-29: test outcomes read from TAP and unittest output.</summary>
public static class TestOutcomes
{
    public const string Passed = TrxParser.Passed;
    public const string Failed = TrxParser.Failed;
    public const string Errored = "errored";
    public const string Skipped = TrxParser.Skipped;

    /// <summary>Counts by outcome; <c>errored</c> counts as failed.</summary>
    public static TestCounts Count(IReadOnlyList<TestResultEntry> tests) => new(
        tests.Count,
        tests.Count(t => t.Outcome == Passed),
        tests.Count(t => t.Outcome is Failed or Errored),
        tests.Count(t => t.Outcome == Skipped));
}

/// <summary>
/// T-FIE-29: reads TAP output (node --test with the TAP reporter, and npm test scripts that print TAP). Each
/// <c>ok</c> / <c>not ok</c> line is one test, named as the line names it: <c>ok</c> is passed, <c>not ok</c> is
/// failed, and a <c># SKIP</c> or <c># TODO</c> directive is skipped. Lines inside a YAML diagnostic block are not
/// tests. A line whose YAML block says <c>type: 'suite'</c> (a node describe block) is a group, not a test, and is
/// left out. Any other line, including the plan <c>1..N</c>, gives nothing.
/// </summary>
public static class TapResultParser
{
    static readonly Regex TapLine = new(
        @"^(?<indent>\s*)(?<status>not ok|ok)\b(?:\s+(?<number>\d+))?(?:\s+-)?(?:\s+(?<name>.*?))?(?:\s+#\s*(?<directive>SKIP|TODO)\b.*)?\s*\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex YamlStart = new(@"^\s+---\s*\z", RegexOptions.CultureInvariant);
    static readonly Regex YamlEnd = new(@"^\s+\.\.\.\s*\z", RegexOptions.CultureInvariant);
    static readonly Regex SuiteType = new(@"^\s+type:\s*'?suite'?\s*\z", RegexOptions.CultureInvariant);

    public static IReadOnlyList<TestResultEntry> Parse(string? output)
    {
        var tests = new List<TestResultEntry>();
        var inYaml = false;
        var last = -1;
        foreach (var line in Lines(output))
        {
            if (inYaml)
            {
                if (YamlEnd.IsMatch(line)) inYaml = false;
                else if (last >= 0 && SuiteType.IsMatch(line)) { tests.RemoveAt(last); last = -1; }
                continue;
            }
            if (YamlStart.IsMatch(line)) { inYaml = true; continue; }
            var m = TapLine.Match(line);
            if (!m.Success) { last = -1; continue; }
            var name = m.Groups["name"].Value.Trim().Replace("\\#", "#");
            if (name.Length == 0) name = m.Groups["number"].Success ? $"test {m.Groups["number"].Value}" : "test";
            var outcome = m.Groups["directive"].Success ? TestOutcomes.Skipped
                : m.Groups["status"].Value.Equals("not ok", StringComparison.OrdinalIgnoreCase) ? TestOutcomes.Failed : TestOutcomes.Passed;
            tests.Add(new TestResultEntry(name, outcome, null, null, null));
            last = tests.Count - 1;
        }
        return tests;
    }

    internal static IEnumerable<string> Lines(string? output) =>
        string.IsNullOrEmpty(output) ? [] : output.Split('\n').Select(l => l.TrimEnd('\r'));
}

/// <summary>What <c>python3 -m unittest -v</c> printed: every test, and the <c>Ran N tests</c> count.</summary>
public sealed record UnittestReport(IReadOnlyList<TestResultEntry> Tests, int? RanCount)
{
    public TestCounts Counts => TestOutcomes.Count(Tests);
}

/// <summary>
/// T-FIE-29: reads <c>python3 -m unittest -v</c> output. Each <c>test_x (module.Class.test_x) ... ok|FAIL|ERROR|skipped</c>
/// line gives one test named by its dotted name (<c>module.Class.test_x</c>; older Pythons print only
/// <c>module.Class</c> and the method is appended). <c>ok</c> and <c>expected failure</c> are passed, <c>FAIL</c> and
/// <c>unexpected success</c> failed, <c>ERROR</c> errored and <c>skipped</c> skipped. A test with a docstring prints the
/// outcome on the next line, which is handled. The <c>Ran N tests</c> line gives <see cref="UnittestReport.RanCount"/>.
/// </summary>
public static class UnittestResultParser
{
    static readonly Regex TestHeader = new(@"^(?<method>[A-Za-z_]\w*) \((?<qualified>[A-Za-z_][\w.]*)\)(?<rest>.*)\z", RegexOptions.CultureInvariant);
    static readonly Regex OutcomeTail = new(@"(?:^|\.\.\. ?)(?<outcome>ok|FAIL|ERROR|skipped(?: .*)?|expected failure|unexpected success)\s*\z", RegexOptions.CultureInvariant);
    static readonly Regex RanLine = new(@"^Ran (?<count>\d+) tests? in ", RegexOptions.CultureInvariant);

    public static UnittestReport Parse(string? output)
    {
        var tests = new List<TestResultEntry>();
        int? ran = null;
        string? pending = null;
        foreach (var line in TapResultParser.Lines(output))
        {
            if (RanLine.Match(line) is { Success: true } r && int.TryParse(r.Groups["count"].Value, out var n)) { ran = n; pending = null; continue; }
            if (line.StartsWith("=====", StringComparison.Ordinal) || line.StartsWith("-----", StringComparison.Ordinal)) { pending = null; continue; }
            var header = TestHeader.Match(line);
            if (header.Success)
            {
                var method = header.Groups["method"].Value;
                var qualified = header.Groups["qualified"].Value;
                // Python 3.11+ prints module.Class.test_x; older versions print module.Class only.
                var name = qualified.EndsWith("." + method, StringComparison.Ordinal) ? qualified : qualified + "." + method;
                var rest = header.Groups["rest"].Value;
                if (rest.Contains(" ... ", StringComparison.Ordinal) && OutcomeTail.Match(rest) is { Success: true } inline)
                { tests.Add(Entry(name, inline.Groups["outcome"].Value)); pending = null; }
                else pending = name;
                continue;
            }
            if (pending is not null && OutcomeTail.Match(line) is { Success: true } tail
                && (line.Contains(" ... ", StringComparison.Ordinal) || tail.Index == 0))
            {
                tests.Add(Entry(pending, tail.Groups["outcome"].Value));
                pending = null;
            }
        }
        return new UnittestReport(tests, ran);
    }

    static TestResultEntry Entry(string name, string printed)
    {
        var outcome = printed switch
        {
            "ok" or "expected failure" => TestOutcomes.Passed,
            "FAIL" or "unexpected success" => TestOutcomes.Failed,
            "ERROR" => TestOutcomes.Errored,
            _ => TestOutcomes.Skipped,
        };
        return new TestResultEntry(name, outcome, null, null, null);
    }
}

/// <summary>
/// T-FIE-29: starts a test runner accepted by <see cref="TestRunnerPolicy"/>. The runner itself (npm, node or python3)
/// is the file name, every argument is a separate <see cref="ProcessStartInfo.ArgumentList"/> item, and no shell is
/// used. node gets the TAP reporter and python3 verbose output so each test can be read. <c>NODE_OPTIONS</c>,
/// <c>PYTHONSTARTUP</c> and <c>PYTHONINSPECT</c> are removed from the child environment so they cannot add code.
/// </summary>
public sealed class TestRunnerProcess(TextWriter log) : IProcessRunner
{
    /// <summary>The start information for an accepted invocation. Throws for anything that is not a test runner.</summary>
    public static ProcessStartInfo CreateStartInfo(ProcessInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!TestRunnerPolicy.Runners.Contains(invocation.Command))
            throw new ArgumentException($"Command '{invocation.Command}' is not a test runner.");
        var start = new ProcessStartInfo(invocation.Command)
        {
            WorkingDirectory = invocation.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var arguments = invocation.Argv.ToList();
        if (invocation.Command == TestRunnerPolicy.Node && !arguments.Contains("--test-reporter=tap")) arguments.Insert(1, "--test-reporter=tap");
        if (invocation.Command == TestRunnerPolicy.Python && !arguments.Contains("-v") && !arguments.Contains("--verbose")) arguments.Insert(2, "-v");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Remove("NODE_OPTIONS");
        start.Environment.Remove("PYTHONSTARTUP");
        start.Environment.Remove("PYTHONINSPECT");
        start.Environment["NO_COLOR"] = "1";
        return start;
    }

    public async Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
    {
        var start = CreateStartInfo(invocation);
        await log.WriteLineAsync($"fieri: {invocation.Command} {string.Join(' ', start.ArgumentList)}");
        using var process = new Process { StartInfo = start };
        var gate = new object();
        var lines = new List<string>();
        void Forward(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            lock (gate) { lines.Add(e.Data); log.WriteLine(e.Data); }
        }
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
        process.WaitForExit();
        string captured;
        lock (gate) captured = string.Join('\n', lines);
        return new ProcessRunResult(process.ExitCode, TestRunnerResults.Read(invocation.Command, captured).Counts, captured);
    }
}

/// <summary>The per-test results of a test-runner step, read from its captured output.</summary>
public sealed record TestRunnerResults(IReadOnlyList<TestResultEntry> Tests, int? RanCount)
{
    public TestCounts Counts => TestOutcomes.Count(Tests);

    /// <summary>unittest output for python3, TAP for node and npm.</summary>
    public static TestRunnerResults Read(string command, string? output)
    {
        if (command == TestRunnerPolicy.Python)
        {
            var report = UnittestResultParser.Parse(output);
            return new(report.Tests, report.RanCount);
        }
        return new(TapResultParser.Parse(output), null);
    }

    public JsonArray ResultsJson()
    {
        var array = new JsonArray();
        foreach (var t in Tests) array.Add(new JsonObject { ["name"] = t.Name, ["outcome"] = t.Outcome });
        return array;
    }
}

/// <summary>T-FIE-29: what happened to a test-runner step.</summary>
public enum ProcessRunStepStatus { Completed, Failed, Refused }

/// <summary>
/// T-FIE-29: the evidence of one test-runner step. A refused step has status <see cref="ProcessRunStepStatus.Refused"/>,
/// its refusal code and reason, no exit code and an empty tests array; nothing was started. A step that ran is
/// <see cref="ProcessRunStepStatus.Completed"/> when it exited with 0, at least one test ran and none failed or errored,
/// and <see cref="ProcessRunStepStatus.Failed"/> otherwise; its tests array lists each test's name and outcome.
/// </summary>
public sealed record ProcessRunStepEvidence(
    string StepId, string? Command, IReadOnlyList<string> Argv, ProcessRunStepStatus Status, int? ExitCode,
    IReadOnlyList<TestResultEntry> Tests, string? RefusalCode, string? Reason)
{
    public JsonObject ToJson()
    {
        var argv = new JsonArray();
        foreach (var a in Argv) argv.Add(a);
        var tests = new JsonArray();
        foreach (var t in Tests) tests.Add(new JsonObject { ["name"] = t.Name, ["outcome"] = t.Outcome });
        return new JsonObject
        {
            ["name"] = StepId,
            ["command"] = Command,
            ["argv"] = argv,
            ["status"] = Status.ToString(),
            ["exitCode"] = ExitCode,
            ["refusalCode"] = RefusalCode,
            ["reason"] = Reason,
            ["tests"] = tests,
        };
    }
}

/// <summary>T-FIE-29: validates and runs one test-runner step and returns its evidence.</summary>
public static class TestRunnerStep
{
    /// <summary>
    /// Checks <paramref name="input"/> against <see cref="TestRunnerPolicy"/>; a refused request returns Refused evidence
    /// and <paramref name="runner"/> is never called. Otherwise the runner starts the invocation and its output is parsed.
    /// </summary>
    public static async Task<ProcessRunStepEvidence> RunAsync(
        string stepId, JsonElement input, string? workTree, IReadOnlyList<string>? trustedRepositories, IProcessRunner runner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var check = TestRunnerPolicy.Evaluate(input, workTree, trustedRepositories);
        if (check.Refusal is { } refusal) return Refused(stepId, input, refusal);
        var run = await runner.RunAsync(check.Invocation!, cancellationToken);
        return FromRun(stepId, check.Invocation!, run);
    }

    public static ProcessRunStepEvidence Refused(string stepId, JsonElement input, TestRunnerRefusal refusal)
    {
        string? command = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var argv = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("argv", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToArray() : [];
        return new(stepId, command, argv, ProcessRunStepStatus.Refused, null, [], refusal.CodeText, refusal.Reason);
    }

    public static ProcessRunStepEvidence FromRun(string stepId, ProcessInvocation invocation, ProcessRunResult run)
    {
        var results = TestRunnerResults.Read(invocation.Command, run.Output);
        var status = run.ExitCode == 0 && results.Tests.Count > 0 && results.Counts.Failed == 0 ? ProcessRunStepStatus.Completed : ProcessRunStepStatus.Failed;
        return new(stepId, invocation.Command, invocation.Argv, status, run.ExitCode, results.Tests, null, Failure(invocation, run, results));
    }

    /// <summary>Why a step that ran failed, or null when it passed.</summary>
    internal static string? Failure(ProcessInvocation invocation, ProcessRunResult run, TestRunnerResults results)
    {
        var counts = results.Counts;
        string? failure = counts.Failed > 0 ? $"{counts.Failed} of {counts.Total} tests failed" : null;
        if (run.ExitCode != 0)
            failure = (failure is null ? "" : failure + "; ") + $"'{invocation.Command} {string.Join(' ', invocation.Argv)}' exited with code {run.ExitCode}";
        return failure ?? (counts.Total == 0 ? "no tests ran" : null);
    }
}
