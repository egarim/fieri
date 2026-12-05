using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Fieri.Core;
using Xunit;

// T-FIE-21: the optional worker process speaks length-framed JSON over stdin/stdout. A frame is a
// 4-byte little-endian length prefix followed by that many UTF-8 bytes. Each request carries a
// per-session token and a capability call; the default configuration starts no worker at all.
public sealed class WorkerProtocolTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string CliDll()
    {
        // The test project references Fieri.Cli, so the build that produced these tests also copied
        // the matching Fieri.Cli.dll (and its runtimeconfig) next to them. Prefer that copy.
        var beside = Path.Combine(AppContext.BaseDirectory, "Fieri.Cli.dll");
        if (File.Exists(beside) && File.Exists(Path.Combine(AppContext.BaseDirectory, "Fieri.Cli.runtimeconfig.json")))
            return beside;
        var bin = Path.Combine(RepoRoot(), "src", "Fieri.Cli", "bin");
        var found = Directory.Exists(bin)
            ? Directory.GetFiles(bin, "Fieri.Cli.dll", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "net10.0")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
            : null;
        return found ?? throw new InvalidOperationException("src/Fieri.Cli has not been built.");
    }

    static string DotnetHost()
    {
        var current = Environment.ProcessPath;
        if (current is not null && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return current;
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        return !string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet";
    }

    /// <summary>A live `fieri worker` process and framed access to its stdin/stdout.</summary>
    sealed class WorkerProcess : IDisposable
    {
        readonly Process process = new();
        readonly StringBuilder stderr = new();
        readonly Stream stdin;
        readonly Stream stdout;

        public WorkerProcess(string token)
        {
            var start = new ProcessStartInfo(DotnetHost())
            {
                WorkingDirectory = RepoRoot(),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(CliDll());
            start.ArgumentList.Add("worker");
            start.ArgumentList.Add("--token");
            start.ArgumentList.Add(token);
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            process.StartInfo = start;
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
            process.Start();
            process.BeginErrorReadLine();
            stdin = process.StandardInput.BaseStream;
            stdout = process.StandardOutput.BaseStream;
        }

        public string Stderr
        {
            get { lock (stderr) return stderr.ToString(); }
        }

        public Task SendJsonAsync(string json) =>
            WorkerProtocol.WriteFrameAsync(stdin, Encoding.UTF8.GetBytes(json)).AsTask();

        /// <summary>Sends only a length prefix, with no payload, to exercise the size check.</summary>
        public async Task SendLengthPrefixAsync(uint length)
        {
            var prefix = new byte[WorkerProtocol.PrefixBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, length);
            await stdin.WriteAsync(prefix);
            await stdin.FlushAsync();
        }

        public async Task<JsonElement> ReadAsync()
        {
            var read = WorkerProtocol.ReadFrameAsync(stdout, WorkerProtocol.DefaultMaxMessageBytes).AsTask();
            var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30)));
            if (finished != read) throw new TimeoutException($"The worker process did not answer. stderr:\n{Stderr}");
            var frame = await read;
            if (!frame.IsMessage)
                throw new InvalidOperationException($"Expected a message frame, got {frame.Status}: {frame.Error}. stderr:\n{Stderr}");
            using var document = JsonDocument.Parse(frame.Payload);
            return document.RootElement.Clone();
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
    }

    /// <summary>The same worker session in-process, with a capability counter for refusal tests.</summary>
    sealed class InProcessWorker : IAsyncDisposable
    {
        readonly Pipe input = new();
        readonly Pipe output = new();
        readonly CancellationTokenSource cancellation = new();
        readonly Stream serverInput;
        readonly Stream serverOutput;
        readonly Stream inputWriter;
        readonly Stream outputReader;
        readonly Task run;

        public Int32 Executions;

        public InProcessWorker(string token, int maxMessageBytes = WorkerProtocol.DefaultMaxMessageBytes)
        {
            var schema = new ObjectSchema(new SchemaField("message", SchemaType.String));
            var registry = new CapabilityRegistry();
            registry.Register("echo", schema, schema, CapabilityEffect.None, (value, _) =>
            {
                Interlocked.Increment(ref Executions);
                return ValueTask.FromResult(value.Clone());
            });
            var server = new WorkerServer(new WorkerConfiguration(Enabled: true, Token: token, MaxMessageBytes: maxMessageBytes), registry, TextWriter.Null);
            serverInput = input.Reader.AsStream();
            serverOutput = output.Writer.AsStream();
            inputWriter = input.Writer.AsStream();
            outputReader = output.Reader.AsStream();
            run = Task.Run(() => server.RunAsync(serverInput, serverOutput, cancellation.Token));
        }

        public Task SendJsonAsync(string json) =>
            WorkerProtocol.WriteFrameAsync(inputWriter, Encoding.UTF8.GetBytes(json)).AsTask();

        public async Task SendLengthPrefixAsync(uint length)
        {
            var prefix = new byte[WorkerProtocol.PrefixBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, length);
            await inputWriter.WriteAsync(prefix);
            await inputWriter.FlushAsync();
        }

        public async Task SendRawAsync(byte[] bytes)
        {
            await inputWriter.WriteAsync(bytes);
            await inputWriter.FlushAsync();
        }

        public async Task<JsonElement> ReadAsync()
        {
            var read = WorkerProtocol.ReadFrameAsync(outputReader, WorkerProtocol.DefaultMaxMessageBytes).AsTask();
            var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(finished == read, "The in-process worker did not answer.");
            var frame = await read;
            Assert.Equal(WorkerFrameStatus.Message, frame.Status);
            using var document = JsonDocument.Parse(frame.Payload);
            return document.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            cancellation.Cancel();
            inputWriter.Dispose();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            serverInput.Dispose();
            serverOutput.Dispose();
            outputReader.Dispose();
            cancellation.Dispose();
        }
    }

    /// <summary>The real process launcher for `fieri worker`, counting every start.</summary>
    sealed class CountingLauncher : IWorkerProcessLauncher
    {
        readonly ProcessWorkerLauncher inner = new(DotnetHost(), [CliDll(), "worker"], RepoRoot());
        public int Starts;

        public IWorkerProcess Start(WorkerConfiguration configuration)
        {
            Interlocked.Increment(ref Starts);
            return inner.Start(configuration);
        }
    }

    // AC1: a correctly tokened framed echo request round-trips through a real worker process with
    // the request id and the capability result intact.
    [Fact]
    public async Task ValidRequest_RoundTrips()
    {
        using var worker = new WorkerProcess("secret-token");
        await worker.SendJsonAsync("""{"id":42,"token":"secret-token","capability":"echo","arguments":{"message":"hello"}}""");
        var response = await worker.ReadAsync();

        Assert.False(response.TryGetProperty("error", out _), response.ToString());
        Assert.Equal(42, response.GetProperty("id").GetInt32());
        Assert.Equal("hello", response.GetProperty("result").GetProperty("message").GetString());
    }

    // AC2: a request with the wrong token is refused before its named capability runs. A real
    // `fieri worker` process answers with an error and no result; the same session in-process,
    // with a counting echo capability, proves the capability is not executed.
    [Fact]
    public async Task BadToken_IsRefused()
    {
        const string request = """{"id":"bad","token":"wrong-token","capability":"echo","arguments":{"message":"must-not-run"}}""";

        using (var process = new WorkerProcess("secret-token"))
        {
            await process.SendJsonAsync(request);
            var processResponse = await process.ReadAsync();
            Assert.True(processResponse.TryGetProperty("error", out var processError), processResponse.ToString());
            Assert.Equal("unauthorized", processError.GetProperty("code").GetString());
            Assert.False(processResponse.TryGetProperty("result", out _), processResponse.ToString());
            Assert.Equal("bad", processResponse.GetProperty("id").GetString());
        }

        await using var worker = new InProcessWorker("secret-token");
        await worker.SendJsonAsync(request);
        var response = await worker.ReadAsync();

        Assert.True(response.TryGetProperty("error", out var error), response.ToString());
        Assert.Equal("unauthorized", error.GetProperty("code").GetString());
        Assert.False(response.TryGetProperty("result", out _), response.ToString());
        Assert.Equal("bad", response.GetProperty("id").GetString());
        Assert.Equal(0, worker.Executions);

        // The same session still serves a correctly tokened request, so the zero above is the
        // token check's doing and not a capability that could never run.
        await worker.SendJsonAsync("""{"id":"good","token":"secret-token","capability":"echo","arguments":{"message":"ok"}}""");
        var good = await worker.ReadAsync();
        Assert.Equal("ok", good.GetProperty("result").GetProperty("message").GetString());
        Assert.Equal(1, worker.Executions);
    }

    // AC3: a declared length of 1,048,577 against the configured 1 MiB limit is refused from the
    // prefix alone. The real process gets only the prefix, so an implementation that waited to read
    // or parse the body would time out instead of answering. In-process, the prefix is followed by
    // bytes of a valid echo request: they are neither parsed nor executed.
    [Fact]
    public async Task OversizedMessage_IsRefused()
    {
        const int oneMiB = 1024 * 1024;
        Assert.Equal(oneMiB, WorkerProtocol.DefaultMaxMessageBytes);
        Assert.Equal(oneMiB, new WorkerConfiguration(Enabled: true, Token: "secret-token").MaxMessageBytes);

        using (var process = new WorkerProcess("secret-token"))
        {
            await process.SendLengthPrefixAsync(1_048_577);
            var processResponse = await process.ReadAsync();
            Assert.True(processResponse.TryGetProperty("error", out var processError), processResponse.ToString());
            Assert.Equal("message_too_large", processError.GetProperty("code").GetString());
            Assert.False(processResponse.TryGetProperty("result", out _), processResponse.ToString());
        }

        await using var worker = new InProcessWorker("secret-token", maxMessageBytes: oneMiB);
        await worker.SendLengthPrefixAsync(1_048_577);
        await worker.SendRawAsync(Encoding.UTF8.GetBytes("""{"id":1,"token":"secret-token","capability":"echo","arguments":{"message":"must-not-run"}}"""));
        var response = await worker.ReadAsync();

        Assert.True(response.TryGetProperty("error", out var error), response.ToString());
        Assert.Equal("message_too_large", error.GetProperty("code").GetString());
        Assert.False(response.TryGetProperty("result", out _), response.ToString());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("id").ValueKind);
        Assert.Equal(0, worker.Executions);
    }

    // AC4: the default configuration is disabled, and running a plan through the executor starts no
    // worker process while it is off.
    [Fact]
    public async Task WorkerIsDisabledByDefault()
    {
        Assert.False(WorkerConfiguration.Default.Enabled);
        Assert.Equal(WorkerProtocol.DefaultMaxMessageBytes, WorkerConfiguration.Default.MaxMessageBytes);

        var launcher = new CountingLauncher();
        var manager = new WorkerProcessManager(WorkerConfiguration.Default, launcher);
        var registry = new CapabilityRegistry();
        var schema = new ObjectSchema(new SchemaField("message", SchemaType.String));
        var executions = 0;
        registry.Register("echo", schema, schema, CapabilityEffect.None, (value, _) =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.FromResult(value.Clone());
        });
        var plan = PlanCodec.Parse("""{"steps":[{"id":"one","capability":"echo","arguments":{"message":"hello"}}]}""");

        var evidence = await new PlanExecutor(registry, manager).ExecuteAsync(plan);

        Assert.True(evidence.Succeeded, evidence.Error);
        Assert.Equal(1, executions);
        Assert.Null(manager.StartIfEnabled());
        Assert.Equal(0, launcher.Starts);
    }

    // The same launcher really starts a worker once a caller opts in, so the disabled result above
    // is the configuration's doing, not a launcher that could never run.
    [Fact]
    public async Task EnabledManager_StartsARealWorkerProcess()
    {
        var launcher = new CountingLauncher();
        var manager = new WorkerProcessManager(new WorkerConfiguration(Enabled: true, Token: "secret-token"), launcher);

        using var worker = manager.StartIfEnabled();
        Assert.NotNull(worker);
        Assert.Equal(1, launcher.Starts);

        await WorkerProtocol.WriteFrameAsync(worker.Input,
            Encoding.UTF8.GetBytes("""{"id":"x","token":"secret-token","capability":"echo","arguments":{"message":"hi"}}"""));
        var read = WorkerProtocol.ReadFrameAsync(worker.Output, WorkerProtocol.DefaultMaxMessageBytes).AsTask();
        Assert.True(await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30))) == read, "The launched worker did not answer.");
        var frame = await read;
        Assert.Equal(WorkerFrameStatus.Message, frame.Status);
        using var response = JsonDocument.Parse(frame.Payload);
        Assert.Equal("x", response.RootElement.GetProperty("id").GetString());
        Assert.Equal("hi", response.RootElement.GetProperty("result").GetProperty("message").GetString());
    }
}
