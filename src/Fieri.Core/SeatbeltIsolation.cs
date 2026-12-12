using System.Globalization;
using System.Text;

namespace Fieri.Core;

// T-FIE-59: an opt-in, off-by-default WorkerIsolation=seatbelt mode that starts the worker under the
// macOS Seatbelt sandbox (sandbox-exec) with an SBPL profile Fieri renders itself: default denial, no
// network, writes only beneath the worker root, reads of home directories denied, and ulimits for the
// maximum file size and the process count. It refuses on any host that is not macOS, with no fallback
// to bwrap, MXC, a Job Object or a plain process, and it refuses a worker the caller does not mark
// trusted. Nothing here has been verified by an independent review; until then the mode is unverified
// and arbitrary or untrusted C# must not run under it (R-SEC1). See docs/MACOS-WORKER-SANDBOX.md.

/// <summary>T-FIE-59: whether seatbelt mode may start a worker, and why not when it may not.</summary>
public sealed record SeatbeltDecision(bool Allowed, string? Error)
{
    public static SeatbeltDecision Allow { get; } = new(true, null);
    public static SeatbeltDecision Refuse(string error) => new(false, error);
}

/// <summary>T-FIE-59: the SBPL profile and the launch command line Fieri derives from a <see cref="WorkerPolicy"/>.</summary>
public static class SeatbeltProfile
{
    /// <summary>macOS's Seatbelt front end; part of the base system.</summary>
    public const string SandboxExecPath = "/usr/bin/sandbox-exec";
    /// <summary>The shell that applies the ulimits before it execs the worker.</summary>
    public const string ShellPath = "/bin/sh";
    /// <summary>Clears the host environment before the shell runs.</summary>
    public const string EnvPath = "/usr/bin/env";

    /// <summary>
    /// The maximum size of a file the worker may write, in the 512-byte blocks POSIX <c>ulimit -f</c>
    /// uses: 2097152 blocks, 1 GiB.
    /// </summary>
    public const long MaxFileSizeBlocks = 2_097_152;

    /// <summary>Paths no worker root may be or contain.</summary>
    public static IReadOnlyList<string> ProtectedPaths { get; } =
        ["/", "/Users", "/System", "/Library", "/Applications", "/usr", "/bin", "/sbin", "/etc", "/private", "/var", "/home", "/root"];

    /// <summary>The Mach services a .NET worker is let look up; everything else is denied by default.</summary>
    public static IReadOnlyList<string> MachServices { get; } =
    [
        "com.apple.system.logger",
        "com.apple.system.notification_center",
        "com.apple.system.opendirectoryd.libinfo",
        "com.apple.system.opendirectoryd.membership",
    ];

