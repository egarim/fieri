using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fieri.Core;
using Xunit;
using static WorkerProcessTimeoutTests;

// T-FIE-23: per-call timeout for worker processes, and the whole process tree killed on timeout or
// on exit. The process tests are Linux tests: they read /proc to decide whether a PID still runs.
public sealed class WorkerProcessTimeoutTests
{
    internal const string Shell = "/bin/sh";

    static WorkerProcessRunner ShellRunner(string script, WorkerExecutionOptions? options = null, params string[] scriptArguments) =>
        new(Shell, ["-c", script, "worker", .. scriptArguments], options);

    /// <summary>True while the PID exists and is not a zombie (a killed, unreaped process no longer runs).</summary>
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

    static int ReadPid(string path)
    {
        Assert.True(File.Exists(path), $"The worker never wrote the child PID to {path}.");
        var text = File.ReadAllText(path).Trim();
        Assert.True(int.TryParse(text, out var pid) && pid > 0, $"Not a PID: '{text}'.");
        return pid;
    }

    sealed class TempFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fieri-t-fie-23-{Guid.NewGuid():N}.pid");
        public void Dispose() { try { File.Delete(Path); } catch (IOException) { } }
    }

    // AC1: with no call timeout and no options timeout the effective timeout is 30 seconds.
    [LinuxFact]
    public async Task DefaultTimeoutIsThirtySeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.DefaultCallTimeout);
        Assert.Null(new WorkerExecutionOptions().CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, null));
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, new WorkerExecutionOptions()));

        // A real call that gives no timeout anywhere runs under the 30 second default.
        var result = await ShellRunner("exit 0").CallAsync();
        Assert.Equal(WorkerCallStatus.Completed, result.Status);
        Assert.True(result.Succeeded);
        Assert.Equal(TimeSpan.FromSeconds(30), result.Timeout);
    }

    // AC2: a 100ms call against a worker that sleeps 5 seconds reports a timeout and the worker is gone.
    [LinuxFact]
    public async Task Timeout_ReturnsTimeoutFailure_WhenProcessExceedsLimit()
    {
        var clock = Stopwatch.StartNew();
        var result = await ShellRunner("sleep 5").CallAsync(timeout: TimeSpan.FromMilliseconds(100));
        clock.Stop();

        Assert.Equal(WorkerCallStatus.TimedOut, result.Status);
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.Null(result.ExitCode);
        Assert.Contains("timed out", result.Error);
        Assert.Equal(TimeSpan.FromMilliseconds(100), result.Timeout);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"The call took {clock.Elapsed}; it waited for the sleep.");
        Assert.True(StopsRunning(result.ProcessId), $"Worker PID {result.ProcessId} is still running.");
    }

    // AC3: on timeout the worker's descendants die too. The worker starts a child, records its PID
    // and waits for it; after a 100ms timeout neither the worker nor the child runs.
    [LinuxFact]
    public async Task Timeout_KillsEntireProcessTree_WhenProcessHangs()
    {
        using var pidFile = new TempFile();
        var result = await ShellRunner("""sleep 30 & echo $! > "$1"; wait""", null, pidFile.Path)
            .CallAsync(timeout: TimeSpan.FromMilliseconds(100));

        Assert.Equal(WorkerCallStatus.TimedOut, result.Status);
        var child = ReadPid(pidFile.Path);
        Assert.NotEqual(result.ProcessId, child);
        Assert.True(StopsRunning(result.ProcessId), $"Worker PID {result.ProcessId} is still running.");
        Assert.True(StopsRunning(child), $"Child PID {child} survived the timeout.");
    }

    // AC4: when the worker exits cleanly (code 0) after starting a child, the orphaned child is killed.
    [LinuxFact]
    public async Task CleanExit_KillsOrphanedChildren()
    {
        using var pidFile = new TempFile();
        var result = await ShellRunner("""sleep 30 & echo $! > "$1"; exit 0""", null, pidFile.Path)
            .CallAsync(timeout: TimeSpan.FromSeconds(10));

        Assert.Equal(WorkerCallStatus.Completed, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Succeeded);
        var child = ReadPid(pidFile.Path);
        Assert.True(StopsRunning(child), $"Orphaned child PID {child} survived the worker's clean exit.");
    }

    // AC4, harder case: a child moved into its own process group (job control) is still in the
    // worker's session and is killed after the worker exits cleanly.
    [LinuxFact]
    public async Task CleanExit_KillsOrphanedChildrenInOtherProcessGroups()
    {
        using var pidFile = new TempFile();
        var result = await ShellRunner("""set -m; sleep 30 & echo $! > "$1"; exit 0""", null, pidFile.Path)
            .CallAsync(timeout: TimeSpan.FromSeconds(10));

        Assert.Equal(0, result.ExitCode);
        var child = ReadPid(pidFile.Path);
        Assert.True(StopsRunning(child), $"Orphaned child PID {child} in its own process group survived.");
    }

    // AC5: a 50ms call timeout wins over a 500ms options timeout; the call fails at about 50ms.
    [LinuxFact]
    public async Task PerCallTimeoutOverridesOptions()
    {
        var options = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(500) };
        Assert.Equal(TimeSpan.FromMilliseconds(50), WorkerExecutionOptions.ResolveTimeout(TimeSpan.FromMilliseconds(50), options));

        var result = await ShellRunner("sleep 5", options).CallAsync(timeout: TimeSpan.FromMilliseconds(50));

        Assert.Equal(WorkerCallStatus.TimedOut, result.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(50), result.Timeout);
        Assert.True(result.Elapsed >= TimeSpan.FromMilliseconds(45), $"Timed out early, after {result.Elapsed}.");
        Assert.True(result.Elapsed < TimeSpan.FromMilliseconds(500), $"Waited {result.Elapsed}: the options timeout applied, not the call's.");
        Assert.True(StopsRunning(result.ProcessId));
    }

    // AC6: with no call timeout, the 50ms options timeout applies to a worker that sleeps 5 seconds.
    [LinuxFact]
    public async Task OptionsTimeoutAppliesWhenCallHasNoTimeout()
    {
        var options = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(50) };
        Assert.Equal(TimeSpan.FromMilliseconds(50), WorkerExecutionOptions.ResolveTimeout(null, options));

        var result = await ShellRunner("sleep 5", options).CallAsync();

        Assert.Equal(WorkerCallStatus.TimedOut, result.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(50), result.Timeout);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(4), $"Waited {result.Elapsed} for the sleep.");
        Assert.True(StopsRunning(result.ProcessId));
    }

    // Caller cancellation is not reported as a timeout, and it still kills the worker.
    [LinuxFact]
    public async Task CallerCancellation_KillsWorkerAndThrows()
    {
        using var pidFile = new TempFile();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ShellRunner("""echo $$ > "$1"; sleep 5""", null, pidFile.Path).CallAsync(timeout: TimeSpan.FromSeconds(10), cancellationToken: cancellation.Token));
        Assert.True(StopsRunning(ReadPid(pidFile.Path)));
    }

    // The runner speaks the T-FIE-21 protocol: a real `fieri worker` answers one framed echo request
    // within the call timeout and then exits on end of input.
    [LinuxFact]
    public async Task RealWorker_AnswersFramedRequestWithinTimeout()
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "Fieri.Cli.dll");
        Assert.True(File.Exists(cli), $"Fieri.Cli.dll not found next to the tests at {cli}.");
        var host = Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current) == "dotnet"
            ? current
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path && File.Exists(path) ? path : "dotnet";

        var runner = new WorkerProcessRunner(host, [cli, "worker", "--token", "t-fie-23"]);
        var request = Encoding.UTF8.GetBytes("""{"id":7,"token":"t-fie-23","capability":"echo","arguments":{"message":"in time"}}""");
        var result = await runner.CallAsync(request, TimeSpan.FromSeconds(60));

        Assert.Equal(WorkerCallStatus.Completed, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.Response);
        using var response = JsonDocument.Parse(result.Response!);
        Assert.Equal(7, response.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("in time", response.RootElement.GetProperty("result").GetProperty("message").GetString());
    }
}

