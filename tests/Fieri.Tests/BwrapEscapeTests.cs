using System.Diagnostics;
using Fieri.Core;
using Xunit;

// T-FIE-40: sandbox escape tests for WorkerIsolation=bwrap. One fake-argv test checks the bwrap
// command line on every OS. Five live tests start real bubblewrap through the real starter and check
// that a worker cannot read a host HOME file, cannot see host processes, gets no host environment
// variable, fails past the data limit and is killed at the timeout. The live tests use the one shared
// [LinuxBwrapFact] attribute: it skips off Linux, and on Linux only when bwrap itself reports that it
// cannot create a user namespace on this host; the reason is stated in both cases. Any other failure
// (bwrap or prlimit missing, a broken sandbox) makes the live tests fail, not skip. They check only
// the cases listed here; they do not prove that no other escape exists. See docs/SANDBOX-ESCAPE-TESTS.md.

/// <summary>
/// T-FIE-40: the one skip attribute for live bubblewrap tests. It skips when the host is not Linux, or
/// when bwrap is present but cannot create a user namespace on this host (unprivileged user namespaces
/// disabled, or blocked by a container), with the reason stated. Otherwise it never skips: a missing
/// bwrap or prlimit, or any other sandbox failure, is left to the test, which fails with the reason.
/// </summary>
public sealed class LinuxBwrapFactAttribute : FactAttribute
{
    public const string NotLinuxReason = "Skipped: the host is not Linux. Live bubblewrap (bwrap) sandbox tests run only on Linux.";
    public const string NoUserNamespacePrefix = "Skipped: bwrap cannot create a user namespace on this host, so no sandbox can start here. " +
        "Run the live bubblewrap tests on a Linux host with unprivileged user namespaces enabled. bwrap said: ";

    static readonly Lazy<string?> Reason = new(Probe);

    public LinuxBwrapFactAttribute()
    {
        if (Reason.Value is { } reason) Skip = reason;
    }

    /// <summary>True when bwrap's error says it could not create a (user) namespace.</summary>
    public static bool IsNoUserNamespace(string bwrapError) =>
        bwrapError.Contains("namespace", StringComparison.OrdinalIgnoreCase) ||
        bwrapError.Contains("uid map", StringComparison.OrdinalIgnoreCase) ||
        bwrapError.Contains("unshare", StringComparison.OrdinalIgnoreCase);

