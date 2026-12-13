using System.Diagnostics;
using Fieri.Core;
using Xunit;
using static JobObjectWorkerLimitsTests;

// T-FIE-42: the opt-in WorkerIsolation=jobobject mode. The parse, refusal, default-path and mapping
// tests use fakes or pure data and run on every host; since T-FIE-64 they are in JobObjectWorkerLimitsAnyOsTests
// at the end of this file. Refuses_JobObject_OnNonWindows is [UnixFact] (skipped, not applicable, on Windows).
// The five live tests create a real Job Object and are [WindowsFact]; elsewhere they report as skipped with
// the reason and assert nothing. They need a person to run them on a Windows machine. These are limits, not a sandbox (R-SEC1).
public sealed class JobObjectWorkerLimitsTests
{
    internal sealed class FakeWorkerProcess : IWorkerProcess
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

    internal sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-42-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    internal static readonly WorkerConfiguration Enabled = new(true, "t-fie-42");
    internal const string WorkerFile = "/fieri-t-fie-42/worker";
    internal static readonly string[] WorkerArguments = ["worker"];

    // ---- Parsing ----

    // ---- Refusal off Windows ----

    sealed class CountingBwrapSandbox
    {
        public int PlatformChecks, EnvironmentReads, Launches;
        public BwrapSandbox Sandbox { get; }
        public CountingBwrapSandbox() => Sandbox = new BwrapSandbox(
            environment: _ => { EnvironmentReads++; return null; },
            isLinux: () => { PlatformChecks++; return true; },
            launcherFactory: (_, _) => { Launches++; return new CountingLauncher(); });
    }

    [UnixFact]
    public void Refuses_JobObject_OnNonWindows()
    {

        using var root = new TempDirectory();
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var bwrap = new CountingBwrapSandbox();
        var result = new IsolatedWorkerStarter(WorkerIsolation.JobObject, plain, mxc, WorkerFile, WorkerArguments,
                bwrapSandbox: bwrap.Sandbox, jobObjectIsolation: new JobObjectIsolation())
            .Start(Enabled, root.Path);

        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.Equal(JobObjectIsolation.NotWindowsRefusal, result.Refusal);
        Assert.Contains("not Windows", result.Refusal);
        Assert.Contains("not fall back", result.Refusal);
        Assert.Equal(0, plain.Calls);               // no unisolated fallback
        Assert.Equal(0, mxc.Lookups);               // no MXC fallback
        Assert.Equal(0, bwrap.PlatformChecks);      // bwrap was not selected...
        Assert.Equal(0, bwrap.EnvironmentReads);    // ...nor looked up on PATH...
        Assert.Equal(0, bwrap.Launches);            // ...nor launched
    }

    // ---- Default unchanged ----

    // ---- Limit mapping (pure data, any platform) ----

    // ---- Live caps: Windows only ----

    // The live tests use the shared [WindowsFact] (PlatformFacts.cs, T-FIE-64): off Windows they are
    // skipped with the reason, asserting nothing, since no Job Object can be created there.

    static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    /// <summary>Starts cmd.exe on a batch file that first waits for one line on stdin, so it is in the job before it does anything.</summary>
    static Process StartWaitingBatch(TempDirectory temp, string batch)
    {
        var script = Path.Combine(temp.Path, "worker.cmd");
        File.WriteAllText(script, "@echo off\r\nset /p go=\r\n" + batch.Replace("\n", "\r\n") + "\r\n");
        var start = new ProcessStartInfo(Cmd)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = temp.Path,
        };
        foreach (var argument in new[] { "/d", "/c", "worker.cmd" }) start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    static void Go(Process process)
    {
        process.StandardInput.WriteLine("go");
        process.StandardInput.Flush();
    }

    /// <summary>The worker tries to start <paramref name="children"/> long-lived children; each that starts leaves a marker file.</summary>
    static int ChildrenStarted(WorkerProcessLimits limits, int children)
    {
        using var temp = new TempDirectory();
        using var job = JobObject.Create(limits);
        using var worker = StartWaitingBatch(temp,
            $"for /L %%i in (1,1,{children}) do start \"\" /b cmd.exe /d /c \"type nul > child%%i & ping -n 30 127.0.0.1 >nul\"\n" +
            "ping -n 4 127.0.0.1 >nul");
        job.Assign(worker);
        Go(worker);
        worker.WaitForExit(15_000);
        Thread.Sleep(1000);
        return Directory.GetFiles(temp.Path, "child*").Length;
    }

