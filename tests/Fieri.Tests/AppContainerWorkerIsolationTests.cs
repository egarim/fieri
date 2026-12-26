using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Fieri.Core;
using Xunit;

// T-FIE-72: the opt-in, owner-approved, unreviewed WorkerIsolation=appcontainer mode. Every test here
// uses fakes for the platform check and the native AppContainer calls, so it runs on every OS and
// starts no process. Nothing here shows that Windows enforces anything (R-SEC1). T-FIE-74 adds the bounded
// stderr capture of the contained worker and the record of the 2026-12-15 Windows run in the docs.
public sealed class AppContainerWorkerIsolationTests
{
    sealed class FakeWorkerProcess : IWorkerProcess
    {
        public bool Disposed;
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = new MemoryStream();
        public void Dispose() => Disposed = true;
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

    sealed class RecordingFactory
    {
        public int Calls;
        public IWorkerProcessLauncher Create(string fileName, IReadOnlyList<string> arguments) { Calls++; return new CountingLauncher(); }
    }

    /// <summary>
    /// Stands in for userenv and CreateProcess: a profile is a real directory under a temp folder,
    /// deleted by <see cref="DeleteProfile"/>. Either step can be made to fail.
    /// </summary>
    sealed class FakeNative(string parent, Exception? createFailure = null, Exception? startFailure = null) : IAppContainerNative
    {
        public int Creates, Starts, Deletes;
        public readonly List<AppContainerProfile> Created = [];
        public FakeWorkerProcess? Worker;

        public AppContainerProfile CreateProfile(string name)
        {
            Creates++;
            if (createFailure is not null) throw createFailure;
            var directory = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
            var profile = new AppContainerProfile(name, "S-1-15-2-1-2-3-4-5-6-7", directory);
            Created.Add(profile);
            return profile;
        }

        public IWorkerProcess Start(AppContainerProfile profile, WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
        {
            Starts++;
            if (startFailure is not null) throw startFailure;
            return Worker = new FakeWorkerProcess();
        }

        public void DeleteProfile(AppContainerProfile profile, WorkerPolicy? policy)
        {
            Deletes++;
            Directory.Delete(profile.Directory, recursive: true);
        }
    }

    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-72-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static readonly WorkerConfiguration Enabled = new(true, "t-fie-72");
    const string WorkerFile = "/fieri-t-fie-72/worker";
    static readonly string[] WorkerArguments = ["worker"];

    sealed record Rig(IsolatedWorkerStarter Starter, CountingLauncher Plain, CountingMxcLocator Mxc, RecordingFactory BwrapStarts, RecordingFactory SeatbeltStarts, AppContainerIsolation AppContainer)
    {
        public void AssertNothingElseStarted()
        {
            Assert.Equal(0, Plain.Calls);
            Assert.Equal(0, Mxc.Lookups);
            Assert.Equal(0, BwrapStarts.Calls);
            Assert.Equal(0, SeatbeltStarts.Calls);
        }
    }

    // bwrap and Seatbelt are both made available (Linux and macOS simulated, tools "found"), so a
    // fallback to either would be seen as a call on its factory.
    static Rig Build(WorkerIsolation isolation, bool windows, IAppContainerNative native, bool trusted = true, Func<bool>? isWindows = null)
    {
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var bwrapStarts = new RecordingFactory();
        var seatbeltStarts = new RecordingFactory();
        var bwrap = new BwrapSandbox(environment: _ => null, isLinux: () => true, launcherFactory: bwrapStarts.Create);
        var seatbelt = new SeatbeltIsolation(workerTrusted: true, isMacOS: () => true, launcherFactory: seatbeltStarts.Create, environment: _ => null);
        var appContainer = new AppContainerIsolation(workerTrusted: trusted, isWindows: isWindows ?? (() => windows), native: native);
        var starter = new IsolatedWorkerStarter(isolation, plain, mxc, WorkerFile, WorkerArguments, bwrap,
            jobObjectIsolation: new JobObjectIsolation(isWindowsHost: windows), seatbeltIsolation: seatbelt, appContainerIsolation: appContainer);
        return new Rig(starter, plain, mxc, bwrapStarts, seatbeltStarts, appContainer);
    }

    [Fact]
    public void ParseAppContainerMode()
    {
        Assert.Equal(WorkerIsolation.AppContainer, WorkerIsolationSetting.Parse("appcontainer"));
        Assert.Equal(WorkerIsolation.AppContainer, WorkerIsolationSetting.Parse(" AppContainer "));
        Assert.Equal("appcontainer", WorkerIsolation.AppContainer.ToString().ToLowerInvariant());

        var unknown = Assert.Throws<ArgumentException>(() => WorkerIsolationSetting.Parse("app-container"));
        Assert.Contains("Unknown WorkerIsolation 'app-container'", unknown.Message);
        Assert.Contains("'appcontainer'", unknown.Message);
        Assert.Throws<ArgumentException>(() => WorkerIsolationSetting.Parse("sandbox"));
    }

