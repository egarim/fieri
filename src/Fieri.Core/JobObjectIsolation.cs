using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fieri.Core;

// T-FIE-42: an opt-in WorkerIsolation=jobobject mode for Windows. The worker runs in a Job Object
// that caps per-process committed memory and the number of active processes, and kills every
// process in the job when the job is closed. The kernel32 calls are declared here by P/Invoke; no
// package is referenced. These are resource limits, not a sandbox: a Job Object does not restrict
// the file system, the network or the user's rights, so no untrusted code is isolated by it (R-SEC1).
// The mode is refused on every other platform with no fallback. See docs/WINDOWS-WORKER-LIMITS.md.

/// <summary>The kernel32 limit flags this mode sets on the job.</summary>
[Flags]
public enum JobObjectLimitFlags : uint
{
    None = 0,
    /// <summary>JOB_OBJECT_LIMIT_ACTIVE_PROCESS: at most <c>ActiveProcessLimit</c> processes in the job at once.</summary>
    ActiveProcess = 0x00000008,
    /// <summary>JOB_OBJECT_LIMIT_PROCESS_MEMORY: each process may commit at most <c>ProcessMemoryLimit</c> bytes.</summary>
    ProcessMemory = 0x00000100,
    /// <summary>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: closing the last job handle terminates every process in the job.</summary>
    KillOnJobClose = 0x00002000,
}

/// <summary>JOBOBJECT_BASIC_LIMIT_INFORMATION, laid out as kernel32 expects.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct JobObjectBasicLimitInformation
{
    public long PerProcessUserTimeLimit;
    public long PerJobUserTimeLimit;
    public JobObjectLimitFlags LimitFlags;
    public UIntPtr MinimumWorkingSetSize;
    public UIntPtr MaximumWorkingSetSize;
    public uint ActiveProcessLimit;
    public UIntPtr Affinity;
    public uint PriorityClass;
    public uint SchedulingClass;
}

/// <summary>IO_COUNTERS, part of the extended limit information; Fieri leaves it zero.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct JobObjectIoCounters
{
    public ulong ReadOperationCount;
    public ulong WriteOperationCount;
    public ulong OtherOperationCount;
    public ulong ReadTransferCount;
    public ulong WriteTransferCount;
    public ulong OtherTransferCount;
}

/// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION, laid out as kernel32 expects.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct JobObjectExtendedLimitInformation
{
    public JobObjectBasicLimitInformation BasicLimitInformation;
    public JobObjectIoCounters IoInfo;
    public UIntPtr ProcessMemoryLimit;
    public UIntPtr JobMemoryLimit;
    public UIntPtr PeakProcessMemoryUsed;
    public UIntPtr PeakJobMemoryUsed;
}

/// <summary>
/// A Windows Job Object holding the worker. Closing it (Dispose) terminates every process in it, and
/// a process that fails to commit memory past the limit ends the whole job, so the worker is
/// terminated rather than left running with a failed allocation.
/// </summary>
public sealed class JobObject : IWorkerJobHandle
{
    /// <summary>The exit code given to every process in the job when the memory limit ends it.</summary>
    public const uint MemoryLimitExitCode = 0xF1E2_0042;

    const int JobObjectBasicProcessIdList = 3;
    const int JobObjectAssociateCompletionPortInformation = 7;
    const int JobObjectExtendedLimitInformationClass = 9;
    const uint JobObjectMsgProcessMemoryLimit = 9;
    const uint JobObjectMsgJobMemoryLimit = 10;
    const uint Infinite = 0xFFFFFFFF;

    readonly SafeFileHandle job;
    readonly SafeFileHandle port;
    readonly Thread watcher;
    int disposed;

    JobObject(SafeFileHandle job, SafeFileHandle port)
    {
        this.job = job;
        this.port = port;
        watcher = new Thread(WatchMemoryLimit) { IsBackground = true, Name = "fieri-jobobject-memory" };
        watcher.Start();
    }

