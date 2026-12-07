using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
namespace Fieri.Core;

// REQ-3 / REQ-6 / T-FIE-07: Fieri runs its own restore, build and test as a Fieri plan.
// Fieri.Process.Run is a typed process capability: a plan gives a command name and an argv array.
// The trusted host checks both against a fixed allow-list (ProcessPolicy) before anything starts:
// only "dotnet" with the restore, build or test verb, a relative project/solution path inside the
// working directory, and a short list of plain options. The argv items are passed one by one to the
// process (no shell, no command-line string is ever parsed), and no plan content runs as C#.

public sealed record TestCounts(int Total, int Passed, int Failed, int Skipped);

/// <summary>One allowed process invocation, after <see cref="ProcessPolicy"/> accepted it.</summary>
public sealed record ProcessInvocation(string Command, IReadOnlyList<string> Argv, string WorkingDirectory)
{
    public bool IsTest => Argv.Count > 0 && Argv[0] == "test";
}

/// <summary>T-FIE-11: one failing test of a test run: its fully qualified name and its assertion message, capped at <see cref="TrxCounts.MaxMessageLength"/> characters.</summary>
public sealed record FailingTest(string TestName, string Message);

// T-FIE-10: Output is the tool's full captured output (stdout and stderr lines joined by '\n'),
// or null when the runner does not capture it. A failed restore or build names its first error
// line from this output; passing steps keep the same evidence shape as before.
public sealed record ProcessRunResult(int ExitCode, TestCounts? TestCounts = null, IReadOnlyList<FailingTest>? FailingTests = null, string? Output = null)
{
    // Keeps the T-FIE-10 positional shape (exit code, counts, captured output) working alongside
    // the T-FIE-11 shape above; the two features were developed in parallel.
    public ProcessRunResult(int ExitCode, TestCounts? TestCounts, string? Output)
        : this(ExitCode, TestCounts, null, Output) { }

    /// <summary>
    /// T-FIE-26: what the host read from the test step's TRX file(s); null when the runner reads no TRX
    /// (then the evidence keeps its previous shape). It adds per-test evidence only and never changes the
    /// result, exit code or error of the step.
    /// </summary>
    public TrxReport? Trx { get; init; }
}

/// <summary>Starts one allowed invocation. Tests may substitute a fake; the CLI uses <see cref="ProcessToolRunner"/>.</summary>
public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>Result of <see cref="ProcessPolicy.CheckProject"/>. A positional record, so callers may deconstruct it.</summary>
public sealed record ProjectCheckResult(bool Allowed, string? Error)
{
    public bool Succeeded => Allowed;
    public bool Ok => Allowed;
    public static implicit operator bool(ProjectCheckResult result) => result.Allowed;
}

