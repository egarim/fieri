namespace Fieri.Core;
public sealed record IsolationRequirements(bool DenyNetwork, string Workspace, long MemoryBytes, TimeSpan Timeout);
public interface IIsolatedScriptWorker
{
    Task<string> ExecuteAsync(string source, IsolationRequirements requirements, CancellationToken token);
}
// Fail closed until a real, independently verified OS isolation implementation exists.
public sealed class DisabledScriptWorker : IIsolatedScriptWorker
{
    public Task<string> ExecuteAsync(string source, IsolationRequirements requirements, CancellationToken token) =>
        Task.FromException<string>(new NotSupportedException("Untrusted script execution is disabled."));
}
