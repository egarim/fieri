using System.Collections.Concurrent;
namespace Fieri.Core;
public sealed class InMemorySkillStore : ISkillStore
{
    private readonly ConcurrentDictionary<string, SkillCandidate> candidates = new(StringComparer.Ordinal);
    public ValueTask SaveCandidateAsync(SkillCandidate candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = PlanCodec.Fingerprint(PlanCodec.Parse(candidate.PlanJson));
        if (!string.Equals(actual, candidate.Fingerprint, StringComparison.Ordinal))
            throw new ArgumentException("Fingerprint mismatch.");
        candidates[candidate.Fingerprint] = candidate;
        return ValueTask.CompletedTask;
    }
    public ValueTask<SkillCandidate?> FindCandidateAsync(string fingerprint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        candidates.TryGetValue(fingerprint, out var candidate);
        return ValueTask.FromResult(candidate);
    }
}
