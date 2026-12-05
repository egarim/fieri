using System.Diagnostics;

namespace Fieri.Core;

// T-FIE-23: per-call timeout for worker processes, and the whole process tree killed on timeout or
// exit. This is process cleanup, not a sandbox: a worker process is not OS-enforced isolation
// (R-SEC1), and the only resource limit added here is wall-clock time per call.

/// <summary>
/// T-FIE-23: execution options for worker calls. <see cref="CallTimeout"/> applies when a call does
/// not give its own timeout; when neither does, <see cref="DefaultCallTimeout"/> (30 seconds) applies.
/// </summary>
public sealed record WorkerExecutionOptions
{
    /// <summary>The timeout used when neither the call nor the options specify one: 30 seconds.</summary>
    public static TimeSpan DefaultCallTimeout { get; } = TimeSpan.FromSeconds(30);

    /// <summary>The options-level timeout; null means <see cref="DefaultCallTimeout"/>.</summary>
    public TimeSpan? CallTimeout { get; init; }

    /// <summary>The largest response frame the runner reads from the worker.</summary>
    public int MaxMessageBytes { get; init; } = WorkerProtocol.DefaultMaxMessageBytes;

    /// <summary>The per-call timeout wins over the options timeout, which wins over the 30 second default.</summary>
    public static TimeSpan ResolveTimeout(TimeSpan? callTimeout, WorkerExecutionOptions? options)
    {
        var timeout = callTimeout ?? options?.CallTimeout ?? DefaultCallTimeout;
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(callTimeout), timeout, "A worker call timeout must be positive and at most int.MaxValue milliseconds.");
        return timeout;
    }
}

public enum WorkerCallStatus
{
    /// <summary>The worker exited (with any exit code) before the timeout.</summary>
    Completed,
    /// <summary>The timeout elapsed first; the worker and its descendants were killed.</summary>
    TimedOut,
}

/// <summary>The outcome of one worker call. Every descendant has been killed when this is returned.</summary>
public sealed record WorkerCallResult(
    WorkerCallStatus Status,
    int ProcessId,
    int? ExitCode,
    byte[]? Response,
    string? Error,
    TimeSpan Timeout,
    TimeSpan Elapsed)
{
    public bool TimedOut => Status == WorkerCallStatus.TimedOut;
    public bool Succeeded => Status == WorkerCallStatus.Completed && ExitCode == 0;
}

/// <summary>
/// T-FIE-23: runs one worker process per call under a wall-clock timeout. The call optionally sends
/// one framed request, reads at most one framed response and waits for the worker to exit. On
/// timeout, on exit, on cancellation and on any failure, the worker and its entire descendant
/// process tree are killed before the call returns.
/// </summary>
public sealed class WorkerProcessRunner
{
    readonly string fileName;
    readonly IReadOnlyList<string> arguments;
    readonly string? workingDirectory;

    public WorkerProcessRunner(string fileName, IEnumerable<string> arguments, WorkerExecutionOptions? options = null, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        this.fileName = fileName;
        this.arguments = [.. arguments ?? throw new ArgumentNullException(nameof(arguments))];
        this.workingDirectory = workingDirectory;
        Options = options ?? new WorkerExecutionOptions();
        if (Options.MaxMessageBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "The message size limit must be positive.");
        WorkerExecutionOptions.ResolveTimeout(null, Options);
    }

    public WorkerExecutionOptions Options { get; }

    /// <summary>
    /// Starts the worker, sends <paramref name="request"/> as one frame when it is non-empty, and
    /// waits for the worker to exit within <paramref name="timeout"/> (or the options timeout, or 30
    /// seconds). Caller cancellation kills the tree too and is rethrown.
    /// </summary>
    public async Task<WorkerCallResult> CallAsync(ReadOnlyMemory<byte> request = default, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var effective = WorkerExecutionOptions.ResolveTimeout(timeout, Options);
        if (request.Length > Options.MaxMessageBytes)
            throw new ArgumentException($"A request of {request.Length} bytes exceeds the {Options.MaxMessageBytes} byte limit.", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();

        using var tree = WorkerProcessTree.Start(fileName, arguments, workingDirectory);
        var clock = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(effective);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            var response = await ExchangeAsync(tree.Process, request, linked.Token).ConfigureAwait(false);
            await tree.Process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var elapsed = clock.Elapsed;
            return new WorkerCallResult(WorkerCallStatus.Completed, tree.Id, tree.Process.ExitCode, response.Payload, response.Error, effective, elapsed);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var elapsed = clock.Elapsed;
            return new WorkerCallResult(WorkerCallStatus.TimedOut, tree.Id, null, null,
                $"The worker call timed out after {effective.TotalMilliseconds:0} ms; the worker process tree was killed.", effective, elapsed);
        }
        finally
        {
            // Runs on success, timeout, cancellation and failure alike: no descendant survives the call.
            tree.KillAll();
        }
    }

    async Task<(byte[]? Payload, string? Error)> ExchangeAsync(Process process, ReadOnlyMemory<byte> request, CancellationToken cancellationToken)
    {
        var stdout = process.StandardOutput.BaseStream;
        if (request.Length == 0)
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            _ = DrainAsync(stdout);
            return (null, null);
        }