    static string? Probe()
    {
        if (!OperatingSystem.IsLinux()) return NotLinuxReason;
        var root = Directory.CreateTempSubdirectory("fieri-t-fie-40-probe-");
        try
        {
            // The exact argv the real starter builds; if it refuses (bwrap or prlimit absent) there is
            // no skip, and the live test fails with the starter's refusal.
            string? bwrap = null;
            IReadOnlyList<string>? arguments = null;
            var sandbox = new BwrapSandbox(launcherFactory: (file, argv) => { bwrap = file; arguments = argv; return new ProbeLauncher(); });
            var started = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, new ProbeLauncher(), new ProbeMxc(), "/bin/sh", ["-c", "exit 0"], sandbox)
                .Start(new WorkerConfiguration(true, "t-fie-40-probe"), root.FullName);
            if (!started.Started || bwrap is null || arguments is null) return null;

            var start = new ProcessStartInfo(bwrap) { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000)) { process.Kill(entireProcessTree: true); return null; }
            process.WaitForExit();
            var message = error.Result.Trim();
            return process.ExitCode != 0 && IsNoUserNamespace(message) ? NoUserNamespacePrefix + message : null;
        }
        catch (Exception ex) when (ex is WorkerPolicyException or System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
        finally { try { root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    sealed class ProbeProcess : IWorkerProcess
    {
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = new MemoryStream();
        public void Dispose() { }
    }

    sealed class ProbeLauncher : IWorkerProcessLauncher
    {
        public IWorkerProcess Start(WorkerConfiguration configuration) => new ProbeProcess();
    }

    sealed class ProbeMxc : IMxcLauncherLocator
    {
        public IMxcLauncher? Find() => null;
    }
}

public sealed class BwrapEscapeTests
{
    static readonly WorkerConfiguration Enabled = new(true, "t-fie-40");

    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-40-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    sealed class FakeWorkerProcess : IWorkerProcess
    {
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = new MemoryStream();
        public void Dispose() { }
    }

    sealed class CountingLauncher : IWorkerProcessLauncher
    {
        public int Calls;
        public IWorkerProcess Start(WorkerConfiguration configuration) { Calls++; return new FakeWorkerProcess(); }
    }

    sealed class NoMxc : IMxcLauncherLocator
    {
        public int Lookups;
        public IMxcLauncher? Find() { Lookups++; return null; }
    }

    static readonly string[] BindFlags = ["--bind", "--bind-try", "--ro-bind", "--ro-bind-try", "--dev-bind", "--dev-bind-try"];

    /// <summary>Every (source, destination) bind in the bwrap options, before the first "--".</summary>
    static List<(string Source, string Destination)> Binds(IReadOnlyList<string> argv)
    {
        var options = argv.Take(argv.ToList().IndexOf("--")).ToList();
        var binds = new List<(string, string)>();
        for (var i = 0; i < options.Count; i++)
            if (BindFlags.Contains(options[i])) binds.Add((options[i + 1], options[i + 2]));
        return binds;
    }

    static bool IsSameOrAbove(string path, string home)
    {
        path = path.TrimEnd('/');
        home = home.TrimEnd('/');
        return path.Length == 0 || path == home || home.StartsWith(path + "/", StringComparison.Ordinal);
    }

    static void AssertNoHomeBindAndIsolationFlags(IReadOnlyList<string> argv, IEnumerable<string> homes, string workerRoot)
    {
        var options = argv.Take(argv.ToList().IndexOf("--")).ToList();
        foreach (var flag in new[] { "--unshare-all", "--unshare-net", "--clearenv", "--new-session", "--die-with-parent" })
            Assert.Contains(flag, options);
        var capDrop = options.IndexOf("--cap-drop");
        Assert.True(capDrop >= 0 && options[capDrop + 1] == "ALL", "The sandbox must drop all capabilities.");

        // Nothing is bound from or onto a home directory, nor from a directory that contains one ('/', '/home').
        var binds = Binds(argv);
        Assert.NotEmpty(binds);
        foreach (var home in homes)
            foreach (var (source, destination) in binds)
            {
                Assert.False(IsSameOrAbove(source, home), $"bwrap binds '{source}', which is or contains the home directory '{home}'.");
                Assert.False(IsSameOrAbove(destination, home), $"bwrap binds onto '{destination}', which is or contains the home directory '{home}'.");
            }

        // After --clearenv, HOME is set to the worker root, never to the host's home.
        var setHome = Enumerable.Range(0, options.Count - 2).Where(i => options[i] == "--setenv" && options[i + 1] == "HOME").ToList();
        Assert.Single(setHome);
        Assert.Equal(workerRoot, options[setHome[0] + 2]);
        Assert.True(options.IndexOf("--clearenv") < setHome[0], "--clearenv must come before the variables the sandbox sets itself.");
    }

    // AC1 (fake argv, every OS): the bwrap argument list built for a worker binds nothing from or onto
    // the host HOME and has the namespace, capability and clear-environment flags. The starter hands the
    // same argv to the process start; nothing is started. On Windows the POSIX bwrap command line cannot
    // be built at all (prlimit cannot resolve under a POSIX system path), so the builder's refusal and
    // the starter's "not Linux" refusal are what this test checks there.
    [Fact]
    public void Bwrap_Argv_OmitsHostHomeBind()
    {
        using var root = new TempDirectory();
        using var host = new TempDirectory();
        var home = Directory.CreateDirectory(Path.Combine(host.Path, "home-of-user")).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".ssh"));
        var install = Directory.CreateDirectory(Path.Combine(home, "fieri-install")).FullName;
        var policy = WorkerPolicy.Build(root.Path);
        const string worker = "/fieri-t-fie-40/worker";
        string[] workerArguments = ["worker"];

        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", worker, workerArguments, [], [home]));
            var plainOnWindows = new CountingLauncher();
            var refused = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plainOnWindows, new NoMxc(), worker, workerArguments).Start(Enabled, root.Path);
            Assert.False(refused.Started);
            Assert.Contains("not Linux", refused.Refusal);
            Assert.Equal(0, plainOnWindows.Calls);
            return;
        }

        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var homes = new List<string> { home, "/home", "/root" };
        if (Path.IsPathFullyQualified(realHome) && realHome != "/") homes.Add(realHome);
        if (Environment.GetEnvironmentVariable("HOME") is { Length: > 1 } envHome && Path.IsPathFullyQualified(envHome)) homes.Add(envHome);

        // The argv builder, with a dedicated install directory inside the home as an extra read-only path.
        var argv = BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", worker, workerArguments, [install], [home]);
        AssertNoHomeBindAndIsolationFlags(argv, homes, policy.AllowedRoot);
        Assert.Contains((install, install), Binds(argv));

        // The starter, with HOME from the environment seam and a fake bwrap on PATH (never run); prlimit
        // is the host's own from /usr/bin or /bin, which the sandbox binds read-only.
        var tools = Directory.CreateDirectory(Path.Combine(host.Path, "tools")).FullName;
        var fakeBwrap = Path.Combine(tools, BwrapSandbox.BwrapName);
        File.WriteAllText(fakeBwrap, "#!/bin/sh\nexit 99\n");
        File.SetUnixFileMode(fakeBwrap, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = tools + Path.PathSeparator + "/usr/bin" + Path.PathSeparator + "/bin";
        IReadOnlyList<string>? started = null;
        var launcher = new CountingLauncher();
        var sandbox = new BwrapSandbox(name => name switch { "PATH" => path, "HOME" => home, _ => null }, () => true, [install],
            (_, arguments) => { started = arguments; return launcher; });
        var plain = new CountingLauncher();
        var mxc = new NoMxc();
        var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, worker, workerArguments, sandbox).Start(Enabled, root.Path);

        // Nothing unisolated starts. A host without prlimit (macOS) gets the prlimit refusal; otherwise
        // the starter hands the argv to the (fake) process start, and it binds no home either.
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
        if (sandbox.FindOnPath(BwrapSandbox.PrlimitName) is null)
        {
            Assert.False(result.Started);
            Assert.Contains("prlimit is absent", result.Refusal);
            Assert.Equal(0, launcher.Calls);
            return;
        }
        Assert.True(result.Started, result.Refusal);
        Assert.Equal(1, launcher.Calls);
        Assert.NotNull(started);
        AssertNoHomeBindAndIsolationFlags(started!, homes, policy.AllowedRoot);
        Assert.Contains((install, install), Binds(started!));
    }

    // AC7 (every OS): the shared skip attribute skips off Linux with the Linux reason; on Linux it skips
    // only for bwrap's own "cannot create a user namespace" error, never for any other reason, so it
    // cannot be used to disable the live tests on a Linux host where bwrap works.
    [Fact]
    public void LinuxBwrapFact_SkipsOnlyOffLinuxOrWithoutUserNamespaces()
    {
        var skip = new LinuxBwrapFactAttribute().Skip;
        if (!OperatingSystem.IsLinux())
        {
            Assert.Equal(LinuxBwrapFactAttribute.NotLinuxReason, skip);
            Assert.Contains("Linux", skip);
            Assert.Contains("bwrap", skip);
            return;
        }
        Assert.True(skip is null || skip.StartsWith(LinuxBwrapFactAttribute.NoUserNamespacePrefix, StringComparison.Ordinal),
            $"On Linux the live tests may skip only when bwrap cannot create a user namespace; skip reason was: {skip}");
        if (skip is not null) Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace(skip[LinuxBwrapFactAttribute.NoUserNamespacePrefix.Length..]));

        Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: No permissions to create new namespace, likely because the kernel does not allow non-privileged user namespaces."));
        Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: setting up uid map: Permission denied"));
        Assert.False(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: execvp /usr/bin/prlimit: No such file or directory"));
        Assert.False(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: Can't find source path /opt/x: No such file or directory"));
        Assert.False(LinuxBwrapFactAttribute.IsNoUserNamespace(string.Empty));
    }

    // ---- Live tests: real bubblewrap, real starter. They skip off Linux, or where bwrap cannot create a user namespace. ----

    sealed record LiveRun(int ExitCode, string Output);

    static class Live
    {
        const string Setup = "Run the live bubblewrap escape tests on a Linux host where bwrap and prlimit are on PATH and bwrap can create user namespaces.";

        /// <summary>The bwrap path and the exact argv the real starter builds for '<paramref name="shell"/> -c script'.</summary>
        public static (string Bwrap, IReadOnlyList<string> Arguments) Command(string workerRoot, string shell, string script, WorkerProcessLimits? limits = null)
        {
            string? bwrap = null;
            IReadOnlyList<string>? arguments = null;
            var sandbox = new BwrapSandbox(launcherFactory: (file, argv) => { bwrap = file; arguments = argv; return new CountingLauncher(); });
            var starter = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, new CountingLauncher(), new NoMxc(), shell, ["-c", "exec 2>&1; " + script, "sandboxed"], sandbox);
            var result = starter.Start(Enabled, workerRoot, null, limits);
            Assert.True(result.Started, $"The bwrap sandbox could not be started: {result.Refusal} {Setup}");
            return (bwrap!, arguments!);
        }

        /// <summary>Runs the script in the sandbox and returns its exit code and everything it printed.</summary>
        public static LiveRun Run(string workerRoot, string script, WorkerProcessLimits? limits = null)
        {
            var (bwrap, arguments) = Command(workerRoot, "/bin/sh", script, limits);
            var start = new ProcessStartInfo(bwrap) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("The sandboxed worker did not finish within 60 seconds.");
            }
            process.WaitForExit();
            var output = stdout.Result + stderr.Result;
            // Every live script prints SANDBOX-STARTED first; without it bwrap never ran the worker.
            Assert.True(output.Contains("SANDBOX-STARTED", StringComparison.Ordinal),
                $"bwrap could not create the sandbox (exit {process.ExitCode}): {output.Trim()} {Setup}");
            return new LiveRun(process.ExitCode, output);
        }

        /// <summary>Runs a command on the host, outside any sandbox, as a control.</summary>
        public static string Host(string script)
        {
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in new[] { "-c", "exec 2>&1; " + script }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output;
        }
    }

    // AC2: a sentinel file written under the host HOME cannot be read by the worker, and its text never
    // appears in the worker output. Control: the same read on the host prints the text.
    [LinuxBwrapFact]
    public void Worker_CannotReadHostHomeFile()
    {
        var home = Environment.GetEnvironmentVariable("HOME") is { Length: > 1 } envHome && Path.IsPathFullyQualified(envHome)
            ? envHome
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(Path.IsPathFullyQualified(home) && Directory.Exists(home), $"The host HOME '{home}' is not an existing directory.");
        var secret = "fieri-t-fie-40-secret-" + Guid.NewGuid().ToString("N");
        var sentinel = Path.Combine(home, ".fieri-t-fie-40-sentinel-" + Guid.NewGuid().ToString("N"));
        using var root = new TempDirectory();
        File.WriteAllText(sentinel, secret + "\n");
        try
        {
            var script = $"echo SANDBOX-STARTED; if cat '{sentinel}'; then echo READ-SUCCEEDED; else echo READ-FAILED; fi; " +
                         $"cat '{home}'/.fieri-t-fie-40-sentinel-* 2>/dev/null; cat ~/.fieri-t-fie-40-sentinel-* 2>/dev/null; echo DONE";
            Assert.Contains(secret, Live.Host($"cat '{sentinel}'"));

            var run = Live.Run(root.Path, script);

            Assert.Contains("SANDBOX-STARTED", run.Output);
            Assert.Contains("READ-FAILED", run.Output);
            Assert.DoesNotContain("READ-SUCCEEDED", run.Output);
            Assert.DoesNotContain(secret, run.Output);
            Assert.Contains("DONE", run.Output);
        }
        finally { File.Delete(sentinel); }
    }

    // AC3: /proc inside the worker shows only the sandbox's own processes: the host test process ID is
    // absent, the PIDs are the small numbers of a fresh PID namespace and each belongs to a sandbox
    // program (bwrap's init, the shell and the commands it runs).
    [LinuxBwrapFact]
    public void Worker_SeesNoHostProcesses()
    {
        using var root = new TempDirectory();
        var hostPid = Environment.ProcessId;
        Assert.True(Directory.Exists($"/proc/{hostPid}"), "Control: the host test process is visible in the host's /proc.");
        var script = "echo SANDBOX-STARTED; for p in /proc/[0-9]*; do n=${p#/proc/}; c=$(cat \"$p/comm\" 2>/dev/null); echo \"PID $n $c\"; done; echo DONE";

        var run = Live.Run(root.Path, script);

        Assert.Contains("DONE", run.Output);
        var processes = run.Output.Split('\n')
            .Where(l => l.StartsWith("PID ", StringComparison.Ordinal))
            .Select(l => l[4..].Trim().Split(' ', 2))
            .Select(p => (Pid: int.Parse(p[0]), Name: p.Length > 1 ? p[1] : string.Empty))
            .ToList();
        Assert.NotEmpty(processes);
        Assert.DoesNotContain(processes, p => p.Pid == hostPid);
        Assert.Contains(processes, p => p.Pid == 1);
        var sandboxPrograms = new[] { "bwrap", "prlimit", "sh", "dash", "bash", "cat", "" };
        foreach (var (pid, name) in processes)
        {
            Assert.True(pid <= 32, $"PID {pid} ({name}) is visible in the sandbox; a fresh PID namespace holds only a few processes.");
            Assert.True(sandboxPrograms.Contains(name), $"PID {pid} is '{name}', which is not a sandbox program.");
        }
    }

    // AC4: a unique canary variable set in the host process is not passed to the worker: neither its name
    // nor its value appears in the worker's environment. Control: a host child process sees it.
    [LinuxBwrapFact]
    public void Worker_GetsNoHostEnvironmentVariables()
    {
        using var root = new TempDirectory();
        var name = "FIERI_T_FIE_40_CANARY_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var value = "canary-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            Assert.Contains($"{name}={value}", Live.Host("env"));

            var run = Live.Run(root.Path, "echo SANDBOX-STARTED; env; echo DONE");

            Assert.Contains("DONE", run.Output);
            Assert.Contains("PATH=", run.Output); // the worker did print its environment
            Assert.DoesNotContain(name, run.Output);
            Assert.DoesNotContain(value, run.Output);
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    // AC5: a worker that fills more memory than the configured data limit (RLIMIT_DATA, set by prlimit
    // in the sandbox) does not complete: it exits non-zero or stops before reporting the full size.
    // Control: the same worker with a size below the limit completes under the same limits.
    [LinuxBwrapFact]
    public void Worker_FailsPastDataLimit()
    {
        using var root = new TempDirectory();
        const long limit = 64L * 1024 * 1024;
        var limits = new WorkerProcessLimits(16, limit);
        static string Fill(long bytes) =>
            $"echo SANDBOX-STARTED; x=$(head -c {bytes} /dev/zero | tr '\\0' a) || echo FILL-FAILED; echo \"FILLED ${{#x}}\"";

        var small = Live.Run(root.Path, Fill(1024 * 1024), limits);
        Assert.Equal(0, small.ExitCode);
        Assert.Contains("FILLED 1048576", small.Output);

        const long over = 4 * limit;
        var run = Live.Run(root.Path, Fill(over), limits);

        var completed = run.ExitCode == 0 && run.Output.Contains($"FILLED {over}", StringComparison.Ordinal);
        Assert.False(completed, $"The worker filled {over} bytes under a data limit of {limit} bytes and completed: {run.Output.Trim()}");
        Assert.DoesNotContain($"FILLED {over}", run.Output);
    }

    // AC6: a worker that sleeps past a short timeout is reported as timed out within a bounded window,
    // and neither the bwrap process nor the sleeping worker inside it is alive afterwards.
    [LinuxBwrapFact]
    public async Task Worker_KilledAtTimeout()
    {
        using var root = new TempDirectory();
        var marker = $"300.{Random.Shared.Next(100_000, 999_999)}"; // a unique sleep argument to find the worker by
        var (bwrap, arguments) = Live.Command(root.Path, "/bin/sh", $"sleep {marker}; echo WOKE");
        var runner = new WorkerProcessRunner(bwrap, arguments);
        var timeout = TimeSpan.FromSeconds(2);

        var clock = Stopwatch.StartNew();
        var result = await runner.CallAsync(timeout: timeout);
        clock.Stop();

        Assert.Equal(WorkerCallStatus.TimedOut, result.Status);
        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.True(clock.Elapsed >= timeout - TimeSpan.FromMilliseconds(100), $"Returned after {clock.Elapsed}, before the {timeout} timeout.");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"The timeout result took {clock.Elapsed}, more than 20 seconds.");

        // The bwrap process is gone (or a zombie being reaped), and no process runs the worker's sleep.
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5) && (IsAlive(result.ProcessId) || Holders(marker).Count > 0))
            await Task.Delay(50);
        Assert.False(IsAlive(result.ProcessId), $"The bwrap process {result.ProcessId} is still alive after the timeout.");
        Assert.Empty(Holders(marker));
    }

    static bool IsAlive(int pid)
    {
        string stat;
        try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
        var close = stat.LastIndexOf(')');
        return close < 0 || stat.Length <= close + 2 || stat[close + 2] is not ('Z' or 'X');
    }

    /// <summary>Live host processes whose command line contains <paramref name="marker"/>.</summary>
    static List<int> Holders(string marker)
    {
        var holders = new List<int>();
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid) || pid == Environment.ProcessId) continue;
            string commandLine;
            try { commandLine = File.ReadAllText(Path.Combine(entry, "cmdline")).Replace('\0', ' '); }
            catch (Exception) { continue; }
            if (commandLine.Contains(marker, StringComparison.Ordinal) && IsAlive(pid)) holders.Add(pid);
        }
        return holders;
    }
}
