using System.Security.Cryptography;
using System.Text.Json;
namespace Fieri.Core;

// REQ-3 / T-FIE-03: typed capability registry and deterministic plan executor.
// Capabilities are trusted, host-registered delegates. Nothing here compiles or runs C# from a plan.

/// <summary>JSON value kinds a schema field may require.</summary>
public enum SchemaType { String, Number, Boolean, Object, Array, Any }

public sealed record SchemaField(string Name, SchemaType Type);

/// <summary>
/// A closed object schema: the value must be a JSON object that has every listed field with the
/// listed type and no other properties. Equality is structural and ignores field declaration order.
/// </summary>
public sealed class ObjectSchema : IEquatable<ObjectSchema>
{
    private readonly SortedDictionary<string, SchemaType> fields;

    public ObjectSchema(params SchemaField[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        this.fields = new SortedDictionary<string, SchemaType>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            ArgumentNullException.ThrowIfNull(field);
            if (string.IsNullOrWhiteSpace(field.Name))
                throw new ArgumentException("Schema field name must not be empty.", nameof(fields));
            if (!Enum.IsDefined(field.Type))
                throw new ArgumentException($"Unknown schema type for field '{field.Name}'.", nameof(fields));
            if (!this.fields.TryAdd(field.Name, field.Type))
                throw new ArgumentException($"Duplicate schema field '{field.Name}'.", nameof(fields));
        }
    }

    public static ObjectSchema Empty { get; } = new();

    /// <summary>
    /// Parses a declared schema of the form <c>{"field": "string" | "number" | "boolean" | "object" | "array" | "any"}</c>.
    /// Throws <see cref="ArgumentException"/> when the declaration is malformed.
    /// </summary>
    public static ObjectSchema Parse(JsonElement declaration)
    {
        if (declaration.ValueKind != JsonValueKind.Object) throw new ArgumentException("A schema declaration must be a JSON object.");
        var parsed = new List<SchemaField>();
        foreach (var property in declaration.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Schema type of field '{property.Name}' must be a string.");
            var type = property.Value.GetString() switch
            {
                "string" => SchemaType.String,
                "number" => SchemaType.Number,
                "boolean" => SchemaType.Boolean,
                "object" => SchemaType.Object,
                "array" => SchemaType.Array,
                "any" => SchemaType.Any,
                var other => throw new ArgumentException($"Unknown schema type '{other}' for field '{property.Name}'."),
            };
            parsed.Add(new SchemaField(property.Name, type));
        }
        return new ObjectSchema(parsed.ToArray());
    }

    /// <summary>Fields in ordinal name order.</summary>
    public IReadOnlyList<SchemaField> Fields => fields.Select(f => new SchemaField(f.Key, f.Value)).ToArray();

    /// <summary>Returns null when <paramref name="value"/> conforms, otherwise a description of the first violation.</summary>
    public string? Validate(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return "Expected a JSON object.";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return $"Duplicate property '{property.Name}'.";
            if (!fields.TryGetValue(property.Name, out var type)) return $"Unexpected property '{property.Name}'.";
            if (!Matches(type, property.Value.ValueKind)) return $"Property '{property.Name}' must be {type}.";
        }
        foreach (var name in fields.Keys)
            if (!seen.Contains(name)) return $"Missing property '{name}'.";
        return null;
    }

    private static bool Matches(SchemaType type, JsonValueKind kind) => type switch
    {
        SchemaType.String => kind == JsonValueKind.String,
        SchemaType.Number => kind == JsonValueKind.Number,
        SchemaType.Boolean => kind is JsonValueKind.True or JsonValueKind.False,
        SchemaType.Object => kind == JsonValueKind.Object,
        SchemaType.Array => kind == JsonValueKind.Array,
        SchemaType.Any => kind != JsonValueKind.Undefined,
        _ => false,
    };

    public bool Equals(ObjectSchema? other) =>
        other is not null && fields.Count == other.fields.Count &&
        fields.All(f => other.fields.TryGetValue(f.Key, out var t) && t == f.Value);
    public override bool Equals(object? obj) => Equals(obj as ObjectSchema);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var f in fields) { hash.Add(f.Key, StringComparer.Ordinal); hash.Add(f.Value); }
        return hash.ToHashCode();
    }
    public override string ToString() => "{" + string.Join(", ", fields.Select(f => $"{f.Key}: {f.Value.ToString().ToLowerInvariant()}")) + "}";
}

