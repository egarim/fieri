using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Compiler;
using Fieri.Core;

namespace Fieri.Mcp;

/// <summary>
/// T-FIE-15: a minimal stdio MCP server. It speaks newline-delimited JSON-RPC 2.0 and exposes
/// three tools over the existing Fieri.Core APIs:
/// <list type="bullet">
/// <item><description><c>analyze</c> compiles a C# script with Roslyn diagnostics; it never executes it.</description></item>
/// <item><description><c>validate_plan</c> checks a plan's structure without running it.</description></item>
/// <item><description><c>run_plan</c> runs a plan through <see cref="PlanExecutor"/> with the policy fixed at startup.</description></item>
/// </list>
/// The policy comes from the command line and no message can widen it: an extra <c>policy</c> field in
/// the call arguments is ignored. Nothing is written to stdout except JSON-RPC responses.
/// T-FIE-33: the folder the server starts in (<paramref name="workingDirectory"/>) is the work tree of npm test,
/// node --test and python3 -m unittest steps, only when the policy lists exactly that folder in
/// <c>trustedRepositories</c>. With no policy, or an untrusted start folder, such a plan is refused with an error result
/// before any step runs. With no policy every <c>run_plan</c> is refused. <paramref name="testRunner"/> starts the
/// test runners (default <see cref="TestRunnerProcess"/>, logging to <paramref name="log"/>).
/// </summary>
public sealed class McpServer(RunPolicy? policy, string workingDirectory, TextWriter log, IProcessRunner? testRunner = null)
{
    const int ParseError = -32700;
    const int InvalidRequest = -32600;
    const int MethodNotFound = -32601;
    const int InvalidParams = -32602;

    static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    readonly RunPolicy? policy = policy;
    readonly string workingDirectory = Path.GetFullPath(workingDirectory ?? throw new ArgumentNullException(nameof(workingDirectory)));
    readonly TextWriter log = log ?? throw new ArgumentNullException(nameof(log));
    readonly IProcessRunner? testRunner = testRunner;