/// <summary>The allow-list for <c>Fieri.Process.Run</c>.</summary>
public static class ProcessPolicy
{
    public static readonly IReadOnlySet<string> Commands = new HashSet<string>(StringComparer.Ordinal) { "dotnet" };
    public static readonly IReadOnlySet<string> Verbs = new HashSet<string>(StringComparer.Ordinal) { "restore", "build", "test" };
    static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "--no-restore", "--no-build", "--nologo", "-nologo", "--disable-build-servers" };
    static readonly HashSet<string> ConfigurationOptions = new(StringComparer.Ordinal) { "-c", "--configuration" };
    static readonly HashSet<string> VerbosityOptions = new(StringComparer.Ordinal) { "-v", "--verbosity" };
    static readonly HashSet<string> Verbosities = new(StringComparer.Ordinal) { "q", "quiet", "m", "minimal", "n", "normal" };
    static readonly Regex ConfigurationName = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
    static readonly Regex ProjectPath = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}\.(slnx|sln|csproj)$", RegexOptions.CultureInvariant);
    // \z, not $: in .NET '$' also matches before a final newline, so "Category=Unit\n" would pass.
    static readonly Regex TestFilterName = new(@"^[A-Za-z0-9_.]+\z", RegexOptions.CultureInvariant);
    static readonly Regex TestFilterProject = new(@"^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}\.(slnx|sln|csproj)\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// T-FIE-24: the only filter values a policy may allow. The name part of every form is
    /// <c>[A-Za-z0-9_.]+</c>; anything outside these four forms is refused.
    /// </summary>
    public const string TestFilterForms =
        "Category!=Name, Category=Name, FullyQualifiedName~Name and FullyQualifiedName=Ns.Class.Method";

    static readonly string[] TestFilterPrefixes =
        ["Category!=", "Category=", "FullyQualifiedName~", "FullyQualifiedName="];

    /// <summary>True when <paramref name="argument"/> is the filter option, either as a separate argument or joined with '='.</summary>
    public static bool IsTestFilterArgument(string argument) =>
        argument == "--filter" || argument.StartsWith("--filter=", StringComparison.Ordinal);

    /// <summary>
    /// T-FIE-24: true when <paramref name="step"/> is a <see cref="ProcessCapability.Name"/> step whose verb
    /// is <c>test</c> and whose arguments include a filter option. Such a step needs a policy that opts in.
    /// </summary>
    public static bool IsFilteredTestStep(Step? step)
    {
        if (step?.Capability != ProcessCapability.Name || step.Arguments.ValueKind != JsonValueKind.Object) return false;
        if (!step.Arguments.TryGetProperty("argv", out var argv) || argv.ValueKind != JsonValueKind.Array || argv.GetArrayLength() == 0) return false;
        if (argv[0].ValueKind != JsonValueKind.String || argv[0].GetString() != "test") return false;
        return argv.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && IsTestFilterArgument(item.GetString()!));
    }

    /// <summary>True when <paramref name="value"/> is one of the four allowed test-filter forms.</summary>
    public static bool IsAllowedTestFilterValue(string value)
    {
        foreach (var prefix in TestFilterPrefixes)
            if (value.StartsWith(prefix, StringComparison.Ordinal))
                return TestFilterName.IsMatch(value[prefix.Length..]);
        return false;
    }

    /// <summary>
    /// T-FIE-24: checks the exact shape of a filtered <c>dotnet test</c> invocation: the verb, the project,
    /// exactly one <c>--filter</c> and its value, and nothing else. Returns null when it is acceptable,
    /// otherwise a plain reason naming the offending argument or value and the four allowed forms.
    /// </summary>
    public static string? TestFilterViolation(IReadOnlyList<string> argv)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0 || argv[0] != "test")
            return "a test filter is allowed only for 'dotnet test'.";
        // The project is validated here too, so the policy layer refuses an option in its place
        // without relying on the later CheckProject call.
        if (argv.Count < 2)
            return "the test filter step must be exactly 'dotnet test <project> --filter <value>'; the project is missing.";
        var project = argv[1];
        if (project.StartsWith("-", StringComparison.Ordinal) || !TestFilterProject.IsMatch(project)
            || project.Split('/').Any(part => part is "" or "." or ".."))
            return $"the test filter step must be exactly 'dotnet test <project> --filter <value>'; '{project}' is not a relative .slnx, .sln or .csproj path.";
        var joined = argv.FirstOrDefault(a => a.StartsWith("--filter=", StringComparison.Ordinal));
        if (joined is not null)
            return $"the joined form '{joined}' is not allowed; write '--filter' and its value as two arguments.";
        var filterIndexes = new List<int>();
        for (var i = 0; i < argv.Count; i++)
            if (argv[i] == "--filter") filterIndexes.Add(i);
        if (filterIndexes.Count == 0)
            return $"a test step must have exactly one --filter argument; allowed filter forms are {TestFilterForms}.";
        if (filterIndexes.Count > 1)
            return $"a test step must have exactly one --filter argument, but it has {filterIndexes.Count}; allowed filter forms are {TestFilterForms}.";
        var index = filterIndexes[0];
        if (index + 1 >= argv.Count)
            return "the --filter argument is missing its value.";
        var value = argv[index + 1];
        if (value.StartsWith("-", StringComparison.Ordinal))
            return $"the filter value '{value}' is not allowed: a filter value may not start with '-'.";
        if (!IsAllowedTestFilterValue(value))
            return $"the filter value '{value}' is not allowed; allowed filter forms are {TestFilterForms}.";
        for (var i = 0; i < argv.Count; i++)
        {
            if (i is 0 or 1 || i == index || i == index + 1) continue;
            return $"the test filter step may not add other arguments; '{argv[i]}' is not allowed.";
        }
        if (index != 2 || argv.Count != 4)
            return $"the test filter step must be exactly 'dotnet test <project> --filter <value>'; allowed filter forms are {TestFilterForms}.";
        return null;
    }

    /// <summary>T-FIE-36: the only package-source option allowed, and only on <c>restore</c>, as two separate arguments.</summary>
    public const string SourceOption = "--source";

    /// <summary>T-FIE-36: the most <c>--source</c> pairs one restore may give.</summary>
    public const int MaxRestoreSources = 8;

    const int MaxSourceLength = 2048;

    /// <summary>
    /// T-FIE-36: true when <paramref name="argv"/> names a package source in any form (<c>--source</c>,
    /// <c>--source=...</c>, <c>-s</c> or <c>-s...</c>), whatever the verb. Such a step needs network access.
    /// </summary>
    public static bool UsesPackageSource(IReadOnlyList<string> argv)
    {
        ArgumentNullException.ThrowIfNull(argv);
        for (var i = 1; i < argv.Count; i++)
        {
            var arg = argv[i];
            if (arg is null) continue;
            if (arg.StartsWith(SourceOption, StringComparison.Ordinal) || arg.StartsWith("-s", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// T-FIE-36: checks the package sources of <paramref name="argv"/>. Returns null when every source is given as
    /// <c>--source &lt;url&gt;</c> on <c>restore</c>, there are one to <see cref="MaxRestoreSources"/> of them, they are
    /// distinct, and each is an https URL with a host and no user info, query or fragment. Otherwise a plain reason.
    /// </summary>
    public static string? RestoreSourceViolation(IReadOnlyList<string> argv)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0 || argv[0] != "restore")
            return $"'{SourceOption}' is allowed only on 'dotnet restore', not on '{(argv.Count == 0 ? "" : argv[0])}'.";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < argv.Count; i++)
        {
            var arg = argv[i];
            if (arg.StartsWith(SourceOption + "=", StringComparison.Ordinal))
                return $"the joined form '{arg}' is not allowed; write '{SourceOption}' and its URL as two arguments.";
            if (arg.StartsWith("-s", StringComparison.Ordinal))
                return $"'{arg}' is not allowed; the only package-source form is '{SourceOption} <https url>'.";
            if (arg.StartsWith(SourceOption, StringComparison.Ordinal) && arg != SourceOption)
                return $"Argument '{arg}' is not allowed.";
            if (arg != SourceOption) continue;
            if (i + 1 >= argv.Count) return $"the '{SourceOption}' argument is missing its URL.";
            var value = argv[++i];
            if (SourceUrlViolation(value) is { } urlError) return urlError;
            if (!seen.Add(new Uri(value, UriKind.Absolute).AbsoluteUri))
                return $"the source '{value}' is given more than once; each source must be distinct.";
            if (seen.Count > MaxRestoreSources)
                return $"a restore may give at most {MaxRestoreSources} sources.";
        }
        if (seen.Count == 0) return $"a restore with a package source must give at least one '{SourceOption} <https url>'.";
        return null;
    }

    /// <summary>T-FIE-36: null when <paramref name="value"/> is an https URL with a host and no user info, query or fragment.</summary>
    public static string? SourceUrlViolation(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0 || value.Length > MaxSourceLength || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return $"the source '{value}' is not allowed: it must be a single https URL of at most {MaxSourceLength} characters.";
        if (!value.StartsWith("https://", StringComparison.Ordinal))
            return $"the source '{value}' is not allowed: only https:// sources are accepted.";
        if (value.Contains('?')) return $"the source '{value}' is not allowed: a source may not have a query.";
        if (value.Contains('#')) return $"the source '{value}' is not allowed: a source may not have a fragment.";
        if (value.Contains('@')) return $"the source '{value}' is not allowed: a source may not have user info.";
        if (value.Contains('\\')) return $"the source '{value}' is not allowed: a source may not contain '\\'.";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host))
            return $"the source '{value}' is not allowed: it must be an https URL with a host.";
        if (!string.IsNullOrEmpty(uri.UserInfo)) return $"the source '{value}' is not allowed: a source may not have user info.";
        if (uri.Query.Length > 0) return $"the source '{value}' is not allowed: a source may not have a query.";
        if (uri.Fragment.Length > 0) return $"the source '{value}' is not allowed: a source may not have a fragment.";
        return null;
    }

    /// <summary>
    /// T-FIE-36: true when <paramref name="step"/> is a <see cref="ProcessCapability.Name"/> step whose argv names a
    /// package source in any form (see <see cref="UsesPackageSource"/>). Such a step needs network access.
    /// </summary>
    public static bool IsPackageSourceStep(Step? step, out IReadOnlyList<string> argv)
    {
        argv = [];
        if (step?.Capability != ProcessCapability.Name || step.Arguments.ValueKind != JsonValueKind.Object) return false;
        // npm, node and python3 requests are decided by TestRunnerPolicy, not by the dotnet allow-list.
        if (TestRunnerPolicy.IsRunnerStep(step.Arguments)) return false;
        if (!step.Arguments.TryGetProperty("argv", out var value) || value.ValueKind != JsonValueKind.Array) return false;
        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            items.Add(item.GetString()!);
        }
        if (!UsesPackageSource(items)) return false;
        argv = items;
        return true;
    }

    /// <summary>Returns the accepted invocation, or throws <see cref="ArgumentException"/> naming the first violation.</summary>
    public static ProcessInvocation Check(JsonElement input, string workingDirectory)
    {
        var root = Path.GetFullPath(workingDirectory);
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Process input must be an object.");
        if (!input.TryGetProperty("command", out var commandElement) || commandElement.ValueKind != JsonValueKind.String)
            throw new ArgumentException("'command' must be a string.");
        var command = commandElement.GetString()!;
        if (!Commands.Contains(command)) throw new ArgumentException($"Command '{command}' is not allowed; only a bare allowed command name such as 'dotnet' is accepted.");
        if (!input.TryGetProperty("argv", out var argvElement) || argvElement.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("'argv' must be an array of strings.");
        var argv = new List<string>();
        foreach (var item in argvElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("'argv' must contain only strings.");
            argv.Add(item.GetString()!);
        }
        if (argv.Count < 2) throw new ArgumentException("'argv' must start with a verb and a project or solution path.");
        if (!Verbs.Contains(argv[0])) throw new ArgumentException($"Verb '{argv[0]}' is not allowed; allowed: {string.Join(", ", Verbs)}.");
        var project = CheckProject(root, argv[1]);
        if (!project.Allowed) throw new ArgumentException(project.Error);
        // T-FIE-24: a filtered test step has exactly the shape "test <project> --filter <value>";
        // no other argument may accompany it. A policy decides whether this shape may run.
        if (argv[0] == "test" && argv.Any(IsTestFilterArgument))
        {
            if (TestFilterViolation(argv) is { } filterError) throw new ArgumentException(filterError);
            return new ProcessInvocation(command, argv.ToArray(), root);
        }
        // T-FIE-36: `restore <target> --source <https url>` is checked on its own; the other options stay as before.
        if (UsesPackageSource(argv) && RestoreSourceViolation(argv) is { } sourceError) throw new ArgumentException(sourceError);
        for (var i = 2; i < argv.Count; i++)
        {
            var arg = argv[i];
            if (Flags.Contains(arg)) continue;
            if (argv[0] == "restore" && arg == SourceOption) { i++; continue; }
            if (ConfigurationOptions.Contains(arg) && i + 1 < argv.Count && ConfigurationName.IsMatch(argv[i + 1])) { i++; continue; }
            if (VerbosityOptions.Contains(arg) && i + 1 < argv.Count && Verbosities.Contains(argv[i + 1])) { i++; continue; }
            throw new ArgumentException($"Argument '{arg}' is not allowed.");
        }
        return new ProcessInvocation(command, argv.ToArray(), root);
    }

    /// <summary>
    /// Checks that <paramref name="path"/> is a relative solution or project path that exists inside
    /// <paramref name="repositoryRoot"/>. Symbolic links are resolved: a path that stays inside the
    /// repository but resolves to a target outside it is refused. Never throws for a rejected path;
    /// the caller gets <see cref="ProjectCheckResult.Allowed"/> false and a reason.
    /// </summary>
    public static ProjectCheckResult CheckProject(string repositoryRoot, string path)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        ArgumentNullException.ThrowIfNull(path);
        try { return CheckProjectCore(repositoryRoot, path); }
        catch (SymbolicLinkLoopException ex) { return new(false, $"Project '{path}' cannot be resolved: {ex.Message}"); }
    }

    static ProjectCheckResult CheckProjectCore(string repositoryRoot, string path)
    {
        var root = ResolveLinks(Path.GetFullPath(repositoryRoot));
        if (!ProjectPath.IsMatch(path) || path.Split('/').Any(part => part is "" or "." or ".."))
            return new(false, "The project must be a relative .slnx, .sln or .csproj path inside the working directory.");
        var full = Path.GetFullPath(Path.Combine(root, path));
        if (!IsInside(root, full))
            return new(false, $"Project '{path}' resolves outside the repository.");
        var resolved = ResolveLinks(full);
        if (!IsInside(root, resolved))
            return new(false, $"Project '{path}' resolves outside the repository.");
        if (!File.Exists(resolved))
            return new(false, $"Project '{path}' was not found inside the working directory.");
        return new(true, null);
    }

    /// <summary>True when <paramref name="candidate"/> is the root itself or a path below it.</summary>
    public static bool IsInside(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(candidate);
        return full.Equals(trimmed, comparison) || full.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>True when <paramref name="path"/> itself is a symbolic link (including a dangling one).</summary>
    public static bool IsSymbolicLink(string path)
    {
        try { return new FileInfo(path).LinkTarget is not null; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The most symbolic links one resolution follows; more fails closed (like ELOOP).</summary>
    public const int MaxLinkHops = 40;

    /// <summary>
    /// Resolves every symbolic link in the path, component by component, to a final full path. A link
    /// target is itself resolved component by component (".." is applied to the resolved parent, never
    /// lexically). Fails closed: throws <see cref="SymbolicLinkLoopException"/> when more than
    /// <see cref="MaxLinkHops"/> links would be followed, so a path is never returned half-resolved.
    /// </summary>
    public static string ResolveLinks(string path)
    {
        var hops = 0;
        return Path.GetFullPath(ResolveCore(Path.GetFullPath(path), ref hops));
    }

    static string ResolveCore(string path, ref int hops)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) root = Path.DirectorySeparatorChar.ToString();
        var parts = path[root.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current)) ?? root;
                continue;
            }
            var next = Path.Combine(current, part);
            var target = LinkTargetOf(next);
            if (target is null) { current = next; continue; }
            if (++hops > MaxLinkHops)
                throw new SymbolicLinkLoopException($"Too many levels of symbolic links (more than {MaxLinkHops}) while resolving '{path}'.");
            var targetPath = Path.IsPathRooted(target) ? target : current + Path.DirectorySeparatorChar + target;
            current = ResolveCore(targetPath, ref hops);
        }
        return current;
    }

    static string? LinkTargetOf(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Thrown when resolving a path would follow more than <see cref="ProcessPolicy.MaxLinkHops"/> symbolic links.</summary>
public sealed class SymbolicLinkLoopException(string message) : IOException(message)
{
}

/// <summary>
/// T-FIE-09: decides whether a typed run may write its evidence manifest at a declared path, and writes it.
/// The path must be a relative <c>.json</c> file inside the working directory. The file itself must not
/// be a symbolic link, and the directory that holds it must still be inside the repository after every
/// symbolic link in it is resolved: writing through a link (of the file or of a parent directory such as
/// <c>docs</c>) could place evidence outside the repository.
/// </summary>
public static class EvidencePathPolicy
{
    const string NotRelative = "Plan evidence path must be a relative .json path inside the working directory.";

    public static ProjectCheckResult Check(string workingDirectory, string declared) =>
        Resolve(workingDirectory, declared, out _);

    /// <summary>
    /// Checks the path like <see cref="Check"/>; when allowed, <paramref name="target"/> is the file path
    /// with every parent link resolved (the directory part is canonical, the file name is the declared one).
    /// </summary>
    public static ProjectCheckResult Resolve(string workingDirectory, string declared, out string? target)
    {
        ArgumentNullException.ThrowIfNull(workingDirectory);
        ArgumentNullException.ThrowIfNull(declared);
        target = null;
        try { return ResolveCore(workingDirectory, declared, out target); }
        catch (SymbolicLinkLoopException ex)
        {
            target = null;
            return new(false, $"Refusing to write evidence '{declared}': {ex.Message}");
        }
    }

    static ProjectCheckResult ResolveCore(string workingDirectory, string declared, out string? target)
    {
        target = null;
        var root = ProcessPolicy.ResolveLinks(Path.GetFullPath(workingDirectory));
        if (Path.IsPathRooted(declared) || !declared.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return new(false, NotRelative);
        var full = Path.GetFullPath(Path.Combine(root, declared));
        if (!ProcessPolicy.IsInside(root, full) || full.Length == Path.TrimEndingDirectorySeparator(root).Length)
            return new(false, NotRelative);
        if (ProcessPolicy.IsSymbolicLink(full))
            return new(false, $"Refusing to write evidence through the symbolic link '{declared}'.");
        var directory = ProcessPolicy.ResolveLinks(Path.GetDirectoryName(full)!);
        if (!ProcessPolicy.IsInside(root, directory))
            return new(false, $"Refusing to write evidence '{declared}': a symbolic link in its directory resolves outside the repository.");
        target = Path.Combine(directory, Path.GetFileName(full));
        if (ProcessPolicy.IsSymbolicLink(target))
            return new(false, $"Refusing to write evidence through the symbolic link '{declared}'.");
        return new(true, null);
    }

    /// <summary>
    /// Writes <paramref name="content"/> at the declared evidence path. The path is checked again right
    /// before the write, the content goes to a new file created exclusively (it never opens an existing file
    /// or link) in the resolved directory, and that file is then renamed over the target. A rename replaces a
    /// link at the target instead of following it, so a link planted after the check cannot redirect the
    /// write. Returns the refusal when the path is not allowed; nothing is written then.
    /// </summary>
    public static async Task<ProjectCheckResult> WriteAsync(string workingDirectory, string declared, string content, CancellationToken token = default)
    {
        var check = Resolve(workingDirectory, declared, out _);
        if (!check.Allowed) return check;
        string root;
        try { root = ProcessPolicy.ResolveLinks(Path.GetFullPath(workingDirectory)); }
        catch (SymbolicLinkLoopException ex) { return new(false, $"Refusing to write evidence '{declared}': {ex.Message}"); }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, declared)))!);
        // Re-check after creating directories: they are new, but a link may have appeared meanwhile.
        check = Resolve(workingDirectory, declared, out var target);
        if (!check.Allowed) return check;
        var directory = Path.GetDirectoryName(target!)!;
        var temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteAsync(content.AsMemory(), token);
            // Last check just before the rename: the resolved directory must still be inside the repository.
            if (!StillInside(root, directory))
                return new(false, $"Refusing to write evidence '{declared}': its directory changed to resolve outside the repository.");
            File.Move(temporary, target!, overwrite: true);
            temporary = null;
            return new(true, null);
        }
        finally
        {
            if (temporary is not null) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static bool StillInside(string root, string directory)
    {
        try { return ProcessPolicy.IsInside(root, ProcessPolicy.ResolveLinks(directory)); }
        catch (SymbolicLinkLoopException) { return false; }
    }
}

