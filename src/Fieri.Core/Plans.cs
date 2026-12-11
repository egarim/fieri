using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
namespace Fieri.Core;
// Evidence: optional relative path where a typed run writes its evidence manifest (T-FIE-07).
// Rights (T-FIE-08): what the plan may do. WriteRoot is relative to the plan's folder; a plan that
// declares nothing may write only in its own folder and has no network.
public sealed record Plan(Step[] Steps, string? Evidence = null, PlanRights? Rights = null);
public sealed record PlanRights(string? WriteRoot = null, bool Network = false);
// Effects (T-FIE-08): what a step declares it does; checked against the plan's rights before any step runs.
public sealed record StepEffects(string[]? Writes = null, bool Network = false);
public static class PlanCodec
{
    public static Plan Parse(string json)
    {
        var plan = JsonSerializer.Deserialize<Plan>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true, MaxDepth = 32 });
        if (plan?.Steps is null || plan.Steps.Length > 1000 || plan.Steps.Any(s => s is null || string.IsNullOrWhiteSpace(s.Capability) || s.Arguments.ValueKind == JsonValueKind.Undefined))
            throw new ArgumentException("Invalid plan.");
        return plan;
    }

    // T-FIE-52: the largest plan, in UTF-8 bytes, that ParseStrict accepts.
    public const int MaxPlanBytes = 1024 * 1024;
    static readonly HashSet<string> StepFields = new(["id", "capability", "arguments", "inputs", "outputs", "effects"], StringComparer.OrdinalIgnoreCase);

    // T-FIE-52: strict intake for plans that are about to run. Parse is case-insensitive and keeps the
    // last of two properties with the same name, so "capability" and "Capability" in one step would
    // silently pick one. ParseStrict refuses a plan over MaxPlanBytes, a property named twice in any
    // case in the plan, a step, its effects or the rights, and a step field Step does not define;
    // then it parses exactly as Parse does. Step arguments are the capability's own and are not checked.
    public static Plan ParseStrict(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var size = Encoding.UTF8.GetByteCount(json);
        if (size > MaxPlanBytes)
            throw new ArgumentException($"Invalid plan: it is {size} bytes; the limit is {MaxPlanBytes} bytes.");
        using (var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 }))
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Invalid plan: it must be a JSON object.");
            RequireDistinct(root, "the plan");
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name.Equals("rights", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind == JsonValueKind.Object) RequireDistinct(property.Value, "the plan's rights");
                }
                else if (property.Name.Equals("steps", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    foreach (var step in property.Value.EnumerateArray())
                    {
                        if (step.ValueKind == JsonValueKind.Object) CheckStep(step, index);
                        index++;
                    }
                }
            }
        }
        return Parse(json);
    }

    static void CheckStep(JsonElement step, int index)
    {
        var where = $"step {index}";
        RequireDistinct(step, where);
        foreach (var property in step.EnumerateObject())
        {
            if (!StepFields.Contains(property.Name))
                throw new ArgumentException($"Invalid plan: {where} has the unknown field '{property.Name}'.");
            if (property.Name.Equals("effects", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object)
                RequireDistinct(property.Value, $"{where} effects");
        }
    }

    static void RequireDistinct(JsonElement element, string where)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
            if (!seen.Add(property.Name))
                throw new ArgumentException($"Invalid plan: {where} names the field '{property.Name}' more than once (names are compared ignoring case).");
    }
    public static string Fingerprint(Plan plan) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)));
}
public sealed record Finding(string Code, string Message, bool Blocking);
public interface IPlanAnalyzer { IEnumerable<Finding> Analyze(Plan plan); }
public sealed class DuplicateIdAnalyzer : IPlanAnalyzer
{
    public IEnumerable<Finding> Analyze(Plan plan) =>
        plan.Steps.GroupBy(s => s.Id, StringComparer.Ordinal)
            .Where(g => string.IsNullOrWhiteSpace(g.Key) || g.Count() > 1)
            .Select(g => new Finding("FR001", "Missing or duplicate step ID.", true));
}
public sealed class AnalysisPipeline(IEnumerable<IPlanAnalyzer> analyzers)
{
    private readonly IPlanAnalyzer[] rules = analyzers.ToArray();
    public Finding[] Analyze(Plan plan) => rules.SelectMany(a => a.Analyze(plan)).ToArray();
}