    public async Task RunAsync(Stream input, Stream output, CancellationToken token = default)
    {
        using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(output, Utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        while (await reader.ReadLineAsync(token) is { } line)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                // A malformed message is one bad request: report -32700 and keep the connection open.
                await WriteErrorAsync(writer, null, ParseError, "Parse error");
                continue;
            }
            using (document)
                await HandleMessageAsync(writer, document.RootElement, token);
        }
    }

    async Task HandleMessageAsync(StreamWriter writer, JsonElement root, CancellationToken token)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            await WriteErrorAsync(writer, null, InvalidRequest, "Invalid Request");
            return;
        }

        var hasId = root.TryGetProperty("id", out var id);
        if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
        {
            if (hasId) await WriteErrorAsync(writer, id, InvalidRequest, "Invalid Request");
            return;
        }

        var method = methodElement.GetString()!;
        var parameters = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;

        switch (method)
        {
            case "initialize":
                if (hasId) await WriteResultAsync(writer, id, InitializeResult(parameters));
                return;
            case "ping":
                if (hasId) await WriteResultAsync(writer, id, new JsonObject());
                return;
            case "tools/list":
                if (hasId) await WriteResultAsync(writer, id, ToolsListResult());
                return;
            case "tools/call":
                if (hasId) await HandleToolCallAsync(writer, id, parameters, token);
                return;
            default:
                // Notifications are never answered; unknown requests get Method not found.
                if (hasId) await WriteErrorAsync(writer, id, MethodNotFound, $"Method not found: {method}");
                return;
        }
    }

    async Task HandleToolCallAsync(StreamWriter writer, JsonElement id, JsonElement parameters, CancellationToken token)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
        {
            await WriteErrorAsync(writer, id, InvalidParams, "tools/call requires a string 'name'.");
            return;
        }

        var name = nameElement.GetString()!;
        var arguments = parameters.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        var (isError, text) = await CallToolAsync(name, arguments, token);
        var result = new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
            ["isError"] = isError,
        };
        await WriteResultAsync(writer, id, result);
    }

    async Task<(bool IsError, string Text)> CallToolAsync(string name, JsonElement arguments, CancellationToken token)
    {
        try
        {
            return name switch
            {
                "analyze" => AnalyzeTool(arguments, token),
                "validate_plan" => ValidatePlanTool(arguments),
                "run_plan" => await RunPlanToolAsync(arguments, token),
                _ => (true, ErrorText($"Unknown tool '{name}'.")),
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A tool failure is reported to the caller, never allowed to end the server.
            return (true, ErrorText(ex.Message));
        }
    }

    static (bool IsError, string Text) AnalyzeTool(JsonElement arguments, CancellationToken token)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("script", out var script) || script.ValueKind != JsonValueKind.String)
            return (true, ErrorText("'script' must be a string."));

        var diagnostics = new JsonArray();
        foreach (var finding in ScriptAnalysis.Analyze(script.GetString()!, token))
            diagnostics.Add(new JsonObject
            {
                ["severity"] = finding.Severity,
                ["code"] = finding.Id,
                ["message"] = finding.Message,
                ["line"] = finding.Line,
                ["column"] = finding.Column,
            });
        return (false, new JsonObject { ["diagnostics"] = diagnostics }.ToJsonString());
    }

    static (bool IsError, string Text) ValidatePlanTool(JsonElement arguments)
    {
        // The plan is either the call arguments themselves or wrapped in an object under "plan".
        var plan = PlanElement(arguments);
        return (false, ValidatePlan(plan).ToJsonString());
    }

    async Task<(bool IsError, string Text)> RunPlanToolAsync(JsonElement arguments, CancellationToken token)
    {
        Plan plan;
        try
        {
            plan = PlanCodec.Parse(PlanElement(arguments).GetRawText());
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            return (true, ErrorText($"Invalid plan: {ex.Message}"));
        }

        // T-FIE-33: no policy, or an npm/node/python3 step from an untrusted start folder, runs nothing.
        var workTree = StartFolderTrust.TrustedWorkTree(workingDirectory, policy);
        var registry = BuildRegistry(workTree);
        var untrusted = policy is null
            ? StartFolderTrust.Refusal(plan, workingDirectory, null) ?? "Refused: there is no policy; run_plan runs nothing without the startup --policy."
            : StartFolderTrust.Refusal(plan, workingDirectory, policy);
        // T-FIE-34: a Fieri.Code.Apply step runs only when the startup --policy grants its Write effect on the start folder.
        untrusted ??= CodeApplyCapability.PolicyRefusal(plan, workingDirectory, policy) is { } writeDenied ? $"Refused by --policy: {writeDenied}" : null;
        if (untrusted is not null)
        {
            var refusedManifest = EvidenceManifest.Build(
                "mcp:run_plan", GitCommit.TryRead(workingDirectory), StartFolderTrust.Refused(plan, untrusted), registry, plan);
            refusedManifest["status"] = "Refused";
            return (true, refusedManifest.ToJsonString());
        }

        // The plan's own rights still apply on top of the policy; they can only narrow it.
        EffectRights? rights = null;
        if (plan.Rights is { } declared)
        {
            var root = declared.WriteRoot is { } writeRoot
                ? Path.GetFullPath(Path.Combine(workingDirectory, writeRoot))
                : workingDirectory;
            rights = new EffectRights(root, declared.Network);
        }

        // The policy is the one loaded from --policy at startup; arguments cannot replace or widen it.
        var evidence = await new PlanExecutor(registry) { WorkTree = workTree }.ExecuteAsync(plan, null, rights, policy, token);
        var manifest = EvidenceManifest.Build(
            "mcp:run_plan", GitCommit.TryRead(workingDirectory), evidence, registry, plan);
        // The published shape reports a policy refusal as "Refused"; no step has run.
        if (evidence.Status == ExecutionStatus.PolicyDenied) manifest["status"] = "Refused";
        return (false, manifest.ToJsonString());
    }

    static JsonObject ValidatePlan(JsonElement plan)
    {
        if (plan.ValueKind != JsonValueKind.Object)
            return Invalid("The plan must be a JSON object with a 'steps' array.");
        if (!plan.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
            return Invalid("The plan must have a 'steps' array; 'steps' is missing or is not an array.");

        Plan parsed;
        try
        {
            parsed = PlanCodec.Parse(plan.GetRawText());
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            return Invalid(ex.Message);
        }

        var blocking = new AnalysisPipeline([new DuplicateIdAnalyzer()]).Analyze(parsed).Where(f => f.Blocking).ToArray();
        if (blocking.Length > 0)
            return Invalid(string.Join(" ", blocking.Select(f => f.Message)), blocking);
        return new JsonObject { ["valid"] = true, ["message"] = "The plan is valid.", ["findings"] = new JsonArray() };
    }

    static JsonObject Invalid(string message, IEnumerable<Finding>? findings = null)
    {
        var array = new JsonArray();
        foreach (var finding in findings ?? [])
            array.Add(new JsonObject { ["code"] = finding.Code, ["message"] = finding.Message, ["blocking"] = finding.Blocking });
        return new JsonObject { ["valid"] = false, ["message"] = message, ["findings"] = array };
    }

    static JsonElement PlanElement(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object &&
        arguments.TryGetProperty("plan", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object
            ? wrapped
            : arguments;

    /// <summary>The run_plan capability registry: echo, Fieri.Process.Run and (T-FIE-34) Fieri.Code.Apply on the start folder.</summary>
    public CapabilityRegistry BuildRegistry(string? workTree)
    {
        var registry = new CapabilityRegistry();
        var echo = new ObjectSchema(new SchemaField("message", SchemaType.String));
        registry.Register("echo", echo, echo, CapabilityEffect.None, (value, _) => ValueTask.FromResult(value.Clone()));
        // The process capability writes its captured output to stderr, never to the protocol stream.
        // T-FIE-33: test runners are registered only for a trusted start folder; their output also goes to the log.
        ProcessCapability.Register(registry, new ProcessToolRunner(log), workingDirectory,
            workTree is null ? null : policy!.TrustedRepositories, testRunner ?? new TestRunnerProcess(log));
        CodeApplyCapability.Register(registry, workingDirectory);
        return registry;
    }

    static JsonObject InitializeResult(JsonElement parameters)
    {
        var requested = parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("protocolVersion", out var version) && version.ValueKind == JsonValueKind.String
                ? version.GetString()!
                : "2024-11-05";
        return new JsonObject
        {
            ["protocolVersion"] = requested,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "fieri-mcp", ["version"] = "1.0.0" },
            ["instructions"] = "Fieri MCP adapter. run_plan is limited by the policy given to fieri mcp at startup; no call can widen it.",
        };
    }

    static JsonObject ToolsListResult()
    {
        static JsonObject Schema(params (string Name, string Type)[] properties)
        {
            var props = new JsonObject();
            var required = new JsonArray();
            foreach (var (name, type) in properties)
            {
                props[name] = new JsonObject { ["type"] = type };
                required.Add(name);
            }
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = required,
                ["additionalProperties"] = false,
            };
        }

        static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema,
        };

        return new JsonObject
        {
            ["tools"] = new JsonArray
            {
                Tool("analyze",
                    "Compile-check a C# script and return Roslyn diagnostics. The script is never executed.",
                    Schema(("script", "string"))),
                Tool("validate_plan",
                    "Check a plan's structure (a 'steps' array of steps) without running it.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["steps"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
                            ["plan"] = new JsonObject { ["type"] = "object" },
                            // steps is validated by the tool so a missing array yields valid:false with a message.
                        },
                    }),
                Tool("run_plan",
                    "Run a plan through Fieri's checked executor. The startup --policy limits capabilities, writes and network; it cannot be widened.",
                    Schema(("steps", "array"))),
            },
        };
    }

    static string ErrorText(string message) => new JsonObject { ["error"] = message }.ToJsonString();

    static Task WriteResultAsync(StreamWriter writer, JsonElement id, JsonObject result) => WriteAsync(writer, new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = JsonNode.Parse(id.GetRawText()),
        ["result"] = result,
    });

    static Task WriteErrorAsync(StreamWriter writer, JsonElement? id, int code, string message) => WriteAsync(writer, new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id is { } value ? JsonNode.Parse(value.GetRawText()) : null,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    });

    static Task WriteAsync(StreamWriter writer, JsonObject message) => writer.WriteLineAsync(message.ToJsonString());
}