// T-FIE-64: the tests of this file that assert on every OS. They moved here unchanged from the class
// above, which holds only OS-bound tests ([LinuxFact], [UnixFact], [WindowsFact] or [MacFact]), so they
// keep running on every host.
public sealed class WorkerProcessTimeoutAnyOsTests
{
    [Fact]
    public void NonPositiveTimeoutsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerExecutionOptions.ResolveTimeout(TimeSpan.Zero, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerExecutionOptions.ResolveTimeout(TimeSpan.FromMilliseconds(-1), null));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WorkerProcessRunner(Shell, [], new WorkerExecutionOptions { CallTimeout = TimeSpan.Zero }));
    }

    // T-FIE-64: the timeout-resolution checks of DefaultTimeoutIsThirtySeconds, PerCallTimeoutOverridesOptions
    // and OptionsTimeoutAppliesWhenCallHasNoTimeout. Those tests are [LinuxFact] now (their real calls need
    // /bin/sh and /proc); these pure checks keep running on every OS, as they did before.
    [Fact]
    public void TimeoutResolution_OnEveryOs()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.DefaultCallTimeout);
        Assert.Null(new WorkerExecutionOptions().CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, null));
        Assert.Equal(TimeSpan.FromSeconds(30), WorkerExecutionOptions.ResolveTimeout(null, new WorkerExecutionOptions()));
        var options500 = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(500) };
        Assert.Equal(TimeSpan.FromMilliseconds(50), WorkerExecutionOptions.ResolveTimeout(TimeSpan.FromMilliseconds(50), options500));
        var options50 = new WorkerExecutionOptions { CallTimeout = TimeSpan.FromMilliseconds(50) };
        Assert.Equal(TimeSpan.FromMilliseconds(50), WorkerExecutionOptions.ResolveTimeout(null, options50));
    }
}