/// <summary>The side effect a capability may have on the outside world.</summary>
public enum CapabilityEffect { None, Read, Write, Network, Process }

public sealed record CapabilityDescriptor(
    string Name, ObjectSchema InputSchema, ObjectSchema OutputSchema, CapabilityEffect Effect, bool RequiresAuthorization,
    string? Version = null);

/// <summary>
/// Thrown by a capability handler that ran and reports a failure together with structured output
/// (for example a test run with failing tests). The executor records the output and the message,
/// and stops the plan. T-FIE-10: a handler may also name the first error line of captured tool
/// output and keep that full output, so the evidence can explain a failed restore or build.
/// </summary>
public sealed class CapabilityFailureException(
    JsonElement output, string message, string? errorLine = null, string? capturedOutput = null, FailureDetail? failureDetail = null) : Exception(message)
{
    public JsonElement Output { get; } = output.Clone();

    /// <summary>The first captured tool line naming an error, or null when the failure has none.</summary>
    public string? ErrorLine { get; } = errorLine;

    /// <summary>The tool's full captured output, or null when nothing was captured.</summary>
    public string? CapturedOutput { get; } = capturedOutput;

    /// <summary>T-FIE-20: the failing tests or first compiler error parsed from the captured output, or null.</summary>
    public FailureDetail? FailureDetail { get; } = failureDetail;
}

public delegate ValueTask<JsonElement> CapabilityHandler(JsonElement input, CancellationToken cancellationToken);

public sealed record RegisteredCapability(CapabilityDescriptor Descriptor, CapabilityHandler Handler);

public sealed class CapabilityRegistry
{
    private readonly Dictionary<string, RegisteredCapability> entries = new(StringComparer.Ordinal);

    public int Count => entries.Count;

    public CapabilityDescriptor Register(
        string name, ObjectSchema inputSchema, ObjectSchema outputSchema, CapabilityEffect effect,
        CapabilityHandler handler, bool requiresAuthorization = false, string? version = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Capability name must not be empty.", nameof(name));
        ArgumentNullException.ThrowIfNull(inputSchema);
        ArgumentNullException.ThrowIfNull(outputSchema);
        ArgumentNullException.ThrowIfNull(handler);
        if (!Enum.IsDefined(effect)) throw new ArgumentException("Unknown capability effect.", nameof(effect));
        var descriptor = new CapabilityDescriptor(name, inputSchema, outputSchema, effect, requiresAuthorization, version);
        if (!entries.TryAdd(name, new RegisteredCapability(descriptor, handler)))
            throw new ArgumentException($"Capability '{name}' is already registered.", nameof(name));
        return descriptor;
    }

    public bool TryGet(string name, out RegisteredCapability capability)
    {
        if (name is not null && entries.TryGetValue(name, out var found)) { capability = found; return true; }
        capability = null!;
        return false;
    }

    public CapabilityDescriptor? Describe(string name) => TryGet(name, out var c) ? c.Descriptor : null;

    public IReadOnlyList<CapabilityDescriptor> Descriptors =>
        entries.Values.Select(e => e.Descriptor).OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
}

public enum ExecutionStatus { Completed, UnknownCapability, UnauthorizedCapability, InvalidPlan, InvalidInput, StepFailed, Cancelled, EffectDenied, PolicyDenied }