    [Fact]
    public void RefusesOffWindowsNamed()
    {
        using var temp = new TempDirectory();
        var native = new FakeNative(temp.Path);
        var rig = Build(WorkerIsolation.AppContainer, windows: false, native);

        var result = rig.Starter.Start(Enabled, temp.Path);

        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.Equal(AppContainerIsolation.NotWindowsRefusal, result.Refusal);
        Assert.Contains("AppContainer", result.Refusal);
        Assert.Contains("WorkerIsolation=appcontainer refused", result.Refusal);
        Assert.Contains("not Windows", result.Refusal);
        foreach (var other in new[] { "bwrap", "seatbelt", "Seatbelt", "mxc", "MXC" })
            Assert.DoesNotContain(other, result.Refusal);
        Assert.Equal(0, native.Creates);
        Assert.Equal(0, native.Starts);
        rig.AssertNothingElseStarted();

        // The isolation itself refuses too, before any native call.
        var direct = Assert.Throws<PlatformNotSupportedException>(() =>
            rig.AppContainer.Start(WorkerPolicy.Build(temp.Path), WorkerFile, WorkerArguments, Enabled));
        Assert.Contains("AppContainer", direct.Message);
        Assert.Equal(0, native.Creates);
    }

    [Fact]
    public void FailureNoFallback()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var profiles = Directory.CreateDirectory(Path.Combine(temp.Path, "profiles")).FullName;

        Exception[] failures =
        [
            new COMException("CreateAppContainerProfile failed (simulated).", unchecked((int)0x80070005)),
            new Win32Exception(5, "CreateProcess in the AppContainer failed (simulated)."),
        ];
        foreach (var (failure, atCreate) in new[] { (failures[0], true), (failures[1], false) })
        {
            var native = atCreate ? new FakeNative(profiles, createFailure: failure) : new FakeNative(profiles, startFailure: failure);
            var rig = Build(WorkerIsolation.AppContainer, windows: true, native);

            var result = rig.Starter.Start(Enabled, root);

            Assert.False(result.Started);
            Assert.Null(result.Worker);
            Assert.NotNull(result.Refusal);
            Assert.StartsWith("WorkerIsolation=appcontainer refused: the AppContainer start failed", result.Refusal);
            Assert.Contains(failure.Message, result.Refusal);
            Assert.Contains("nothing else was tried", result.Refusal);
            // One attempt only: no retry of the profile or the start, and no other isolation mode.
            Assert.Equal(1, native.Creates);
            Assert.Equal(atCreate ? 0 : 1, native.Starts);
            rig.AssertNothingElseStarted();
            Assert.Empty(rig.AppContainer.LiveProfiles);
        }

        // An exception that is not a native start failure is not turned into a refusal or a fallback.
        var odd = new FakeNative(profiles, startFailure: new InvalidOperationException("not a native failure"));
        var oddRig = Build(WorkerIsolation.AppContainer, windows: true, odd);
        Assert.Throws<InvalidOperationException>(() => oddRig.Starter.Start(Enabled, root));
        oddRig.AssertNothingElseStarted();
        oddRig.AppContainer.Dispose();
        Assert.Empty(Directory.GetDirectories(profiles));

        // An untrusted worker is refused by name before any native call.
        var untrusted = new FakeNative(profiles);
        var untrustedRig = Build(WorkerIsolation.AppContainer, windows: true, untrusted, trusted: false);
        var refused = untrustedRig.Starter.Start(Enabled, root);
        Assert.Equal(AppContainerIsolation.UntrustedRefusal, refused.Refusal);
        Assert.Equal(0, untrusted.Creates);
        untrustedRig.AssertNothingElseStarted();
    }

    [Fact]
    public void DisposeDeletesProfile()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var profiles = Directory.CreateDirectory(Path.Combine(temp.Path, "profiles")).FullName;
        var policy = WorkerPolicy.Build(root);

