using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Fieri.Core;

// T-FIE-72, part 1: an opt-in, off-by-default WorkerIsolation=appcontainer mode for Windows, approved
// by the owner on 2026-12-15 (docs/HANDOVER-APPCONTAINER-1.md). It creates a fresh AppContainer
// profile for each start, grants that container's SID modify access to the worker root, starts the
// trusted worker inside the container with no capabilities (so no network), puts it in a Job Object
// with the policy's limits, and deletes the profile and the grant on dispose. It refuses on any host
// that is not Windows and on any native failure, with no fallback to a plain process, bwrap,
// Seatbelt, MXC or a bare Job Object. The userenv, advapi32 and kernel32 calls are declared here by
// P/Invoke; no package is referenced. Nothing here has run on Windows or been reviewed: the mode is
// not evidence of OS-enforced isolation, and arbitrary or untrusted C# must not run under it (R-SEC1).
// T-FIE-74: the worker's stderr is no longer discarded. It is drained continuously into a bounded buffer
// that keeps only the last 8 KiB, and the started worker exposes that tail and its exit code through
// IWorkerExitReport, so a failed escape-test control can say why the worker did not run. No other
// worker-isolation mode changes.

/// <summary>
/// T-FIE-74: what a contained worker reports about how it ended: its exit code, once it has exited, and
/// at most the last <see cref="BoundedStderrCapture.Capacity"/> bytes it wrote to stderr. Both stay
/// readable after the worker is disposed, so a failed control can name them.
/// </summary>
public interface IWorkerExitReport
{
    /// <summary>The exit code, or null while the worker runs or when it had not exited by the time it was disposed.</summary>
    int? ExitCode { get; }

    /// <summary>A copy of the last bytes of the worker's stderr, never more than <see cref="BoundedStderrCapture.Capacity"/>.</summary>
    byte[] StderrTail();
}

/// <summary>
/// T-FIE-74: keeps the last <see cref="Capacity"/> bytes written to a stream and drops the rest. <see cref="Drain"/>
/// reads the stream continuously until it ends, so a writer never blocks on a full pipe, and memory stays bounded.
/// </summary>
public sealed class BoundedStderrCapture
{
    /// <summary>The bytes kept: 8 KiB.</summary>
    public const int Capacity = 8192;

    readonly Lock gate = new();
    readonly byte[] ring = new byte[Capacity];
    int start, count;
    long total;

    /// <summary>Every byte appended so far, including the ones no longer kept.</summary>
    public long TotalBytes
    {
        get { lock (gate) return total; }
    }

