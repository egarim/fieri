using System.Diagnostics;
using System.Text.Json;
using Fieri.Core;
using Xunit;

// T-FIE-30 spike: the opt-in WorkerIsolation=mxc mode. Every launcher here is a fake: no real MXC
// run took place, and nothing in these tests shows OS-enforced isolation (R-SEC1).
public sealed class MxcWorkerIsolationTests
{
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

    sealed class FakeMxcLauncher : IMxcLauncher
    {
        public int Calls;
        public string? PolicyJson;
        public string? FileName;
        public IReadOnlyList<string>? Arguments;
        public IWorkerProcess Start(string policyJson, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
        {
            Calls++;
            PolicyJson = policyJson;
            FileName = fileName;
            Arguments = arguments;
            return new FakeWorkerProcess();
        }
    }

    sealed class FakeLocator(IMxcLauncher? launcher) : IMxcLauncherLocator
    {
        public int Lookups;
        public IMxcLauncher? Find() { Lookups++; return launcher; }
    }

    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-30-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } }
    }

    static readonly WorkerConfiguration Enabled = new(true, "t-fie-30");
    const string WorkerFile = "/fieri-t-fie-30/worker";
    static readonly string[] WorkerArguments = ["worker"];

    static IsolatedWorkerStarter Starter(WorkerIsolation isolation, IWorkerProcessLauncher plain, IMxcLauncherLocator locator) =>
        new(isolation, plain, locator, WorkerFile, WorkerArguments);

    // AC2: the JSON the fake launcher receives carries the allowed root, process limits and timeout
    // of the WorkerPolicy Fieri built, compared field by field against that object.
    [Fact]
    public void Mxc_mode_passes_policy_built_from_worker_policy()
    {
        using var root = new TempDirectory();
        var plain = new CountingLauncher();
        var mxc = new FakeMxcLauncher();
        var options = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(4321) };
        var limits = new WorkerProcessLimits(7, 123_456_789);

        var result = Starter(WorkerIsolation.Mxc, plain, new FakeLocator(mxc)).Start(Enabled, root.Path, options, limits);

        Assert.True(result.Started, result.Refusal);
        Assert.Null(result.Refusal);
        Assert.Equal(1, mxc.Calls);
        Assert.Equal(0, plain.Calls);
        var policy = Assert.IsType<WorkerPolicy>(result.Policy);
        Assert.Equal(WorkerFile, mxc.FileName);
        Assert.Equal(WorkerArguments, mxc.Arguments);

        using var json = JsonDocument.Parse(mxc.PolicyJson!);
        var rootElement = json.RootElement;
        var allowed = rootElement.GetProperty("filesystem").GetProperty("allowedRoots");
        Assert.Equal(1, allowed.GetArrayLength());
        Assert.Equal(policy.AllowedRoot, allowed[0].GetProperty("path").GetString());
        Assert.Equal(policy.Limits.MaxProcesses, rootElement.GetProperty("process").GetProperty("maxProcesses").GetInt32());
        Assert.Equal(policy.Limits.MaxMemoryBytes, rootElement.GetProperty("process").GetProperty("maxMemoryBytes").GetInt64());
        Assert.Equal((long)policy.Timeout.TotalMilliseconds, rootElement.GetProperty("timeoutMs").GetInt64());

        // The policy object itself came from the inputs: root, limits and the resolved options timeout.
        Assert.Equal(Path.GetFullPath(root.Path), policy.AllowedRoot);
        Assert.Equal(limits, policy.Limits);
        Assert.Equal(WorkerExecutionOptions.ResolveTimeout(null, options), policy.Timeout);
    }

    // AC3: no launcher found means a refusal naming MXC as absent, no process and no plain fallback.
    [Fact]
    public void Mxc_mode_refuses_when_launcher_absent()
    {
        using var root = new TempDirectory();
        var plain = new CountingLauncher();
        var locator = new FakeLocator(null);

        var result = Starter(WorkerIsolation.Mxc, plain, locator).Start(Enabled, root.Path);

        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.NotNull(result.Refusal);
        Assert.Contains("MXC is absent", result.Refusal);
        Assert.Equal(1, locator.Lookups);
        Assert.Equal(0, plain.Calls);

        // The real locator, with no FIERI_MXC_LAUNCHER and a PATH without 'mxc', also finds nothing.
        var empty = new ExternalMxcLauncherLocator(name => name == "PATH" ? root.Path : null);
        Assert.Null(empty.Find());
        var missing = new ExternalMxcLauncherLocator(name => name == ExternalMxcLauncherLocator.LauncherVariable ? Path.Combine(root.Path, "no-mxc") : null);
        Assert.Null(missing.Find());
    }

    // AC4: the real CLI, with FIERI_WORKER_ISOLATION=mxc and no launcher, exits nonzero, writes the
    // refusal to stderr and prints no unhandled exception.
    [Fact]
    public async Task Cli_mxc_without_launcher_exits_nonzero()
    {
        using var root = new TempDirectory();
        var cli = Path.Combine(AppContext.BaseDirectory, "Fieri.Cli.dll");
        Assert.True(File.Exists(cli), $"Fieri.Cli.dll not found next to the tests at {cli}.");
        var host = Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current) == "dotnet"
            ? current
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path && File.Exists(path) ? path : "dotnet";

        var start = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root.Path,
        };
        foreach (var argument in new[] { cli, "worker-call", "--root", root.Path, "hello" }) start.ArgumentList.Add(argument);
        start.Environment[WorkerIsolationSetting.EnvironmentVariable] = "mxc";
        start.Environment.Remove(ExternalMxcLauncherLocator.LauncherVariable);
        start.Environment["PATH"] = root.Path; // an empty directory: no 'mxc' anywhere on PATH
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(start)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(deadline.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("MXC is absent", stderr);
        Assert.DoesNotContain("Unhandled exception", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("   at ", stderr);
        Assert.DoesNotContain("Exception", stdout);
        Assert.Equal(string.Empty, stdout.Trim());
    }

    // AC5: WorkerIsolation unset is the default mode: the plain launcher starts the worker and the MXC
    // locator and launcher are never touched. WorkerProcessLimitTests and WorkerProcessTimeoutTests
    // run unmodified in the same suite.
    [Fact]
    public void Default_mode_never_calls_launcher()
    {
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(null));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(""));
        Assert.Equal(WorkerIsolation.Mxc, WorkerIsolationSetting.Parse("mxc"));
        Assert.Throws<ArgumentException>(() => WorkerIsolationSetting.Parse("sandbox"));

        var plain = new CountingLauncher();
        var mxc = new FakeMxcLauncher();
        var locator = new FakeLocator(mxc);
        // The root is never consulted in default mode, so even a refused root does not matter here.
        var result = Starter(WorkerIsolationSetting.Parse(null), plain, locator).Start(Enabled, "../not-checked");

        Assert.True(result.Started);
        Assert.Null(result.Refusal);
        Assert.Null(result.Policy);
        Assert.Equal(1, plain.Calls);
        Assert.Equal(0, mxc.Calls);
        Assert.Equal(0, locator.Lookups);
    }

    // AC6: a root with '..' segments, or one that resolves through a symbolic link, is refused before
    // the fake launcher is called, and the refusal names the offending path.
    [Fact]
    public void Mxc_policy_refuses_traversal()
    {
        using var root = new TempDirectory();
        var inside = Directory.CreateDirectory(Path.Combine(root.Path, "inside")).FullName;

        var traversal = Path.Combine(inside, "..", "inside");
        AssertRefused(traversal);
        AssertRefused("../outside");

        if (OperatingSystem.IsWindows()) return; // creating links needs privileges there
        var link = Path.Combine(root.Path, "link");
        Directory.CreateSymbolicLink(link, inside);
        AssertRefused(link);
        AssertRefused(Path.Combine(link, "nested-does-not-matter"));

        static void AssertRefused(string workerRoot)
        {
            var plain = new CountingLauncher();
            var mxc = new FakeMxcLauncher();
            var locator = new FakeLocator(mxc);
            var result = Starter(WorkerIsolation.Mxc, plain, locator).Start(Enabled, workerRoot);

            Assert.False(result.Started);
            Assert.NotNull(result.Refusal);
            Assert.Contains(workerRoot, result.Refusal);
            Assert.Equal(0, mxc.Calls);
            Assert.Equal(0, locator.Lookups);
            Assert.Equal(0, plain.Calls);

            var ex = Assert.Throws<WorkerPolicyException>(() => WorkerPolicy.Build(workerRoot));
            Assert.Equal(workerRoot, ex.OffendingPath);
        }
    }

    // Security: a relative PATH entry ("." or "bin") resolves against the working directory, which
    // can be an untrusted checkout. A planted 'mxc' there must never be selected, and an absolute
    // PATH entry whose 'mxc' file is not executable must not be selected either.
    [Fact]
    public void Locator_ignores_relative_and_non_executable_path_entries()
    {
        if (OperatingSystem.IsWindows()) return; // relative entries and Unix execute bits are the rule here

        var relativeName = "fieri-t-fie-30-relative-" + Guid.NewGuid().ToString("N");
        var relativeDirectory = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, relativeName)).FullName;
        using var absolute = new TempDirectory();
        try
        {
            // The relative directory really holds an executable 'mxc' once resolved against the
            // working directory; the locator must still return null because the PATH entry is relative.
            WriteExecutable(Path.Combine(relativeDirectory, "mxc"));
            var relativeLocator = new ExternalMxcLauncherLocator(field => field switch
            {
                "PATH" => $".{Path.PathSeparator}{relativeName}",
                _ => null,
            });
            Assert.Null(relativeLocator.Find());

            // An absolute PATH entry is trusted only when its file is executable.
            var notExecutable = Path.Combine(absolute.Path, "mxc");
            File.WriteAllText(notExecutable, "#!/bin/sh\nexit 0\n");
            var absoluteLocator = new ExternalMxcLauncherLocator(field => field switch
            {
                "PATH" => absolute.Path,
                _ => null,
            });
            Assert.Null(absoluteLocator.Find());

            File.SetUnixFileMode(notExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.NotNull(absoluteLocator.Find());
        }
        finally { Directory.Delete(relativeDirectory, recursive: true); }

        static void WriteExecutable(string path)
        {
            File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    static string[] PolicyDirectories() =>
        Directory.GetDirectories(Path.GetTempPath(), "fieri-mxc-*");

    // Security: the policy file the external launcher reads holds the worker's allowed root. It is
    // written owner-only (0600) inside an owner-only directory (0700), so other local users on a
    // shared temp directory cannot read it, and it is removed when the worker is disposed.
    [Fact]
    public void External_launcher_writes_policy_owner_only_and_removes_it()
    {
        if (OperatingSystem.IsWindows()) return; // Unix permission bits are the rule here

        using var temp = new TempDirectory();
        var report = Path.Combine(temp.Path, "modes.txt");
        var launcherPath = Path.Combine(temp.Path, "mxc");
        // Arguments: run --policy <file> -- <worker> ... ; $3 is the policy file.
        File.WriteAllText(launcherPath,
            "#!/bin/sh\n" +
            $"stat -c '%a' \"$3\" > '{report}'\n" +
            $"stat -c '%a' \"$(dirname \"$3\")\" >> '{report}'\n" +
            $"cat \"$3\" >> '{report}'\n" +
            $"echo >> '{report}'\n" +
            $"dirname \"$3\" >> '{report}'\n");
        File.SetUnixFileMode(launcherPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        const string policyJson = "{\"t-fie-30\":true}";
        var worker = new ExternalMxcLauncher(launcherPath).Start(policyJson, WorkerFile, WorkerArguments, Enabled);
        worker.Output.CopyTo(Stream.Null); // the fake launcher exits once it has written the report
        var lines = File.ReadAllLines(report);
        worker.Dispose();

        Assert.Equal("600", lines[0]);
        Assert.Equal("700", lines[1]);
        Assert.Equal(policyJson, lines[2]);
        Assert.False(Directory.Exists(lines[3]), $"policy directory {lines[3]} was left behind after dispose");
    }

    // Security: when the launcher start throws after the policy file was written (here because the
    // worker configuration is disabled), the policy is deleted before the exception reaches the
    // caller, so failed launches leave nothing behind.
    [Fact]
    public void External_launcher_removes_policy_when_start_fails()
    {
        using var temp = new TempDirectory();
        var launcher = Path.Combine(temp.Path, "mxc");
        var before = PolicyDirectories();

        Assert.Throws<InvalidOperationException>(() =>
            new ExternalMxcLauncher(launcher).Start("{}", WorkerFile, WorkerArguments, new WorkerConfiguration(false, "t-fie-30")));

        var leftBehind = PolicyDirectories().Except(before).ToArray();
        Assert.True(leftBehind.Length == 0, $"policy left behind: {string.Join(", ", leftBehind)}");
    }
}
