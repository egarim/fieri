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
