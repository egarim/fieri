using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fieri.Core;

// T-FIE-30 spike: an opt-in WorkerIsolation=mxc mode that starts the worker through an external
// Microsoft Execution Containers (MXC) launcher found at runtime. No MXC code, package or network
// install is referenced. Nothing here has been verified to give OS-enforced isolation: this mode
// only hands a policy to a launcher and refuses when no launcher is present (R-SEC1). The default
// mode is unchanged and never looks for a launcher. See docs/MXC-SPIKE.md.

/// <summary>How the worker process is started.</summary>
public enum WorkerIsolation
{
    /// <summary>Unchanged behaviour: the worker starts as a plain process through <see cref="IWorkerProcessLauncher"/>.</summary>
    Default,
    /// <summary>Opt-in spike: the worker starts through an MXC launcher, or not at all.</summary>
    Mxc,
    /// <summary>T-FIE-32, opt-in and off until independent review: the worker starts under bubblewrap on Linux, or not at all.</summary>
    Bwrap,
    /// <summary>T-FIE-42, opt-in: the worker starts in a Windows Job Object with memory and process limits, or not at all. Limits, not a sandbox.</summary>
    JobObject,
    /// <summary>T-FIE-59, opt-in and unverified until independent review: the worker starts under the macOS Seatbelt sandbox, or not at all. Trusted workers only.</summary>
    Seatbelt,
    /// <summary>T-FIE-72, opt-in, owner-approved and unreviewed: the trusted worker starts in a Windows AppContainer, or not at all. Not evidence of isolation.</summary>
    AppContainer,
}

public static class WorkerIsolationSetting
{
    /// <summary>The environment variable that selects the mode, as in <c>FIERI_WORKER_ISOLATION=mxc</c>.</summary>
    public const string EnvironmentVariable = "FIERI_WORKER_ISOLATION";

    /// <summary>Unset or empty means <see cref="WorkerIsolation.Default"/>; "default", "mxc", "bwrap", "jobobject", "seatbelt" and "appcontainer" are accepted; anything else throws.</summary>
    public static WorkerIsolation Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "default" => WorkerIsolation.Default,
        "mxc" => WorkerIsolation.Mxc,
        "bwrap" => WorkerIsolation.Bwrap,
        "jobobject" => WorkerIsolation.JobObject,
        "seatbelt" => WorkerIsolation.Seatbelt,
        "appcontainer" => WorkerIsolation.AppContainer,
        _ => throw new ArgumentException($"Unknown WorkerIsolation '{value}'; expected 'default', 'mxc', 'bwrap', 'jobobject', 'seatbelt' or 'appcontainer'.", nameof(value)),
    };
}

/// <summary>Process limits Fieri asks the isolation layer to apply to the worker.</summary>
public sealed record WorkerProcessLimits(int MaxProcesses, long MaxMemoryBytes)
{
    public static WorkerProcessLimits Default { get; } = new(64, 512L * 1024 * 1024);
}

/// <summary>Thrown when a worker policy cannot be built; the message names the offending path.</summary>
public sealed class WorkerPolicyException(string path, string message) : Exception(message)
{
    public string OffendingPath { get; } = path;
}

