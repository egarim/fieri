using System.ComponentModel;
using System.Diagnostics;
using Fieri.Core;
using Xunit;

// T-FIE-53: a Job Object that cannot be created or cannot take the worker is a jobobject refusal,
// not an exception, and leaves no worker running. The job is injected through IWorkerJob and the
// Windows host check is forced on, so these run on every platform. The worker is a real shell
// process that writes a marker file when it starts and then reads stdin until it is closed.
public sealed class JobObjectStartRefusalTests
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

    sealed class FakeJobHandle(Exception? assignError) : IWorkerJobHandle
    {
        public int Assigns, Disposals;
        public int? AssignedProcessId;
        public void Assign(Process process)
        {
            Assigns++;
            AssignedProcessId = process.Id;
            if (assignError is not null) throw assignError;
        }
        public void Dispose() => Disposals++;
    }

    sealed class FakeWorkerJob(Exception? createError = null, Exception? assignError = null) : IWorkerJob
    {
        public int Creates;
        public FakeJobHandle? Created;
        public IWorkerJobHandle CreateJob(WorkerProcessLimits limits)
        {
            Creates++;
            if (createError is not null) throw createError;
            return Created = new FakeJobHandle(assignError);
        }
    }

    sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-53-").FullName;
        public string Marker => Path.Combine(Root, "started");
        public CountingLauncher Plain { get; } = new();
        public CountingMxcLocator Mxc { get; } = new();

        public IsolatedWorkerStarter Starter(IWorkerJob job)
        {
            var (file, arguments) = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/d", "/c", $"copy nul {Marker} >nul & more >nul" })
                : ("/bin/sh", new[] { "-c", $"touch '{Marker}'; cat >/dev/null" });
            return new IsolatedWorkerStarter(WorkerIsolation.JobObject, Plain, Mxc, file, arguments,
                jobObjectIsolation: new JobObjectIsolation(isWindowsHost: true, workerJob: job));
        }

        public void AssertNoFallback()
        {
            Assert.Equal(0, Plain.Calls); // no unisolated fallback
            Assert.Equal(0, Mxc.Lookups); // no MXC fallback
        }

        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    static readonly WorkerConfiguration Enabled = new(true, "t-fie-53");

    static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    static void AssertRefusal(WorkerStartResult result, Exception cause)
    {
        Assert.False(result.Started);
        Assert.Null(result.Worker);
        Assert.NotNull(result.Refusal);
        Assert.StartsWith("WorkerIsolation=jobobject refused:", result.Refusal);
        Assert.Contains(cause.Message, result.Refusal);
        Assert.Contains("not fall back", result.Refusal);
    }

    [Fact]
    public void CreateFails_IsRefusal_NoProcessStarted()
    {
        foreach (var cause in new Exception[] { new Win32Exception(5, "CreateJobObject failed."), new IOException("job create I/O failure") })
        {
            using var fixture = new Fixture();
            var job = new FakeWorkerJob(createError: cause);

            var result = fixture.Starter(job).Start(Enabled, fixture.Root);

            AssertRefusal(result, cause);
            Assert.Equal(1, job.Creates);
            Assert.Null(job.Created);
            Thread.Sleep(200); // a started worker would have written its marker by now
            Assert.False(File.Exists(fixture.Marker), "no worker process may start when the job cannot be created");
            fixture.AssertNoFallback();
        }
    }

    [Fact]
    public void AssignFails_IsRefusal_WorkerEnded()
    {
        foreach (var cause in new Exception[] { new Win32Exception(5, "AssignProcessToJobObject failed."), new IOException("assign I/O failure") })
        {
            using var fixture = new Fixture();
            var job = new FakeWorkerJob(assignError: cause);

            var result = fixture.Starter(job).Start(Enabled, fixture.Root);

            AssertRefusal(result, cause);
            Assert.NotNull(job.Created);
            Assert.Equal(1, job.Created!.Assigns);
            Assert.NotNull(job.Created.AssignedProcessId);  // a worker was started...
            Assert.False(IsRunning(job.Created.AssignedProcessId!.Value)); // ...and has been ended
            Assert.Equal(1, job.Created.Disposals);         // the job was closed too
            Assert.Equal(1, job.Creates);                   // no second job, no retry
            fixture.AssertNoFallback();
        }
    }

    [Fact]
    public void AssignSucceeds_ReturnsWorker_DisposeDisposesJob()
    {
        using var fixture = new Fixture();
        var job = new FakeWorkerJob();

        var result = fixture.Starter(job).Start(Enabled, fixture.Root);

        Assert.True(result.Started);
        Assert.Null(result.Refusal);
        Assert.NotNull(result.Policy);
        Assert.NotNull(job.Created);
        Assert.Equal(1, job.Created!.Assigns);
        var pid = job.Created.AssignedProcessId!.Value;
        Assert.True(IsRunning(pid));
        Assert.Equal(0, job.Created.Disposals);

        result.Worker!.Dispose();

        Assert.Equal(1, job.Created.Disposals);
        Assert.False(IsRunning(pid));
        fixture.AssertNoFallback();
    }

    [Fact]
    public void OtherExceptions_AreNotSwallowed()
    {
        var createError = new InvalidOperationException("not a Win32 or I/O failure");
        using (var fixture = new Fixture())
        {
            var job = new FakeWorkerJob(createError: createError);
            var thrown = Assert.Throws<InvalidOperationException>(() => fixture.Starter(job).Start(Enabled, fixture.Root));
            Assert.Same(createError, thrown);
            Thread.Sleep(200);
            Assert.False(File.Exists(fixture.Marker));
            fixture.AssertNoFallback();
        }

        var assignError = new UnauthorizedAccessException("not converted either");
        using (var fixture = new Fixture())
        {
            var job = new FakeWorkerJob(assignError: assignError);
            var thrown = Assert.Throws<UnauthorizedAccessException>(() => fixture.Starter(job).Start(Enabled, fixture.Root));
            Assert.Same(assignError, thrown);
            Assert.False(IsRunning(job.Created!.AssignedProcessId!.Value)); // propagated, but the worker is still ended
            Assert.Equal(1, job.Created.Disposals);
            fixture.AssertNoFallback();
        }
    }
}
