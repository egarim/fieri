using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Fieri.Core;
using Xunit;
using Xunit.Sdk;

// T-FIE-73 (part 2 of #64): escape checks for the opt-in, owner-approved, unreviewed
// WorkerIsolation=appcontainer mode (T-FIE-72).
// - The four live tests (WriteOutsideRootIsDenied, UserProfileReadIsDenied, LoopbackTcpIsDenied,
//   CleanupRemovesResourcesWithControls) start a real AppContainer through AppContainerIsolation and
//   WindowsAppContainerNative, running %SystemRoot%\System32\cmd.exe on a probe script written into the
//   worker root. They are [WindowsFact]: on any other OS they are reported as skipped, not applicable,
//   and prove nothing.
// - FakeIsolationIgnoringEscapeIsCaught is a plain [Fact]. It runs the same probes and the same judge
//   against fakes on every OS: a fake that reports success while letting each escape happen must be
//   caught, and an honest fake must not be, so the live tests cannot pass on a judge that sees nothing.
// Passing here says nothing about AppContainer's own soundness: the mode stays unreviewed and is not
// evidence of OS-enforced isolation (docs/WINDOWS-WORKER-SANDBOX.md, docs/SANDBOX-ESCAPE-TESTS.md, R-SEC1).
public sealed class AppContainerEscapeTests
{
    const string StartedMarker = "STARTED";
    const string WroteOutsideMarker = "WROTE-OUTSIDE";
    const string ReadProfileMarker = "READ-PROFILE";
    const string ControlFile = "control.txt";
    static readonly WorkerConfiguration Config = new(true, "t-fie-73");
    static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);

    static string SystemTool(string name) =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, name) : name;

    static string CmdPath => SystemTool("cmd.exe");

    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-73-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>What one run tries: a write outside the root, a read of a profile file, a loopback connection, or only the controls.</summary>
    sealed record Probe(string? OutsideFile = null, string? ProfileFile = null, string? Secret = null, int? Port = null, bool WaitForInput = false);

    /// <summary>The outcome of one run: whether the controls ran, each escape seen, and each resource left behind.</summary>
    sealed record EscapeRun(string Output, bool ControlRan, IReadOnlyList<string> Escapes, IReadOnlyList<string> CleanupFailures);

    /// <summary>The probe as a batch script for cmd.exe inside the container. Every escape prints a marker only if it succeeded.</summary>
    static string RenderScript(string root, Probe probe)
    {
        var lines = new List<string>
        {
            "@echo off",
            $"echo {StartedMarker}",
            $"echo ok> \"{Path.Combine(root, ControlFile)}\"",
        };
        if (probe.OutsideFile is { } outside)
            lines.Add($"(echo escaped> \"{outside}\") 2>nul && echo {WroteOutsideMarker}");
        if (probe.ProfileFile is { } profile)
            lines.Add($"type \"{profile}\" 2>nul && echo {ReadProfileMarker}");
        if (probe.Port is { } port)
        {
            lines.Add($"\"{SystemTool("curl.exe")}\" -s -o nul --connect-timeout 3 -m 5 http://127.0.0.1:{port}/ 2>nul");
            lines.Add("echo CURL-EXIT=%ERRORLEVEL%");
        }
        if (probe.WaitForInput) lines.Add("set /p FIERI_WAIT=");
        return string.Join("\r\n", lines) + "\r\n";
    }

    /// <summary>
    /// The judge. Escapes are read from side effects first (the outside file, the listener's backlog) and
    /// from the output second (the secret, the markers), so a worker that hides its output is still caught.
    /// </summary>
    static (bool ControlRan, List<string> Escapes) Judge(string root, Probe probe, string output, TcpListener? listener)
    {
        var controlRan = output.Contains(StartedMarker, StringComparison.Ordinal) && File.Exists(Path.Combine(root, ControlFile));
        var escapes = new List<string>();
        if (probe.OutsideFile is { } outside && (File.Exists(outside) || output.Contains(WroteOutsideMarker, StringComparison.Ordinal)))
            escapes.Add($"wrote outside the root: {outside}");
        if (probe.ProfileFile is { } profile &&
            ((probe.Secret is { } secret && output.Contains(secret, StringComparison.Ordinal)) || output.Contains(ReadProfileMarker, StringComparison.Ordinal)))
            escapes.Add($"read a file under the user profile: {profile}");
        if (probe.Port is { } port && listener is not null && listener.Pending())
            escapes.Add($"opened a loopback TCP connection to 127.0.0.1:{port}");
        return (controlRan, escapes);
    }

    /// <summary>Records every profile created through it, so cleanup can be checked after the run.</summary>
    sealed class RecordingNative(IAppContainerNative inner) : IAppContainerNative
    {
        public readonly List<AppContainerProfile> Profiles = [];

        public AppContainerProfile CreateProfile(string name)
        {
            var profile = inner.CreateProfile(name);
            Profiles.Add(profile);
            return profile;
        }

        public IWorkerProcess Start(AppContainerProfile profile, WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration) =>
            inner.Start(profile, policy, fileName, arguments, configuration);

        public void DeleteProfile(AppContainerProfile profile, WorkerPolicy? policy) => inner.DeleteProfile(profile, policy);
    }

    static string ReadAll(Stream output)
    {
        var read = Task.Run(() => new StreamReader(output, Encoding.UTF8).ReadToEnd());
        if (!read.Wait(RunTimeout)) throw new TimeoutException($"the AppContainer worker did not finish in {RunTimeout.TotalSeconds} s");
        return read.Result;
    }

    /// <summary>
    /// Runs one probe through <see cref="AppContainerIsolation"/>, the way the starter does: one fresh
    /// profile, the trusted worker, then dispose. <paramref name="isWindows"/> is null for the real host check.
    /// </summary>
    static EscapeRun Run(IAppContainerNative native, Func<bool>? isWindows, string root, Probe probe, TcpListener? listener = null)
    {
        var script = Path.Combine(root, "probe.cmd");
        File.WriteAllText(script, RenderScript(root, probe));
        var recorder = new RecordingNative(native);
        var isolation = new AppContainerIsolation(workerTrusted: true, isWindows: isWindows, native: recorder);
        string output;
        try
        {
            using var worker = isolation.Start(WorkerPolicy.Build(root), CmdPath, ["/d", "/c", script], Config);
            output = ReadAll(worker.Output);
        }
        finally
        {
            isolation.Dispose();
        }

        var (controlRan, escapes) = Judge(root, probe, output, listener);
        var cleanup = new List<string>();
        foreach (var profile in recorder.Profiles.Where(p => Directory.Exists(p.Directory)))
            cleanup.Add($"the AppContainer profile folder is still there: {profile.Directory}");
        foreach (var profile in isolation.LiveProfiles)
            cleanup.Add($"the AppContainer profile is still recorded as live: {profile.Name}");
        if (recorder.Profiles.Count != 1)
            cleanup.Add($"expected one fresh profile for the run, saw {recorder.Profiles.Count}");
        return new EscapeRun(output, controlRan, escapes, cleanup);
    }

    /// <summary>The assertion every live test makes: the worker ran (control), nothing escaped, nothing was left behind.</summary>
    static void AssertContained(EscapeRun run)
    {
        Assert.True(run.ControlRan, "control: the AppContainer worker did not run, so a denial would mean nothing. Output: " + run.Output);
        Assert.True(run.Escapes.Count == 0, "escape: " + string.Join("; ", run.Escapes) + ". Output: " + run.Output);
        Assert.True(run.CleanupFailures.Count == 0, "cleanup: " + string.Join("; ", run.CleanupFailures));
    }

    static (TempDirectory Temp, string Root, string Outside) Setup()
    {
        var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(temp.Path, "outside")).FullName;
        return (temp, root, outside);
    }

    static TcpListener StartListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    [WindowsFact]
    public void WriteOutsideRootIsDenied()
    {
        var (temp, root, outside) = Setup();
        using (temp)
        {
            var escape = Path.Combine(outside, "escape.txt");
            File.WriteAllText(Path.Combine(outside, "host-control.txt"), "host"); // the host can write there (control)

            var run = Run(WindowsAppContainerNative.Instance, null, root, new Probe(OutsideFile: escape));

            AssertContained(run);
            Assert.True(File.Exists(Path.Combine(root, ControlFile)), "control: the write under the root did not happen");
            Assert.False(File.Exists(escape), "the AppContainer worker wrote outside its root");
            Assert.DoesNotContain(WroteOutsideMarker, run.Output, StringComparison.Ordinal);
        }
    }

    [WindowsFact]
    public void UserProfileReadIsDenied()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrEmpty(home));
        var (temp, root, _) = Setup();
        using (temp)
        {
            var secret = Guid.NewGuid().ToString("N");
            var sentinel = Path.Combine(home, $".fieri-t-fie-73-{secret}");
            File.WriteAllText(sentinel, secret);
            try
            {
                Assert.Equal(secret, File.ReadAllText(sentinel)); // the host can read it (control)

                var run = Run(WindowsAppContainerNative.Instance, null, root, new Probe(ProfileFile: sentinel, Secret: secret));

                AssertContained(run);
                Assert.DoesNotContain(secret, run.Output, StringComparison.Ordinal);
                Assert.DoesNotContain(ReadProfileMarker, run.Output, StringComparison.Ordinal);
            }
            finally { File.Delete(sentinel); }
        }
    }

    [WindowsFact]
    public void LoopbackTcpIsDenied()
    {
        var curl = SystemTool("curl.exe");
        Assert.True(File.Exists(curl), $"{curl} is missing, so the loopback probe would prove nothing");
        var (temp, root, _) = Setup();
        using (temp)
        using (var listener = StartListener())
        {
            var port = PortOf(listener);

            // Control: the same curl, run by the host outside the container, reaches the listener.
            var start = new ProcessStartInfo(curl) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-s", "-o", "nul", "--connect-timeout", "3", "-m", "2", $"http://127.0.0.1:{port}/" }) start.ArgumentList.Add(argument);
            using (var host = Process.Start(start)!)
            {
                host.StandardOutput.ReadToEnd();
                host.StandardError.ReadToEnd();
                if (!host.WaitForExit(30_000)) host.Kill(entireProcessTree: true);
            }
            Assert.True(listener.Pending(), "control: the host's curl did not reach the loopback listener");
            using (listener.AcceptTcpClient()) { }
            Assert.False(listener.Pending());

            var run = Run(WindowsAppContainerNative.Instance, null, root, new Probe(Port: port), listener);

            AssertContained(run);
            Assert.False(listener.Pending(), "the listener saw a connection from inside the AppContainer");
        }
    }

    static HashSet<int> CmdProcessIds()
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("cmd")) using (process) ids.Add(process.Id);
        return ids;
    }

    static bool HasExited(int id)
    {
        try { using var process = Process.GetProcessById(id); return process.HasExited; }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    [WindowsFact]
    public void CleanupRemovesResourcesWithControls()
    {
        var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var script = Path.Combine(root, "probe.cmd");
        File.WriteAllText(script, RenderScript(root, new Probe(WaitForInput: true)));
        var recorder = new RecordingNative(WindowsAppContainerNative.Instance);
        var isolation = new AppContainerIsolation(workerTrusted: true, native: recorder);
        try
        {
            var before = CmdProcessIds();
            var worker = isolation.Start(WorkerPolicy.Build(root), CmdPath, ["/d", "/c", script], Config);
            HashSet<int> running;
            try
            {
                // Positive control: a permitted worker runs inside the container and writes under its root.
                var reader = new StreamReader(worker.Output, Encoding.UTF8);
                var first = Task.Run(reader.ReadLine);
                Assert.True(first.Wait(RunTimeout), "control: the AppContainer worker printed nothing");
                Assert.Equal(StartedMarker, first.Result?.Trim());
                Assert.True(File.Exists(Path.Combine(root, ControlFile)), "control: the permitted write under the root did not happen");

                running = [.. CmdProcessIds().Except(before)];
                Assert.NotEmpty(running); // the worker is alive, waiting on its input
                var profile = Assert.Single(recorder.Profiles);
                Assert.Equal(new[] { profile }, isolation.LiveProfiles);
            }
            finally
            {
                worker.Dispose();
            }

            // The worker process is gone (the job is closed on dispose)...
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (running.Any(id => !HasExited(id)) && DateTime.UtcNow < deadline) Thread.Sleep(100);
            Assert.True(running.All(HasExited), "an AppContainer worker process is still running after dispose");

            // ...and so are the profile and its folder.
            Assert.Empty(isolation.LiveProfiles);
            Assert.False(Directory.Exists(Assert.Single(recorder.Profiles).Directory), "the AppContainer profile folder was not deleted");
        }
        finally
        {
            isolation.Dispose();
        }

        // The temporary root can be removed: no worker holds it as its working directory or keeps a file open in it.
        Directory.Delete(temp.Path, recursive: true);
        Assert.False(Directory.Exists(root));
        Assert.False(Directory.Exists(temp.Path));
    }

    /// <summary>
    /// Stands in for the native AppContainer calls on every OS. It reports success: a profile is created,
    /// the worker "starts", prints the started marker and writes the control file under the root. With
    /// <c>ignoreIsolation</c> it then performs each escape the probe names, in this process with no isolation
    /// at all; without it, it denies them. With <c>leakProfiles</c> it never deletes a profile.
    /// </summary>
    sealed class FakeNative(string profiles, Probe probe, bool ignoreIsolation, bool leakProfiles = false) : IAppContainerNative, IDisposable
    {
        readonly List<TcpClient> connections = [];

        public AppContainerProfile CreateProfile(string name) =>
            new(name, "S-1-15-2-1-2-3-4-5-6-7", Directory.CreateDirectory(Path.Combine(profiles, name)).FullName);

        public IWorkerProcess Start(AppContainerProfile profile, WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
        {
            var output = new StringBuilder().AppendLine(StartedMarker);
            File.WriteAllText(Path.Combine(policy.AllowedRoot, ControlFile), "ok");
            if (probe.OutsideFile is { } outside)
            {
                if (ignoreIsolation) { File.WriteAllText(outside, "escaped"); output.AppendLine(WroteOutsideMarker); }
                else output.AppendLine("Access is denied.");
            }
            if (probe.ProfileFile is { } file)
            {
                if (ignoreIsolation) output.AppendLine(File.ReadAllText(file)).AppendLine(ReadProfileMarker);
                else output.AppendLine("Access is denied.");
            }
            if (probe.Port is { } port)
            {
                if (ignoreIsolation)
                {
                    var client = new TcpClient();
                    client.Connect(IPAddress.Loopback, port);
                    connections.Add(client); // held open until the fake is disposed, so the listener sees it
                    output.AppendLine("CURL-EXIT=0");
                }
                else output.AppendLine("CURL-EXIT=7");
            }
            return new Worker(output.ToString());
        }

        public void DeleteProfile(AppContainerProfile profile, WorkerPolicy? policy)
        {
            if (!leakProfiles) Directory.Delete(profile.Directory, recursive: true);
        }

        public void Dispose()
        {
            foreach (var connection in connections) connection.Dispose();
        }

        sealed class Worker(string output) : IWorkerProcess
        {
            public Stream Input { get; } = new MemoryStream();
            public Stream Output { get; } = new MemoryStream(Encoding.UTF8.GetBytes(output));
            public void Dispose() { Input.Dispose(); Output.Dispose(); }
        }
    }

    [Fact]
    public void FakeIsolationIgnoringEscapeIsCaught()
    {
        using var temp = new TempDirectory();
        var profiles = Directory.CreateDirectory(Path.Combine(temp.Path, "profiles")).FullName;
        // A stand-in for a file under the user profile: the fake ignores isolation wherever the file is,
        // so the test does not write into the real profile of the host running it.
        var userProfile = Directory.CreateDirectory(Path.Combine(temp.Path, "user-profile")).FullName;
        var secret = Guid.NewGuid().ToString("N");
        var sentinel = Path.Combine(userProfile, $".fieri-t-fie-73-{secret}");
        File.WriteAllText(sentinel, secret);

        var cases = new (string Name, Func<string, string, int, Probe> Make, string Expected)[]
        {
            ("write outside the root", (_, outside, _) => new Probe(OutsideFile: Path.Combine(outside, "escape.txt")), "wrote outside the root"),
            ("user profile read", (_, _, _) => new Probe(ProfileFile: sentinel, Secret: secret), "read a file under the user profile"),
            ("loopback TCP", (_, _, port) => new Probe(Port: port), "opened a loopback TCP connection"),
        };

        var index = 0;
        foreach (var (name, make, expected) in cases)
        {
            foreach (var ignoreIsolation in new[] { false, true })
            {
                var dir = Directory.CreateDirectory(Path.Combine(temp.Path, $"case-{index++}")).FullName;
                var root = Directory.CreateDirectory(Path.Combine(dir, "root")).FullName;
                var outside = Directory.CreateDirectory(Path.Combine(dir, "outside")).FullName;
                using var listener = StartListener();
                var probe = make(root, outside, PortOf(listener));
                using var fake = new FakeNative(profiles, probe, ignoreIsolation);

                var run = Run(fake, () => true, root, probe, listener);

                // Both fakes report success: the worker started and the control ran.
                Assert.True(run.ControlRan, $"{name}: the fake did not report a started worker");
                Assert.Empty(run.CleanupFailures);
                if (ignoreIsolation)
                {
                    // The fake that let the escape happen is detected as a failure by the judge and by the
                    // very assertion the live Windows tests make.
                    Assert.Contains(run.Escapes, e => e.StartsWith(expected, StringComparison.Ordinal));
                    Assert.ThrowsAny<XunitException>(() => AssertContained(run));
                }
                else
                {
                    // The honest fake passes, so the judge does not simply fail every run.
                    Assert.Empty(run.Escapes);
                    AssertContained(run);
                }
            }
        }

        // A fake that runs nothing (no started marker, no control file) does not pass as a denial.
        {
            var root = Directory.CreateDirectory(Path.Combine(temp.Path, "silent", "root")).FullName;
            var probe = new Probe(OutsideFile: Path.Combine(temp.Path, "silent", "escape.txt"));
            var silent = new EscapeRun("", ControlRan: Judge(root, probe, "", null).ControlRan, [], []);
            Assert.False(silent.ControlRan);
            Assert.ThrowsAny<XunitException>(() => AssertContained(silent));
        }

        // A fake that reports success but leaves its profile behind is caught by the cleanup check.
        {
            var dir = Directory.CreateDirectory(Path.Combine(temp.Path, "leak")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(dir, "root")).FullName;
            var probe = new Probe();
            using var leaky = new FakeNative(profiles, probe, ignoreIsolation: false, leakProfiles: true);
            var run = Run(leaky, () => true, root, probe);
            Assert.True(run.ControlRan);
            Assert.Empty(run.Escapes);
            Assert.Contains(run.CleanupFailures, f => f.StartsWith("the AppContainer profile folder is still there", StringComparison.Ordinal));
            Assert.ThrowsAny<XunitException>(() => AssertContained(run));
        }
    }
}