/// <summary>
/// T-FIE-30: the worker policy Fieri builds itself. The MXC launcher's JSON policy is derived from
/// this object only (<see cref="MxcPolicy.ToJson"/>), so the launcher never sees a value Fieri did
/// not decide. Building it refuses a root with ".." segments or one that resolves through a link.
/// </summary>
public sealed record WorkerPolicy(string AllowedRoot, WorkerProcessLimits Limits, TimeSpan Timeout)
{
    public static WorkerPolicy Build(string workerRoot, WorkerExecutionOptions? options = null, WorkerProcessLimits? limits = null)
    {
        if (string.IsNullOrWhiteSpace(workerRoot) || workerRoot.Contains('\0'))
            throw new WorkerPolicyException(workerRoot ?? string.Empty, "The worker root must be a non-empty path.");
        if (workerRoot.Split('/', '\\').Contains(".."))
            throw new WorkerPolicyException(workerRoot, $"The worker root '{workerRoot}' contains a '..' segment; it is refused.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workerRoot));
        string resolved;
        try { resolved = Path.TrimEndingDirectorySeparator(ProcessPolicy.ResolveLinks(full)); }
        catch (SymbolicLinkLoopException ex) { throw new WorkerPolicyException(workerRoot, $"The worker root '{workerRoot}' could not be resolved: {ex.Message}"); }
        if (!string.Equals(resolved, full, StringComparison.Ordinal))
            throw new WorkerPolicyException(workerRoot, $"The worker root '{workerRoot}' resolves through a symbolic link (to '{resolved}'); it is refused.");
        if (!Directory.Exists(full))
            throw new WorkerPolicyException(workerRoot, $"The worker root '{workerRoot}' is not an existing directory.");

        var effectiveLimits = limits ?? WorkerProcessLimits.Default;
        if (effectiveLimits.MaxProcesses <= 0 || effectiveLimits.MaxMemoryBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits), "Worker process limits must be positive.");
        return new WorkerPolicy(full, effectiveLimits, WorkerExecutionOptions.ResolveTimeout(null, options));
    }
}

/// <summary>
/// T-FIE-30: the JSON policy Fieri hands to an MXC launcher. The shape is Fieri's own proposal and is
/// unverified against any real MXC release (docs/MXC-SPIKE.md).
/// </summary>
public static class MxcPolicy
{
    public const int SchemaVersion = 1;

