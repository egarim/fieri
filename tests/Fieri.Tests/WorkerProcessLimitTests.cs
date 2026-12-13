using System.Diagnostics;
using Fieri.Core;
using Xunit;
using static WorkerProcessLimitTests;

// T-FIE-23: per-call timeout for worker calls, and the whole process tree killed on timeout, on a
// clean exit and on disposal. These are Linux process tests: they start real processes through
// /bin/sh and read /proc to decide whether a PID still runs. They are not a sandbox (R-SEC1).
public sealed class WorkerProcessLimitTests
{
    const string Shell = "/bin/sh";

    static WorkerProcessRunner ShellRunner(string script, WorkerExecutionOptions? options = null, params string[] scriptArguments) =>
        new(Shell, ["-c", script, "worker", .. scriptArguments], options);

    /// <summary>True while the PID exists and is not a zombie. A killed, unreaped process no longer runs.</summary>
    static bool IsRunning(int pid)
    {
        string text;
        try { text = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
        var state = text[(text.LastIndexOf(')') + 2)..][0];
        return state is not ('Z' or 'X');
    }

    /// <summary>Waits briefly for a just-killed PID to stop; SIGKILL delivery is asynchronous.</summary>
    static bool StopsRunning(int pid)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(3))
        {
            if (!IsRunning(pid)) return true;
            Thread.Sleep(10);
        }
        return !IsRunning(pid);
    }

    static int WaitForPid(string path)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path).Trim();
                if (int.TryParse(text, out var pid) && pid > 0) return pid;
            }
            Thread.Sleep(20);
        }
        Assert.Fail($"The worker never wrote a child PID to {path}.");
        return 0;
    }

    sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fieri-t-fie-23-limits-{Guid.NewGuid():N}.pid");
        public void Dispose() { try { File.Delete(Path); } catch (IOException) { } }
    }

    // AC1: the default is 30 seconds; the options value overrides the default and the call value
    // overrides the options value. A real call shows each resolution in the result's Timeout.
    [LinuxFact]
    public async Task DefaultTimeoutIs30SecondsAndPerCallOverrides()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.DefaultCallTimeout);
        Assert.Null(new WorkerExecutionOptions().CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, null));
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, new WorkerExecutionOptions()));

        var options = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(250) };
        Assert.Equal(TimeSpan.FromMilliseconds(250), WorkerExecutionOptions.ResolveTimeout(null, options));
        Assert.Equal(TimeSpan.FromMilliseconds(50), WorkerExecutionOptions.ResolveTimeout(TimeSpan.FromMilliseconds(50), options));


        // No call timeout: the options value applies to a worker that would sleep for 600 seconds.
        var fromOptions = await ShellRunner("sleep 600", options).CallAsync();
        Assert.Equal(WorkerCallStatus.TimedOut, fromOptions.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(250), fromOptions.Timeout);

        // The call's 50 ms wins over the options' 250 ms.
        var fromCall = await ShellRunner("sleep 600", new WorkerExecutionOptions { CallTimeout = TimeSpan.FromSeconds(30) })
            .CallAsync(timeout: TimeSpan.FromMilliseconds(50));
        Assert.Equal(WorkerCallStatus.TimedOut, fromCall.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(50), fromCall.Timeout);
    }

    // AC3 and AC4: a 1 second timeout against a worker whose child sleeps 600 seconds returns
    // TimedOut within 10 seconds without throwing, and neither the worker nor the child is running
    // afterwards. A zombie counts as not running.
    [LinuxFact]
    public async Task HangingCallKillsWorkerAndChildren()
    {
        using var pidFile = new TempFile();
        var clock = Stopwatch.StartNew();
        var result = await ShellRunner("""sleep 600 & echo $! > "$1"; wait""", null, pidFile.Path)
            .CallAsync(timeout: TimeSpan.FromSeconds(1));
        clock.Stop();

        Assert.Equal(WorkerCallStatus.TimedOut, result.Status);
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Timeout);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"The call took {clock.Elapsed}; it did not return within 10 seconds.");

        var child = WaitForPid(pidFile.Path);
        Assert.NotEqual(result.ProcessId, child);
        Assert.True(StopsRunning(result.ProcessId), $"Worker PID {result.ProcessId} is still running after the timeout.");
        Assert.True(StopsRunning(child), $"Child PID {child} survived the timeout.");
    }

    // AC5: a worker that starts a child and exits cleanly leaves no process behind: the child is
    // not running when the call returns.
    [LinuxFact]
    public async Task CleanExitLeavesNoProcessBehind()
    {
        using var pidFile = new TempFile();
        var result = await ShellRunner("""sleep 600 & echo $! > "$1"; exit 0""", null, pidFile.Path)
            .CallAsync(timeout: TimeSpan.FromSeconds(10));

        Assert.Equal(WorkerCallStatus.Completed, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Succeeded);

        var child = WaitForPid(pidFile.Path);
        Assert.NotEqual(result.ProcessId, child);
        Assert.True(StopsRunning(child), $"Orphaned child PID {child} survived the worker's clean exit.");
    }

    // AC6: disposing the worker while a child is still running kills that child.
    [LinuxFact]
    public void DisposeKillsRemainingChildren()
    {
        using var pidFile = new TempFile();
        var launcher = new ProcessWorkerLauncher(Shell,
            ["-c", """sleep 600 & echo $! > "$1"; wait""", "worker", pidFile.Path]);
        var configuration = new WorkerConfiguration(true, "t-fie-23-dispose");

        using (var worker = launcher.Start(configuration))
        {
            var child = WaitForPid(pidFile.Path);
            Assert.True(IsRunning(child), $"Child PID {child} was not running before the worker was disposed.");

            // Leaving the using block disposes the worker.
        }

        var childPid = WaitForPid(pidFile.Path);
        Assert.True(StopsRunning(childPid), $"Child PID {childPid} survived disposal of the worker.");
    }
}

