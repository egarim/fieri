using System.Text;
using System.Text.Json;
namespace Fieri.Core.Safety;

// T-FIE-04 (REQ-5): strict plan validation with structured errors, applied to the
// whole plan before any capability is invoked or any input file is read.
public enum ErrorCode
{
    None = 0,
    MalformedPlan,
    PlanTooLarge,
    DuplicateId,
    CapabilityDenied,
    PathTraversal,
    StepFailed,
}

public sealed record PlanError(ErrorCode Code, string Message, string? StepId = null);

public sealed record PlanExecutionResult(PlanError? Error, IReadOnlyList<Evidence> Evidence)
{
    public bool Succeeded => Error is null;
}

public sealed record PlanExecutorOptions
{
    public const int DefaultMaxPlanBytes = 1024 * 1024;
    /// <summary>Maximum UTF-8 size of the serialized plan.</summary>
    public int MaxPlanBytes { get; init; } = DefaultMaxPlanBytes;
    public int MaxSteps { get; init; } = 1000;
    public int MaxDepth { get; init; } = 32;
    /// <summary>Directory that every step input path must resolve inside. Null rejects all inputs.</summary>
    public string? AllowedRoot { get; init; }
}

/// <summary>Reads a step input file. The path passed in has already been validated against the allowed root.</summary>
public interface IPlanInputReader
{
    ValueTask<string> ReadAsync(string fullPath, CancellationToken cancellationToken);
}

public sealed class FilePlanInputReader : IPlanInputReader
{
    public async ValueTask<string> ReadAsync(string fullPath, CancellationToken cancellationToken) =>
        await File.ReadAllTextAsync(fullPath, cancellationToken);
}

/// <summary>
/// Plan format: {"id": string, "steps": [{"id": string, "capability": string, "arguments"?: any, "inputs"?: [string]}]}.
/// A step with inputs receives {"arguments": ..., "inputs": {"path": "content"}} instead of its bare arguments.
/// </summary>
public sealed class PlanExecutor
{
    private static readonly HashSet<string> PlanProperties = new(StringComparer.Ordinal) { "id", "steps" };
    private static readonly HashSet<string> StepProperties = new(StringComparer.Ordinal) { "id", "capability", "arguments", "inputs" };

    private readonly Dictionary<string, Capability> capabilities;
    private readonly PlanExecutorOptions options;
    private readonly IPlanInputReader reader;

    public PlanExecutor(IEnumerable<Capability> registry, PlanExecutorOptions? options = null, IPlanInputReader? reader = null)
    {
        capabilities = registry.ToDictionary(c => c.Name, StringComparer.Ordinal);
        this.options = options ?? new PlanExecutorOptions();
        this.reader = reader ?? new FilePlanInputReader();
    }

    private sealed record ValidStep(string Id, Capability Capability, JsonElement Arguments, string[] InputPaths, string[] FullInputPaths);