    [WindowsFact]
    public void Worker_in_a_job_with_active_process_limit_P_cannot_start_a_P_plus_first_process()
    {
        const int P = 3;
        // Control: with room to spare, all P children start (worker + P = P + 1 processes and more).
        Assert.Equal(P, ChildrenStarted(new WorkerProcessLimits(64, WorkerProcessLimits.Default.MaxMemoryBytes), P));
        // Capped at P: the worker counts as one, so its P children would be the (P+1)th process; not all start.
        var started = ChildrenStarted(new WorkerProcessLimits(P, WorkerProcessLimits.Default.MaxMemoryBytes), P);
        Assert.True(started < P, $"With an active-process limit of {P}, {started} of {P} children started; the job did not cap them.");
    }

    [WindowsFact]
    public void Worker_that_exceeds_the_memory_limit_is_terminated()
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        Assert.True(File.Exists(powershell), $"powershell.exe not found at {powershell}.");
        using var job = JobObject.Create(new WorkerProcessLimits(16, 256L * 1024 * 1024));
        var start = new ProcessStartInfo(powershell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "[void][Console]::In.ReadLine(); try { $b = New-Object byte[] (1GB); $b[0] = 1 } catch { }; Start-Sleep -Seconds 60; exit 0" })
            start.ArgumentList.Add(argument);
        using var worker = Process.Start(start)!;
        worker.OutputDataReceived += (_, _) => { };
        worker.ErrorDataReceived += (_, _) => { };
        worker.BeginOutputReadLine();
        worker.BeginErrorReadLine();
        job.Assign(worker);
        Go(worker);

        // The worker would sleep for a minute and exit 0; the job ends it well before that.
        Assert.True(worker.WaitForExit(30_000), "The worker that exceeded the memory limit was still running after 30 s.");
        Assert.Equal(unchecked((int)JobObject.MemoryLimitExitCode), worker.ExitCode);
    }

    [WindowsFact]
    public void Closing_the_job_ends_the_worker_and_its_children()
    {
        using var temp = new TempDirectory();
        var job = JobObject.Create(new WorkerProcessLimits(16, WorkerProcessLimits.Default.MaxMemoryBytes));
        using var worker = StartWaitingBatch(temp,
            "start \"\" /b ping -n 120 127.0.0.1\nstart \"\" /b ping -n 120 127.0.0.1\nping -n 120 127.0.0.1 >nul");
        try
        {
            job.Assign(worker);
            Go(worker);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            IReadOnlyList<int> ids;
            while ((ids = job.ProcessIds()).Count(id => id != worker.Id) < 2 && DateTime.UtcNow < deadline)
                Thread.Sleep(100);
            Assert.Contains(worker.Id, ids);
            var children = ids.Where(id => id != worker.Id).Select(id => { try { return Process.GetProcessById(id); } catch (ArgumentException) { return null; } })
                .OfType<Process>().ToList();
            Assert.True(children.Count >= 2, $"Expected the worker's children in the job; found {children.Count}.");

            job.Dispose();

            Assert.True(worker.WaitForExit(10_000), "The worker was still running after its job was closed.");
            foreach (var child in children)
                using (child)
                    Assert.True(child.WaitForExit(10_000), $"Child process {child.Id} was still running after its job was closed.");
        }
        finally
        {
            job.Dispose();
            try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    [WindowsFact]
    public void JobObject_HasKillOnCloseAndLimits()
    {
        var limits = new WorkerProcessLimits(5, 96L * 1024 * 1024);
        using var job = JobObject.Create(limits);

        var info = job.QueryLimitInformation(); // what the OS holds for the job, not the mapping

        var flags = info.BasicLimitInformation.LimitFlags;
        Assert.True(flags.HasFlag(JobObjectLimitFlags.ActiveProcess), $"Active-process limit not set; flags {flags}.");
        Assert.True(flags.HasFlag(JobObjectLimitFlags.ProcessMemory), $"Process memory limit not set; flags {flags}.");
        Assert.True(flags.HasFlag(JobObjectLimitFlags.KillOnJobClose), $"Kill-on-close not set; flags {flags}.");
        Assert.Equal((uint)limits.MaxProcesses, info.BasicLimitInformation.ActiveProcessLimit);
        Assert.Equal((ulong)limits.MaxMemoryBytes, (ulong)info.ProcessMemoryLimit);
    }

    [WindowsFact]
    public void LiveCaps_KillWorker_WhenLimitsExceeded()
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        Assert.True(File.Exists(powershell), $"powershell.exe not found at {powershell}.");
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        // Small caps on both: a few processes, 256 MiB per process.
        using var job = JobObject.Create(new WorkerProcessLimits(4, 256L * 1024 * 1024));
        var start = new ProcessStartInfo(powershell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // The worker waits to be in the job, starts a long-lived child, waits again, then commits past the memory cap.
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "[void][Console]::In.ReadLine(); " +
            $"$c = Start-Process -FilePath '{ping}' -ArgumentList '-n','120','127.0.0.1' -NoNewWindow -PassThru; " +
            "[void][Console]::In.ReadLine(); try { $b = New-Object byte[] (1GB); $b[0] = 1 } catch { }; Start-Sleep -Seconds 60; exit 0" })
            start.ArgumentList.Add(argument);
        using var worker = Process.Start(start)!;
        Process? child = null;
        try
        {
            worker.OutputDataReceived += (_, _) => { };
            worker.ErrorDataReceived += (_, _) => { };
            worker.BeginOutputReadLine();
            worker.BeginErrorReadLine();
            job.Assign(worker);
            Go(worker);

            // The child is started inside the job; find it there.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (child is null && DateTime.UtcNow < deadline)
            {
                foreach (var id in job.ProcessIds().Where(id => id != worker.Id))
                {
                    try
                    {
                        var candidate = Process.GetProcessById(id);
                        if (string.Equals(candidate.ProcessName, "PING", StringComparison.OrdinalIgnoreCase)) { child = candidate; break; }
                        candidate.Dispose();
                    }
                    catch (ArgumentException) { }
                }
                if (child is null) Thread.Sleep(100);
            }
            Assert.NotNull(child);
            Assert.False(child.HasExited, "The worker's child ended before the limit was exceeded.");

            Go(worker); // now exceed the memory cap

            // Both would otherwise run for a minute or more; the job ends them well before that.
            Assert.True(worker.WaitForExit(30_000), "The worker that exceeded the memory limit was still running after 30 s.");
            Assert.Equal(unchecked((int)JobObject.MemoryLimitExitCode), worker.ExitCode);
            Assert.True(child.WaitForExit(10_000), $"Child process {child.Id} was still running after the worker exceeded the limit.");
        }
        finally
        {
            try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { if (child is { HasExited: false }) child.Kill(); } catch (InvalidOperationException) { }
            child?.Dispose();
        }
    }
}