    /// <summary>Appends <paramref name="data"/>, dropping the oldest bytes beyond <see cref="Capacity"/>.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            total += data.Length;
            if (data.Length >= Capacity)
            {
                data[^Capacity..].CopyTo(ring);
                start = 0;
                count = Capacity;
                return;
            }
            var end = (start + count) % Capacity;
            var first = Math.Min(data.Length, Capacity - end);
            data[..first].CopyTo(ring.AsSpan(end));
            data[first..].CopyTo(ring);
            var overflow = count + data.Length - Capacity;
            if (overflow > 0) { start = (start + overflow) % Capacity; count = Capacity; }
            else count += data.Length;
        }
    }

    /// <summary>A copy of the bytes kept, oldest first.</summary>
    public byte[] Tail()
    {
        lock (gate)
        {
            var tail = new byte[count];
            var first = Math.Min(count, Capacity - start);
            ring.AsSpan(start, first).CopyTo(tail);
            ring.AsSpan(0, count - first).CopyTo(tail.AsSpan(first));
            return tail;
        }
    }

    /// <summary>Reads <paramref name="source"/> on its own thread until it ends or is closed, appending everything read.</summary>
    public Task Drain(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.Factory.StartNew(() =>
        {
            var buffer = new byte[4096];
            try
            {
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0) Append(buffer.AsSpan(0, read));
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}

/// <summary>T-FIE-72: an AppContainer profile Fieri created: its name, its SID (SDDL string form) and its profile folder.</summary>
public sealed record AppContainerProfile(string Name, string Sid, string Directory);

/// <summary>
/// T-FIE-72: the native seam of the appcontainer mode. <see cref="WindowsAppContainerNative"/> is the
/// real one; tests use fakes so profile creation, a failed start and the profile deletion can be
/// shown on any platform.
/// </summary>
public interface IAppContainerNative
{
    /// <summary>Creates a new AppContainer profile named <paramref name="name"/>; throws on failure.</summary>
    AppContainerProfile CreateProfile(string name);

    /// <summary>Starts the worker inside the profile's container under the policy; throws on failure and leaves no process running.</summary>
    IWorkerProcess Start(AppContainerProfile profile, WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration);

    /// <summary>Deletes the profile and its folder, and removes any access Fieri granted to its SID.</summary>
    void DeleteProfile(AppContainerProfile profile, WorkerPolicy? policy);
}

/// <summary>
/// T-FIE-72: the host seams of the appcontainer mode and the owner of the profiles it creates. A
/// started worker deletes its profile when it is disposed; <see cref="Dispose"/> deletes every profile
/// this instance created that is still present, including one left by a start that failed.
/// </summary>
public sealed class AppContainerIsolation(bool workerTrusted = false, Func<bool>? isWindows = null, IAppContainerNative? native = null) : IDisposable
{
    /// <summary>The prefix of every profile name; the rest is a fresh GUID, so no two starts share a profile.</summary>
    public const string ProfileNamePrefix = "fieri.worker.";

    /// <summary>The refusal on a host that is not Windows. It names no other mode: there is no fallback.</summary>
    public const string NotWindowsRefusal =
        "WorkerIsolation=appcontainer refused: the host is not Windows, and an AppContainer exists only on Windows. " +
        "The worker was not started and nothing else was tried in its place.";

    /// <summary>The refusal for a worker the caller has not marked trusted.</summary>
    public const string UntrustedRefusal =
        "WorkerIsolation=appcontainer refused: the worker must be trusted. AppContainer mode is unreviewed and runs only a worker the policy marks trusted (R-SEC1); the worker was not started.";

    /// <summary>The refusal for a profile that could not be created or a worker that could not be started in it.</summary>
    public static string StartFailedRefusal(Exception error) =>
        $"WorkerIsolation=appcontainer refused: the AppContainer start failed ({error.GetType().Name}: {error.Message}). " +
        "No worker is left running and nothing else was tried in its place.";

    /// <summary>True for the failures an AppContainer start reports as a refusal: Win32, COM, I/O and access errors.</summary>
    public static bool IsStartFailure(Exception error) =>
        error is Win32Exception or COMException or IOException or UnauthorizedAccessException or PlatformNotSupportedException;

    readonly Func<bool> isWindows = isWindows ?? OperatingSystem.IsWindows;
    readonly Lock gate = new();
    readonly List<(AppContainerProfile Profile, WorkerPolicy Policy)> created = [];

    /// <summary>True only when the caller's policy marks the worker trusted.</summary>
    public bool WorkerTrusted { get; } = workerTrusted;

    public bool IsWindowsHost => isWindows();

    public IAppContainerNative Native { get; } = native ?? WindowsAppContainerNative.Instance;

    /// <summary>The profiles this instance created and has not deleted yet.</summary>
    public IReadOnlyList<AppContainerProfile> LiveProfiles
    {
        get { lock (gate) return [.. created.Select(c => c.Profile)]; }
    }

    /// <summary>Off Windows: the not-Windows refusal. On Windows, an untrusted worker: refused. Otherwise null.</summary>
    public string? Refusal()
    {
        if (!IsWindowsHost) return NotWindowsRefusal;
        if (!WorkerTrusted) return UntrustedRefusal;
        return null;
    }

    /// <summary>
    /// Creates a fresh profile, then starts the worker in it. A failure is rethrown; a profile created
    /// before the failure stays recorded until <see cref="Dispose"/> (or <see cref="DeleteProfiles"/>) deletes it.
    /// </summary>
    public IWorkerProcess Start(WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(configuration);
        if (Refusal() is { } refusal) throw new PlatformNotSupportedException(refusal);

        var profile = Native.CreateProfile(ProfileNamePrefix + Guid.NewGuid().ToString("N"));
        lock (gate) created.Add((profile, policy));
        var worker = Native.Start(profile, policy, fileName, arguments, configuration);
        return new ProfileOwningWorker(worker, this, profile);
    }

    /// <summary>Deletes every profile this instance created that is still present. Idempotent.</summary>
    public void DeleteProfiles()
    {
        List<(AppContainerProfile Profile, WorkerPolicy Policy)> remaining;
        lock (gate) { remaining = [.. created]; created.Clear(); }
        List<Exception>? errors = null;
        foreach (var (profile, policy) in remaining)
        {
            try { Native.DeleteProfile(profile, policy); }
            catch (Exception ex) when (IsStartFailure(ex)) { (errors ??= []).Add(ex); }
        }
        if (errors is not null) throw new AggregateException("Some AppContainer profiles could not be deleted.", errors);
    }

    public void Dispose() => DeleteProfiles();

    void Delete(AppContainerProfile profile)
    {
        WorkerPolicy? policy = null;
        lock (gate)
        {
            var index = created.FindIndex(c => ReferenceEquals(c.Profile, profile));
            if (index < 0) return;
            policy = created[index].Policy;
            created.RemoveAt(index);
        }
        Native.DeleteProfile(profile, policy);
    }

    sealed class ProfileOwningWorker(IWorkerProcess inner, AppContainerIsolation owner, AppContainerProfile profile) : IWorkerProcess, IWorkerExitReport
    {
        public Stream Input => inner.Input;
        public Stream Output => inner.Output;
        public int? ExitCode => (inner as IWorkerExitReport)?.ExitCode;
        public byte[] StderrTail() => (inner as IWorkerExitReport)?.StderrTail() ?? [];
        public void Dispose()
        {
            try { inner.Dispose(); }
            finally { owner.Delete(profile); }
        }
    }
}

/// <summary>
/// T-FIE-72: the real <see cref="IAppContainerNative"/>. Unreviewed and not run on Windows in this
/// repository's tests. Every call throws <see cref="PlatformNotSupportedException"/> off Windows.
/// </summary>
public sealed class WindowsAppContainerNative : IAppContainerNative
{
    public static WindowsAppContainerNative Instance { get; } = new();

    const int HResultAlreadyExists = unchecked((int)0x800700B7);
    const uint HandleFlagInherit = 0x1;
    const uint ExtendedStartupInfoPresent = 0x00080000;
    const uint CreateSuspended = 0x00000004;
    const uint CreateNoWindow = 0x08000000;
    const int StartfUseStdHandles = 0x00000100;
    const uint WaitTimeoutMs = 2000;
    const uint WaitObject0 = 0;
    static readonly IntPtr ProcThreadAttributeHandleList = 0x00020002;
    static readonly IntPtr ProcThreadAttributeSecurityCapabilities = 0x00020009;

    public AppContainerProfile CreateProfile(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(AppContainerIsolation.NotWindowsRefusal);

        var hr = CreateAppContainerProfile(name, name, "Fieri trusted worker (T-FIE-72, unreviewed)", IntPtr.Zero, 0, out var sid);
        if (hr == HResultAlreadyExists) throw new COMException($"The AppContainer profile '{name}' already exists; it is not reused.", hr);
        if (hr < 0) throw new COMException($"CreateAppContainerProfile failed for '{name}'.", hr);
        try
        {
            var sidString = SidToString(sid);
            return new AppContainerProfile(name, sidString, FolderPath(sidString));
        }
        catch
        {
            DeleteAppContainerProfile(name);
            throw;
        }
        finally
        {
            FreeSid(sid);
        }
    }

    public IWorkerProcess Start(AppContainerProfile profile, WorkerPolicy policy, string fileName, IReadOnlyList<string> arguments, WorkerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(AppContainerIsolation.NotWindowsRefusal);

        GrantRoot(policy.AllowedRoot, profile.Sid);
        var job = JobObject.Create(policy.Limits);
        var handles = new List<SafeFileHandle>();
        SafeProcessHandle? process = null;
        try
        {
            var (stdinRead, stdinWrite) = Pipe(childReads: true, handles);
            var (stdoutRead, stdoutWrite) = Pipe(childReads: false, handles);
            var (stderrRead, stderrWrite) = Pipe(childReads: false, handles);
            process = CreateContainedProcess(profile.Sid, policy.AllowedRoot, CommandLine([fileName, .. arguments, "--token", configuration.Token]), stdinRead, stdoutWrite, stderrWrite, job);
            // The parent keeps only its own ends of the pipes.
            stdinRead.Dispose();
            stdoutWrite.Dispose();
            stderrWrite.Dispose();
            // stderr is drained continuously into a bounded buffer (T-FIE-74): only its last 8 KiB are kept.
            var stderrStream = new FileStream(stderrRead, FileAccess.Read, 1);
            var stderrCapture = new BoundedStderrCapture();
            var drain = stderrCapture.Drain(stderrStream);
            return new ContainedWorker(process, job, new FileStream(stdinWrite, FileAccess.Write, 1), new FileStream(stdoutRead, FileAccess.Read, 1), stderrStream, stderrCapture, drain);
        }
        catch
        {
            job.Dispose(); // kill-on-close ends the worker if it was already assigned
            process?.Dispose();
            foreach (var handle in handles) handle.Dispose();
            throw;
        }
    }

    public void DeleteProfile(AppContainerProfile profile, WorkerPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(AppContainerIsolation.NotWindowsRefusal);
        if (policy is not null && Directory.Exists(policy.AllowedRoot)) RevokeRoot(policy.AllowedRoot, profile.Sid);
        var hr = DeleteAppContainerProfile(profile.Name);
        if (hr < 0) throw new COMException($"DeleteAppContainerProfile failed for '{profile.Name}'.", hr);
    }

    /// <summary>Quotes each argument so CommandLineToArgvW reads it back unchanged.</summary>
    public static string CommandLine(IEnumerable<string> arguments)
    {
        var sb = new StringBuilder();
        foreach (var argument in arguments)
        {
            if (argument.Contains('\0')) throw new ArgumentException("An argument contains a NUL character.", nameof(arguments));
            if (sb.Length > 0) sb.Append(' ');
            if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) { sb.Append(argument); continue; }
            sb.Append('"');
            for (var i = 0; ; i++)
            {
                var backslashes = 0;
                while (i < argument.Length && argument[i] == '\\') { backslashes++; i++; }
                if (i == argument.Length) { sb.Append('\\', backslashes * 2); break; }
                if (argument[i] == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
                else sb.Append('\\', backslashes).Append(argument[i]);
            }
            sb.Append('"');
        }
        return sb.ToString();
    }

    [SupportedOSPlatform("windows")]
    static void GrantRoot(string root, string sid)
    {
        var directory = new DirectoryInfo(root);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.Modify | FileSystemRights.Synchronize,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    static void RevokeRoot(string root, string sid)
    {
        var directory = new DirectoryInfo(root);
        var security = directory.GetAccessControl();
        security.RemoveAccessRuleAll(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.Modify, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    static string SidToString(IntPtr sid)
    {
        if (!ConvertSidToStringSidW(sid, out var text)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "ConvertSidToStringSid failed.");
        try { return Marshal.PtrToStringUni(text)!; }
        finally { LocalFree(text); }
    }

    static string FolderPath(string sid)
    {
        var hr = GetAppContainerFolderPath(sid, out var path);
        if (hr < 0) throw new COMException("GetAppContainerFolderPath failed.", hr);
        try { return Marshal.PtrToStringUni(path)!; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    // One anonymous pipe; the child's end is inheritable and the parent's end is not.
    static (SafeFileHandle Read, SafeFileHandle Write) Pipe(bool childReads, List<SafeFileHandle> handles)
    {
        var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = 1 };
        if (!CreatePipe(out var read, out var write, ref attributes, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreatePipe failed.");
        handles.Add(read);
        handles.Add(write);
        var parentEnd = childReads ? write : read;
        if (!SetHandleInformation(parentEnd, HandleFlagInherit, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetHandleInformation failed.");
        return (read, write);
    }

    // Starts the command suspended in the AppContainer with no capabilities, inheriting only the three
    // standard handles, assigns it to the job, then lets it run.
    static SafeProcessHandle CreateContainedProcess(string sidString, string workingDirectory, string commandLine,
        SafeFileHandle stdin, SafeFileHandle stdout, SafeFileHandle stderr, JobObject job)
    {
        if (!ConvertStringSidToSidW(sidString, out var sid)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "ConvertStringSidToSid failed.");
        var capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
        var handleList = Marshal.AllocHGlobal(3 * IntPtr.Size);
        var attributeList = IntPtr.Zero;
        var listInitialized = false;
        try
        {
            Marshal.StructureToPtr(new SecurityCapabilities { AppContainerSid = sid }, capabilities, false);
            Marshal.WriteIntPtr(handleList, 0, stdin.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, stdout.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, 2 * IntPtr.Size, stderr.DangerousGetHandle());

            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            attributeList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributeList, 2, 0, ref size)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList failed.");
            listInitialized = true;
            if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeSecurityCapabilities, capabilities, Marshal.SizeOf<SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute (security capabilities) failed.");
            if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeHandleList, handleList, 3 * IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute (handle list) failed.");

            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Cb = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StdInput = stdin.DangerousGetHandle(),
                    StdOutput = stdout.DangerousGetHandle(),
                    StdError = stderr.DangerousGetHandle(),
                },
                AttributeList = attributeList,
            };
            var command = new StringBuilder(commandLine);
            if (!CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, true, ExtendedStartupInfoPresent | CreateSuspended | CreateNoWindow,
                    IntPtr.Zero, workingDirectory, ref startup, out var information))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateProcess in the AppContainer failed.");

            var process = new SafeProcessHandle(information.Process, ownsHandle: true);
            try
            {
                job.Assign(process);
                if (ResumeThread(information.Thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread failed.");
                return process;
            }
            catch
            {
                TerminateProcess(process, 1);
                process.Dispose();
                throw;
            }
            finally
            {
                CloseHandle(information.Thread);
            }
        }
        finally
        {
            if (listInitialized) DeleteProcThreadAttributeList(attributeList);
            if (attributeList != IntPtr.Zero) Marshal.FreeHGlobal(attributeList);
            Marshal.FreeHGlobal(handleList);
            Marshal.FreeHGlobal(capabilities);
            LocalFree(sid);
        }
    }

    sealed class ContainedWorker(SafeProcessHandle process, JobObject job, Stream input, Stream output, Stream stderr, BoundedStderrCapture stderrCapture, Task drain) : IWorkerProcess, IWorkerExitReport
    {
        readonly Lock gate = new();
        int? exitCode;
        bool disposed;

        public Stream Input { get; } = input;
        public Stream Output { get; } = output;

        public int? ExitCode
        {
            get
            {
                lock (gate)
                {
                    if (exitCode is null && !disposed) exitCode = ExitCodeIfExited();
                    return exitCode;
                }
            }
        }

        public byte[] StderrTail() => stderrCapture.Tail();

        int? ExitCodeIfExited() =>
            WaitForSingleObject(process, 0) == WaitObject0 && GetExitCodeProcess(process, out var code) ? unchecked((int)code) : null;

        public void Dispose()
        {
            // Give the worker a chance to end its session on end of input, then close the job.
            try { Input.Dispose(); } catch (IOException) { }
            WaitForSingleObject(process, WaitTimeoutMs);
            lock (gate)
            {
                exitCode ??= ExitCodeIfExited(); // only a worker that ended by itself reports a code
                disposed = true;
            }
            try { job.Dispose(); }
            finally
            {
                process.Dispose();
                Output.Dispose();
                drain.Wait(TimeSpan.FromMilliseconds(WaitTimeoutMs));
                stderr.Dispose();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityCapabilities
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Cb;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int CreateAppContainerProfile(string name, string displayName, string description, IntPtr capabilities, uint capabilityCount, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int DeleteAppContainerProfile(string name);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    static extern int GetAppContainerFolderPath(string sid, out IntPtr path);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ConvertStringSidToSidW(string text, out IntPtr sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateProcessW(string? applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfoEx startupInfo, out ProcessInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