    /// <summary>
    /// The pure mapping from Fieri's limits to the job's extended limit information: process memory
    /// M bytes, active processes P, and kill-on-close. Runs on any platform.
    /// </summary>
    public static JobObjectExtendedLimitInformation ToLimitInformation(WorkerProcessLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaxProcesses <= 0 || limits.MaxMemoryBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits), "Worker process limits must be positive.");
        return new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitFlags.ProcessMemory | JobObjectLimitFlags.ActiveProcess | JobObjectLimitFlags.KillOnJobClose,
                ActiveProcessLimit = (uint)limits.MaxProcesses,
            },
            ProcessMemoryLimit = (UIntPtr)(ulong)limits.MaxMemoryBytes,
        };
    }

    /// <summary>Creates an unnamed job with the limits applied. Windows only.</summary>
    public static JobObject Create(WorkerProcessLimits limits)
    {
        var information = ToLimitInformation(limits);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("A Windows Job Object can only be created on Windows.");

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed.");
        SafeFileHandle? port = null;
        try
        {
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref information, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetInformationJobObject (extended limits) failed.");

            port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
            if (port.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateIoCompletionPort failed.");
            var association = new JobObjectAssociateCompletionPort { CompletionKey = IntPtr.Zero, CompletionPort = port.DangerousGetHandle() };
            if (!SetInformationJobObject(job, JobObjectAssociateCompletionPortInformation, ref association, (uint)Marshal.SizeOf<JobObjectAssociateCompletionPort>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetInformationJobObject (completion port) failed.");

            return new JobObject(job, port);
        }
        catch
        {
            port?.Dispose();
            job.Dispose();
            throw;
        }
    }

    /// <summary>Puts a started process in the job; its later children are in the job too.</summary>
    public void Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        Assign(process.SafeHandle);
    }

    /// <summary>T-FIE-72: puts a process started outside <see cref="Process"/> (the AppContainer worker) in the job.</summary>
    public void Assign(SafeProcessHandle process)
    {
        ArgumentNullException.ThrowIfNull(process);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
        if (!AssignProcessToJobObject(job, process))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "AssignProcessToJobObject failed.");
    }

    /// <summary>Reads back the extended limit information the OS holds for this job.</summary>
    public JobObjectExtendedLimitInformation QueryLimitInformation()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
        if (!QueryInformationJobObject(job, JobObjectExtendedLimitInformationClass, out JobObjectExtendedLimitInformation information,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>(), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "QueryInformationJobObject (extended limits) failed.");
        return information;
    }

    /// <summary>The ids of the processes currently in the job.</summary>
    public IReadOnlyList<int> ProcessIds()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
        for (var capacity = 64; ; capacity *= 2)
        {
            var size = 2 * sizeof(uint) + capacity * IntPtr.Size;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, (uint)size, IntPtr.Zero))
                {
                    var count = Marshal.ReadInt32(buffer, sizeof(uint));
                    var ids = new int[count];
                    for (var i = 0; i < count; i++)
                        ids[i] = (int)Marshal.ReadIntPtr(buffer, 2 * sizeof(uint) + i * IntPtr.Size);
                    return ids;
                }
                const int errorMoreData = 234;
                if (Marshal.GetLastPInvokeError() != errorMoreData)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "QueryInformationJobObject failed.");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    /// <summary>Closes the job; kill-on-close terminates every process still in it. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        job.Dispose();
        // A SafeHandle in use by the blocked wait is not closed by Dispose, so wake the watcher first.
        PostQueuedCompletionStatus(port, 0, UIntPtr.Zero, IntPtr.Zero);
        watcher.Join(5000);
        port.Dispose();
    }

    // A commit past JOB_OBJECT_LIMIT_PROCESS_MEMORY only fails the allocation. The job posts a
    // message to its completion port when that happens, and the whole job is then terminated.
    void WatchMemoryLimit()
    {
        while (Volatile.Read(ref disposed) == 0)
        {
            if (!GetQueuedCompletionStatus(port, out var message, out _, out _, Infinite)) return;
            if (message is JobObjectMsgProcessMemoryLimit or JobObjectMsgJobMemoryLimit && Volatile.Read(ref disposed) == 0)
            {
                try { TerminateJobObject(job, MemoryLimitExitCode); }
                catch (ObjectDisposedException) { return; }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectAssociateCompletionPort
    {
        public IntPtr CompletionKey;
        public IntPtr CompletionPort;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref JobObjectExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref JobObjectAssociateCompletionPort information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, IntPtr information, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, out JobObjectExtendedLimitInformation information, uint length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle CreateIoCompletionPort(IntPtr fileHandle, IntPtr existingCompletionPort, UIntPtr completionKey, uint numberOfConcurrentThreads);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PostQueuedCompletionStatus(SafeFileHandle completionPort, uint numberOfBytes, UIntPtr completionKey, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetQueuedCompletionStatus(SafeFileHandle completionPort, out uint numberOfBytes, out UIntPtr completionKey, out IntPtr overlapped, uint milliseconds);
}

/// <summary>
/// T-FIE-53: a job the worker is assigned to. <see cref="JobObject"/> is the real one; tests use fakes.
/// Disposing it ends every process assigned to it.
/// </summary>
public interface IWorkerJobHandle : IDisposable
{
    /// <summary>Puts a started process in the job. Throws <see cref="Win32Exception"/> if the OS refuses.</summary>
    void Assign(Process process);
}

/// <summary>
/// T-FIE-53: the injectable seam that creates the worker's job. A Win32 or I/O failure here or in
/// <see cref="IWorkerJobHandle.Assign"/> becomes a jobobject refusal; any other exception propagates.
/// </summary>
public interface IWorkerJob
{
    IWorkerJobHandle CreateJob(WorkerProcessLimits limits);
}

/// <summary>The default <see cref="IWorkerJob"/>: <see cref="JobObject.Create"/>.</summary>
public sealed class WindowsWorkerJob : IWorkerJob
{
    public static WindowsWorkerJob Instance { get; } = new();
    public IWorkerJobHandle CreateJob(WorkerProcessLimits limits) => JobObject.Create(limits);
}

/// <summary>
/// T-FIE-42: starts the worker in a <see cref="JobObject"/> on Windows. Off Windows every start is a
/// refusal with no process started and no fallback. The host check is injectable so the refusal can
/// be tested on any platform.
/// T-FIE-53: job creation is injectable through <see cref="IWorkerJob"/> (default
/// <see cref="WindowsWorkerJob"/>), so a failed create or assign can be tested on any platform.
/// </summary>
public sealed class JobObjectIsolation(bool? isWindowsHost = null, IWorkerJob? workerJob = null)
{
    public bool IsWindowsHost { get; } = isWindowsHost ?? OperatingSystem.IsWindows();
    public IWorkerJob WorkerJob { get; } = workerJob ?? WindowsWorkerJob.Instance;

    /// <summary>The refusal for a non-Windows host; it names jobobject and Windows.</summary>
    public const string NotWindowsRefusal =
        "WorkerIsolation=jobobject refused: the host is not Windows, and a Job Object exists only on Windows. " +
        "The worker was not started and Fieri does not fall back to an unisolated, bwrap or MXC launch.";

    /// <summary>The refusal for a Job Object that could not be created or could not take the worker.</summary>
    public static string StartFailedRefusal(Exception error) =>
        $"WorkerIsolation=jobobject refused: the Job Object start failed ({error.GetType().Name}: {error.Message}). " +
        "No worker is left running and Fieri does not fall back to an unisolated, bwrap or MXC launch.";

    /// <summary>True for the failures a Job Object start reports as a refusal: Win32 and I/O errors.</summary>
    public static bool IsStartFailure(Exception error) => error is Win32Exception or IOException;

    /// <summary>
    /// Creates the job, starts the worker, then assigns it. If creation fails no process is started;
    /// if assignment fails the worker and the job are ended. Either way the exception is rethrown.
    /// </summary>
    public IWorkerProcess Start(WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!IsWindowsHost) throw new PlatformNotSupportedException(NotWindowsRefusal);

        var job = WorkerJob.CreateJob(policy.Limits);
        WorkerProcessTree? tree = null;
        try
        {
            tree = WorkerProcessTree.Start(fileName, [.. arguments, "--token", configuration.Token], null,
                new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1" });
            job.Assign(tree.Process);
            return new JobWorkerProcess(tree, job);
        }
        catch
        {
            try { tree?.Dispose(); }
            finally { job.Dispose(); }
            throw;
        }
    }

    sealed class JobWorkerProcess(WorkerProcessTree tree, IWorkerJobHandle job) : IWorkerProcess
    {
        public Stream Input => tree.Process.StandardInput.BaseStream;
        public Stream Output => tree.Process.StandardOutput.BaseStream;

        public void Dispose()
        {
            try
            {
                if (!tree.Process.HasExited)
                {
                    // Give the worker a chance to end its session on end of input, then close the job.
                    try { tree.Process.StandardInput.Close(); } catch (IOException) { }
                    tree.Process.WaitForExit(2000);
                }
            }
            catch (InvalidOperationException) { }
            try { job.Dispose(); }
            finally { tree.Dispose(); }
        }
    }
}