    /// <summary>
    /// The SBPL profile for <paramref name="policy"/>. It starts from <c>(deny default)</c>, allows
    /// reading the file system except home directories (the worker root and
    /// <paramref name="readOnlyPaths"/> are readable again), allows writes only beneath the worker root
    /// (and to <c>/dev/null</c>), and ends with <c>(deny network*)</c> so no earlier rule can let the
    /// network back in. In SBPL the last matching rule wins.
    /// </summary>
    /// <param name="homeDirectories">Home directories whose files the worker must not read; <c>/Users</c>
    /// and <c>$HOME</c> are always denied.</param>
    public static string Render(WorkerPolicy policy, IEnumerable<string>? readOnlyPaths = null, IEnumerable<string>? homeDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var root = CheckRoot(policy.AllowedRoot, homeDirectories);

        var homes = new List<string> { "/Users" };
        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home) && Path.IsPathFullyQualified(home)) homes.Add(home);
        foreach (var extra in homeDirectories ?? [])
            if (!string.IsNullOrWhiteSpace(extra) && Path.IsPathFullyQualified(extra)) homes.Add(extra);

        var reads = new List<string>();
        foreach (var path in readOnlyPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Split('/', '\\').Contains(".."))
                throw new WorkerPolicyException(path ?? string.Empty, $"The read-only path '{path}' must be a fully qualified path without '..' segments.");
            var full = Normalize(path);
            if (full == "/")
                throw new WorkerPolicyException(path, "The read-only path '/' would expose the whole host; it is refused.");
            foreach (var protectedHome in homes)
                if (IsSameOrUnder(Normalize(protectedHome), full))
                    throw new WorkerPolicyException(path, $"The read-only path '{path}' is or contains the home directory '{protectedHome}'; it is refused.");
            if (!reads.Contains(full, StringComparer.Ordinal)) reads.Add(full);
        }

        var sb = new StringBuilder();
        sb.AppendLine("(version 1)");
        sb.AppendLine("(deny default)");
        sb.AppendLine("(allow process-fork)");
        sb.AppendLine("(allow process-exec)");
        sb.AppendLine("(allow signal (target same-sandbox))");
        sb.AppendLine("(allow process-info* (target same-sandbox))");
        sb.AppendLine("(allow sysctl-read)");
        sb.AppendLine("(allow ipc-posix-shm-read-data)");
        sb.AppendLine("(allow ipc-posix-shm-write-data)");
        foreach (var service in MachServices) sb.AppendLine($"(allow mach-lookup (global-name {Quote(service)}))");
        sb.AppendLine("(allow file-read*)");
        foreach (var protectedHome in homes.Select(Normalize).Distinct(StringComparer.Ordinal))
            sb.AppendLine($"(deny file-read* (subpath {Quote(protectedHome)}))");
        foreach (var read in reads) sb.AppendLine($"(allow file-read* (subpath {Quote(read)}))");
        sb.AppendLine($"(allow file-read* (subpath {Quote(root)}))");
        sb.AppendLine($"(allow file-write* (subpath {Quote(root)}))");
        sb.AppendLine("(allow file-write-data (literal \"/dev/null\"))");
        sb.AppendLine("(deny network*)");
        return sb.ToString();
    }

    /// <summary>
    /// The arguments after <see cref="SandboxExecPath"/>: <c>-p &lt;profile&gt;</c>, then
    /// <c>/usr/bin/env -i</c> with a fixed environment (HOME and TMPDIR are the worker root), then
    /// <c>/bin/sh -c 'ulimit -f N &amp;&amp; ulimit -u M &amp;&amp; exec "$0" "$@"'</c> and the worker command.
    /// N is <see cref="MaxFileSizeBlocks"/>, M the policy's process limit; both are explicit numbers.
    /// </summary>
    public static IReadOnlyList<string> ToArguments(WorkerPolicy policy, string workerFileName, IReadOnlyList<string> workerArguments, IEnumerable<string>? readOnlyPaths = null, IEnumerable<string>? homeDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrEmpty(workerFileName);
        ArgumentNullException.ThrowIfNull(workerArguments);
        var profile = Render(policy, readOnlyPaths, homeDirectories);
        var root = policy.AllowedRoot;
        var arguments = new List<string>
        {
            "-p", profile,
            EnvPath, "-i",
            "PATH=/usr/bin:/bin:/usr/sbin:/sbin",
            $"HOME={root}",
            $"TMPDIR={root}",
            "DOTNET_CLI_TELEMETRY_OPTOUT=1",
            "DOTNET_NOLOGO=1",
            "DOTNET_EnableDiagnostics=0",
            ShellPath, "-c", ULimitScript(policy),
            workerFileName,
        };
        arguments.AddRange(workerArguments);
        return arguments;
    }

    /// <summary>The shell script that sets the ulimits and then execs the worker in place of the shell.</summary>
    public static string ULimitScript(WorkerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var processes = policy.Limits.MaxProcesses.ToString(CultureInfo.InvariantCulture);
        var fileSize = MaxFileSizeBlocks.ToString(CultureInfo.InvariantCulture);
        return $"ulimit -f {fileSize} && ulimit -u {processes} && exec \"$0\" \"$@\"";
    }

    /// <summary>
    /// Refuses a worker root that cannot be the one writable subpath: one that is or contains a system
    /// or home path, or holds a character SBPL strings cannot carry safely. Returns the normalized root.
    /// </summary>
    public static string CheckRoot(string root, IEnumerable<string>? homeDirectories = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        if (!Path.IsPathFullyQualified(root) || root.Split('/', '\\').Contains(".."))
            throw new WorkerPolicyException(root, $"The worker root '{root}' must be a fully qualified path without '..' segments.");
        if (root.Any(c => char.IsControl(c) || c == '"' || c == '\\'))
            throw new WorkerPolicyException(root, $"The worker root '{root}' contains a quote, backslash or control character; it is refused.");
        var full = Normalize(root);
        var protectedPaths = new List<string>(ProtectedPaths);
        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home) && Path.IsPathFullyQualified(home)) protectedPaths.Add(Normalize(home));
        foreach (var extra in homeDirectories ?? [])
            if (!string.IsNullOrWhiteSpace(extra) && Path.IsPathFullyQualified(extra)) protectedPaths.Add(Normalize(extra));
        foreach (var path in protectedPaths)
            if (IsSameOrUnder(path, full))
                throw new WorkerPolicyException(root, $"The worker root '{root}' is or contains '{path}'; it cannot be the only writable path. Use a dedicated directory.");
        return full;
    }

    /// <summary>An SBPL string literal; the root check has already refused quotes, backslashes and control characters.</summary>
    static string Quote(string value)
    {
        if (value.Any(c => char.IsControl(c)))
            throw new WorkerPolicyException(value, $"The path '{value}' contains a control character; it is refused.");
        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    static string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return full.Length == 0 ? "/" : full;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="directory"/> or lies beneath it (ordinal, no link resolution).</summary>
    public static bool IsSameOrUnder(string path, string directory) =>
        string.Equals(path, directory, StringComparison.Ordinal) ||
        directory == "/" ||
        path.StartsWith(directory.EndsWith('/') ? directory : directory + "/", StringComparison.Ordinal);
}

