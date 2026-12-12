using Fieri.Core;
using Xunit;

// T-FIE-59: the opt-in, unverified WorkerIsolation=seatbelt mode. Every test here uses fakes for the
// platform check and the process start, so it runs on every OS and starts no process. The live
// Seatbelt checks are in SeatbeltEscapeTests.cs and assert only on macOS.
public sealed class SeatbeltWorkerIsolationTests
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

    sealed class CountingMxcLocator : IMxcLauncherLocator
    {
        public int Lookups;
        public IMxcLauncher? Find() { Lookups++; return null; }
    }

    /// <summary>Stands in for every process start: it records the path and argv and starts nothing.</summary>
    sealed class RecordingFactory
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

    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-59-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static readonly WorkerConfiguration Enabled = new(true, "t-fie-59");
    const string WorkerFile = "/fieri-t-fie-59/worker";
    static readonly string[] WorkerArguments = ["worker"];

    static (IsolatedWorkerStarter Starter, CountingLauncher Plain, CountingMxcLocator Mxc, RecordingFactory BwrapStarts, RecordingFactory SeatbeltStarts) Starter(bool macOS, bool trusted)
    {
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var bwrapStarts = new RecordingFactory();
        var seatbeltStarts = new RecordingFactory();
        // bwrap is made available (Linux simulated, tools "found") so a fallback to it would be seen.
        var bwrap = new BwrapSandbox(environment: _ => null, isLinux: () => true, launcherFactory: bwrapStarts.Create);
        var seatbelt = new SeatbeltIsolation(workerTrusted: trusted, isMacOS: () => macOS, launcherFactory: seatbeltStarts.Create, environment: _ => null);
        var starter = new IsolatedWorkerStarter(WorkerIsolation.Seatbelt, plain, mxc, WorkerFile, WorkerArguments, bwrap, seatbeltIsolation: seatbelt);
        return (starter, plain, mxc, bwrapStarts, seatbeltStarts);
    }

    [Fact]
    public void Profile_DeniesNetworkAndRestrictsWritesToRoot()
    {
        if (OperatingSystem.IsWindows()) return; // SBPL profiles take POSIX paths; a Windows temp path cannot be a seatbelt root
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var outside = Path.Combine(temp.Path, "outside", "escape.txt");
        var policy = WorkerPolicy.Build(root);

        var profile = SeatbeltProfile.Render(policy);
        var lines = profile.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.Equal("(version 1)", lines[0]);
        Assert.Equal("(deny default)", lines[1]); // default denial comes first, before any allow
        Assert.Contains("(deny network*)", lines);
        Assert.Equal("(deny network*)", lines[^1]); // last, so no earlier rule can let the network back in
        Assert.DoesNotContain(lines, l => l.StartsWith("(allow network", StringComparison.Ordinal));

        // Every write allow names the root (or /dev/null exactly); none names or covers the outside path.
        var writeAllows = lines.Where(l => l.StartsWith("(allow file-write", StringComparison.Ordinal)).ToList();
        Assert.Contains($"(allow file-write* (subpath \"{root}\"))", writeAllows);
        Assert.All(writeAllows, l => Assert.True(l.Contains($"(subpath \"{root}\")", StringComparison.Ordinal) || l.Contains("(literal \"/dev/null\")", StringComparison.Ordinal), l));
        Assert.DoesNotContain(writeAllows, l => l.Contains(Path.GetDirectoryName(outside)!, StringComparison.Ordinal));
        Assert.DoesNotContain(writeAllows, l => l.Contains($"\"{temp.Path}\"", StringComparison.Ordinal));
        Assert.All(SeatbeltProfileCheck.WriteAllowedPaths(profile), p => Assert.False(SeatbeltProfile.IsSameOrUnder(outside, p), p));

        Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, outside));
        Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, "/etc/passwd"));
        Assert.True(SeatbeltProfileCheck.AllowsWrite(profile, Path.Combine(root, "inside.txt"))); // control
    }

    [Fact]
    public void RefusesSeatbeltOffMacOS_WithoutFallback()
    {
        var (starter, plain, mxc, bwrapStarts, seatbeltStarts) = Starter(macOS: false, trusted: true);
        using var temp = new TempDirectory();

        var decision = new SeatbeltIsolation(workerTrusted: true, isMacOS: () => false).Decide();
        Assert.False(decision.Allowed);
        Assert.Contains("macOS", decision.Error);
        Assert.DoesNotContain("bwrap", decision.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("process", decision.Error, StringComparison.OrdinalIgnoreCase);

        var result = starter.Start(Enabled, temp.Path);
        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.Equal(SeatbeltIsolation.NotMacOSRefusal, result.Refusal);
        Assert.DoesNotContain("bwrap", result.Refusal, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("process", result.Refusal, StringComparison.OrdinalIgnoreCase);
        // Nothing else was tried: no plain process, no MXC lookup, no bwrap start, no sandbox-exec start.
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
        Assert.Equal(0, bwrapStarts.Calls);
        Assert.Equal(0, seatbeltStarts.Calls);
    }

    [Fact]
    public void RefusesSeatbeltForUntrustedWorker()
    {
        var (starter, plain, mxc, bwrapStarts, seatbeltStarts) = Starter(macOS: true, trusted: false);
        using var temp = new TempDirectory();

        var decision = new SeatbeltIsolation(workerTrusted: false, isMacOS: () => true).Decide();
        Assert.False(decision.Allowed);
        Assert.Contains("the worker must be trusted", decision.Error);

        // The default is untrusted: a SeatbeltIsolation built without saying so refuses too.
        Assert.False(new SeatbeltIsolation(isMacOS: () => true).Decide().Allowed);

        var result = starter.Start(Enabled, temp.Path);
        Assert.False(result.Started);
        Assert.Equal(SeatbeltIsolation.UntrustedRefusal, result.Refusal);
        Assert.Contains("the worker must be trusted", result.Refusal);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
        Assert.Equal(0, bwrapStarts.Calls);
        Assert.Equal(0, seatbeltStarts.Calls);
    }

    [Fact]
    public void LaunchSpec_SetsULimits()
    {
        if (OperatingSystem.IsWindows()) return; // SBPL profiles take POSIX paths; a Windows temp path cannot be a seatbelt root
        var (starter, plain, mxc, bwrapStarts, seatbeltStarts) = Starter(macOS: true, trusted: true);
        using var temp = new TempDirectory();
        var limits = new WorkerProcessLimits(17, 256L * 1024 * 1024);

        var result = starter.Start(Enabled, temp.Path, limits: limits);

        Assert.True(result.Started, result.Refusal);
        Assert.Equal(1, seatbeltStarts.Calls);
        Assert.Equal(1, seatbeltStarts.Launcher.Calls);
        Assert.Equal(0, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
        Assert.Equal(0, bwrapStarts.Calls);
        Assert.Equal(SeatbeltProfile.SandboxExecPath, seatbeltStarts.FileName);

        var argv = seatbeltStarts.Arguments!;
        Assert.Equal("-p", argv[0]);
        Assert.StartsWith("(version 1)", argv[1]);
        var shell = argv.ToList().IndexOf(SeatbeltProfile.ShellPath);
        Assert.True(shell > 1);
        Assert.Equal("-c", argv[shell + 1]);
        var script = argv[shell + 2];
        Assert.Contains("ulimit -f 2097152", script);
        Assert.Contains("ulimit -u 17", script);
        Assert.Equal("ulimit -f 2097152 && ulimit -u 17 && exec \"$0\" \"$@\"", script);
        Assert.Equal(2_097_152, SeatbeltProfile.MaxFileSizeBlocks);
        // The ulimits come before the worker, which the shell execs in its place.
        Assert.Equal(WorkerFile, argv[shell + 3]);
        Assert.Equal(WorkerArguments, argv.Skip(shell + 4));
        // The host environment is cleared; HOME and TMPDIR are the worker root.
        Assert.Equal(SeatbeltProfile.EnvPath, argv[2]);
        Assert.Equal("-i", argv[3]);
        Assert.Contains($"HOME={result.Policy!.AllowedRoot}", argv);
        Assert.Contains($"TMPDIR={result.Policy.AllowedRoot}", argv);
    }

    [Fact]
    public void ParsesSeatbelt_AndDefaultIsUnchanged()
    {
        Assert.Equal(WorkerIsolation.Seatbelt, WorkerIsolationSetting.Parse("seatbelt"));
        Assert.Equal(WorkerIsolation.Seatbelt, WorkerIsolationSetting.Parse(" SeatBelt "));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(null));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(""));
    }

    [Fact]
    public void RefusesRootThatIsOrContainsHomeOrSystemPath()
    {
        if (OperatingSystem.IsWindows()) return; // SBPL profiles take POSIX paths; a Windows temp path cannot be a seatbelt root
        foreach (var root in new[] { "/", "/Users", "/usr", "/private" })
            Assert.Throws<WorkerPolicyException>(() => SeatbeltProfile.CheckRoot(root));
        Assert.Throws<WorkerPolicyException>(() => SeatbeltProfile.CheckRoot("/data/home-parent", ["/data/home-parent/alice"]));
        Assert.Throws<WorkerPolicyException>(() => SeatbeltProfile.CheckRoot("/data/with\"quote"));
        Assert.Equal("/data/worker", SeatbeltProfile.CheckRoot("/data/worker/"));
    }
}
