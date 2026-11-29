namespace Fieri.Core;
// Default optimizer deliberately preserves all effects. Future passes require explicit proof obligations.
public interface IPlanOptimization { Plan Apply(Plan plan); }
public sealed class IdentityOptimization : IPlanOptimization
{
    public Plan Apply(Plan plan) => new(plan.Steps.ToArray());
}
public sealed record CapabilityMetadata(string Name, string Description, bool ReadOnly, bool Deterministic, bool Idempotent);
// Metadata is a declaration, not proof; never grant permissions from metadata.
