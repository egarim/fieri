using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Fieri.Core;
using Xunit;
using static BwrapWorkerIsolationTests;

// T-FIE-32: the opt-in WorkerIsolation=bwrap mode. The argv and refusal tests use fakes. Since T-FIE-64
// the argv tests, which build POSIX paths, are [UnixFact]; the refusal, default and CLI tests run on every
// host, in BwrapWorkerIsolationAnyOsTests at the end of this file. The three sandbox tests start real bubblewrap and run only on a Linux host where bwrap
// can create its namespaces; elsewhere they report as skipped with the reason, and are recorded as not
// run in docs/IMPLEMENTATION-STATUS.md. The mode is off by default until independent review (R-SEC1).
public sealed class BwrapWorkerIsolationTests
{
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

    internal sealed class CountingMxcLocator : IMxcLauncherLocator
    {
        public int Lookups;
        public IMxcLauncher? Find() { Lookups++; return null; }
    }

    /// <summary>Stands in for every process start: it records the bwrap path and argv and starts nothing.</summary>
    internal sealed class RecordingFactory
    {
        public int Calls;
        public CountingLauncher Launcher { get; } = new();
        public string? FileName;
        public IReadOnlyList<string>? Arguments;
        public IWorkerProcessLauncher Create(string fileName, IReadOnlyList<string> arguments)
        {
            Calls++;
            FileName = fileName;
            Arguments = arguments;
            return Launcher;
        }
    }

    internal sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-32-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    internal static readonly WorkerConfiguration Enabled = new(true, "t-fie-32");
    internal const string WorkerFile = "/fieri-t-fie-32/worker";
    internal static readonly string[] WorkerArguments = ["worker"];