// T-FIE-64: the tests of this file that assert on every OS. They moved here unchanged from the class
// above, which holds only OS-bound tests ([LinuxFact], [UnixFact], [WindowsFact] or [MacFact]), so they
// keep running on every host.
public sealed class JobObjectWorkerLimitsAnyOsTests
{
    [Fact]
    public void Parse_JobObject_FromString()
    {
        Assert.Equal(WorkerIsolation.JobObject, WorkerIsolationSetting.Parse("jobobject"));
        Assert.Equal(WorkerIsolation.JobObject, WorkerIsolationSetting.Parse(" JobObject "));
        Assert.Equal(WorkerIsolation.Mxc, WorkerIsolationSetting.Parse("mxc"));
        Assert.Equal(WorkerIsolation.Bwrap, WorkerIsolationSetting.Parse("bwrap"));
    }

    [Fact]
    public void Refuses_Unknown_WorkerIsolation()
    {
        foreach (var unknown in new[] { "sandbox", "job", "job-object", "windows", "none" })
        {
            WorkerIsolation? selected = null;
            var error = Assert.Throws<ArgumentException>(() => selected = WorkerIsolationSetting.Parse(unknown));
            Assert.Contains($"Unknown WorkerIsolation '{unknown}'", error.Message);
            Assert.Null(selected); // no mode, not even the default, is selected
        }
    }

