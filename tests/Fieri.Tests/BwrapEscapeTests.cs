using System.Diagnostics;
using Fieri.Core;
using Xunit;
using static BwrapEscapeTests;

// T-FIE-40: sandbox escape tests for WorkerIsolation=bwrap. One fake-argv test checks the bwrap
// command line on every OS (since T-FIE-64 in BwrapEscapeAnyOsTests at the end of this file, with the
// attribute check; LiveProof_CatchesWorkerThatRanWithoutSandbox is [UnixFact]). Five live tests start real bubblewrap through the real starter and check
// that a worker cannot read a host HOME file, cannot see host processes, gets no host environment
// variable, fails past the data limit and is killed at the timeout. The live tests use the one shared
// [LinuxBwrapFact] attribute, which skips only off Linux, with the reason stated. On Linux they always
// run. Where bwrap cannot create a sandbox (no user namespaces on the host), a live test does not skip:
// it proves that the worker never ran without the sandbox (bwrap refused with its namespace error, and
// not one command of the worker ran, sandboxed or not). Any other failure fails the test. They check
// only the cases listed here; they do not prove that no other escape exists. See docs/SANDBOX-ESCAPE-TESTS.md.

/// <summary>
/// T-FIE-40: the one skip attribute for live bubblewrap tests. It skips only when the host is not Linux,
/// with the reason stated. On Linux it never skips, whatever the host allows.
/// </summary>
public sealed class LinuxBwrapFactAttribute : LinuxFactAttribute
{
    public new const string NotLinuxReason = "Skipped: the host is not Linux. Live bubblewrap (bwrap) sandbox tests run only on Linux.";

    // T-FIE-64: a [LinuxFact] (PlatformFacts.cs) with its own, bwrap-specific reason.
    public LinuxBwrapFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = NotLinuxReason;
    }

    /// <summary>True when bwrap's error says it could not create a (user) namespace.</summary>
    public static bool IsNoUserNamespace(string bwrapError) =>
        bwrapError.Contains("bwrap", StringComparison.Ordinal) &&
        (bwrapError.Contains("namespace", StringComparison.OrdinalIgnoreCase) ||
         bwrapError.Contains("uid map", StringComparison.OrdinalIgnoreCase) ||
         bwrapError.Contains("unshare", StringComparison.OrdinalIgnoreCase));
}

public sealed class BwrapEscapeTests
{
    internal static readonly WorkerConfiguration Enabled = new(true, "t-fie-40");

    internal sealed class TempDirectory : IDisposable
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

    internal sealed class CountingLauncher : IWorkerProcessLauncher
    {
        public int Calls;
        public IWorkerProcess Start(WorkerConfiguration configuration) { Calls++; return new FakeWorkerProcess(); }
    }

    internal sealed class NoMxc : IMxcLauncherLocator
    {
        public int Lookups;
        public IMxcLauncher? Find() { Lookups++; return null; }
    }

    static readonly string[] BindFlags = ["--bind", "--bind-try", "--ro-bind", "--ro-bind-try", "--dev-bind", "--dev-bind-try"];

    /// <summary>Every (source, destination) bind in the bwrap options, before the first "--".</summary>
    internal static List<(string Source, string Destination)> Binds(IReadOnlyList<string> argv)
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

    internal static void AssertNoHomeBindAndIsolationFlags(IReadOnlyList<string> argv, IEnumerable<string> homes, string workerRoot)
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

    // AC7 (every OS but Windows, fake bwrap): the fail-closed proof the live tests fall back to on a host
    // without user namespaces cannot be met by a worker that ran without the sandbox. A fake bwrap that
    // runs the worker's first command on the host and then reports the namespace error is caught; one that
    // only reports the error (runs nothing) passes; one that fails for another reason is caught too.
    [UnixFact]
    public void LiveProof_CatchesWorkerThatRanWithoutSandbox()
    {
        using var root = new TempDirectory();
        using var tools = new TempDirectory();
        var marker = Live.RanMarker(root.Path);
        const string error = "bwrap: No permissions to create new namespace, likely because the kernel does not allow non-privileged user namespaces.";
        string Fake(string name, string body)
        {
            var file = Path.Combine(tools.Path, name);
            File.WriteAllText(file, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return file;
        }

        var refuses = Fake("refuses", $"echo '{error}' >&2; exit 1");
        var run = Live.Execute(root.Path, refuses, []);
        Assert.False(run.Sandboxed);

        var ranOnHost = Fake("ran-on-host", $": > '{marker}'; echo '{error}' >&2; exit 1");
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Live.Execute(root.Path, ranOnHost, []));
        File.Delete(marker);

        var otherFailure = Fake("other-failure", "echo 'bwrap: Can'\\''t find source path /opt/x: No such file or directory' >&2; exit 1");
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Live.Execute(root.Path, otherFailure, []));