/// <summary>
/// T-FIE-10: finds the first error line in captured tool output. A compiler or NuGet error is
/// written as <c>&lt;location&gt;: error CS0029: ...</c> or <c>&lt;project&gt; : error NU1101: ...</c>,
/// so the returned value starts at the <c>error</c> token: it begins with <c>error CS0029</c> or
/// <c>error NU1101</c> and keeps the rest of the line. Nothing is removed from the captured output
/// itself. Returns null when no line names an error code.
/// </summary>
public static class ProcessOutput
{
    static readonly Regex ErrorCode = new(@"(?<!\S)error [A-Za-z]{2,6}\d{2,6}\b", RegexOptions.CultureInvariant);

    public static string? FirstErrorLine(string? output)
    {
        if (string.IsNullOrEmpty(output)) return null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var match = ErrorCode.Match(line);
            if (match.Success) return line[match.Index..].TrimStart();
        }
        return null;
    }
}

public static class ProcessCapability
{
    public const string Name = "Fieri.Process.Run";
    /// <summary>Version of the capability contract (schemas and allow-list).</summary>
    public const string Version = "1.0.0";
    public const string Passed = "passed";
    public const string Failed = "failed";

    public static readonly ObjectSchema InputSchema = new(new SchemaField("command", SchemaType.String), new SchemaField("argv", SchemaType.Array));
    // testCount is a number for test runs and null otherwise; tests is {total, passed, failed, skipped, failingTests} or null.
    // failingTests (T-FIE-11) lists {testName, message} for every failing test; it is empty when no test failed.
    public static readonly ObjectSchema OutputSchema = new(
        new SchemaField("result", SchemaType.String), new SchemaField("exitCode", SchemaType.Number),
        new SchemaField("testCount", SchemaType.Any), new SchemaField("tests", SchemaType.Any));

