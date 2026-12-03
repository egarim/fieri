using System.Text.Json;
namespace Fieri.Core;

public sealed record Capability(string Name, Func<JsonElement, CancellationToken, ValueTask<JsonElement>> Invoke);
// Inputs/Outputs are optional declared schemas ({"field": "string", ...}) checked against the registry.
public sealed record Step(string Id, string Capability, JsonElement Arguments, JsonElement? Inputs = null, JsonElement? Outputs = null, StepEffects? Effects = null);
public sealed record Evidence(string StepId, bool Succeeded, JsonElement? Result, string? Error);
public sealed class Executor
{
    private readonly Dictionary<string, Capability> capabilities;
    public Executor(IEnumerable<Capability> registered) =>
        capabilities = registered.ToDictionary(c => c.Name, StringComparer.Ordinal);

    public async Task<IReadOnlyList<Evidence>> ExecuteAsync(
        IReadOnlyList<Step> plan, IReadOnlySet<string> allowed, CancellationToken cancellationToken = default)
    {
        // Validate the entire plan before invoking any capability.
        var steps = plan.ToArray();
        var permissions = new HashSet<string>(allowed, StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(step.Id) || !ids.Add(step.Id))
                throw new ArgumentException("Invalid or duplicate step ID.");
            if (!permissions.Contains(step.Capability) || !capabilities.ContainsKey(step.Capability))
                throw new UnauthorizedAccessException("Unknown or denied capability.");
        }
        var evidence = new List<Evidence>();
        foreach (var step in steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await capabilities[step.Capability].Invoke(step.Arguments, cancellationToken);
                evidence.Add(new(step.Id, true, result.Clone(), null));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                evidence.Add(new(step.Id, false, null, "Capability execution failed."));
                break;
            }
        }
        return evidence.AsReadOnly();
    }
}