        var exitedZero = Fake("exited-zero", $"echo '{error}' >&2; exit 0");
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Live.Execute(root.Path, exitedZero, []));
    }

    // ---- Live tests: real bubblewrap, real starter. Skipped only off Linux. ----

    /// <summary>
    /// One run of bwrap. <see cref="Sandboxed"/> is true when the worker ran inside the sandbox. When it
    /// is false, <see cref="Live.Execute"/> has already proved that the worker never ran at all.
    /// </summary>
    sealed record LiveRun(bool Sandboxed, int ExitCode, string Output);

    static class Live
    {
        const string Setup = "Run the live bubblewrap escape tests on a Linux host where bwrap and prlimit are on PATH and bwrap can create user namespaces.";

        /// <summary>The file the worker creates first in its root; it exists only if the worker ran.</summary>
        public static string RanMarker(string workerRoot) => Path.Combine(workerRoot, ".fieri-t-fie-40-worker-ran");

        /// <summary>
        /// The bwrap path and the exact argv the real starter builds for '<paramref name="shell"/> -c script'.
        /// The script first creates <see cref="RanMarker"/>. The starter must not start anything
        /// outside bwrap: neither the plain launcher nor MXC is touched.
        /// </summary>
        public static (string Bwrap, IReadOnlyList<string> Arguments) Command(string workerRoot, string shell, string script, WorkerProcessLimits? limits = null)
        {
            string? bwrap = null;
            IReadOnlyList<string>? arguments = null;
            var sandbox = new BwrapSandbox(launcherFactory: (file, argv) => { bwrap = file; arguments = argv; return new CountingLauncher(); });
            var plain = new CountingLauncher();
            var mxc = new NoMxc();
            var marker = RanMarker(workerRoot);
            var starter = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, shell, ["-c", $"exec 2>&1; : > '{marker}'; " + script, "sandboxed"], sandbox);
            var result = starter.Start(Enabled, workerRoot, null, limits);
            Assert.True(result.Started, $"The bwrap sandbox could not be started: {result.Refusal} {Setup}");
            Assert.Equal(0, plain.Calls);
            Assert.Equal(0, mxc.Lookups);
            Assert.EndsWith("/" + BwrapSandbox.BwrapName, bwrap);
            return (bwrap!, arguments!);
        }

        /// <summary>
        /// Runs bwrap with the argv and returns its exit code and everything it printed. If the worker
        /// did not run in the sandbox, this proves that it did not run at all: bwrap exited non-zero with
        /// its own "cannot create a namespace" error, and the worker's first command never happened.
        /// Any other way of not running fails the test.
        /// </summary>
        public static LiveRun Execute(string workerRoot, string bwrap, IReadOnlyList<string> arguments)
        {
            var marker = RanMarker(workerRoot);
            Assert.False(File.Exists(marker), "The worker-ran marker exists before the run.");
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

            // Every live script prints SANDBOX-STARTED right after creating the marker.
            if (output.Contains("SANDBOX-STARTED", StringComparison.Ordinal))
            {
                Assert.True(File.Exists(marker), "The worker printed SANDBOX-STARTED but its marker is missing.");
                return new LiveRun(true, process.ExitCode, output);
            }

            AssertNeverRan(workerRoot, process.ExitCode, output);
            return new LiveRun(false, process.ExitCode, output);
        }

        /// <summary>The fail-closed proof: bwrap refused for lack of namespaces, and no worker command ran.</summary>
        public static void AssertNeverRan(string workerRoot, int exitCode, string bwrapOutput)
        {
            Assert.NotEqual(0, exitCode);
            Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace(bwrapOutput),
                $"bwrap did not run the worker, and not because it cannot create a namespace (exit {exitCode}): {bwrapOutput.Trim()} {Setup}");
            Assert.False(File.Exists(RanMarker(workerRoot)), "bwrap failed, yet the worker's first command ran: it ran without the sandbox.");
            Assert.DoesNotContain("SANDBOX-STARTED", bwrapOutput);
            Assert.DoesNotContain("DONE", bwrapOutput);
            Console.WriteLine($"T-FIE-40: bwrap cannot create a sandbox on this host, so the escape itself was not exercised; " +
                $"proved instead that the worker never ran without it. bwrap said: {bwrapOutput.Trim()}");
        }

        /// <summary>Runs the script in the sandbox (or proves it never ran) and returns the run.</summary>
        public static LiveRun Run(string workerRoot, string script, WorkerProcessLimits? limits = null)
        {
            var (bwrap, arguments) = Command(workerRoot, "/bin/sh", script, limits);
            return Execute(workerRoot, bwrap, arguments);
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

            Assert.DoesNotContain("READ-SUCCEEDED", run.Output);
            Assert.DoesNotContain(secret, run.Output);
            if (!run.Sandboxed) return; // proved: the worker never ran, so it read nothing
            Assert.Contains("READ-FAILED", run.Output);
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

        var processes = run.Output.Split('\n')
            .Where(l => l.StartsWith("PID ", StringComparison.Ordinal))
            .Select(l => l[4..].Trim().Split(' ', 2))
            .Select(p => (Pid: int.Parse(p[0]), Name: p.Length > 1 ? p[1] : string.Empty))
            .ToList();
        Assert.DoesNotContain(processes, p => p.Pid == hostPid);
        if (!run.Sandboxed) { Assert.Empty(processes); return; } // proved: the worker never ran, so it listed nothing
        Assert.Contains("DONE", run.Output);
        Assert.NotEmpty(processes);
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

            Assert.DoesNotContain(name, run.Output);
            Assert.DoesNotContain(value, run.Output);
            if (!run.Sandboxed) return; // proved: the worker never ran, so it received nothing
            Assert.Contains("DONE", run.Output);
            Assert.Contains("PATH=", run.Output); // the worker did print its environment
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

        const long over = 4 * limit;
        var run = Live.Run(root.Path, Fill(over), limits);

        var completed = run.ExitCode == 0 && run.Output.Contains($"FILLED {over}", StringComparison.Ordinal);
        Assert.False(completed, $"The worker filled {over} bytes under a data limit of {limit} bytes and completed: {run.Output.Trim()}");
        Assert.DoesNotContain($"FILLED {over}", run.Output);
        if (!run.Sandboxed) return; // proved: the worker never ran, so it filled nothing

        File.Delete(Live.RanMarker(root.Path));
        var small = Live.Run(root.Path, Fill(1024 * 1024), limits);
        Assert.True(small.Sandboxed);
        Assert.Equal(0, small.ExitCode);
        Assert.Contains("FILLED 1048576", small.Output);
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

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"The call took {clock.Elapsed}, more than 20 seconds.");
        if (result.Status != WorkerCallStatus.TimedOut)
        {
            // bwrap exited before the timeout. That is acceptable only if the sandbox cannot be created
            // here and the worker never ran: run the same argv directly to get bwrap's error.
            Assert.Equal(WorkerCallStatus.Completed, result.Status);
            Assert.NotEqual(0, result.ExitCode);
            Assert.False(File.Exists(Live.RanMarker(root.Path)), "bwrap exited early, yet the worker's first command ran.");
            Assert.Empty(Holders(marker));
            var direct = Live.Execute(root.Path, bwrap, arguments);
            Assert.False(direct.Sandboxed, $"bwrap exited before the timeout with exit {result.ExitCode}, yet it can run the worker: {direct.Output.Trim()}");
            Assert.False(IsAlive(result.ProcessId), $"The bwrap process {result.ProcessId} is still alive.");
            Assert.Empty(Holders(marker));
            return;
        }

        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.True(clock.Elapsed >= timeout - TimeSpan.FromMilliseconds(100), $"Returned after {clock.Elapsed}, before the {timeout} timeout.");
        Assert.True(File.Exists(Live.RanMarker(root.Path)), "The call timed out, but the worker never started in the sandbox.");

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