    /// <summary>
    /// Checks every Fieri.Process.Run step of a plan against <see cref="ProcessPolicy"/> before any step runs.
    /// Returns null when all are allowed, otherwise an error naming the first rejected step.
    /// </summary>
    public static string? Preflight(Plan plan, string workingDirectory) => Preflight(plan, workingDirectory, null);

    /// <summary>
    /// T-FIE-29: like <see cref="Preflight(Plan, string)"/>; with <paramref name="trustedRepositories"/>, a step naming npm,
    /// node, python3 or a shell is checked against <see cref="TestRunnerPolicy"/> instead. With a null list those steps
    /// are refused exactly as before (only dotnet is allowed).
    /// </summary>
    public static string? Preflight(Plan plan, string workingDirectory, IReadOnlyList<string>? trustedRepositories)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var step in plan.Steps)
        {
            if (step.Capability != Name) continue;
            if (trustedRepositories is not null && TestRunnerPolicy.IsRunnerStep(step.Arguments))
            {
                if (TestRunnerPolicy.Evaluate(step.Arguments, workingDirectory, trustedRepositories).Refusal is { } refusal)
                    return $"Step '{step.Id}' ({Name}) is not allowed: {refusal}";
                continue;
            }
            try { ProcessPolicy.Check(step.Arguments, workingDirectory); }
            catch (ArgumentException ex) { return $"Step '{step.Id}' ({Name}) is not allowed: {ex.Message}"; }
        }
        return null;
    }

    public static void Register(CapabilityRegistry registry, IProcessRunner runner, string workingDirectory) =>
        Register(registry, runner, workingDirectory, null, null);

    /// <summary>
    /// T-FIE-29: registers <c>Fieri.Process.Run</c> so that, besides dotnet, it runs <c>npm test</c>,
    /// <c>node --test &lt;files&gt;</c> and <c>python3 -m unittest &lt;modules&gt;</c> when the work tree is one of
    /// <paramref name="trustedRepositories"/>. Those are started by <paramref name="testRunner"/> (default
    /// <see cref="TestRunnerProcess"/>); a refused request throws before any process starts. With a null list
    /// nothing changes: only dotnet is allowed.
    /// </summary>
    public static void Register(CapabilityRegistry registry, IProcessRunner runner, string workingDirectory,
        IReadOnlyList<string>? trustedRepositories, IProcessRunner? testRunner = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(runner);
        var root = Path.GetFullPath(workingDirectory);
        var trusted = trustedRepositories?.ToArray();
        registry.Register(Name, InputSchema, OutputSchema, CapabilityEffect.Process, async (input, token) =>
        {
            if (trusted is not null && TestRunnerPolicy.IsRunnerStep(input))
                return await RunTestRunner(input, root, trusted, testRunner ?? new TestRunnerProcess(TextWriter.Null), token);
            var invocation = ProcessPolicy.Check(input, root);
            var run = await runner.RunAsync(invocation, token);
            var counts = run.TestCounts;
            string? failure = invocation.IsTest && counts is { Failed: > 0 } ? $"{counts.Failed} of {counts.Total} tests failed" : null;
            if (run.ExitCode != 0)
                failure = (failure is null ? "" : failure + "; ") + $"'{invocation.Command} {invocation.Argv[0]}' exited with code {run.ExitCode}";
            if (invocation.IsTest)
            {
                failure ??= counts is null ? "no test results were reported" : counts.Total == 0 ? "no tests ran" : null;
                counts ??= new TestCounts(0, 0, 0, 0);
            }
            var output = new JsonObject
            {
                ["result"] = failure is null ? Passed : Failed,
                ["exitCode"] = run.ExitCode,
                ["testCount"] = invocation.IsTest ? counts!.Total : null,
                ["tests"] = invocation.IsTest
                    ? new JsonObject
                    {
                        ["total"] = counts!.Total, ["passed"] = counts.Passed, ["failed"] = counts.Failed, ["skipped"] = counts.Skipped,
                        ["failingTests"] = FailingTestsJson(run.FailingTests),
                    }
                    : null,
            };
            // T-FIE-26: additive and optional; every test by name and outcome, plus the TRX status.
            if (invocation.IsTest && run.Trx is { } trx)
            {
                var tests = output["tests"]!.AsObject();
                tests["results"] = trx.ResultsJson();
                tests["trx"] = trx.StatusJson();
            }
            var element = JsonSerializer.SerializeToElement(output);
            if (failure is not null)
            {
                // T-FIE-10: only a failed restore or build names an error line. Other failures
                // keep their evidence as it was.
                var errorLine = invocation.Argv[0] is "restore" or "build" ? ProcessOutput.FirstErrorLine(run.Output) : null;
                // T-FIE-20: a failed test names its failing tests and a failed build its first
                // compiler error, parsed from the captured output; the error text is unchanged.
                var detail = FailureOutput.Parse(invocation.Argv[0], run.Output, root);
                throw new CapabilityFailureException(element, failure, errorLine, run.Output, detail);
            }
            return element;
        }, version: Version);
    }

    // T-FIE-29: the evidence of npm test, node --test and python3 -m unittest. tests.results lists every test read
    // from the runner's TAP or unittest output by name and outcome (passed, failed, errored or skipped).
    static async Task<JsonElement> RunTestRunner(JsonElement input, string root, IReadOnlyList<string> trusted, IProcessRunner testRunner, CancellationToken token)
    {
        var check = TestRunnerPolicy.Evaluate(input, root, trusted);
        if (check.Refusal is { } refusal) throw new ArgumentException(refusal.ToString());
        var invocation = check.Invocation!;
        var run = await testRunner.RunAsync(invocation, token);
        var results = TestRunnerResults.Read(invocation.Command, run.Output);
        var counts = results.Counts;
        var failure = TestRunnerStep.Failure(invocation, run, results);
        var failing = new JsonArray();
        foreach (var test in results.Tests.Where(t => t.Outcome is TestOutcomes.Failed or TestOutcomes.Errored))
            failing.Add(new JsonObject { ["testName"] = test.Name, ["message"] = "" });
        var output = new JsonObject
        {
            ["result"] = failure is null ? Passed : Failed,
            ["exitCode"] = run.ExitCode,
            ["testCount"] = counts.Total,
            ["tests"] = new JsonObject
            {
                ["total"] = counts.Total, ["passed"] = counts.Passed, ["failed"] = counts.Failed, ["skipped"] = counts.Skipped,
                ["failingTests"] = failing,
                ["results"] = results.ResultsJson(),
            },
        };
        var element = JsonSerializer.SerializeToElement(output);
        if (failure is not null) throw new CapabilityFailureException(element, failure, null, run.Output, null);
        return element;
    }

    static JsonArray FailingTestsJson(IReadOnlyList<FailingTest>? failing)
    {
        var array = new JsonArray();
        foreach (var test in failing ?? [])
            array.Add(new JsonObject { ["testName"] = test.TestName, ["message"] = TrxCounts.Cap(test.Message) });
        return array;
    }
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

    /// <summary>The longest failure message kept in evidence.</summary>
    public const int MaxMessageLength = 200;

    static readonly HashSet<string> FailedOutcomes = new(StringComparer.OrdinalIgnoreCase) { "Failed", "Error", "Timeout", "Aborted" };

    /// <summary>
    /// T-FIE-11: the failing tests of a TRX file. The name is the fully qualified test method name
    /// (<c>TestMethod/@className</c> + "." + <c>TestMethod/@name</c> of the test definition, falling back to the
    /// result's <c>testName</c>); the message is <c>ErrorInfo/Message</c>, capped at <see cref="MaxMessageLength"/> characters.
    /// </summary>
    public static IReadOnlyList<FailingTest> ParseFailures(string trxXml)
    {
        using var reader = XmlReader.Create(new StringReader(trxXml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = XDocument.Load(reader);
        var definitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var unitTest in document.Descendants().Where(e => e.Name.LocalName == "UnitTest"))
        {
            var id = (string?)unitTest.Attribute("id");
            var method = unitTest.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod");
            var className = (string?)method?.Attribute("className");
            var name = (string?)method?.Attribute("name");
            if (id is null || string.IsNullOrEmpty(className) || string.IsNullOrEmpty(name)) continue;
            // VSTest may append the assembly to className ("Namespace.Class, Assembly"); keep the type name.
            var comma = className.IndexOf(',', StringComparison.Ordinal);
            if (comma >= 0) className = className[..comma].Trim();
            definitions[id] = className + "." + name;
        }
        var failures = new List<FailingTest>();
        foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            if (!FailedOutcomes.Contains((string?)result.Attribute("outcome") ?? "")) continue;
            var testId = (string?)result.Attribute("testId");
            var testName = testId is not null && definitions.TryGetValue(testId, out var qualified) ? qualified : (string?)result.Attribute("testName") ?? "";
            var message = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "ErrorInfo")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value ?? "";
            failures.Add(new FailingTest(testName, Cap(message)));
        }
        return failures;
    }

    /// <summary>Trims the message and caps it at <see cref="MaxMessageLength"/> characters (the last one is "…" when cut).</summary>
    public static string Cap(string message)
    {
        var trimmed = (message ?? "").Trim();
        return trimmed.Length <= MaxMessageLength ? trimmed : trimmed[..(MaxMessageLength - 1)] + "…";
    }

    public static TestCounts Sum(IEnumerable<TestCounts> counts) =>
        counts.Aggregate(new TestCounts(0, 0, 0, 0), (a, b) => new(a.Total + b.Total, a.Passed + b.Passed, a.Failed + b.Failed, a.Skipped + b.Skipped));
}