public sealed record StepResult(
    string StepId, string Capability, JsonElement Input, JsonElement? Output, string? Error,
    string? ErrorLine = null, string? CapturedOutput = null, FailureDetail? FailureDetail = null)
{
    public bool Succeeded => Error is null;
}

public sealed record ExecutionEvidence(string PlanFingerprint, IReadOnlyList<StepResult> Steps, ExecutionStatus Status, string? Error)
{
    public bool Succeeded => Status == ExecutionStatus.Completed;
}

/// <summary>
/// Canonical plan fingerprint: SHA-256 over a canonical JSON form (object keys sorted ordinally, no
/// insignificant whitespace, numbers in their literal form). Plans that differ only in argument
/// property order or formatting get the same fingerprint.
/// </summary>
public static class PlanFingerprint
{
    public static string Compute(Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("steps");
            foreach (var step in plan.Steps ?? [])
            {
                writer.WriteStartObject();
                if (step is not null)
                {
                    writer.WritePropertyName("arguments");
                    WriteCanonical(writer, step.Arguments);
                    writer.WriteString("capability", step.Capability);
                    writer.WriteString("id", step.Id);
                    // Declared schemas are part of the plan only when present, so older plans keep their fingerprint.
                    if (step.Inputs is { } inputs) { writer.WritePropertyName("inputs"); WriteCanonical(writer, inputs); }
                    if (step.Outputs is { } outputs) { writer.WritePropertyName("outputs"); WriteCanonical(writer, outputs); }
                    // T-FIE-08: declared effects and rights are part of the plan only when present.
                    if (step.Effects is { } effects) { writer.WritePropertyName("effects"); WriteCanonical(writer, JsonSerializer.SerializeToElement(effects)); }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (plan.Rights is { } rights) { writer.WritePropertyName("rights"); WriteCanonical(writer, JsonSerializer.SerializeToElement(rights)); }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(p.Name);
                    WriteCanonical(writer, p.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// Executes plans against a <see cref="CapabilityRegistry"/>. Every step is preflighted (valid ID,
/// known capability, authorization, input schema) before the first step runs; any rejection returns
/// failed evidence with no step executed. Steps then run sequentially in plan order; output is
/// checked against the output schema and the first failure stops the plan.
/// </summary>
public sealed class PlanExecutor(CapabilityRegistry registry, WorkerProcessManager? worker = null)
{
    private readonly CapabilityRegistry registry = registry ?? throw new ArgumentNullException(nameof(registry));

    /// <summary>
    /// T-FIE-29: the work tree <c>Fieri.Process.Run</c> runs in. A step naming npm, node, python3 or a shell is refused
    /// in preflight (<see cref="ExecutionStatus.PolicyDenied"/>, no step run) unless a policy lists this root in its
    /// trusted repositories and the request is one of the allowed forms.
    /// </summary>
    public string? WorkTree { get; init; }

    public Task<ExecutionEvidence> ExecuteAsync(
        Plan plan, IReadOnlySet<string>? authorizationGrants = null, CancellationToken cancellationToken = default) =>
        ExecuteAsync(plan, authorizationGrants, null, cancellationToken);

    /// <summary>
    /// T-FIE-08: with <paramref name="rights"/>, every step's effects are checked in preflight: a step whose
    /// capability has the Network effect, or that declares network use, needs the network right; every declared
    /// write must resolve inside <see cref="EffectRights.WriteRoot"/>; a Write capability must declare its writes.
    /// A violation returns <see cref="ExecutionStatus.EffectDenied"/> with no step run. Null rights skip these checks.
    /// </summary>
    public Task<ExecutionEvidence> ExecuteAsync(
        Plan plan, IReadOnlySet<string>? authorizationGrants, EffectRights? rights, CancellationToken cancellationToken = default) =>
        ExecuteAsync(plan, authorizationGrants, rights, null, cancellationToken);

    /// <summary>
    /// T-FIE-12: with a caller <paramref name="policy"/>, every step is also checked against it in preflight, before
    /// the plan's own rights: a capability not in the policy, a network use the policy disables, or a declared write
    /// outside every policy write root returns <see cref="ExecutionStatus.PolicyDenied"/> with no step run.
    /// The plan's rights can only narrow the policy, never widen it. Null policy skips these checks.
    /// </summary>
    public async Task<ExecutionEvidence> ExecuteAsync(
        Plan plan, IReadOnlySet<string>? authorizationGrants, EffectRights? rights, RunPolicy? policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var fingerprint = PlanFingerprint.Compute(plan);
        var steps = (plan.Steps ?? []).ToArray();
        var grants = new HashSet<string>(authorizationGrants ?? new HashSet<string>(), StringComparer.Ordinal);
        var results = new List<StepResult>();
        ExecutionEvidence Done(ExecutionStatus status, string? error) => new(fingerprint, results.ToArray(), status, error);

        if (cancellationToken.IsCancellationRequested) return Done(ExecutionStatus.Cancelled, "Execution was cancelled before it started.");

        // Preflight: nothing runs unless the whole plan is acceptable.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new RegisteredCapability[steps.Length];
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            if (step is null || string.IsNullOrWhiteSpace(step.Id) || !ids.Add(step.Id))
                return Done(ExecutionStatus.InvalidPlan, $"Step {i} has a missing or duplicate ID.");
            if (policy is not null && policy.Violation(step, registry.Describe(step.Capability), rights?.WriteRoot, WorkTree) is { } refused)
                return Done(ExecutionStatus.PolicyDenied, $"Refused by --policy: {refused}");
            // T-FIE-24: the test filter is opt-in, so a run without any --policy refuses it too.
            if (policy is null && ProcessPolicy.IsFilteredTestStep(step))
                return Done(ExecutionStatus.PolicyDenied, $"Refused: step '{step.Id}' ({step.Capability}) uses a test filter, which requires a --policy that declares the repository trusted and allows the test filter.");
            // T-FIE-36: a package source needs network access, which only a --policy can grant.
            if (policy is null && ProcessPolicy.IsPackageSourceStep(step, out _))
                return Done(ExecutionStatus.PolicyDenied, $"Refused: step '{step.Id}' ({step.Capability}) names a package source, which needs network access; network access is granted only by a --policy with \"network\": true.");
            // T-FIE-29: npm, node and python3 run only in a repository a policy lists as trusted.
            if (policy is null && TestRunnerPolicy.IsRunnerStep(step))
                return Done(ExecutionStatus.PolicyDenied, $"Refused: step '{step.Id}' ({step.Capability}) is refused: {TestRunnerPolicy.Evaluate(step.Arguments, WorkTree, (IReadOnlyList<string>?)null).Refusal}");
            if (!registry.TryGet(step.Capability, out var capability))
                return Done(ExecutionStatus.UnknownCapability, $"Step '{step.Id}' uses unknown capability '{step.Capability}'.");
            if (capability.Descriptor.RequiresAuthorization && !grants.Contains(step.Capability))
                return Done(ExecutionStatus.UnauthorizedCapability, $"Step '{step.Id}' uses capability '{step.Capability}' without an authorization grant.");
            if (DeclaredSchemaMismatch(step, capability.Descriptor) is { } schemaError)
                return Done(ExecutionStatus.InvalidPlan, $"Step '{step.Id}' declares schemas that do not match '{step.Capability}': {schemaError}");
            if (capability.Descriptor.InputSchema.Validate(step.Arguments) is { } inputError)
                return Done(ExecutionStatus.InvalidInput, $"Step '{step.Id}' input does not match the schema of '{step.Capability}': {inputError}");
            if (rights is not null && EffectViolation(step, capability.Descriptor, rights) is { } denied)
                return Done(ExecutionStatus.EffectDenied, $"Refused: step '{step.Id}' ({step.Capability}) {denied}");
            resolved[i] = capability;
        }

        // T-FIE-21: the optional worker process is started only after preflight and only when the
        // caller explicitly enabled it. With the default (disabled) configuration nothing starts.
        using var workerProcess = worker?.StartIfEnabled();

        for (var i = 0; i < steps.Length; i++)
        {
            if (cancellationToken.IsCancellationRequested) return Done(ExecutionStatus.Cancelled, "Execution was cancelled.");
            var step = steps[i];
            var input = step.Arguments.Clone();
            JsonElement output;
            try
            {
                output = (await resolved[i].Handler(input, cancellationToken)).Clone();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Done(ExecutionStatus.Cancelled, $"Execution was cancelled during step '{step.Id}'.");
            }
            catch (CapabilityFailureException failure)
            {
                var reported = resolved[i].Descriptor.OutputSchema.Validate(failure.Output) is null ? failure.Output : (JsonElement?)null;
                results.Add(new(step.Id, step.Capability, input, reported, failure.Message, failure.ErrorLine, failure.CapturedOutput, failure.FailureDetail));
                return Done(ExecutionStatus.StepFailed, $"Step '{step.Id}' ({step.Capability}) failed: {failure.Message}");
            }
            catch (Exception)
            {
                results.Add(new(step.Id, step.Capability, input, null, "Capability execution failed."));
                return Done(ExecutionStatus.StepFailed, $"Step '{step.Id}' failed.");
            }
            if (resolved[i].Descriptor.OutputSchema.Validate(output) is { } outputError)
            {
                results.Add(new(step.Id, step.Capability, input, null, $"Output does not match the schema: {outputError}"));
                return Done(ExecutionStatus.StepFailed, $"Step '{step.Id}' returned output that does not match its schema.");
            }
            results.Add(new(step.Id, step.Capability, input, output, null));
        }
        return Done(ExecutionStatus.Completed, null);
    }

    private static string? EffectViolation(Step step, CapabilityDescriptor descriptor, EffectRights rights)
    {
        if ((descriptor.Effect == CapabilityEffect.Network || step.Effects?.Network == true) && !rights.Network)
            return "requests network access, but the plan has no network right.";
        var writes = step.Effects?.Writes ?? [];
        if (descriptor.Effect == CapabilityEffect.Write && writes.Length == 0)
            return "uses a write capability without declaring where it writes.";
        foreach (var path in writes)
            if (!EffectRights.IsInside(rights.WriteRoot, path))
                return $"writes '{path}' outside its allowed root '{rights.WriteRoot}'.";
        return null;
    }

    // A step may declare its input and output schemas; when it does they must equal the registered ones.
    private static string? DeclaredSchemaMismatch(Step step, CapabilityDescriptor descriptor)
    {
        foreach (var (label, declared, actual) in new[] { ("inputs", step.Inputs, descriptor.InputSchema), ("outputs", step.Outputs, descriptor.OutputSchema) })
        {
            if (declared is not { } value || value.ValueKind == JsonValueKind.Null) continue;
            ObjectSchema parsed;
            try { parsed = ObjectSchema.Parse(value); }
            catch (ArgumentException ex) { return $"{label}: {ex.Message}"; }
            if (!parsed.Equals(actual)) return $"{label} declared {parsed} but the capability has {actual}.";
        }
        return null;
    }
}

/// <summary>
/// T-FIE-08: what a plan run may do. <see cref="WriteRoot"/> is the only folder steps may write in;
/// <see cref="Network"/> says whether any step may use the network.
/// </summary>
public sealed record EffectRights(string WriteRoot, bool Network)
{
    /// <summary>True when <paramref name="path"/> (relative to the root, or absolute) resolves strictly inside <paramref name="root"/>.</summary>
    public static bool IsInside(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return false;
        // Any parent-directory segment is refused outright, even if it would resolve back inside the root.
        if (path.Split('/', '\\').Any(segment => segment == "..")) return false;
        string fullRoot, full;
        try
        {
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(fullRoot, path));
        }
        catch (Exception) { return false; }
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison);
    }
}