// T-FIE-64: the tests of this file that assert on every OS. They moved here unchanged from the class
// above, which holds only OS-bound tests ([LinuxFact], [UnixFact], [WindowsFact] or [MacFact]), so they
// keep running on every host.
public sealed class BwrapEscapeAnyOsTests
{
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

    // AC7 (every OS): the shared skip attribute skips off Linux with a reason that names Linux and bwrap,
    // and never skips on Linux, so it cannot be used to disable the live tests there. Every live test in
    // this class carries it, and no other skip mechanism is used here.
    [Fact]
    public void LinuxBwrapFact_SkipsOnlyOffLinux()
    {
        var skip = new LinuxBwrapFactAttribute().Skip;
        if (OperatingSystem.IsLinux())
            Assert.Null(skip);
        else
        {
            Assert.Equal(LinuxBwrapFactAttribute.NotLinuxReason, skip);
            Assert.Contains("Linux", skip);
            Assert.Contains("bwrap", skip);
        }

        string[] live = [nameof(BwrapEscapeTests.Worker_CannotReadHostHomeFile), nameof(BwrapEscapeTests.Worker_SeesNoHostProcesses), nameof(BwrapEscapeTests.Worker_GetsNoHostEnvironmentVariables),
            nameof(BwrapEscapeTests.Worker_FailsPastDataLimit), nameof(BwrapEscapeTests.Worker_KilledAtTimeout)];
        foreach (var name in live)
        {
            var method = typeof(BwrapEscapeTests).GetMethod(name)!;
            var facts = method.GetCustomAttributes(typeof(FactAttribute), inherit: true);
            Assert.Single(facts);
            Assert.IsType<LinuxBwrapFactAttribute>(facts[0]);
            Assert.Equal(skip, ((FactAttribute)facts[0]).Skip);
        }

        Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: No permissions to create new namespace, likely because the kernel does not allow non-privileged user namespaces."));
        Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: setting up uid map: Permission denied"));
        Assert.False(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: execvp /usr/bin/prlimit: No such file or directory"));
        Assert.False(LinuxBwrapFactAttribute.IsNoUserNamespace("bwrap: Can't find source path /opt/x: No such file or directory"));
        Assert.False(LinuxBwrapFactAttribute.IsNoUserNamespace(string.Empty));
    }
}
