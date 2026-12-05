using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fieri.Core;

// T-FIE-21: length-framed JSON worker protocol over stdin/stdout.
//
// Every message is a 4-byte little-endian unsigned length prefix followed by exactly that many
// UTF-8 bytes of JSON. The worker is optional and disabled by default. It is a protocol boundary,
// not a sandbox: it never compiles or runs C#, and it is not OS-enforced isolation.

/// <summary>
/// T-FIE-21: settings for the optional worker process. <see cref="Default"/> is disabled, so no
/// worker process is started unless a caller explicitly enables one with a session token.
/// </summary>
public sealed record WorkerConfiguration(bool Enabled, string Token, int MaxMessageBytes = WorkerProtocol.DefaultMaxMessageBytes)
{
    /// <summary>The disabled configuration every caller gets unless it opts in.</summary>
    public static WorkerConfiguration Default { get; } = new(false, string.Empty);

    /// <summary>The disabled configuration, named for call sites that state their intent.</summary>
    public static WorkerConfiguration Disabled => Default;

    /// <summary>Rejects a configuration that could not run a safe session.</summary>
    public void Validate()
    {
        if (MaxMessageBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxMessageBytes), "The message size limit must be positive.");
        if (Enabled && string.IsNullOrEmpty(Token))
            throw new ArgumentException("An enabled worker needs a non-empty session token.", nameof(Token));
    }
}

public enum WorkerFrameStatus { Message, EndOfStream, TooLarge, Malformed }

/// <summary>One read from a framed stream: a message payload, a clean end, or a refusal.</summary>
public readonly record struct WorkerFrame(WorkerFrameStatus Status, byte[] Payload, uint DeclaredLength, string? Error)
{
    public bool IsMessage => Status == WorkerFrameStatus.Message;
}

/// <summary>
/// T-FIE-21: the framing primitives. A frame is a 4-byte little-endian length prefix and that many
/// UTF-8 bytes of JSON. A declared length above the configured limit is refused from the prefix
/// alone, before any payload byte is read or parsed.
/// </summary>
public static class WorkerProtocol
{
    public const int PrefixBytes = 4;
    public const int DefaultMaxMessageBytes = 1024 * 1024;

    /// <summary>Reads one frame. Oversized and malformed frames are returned, not thrown.</summary>
    public static async ValueTask<WorkerFrame> ReadFrameAsync(Stream input, int maxMessageBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (maxMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));

        var prefix = new byte[PrefixBytes];
        var prefixRead = await input.ReadAtLeastAsync(prefix, PrefixBytes, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (prefixRead == 0) return new WorkerFrame(WorkerFrameStatus.EndOfStream, [], 0, null);
        if (prefixRead < PrefixBytes)
            return new WorkerFrame(WorkerFrameStatus.Malformed, [], 0, "The frame length prefix is truncated.");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length > (uint)maxMessageBytes)
            return new WorkerFrame(WorkerFrameStatus.TooLarge, [], length,
                $"The frame declares {length} bytes, above the {maxMessageBytes} byte limit.");
        if (length == 0)
            return new WorkerFrame(WorkerFrameStatus.Malformed, [], 0, "An empty frame is not a JSON message.");

        var payload = GC.AllocateUninitializedArray<byte>((int)length);
        var offset = 0;
        while (offset < payload.Length)
        {
            var read = await input.ReadAsync(payload.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return new WorkerFrame(WorkerFrameStatus.Malformed, [], length, "The frame payload is truncated.");
            offset += read;
        }
        return new WorkerFrame(WorkerFrameStatus.Message, payload, length, null);
    }