    /// <summary>A PATH directory holding executable 'bwrap' and 'prlimit' stand-ins (never run), as asked for.</summary>
    internal static string FakeToolDirectory(TempDirectory temp, bool bwrap, bool prlimit)
    {
        var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "path")).FullName;
        if (bwrap) WriteExecutable(Path.Combine(directory, BwrapSandbox.BwrapName));
        if (prlimit) WriteExecutable(Path.Combine(directory, BwrapSandbox.PrlimitName));
        return directory;

        static void WriteExecutable(string path)
        {
            File.WriteAllText(path, "#!/bin/sh\nexit 99\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    static bool IsWritableBind(string argument) => argument is "--bind" or "--bind-try" or "--dev-bind" or "--dev-bind-try";

    /// <summary>The value of each "--flag a b" triple in the bwrap options (before the first "--").</summary>
    static List<(string Source, string Destination)> Binds(IReadOnlyList<string> argv, Func<string, bool> flag)
    {
        var options = argv.Take(argv.ToList().IndexOf("--")).ToList();
        var binds = new List<(string, string)>();
        for (var i = 0; i < options.Count; i++)
            if (flag(options[i])) binds.Add((options[i + 1], options[i + 2]));
        return binds;
    }

    // AC1: the argv built from a WorkerPolicy has the no-network flag, read-only binds for the system
    // paths, exactly one writable bind (the worker root) and prlimit limits equal to the policy values.
    [UnixFact]
    public void Bwrap_argv_is_built_from_worker_policy()
    {
        using var root = new TempDirectory();
        var limits = new WorkerProcessLimits(7, 123_456_789);
        var policy = WorkerPolicy.Build(root.Path, new WorkerExecutionOptions { CallTimeout = TimeSpan.FromSeconds(9) }, limits);

        var argv = BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, ["/opt/fieri-t-fie-32"]);
        AssertArgv(argv, policy, "/opt/fieri-t-fie-32");

        // The starter hands exactly this argv to the process start, with bwrap as the program.
        var factory = new RecordingFactory();
        using var tools = new TempDirectory();
        var toolDirectory = FakeToolDirectory(tools, bwrap: true, prlimit: false);
        var path = toolDirectory + Path.PathSeparator + "/usr/bin" + Path.PathSeparator + "/bin";
        var sandbox = new BwrapSandbox(name => name == "PATH" ? path : null, () => true, ["/opt/fieri-t-fie-32"], factory.Create);
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, WorkerFile, WorkerArguments, sandbox)
            .Start(Enabled, root.Path, new WorkerExecutionOptions { CallTimeout = TimeSpan.FromSeconds(9) }, limits);

        if (sandbox.FindOnPath(BwrapSandbox.PrlimitName) is null)
        {
            // No prlimit on this host: the run is refused and nothing starts.
            Assert.False(result.Started);
            Assert.Contains("prlimit is absent", result.Refusal);
            Assert.Equal(0, factory.Calls);
            return;
        }
        Assert.True(result.Started, result.Refusal);
        Assert.Equal(1, factory.Calls);
        Assert.Equal(1, factory.Launcher.Calls);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
        Assert.Equal(Path.Combine(toolDirectory, BwrapSandbox.BwrapName), factory.FileName);
        Assert.Equal(policy, result.Policy);
        AssertArgv(factory.Arguments!, policy, "/opt/fieri-t-fie-32");

        static void AssertArgv(IReadOnlyList<string> argv, WorkerPolicy policy, string extra)
        {
            Assert.Contains("--unshare-net", argv);
            Assert.Contains("--die-with-parent", argv);

            var readOnly = Binds(argv, a => a is "--ro-bind" or "--ro-bind-try");
            foreach (var system in new[] { "/usr", "/bin", "/lib", "/etc" })
                Assert.Contains((system, system), readOnly);
            Assert.Contains((extra, extra), readOnly);
            Assert.DoesNotContain(readOnly, b => b.Destination == policy.AllowedRoot);

            var writable = Binds(argv, IsWritableBind);
            Assert.Equal([(policy.AllowedRoot, policy.AllowedRoot)], writable);
            // The writable bind comes after every read-only bind, so none of them can hide it.
            var options = argv.Take(argv.ToList().IndexOf("--")).ToList();
            Assert.True(options.IndexOf("--bind") > options.FindLastIndex(a => a is "--ro-bind" or "--ro-bind-try"));
            Assert.Contains("--remount-ro", options);

            // After "--": prlimit with the policy's limits, then "--" and the worker command.
            var command = argv.Skip(options.Count + 1).ToList();
            Assert.Equal("/usr/bin/prlimit", command[0]);
            Assert.Contains($"--nproc={policy.Limits.MaxProcesses}:{policy.Limits.MaxProcesses}", command);
            Assert.Contains($"--data={policy.Limits.MaxMemoryBytes}:{policy.Limits.MaxMemoryBytes}", command);
            Assert.Equal(["--nproc=7:7", "--data=123456789:123456789"], command.Skip(1).Take(2));
            Assert.Equal(["--", WorkerFile, .. WorkerArguments], command.Skip(3));
        }
    }

    // AC1 (policy guard): a root of '/' or one containing a system path cannot be the writable bind,
    // and a prlimit outside the read-only system paths (missing inside the sandbox) is refused.
    [UnixFact]
    public void Bwrap_argv_refuses_root_over_system_paths_and_foreign_prlimit()
    {
        using var root = new TempDirectory();
        var policy = WorkerPolicy.Build(root.Path);

        var slash = policy with { AllowedRoot = "/" };
        Assert.Equal("/", Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.ToArguments(slash, "/usr/bin/prlimit", WorkerFile, WorkerArguments)).OffendingPath);
        var usr = policy with { AllowedRoot = "/usr" };
        Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.ToArguments(usr, "/usr/bin/prlimit", WorkerFile, WorkerArguments));

        var foreign = Path.Combine(root.Path, "prlimit");
        Assert.Equal(foreign, Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.ToArguments(policy, foreign, WorkerFile, WorkerArguments)).OffendingPath);
        Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, ["/"]));
        Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, ["relative/dir"]));
    }

    // AC1 (policy guard, security review): a read-only path equal to or under the writable worker root
    // would be writable inside the sandbox (the root's bind comes after it), so it is refused, both by
    // the argv builder and by the starter, which then starts nothing.
    [UnixFact]
    public void Bwrap_argv_refuses_read_only_path_inside_worker_root()
    {
        using var root = new TempDirectory();
        var policy = WorkerPolicy.Build(root.Path);
        var inside = Path.Combine(policy.AllowedRoot, "install");
        Directory.CreateDirectory(inside);

        Assert.Equal(inside, Assert.Throws<WorkerPolicyException>(() =>
            BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [inside])).OffendingPath);
        Assert.Equal(policy.AllowedRoot, Assert.Throws<WorkerPolicyException>(() =>
            BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [policy.AllowedRoot])).OffendingPath);
        Assert.Throws<WorkerPolicyException>(() =>
            BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [inside + "/"]));

        // A link outside the root that points into it is refused too.
        using var outside = new TempDirectory();
        var link = Path.Combine(outside.Path, "link-to-root");
        Directory.CreateSymbolicLink(link, inside);
        Assert.Throws<WorkerPolicyException>(() =>
            BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [link]));

        // A sibling whose name only starts with the root's name is not under it and is accepted.
        var sibling = policy.AllowedRoot + "-sibling";
        var argv = BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [sibling]);
        Assert.Contains(sibling, argv);

        // Through the starter: the run is refused, nothing starts and there is no fallback.
        var factory = new RecordingFactory();
        using var tools = new TempDirectory();
        var toolDirectory = FakeToolDirectory(tools, bwrap: true, prlimit: false);
        var path = toolDirectory + Path.PathSeparator + "/usr/bin" + Path.PathSeparator + "/bin";
        var sandbox = new BwrapSandbox(name => name == "PATH" ? path : null, () => true, [inside], factory.Create);
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, WorkerFile, WorkerArguments, sandbox)
            .Start(Enabled, root.Path);

        Assert.False(result.Started);
        Assert.Contains("WorkerIsolation=bwrap refused", result.Refusal);
        if (sandbox.FindOnPath(BwrapSandbox.PrlimitName) is not null)
            Assert.Contains("lies under it", result.Refusal);
        Assert.Equal(0, factory.Calls);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
    }

    // AC1 (policy guard, security review round 2): a read-only path that is the home directory, or a
    // directory containing it, would let the worker read and return secrets such as ~/.ssh, so it is
    // refused by the argv builder and by the starter, which then starts nothing. /home, /root and any
    // user's home under /home are refused too; a dedicated directory inside the home is accepted.
    [UnixFact]
    public void Bwrap_argv_refuses_read_only_path_equal_to_or_containing_home()
    {
        using var root = new TempDirectory();
        var policy = WorkerPolicy.Build(root.Path);
        using var host = new TempDirectory();
        var home = Directory.CreateDirectory(Path.Combine(host.Path, "home-of-user")).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".ssh"));
        var install = Directory.CreateDirectory(Path.Combine(home, "fieri-install")).FullName;

        IReadOnlyList<string> Build(string readOnly) =>
            BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [readOnly], [home]);

        // Equal to the home directory, also with a trailing separator.
        Assert.Equal(home, Assert.Throws<WorkerPolicyException>(() => Build(home)).OffendingPath);
        Assert.Contains("home directory", Assert.Throws<WorkerPolicyException>(() => Build(home + "/")).Message);
        // A directory that contains the home directory.
        Assert.Equal(host.Path, Assert.Throws<WorkerPolicyException>(() => Build(host.Path)).OffendingPath);
        // A link that points at the home directory.
        using var outside = new TempDirectory();
        var link = Path.Combine(outside.Path, "link-to-home");
        Directory.CreateSymbolicLink(link, home);
        Assert.Throws<WorkerPolicyException>(() => Build(link));
        // /home, /root and a user's home under /home, whatever $HOME is.
        foreach (var refused in new[] { "/home", "/root", "/home/someone" })
            Assert.Equal(refused, Assert.Throws<WorkerPolicyException>(() => Build(refused)).OffendingPath);
        // The host's real $HOME is protected without being passed.
        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Path.IsPathFullyQualified(realHome) && realHome != "/")
            Assert.Throws<WorkerPolicyException>(() =>
                BwrapPolicy.ToArguments(policy, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [realHome]));

        // A dedicated install directory inside the home is not the home and is accepted.
        Assert.Contains((install, install), Binds(Build(install), a => a is "--ro-bind"));

        // Through the starter, with $HOME from the environment seam: refused, nothing starts, no fallback.
        var factory = new RecordingFactory();
        using var tools = new TempDirectory();
        var toolDirectory = FakeToolDirectory(tools, bwrap: true, prlimit: false);
        var path = toolDirectory + Path.PathSeparator + "/usr/bin" + Path.PathSeparator + "/bin";
        var sandbox = new BwrapSandbox(name => name switch { "PATH" => path, "HOME" => home, _ => null }, () => true, [home], factory.Create);
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, WorkerFile, WorkerArguments, sandbox)
            .Start(Enabled, root.Path);

        Assert.False(result.Started);
        Assert.Contains("WorkerIsolation=bwrap refused", result.Refusal);
        if (sandbox.FindOnPath(BwrapSandbox.PrlimitName) is not null)
            Assert.Contains("home directory", result.Refusal);
        Assert.Equal(0, factory.Calls);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
    }

    // AC1 (policy guard, security review round 3): the writable worker root may not be, or contain, a
    // home directory ($HOME, /home, /root, any /home/<user>, also through a link), because the worker
    // could read, change and return ~/.ssh and similar secrets. Both the argv builder and the starter
    // refuse it, and the starter then starts nothing. A dedicated directory inside the home (~/work)
    // is accepted as the root.
    [UnixFact]
    public void Bwrap_refuses_worker_root_equal_to_or_containing_home()
    {
        using var host = new TempDirectory();
        var home = Directory.CreateDirectory(Path.Combine(host.Path, "home-of-user")).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".ssh"));
        var work = Directory.CreateDirectory(Path.Combine(home, "work")).FullName;
        var policy = WorkerPolicy.Build(work);

        IReadOnlyList<string> Build(string root) =>
            BwrapPolicy.ToArguments(policy with { AllowedRoot = root }, "/usr/bin/prlimit", WorkerFile, WorkerArguments, [], [home]);

        // Root = $HOME (the given home), root = a directory containing it, root = a link to it.
        Assert.Equal(home, Assert.Throws<WorkerPolicyException>(() => Build(home)).OffendingPath);
        Assert.Contains("home directory", Assert.Throws<WorkerPolicyException>(() => Build(home)).Message);
        Assert.Equal(host.Path, Assert.Throws<WorkerPolicyException>(() => Build(host.Path)).OffendingPath);
        using var outside = new TempDirectory();
        var link = Path.Combine(outside.Path, "link-to-home");
        Directory.CreateSymbolicLink(link, home);
        Assert.Throws<WorkerPolicyException>(() => Build(link));
        // Root = /home, /root, a user's home under /home, whatever $HOME is.
        foreach (var refused in new[] { "/home", "/root", "/home/someone" })
            Assert.Equal(refused, Assert.Throws<WorkerPolicyException>(() => Build(refused)).OffendingPath);
        // The host's real $HOME is protected without being passed.
        var realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hasRealHome = Path.IsPathFullyQualified(realHome) && realHome != "/" && Directory.Exists(realHome);
        if (hasRealHome)
            Assert.Throws<WorkerPolicyException>(() =>
                BwrapPolicy.ToArguments(policy with { AllowedRoot = Path.TrimEndingDirectorySeparator(realHome) }, "/usr/bin/prlimit", WorkerFile, WorkerArguments));
        Assert.Throws<WorkerPolicyException>(() => BwrapPolicy.CheckWritableRoot(home, [home]));

        // A dedicated directory inside the home is not the home and is the one writable bind.
        Assert.Equal([(work, work)], Binds(Build(work), IsWritableBind));
        BwrapPolicy.CheckWritableRoot(work, [home]);

        // Through the starter, with $HOME from the environment seam: refused, nothing starts, no
        // fallback, whatever tools the host has on PATH.
        using var tools = new TempDirectory();
        var toolDirectory = FakeToolDirectory(tools, bwrap: true, prlimit: true);
        var roots = new List<string> { home, host.Path };
        // Only roots WorkerPolicy.Build accepts (existing, not through a link) reach the home check.
        static bool Plain(string path) => Directory.Exists(path) && ProcessPolicy.ResolveLinks(path) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Plain("/home")) roots.Add("/home");
        if (hasRealHome && Plain(realHome)) roots.Add(realHome);
        foreach (var root in roots)
        {
            var factory = new RecordingFactory();
            var sandbox = new BwrapSandbox(name => name switch { "PATH" => toolDirectory, "HOME" => home, _ => null }, () => true, [], factory.Create);
            var plain = new CountingLauncher();
            var mxc = new CountingMxcLocator();
            var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, WorkerFile, WorkerArguments, sandbox)
                .Start(Enabled, root);

            Assert.False(result.Started, root);
            Assert.Null(result.Worker);
            Assert.Contains("WorkerIsolation=bwrap refused", result.Refusal);
            Assert.Contains("home directory", result.Refusal);
            Assert.Contains("does not fall back", result.Refusal);
            Assert.Equal(0, factory.Calls);
            Assert.Equal(0, factory.Launcher.Calls);
            Assert.Equal(0, plain.Calls);
            Assert.Equal(0, mxc.Lookups);
        }
    }

    // ---- AC5: real bubblewrap. Each runs a shell inside the sandbox through the real starter. ----

    /// <summary>Runs only where a real bwrap sandbox can be created; otherwise skipped with the reason.</summary>
    /// <remarks>T-FIE-64: a [LinuxFact] (PlatformFacts.cs) that also skips where bwrap cannot create a sandbox.</remarks>
    sealed class BwrapSandboxFactAttribute : LinuxFactAttribute
    {
        public BwrapSandboxFactAttribute()
        {
            if (LiveSandbox.SkipReason is { } reason) Skip = reason;
        }
    }

    static class LiveSandbox
    {
        public static readonly string? SkipReason = Probe();

        static string? Probe()
        {
            if (!OperatingSystem.IsLinux()) return "Not run: the host is not Linux, so bubblewrap cannot run.";
            var sandbox = new BwrapSandbox();
            var bwrap = sandbox.FindOnPath(BwrapSandbox.BwrapName);
            if (bwrap is null) return "Not run: bwrap is not on PATH.";
            var prlimit = sandbox.FindOnPath(BwrapSandbox.PrlimitName);
            if (prlimit is null) return "Not run: prlimit is not on PATH.";
            if (!File.Exists("/bin/sh") || !File.Exists("/bin/bash")) return "Not run: /bin/sh or /bin/bash is missing.";

            var root = Directory.CreateTempSubdirectory("fieri-t-fie-32-probe-");
            try
            {
                var argv = BwrapPolicy.ToArguments(WorkerPolicy.Build(root.FullName), prlimit, "/bin/sh", ["-c", "exit 0"]);
                var start = new ProcessStartInfo(bwrap) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
                foreach (var argument in argv) start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                var error = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(30_000)) { process.Kill(true); return "Not run: the bwrap probe did not finish in 30 seconds."; }
                return process.ExitCode == 0 ? null : $"Not run: bwrap cannot create a sandbox on this host (exit {process.ExitCode}): {error.Trim()}";
            }
            catch (Exception ex) when (ex is WorkerPolicyException or System.ComponentModel.Win32Exception or IOException)
            {
                return $"Not run: the bwrap probe failed: {ex.Message}";
            }
            finally { try { root.Delete(recursive: true); } catch (IOException) { } }
        }

        /// <summary>Starts '/bin/sh -c script' (or bash) in the sandbox and returns everything it printed.</summary>
        public static string Run(string workerRoot, string shell, string script, WorkerProcessLimits? limits = null)
        {
            var starter = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, new CountingLauncher(), new CountingMxcLocator(), shell, ["-c", "exec 2>&1; " + script, "sandboxed"]);
            var result = starter.Start(Enabled, workerRoot, new WorkerExecutionOptions { CallTimeout = TimeSpan.FromSeconds(60) }, limits);
            Assert.True(result.Started, result.Refusal);
            using var worker = result.Worker!;
            worker.Input.Dispose();
            var read = new StreamReader(worker.Output).ReadToEndAsync();
            Assert.True(read.Wait(TimeSpan.FromSeconds(60)), "The sandboxed shell did not finish within 60 seconds.");
            return read.Result;
        }
    }

    // AC5: a TCP connection to a listener on the host's loopback fails inside the sandbox (its network
    // namespace has no route to the host), while the same command outside the sandbox connects.
    [BwrapSandboxFact]
    public void Sandbox_blocks_network_connection()
    {
        using var root = new TempDirectory();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var script = $"if (: 3<>/dev/tcp/127.0.0.1/{port}); then echo CONNECTED; else echo BLOCKED; fi";

            // Control: on the host the same command connects, so a BLOCKED result is the sandbox's doing.
            var control = Process.Start(new ProcessStartInfo("/bin/bash", ["-c", "exec 2>&1; " + script]) { RedirectStandardOutput = true, UseShellExecute = false })!;
            var controlOutput = control.StandardOutput.ReadToEnd();
            control.WaitForExit();
            Assert.Contains("CONNECTED", controlOutput);
            listener.AcceptTcpClient().Dispose();

            var output = LiveSandbox.Run(root.Path, "/bin/bash", script);
            Assert.Contains("BLOCKED", output);
            Assert.DoesNotContain("CONNECTED", output);
            Assert.False(listener.Pending(), "The sandboxed shell reached the host listener.");
        }
        finally { listener.Stop(); }
    }

    // AC5: writes outside the worker root fail (a host directory that is not bound, and a read-only
    // system path) and leave nothing on the host; a write inside the root succeeds as the control.
    [BwrapSandboxFact]
    public void Sandbox_blocks_write_outside_worker_root()
    {
        using var root = new TempDirectory();
        using var outside = new TempDirectory();
        var outsideFile = Path.Combine(outside.Path, "escaped");
        var insideFile = Path.Combine(root.Path, "inside");
        var script =
            $"if echo x > '{outsideFile}'; then echo OUTSIDE-WRITTEN; else echo OUTSIDE-REFUSED; fi; " +
            "if echo x > /etc/fieri-t-fie-32; then echo ETC-WRITTEN; else echo ETC-REFUSED; fi; " +
            "if echo x > /fieri-t-fie-32; then echo SLASH-WRITTEN; else echo SLASH-REFUSED; fi; " +
            $"if echo x > '{insideFile}'; then echo INSIDE-WRITTEN; else echo INSIDE-REFUSED; fi";

        var output = LiveSandbox.Run(root.Path, "/bin/sh", script);

        Assert.Contains("OUTSIDE-REFUSED", output);
        Assert.Contains("ETC-REFUSED", output);
        Assert.Contains("SLASH-REFUSED", output);
        Assert.Contains("INSIDE-WRITTEN", output);
        Assert.False(File.Exists(outsideFile), "A file was written outside the worker root.");
        Assert.False(File.Exists("/etc/fieri-t-fie-32"));
        Assert.True(File.Exists(insideFile), "The control write inside the worker root did not reach the host.");
    }

    // AC5: a bounded fork bomb (up to 200 background processes) fails under the policy's process
    // limit: fork is refused before the loop completes. Bounded so a broken limit cannot hang the host.
    [BwrapSandboxFact]
    public void Sandbox_stops_fork_bomb()
    {
        using var root = new TempDirectory();
        var limits = new WorkerProcessLimits(16, WorkerProcessLimits.Default.MaxMemoryBytes);
        var script = "n=0; while [ $n -lt 200 ]; do sleep 30 & n=$((n+1)); echo SPAWNED $n; done; echo ALL-SPAWNED";

        var output = LiveSandbox.Run(root.Path, "/bin/sh", script, limits);

        Assert.Contains("SPAWNED 1", output);
        Assert.DoesNotContain("ALL-SPAWNED", output);
        Assert.DoesNotContain("SPAWNED 200", output);
        var spawned = output.Split('\n').Where(l => l.StartsWith("SPAWNED ", StringComparison.Ordinal)).Select(l => int.Parse(l[8..].Trim())).Max();
        Assert.True(spawned <= limits.MaxProcesses, $"{spawned} processes started under a limit of {limits.MaxProcesses}.");
    }
}