/// <summary>
/// T-FIE-59: a conservative reading of an SBPL profile Fieri rendered, so tests can ask whether an
/// operation would be allowed without macOS. Rules are read in order and the last one that matches
/// wins, as in Seatbelt. A rule with a filter this checker does not understand is treated as matching,
/// so an unknown allow is never read as a denial. It is a check of Fieri's own profile text, not an
/// emulation of Seatbelt, and proves nothing about what macOS enforces.
/// </summary>
public static class SeatbeltProfileCheck
{
    sealed record Rule(bool Allow, string Operation, string? FilterKind, string? FilterValue);

    /// <summary>Whether <paramref name="profile"/> allows <paramref name="operation"/> (e.g. <c>file-write-create</c>, <c>network-outbound</c>) on <paramref name="target"/>.</summary>
    public static bool Allows(string profile, string operation, string? target = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrEmpty(operation);
        var allowed = false;
        foreach (var rule in Parse(profile))
        {
            if (!OperationMatches(rule.Operation, operation)) continue;
            if (!FilterMatches(rule, target)) continue;
            allowed = rule.Allow;
        }
        return allowed;
    }

    /// <summary>Whether an outbound TCP connection to <paramref name="host"/>:<paramref name="port"/> is allowed.</summary>
    public static bool AllowsOutboundTcp(string profile, string host, int port) =>
        Allows(profile, "network-outbound", $"tcp:{host}:{port}");

    /// <summary>Whether creating or writing the file at <paramref name="path"/> is allowed.</summary>
    public static bool AllowsWrite(string profile, string path) =>
        Allows(profile, "file-write-create", path) || Allows(profile, "file-write-data", path);

    /// <summary>The paths that some allow rule for a file-write operation names.</summary>
    public static IReadOnlyList<string> WriteAllowedPaths(string profile) =>
        [.. Parse(profile).Where(r => r.Allow && r.Operation.StartsWith("file-write", StringComparison.Ordinal) && r.FilterValue is not null).Select(r => r.FilterValue!)];

    static bool OperationMatches(string ruleOperation, string operation) =>
        ruleOperation == "default" ||
        ruleOperation == operation ||
        (ruleOperation.EndsWith('*') && operation.StartsWith(ruleOperation[..^1], StringComparison.Ordinal));

