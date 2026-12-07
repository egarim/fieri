using System.Text.Json;
namespace Fieri.Core;

/// <summary>
/// T-FIE-12: the limits of a run, given by the caller (<c>fieri run --policy file.json</c>), not by the plan.
/// A plan can only narrow what the policy allows: every step must use a capability listed in
/// <see cref="AllowedCapabilities"/>, every declared write must resolve inside one of <see cref="WriteRoots"/>
/// (absolute paths), and no step may use the network unless <see cref="Network"/> is true. The plan's own
/// rights (T-FIE-08) still apply on top. This is a plan-execution check, not an OS boundary (R-SEC1).
/// T-FIE-24: <see cref="TrustedRepository"/> and <see cref="AllowTestFilter"/> are opt-in and both false
/// by default. Only a policy that sets both may run a filtered <c>dotnet test</c> step, and then only
/// with one of the four filter forms <see cref="ProcessPolicy.TestFilterForms"/> lists.
/// T-FIE-36: a <c>dotnet restore &lt;target&gt; --source &lt;https url&gt;</c> step needs <see cref="Network"/> true
/// (see docs/PROCESS-ALLOW-LIST.md).
/// </summary>
public sealed record RunPolicy(
    IReadOnlyList<string> AllowedCapabilities, IReadOnlyList<string> WriteRoots, bool Network,
    bool TrustedRepository = false, bool AllowTestFilter = false)
{
    /// <summary>
    /// T-FIE-29: the owner-maintained list of repository roots (absolute paths) in which <c>Fieri.Process.Run</c> may run
    /// <c>npm test</c>, <c>node --test &lt;files&gt;</c> and <c>python3 -m unittest &lt;modules&gt;</c>. Optional property
    /// <c>"trustedRepositories"</c> of the policy file; relative entries resolve against the policy file's folder. Empty by
    /// default, so no repository is trusted until the owner adds it, and trust is never inferred from package.json,
    /// pyproject or any other file. The runtime never writes this list.
    /// </summary>
    public IReadOnlyList<string> TrustedRepositories { get; init; } = [];

    /// <summary>Policy files larger than this are refused.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>
    /// Reads and validates a policy file. Relative write roots resolve against the policy file's folder.
    /// Throws <see cref="RunPolicyException"/> (message names the path and the error) when the file is
    /// missing, unreadable, too large, not JSON, or does not have exactly the three required properties.
    /// </summary>
    public static async Task<RunPolicy> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new RunPolicyException(path, $"invalid path: {ex.Message}"); }
        string text;
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists) throw new RunPolicyException(path, "file not found.");
            if (info.Length > MaxBytes) throw new RunPolicyException(path, $"file is larger than {MaxBytes} bytes.");
            text = await File.ReadAllTextAsync(full, cancellationToken);
        }
        catch (RunPolicyException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new RunPolicyException(path, $"cannot be read: {ex.Message}"); }
        try { return Parse(text, Path.GetDirectoryName(full) ?? Path.GetFullPath(".")); }
        catch (ArgumentException ex) { throw new RunPolicyException(path, ex.Message); }
    }

    /// <summary>Parses policy JSON; relative write roots resolve against <paramref name="baseDirectory"/>. Throws <see cref="ArgumentException"/>.</summary>
    public static RunPolicy Parse(string json, string baseDirectory)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }); }
        catch (JsonException ex) { throw new ArgumentException($"invalid JSON: {ex.Message}"); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("a policy must be a JSON object.");
            string[]? capabilities = null, roots = null, trusted = null;
            bool? network = null, trustedRepository = null, allowTestFilter = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new ArgumentException($"duplicate property '{property.Name}'.");
                switch (property.Name)
                {
                    case "allowedCapabilities": capabilities = Strings(property); break;
                    case "writeRoots": roots = Strings(property); break;
                    case "network": network = Boolean(property); break;
                    case "trustedRepository": trustedRepository = Boolean(property); break;
                    case "allowTestFilter": allowTestFilter = Boolean(property); break;
                    case "trustedRepositories": trusted = Strings(property); break;
                    default: throw new ArgumentException($"unknown property '{property.Name}'; a policy has only 'allowedCapabilities', 'writeRoots', 'network', 'trustedRepository', 'allowTestFilter' and 'trustedRepositories'.");
                }
            }
            if (capabilities is null) throw new ArgumentException("missing required property 'allowedCapabilities'.");
            if (roots is null) throw new ArgumentException("missing required property 'writeRoots'.");
            if (network is null) throw new ArgumentException("missing required property 'network'.");
            string[] Resolve(string[] paths, string what) => paths.Select(r =>
            {
                try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(baseDirectory, r))); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                { throw new ArgumentException($"{what} '{r}' is not a valid path: {ex.Message}"); }
            }).ToArray();
            return new RunPolicy(capabilities, Resolve(roots, "write root"), network.Value, trustedRepository ?? false, allowTestFilter ?? false)
            {
                TrustedRepositories = Resolve(trusted ?? [], "trusted repository"),
            };
        }
    }

    static bool Boolean(JsonProperty property)
    {
        if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"'{property.Name}' must be true or false.");
        return property.Value.GetBoolean();
    }

    static string[] Strings(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.Array) throw new ArgumentException($"'{property.Name}' must be an array of strings.");
        var items = new List<string>();
        foreach (var item in property.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()) || item.GetString()!.Contains('\0'))
                throw new ArgumentException($"'{property.Name}' must contain only non-empty strings.");
            items.Add(item.GetString()!);
        }
        return items.ToArray();
    }

    /// <summary>
    /// Returns null when the step is within the policy, otherwise the refusal text. Relative declared writes
    /// resolve against <paramref name="writeBase"/> (the plan's write root); with no base they are refused.
    /// </summary>
    public string? Violation(Step step, CapabilityDescriptor? descriptor, string? writeBase) =>
        Violation(step, descriptor, writeBase, null);

    /// <summary>
    /// T-FIE-29: as above; in addition a <c>Fieri.Process.Run</c> step that names npm, node, python3 or a shell is
    /// checked against <see cref="TestRunnerPolicy"/>: <paramref name="workTree"/> must be listed in
    /// <see cref="TrustedRepositories"/> and the request must be one of the three allowed forms. The refusal text
    /// starts with the stable refusal code in brackets.
    /// </summary>
    public string? Violation(Step step, CapabilityDescriptor? descriptor, string? writeBase, string? workTree)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (!AllowedCapabilities.Contains(step.Capability, StringComparer.Ordinal))
            return $"step '{step.Id}' uses capability '{step.Capability}', which is not in the --policy allowedCapabilities [{string.Join(", ", AllowedCapabilities)}].";
        // T-FIE-24: the test filter is opt-in. A policy without the allowance refuses it, a policy that
        // allows it must also declare the repository trusted, and the step must have exactly one filter
        // value in one of the four forms. Refusal happens here, before the runner is invoked.
        if (IsTestStep(step, out var testArgv))
        {
            var hasFilter = testArgv.Any(ProcessPolicy.IsTestFilterArgument);
            if (!AllowTestFilter)
            {
                if (hasFilter)
                    return $"step '{step.Id}' ({step.Capability}) uses a test filter, but the --policy does not allow one; set \"allowTestFilter\": true and \"trustedRepository\": true. Allowed filter forms are {ProcessPolicy.TestFilterForms}.";
            }
            else
            {
                if (!TrustedRepository)
                    return $"step '{step.Id}' ({step.Capability}) uses a test filter, but the repository must be declared trusted by the --policy (\"trustedRepository\": true) before a test filter is allowed.";
                if (ProcessPolicy.TestFilterViolation(testArgv) is { } filterError)
                    return $"step '{step.Id}' ({step.Capability}) is refused: {filterError}";
            }
        }
        // T-FIE-36: a package source is accepted only as `restore <target> --source <https url>` (one to eight
        // distinct URLs), and it reaches the network, so the policy must grant network access.
        if (ProcessPolicy.IsPackageSourceStep(step, out var sourceArgv))
        {
            if (ProcessPolicy.RestoreSourceViolation(sourceArgv) is { } sourceError)
                return $"step '{step.Id}' ({step.Capability}) is refused: {sourceError}";
            if (!Network)
                return $"step '{step.Id}' ({step.Capability}) restores from a package source, which needs network access, but network access is not granted by policy (--policy \"network\": false).";
        }
        if (!Network && (descriptor?.Effect == CapabilityEffect.Network || step.Effects?.Network == true))
            return $"step '{step.Id}' ({step.Capability}) requests network access, but network is disabled by policy (--policy \"network\": false).";
        foreach (var path in step.Effects?.Writes ?? [])
        {
            string? absolute = null;
            if (!string.IsNullOrWhiteSpace(path) && !path.Contains('\0') && !path.Split('/', '\\').Contains(".."))
            {
                try
                {
                    if (Path.IsPathRooted(path)) absolute = Path.GetFullPath(path);
                    else if (writeBase is not null) absolute = Path.GetFullPath(Path.Combine(writeBase, path));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { absolute = null; }
            }
            if (absolute is null || !WriteRoots.Any(root => EffectRights.IsInside(root, absolute)))
                return $"step '{step.Id}' ({step.Capability}) writes '{path}', which is not under any --policy write root [{string.Join(", ", WriteRoots)}].";
        }
        if (TestRunnerPolicy.IsRunnerStep(step) &&
            TestRunnerPolicy.Evaluate(step.Arguments, workTree, TrustedRepositories) is { Refusal: { } refusal })
            return $"step '{step.Id}' ({step.Capability}) is refused: {refusal}";
        return null;
    }

    // T-FIE-24: a Fieri.Process.Run step whose verb is "test". The arguments were schema-checked by the
    // executor, but RunPolicy may be asked about a step directly, so a malformed argv is not a test step.
    static bool IsTestStep(Step step, out IReadOnlyList<string> argv)
    {
        argv = [];
        if (step.Capability != ProcessCapability.Name || step.Arguments.ValueKind != JsonValueKind.Object) return false;
        // T-FIE-29: `npm test` also has argv ["test"]; test runners are decided by TestRunnerPolicy, not the dotnet filter.
        if (TestRunnerPolicy.IsRunnerStep(step.Arguments)) return false;
        if (!step.Arguments.TryGetProperty("argv", out var value) || value.ValueKind != JsonValueKind.Array) return false;
        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            items.Add(item.GetString()!);
        }
        if (items.Count == 0 || items[0] != "test") return false;
        argv = items;
        return true;
    }

    /// <summary>The first policy violation in the plan, or null. Unknown capabilities are checked by name only.</summary>
    public string? FirstViolation(Plan plan, CapabilityRegistry registry, string? writeBase)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(registry);
        foreach (var step in plan.Steps ?? [])
        {
            if (step is null) continue;
            if (Violation(step, registry.Describe(step.Capability), writeBase) is { } denied) return denied;
        }
        return null;
    }
}

/// <summary>A policy file that is missing or malformed. The message names the file and the error.</summary>
public sealed class RunPolicyException(string path, string error) : Exception($"--policy '{path}': {error}")
{
    public string PolicyPath { get; } = path;
    public string Error { get; } = error;
}