    [Fact]
    public void Jobobject_is_refused_off_windows_before_any_process_starts_and_never_falls_back()
    {
        using var root = new TempDirectory();
        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        var hosts = new List<JobObjectIsolation> { new(isWindowsHost: false) };
        if (!OperatingSystem.IsWindows()) hosts.Add(new JobObjectIsolation()); // the real host check

        foreach (var host in hosts)
        {
            Assert.False(host.IsWindowsHost);
            var result = new IsolatedWorkerStarter(WorkerIsolation.JobObject, plain, mxc, WorkerFile, WorkerArguments, jobObjectIsolation: host)
                .Start(Enabled, root.Path);

            Assert.False(result.Started);
            Assert.Null(result.Worker);
            Assert.NotNull(result.Refusal);
            Assert.Contains("jobobject", result.Refusal);
            Assert.Contains("Windows", result.Refusal);
            Assert.Contains("not fall back", result.Refusal);
            // Refused before the policy is built, so even a bad root is never consulted.
            Assert.False(new IsolatedWorkerStarter(WorkerIsolation.JobObject, plain, mxc, WorkerFile, WorkerArguments, jobObjectIsolation: host)
                .Start(Enabled, "../not-checked").Started);
            Assert.Throws<PlatformNotSupportedException>(() =>
                host.Start(WorkerPolicy.Build(root.Path), WorkerFile, WorkerArguments, Enabled));
        }

        Assert.Equal(0, plain.Calls); // no unisolated fallback
        Assert.Equal(0, mxc.Lookups); // no MXC fallback
        if (!OperatingSystem.IsWindows())
            Assert.Throws<PlatformNotSupportedException>(() => JobObject.Create(WorkerProcessLimits.Default));
    }

    [Fact]
    public void Unset_isolation_is_the_default_and_requests_no_job_object()
    {
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(null));
        Assert.Equal(WorkerIsolation.Default, WorkerIsolationSetting.Parse(""));
        Assert.Equal(WorkerIsolation.Default, default(WorkerIsolation));
        Assert.NotEqual(WorkerIsolation.JobObject, WorkerIsolationSetting.Parse(null));

        var plain = new CountingLauncher();
        var mxc = new CountingMxcLocator();
        // A host that would refuse jobobject: the default path never consults it, nor the root.
        var starter = new IsolatedWorkerStarter(WorkerIsolationSetting.Parse(null), plain, mxc, WorkerFile, WorkerArguments,
            jobObjectIsolation: new JobObjectIsolation(isWindowsHost: false));
        var result = starter.Start(Enabled, "../not-checked");

        Assert.True(result.Started);
        Assert.Null(result.Refusal);
        Assert.Null(result.Policy);
        Assert.IsType<FakeWorkerProcess>(result.Worker);
        Assert.Equal(1, plain.Calls);
        Assert.Equal(0, mxc.Lookups);
    }

    [Theory]
    [InlineData(1, 1L)]
    [InlineData(7, 123_456_789L)]
    [InlineData(64, 512L * 1024 * 1024)]
    [InlineData(1000, 6L * 1024 * 1024 * 1024)]
    public void Limits_map_to_process_memory_active_process_and_kill_on_close(int processes, long memoryBytes)
    {
        var info = JobObject.ToLimitInformation(new WorkerProcessLimits(processes, memoryBytes));

        const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
        const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        Assert.Equal(JOB_OBJECT_LIMIT_ACTIVE_PROCESS | JOB_OBJECT_LIMIT_PROCESS_MEMORY | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            (uint)info.BasicLimitInformation.LimitFlags);
        Assert.Equal((ulong)memoryBytes, (ulong)info.ProcessMemoryLimit);
        Assert.Equal((uint)processes, info.BasicLimitInformation.ActiveProcessLimit);
        // Nothing else is limited.
        Assert.Equal(0UL, (ulong)info.JobMemoryLimit);
        Assert.Equal(0L, info.BasicLimitInformation.PerProcessUserTimeLimit);
        Assert.Equal(0L, info.BasicLimitInformation.PerJobUserTimeLimit);
    }

    [Fact]
    public void Mapping_refuses_non_positive_limits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => JobObject.ToLimitInformation(new WorkerProcessLimits(0, 1024)));
        Assert.Throws<ArgumentOutOfRangeException>(() => JobObject.ToLimitInformation(new WorkerProcessLimits(1, 0)));
        Assert.Throws<ArgumentNullException>(() => JobObject.ToLimitInformation(null!));
    }
}
