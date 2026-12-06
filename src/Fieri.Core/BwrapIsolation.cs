namespace Fieri.Core;

// T-FIE-32: an opt-in WorkerIsolation=bwrap mode that starts the worker under bubblewrap (bwrap) on
// Linux. The bwrap command line is built from WorkerPolicy only: no network, read-only system paths,
// the worker root as the only writable bind, and process and memory limits applied by prlimit inside
// the sandbox. Without bwrap, without prlimit, or on a non-Linux host the run is refused; there is no
// fallback to the plain launcher or to MXC. The mode is off by default and stays off until an
// independent review has verified it (R-SEC1). See docs/ARCHITECTURE.md.

/// <summary>T-FIE-32: the bubblewrap command line Fieri derives from a <see cref="WorkerPolicy"/>.</summary>
public static class BwrapPolicy
{
    /// <summary>System paths bound read-only into the sandbox when they exist on the host.</summary>
    public static IReadOnlyList<string> SystemPaths { get; } = ["/usr", "/bin", "/sbin", "/lib", "/lib32", "/lib64", "/etc"];

    /// <summary>
    /// The arguments after <c>bwrap</c>: the sandbox options, then <c>--</c>, then
    /// <c>prlimit --nproc=N:N --data=M:M -- &lt;worker&gt; &lt;arguments&gt;</c>. <c>RLIMIT_DATA</c> is used for
    /// memory because <c>RLIMIT_AS</c> stops the .NET runtime from reserving its GC address range.
    /// </summary>
    /// <param name="prlimitPath">The host's prlimit; it must resolve under a read-only system path so it exists inside the sandbox.</param>
    /// <param name="readOnlyPaths">Extra trusted read-only paths, such as the worker's own install directory.</param>
    public static IReadOnlyList<string> ToArguments(WorkerPolicy policy, string prlimitPath, string workerFileName, IReadOnlyList<string> workerArguments, IEnumerable<string>? readOnlyPaths = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrEmpty(prlimitPath);
        ArgumentException.ThrowIfNullOrEmpty(workerFileName);
        ArgumentNullException.ThrowIfNull(workerArguments);

        var root = policy.AllowedRoot;
        if (root == "/" || SystemPaths.Any(system => IsSameOrUnder(system, root)))
            throw new WorkerPolicyException(root, $"The worker root '{root}' is '/' or contains a system path; it cannot be the only writable bind.");

        var prlimit = ProcessPolicy.ResolveLinks(prlimitPath);
        if (!SystemPaths.Any(system => IsSameOrUnder(prlimit, system)))
            throw new WorkerPolicyException(prlimitPath, $"prlimit at '{prlimitPath}' (resolved '{prlimit}') is not under a read-only system path, so it would not exist inside the sandbox.");

        var extras = new List<string>();
        foreach (var path in readOnlyPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Split('/', '\\').Contains(".."))
                throw new WorkerPolicyException(path ?? string.Empty, $"The read-only path '{path}' must be a fully qualified path without '..' segments.");
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (full == "/")
                throw new WorkerPolicyException(path, "The read-only path '/' would expose the whole host; it is refused.");
            // A read-only path at or under the writable root would end up writable, because the root's
            // bind comes after it. Such a path (e.g. the worker's own install directory, which the host
            // later executes) is refused rather than left writable. Links are followed for the check.
            string resolved;
            try { resolved = Path.TrimEndingDirectorySeparator(ProcessPolicy.ResolveLinks(full)); }
            catch (SymbolicLinkLoopException ex) { throw new WorkerPolicyException(path, $"The read-only path '{path}' could not be resolved: {ex.Message}"); }
            if (IsSameOrUnder(full, root) || IsSameOrUnder(resolved, root))
                throw new WorkerPolicyException(path, $"The read-only path '{path}' is the worker root '{root}' or lies under it, so it would be writable inside the sandbox; it is refused.");
            if (!extras.Contains(full, StringComparer.Ordinal)) extras.Add(full);
        }

        var arguments = new List<string>
        {
            "--die-with-parent",
            "--new-session",
            "--unshare-all",
            "--unshare-net",
            "--cap-drop", "ALL",
            "--clearenv",
            "--setenv", "PATH", "/usr/local/bin:/usr/bin:/bin",
            "--setenv", "HOME", root,
            "--setenv", "TMPDIR", root,
            "--setenv", "DOTNET_CLI_TELEMETRY_OPTOUT", "1",
            "--setenv", "DOTNET_NOLOGO", "1",
            "--setenv", "DOTNET_EnableDiagnostics", "0",
        };
        foreach (var system in SystemPaths) arguments.AddRange(["--ro-bind-try", system, system]);
        foreach (var extra in extras) arguments.AddRange(["--ro-bind", extra, extra]);
        arguments.AddRange(["--proc", "/proc", "--dev", "/dev"]);
        // The one writable bind. Added after the read-only binds so none of them hides it.
        arguments.AddRange(["--bind", root, root]);
        arguments.AddRange(["--chdir", root, "--remount-ro", "/"]);
        arguments.AddRange([
            "--", prlimit,
            $"--nproc={policy.Limits.MaxProcesses}:{policy.Limits.MaxProcesses}",
            $"--data={policy.Limits.MaxMemoryBytes}:{policy.Limits.MaxMemoryBytes}",
            "--", workerFileName]);
        arguments.AddRange(workerArguments);
        return arguments;
    }

    static bool IsSameOrUnder(string path, string directory) =>
        string.Equals(path, directory, StringComparison.Ordinal) ||
        path.StartsWith(directory.EndsWith('/') ? directory : directory + "/", StringComparison.Ordinal);
}

/// <summary>
/// T-FIE-32: the host seams of the bwrap mode. The platform check, the environment the PATH probe
/// reads and the process launcher are injectable so tests can show a refusal starts nothing.
/// </summary>
public sealed class BwrapSandbox(
    Func<string, string?>? environment = null,
    Func<bool>? isLinux = null,
    IReadOnlyList<string>? readOnlyPaths = null,
    Func<string, IReadOnlyList<string>, IWorkerProcessLauncher>? launcherFactory = null)
{
    public const string BwrapName = "bwrap";
    public const string PrlimitName = "prlimit";

    readonly Func<string, string?> environment = environment ?? Environment.GetEnvironmentVariable;
    readonly Func<bool> isLinux = isLinux ?? OperatingSystem.IsLinux;
    readonly Func<string, IReadOnlyList<string>, IWorkerProcessLauncher> launcherFactory =
        launcherFactory ?? ((fileName, arguments) => new ProcessWorkerLauncher(fileName, arguments));

    public bool IsLinuxHost => isLinux();

    public IReadOnlyList<string> ReadOnlyPaths { get; } = readOnlyPaths ?? [];

    /// <summary>
    /// Finds an executable on PATH. As for the MXC locator, only fully qualified PATH entries are
    /// trusted and the file must have an execute bit; null when none is found.
    /// </summary>
    public string? FindOnPath(string name)
    {
        foreach (var directory in (environment("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.GetFullPath(Path.Combine(directory, name));
            if (ExternalMxcLauncherLocator.IsRunnableFile(candidate)) return candidate;
        }
        return null;
    }

    public IWorkerProcessLauncher CreateLauncher(string bwrapPath, IReadOnlyList<string> arguments) => launcherFactory(bwrapPath, arguments);
}