/// <summary>
/// Starts an invocation accepted by <see cref="ProcessPolicy"/> with <see cref="ProcessStartInfo.ArgumentList"/>
/// (no shell). For <c>dotnet test</c> the host adds a TRX logger and a results directory inside the step's own
/// output folder (T-FIE-26, <see cref="TestResultsLayout"/>), and reads every test from the TRX file(s).
/// Child output is forwarded to <c>log</c>.
/// </summary>
public sealed class ProcessToolRunner(TextWriter log) : IProcessRunner
{
    public async Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
    {
        if (!ProcessPolicy.Commands.Contains(invocation.Command)) throw new ArgumentException($"Command '{invocation.Command}' is not allowed.");
        // The step's own output folder: new for each test step, removed when the step ends.
        string? stepOutput = invocation.IsTest ? Directory.CreateTempSubdirectory("fieri-step-").FullName : null;
        try
        {
            var start = new ProcessStartInfo(DotnetHost())
            {
                WorkingDirectory = invocation.WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in TestResultsLayout.BuildArguments(invocation, stepOutput)) start.ArgumentList.Add(argument);
            // No lingering MSBuild nodes or compiler servers that would hold the output pipes open.
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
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
            // The asynchronous readers feed the captured lines; WaitForExit() with no timeout waits
            // until both streams have been drained, so the evidence gets the tool's full output.
            process.WaitForExit();
            string captured;
            lock (gate) captured = string.Join('\n', lines);
            TestCounts? counts = null;
            List<FailingTest>? failing = null;
            TrxReport? trx = null;
            if (stepOutput is not null)
            {
                // T-FIE-26: a missing or unreadable TRX is stated in the evidence; reading never throws.
                trx = TrxParser.ParseDirectory(TestResultsLayout.ResultsDirectory(stepOutput), invocation.WorkingDirectory);
                counts = trx.Counts;
                // T-FIE-11's failingTests keep their previous names; they are read only from TRX files that parsed.
                if (counts is not null)
                    failing = Directory.GetFiles(TestResultsLayout.ResultsDirectory(stepOutput), "*.trx", SearchOption.AllDirectories)
                        .Order(StringComparer.Ordinal).SelectMany(f => TrxCounts.ParseFailures(File.ReadAllText(f))).ToList();
            }
            return new ProcessRunResult(process.ExitCode, counts, failing, captured) { Trx = trx };
        }
        finally
        {
            if (stepOutput is not null) try { Directory.Delete(stepOutput, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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

/// <summary>
/// T-FIE-33: the folder Fieri starts in (the CLI's working directory, the MCP server's start folder) is the work
/// tree of <c>Fieri.Process.Run</c> test-runner steps (npm, node, python3), but only when the caller's policy lists
/// exactly that folder in <see cref="RunPolicy.TrustedRepositories"/>. A subfolder or a parent of a listed entry is
/// not trusted; there are no patterns. A plan with such a step is refused before any step runs when there is no
/// policy or the start folder is not listed. This is a plan-execution check, not an OS boundary (R-SEC1).
/// </summary>
public static class StartFolderTrust
{
    /// <summary>True when any step of <paramref name="plan"/> is decided by <see cref="TestRunnerPolicy"/>.</summary>
    public static bool NeedsWorkTree(Plan plan) =>
        (plan?.Steps ?? []).Any(step => TestRunnerPolicy.IsRunnerStep(step));

    /// <summary>The full path of <paramref name="startFolder"/> (links resolved, no trailing separator), or null when it cannot be resolved.</summary>
    public static string? Normalize(string startFolder)
    {
        if (string.IsNullOrWhiteSpace(startFolder)) return null;
        try { return Path.TrimEndingDirectorySeparator(ProcessPolicy.ResolveLinks(Path.GetFullPath(startFolder))); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The work tree to give <see cref="PlanExecutor.WorkTree"/>: the normalized start folder when it is exactly one of the
    /// policy's trusted repositories, otherwise null (also when there is no policy).
    /// </summary>
    public static string? TrustedWorkTree(string startFolder, RunPolicy? policy)
    {
        if (policy is null) return null;
        var root = Normalize(startFolder);
        return root is not null && TestRunnerPolicy.IsTrusted(root, policy.TrustedRepositories) ? root : null;
    }

    /// <summary>
    /// Null when <paramref name="plan"/> may run from <paramref name="startFolder"/>; otherwise the refusal text, which starts
    /// with "Refused:" and the stable code <c>[untrusted-repository]</c>. Plans without a test-runner step are never refused here.
    /// </summary>
    public static string? Refusal(Plan plan, string startFolder, RunPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var step = (plan.Steps ?? []).FirstOrDefault(s => TestRunnerPolicy.IsRunnerStep(s));
        if (step is null) return null;
        var code = TestRunnerRefusal.CodeName(TestRunnerRefusalCode.UntrustedRepository);
        if (policy is null)
            return $"Refused: step '{step.Id}' ({step.Capability}) is refused: [{code}] there is no policy; npm, node and python3 run only in a start folder a policy lists in \"trustedRepositories\".";
        if (TrustedWorkTree(startFolder, policy) is null)
            return $"Refused: step '{step.Id}' ({step.Capability}) is refused: [{code}] the start folder '{Normalize(startFolder) ?? startFolder}' is not listed in the policy's \"trustedRepositories\"; only an exact entry is trusted.";
        return null;
    }

    /// <summary>Evidence of a plan refused by <see cref="Refusal"/>: status PolicyDenied, no step result.</summary>
    public static ExecutionEvidence Refused(Plan plan, string refusal) =>
        new(PlanFingerprint.Compute(plan), [], ExecutionStatus.PolicyDenied, refusal);
}

/// <summary>Builds the structured evidence manifest of a typed plan run.</summary>
public static class EvidenceManifest
{
    public const string NotRun = "not-run";

    /// <summary>
    /// T-FIE-13: the version of the published evidence shape in <c>docs/evidence-schema.json</c>.
    /// A change to the structural shape must change this value and be recorded in the schema.
    /// </summary>
    public const string SchemaVersion = "1.0";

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
        foreach (var planStep in plan.Steps)
        {
            var ran = evidence.Steps.FirstOrDefault(r => r.StepId == planStep.Id);
            var output = ran?.Output;
            var entry = new JsonObject
            {
                ["name"] = planStep.Id,
                ["capability"] = planStep.Capability,
                ["command"] = Text(planStep.Arguments, "command"),
                ["argv"] = planStep.Arguments.ValueKind == JsonValueKind.Object && planStep.Arguments.TryGetProperty("argv", out var argv)
                    ? JsonNode.Parse(argv.GetRawText()) : null,
                ["result"] = ran is null ? NotRun : ran.Succeeded ? ProcessCapability.Passed : ProcessCapability.Failed,
                ["exitCode"] = output is { } o && o.TryGetProperty("exitCode", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : null,
            };
            // T-FIE-10: a failed restore or build names its first error line and keeps the tool's
            // full captured output. Successful steps and other failures keep their previous shape.
            if (ran is { Succeeded: false } && IsRestoreOrBuild(planStep))
            {
                if (ran.ErrorLine is { } errorLine) entry["errorLine"] = errorLine;
                if (ran.CapturedOutput is { } captured) entry["output"] = captured;
            }
            if (IsTest(planStep))
            {
                entry["testCount"] = output is { } t && t.TryGetProperty("testCount", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;
                entry["tests"] = output is { } t2 && t2.TryGetProperty("tests", out var tests) && tests.ValueKind == JsonValueKind.Object
                    ? JsonNode.Parse(tests.GetRawText()) : null;
            }
            entry["error"] = ran?.Error;
            // T-FIE-20: additive; only a failed process step whose output named a failing test or a
            // compiler error carries it. Passing steps keep exactly their previous fields.
            if (ran is { Succeeded: false, FailureDetail: { } detail } && planStep.Capability == ProcessCapability.Name)
                entry["failureDetail"] = detail.ToJson();
            steps.Add(entry);
        }
        return new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["executor"] = typeof(PlanExecutor).FullName,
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

    // T-FIE-10: restore and build are the process steps whose failed evidence names an error line.
    static bool IsRestoreOrBuild(Step step) =>
        step.Capability == ProcessCapability.Name && step.Arguments.ValueKind == JsonValueKind.Object &&
        step.Arguments.TryGetProperty("argv", out var argv) && argv.ValueKind == JsonValueKind.Array &&
        argv.GetArrayLength() > 0 && argv[0].ValueKind == JsonValueKind.String &&
        argv[0].GetString() is "restore" or "build";

    // T-FIE-29: npm test, node --test and python3 -m unittest steps carry tests like dotnet test does.
    static bool IsTest(Step step) =>
        (step.Arguments.ValueKind == JsonValueKind.Object && step.Arguments.TryGetProperty("argv", out var argv) &&
        argv.ValueKind == JsonValueKind.Array && argv.GetArrayLength() > 0 && argv[0].ValueKind == JsonValueKind.String && argv[0].GetString() == "test") ||
        (step.Capability == ProcessCapability.Name && step.Arguments.ValueKind == JsonValueKind.Object &&
         step.Arguments.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String &&
         TestRunnerPolicy.Runners.Contains(command.GetString()!));

    static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    static JsonObject Schema(ObjectSchema schema)
    {
        var node = new JsonObject();
        foreach (var f in schema.Fields) node[f.Name] = f.Type.ToString().ToLowerInvariant();
        return node;
    }
}