        // After a successful start: the profile exists while the worker runs; disposing it deletes it.
        var native = new FakeNative(profiles);
        using (var isolation = new AppContainerIsolation(workerTrusted: true, isWindows: () => true, native: native))
        {
            var worker = isolation.Start(policy, WorkerFile, WorkerArguments, Enabled);
            var profile = Assert.Single(native.Created);
            Assert.StartsWith(AppContainerIsolation.ProfileNamePrefix, profile.Name);
            Assert.True(Directory.Exists(profile.Directory));
            Assert.Equal(new[] { profile }, isolation.LiveProfiles);

            worker.Dispose();
            Assert.True(native.Worker!.Disposed);
            Assert.False(Directory.Exists(profile.Directory));
            Assert.Empty(isolation.LiveProfiles);
            Assert.Equal(1, native.Deletes);
        }
        Assert.Equal(1, native.Deletes); // disposing the isolation afterwards does not delete twice

        // After a successful start, disposing the isolation also deletes a profile still in use.
        var kept = new FakeNative(profiles);
        var keeper = new AppContainerIsolation(workerTrusted: true, isWindows: () => true, native: kept);
        _ = keeper.Start(policy, WorkerFile, WorkerArguments, Enabled);
        var keptProfile = Assert.Single(kept.Created);
        Assert.True(Directory.Exists(keptProfile.Directory));
        keeper.Dispose();
        Assert.False(Directory.Exists(keptProfile.Directory));

        // After a failed start that had created the profile: it stays recorded until Dispose deletes it.
        var failing = new FakeNative(profiles, startFailure: new Win32Exception(5, "simulated start failure"));
        var failed = new AppContainerIsolation(workerTrusted: true, isWindows: () => true, native: failing);
        Assert.Throws<Win32Exception>(() => failed.Start(policy, WorkerFile, WorkerArguments, Enabled));
        var leftOver = Assert.Single(failing.Created);
        Assert.True(Directory.Exists(leftOver.Directory));
        Assert.Equal(new[] { leftOver }, failed.LiveProfiles);
        failed.Dispose();
        Assert.False(Directory.Exists(leftOver.Directory));
        Assert.Empty(failed.LiveProfiles);
        failed.Dispose(); // idempotent
        Assert.Equal(1, failing.Deletes);

        // Through the starter, a failed start's profile is deleted before the refusal is returned.
        var viaStarter = new FakeNative(profiles, startFailure: new Win32Exception(5, "simulated start failure"));
        var rig = Build(WorkerIsolation.AppContainer, windows: true, viaStarter);
        var result = rig.Starter.Start(Enabled, root);
        Assert.False(result.Started);
        Assert.False(Directory.Exists(Assert.Single(viaStarter.Created).Directory));

        Assert.Empty(Directory.GetDirectories(profiles));
    }

