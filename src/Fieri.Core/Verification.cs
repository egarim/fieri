namespace Fieri.Core;
public sealed record VerificationResult(bool Passed, string Detail);
public interface IPostcondition
{
    string Id { get; }
    ValueTask<VerificationResult> CheckAsync(CancellationToken token);
}
public sealed record VerificationReport(string PlanFingerprint, IReadOnlyList<VerificationResult> Results)
{
    public bool Passed => Results.Count > 0 && Results.All(r => r.Passed);
}
public static class Verifier
{
    public static async Task<VerificationReport> VerifyAsync(string fingerprint, IEnumerable<IPostcondition> conditions, CancellationToken token = default)
    {
        var results = new List<VerificationResult>();
        foreach (var condition in conditions)
        {
            token.ThrowIfCancellationRequested();
            try { results.Add(await condition.CheckAsync(token)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { results.Add(new(false, "Postcondition check failed.")); }
        }
        return new(fingerprint, results.AsReadOnly());
    }
}
// Storage contract only: reports are not authentication or proof of reviewer independence.
public sealed record SkillCandidate(string Name, string PlanJson, string Fingerprint);
public interface ISkillStore
{
    ValueTask SaveCandidateAsync(SkillCandidate candidate, CancellationToken token);
    ValueTask<SkillCandidate?> FindCandidateAsync(string fingerprint, CancellationToken token);
}
