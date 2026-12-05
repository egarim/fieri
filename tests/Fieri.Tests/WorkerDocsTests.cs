using Xunit;

// T-FIE-21: the worker process protocol is documented as a protocol boundary, never as a sandbox.
public sealed class WorkerDocsTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    // AC5: both the README and the architecture document state that the worker process is not a
    // sandbox and that untrusted code must run only under OS-enforced isolation.
    [Fact]
    public void DocumentationStatesWorkerIsNotSandbox()
    {
        foreach (var relative in new[] { "README.md", Path.Combine("docs", "ARCHITECTURE.md") })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), relative));
            Assert.Contains("worker process is not a sandbox", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("untrusted code must run only under OS-enforced isolation", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    // T-FIE-23 AC8: the verification docs record that the process-tree tests ran natively on Linux
    // and that Windows and macOS are unverified for this change.
    [Fact]
    public void ProcessLimitsDocumentedAsLinuxOnly()
    {
        foreach (var relative in new[] { Path.Combine("docs", "VERIFICATION-MATRIX.md"), Path.Combine("docs", "IMPLEMENTATION-STATUS.md") })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), relative));
            Assert.Contains("T-FIE-23", text, StringComparison.Ordinal);
            Assert.Contains("WorkerProcessLimitTests", text, StringComparison.Ordinal);
            Assert.Contains("ran natively on Linux", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Windows and macOS are unverified", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