    /// <summary>Writes one frame and flushes it. The payload must be non-empty and within the limit.</summary>
    public static async ValueTask WriteFrameAsync(Stream output, ReadOnlyMemory<byte> payload, int maxMessageBytes = DefaultMaxMessageBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (maxMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        if (payload.Length == 0) throw new ArgumentException("A frame payload must not be empty.", nameof(payload));
        if (payload.Length > maxMessageBytes)
            throw new ArgumentException($"A frame payload of {payload.Length} bytes exceeds the {maxMessageBytes} byte limit.", nameof(payload));

        var prefix = new byte[PrefixBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)payload.Length);
        await output.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// T-FIE-21: the worker session. It reads framed requests from one stream and writes framed
/// responses to another. A request carries a session token, a request id and a host-registered
/// capability call. The token is checked before any capability is resolved or executed; an
/// oversized frame is refused from its prefix without parsing a payload.
/// </summary>
public sealed class WorkerServer
{
    readonly WorkerConfiguration configuration;
    readonly CapabilityRegistry registry;
    readonly TextWriter? log;

    public WorkerServer(WorkerConfiguration configuration, CapabilityRegistry registry, TextWriter? log = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        if (!configuration.Enabled)
            throw new InvalidOperationException("The worker is disabled; enable it explicitly before starting a session.");
        this.configuration = configuration;
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.log = log;
    }

    public async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        while (!cancellationToken.IsCancellationRequested)
        {
            WorkerFrame frame;
            try
            {
                frame = await WorkerProtocol.ReadFrameAsync(input, configuration.MaxMessageBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            switch (frame.Status)
            {
                case WorkerFrameStatus.EndOfStream:
                    return;
                case WorkerFrameStatus.TooLarge:
                    // Refused from the prefix: the body is never read or parsed, and no capability runs.
                    await LogAsync(frame.Error).ConfigureAwait(false);
                    await WriteErrorAsync(output, null, "message_too_large", frame.Error!, cancellationToken).ConfigureAwait(false);
                    return;
                case WorkerFrameStatus.Malformed:
                    await LogAsync(frame.Error).ConfigureAwait(false);
                    await WriteErrorAsync(output, null, "malformed_frame", frame.Error!, cancellationToken).ConfigureAwait(false);
                    return;
                case WorkerFrameStatus.Message:
                    await HandleAsync(output, frame.Payload, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    async Task HandleAsync(Stream output, byte[] payload, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            await WriteErrorAsync(output, null, "invalid_json", "The request payload is not valid JSON.", cancellationToken).ConfigureAwait(false);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteErrorAsync(output, null, "invalid_request", "The request must be a JSON object.", cancellationToken).ConfigureAwait(false);
                return;
            }

            var id = root.TryGetProperty("id", out var idElement) ? JsonNode.Parse(idElement.GetRawText()) : null;

            // The session token is checked before the capability is looked up, so a refused request
            // cannot reach a handler even if it names a real capability.
            if (!root.TryGetProperty("token", out var tokenElement) ||
                tokenElement.ValueKind != JsonValueKind.String ||
                !TokenMatches(configuration.Token, tokenElement.GetString()!))
            {
                await WriteErrorAsync(output, id, "unauthorized", "The request token does not match this session.", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!root.TryGetProperty("capability", out var capabilityElement) ||
                capabilityElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(capabilityElement.GetString()))
            {
                await WriteErrorAsync(output, id, "invalid_request", "The request needs a non-empty string 'capability'.", cancellationToken).ConfigureAwait(false);
                return;
            }

            JsonElement arguments;
            if (root.TryGetProperty("arguments", out var argumentsElement))
            {
                if (argumentsElement.ValueKind != JsonValueKind.Object)
                {
                    await WriteErrorAsync(output, id, "invalid_request", "The request 'arguments' must be a JSON object.", cancellationToken).ConfigureAwait(false);
                    return;
                }
                arguments = argumentsElement.Clone();
            }
            else
            {
                using var empty = JsonDocument.Parse("{}");
                arguments = empty.RootElement.Clone();
            }

            var capabilityName = capabilityElement.GetString()!;
            if (!registry.TryGet(capabilityName, out var capability))
            {
                await WriteErrorAsync(output, id, "unknown_capability", $"Unknown capability '{capabilityName}'.", cancellationToken).ConfigureAwait(false);
                return;
            }
            if (capability.Descriptor.InputSchema.Validate(arguments) is { } inputError)
            {
                await WriteErrorAsync(output, id, "invalid_input", inputError, cancellationToken).ConfigureAwait(false);
                return;
            }

            JsonElement result;
            try
            {
                result = (await capability.Handler(arguments, cancellationToken).ConfigureAwait(false)).Clone();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (CapabilityFailureException failure)
            {
                await WriteErrorAsync(output, id, "capability_failed", failure.Message, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                // Handler detail is not leaked across the protocol boundary.
                await WriteErrorAsync(output, id, "capability_failed", "The capability failed.", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (capability.Descriptor.OutputSchema.Validate(result) is { } outputError)
            {
                await WriteErrorAsync(output, id, "invalid_output", outputError, cancellationToken).ConfigureAwait(false);
                return;
            }

            await WriteResultAsync(output, id, result, cancellationToken).ConfigureAwait(false);
        }
    }

    static bool TokenMatches(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    static async Task WriteResultAsync(Stream output, JsonNode? id, JsonElement result, CancellationToken cancellationToken)
    {
        var response = new JsonObject
        {
            ["id"] = id?.DeepClone(),
            ["result"] = JsonNode.Parse(result.GetRawText()),
        };
        await WriteJsonAsync(output, response, cancellationToken).ConfigureAwait(false);
    }

    static async Task WriteErrorAsync(Stream output, JsonNode? id, string code, string message, CancellationToken cancellationToken)
    {
        var response = new JsonObject
        {
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };
        await WriteJsonAsync(output, response, cancellationToken).ConfigureAwait(false);
    }

    static Task WriteJsonAsync(Stream output, JsonObject response, CancellationToken cancellationToken) =>
        WorkerProtocol.WriteFrameAsync(output, Encoding.UTF8.GetBytes(response.ToJsonString()), cancellationToken: cancellationToken).AsTask();

    Task LogAsync(string? message) =>
        log is null || message is null ? Task.CompletedTask : log.WriteLineAsync($"fieri worker: {message}");
}

/// <summary>A worker process owned by a <see cref="WorkerProcessManager"/>.</summary>
public interface IWorkerProcess : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
}

/// <summary>Starts worker processes. Injected so tests can prove none starts when the worker is off.</summary>
public interface IWorkerProcessLauncher
{
    IWorkerProcess Start(WorkerConfiguration configuration);
}

/// <summary>
/// T-FIE-21: the optional worker's on/off gate. <see cref="StartIfEnabled"/> starts nothing for the
/// default (disabled) configuration and calls the launcher only when a caller explicitly enabled it.
/// </summary>
public sealed class WorkerProcessManager
{
    readonly IWorkerProcessLauncher launcher;

    public WorkerProcessManager(WorkerConfiguration configuration, IWorkerProcessLauncher launcher)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        Configuration.Validate();
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    }

    public WorkerConfiguration Configuration { get; }

    /// <summary>Returns a started worker, or null when the worker is disabled. Disabled never touches the launcher.</summary>
    public IWorkerProcess? StartIfEnabled() => Configuration.Enabled ? launcher.Start(Configuration) : null;
}

/// <summary>
/// T-FIE-21: the real launcher. It starts a separate OS process running the worker protocol
/// (for example <c>dotnet Fieri.Cli.dll worker --token &lt;token&gt;</c>) and exposes its
/// stdin/stdout as framed streams. The session token is passed as the final <c>--token</c>
/// argument. A separate process is not a sandbox (R-SEC1).
/// </summary>
public sealed class ProcessWorkerLauncher : IWorkerProcessLauncher
{
    readonly string fileName;
    readonly IReadOnlyList<string> arguments;
    readonly string? workingDirectory;

    /// <param name="fileName">The executable to start, such as the dotnet host or the fieri apphost.</param>
    /// <param name="arguments">Arguments before <c>--token</c>, ending with the <c>worker</c> command.</param>
    public ProcessWorkerLauncher(string fileName, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        this.fileName = fileName;
        this.arguments = [.. arguments ?? throw new ArgumentNullException(nameof(arguments))];
        this.workingDirectory = workingDirectory;
    }

    public IWorkerProcess Start(WorkerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Validate();
        if (!configuration.Enabled)
            throw new InvalidOperationException("The worker is disabled; enable it explicitly before starting a process.");

        var start = new System.Diagnostics.ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--token");
        start.ArgumentList.Add(configuration.Token);
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";

        var process = new System.Diagnostics.Process { StartInfo = start };
        process.ErrorDataReceived += (_, _) => { };
        process.Start();
        process.BeginErrorReadLine();
        return new StartedWorkerProcess(process);
    }

    sealed class StartedWorkerProcess(System.Diagnostics.Process process) : IWorkerProcess
    {
        public Stream Input => process.StandardInput.BaseStream;
        public Stream Output => process.StandardOutput.BaseStream;

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    try { process.StandardInput.Close(); } catch (IOException) { }
                    if (!process.WaitForExit(2000))
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                }
            }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
    }
}