    static bool FilterMatches(Rule rule, string? target)
    {
        if (rule.FilterKind is null) return true;
        if (rule.FilterKind is "subpath" && target is not null && rule.FilterValue is not null)
            return SeatbeltProfile.IsSameOrUnder(target, rule.FilterValue);
        if (rule.FilterKind is "literal" && target is not null)
            return string.Equals(target, rule.FilterValue, StringComparison.Ordinal);
        if (rule.FilterKind is "subpath" or "literal") return false;
        return rule.Allow; // unknown filter: conservatively matches an allow, never a deny
    }

    static IEnumerable<Rule> Parse(string profile)
    {
        foreach (var raw in profile.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("(allow ", StringComparison.Ordinal) && !line.StartsWith("(deny ", StringComparison.Ordinal)) continue;
            var allow = line.StartsWith("(allow ", StringComparison.Ordinal);
            var body = line[(allow ? "(allow ".Length : "(deny ".Length)..^1].Trim();
            var space = body.IndexOf(' ');
            var operation = space < 0 ? body : body[..space];
            string? kind = null, value = null;
            if (space >= 0)
            {
                var filter = body[(space + 1)..].Trim().TrimStart('(').TrimEnd(')');
                var filterSpace = filter.IndexOf(' ');
                kind = filterSpace < 0 ? filter : filter[..filterSpace];
                value = filterSpace < 0 ? null : Unquote(filter[(filterSpace + 1)..].Trim());
            }
            yield return new Rule(allow, operation, kind, value);
        }
    }

    static string Unquote(string text) =>
        text.Length >= 2 && text[0] == '"' && text[^1] == '"'
            ? text[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal)
            : text;
}

/// <summary>
/// T-FIE-59: the host seams of the seatbelt mode. The platform check, whether the worker is trusted and
/// the process launcher are injectable so tests can simulate macOS and show a refusal starts nothing.
/// </summary>
public sealed class SeatbeltIsolation(
    bool workerTrusted = false,
    Func<bool>? isMacOS = null,
    IReadOnlyList<string>? readOnlyPaths = null,
    Func<string, IReadOnlyList<string>, IWorkerProcessLauncher>? launcherFactory = null,
    Func<string, string?>? environment = null)
{
    /// <summary>The refusal on a host that is not macOS. It names no other mode: there is no fallback.</summary>
    public const string NotMacOSRefusal =
        "WorkerIsolation=seatbelt refused: the host is not macOS, and the Seatbelt sandbox (sandbox-exec) exists only on macOS. The worker was not started and nothing else was tried in its place.";

    /// <summary>The refusal for a worker the caller has not marked trusted.</summary>
    public const string UntrustedRefusal =
        "WorkerIsolation=seatbelt refused: the worker must be trusted. Seatbelt mode is unreviewed and runs only a worker the policy marks trusted (R-SEC1); the worker was not started.";

    readonly Func<bool> isMacOS = isMacOS ?? OperatingSystem.IsMacOS;
    readonly Func<string, string?> environment = environment ?? Environment.GetEnvironmentVariable;
    readonly Func<string, IReadOnlyList<string>, IWorkerProcessLauncher> launcherFactory =
        launcherFactory ?? ((fileName, arguments) => new ProcessWorkerLauncher(fileName, arguments));

    /// <summary>True only when the caller's policy marks the worker trusted.</summary>
    public bool WorkerTrusted { get; } = workerTrusted;

    public bool IsMacOSHost => isMacOS();

    public IReadOnlyList<string> ReadOnlyPaths { get; } = readOnlyPaths ?? [];

    /// <summary>The host's <c>$HOME</c> as the environment seam reports it; its files are never readable.</summary>
    public IReadOnlyList<string> HomeDirectories => environment("HOME") is { Length: > 0 } home ? [home] : [];

    /// <summary>Off macOS: refused. On macOS, an untrusted worker: refused. Otherwise allowed.</summary>
    public SeatbeltDecision Decide()
    {
        if (!IsMacOSHost) return SeatbeltDecision.Refuse(NotMacOSRefusal);
        if (!WorkerTrusted) return SeatbeltDecision.Refuse(UntrustedRefusal);
        return SeatbeltDecision.Allow;
    }

    public IWorkerProcessLauncher CreateLauncher(IReadOnlyList<string> arguments) => launcherFactory(SeatbeltProfile.SandboxExecPath, arguments);
}