    [Fact]
    public void DefaultNeverUsesAppContainer()
    {
        Assert.NotEqual(WorkerIsolation.AppContainer, default);
        Assert.Equal(WorkerIsolation.Default, default(WorkerIsolation));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(null));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(""));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse("default"));

        using var temp = new TempDirectory();
        var native = new FakeNative(temp.Path);
        var hostChecks = 0;
        var rig = Build(WorkerIsolation.Default, windows: true, native, isWindows: () => { hostChecks++; return true; });

        var result = rig.Starter.Start(Enabled, temp.Path);

        Assert.True(result.Started);
        Assert.Equal(1, rig.Plain.Calls);
        Assert.Null(result.Policy);
        Assert.Equal(WorkerIsolation.Default, rig.Starter.Isolation);
        Assert.Equal(0, hostChecks); // the AppContainer host check is never even asked
        Assert.Equal(0, native.Creates);
        Assert.Equal(0, native.Starts);
        Assert.Empty(rig.AppContainer.LiveProfiles);
        Assert.Empty(Directory.GetDirectories(temp.Path));

        // A starter built with no AppContainer seam at all also takes the plain path.
        var plain = new CountingLauncher();
        var bare = new IsolatedWorkerStarter(WorkerIsolation.Default, plain, new CountingMxcLocator(), WorkerFile, WorkerArguments);
        Assert.True(bare.Start(Enabled, temp.Path).Started);
        Assert.Equal(1, plain.Calls);
    }

    [Fact]
    public void CommandLine_QuotesArgumentsForWindows()
    {
        Assert.Equal(@"C:\dotnet\dotnet.exe worker --token abc",
            WindowsAppContainerNative.CommandLine([@"C:\dotnet\dotnet.exe", "worker", "--token", "abc"]));
        // A trailing backslash only needs doubling inside quotes; "d\" alone needs no quotes.
        Assert.Equal(@"""C:\Program Files\dotnet\dotnet.exe"" """" ""a \""b\"" c"" d\ ""e f\\""",
            WindowsAppContainerNative.CommandLine([@"C:\Program Files\dotnet\dotnet.exe", "", "a \"b\" c", @"d\", @"e f\"]));
        Assert.Throws<ArgumentException>(() => WindowsAppContainerNative.CommandLine(["a\0b"]));
    }

    [Fact]
    public void RealNative_RefusesOffWindows()
    {
        if (OperatingSystem.IsWindows()) return; // on Windows the real calls would run; this checks only the refusal
        var error = Assert.Throws<PlatformNotSupportedException>(() => WindowsAppContainerNative.Instance.CreateProfile("fieri.worker.test"));
        Assert.Equal(AppContainerIsolation.NotWindowsRefusal, error.Message);
    }

    [Fact]
    public async Task Keeps_Last_8KiB_Of_Stderr()
    {
        // The capture the contained worker uses for its stderr pipe, fed through a real anonymous pipe.
        // 1 MiB is far more than any pipe buffer, so the writer finishes only if the capture keeps draining.
        var marker = Encoding.ASCII.GetBytes("FIERI-TAIL-" + Guid.NewGuid().ToString("N"));
        var data = new byte[1024 * 1024 + marker.Length];
        for (var i = 0; i < data.Length - marker.Length; i++) data[i] = (byte)('a' + i % 26);
        marker.CopyTo(data, data.Length - marker.Length);

        var capture = new BoundedStderrCapture();
        using var reader = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var writerEnd = new AnonymousPipeClientStream(PipeDirection.Out, reader.ClientSafePipeHandle);
        var drain = capture.Drain(reader);
        var writer = Task.Run(() =>
        {
            using (writerEnd)
                for (var offset = 0; offset < data.Length; offset += 3000)
                    writerEnd.Write(data, offset, Math.Min(3000, data.Length - offset));
        });

        Assert.True(await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(30))) == writer, "the stderr writer blocked: the capture did not drain the pipe");
        Assert.True(await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(30))) == drain, "the capture did not finish after the writer closed the pipe");
        await writer;

        var tail = capture.Tail();
        Assert.Equal(8192, BoundedStderrCapture.Capacity);
        Assert.Equal(8192, tail.Length);
        Assert.Equal(data.LongLength, capture.TotalBytes);
        Assert.True(tail.AsSpan().EndsWith(marker), "the tail does not end with the marker");
        Assert.True(tail.AsSpan().SequenceEqual(data.AsSpan(data.Length - 8192)), "the tail is not the last 8 KiB written");

        // Appends of every size, across the ring's wrap point, keep exactly the last 8 KiB.
        var ring = new BoundedStderrCapture();
        var written = new List<byte>();
        var random = new Random(74);
        foreach (var size in new[] { 0, 1, 100, 8191, 2, 8192, 5000, 9000, 3, 4096, 4097 })
        {
            var chunk = new byte[size];
            random.NextBytes(chunk);
            ring.Append(chunk);
            written.AddRange(chunk);
            var expected = written.Skip(Math.Max(0, written.Count - 8192)).ToArray();
            Assert.Equal(expected, ring.Tail());
        }

        // A short stderr is kept whole.
        var small = new BoundedStderrCapture();
        small.Append("boom"u8);
        Assert.Equal("boom"u8.ToArray(), small.Tail());
    }

    [Fact]
    public void Windows_Run_And_Fix_Status_Recorded()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Fieri.slnx"))) repo = repo.Parent;
        Assert.NotNull(repo);

        foreach (var doc in new[] { "docs/WINDOWS-WORKER-SANDBOX.md", "docs/VERIFICATION-MATRIX.md" })
        {
            var path = Path.Combine(repo.FullName, doc);
            Assert.True(File.Exists(path), $"{doc} does not exist");
            var text = File.ReadAllText(path);
            Assert.True(text.Contains("2026-12-15", StringComparison.Ordinal), $"{doc} does not record the 2026-12-15 Windows run");
            Assert.True(text.Contains("12 of 16", StringComparison.Ordinal), $"{doc} does not record that the 2026-12-15 Windows run passed 12 of 16");

            // An explicit T-FIE-74 status on one line: ran on Windows with the host named, or not run on Windows yet.
            var status = text.Split('\n').Where(l => l.Contains("T-FIE-74", StringComparison.Ordinal) &&
                (l.Contains("not run on Windows yet", StringComparison.Ordinal) ||
                 System.Text.RegularExpressions.Regex.IsMatch(l, @"ran on Windows on host `[^`]+`"))).ToList();
            Assert.True(status.Count > 0, $"{doc} has no explicit T-FIE-74 Windows status (\"not run on Windows yet\" or \"ran on Windows on host `<host>`\")");
            Assert.Contains("unreviewed", text, StringComparison.Ordinal);
        }
    }
}
