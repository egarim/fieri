using System.Text.RegularExpressions;
using Xunit;

// T-FIE-41: README, AUDIT and ROADMAP describe what exists now: an opt-in, unreviewed bwrap worker
// sandbox and an opt-in, unreviewed C# skill runner. These tests keep the README's links honest and
// keep the stale "not provided today" claims from coming back.
public sealed class ReadmeClaimsTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string Read(string relative) => File.ReadAllText(Path.Combine(RepoRoot(), relative));

    // Markdown inline links and images: [text](target) or [text](target "title").
    static readonly Regex Link = new(@"\]\(\s*<?([^)\s>]+)>?(?:\s+""[^""]*"")?\s*\)", RegexOptions.Compiled);

    static IEnumerable<string> RelativeLinkTargets(string markdown)
    {
        foreach (Match match in Link.Matches(markdown))
        {
            var target = match.Groups[1].Value;
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith('#'))
                continue;
            var hash = target.IndexOf('#');
            if (hash >= 0) target = target[..hash];
            if (target.Length > 0) yield return Uri.UnescapeDataString(target);
        }
    }

    [Fact]
    public void ReadmeLinksResolve()
    {
        var root = Path.GetFullPath(RepoRoot());
        var targets = RelativeLinkTargets(Read("README.md")).ToList();
        Assert.NotEmpty(targets);
        var missing = targets
            .Where(t =>
            {
                var full = Path.GetFullPath(Path.Combine(root, t));
                var inside = full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                return !inside || !File.Exists(full);
            })
            .ToList();
        Assert.True(missing.Count == 0, "README.md links that do not resolve to a file in the repository: " + string.Join(", ", missing));
    }

    [Fact]
    public void ReadmeHasNoStaleSandboxClaims()
    {
        var readme = Read("README.md");
        Assert.DoesNotContain("not provided today", readme, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(RelativeLinkTargets(readme),
            t => t.Replace('\\', '/').TrimStart('.', '/').Equals("docs/SANDBOX-ESCAPE-TESTS.md", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("SANDBOX-ESCAPE-TESTS.md", readme, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadmeLinksCSharpExecution()
    {
        var readme = Read("README.md");
        Assert.Contains(RelativeLinkTargets(readme),
            t => t.Replace('\\', '/').TrimStart('.', '/').Equals("docs/CSHARP-EXECUTION.md", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(RepoRoot(), "docs", "CSHARP-EXECUTION.md")));
    }

    [Fact]
    public void AuditAndRoadmapStateOptInUnreviewed()
    {
        foreach (var relative in new[] { Path.Combine("docs", "AUDIT.md"), Path.Combine("docs", "ROADMAP.md") })
        {
            var text = Read(relative);
            Assert.Contains("bwrap", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unreviewed", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("opt-in", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