    public async Task<PlanExecutionResult> Execute(string planJson, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (steps, error) = Validate(planJson);
        if (error is not null) return new(error, []);

        var evidence = new List<Evidence>();
        foreach (var step in steps!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement argument;
            try
            {
                argument = step.InputPaths.Length == 0 ? step.Arguments : await WithInputs(step, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                evidence.Add(new(step.Id, false, null, "Input could not be read."));
                return new(new(ErrorCode.StepFailed, "Input could not be read.", step.Id), evidence.AsReadOnly());
            }
            try
            {
                var result = await step.Capability.Invoke(argument, cancellationToken);
                evidence.Add(new(step.Id, true, result.Clone(), null));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                evidence.Add(new(step.Id, false, null, "Capability execution failed."));
                return new(new(ErrorCode.StepFailed, "Capability execution failed.", step.Id), evidence.AsReadOnly());
            }
        }
        return new(null, evidence.AsReadOnly());
    }

    private async ValueTask<JsonElement> WithInputs(ValidStep step, CancellationToken cancellationToken)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < step.InputPaths.Length; i++)
            inputs[step.InputPaths[i]] = await reader.ReadAsync(step.FullInputPaths[i], cancellationToken);
        return JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["arguments"] = step.Arguments, ["inputs"] = inputs });
    }

    private (ValidStep[]? Steps, PlanError? Error) Validate(string? planJson)
    {
        static (ValidStep[]?, PlanError?) Fail(ErrorCode code, string message, string? stepId = null) => (null, new(code, message, stepId));

        if (planJson is null) return Fail(ErrorCode.MalformedPlan, "Plan is missing.");
        // Cheap upper bound first so oversized input is not scanned in full.
        if (planJson.Length > options.MaxPlanBytes || Encoding.UTF8.GetByteCount(planJson) > options.MaxPlanBytes)
            return Fail(ErrorCode.PlanTooLarge, $"Plan exceeds the limit of {options.MaxPlanBytes} bytes.");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(planJson, new JsonDocumentOptions { MaxDepth = options.MaxDepth, AllowDuplicateProperties = false });
        }
        catch (JsonException) { return Fail(ErrorCode.MalformedPlan, "Plan is not valid JSON."); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail(ErrorCode.MalformedPlan, "Plan must be a JSON object.");
            foreach (var property in root.EnumerateObject())
                if (!PlanProperties.Contains(property.Name)) return Fail(ErrorCode.MalformedPlan, $"Unknown plan property '{property.Name}'.");
            if (!root.TryGetProperty("id", out var planId) || planId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(planId.GetString()))
                return Fail(ErrorCode.MalformedPlan, "Plan 'id' is missing or empty.");
            if (!root.TryGetProperty("steps", out var stepsElement) || stepsElement.ValueKind != JsonValueKind.Array)
                return Fail(ErrorCode.MalformedPlan, "Plan 'steps' is missing or not an array.");
            if (stepsElement.GetArrayLength() > options.MaxSteps)
                return Fail(ErrorCode.PlanTooLarge, $"Plan exceeds the limit of {options.MaxSteps} steps.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var steps = new List<ValidStep>();
            foreach (var element in stepsElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) return Fail(ErrorCode.MalformedPlan, "Each step must be a JSON object.");
                foreach (var property in element.EnumerateObject())
                    if (!StepProperties.Contains(property.Name)) return Fail(ErrorCode.MalformedPlan, $"Unknown step property '{property.Name}'.");
                if (!element.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idElement.GetString()))
                    return Fail(ErrorCode.MalformedPlan, "Step 'id' is missing or empty.");
                var id = idElement.GetString()!;
                if (!ids.Add(id)) return Fail(ErrorCode.DuplicateId, $"Duplicate step id '{id}'.", id);
                if (!element.TryGetProperty("capability", out var capElement) || capElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(capElement.GetString()))
                    return Fail(ErrorCode.MalformedPlan, "Step 'capability' is missing or empty.", id);
                if (!capabilities.TryGetValue(capElement.GetString()!, out var capability))
                    return Fail(ErrorCode.CapabilityDenied, $"Capability '{capElement.GetString()}' is not registered.", id);
                var arguments = element.TryGetProperty("arguments", out var argElement) ? argElement.Clone() : JsonSerializer.SerializeToElement<object?>(null);

                var inputs = new List<string>();
                var fullInputs = new List<string>();
                if (element.TryGetProperty("inputs", out var inputsElement))
                {
                    if (inputsElement.ValueKind != JsonValueKind.Array) return Fail(ErrorCode.MalformedPlan, "Step 'inputs' must be an array.", id);
                    foreach (var input in inputsElement.EnumerateArray())
                    {
                        if (input.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(input.GetString()))
                            return Fail(ErrorCode.MalformedPlan, "Step input must be a non-empty string.", id);
                        var path = input.GetString()!;
                        var full = ResolveInput(path);
                        if (full is null) return Fail(ErrorCode.PathTraversal, $"Input path '{path}' is outside the allowed root.", id);
                        inputs.Add(path);
                        fullInputs.Add(full);
                    }
                }
                steps.Add(new(id, capability, arguments, inputs.ToArray(), fullInputs.ToArray()));
            }
            return (steps.ToArray(), null);
        }
    }

    /// <summary>Returns the full path of an input inside the allowed root, or null if it must be rejected.</summary>
    private string? ResolveInput(string path)
    {
        if (options.AllowedRoot is null) return null;
        if (path.Contains('\0')) return null;
        // Reject any parent-directory segment outright, even if it would resolve back inside the root.
        if (path.Split('/', '\\').Any(segment => segment == "..")) return null;
        string root, full;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.AllowedRoot));
            full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        }
        catch (Exception) { return null; }
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root + Path.DirectorySeparatorChar, comparison) ? full : null;
    }
}