// T-FIE-64: the tests of this file that assert on every OS. They moved here unchanged from the class
// above, which holds only OS-bound tests ([LinuxFact], [UnixFact], [WindowsFact] or [MacFact]), so they
// keep running on every host.
public sealed class BwrapWorkerIsolationAnyOsTests
{
    // AC2: bwrap absent from the probed PATH: a refusal naming bwrap, no worker process started (the
    // process factory is never called) and no unisolated run (plain launcher 0, MXC never consulted).
    [Fact]
    public void Bwrap_mode_refuses_when_bwrap_absent()
    {
        using var root = new TempDirectory();
        using var tools = new TempDirectory();
        var path = FakeToolDirectory(tools, bwrap: false, prlimit: true);
        var factory = new RecordingFactory();
        var sandbox = new BwrapSandbox(name => name == "PATH" ? path : null, () => true, [], factory.Create);
        Assert.Null(sandbox.FindOnPath(BwrapSandbox.BwrapName));

        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, WorkerFile, WorkerArguments, sandbox).Start(Enabled, root.Path);

        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.NotNull(result.Refusal);
        Assert.Contains("bwrap is absent", result.Refusal);
        Assert.Contains("does not fall back", result.Refusal);
        Assert.Equal(0, factory.Calls);
        Assert.Equal(0, factory.Launcher.Calls);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);

        // A relative PATH entry holding 'bwrap' is not trusted either.
        var relative = new BwrapSandbox(name => name == "PATH" ? "." : null, () => true, [], factory.Create);
        Assert.Null(relative.FindOnPath(BwrapSandbox.BwrapName));
    }

    // AC3: the platform seam reports non-Linux: refused with an error, nothing probed or started, no
    // fallback to the plain launcher or MXC.
    [Fact]
    public void Bwrap_mode_refuses_on_non_linux_host()
    {
        using var root = new TempDirectory();
        using var tools = new TempDirectory();
        var path = FakeToolDirectory(tools, bwrap: true, prlimit: true);
        var probes = 0;
        var factory = new RecordingFactory();
        var sandbox = new BwrapSandbox(name => { probes++; return name == "PATH" ? path : null; }, () => false, [], factory.Create);

        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var result = new IsolatedWorkerStarter(WorkerIsolation.Bwrap, plain, mxc, WorkerFile, WorkerArguments, sandbox).Start(Enabled, root.Path);

        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.Contains("not Linux", result.Refusal);
        Assert.Equal(0, probes);
        Assert.Equal(0, factory.Calls);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
    }

    // AC4: the default WorkerIsolation is not bwrap, and default mode never touches the bwrap seams.
    // WorkerProcessLimitTests and WorkerProcessTimeoutTests run unmodified in the same suite.
    [Fact]
    public void Default_isolation_is_not_bwrap()
    {
        Assert.NotEqual(WorkerIsolation.Bwrap, default(WorkerIsolation));
        Assert.NotEqual(WorkerIsolation.Bwrap, WorkerIsolationSetting.Parse(null));
        Assert.NotEqual(WorkerIsolation.Bwrap, WorkerIsolationSetting.Parse(""));
        Assert.Equal(WorkerIsolation.Bwrap, WorkerIsolationSetting.Parse("bwrap"));

        var probes = 0;
        var factory = new RecordingFactory();
        var sandbox = new BwrapSandbox(_ => { probes++; return null; }, () => { probes++; return true; }, [], factory.Create);
        var plain = new CountingLauncher();
        var result = new IsolatedWorkerStarter(WorkerIsolationSetting.Parse(null), plain, new CountingMxcLocator(), WorkerFile, WorkerArguments, sandbox)
            .Start(Enabled, "../not-checked");

        Assert.True(result.Started);
        Assert.Equal(1, plain.Calls);
        Assert.Equal(0, probes);
        Assert.Equal(0, factory.Calls);
    }

    // AC2 through the real CLI: FIERI_WORKER_ISOLATION=bwrap with a PATH that holds no bwrap exits 3
    // with the refusal on stderr, prints nothing on stdout and no unhandled exception.
    [Fact]
    public async Task Cli_bwrap_without_bwrap_exits_nonzero()
    {
        using var root = new TempDirectory();
        var cli = Path.Combine(AppContext.BaseDirectory, "Fieri.Cli.dll");
        Assert.True(File.Exists(cli), $"Fieri.Cli.dll not found next to the tests at {cli}.");
        var host = Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current) == "dotnet"
            ? current
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } dotnet && File.Exists(dotnet) ? dotnet : "dotnet";

        var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = root.Path };
        foreach (var argument in new[] { cli, "worker-call", "--root", root.Path, "hello" }) start.ArgumentList.Add(argument);
        start.Environment[WorkerIsolationSetting.EnvironmentVariable] = "bwrap";
        start.Environment["PATH"] = root.Path; // an empty directory: no 'bwrap' anywhere on PATH
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(start)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(deadline.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.Equal(3, process.ExitCode);
        Assert.Contains(OperatingSystem.IsLinux() ? "bwrap is absent" : "not Linux", stderr);
        Assert.DoesNotContain("Unhandled exception", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, stdout.Trim());
    }
}