        try
        {
            await WorkerProtocol.WriteFrameAsync(process.StandardInput.BaseStream, request, Options.MaxMessageBytes, cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The worker exited or closed its input before reading the request; its exit decides the result.
            return (null, "The worker did not accept the request.");
        }

        var frame = await WorkerProtocol.ReadFrameAsync(stdout, Options.MaxMessageBytes, cancellationToken).ConfigureAwait(false);
        _ = DrainAsync(stdout);
        return frame.Status switch
        {
            WorkerFrameStatus.Message => (frame.Payload, null),
            WorkerFrameStatus.EndOfStream => (null, "The worker closed its output without a response."),
            _ => (null, frame.Error),
        };
    }

    // Keeps a chatty worker from blocking on a full pipe. It ends when the tree is killed and the pipe closes.
    static async Task DrainAsync(Stream stream)
    {
        var buffer = new byte[4096];
        try { while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0) { } }
        catch (Exception) { }
    }
}

/// <summary>
/// T-FIE-23: a started worker process and the means to kill everything it started. On Linux the
/// worker is launched through <c>setsid</c>, so it leads a new session and process group whose id is
/// its own PID. <see cref="KillAll"/> kills the live process tree and then every process still in
/// that session, which also reaches children orphaned after the worker exited. A descendant that
/// starts its own new session (setsid, daemonizing) leaves the session and is not tracked: that is
/// why this is cleanup, not containment.
/// </summary>
internal sealed class WorkerProcessTree : IDisposable
{
    static readonly string? SetsidPath = OperatingSystem.IsLinux()
        ? new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists)
        : null;

    readonly bool ownsSession;
    readonly StderrDrain stderr;
    int killed;

    WorkerProcessTree(Process process, bool ownsSession)
    {
        Process = process;
        Id = process.Id;
        this.ownsSession = ownsSession;
        stderr = new StderrDrain(process.StandardError.BaseStream);
    }

    public Process Process { get; }
    public int Id { get; }

    public static WorkerProcessTree Start(string fileName, IEnumerable<string> arguments, string? workingDirectory, IReadOnlyDictionary<string, string>? environment = null)
    {
        var useSetsid = SetsidPath is not null;
        var start = new ProcessStartInfo(useSetsid ? SetsidPath! : fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;
        if (useSetsid)
        {
            // setsid execs the worker in place (same PID) after making it a session leader. A relative
            // path is fixed against our current directory, as Process.Start would resolve it.
            start.ArgumentList.Add(fileName.Contains('/') ? Path.GetFullPath(fileName) : fileName);
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (key, value) in environment) start.Environment[key] = value;

        var process = new Process { StartInfo = start };
        process.Start();
        return new WorkerProcessTree(process, useSetsid);
    }

    /// <summary>Kills the worker, its live descendants and every process left in its session. Idempotent.</summary>
    public void KillAll()
    {
        if (Interlocked.Exchange(ref killed, 1) == 1) return;
        try
        {
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }

        if (ownsSession) KillSession(Id);

        try { Process.WaitForExit(5000); } catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        KillAll();
        stderr.Dispose();
        Process.Dispose();
    }

    // Kills every live process whose session id is the worker's PID. Repeated a few rounds so a
    // member that forked while we were killing is caught too.
    static void KillSession(int sessionId)
    {
        var own = ReadStat(Environment.ProcessId);
        if (own is { } self && self.Session == sessionId) return; // never our own session
        for (var round = 0; round < 10; round++)
        {
            var members = SessionMembers(sessionId);
            if (members.Count == 0) return;
            foreach (var pid in members)
            {
                if (pid == Environment.ProcessId) continue;
                try
                {
                    using var member = Process.GetProcessById(pid);
                    // Re-check just before the kill, so a reused PID outside the session is never hit.
                    if (ReadStat(pid) is { } stat && stat.Session == sessionId && stat.State != 'Z')
                        member.Kill();
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            Thread.Sleep(10);
        }
    }

    static List<int> SessionMembers(int sessionId)
    {
        var members = new List<int>();
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateDirectories("/proc"); }
        catch (Exception) { return members; }
        foreach (var entry in entries)
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid)) continue;
            if (ReadStat(pid) is { } stat && stat.Session == sessionId && stat.State != 'Z')
                members.Add(pid);
        }
        return members;
    }

    /// <summary>Reads state, process group and session from /proc/&lt;pid&gt;/stat; null if the process is gone.</summary>
    internal static (char State, int Group, int Session)? ReadStat(int pid)
    {
        string text;
        try { text = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (Exception) { return null; }
        // "pid (comm) state ppid pgrp session ...": comm may hold spaces or parentheses.
        var close = text.LastIndexOf(')');
        if (close < 0) return null;
        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 4 || fields[0].Length != 1) return null;
        if (!int.TryParse(fields[2], out var group) || !int.TryParse(fields[3], out var session)) return null;
        return (fields[0][0], group, session);
    }

    // Reads and discards the worker's stderr so it never blocks on a full pipe.
    sealed class StderrDrain : IDisposable
    {
        readonly Stream stream;
        public StderrDrain(Stream stream)
        {
            this.stream = stream;
            _ = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                try { while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0) { } }
                catch (Exception) { }
            });
        }
        public void Dispose() { try { stream.Dispose(); } catch (Exception) { } }
    }
}