    public static string ToJson(WorkerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var json = new JsonObject
        {
            ["version"] = SchemaVersion,
            ["filesystem"] = new JsonObject
            {
                ["allowedRoots"] = new JsonArray(new JsonObject { ["path"] = policy.AllowedRoot, ["access"] = "readwrite" }),
                ["denyOther"] = true,
            },
            ["network"] = new JsonObject { ["allow"] = false },
            ["process"] = new JsonObject
            {
                ["maxProcesses"] = policy.Limits.MaxProcesses,
                ["maxMemoryBytes"] = policy.Limits.MaxMemoryBytes,
            },
            ["timeoutMs"] = (long)policy.Timeout.TotalMilliseconds,
        };
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

/// <summary>An MXC launcher able to start the worker command inside a process container under a JSON policy.</summary>
public interface IMxcLauncher
{
    IWorkerProcess Start(string policyJson, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration);
}

/// <summary>Finds an MXC launcher at runtime; null when none is present.</summary>
public interface IMxcLauncherLocator
{
    IMxcLauncher? Find();
}

/// <summary>
/// Looks for an MXC launcher executable: the path in <c>FIERI_MXC_LAUNCHER</c>, else an executable
/// named <c>mxc</c> on PATH. Both the name and the command line are unverified guesses (docs/MXC-SPIKE.md).
/// </summary>
public sealed class ExternalMxcLauncherLocator(Func<string, string?>? environment = null) : IMxcLauncherLocator
{
    public const string LauncherVariable = "FIERI_MXC_LAUNCHER";
    readonly Func<string, string?> environment = environment ?? Environment.GetEnvironmentVariable;

    public IMxcLauncher? Find()
    {
        var configured = environment(LauncherVariable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string full;
            try { full = Path.GetFullPath(configured); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
            return IsRunnableFile(full) ? new ExternalMxcLauncher(full) : null;
        }

        foreach (var directory in (environment("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // Only fully qualified PATH entries are trusted. A relative entry such as "." or "bin"
            // resolves against the working directory, which can be an untrusted checkout, so a
            // planted 'mxc' file there would otherwise be run with the worker policy.
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var name in OperatingSystem.IsWindows() ? new[] { "mxc.exe" } : new[] { "mxc" })
            {
                var candidate = Path.GetFullPath(Path.Combine(directory, name));
                if (IsRunnableFile(candidate)) return new ExternalMxcLauncher(candidate);
            }
        }
        return null;
    }

    // File.Exists alone accepts a file that cannot run. On Windows there is no execute bit; on Unix
    // the file must have at least one execute bit before the locator selects it.
    internal static bool IsRunnableFile(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>
/// Runs <c>&lt;launcher&gt; run --policy &lt;file&gt; -- &lt;worker command&gt; --token &lt;token&gt;</c>.
/// The command line is an unverified guess at an MXC CLI; no real MXC run has exercised it.
/// </summary>
public sealed class ExternalMxcLauncher(string launcherPath) : IMxcLauncher
{
    public string LauncherPath { get; } = launcherPath;

    public IWorkerProcess Start(string policyJson, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        ArgumentNullException.ThrowIfNull(policyJson);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        var policyDirectory = CreatePrivateDirectory();
        try
        {
            var policyFile = WritePrivatePolicyFile(policyDirectory, policyJson);
            var launcher = new ProcessWorkerLauncher(LauncherPath, ["run", "--policy", policyFile, "--", fileName, .. arguments]);
            return new PolicyFileOwner(launcher.Start(configuration), policyDirectory);
        }
        catch
        {
            DeletePolicyDirectory(policyDirectory);
            throw;
        }
    }

    /// <summary>
    /// Creates a fresh directory under the temp path that only the current user can open
    /// (mode 0700 on Unix), so other local users cannot read the policy written inside it.
    /// </summary>
    internal static string CreatePrivateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fieri-mxc-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    /// <summary>Writes the policy as a new owner-only file (mode 0600 on Unix); never overwrites.</summary>
    internal static string WritePrivatePolicyFile(string directory, string policyJson)
    {
        var policyFile = Path.Combine(directory, "policy.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var stream = new FileStream(policyFile, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(policyJson);
        }
        return policyFile;
    }

    internal static void DeletePolicyDirectory(string policyDirectory)
    {
        try { Directory.Delete(policyDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    sealed class PolicyFileOwner(IWorkerProcess inner, string policyDirectory) : IWorkerProcess
    {
        public Stream Input => inner.Input;
        public Stream Output => inner.Output;
        public void Dispose()
        {
            try { inner.Dispose(); }
            finally { DeletePolicyDirectory(policyDirectory); }
        }
    }
}

/// <summary>The outcome of <see cref="IsolatedWorkerStarter.Start"/>: a started worker, or a refusal and no process.</summary>
public sealed record WorkerStartResult(IWorkerProcess? Worker, string? Refusal, WorkerPolicy? Policy)
{
    public bool Started => Worker is not null;
}

/// <summary>
/// T-FIE-30: starts the worker in the selected <see cref="WorkerIsolation"/> mode. Default mode calls
/// the plain launcher exactly as before and never looks for MXC. Mxc mode builds the worker policy,
/// then finds a launcher; a bad root or a missing launcher is a refusal with no process started and
/// no fallback to the plain launcher.
/// T-FIE-32: Bwrap mode refuses on a non-Linux host, then builds the worker policy, then finds bwrap
/// and prlimit; any refusal starts no process and falls back neither to the plain launcher nor to MXC.
/// T-FIE-42: JobObject mode refuses on a non-Windows host, then builds the worker policy for its
/// limits, then starts the worker in a Job Object; it never falls back to any other launch.
/// T-FIE-53: a Win32 or I/O failure creating the job or assigning the worker is a jobobject refusal
/// with no worker left running; any other exception propagates.
/// T-FIE-59: Seatbelt mode refuses on a host that is not macOS, then refuses a worker not marked
/// trusted, then builds the worker policy and starts the worker through sandbox-exec with Fieri's own
/// SBPL profile and ulimits. No refusal falls back to bwrap, MXC, a Job Object or a plain process.
/// T-FIE-72: AppContainer mode refuses on a host that is not Windows, then refuses a worker not marked
/// trusted, then builds the worker policy and starts the worker in a fresh AppContainer profile. A
/// native failure is an appcontainer refusal; any profile it created is deleted, and nothing else is
/// tried in its place.
/// </summary>
public sealed class IsolatedWorkerStarter(
    WorkerIsolation isolation,
    IWorkerProcessLauncher defaultLauncher,
    IMxcLauncherLocator mxcLocator,
    string workerFileName,
    IReadOnlyList<string> workerArguments,
    BwrapSandbox? bwrapSandbox = null,
    JobObjectIsolation? jobObjectIsolation = null,
    SeatbeltIsolation? seatbeltIsolation = null,
    AppContainerIsolation? appContainerIsolation = null)
{
    public WorkerIsolation Isolation { get; } = isolation;

    public WorkerStartResult Start(WorkerConfiguration configuration, string workerRoot, WorkerExecutionOptions? options = null, WorkerProcessLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (Isolation == WorkerIsolation.Default)
            return new WorkerStartResult(defaultLauncher.Start(configuration), null, null);

        configuration.Validate();
        if (!configuration.Enabled)
            return new WorkerStartResult(null, "The worker is disabled; enable it explicitly before starting a process.", null);

        if (Isolation == WorkerIsolation.Bwrap)
            return StartBwrap(bwrapSandbox ?? new BwrapSandbox(), configuration, workerRoot, options, limits);
        if (Isolation == WorkerIsolation.JobObject)
            return StartJobObject(jobObjectIsolation ?? new JobObjectIsolation(), configuration, workerRoot, options, limits);
        if (Isolation == WorkerIsolation.Seatbelt)
            return StartSeatbelt(seatbeltIsolation ?? new SeatbeltIsolation(), configuration, workerRoot, options, limits);
        if (Isolation == WorkerIsolation.AppContainer)
            return StartAppContainer(appContainerIsolation ?? new AppContainerIsolation(), configuration, workerRoot, options, limits);
        if (Isolation != WorkerIsolation.Mxc)
            return new WorkerStartResult(null, $"WorkerIsolation={Isolation} is not a known mode; the worker was not started.", null);

        WorkerPolicy policy;
        try { policy = WorkerPolicy.Build(workerRoot, options, limits); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=mxc refused: {ex.Message}", null); }

        var launcher = mxcLocator.Find();
        if (launcher is null)
            return new WorkerStartResult(null,
                "WorkerIsolation=mxc refused: MXC is absent (no MXC launcher was found; set " + ExternalMxcLauncherLocator.LauncherVariable +
                " or put 'mxc' on PATH). The worker was not started and Fieri does not fall back to an unisolated launch.", policy);

        return new WorkerStartResult(launcher.Start(MxcPolicy.ToJson(policy), workerFileName, workerArguments, configuration), null, policy);
    }

    WorkerStartResult StartAppContainer(AppContainerIsolation appContainer, WorkerConfiguration configuration, string workerRoot, WorkerExecutionOptions? options, WorkerProcessLimits? limits)
    {
        if (appContainer.Refusal() is { } refusal)
            return new WorkerStartResult(null, refusal, null);

        WorkerPolicy policy;
        try { policy = WorkerPolicy.Build(workerRoot, options, limits); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=appcontainer refused: {ex.Message} The worker was not started.", null); }

        try { return new WorkerStartResult(appContainer.Start(policy, workerFileName, workerArguments, configuration), null, policy); }
        catch (Exception ex) when (AppContainerIsolation.IsStartFailure(ex))
        {
            // A profile created before the failure is deleted now; the refusal still names the start failure.
            var failure = AppContainerIsolation.StartFailedRefusal(ex);
            try { appContainer.DeleteProfiles(); }
            catch (AggregateException deletion) { failure += $" The AppContainer profile could not be deleted: {deletion.InnerExceptions[0].Message}"; }
            return new WorkerStartResult(null, failure, policy);
        }
    }

    WorkerStartResult StartSeatbelt(SeatbeltIsolation seatbelt, WorkerConfiguration configuration, string workerRoot, WorkerExecutionOptions? options, WorkerProcessLimits? limits)
    {
        var decision = seatbelt.Decide();
        if (!decision.Allowed)
            return new WorkerStartResult(null, decision.Error, null);

        WorkerPolicy policy;
        try { policy = WorkerPolicy.Build(workerRoot, options, limits); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=seatbelt refused: {ex.Message} The worker was not started.", null); }

        IReadOnlyList<string> arguments;
        try { arguments = SeatbeltProfile.ToArguments(policy, workerFileName, workerArguments, seatbelt.ReadOnlyPaths, seatbelt.HomeDirectories); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=seatbelt refused: {ex.Message} The worker was not started.", policy); }

        return new WorkerStartResult(seatbelt.CreateLauncher(arguments).Start(configuration), null, policy);
    }

    WorkerStartResult StartJobObject(JobObjectIsolation jobObject, WorkerConfiguration configuration, string workerRoot, WorkerExecutionOptions? options, WorkerProcessLimits? limits)
    {
        if (!jobObject.IsWindowsHost)
            return new WorkerStartResult(null, JobObjectIsolation.NotWindowsRefusal, null);

        WorkerPolicy policy;
        try { policy = WorkerPolicy.Build(workerRoot, options, limits); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=jobobject refused: {ex.Message}", null); }

        // T-FIE-53: a Job Object that cannot be created or cannot take the worker is a refusal, not an
        // exception. Start has already ended the worker and the job; nothing falls back.
        try { return new WorkerStartResult(jobObject.Start(policy, workerFileName, workerArguments, configuration), null, policy); }
        catch (Exception ex) when (JobObjectIsolation.IsStartFailure(ex)) { return new WorkerStartResult(null, JobObjectIsolation.StartFailedRefusal(ex), policy); }
    }

    WorkerStartResult StartBwrap(BwrapSandbox sandbox, WorkerConfiguration configuration, string workerRoot, WorkerExecutionOptions? options, WorkerProcessLimits? limits)
    {
        const string noFallback = " The worker was not started and Fieri does not fall back to an unisolated or MXC launch.";
        if (!sandbox.IsLinuxHost)
            return new WorkerStartResult(null, "WorkerIsolation=bwrap refused: the host is not Linux, and bubblewrap (bwrap) runs only on Linux." + noFallback, null);

        WorkerPolicy policy;
        try { policy = WorkerPolicy.Build(workerRoot, options, limits); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=bwrap refused: {ex.Message}", null); }

        // The writable root is checked before PATH is probed, so a home-directory root is refused
        // whatever tools the host has. ToArguments repeats the check.
        try { BwrapPolicy.CheckWritableRoot(policy.AllowedRoot, sandbox.HomeDirectories); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=bwrap refused: {ex.Message}" + noFallback, policy); }

        var bwrap = sandbox.FindOnPath(BwrapSandbox.BwrapName);
        if (bwrap is null)
            return new WorkerStartResult(null, "WorkerIsolation=bwrap refused: bwrap is absent (no executable 'bwrap' on an absolute PATH entry)." + noFallback, policy);
        var prlimit = sandbox.FindOnPath(BwrapSandbox.PrlimitName);
        if (prlimit is null)
            return new WorkerStartResult(null, "WorkerIsolation=bwrap refused: prlimit is absent (no executable 'prlimit' on an absolute PATH entry), so bwrap cannot apply the process and memory limits." + noFallback, policy);

        IReadOnlyList<string> arguments;
        try { arguments = BwrapPolicy.ToArguments(policy, prlimit, workerFileName, workerArguments, sandbox.ReadOnlyPaths, sandbox.HomeDirectories); }
        catch (WorkerPolicyException ex) { return new WorkerStartResult(null, $"WorkerIsolation=bwrap refused: {ex.Message}" + noFallback, policy); }

        return new WorkerStartResult(sandbox.CreateLauncher(bwrap, arguments).Start(configuration), null, policy);
    }
}
