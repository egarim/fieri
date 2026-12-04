using System.Text.Json;
namespace Fieri.Core;

/// <summary>
/// T-FIE-12: the limits of a run, given by the caller (<c>fieri run --policy file.json</c>), not by the plan.
/// A plan can only narrow what the policy allows: every step must use a capability listed in
/// <see cref="AllowedCapabilities"/>, every declared write must resolve inside one of <see cref="WriteRoots"/>
/// (absolute paths), and no step may use the network unless <see cref="Network"/> is true. The plan's own
/// rights (T-FIE-08) still apply on top. This is a plan-execution check, not an OS boundary (R-SEC1).
/// </summary>
public sealed record RunPolicy(IReadOnlyList<string> AllowedCapabilities, IReadOnlyList<string> WriteRoots, bool Network)
{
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
            string[]? capabilities = null, roots = null;
            bool? network = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new ArgumentException($"duplicate property '{property.Name}'.");
                switch (property.Name)
                {
                    case "allowedCapabilities": capabilities = Strings(property); break;
                    case "writeRoots": roots = Strings(property); break;
                    case "network":
                        if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new ArgumentException("'network' must be true or false.");
                        network = property.Value.GetBoolean();
                        break;
                    default: throw new ArgumentException($"unknown property '{property.Name}'; a policy has only 'allowedCapabilities', 'writeRoots' and 'network'.");
                }
            }
            if (capabilities is null) throw new ArgumentException("missing required property 'allowedCapabilities'.");
            if (roots is null) throw new ArgumentException("missing required property 'writeRoots'.");
            if (network is null) throw new ArgumentException("missing required property 'network'.");
            var resolved = roots.Select(r =>
            {
                try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(baseDirectory, r))); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                { throw new ArgumentException($"write root '{r}' is not a valid path: {ex.Message}"); }
            }).ToArray();
            return new RunPolicy(capabilities, resolved, network.Value);
        }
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
    public string? Violation(Step step, CapabilityDescriptor? descriptor, string? writeBase)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (!AllowedCapabilities.Contains(step.Capability, StringComparer.Ordinal))
            return $"step '{step.Id}' uses capability '{step.Capability}', which is not in the --policy allowedCapabilities [{string.Join(", ", AllowedCapabilities)}].";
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
        return null;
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