// T-FIE-64: the tests of this file that assert on every OS. They moved here unchanged from the class
// above, which holds only OS-bound tests ([LinuxFact], [UnixFact], [WindowsFact] or [MacFact]), so they
// keep running on every host.
public sealed class WorkerProcessLimitAnyOsTests
{
    // AC2: zero or negative timeouts, in the options or per call, throw ArgumentOutOfRangeException
    // before any process starts. The executable path does not exist, so a process attempt would
    // fail with a different exception.
    [Fact]
    public async Task NonPositiveTimeoutIsRejected()
    {
        const string missingExecutable = "/fieri-t-fie-23/does-not-exist";

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WorkerProcessRunner(missingExecutable, [], new WorkerExecutionOptions { CallTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WorkerProcessRunner(missingExecutable, [], new WorkerExecutionOptions { CallTimeout = TimeSpan.FromSeconds(-1) }));

        var runner = new WorkerProcessRunner(missingExecutable, []);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.CallAsync(timeout: TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.CallAsync(timeout: TimeSpan.FromSeconds(-1)));
    }

    // T-FIE-64: the timeout-resolution checks of DefaultTimeoutIs30SecondsAndPerCallOverrides. That test is
    // [LinuxFact] now (its real calls need /bin/sh); these pure checks keep running on every OS, as before.
    [Fact]
    public void TimeoutResolution_OnEveryOs()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.DefaultCallTimeout);
        Assert.Null(new WorkerExecutionOptions().CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, null));
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, new WorkerExecutionOptions()));
        var options = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(250) };
        Assert.Equal(TimeSpan.FromMilliseconds(250), WorkerExecutionOptions.ResolveTimeout(null, options));
        Assert.Equal(TimeSpan.FromMilliseconds(50), WorkerExecutionOptions.ResolveTimeout(TimeSpan.FromMilliseconds(50), options));
    }
}
